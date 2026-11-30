// Hot-edit bridge to FishNet: new RPCs added in Play (they're not in the code FishNet generated) travel over the network
// as their own message. FlexLab compiles this file itself, only if the project has FishNet.
using System;
using FishNet;
using FishNet.Broadcast;
using FishNet.Connection;
using FishNet.Managing;
using FishNet.Object;
using FishNet.Object.Synchronizing;
using FishNet.Serializing;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using FishNet.Transporting;
using UnityEngine;
using Object = UnityEngine.Object;

namespace FlexLab.Live.HotRuntime
{
    public struct HotRpc : IBroadcast
    {
        public int Object;
        public byte Behaviour, Kind;
        public string Method;
        public byte[] Data;
    }

    public static class HotNet
    {
        /// Run an object's RPC logic: (component, method, Reader, connection) → whether the method was found. Set by FlexLab.
        public static Func<object, string, object, object, bool> Receive;
        static NetworkManager serverOn, clientOn;

        static void Ensure(NetworkManager nm)
        {
            if (nm == null) return;
            GenericWriter<HotRpc>.SetWrite(Write);
            GenericReader<HotRpc>.SetRead(Read);
            if (serverOn != nm) { nm.ServerManager.RegisterBroadcast<HotRpc>(OnServer, true); serverOn = nm; }
            if (clientOn != nm) { nm.ClientManager.RegisterBroadcast<HotRpc>(OnClient); clientOn = nm; }
        }

        /// On every end (host and clients) — so new RPCs are received even before the first call.
        public static void Prepare() => Ensure(InstanceFinder.NetworkManager);

        static void Write(Writer w, HotRpc v)
        {
            w.WriteInt32(v.Object); w.WriteUInt8Unpacked(v.Behaviour); w.WriteUInt8Unpacked(v.Kind); w.WriteString(v.Method ?? "");
            w.WriteBytesAndSize(v.Data ?? new byte[0]);
        }
        static HotRpc Read(Reader r) => new HotRpc
        {
            Object = r.ReadInt32(), Behaviour = r.ReadUInt8Unpacked(), Kind = r.ReadUInt8Unpacked(), Method = r.ReadStringAllocated(), Data = r.ReadBytesAndSizeAllocated(),
        };

        /// kind: 0 — ServerRpc, 1 — ObserversRpc, 2 — TargetRpc.
        public static void Send(NetworkBehaviour nb, string method, byte kind, bool requireOwnership, bool excludeOwner, bool excludeServer,
            NetworkConnection target, Action<Writer> args)
        {
            var nm = nb.NetworkManager;
            Ensure(nm);
            var w = WriterPool.Retrieve();
            byte[] data;
            try { args?.Invoke(w); data = w.GetArraySegment().ToArray(); } finally { w.Store(); }
            var msg = new HotRpc { Object = nb.ObjectId, Behaviour = nb.ComponentIndex, Kind = (byte)(kind | (requireOwnership ? 0x80 : 0)), Method = method, Data = data };
            if (kind == 0)
            {
                if (!nb.IsClientInitialized)
                {
                    // Host: the object's client side isn't ready yet (the spawn reaches the local client a frame later) — the server is right here.
                    if (nb.IsServerInitialized) { Dispatch(nb, msg, null, nm); return; }
                    Debug.LogWarning($"[hot] {method}: ServerRpc — client is not active"); return;
                }
                if (requireOwnership && !nb.IsOwner) { Debug.LogWarning($"[hot] {method}: ServerRpc requires ownership of the object"); return; }
                nm.ClientManager.Broadcast(msg);
                return;
            }
            if (!nb.IsServerInitialized) { Debug.LogWarning($"[hot] {method}: RPC from the server — server is not active"); return; }
            if (kind == 2) { var to = target ?? nb.Owner; if (to != null && to.IsValid) nm.ServerManager.Broadcast(to, msg); return; }
            foreach (var c in nb.Observers)
            {
                if (excludeOwner && c == nb.Owner) continue;
                if (excludeServer && c.IsLocalClient) continue;
                nm.ServerManager.Broadcast(c, msg);
            }
        }

