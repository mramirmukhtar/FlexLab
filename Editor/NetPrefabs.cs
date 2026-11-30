using System;
using System.Collections.Generic;
using System.Linq;
using FlexLab.Live.Hot;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace FlexLab.Live
{
    /// New network objects right in Play (FishNet): Hot.NetPrefab(object) makes it a network prefab for everyone in the room
    /// (a snapshot of the object goes to teammates, they build the same one and register it in the same FishNet collection in the same order),
    /// Hot.NetSpawn("name", position): the host spawns an instance and it appears for everyone. Prefabs live until the end of the editor
    /// session: they are registered again on every Play entry (restart, "Play together").
    [InitializeOnLoad]
    public static class NetPrefabs
    {
        const string Key = "FlexLab.Live.NetPrefabs";
        static readonly HashSet<string> registered = new();

        static NetPrefabs()
        {
            EditorApplication.playModeStateChanged += s =>
            {
                if (s == PlayModeStateChange.EnteredPlayMode) { registered.Clear(); EditorApplication.delayCall += RegisterAll; }
                if (s == PlayModeStateChange.ExitingPlayMode) { registered.Clear(); Call("Clear"); }
            };
            EditorApplication.update += () => { if (EditorApplication.isPlaying && pendingAt > 0 && EditorApplication.timeSinceStartup > pendingAt) { pendingAt = 0; RegisterAll(); } };
        }
        static double pendingAt;

        static JArray Saved() { try { return JArray.Parse(SessionState.GetString(Key, "[]")); } catch { return new JArray(); } }
        static void Save(string name, string json)
        {
            var a = Saved();
            if (a.Any(x => (string)x["name"] == name)) return;
            a.Add(new JObject { ["name"] = name, ["json"] = json });
            SessionState.SetString(Key, a.ToString(Newtonsoft.Json.Formatting.None));
        }

        static Type Net() => AppDomain.CurrentDomain.GetAssemblies().Reverse().Select(a => a.GetType("FlexLab.Live.HotRuntime.HotNetPrefabs", false)).FirstOrDefault(t => t != null);
        static object Call(string m, params object[] args)
        {
            var t = Net(); if (t == null) return null;
            try { return t.GetMethod(m).Invoke(null, args); } catch (System.Reflection.TargetInvocationException e) { throw e.InnerException ?? e; }
        }

        /// Make an object a network prefab for everyone. The object itself becomes the prefab (leaves the scene).
        public static void Make(GameObject go, string name)
        {
            if (!EditorApplication.isPlaying) throw new InvalidOperationException("Hot.NetPrefab works only in Play");
            if (Net() == null) throw new InvalidOperationException("the project has no FishNet (or the FlexLab bridge to it didn't compile)");
            name = string.IsNullOrEmpty(name) ? go.name : name;
            var json = HotKeep.SnapshotTemplate(go);
            Save(name, json);
            var err = (string)Call("Register", go, name);
            if (err != null) throw new InvalidOperationException(err);
            registered.Add(name);
            if (LiveSession.Active) LiveSession.Net.Send(new JObject { ["op"] = "net.prefab", ["name"] = name, ["json"] = json });
        }

        public static GameObject Spawn(string name, Vector3 position, Quaternion rotation)
        {
            if (!registered.Contains(name)) RegisterAll();
            var args = new object[] { name, position, rotation, null };
            var go = (GameObject)Net()?.GetMethod("Spawn").Invoke(null, args);
            if (go == null) throw new InvalidOperationException((string)args[3] ?? "did not spawn");
            return go;
        }

        /// Build and register all known prefabs (in order, same as on the host).
        static void RegisterAll()
        {
            if (!EditorApplication.isPlaying || Net() == null) { if (EditorApplication.isPlaying) pendingAt = EditorApplication.timeSinceStartup + 1; return; }
            foreach (var x in Saved())
            {
                var name = (string)x["name"];
                if (registered.Contains(name) || (bool)Call("Has", name)) { registered.Add(name); continue; }
                // Order matters (prefab numbers are the same for everyone): if this one isn't ready, wait and don't touch the next ones.
                if (!HotKeep.TemplateReady((string)x["json"], out var missing)) { pendingAt = EditorApplication.timeSinceStartup + 0.5; return; }
                var lost = new List<string>();
                var go = HotKeep.BuildTemplate((string)x["json"], lost);
                if (go == null) { Debug.LogWarning("[live] could not build network prefab " + name); continue; }
                go.name = name;
                var err = (string)Call("Register", go, name);
                if (err != null) { Debug.LogWarning("[live] network prefab " + name + ": " + err); pendingAt = EditorApplication.timeSinceStartup + 1; return; }
                registered.Add(name);
                foreach (var l in lost) Debug.LogWarning("[live] prefab " + name + ": could not carry over " + l);
                LiveSession.Note("network prefab \"" + name + "\" is ready");
                if (LiveSession.Active && !LiveSession.IsHost) LiveSession.Net.Send(new JObject { ["op"] = "net.prefab.ok", ["name"] = name });
            }
        }

        static readonly Dictionary<string, HashSet<int>> acks = new();
        /// Everyone in the room has registered the prefab (safe to spawn, it will appear for all).
        public static bool Ready(string name)
        {
            if (!registered.Contains(name)) return false;
            if (!LiveSession.Active || !LiveSession.IsHost) return true;
            var peers = LiveSession.Peers();
            return peers.Count == 0 || (acks.TryGetValue(name, out var a) && peers.All(a.Contains));
        }

        internal static void OnMessage(JObject m)
        {
            if ((string)m["op"] == "net.prefab.ok") { if (!acks.TryGetValue((string)m["name"], out var a)) acks[(string)m["name"]] = a = new HashSet<int>(); a.Add(LiveSession.LastFrom); return; }
            Save((string)m["name"], (string)m["json"]);
            if (EditorApplication.isPlaying) RegisterAll();
        }

        /// For a newcomer to the room: all prefabs (in the same order).
        internal static void OnJoined(int id)
        {
            foreach (var x in Saved()) LiveSession.Net.SendTo(id, new JObject { ["op"] = "net.prefab", ["name"] = x["name"], ["json"] = x["json"] });
        }
    }
}
