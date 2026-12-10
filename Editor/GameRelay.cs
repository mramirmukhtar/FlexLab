using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace FlexLab.Live
{
    /// Play together wherever the room works (the LAN or a room link over the internet): the game's own network traffic
    /// (FishNet over UDP) rides the room connection. A guest's game connects to 127.0.0.1:<local port> (FLEXLAB_JOIN);
    /// FlexLab carries each datagram to the host, where it goes to the host game's port from one socket per guest, and back.
    /// Datagrams are handled on the network threads and never logged; the game's own protocol does the rest (resends, order).
    [InitializeOnLoad]
    public static class GameRelay
    {
        const string PortKey = "FlexLab.Live.RelayPort";
        /// Host: the port the host's game listens on (set when its server is up), 0 = not playing.
        public static volatile int HostGamePort;

        static UdpClient local;                 // guest: the game talks to this
        static volatile IPEndPoint gameClient;  // guest: where the game's client socket is
        static readonly ConcurrentDictionary<int, UdpClient> toGame = new();   // host: one socket per guest → the host's game

        static GameRelay()
        {
            LiveNet.Udp = OnFrame;
            // entering Play reloads scripts and closes the guest's socket: open it again on the same port, before the game starts
            var port = SessionState.GetInt(PortKey, 0);
            if (port > 0) OpenLocal(port);
            AssemblyReloadEvents.beforeAssemblyReload += CloseAll;
            EditorApplication.quitting += CloseAll;
        }

        /// Guest, before Play: the address the game connects to ("127.0.0.1:port"), the same port across the script reload.
        public static string GuestAddress()
        {
            var port = SessionState.GetInt(PortKey, 0);
            if (port == 0)
            {
                using (var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0))) port = ((IPEndPoint)probe.Client.LocalEndPoint).Port;
                SessionState.SetInt(PortKey, port);
            }
            if (local == null) OpenLocal(port);
            return "127.0.0.1:" + port;
        }

        /// Guest left Play.
        public static void StopGuest() { SessionState.EraseInt(PortKey); try { local?.Close(); } catch { } local = null; gameClient = null; }

        /// Host left Play / a guest left the room.
        public static void StopHost() { HostGamePort = 0; foreach (var id in toGame.Keys) Drop(id); }
        public static void Drop(int peer) { if (toGame.TryRemove(peer, out var u)) try { u.Close(); } catch { } }

        static void CloseAll() { try { local?.Close(); } catch { } local = null; foreach (var id in toGame.Keys) Drop(id); }

        static void OpenLocal(int port)
        {
            try { local = new UdpClient(new IPEndPoint(IPAddress.Loopback, port)); }
            catch (Exception e) { FlexLog.LogWarning($"[live] play together: port {port} is busy ({e.Message})"); return; }
            var u = local;
            new Thread(() =>
            {
                var from = new IPEndPoint(IPAddress.Any, 0);
                while (true)
                {
                    byte[] d;
                    try { d = u.Receive(ref from); } catch (SocketException) { continue; } catch { return; }   // a refused send (game not up yet) / closed
                    gameClient = from;
                    LiveSession.Net?.SendUdp(0, d);
                }
            }) { IsBackground = true, Name = "FlexLab relay (guest)" }.Start();
        }

        /// A datagram from the room (network thread): guest → to my game; host → from that guest to my game.
        static void OnFrame(int from, JObject m)
        {
            var d = Convert.FromBase64String((string)m["d"]);
            var net = LiveSession.Net;
            if (net == null) return;
            if (!net.IsHost)
            {
                var u = local; var to = gameClient;
                if (u != null && to != null) try { u.Send(d, d.Length, to); } catch { }
                return;
            }
            if (!toGame.TryGetValue(from, out var g))
            {
                var port = HostGamePort;
                if (port == 0) return;   // my game isn't up yet: its client retries
                g = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
                g.Connect(IPAddress.Loopback, port);
                if (!toGame.TryAdd(from, g)) { g.Close(); toGame.TryGetValue(from, out g); }
                else
                {
                    var mine = g; int peer = from;
                    new Thread(() =>
                    {
                        var any = new IPEndPoint(IPAddress.Any, 0);
                        while (true)
                        {
                            byte[] r;
                            try { r = mine.Receive(ref any); } catch (SocketException) { if (!toGame.ContainsKey(peer)) return; continue; } catch { return; }
                            LiveSession.Net?.SendUdp(peer, r);
                        }
                    }) { IsBackground = true, Name = "FlexLab relay (host)" }.Start();
                }
            }
            try { g?.Send(d, d.Length); } catch { }
        }
    }
}