        static void OnServer(NetworkConnection conn, HotRpc m, Channel ch)
        {
            var nm = InstanceFinder.NetworkManager;
            int kind = m.Kind & 0x7F;
            if ((kind != 0 && kind != 4) || nm == null || !nm.ServerManager.Objects.Spawned.TryGetValue(m.Object, out var nob)) return;
            var nb = nob.GetNetworkBehaviour(m.Behaviour, false);
            if (nb == null) return;
            if (kind == 4) { HotSync.SendCurrent(nb, m.Method, conn); return; }
            if ((m.Kind & 0x80) != 0 && nb.Owner != conn) return; // RequireOwnership
            Dispatch(nb, m, conn, nm);
        }

        static void OnClient(HotRpc m, Channel ch)
        {
            var nm = InstanceFinder.NetworkManager;
            if ((m.Kind & 0x7F) == 0 || nm == null || !nm.ClientManager.Objects.Spawned.TryGetValue(m.Object, out var nob)) return;
            var nb = nob.GetNetworkBehaviour(m.Behaviour, false);
            if (nb == null) return;
            if ((m.Kind & 0x7F) == 3) { HotSync.Receive(nb, m.Method, m.Data, nm); return; }
            Dispatch(nb, m, nm.ClientManager.Connection, nm);
        }

        static void Dispatch(NetworkBehaviour nb, HotRpc m, NetworkConnection conn, NetworkManager nm)
        {
            var r = ReaderPool.Retrieve(m.Data, nm);
            try { if (Receive == null || !Receive(nb, m.Method, r, conn)) Debug.LogWarning($"[hot] got RPC {m.Method}, but {nb.GetType().Name} doesn't have it here (edit hasn't arrived yet?)"); }
            catch (Exception e) { Debug.LogException(e.InnerException ?? e, nb); }
            finally { r.Store(); }
        }

        internal static void Raw(NetworkBehaviour nb, string name, byte kind, byte[] data, NetworkConnection to, bool exceptLocal)
        {
            var nm = nb.NetworkManager;
            Ensure(nm);
            var msg = new HotRpc { Object = nb.ObjectId, Behaviour = nb.ComponentIndex, Kind = kind, Method = name, Data = data ?? new byte[0] };
            if (kind == 4) { nm.ClientManager.Broadcast(msg); return; }
            if (to != null) { if (to.IsValid) nm.ServerManager.Broadcast(to, msg); return; }
            foreach (var c in nb.Observers) { if (exceptLocal && c.IsLocalClient) continue; nm.ServerManager.Broadcast(c, msg); }
        }
    }

    /// A new SyncVar added in Play (FishNet doesn't know about it): the server sets the value, it goes to all observers
    /// and reaches those who join later (the client asks on first access). API is like SyncVar<T>: Value, OnChange.
    public sealed class HotSyncVar<T>
    {
        public delegate void OnChanged(T prev, T next, bool asServer);
        public event OnChanged OnChange;
        T value; NetworkBehaviour nb; string name; bool asked;

        public HotSyncVar(SyncTypeSettings settings = default) { }
        public HotSyncVar(T initialValue, SyncTypeSettings settings = default) { value = initialValue; }

        /// Set by FlexLab: whose SyncVar this is and what it's called.
        public HotSyncVar<T> Bind(object owner, string field) { nb = owner as NetworkBehaviour; name = field; HotSync.Register(nb, field, this); return this; }

        public T Value
        {
            get { Ask(); return value; }
            set => Set(value);
        }
        public void SetInitialValues(T v) => value = v;
        public void Dirty() { if (nb != null && nb.IsServerInitialized) Broadcast(null); }

        void Ask()
        {
            if (asked || nb == null || !nb.IsClientInitialized || nb.IsServerInitialized) return;
            asked = true;
            HotNet.Raw(nb, name, 4, null, null, false);
        }

        void Set(T next)
        {
            var prev = value;
            if (nb != null && nb.IsSpawned && !nb.IsServerInitialized)
            {
                Debug.LogWarning($"[hot] {nb.GetType().Name}.{name}: only the server changes a SyncVar (a client's value won't reach others)");
                value = next; return;
            }
            value = next;
            if (EqualityComparer<T>.Default.Equals(prev, next)) return;
            OnChange?.Invoke(prev, next, true);
            if (nb != null && nb.IsServerInitialized)
            {
                if (nb.IsClientInitialized) OnChange?.Invoke(prev, next, false); // host: also as a client
                Broadcast(null);
            }
        }

        internal void Broadcast(NetworkConnection to)
        {
            var w = WriterPool.Retrieve();
            byte[] data;
            try { w.Write(value); data = w.GetArraySegment().ToArray(); } finally { w.Store(); }
            HotNet.Raw(nb, name, 3, data, to, to == null);
        }

        internal void Receive(Reader r)
        {
            var next = r.Read<T>();
            var prev = value; value = next; asked = true;
            if (!EqualityComparer<T>.Default.Equals(prev, next)) OnChange?.Invoke(prev, next, false);
        }
    }

    /// Network "prefabs" from Play: a template object is registered in its own FishNet collection (like for Addressables) — on the host and
    /// all clients in the same order; then the host spawns instances and FishNet creates them for everyone.
    public static class HotNetPrefabs
    {
        public const ushort Collection = 7779;
        static readonly Dictionary<string, NetworkObject> byName = new Dictionary<string, NetworkObject>();
        static GameObject holder;

        /// Template: the object goes under an inactive root (it doesn't run itself, but its copies are active) and is registered in the collection.
        public static string Register(GameObject template, string name)
        {
            var nm = InstanceFinder.NetworkManager;
            if (nm == null) return "no NetworkManager in the scene";
            if (byName.ContainsKey(name)) { Object.Destroy(template); return null; }
            if (holder == null) { holder = new GameObject("FlexLab Net Prefabs"); holder.SetActive(false); Object.DontDestroyOnLoad(holder); }
            template.transform.SetParent(holder.transform, false);
            template.SetActive(true);
            var nob = template.GetComponent<NetworkObject>() ?? template.AddComponent<NetworkObject>();
            var col = (FishNet.Managing.Object.SinglePrefabObjects)nm.GetPrefabObjects<FishNet.Managing.Object.SinglePrefabObjects>(Collection, true);
            col.AddObject(nob, true, true);
            byName[name] = nob;
            return null;
        }

        public static bool Has(string name) => byName.ContainsKey(name);

        /// Host: spawn an instance (for everyone). Returns the object, or null with the reason in error.
        public static GameObject Spawn(string name, Vector3 position, Quaternion rotation, out string error)
        {
            error = null;
            var nm = InstanceFinder.NetworkManager;
            if (nm == null || !nm.IsServerStarted) { error = "game server is not running (the host does the spawning)"; return null; }
            if (!byName.TryGetValue(name, out var t) || t == null) { error = "no network prefab '" + name + "' — call Hot.NetPrefab first"; return null; }
            var go = Object.Instantiate(t.gameObject, position, rotation);
            go.name = name;
            nm.ServerManager.Spawn(go);
            return go;
        }

        public static void Clear() { byName.Clear(); if (holder != null) Object.Destroy(holder); holder = null; }
    }

    public static class HotSync
    {
        static readonly ConditionalWeakTable<NetworkBehaviour, Dictionary<string, object>> vars = new ConditionalWeakTable<NetworkBehaviour, Dictionary<string, object>>();
        internal static void Register(NetworkBehaviour nb, string name, object v) { if (nb != null) vars.GetOrCreateValue(nb)[name] = v; }
        static object Get(NetworkBehaviour nb, string name) => vars.TryGetValue(nb, out var d) && d.TryGetValue(name, out var v) ? v : null;

        internal static void SendCurrent(NetworkBehaviour nb, string name, NetworkConnection to)
        {
            var v = Get(nb, name);
            v?.GetType().GetMethod("Broadcast", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).Invoke(v, new object[] { to });
        }

        internal static void Receive(NetworkBehaviour nb, string name, byte[] data, NetworkManager nm)
        {
            var v = Get(nb, name);
            if (v == null) { Bind?.Invoke(nb, name); v = Get(nb, name); }   // field not touched yet — create it (via FlexLab)
            if (v == null) return;
            var r = ReaderPool.Retrieve(data, nm);
            try { v.GetType().GetMethod("Receive", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).Invoke(v, new object[] { r }); }
            finally { r.Store(); }
        }

        /// Touch the field (create the object's HotSyncVar) if a value arrived before the first access. Set by FlexLab.
        public static Action<NetworkBehaviour, string> Bind;
    }
}
