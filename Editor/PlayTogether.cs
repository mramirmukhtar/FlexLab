using System;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace FlexLab.Live
{
    /// "Play together": the room host enters Play and its game becomes the game's network host (FishNet); everyone else in the room
    /// enters Play on their own and connects to it as clients, playing as game characters, while code/data edits go through the room.
    /// The game gets the address via the environment variable FLEXLAB_JOIN="127.0.0.1:port" — FlexLab's relay (GameRelay), which carries
    /// the game's traffic through the room (the LAN or a room link alike). If the game hosts by itself in the editor,
    /// it should join as a client when FLEXLAB_JOIN is set (3 lines, README). If the game doesn't start networking itself, FlexLab connects a client.
    [InitializeOnLoad]
    public static class PlayTogether
    {
        public static bool Enabled { get => EditorPrefs.GetBool("FlexLab.Live.PlayTogether", true); set => EditorPrefs.SetBool("FlexLab.Live.PlayTogether", value); }
        public const string EnvJoin = "FLEXLAB_JOIN";
        const string HostGameKey = "FlexLab.Live.HostGame", JoinedKey = "FlexLab.Live.JoinedTogether";
        public static string Status { get; private set; } = "";

        static double hostSince, guestSince, nextLook; static bool announced;

        static PlayTogether()
        {
            EditorApplication.playModeStateChanged += OnPlay;
            EditorApplication.update += Tick;
        }

        /// Address of the host's game to join ("address:port"), or empty.
        public static string HostGame => SessionState.GetString(HostGameKey, "");

        static void OnPlay(PlayModeStateChange s)
        {
            if (s == PlayModeStateChange.ExitingEditMode)
            {
                // A guest enters Play on their own while the host is playing: join the host too.
                bool join = Enabled && LiveSession.Active && !LiveSession.IsHost && HostGame.Length > 0;
                // the game connects to FlexLab's relay here, which carries it through the room — the LAN or a room link alike
                Environment.SetEnvironmentVariable(EnvJoin, join ? GameRelay.GuestAddress() : null);
                SessionState.SetBool(JoinedKey, join);
            }
            if (s == PlayModeStateChange.EnteredPlayMode) { hostSince = guestSince = EditorApplication.timeSinceStartup; announced = false; }
            if (s == PlayModeStateChange.ExitingPlayMode)
            {
                if (announced && LiveSession.Active && LiveSession.IsHost) LiveSession.Net.Send(new JObject { ["op"] = "play.stop" });
                announced = false;
                GameRelay.StopHost(); GameRelay.StopGuest();
                Environment.SetEnvironmentVariable(EnvJoin, null);
                SessionState.SetBool(JoinedKey, false);
            }
        }

        internal static void OnMessage(int from, JObject m)
        {
            if (!Enabled || LiveSession.IsHost) return;
            if ((string)m["op"] == "play.start")
            {
                var game = "host:" + (int)m["port"];
                SessionState.SetString(HostGameKey, game);
                Status = "host is playing — joining their game";
                LiveSession.Note("▶ " + Status);
                if (!EditorApplication.isPlayingOrWillChangePlaymode)   // not while someone types in the chat: it freezes Unity
                    TypingHold.When(() => { if (HostGame.Length > 0 && !EditorApplication.isPlayingOrWillChangePlaymode) EditorApplication.EnterPlaymode(); });
                else if (EditorApplication.isPlaying && !SessionState.GetBool(JoinedKey, false))
                {   // already playing (the host's server came up later): join now — FlexLab connects the game's client if it doesn't by itself
                    Environment.SetEnvironmentVariable(EnvJoin, GameRelay.GuestAddress());
                    SessionState.SetBool(JoinedKey, true); guestSince = EditorApplication.timeSinceStartup;
                }
            }
            else if ((string)m["op"] == "play.stop")
            {
                SessionState.SetString(HostGameKey, "");
                Status = "host left Play";
                LiveSession.Note("■ host left Play, leaving too");
                TypingHold.When(() => { if (EditorApplication.isPlaying && SessionState.GetBool(JoinedKey, false)) EditorApplication.ExitPlaymode(); });
            }
        }

        /// Tell a newcomer to the room that the host is already playing.
        internal static void OnJoined(int id)
        {
            if (Enabled && announced && LiveSession.IsHost && EditorApplication.isPlaying && GamePort(out var port))
                LiveSession.Net.SendTo(id, new JObject { ["op"] = "play.start", ["port"] = port });
        }

        static void Tick()
        {
            if (!Enabled || !EditorApplication.isPlaying || !LiveSession.Active) return;
            var now = EditorApplication.timeSinceStartup;
            if (LiveSession.IsHost)
            {
                // Host: whenever the game server comes up (right away, or later from the game's own menu), call the others;
                // when it goes down (back to the menu), let them go. Looked up twice a second, not every frame.
                if (now < nextLook) return;
                nextLook = now + 0.5;
                bool up = ServerStarted();
                if (announced && !up)
                {
                    announced = false; GameRelay.StopHost();
                    Status = "host game stopped"; LiveSession.Note("■ " + Status);
                    LiveSession.Net.Send(new JObject { ["op"] = "play.stop" });
                    return;
                }
                if (announced || !up) return;
                if (!GamePort(out var port)) return;
                announced = true;
                GameRelay.HostGamePort = port;   // guests' game traffic arrives through the room and goes here
                Status = $"host game is up (port {port}), calling the others";
                LiveSession.Note("▶ " + Status);
                LiveSession.Net.Send(new JObject { ["op"] = "play.start", ["port"] = port });
                return;
            }
            // Guest: the game didn't connect by itself within 6 s, connect a FishNet client directly.
            if (!SessionState.GetBool(JoinedKey, false) || guestSince < 0 || now - guestSince < 6) return;
            guestSince = -1;
            if (ClientStarted()) { Status = "in the host's game"; return; }
            if (ServerStarted())
            {
                Status = "the game became a host by itself and didn't join the room host. It needs to join via FLEXLAB_JOIN (README, \"Play together\")";
                FlexLog.LogWarning("[live] " + Status);
                return;
            }
            var game = GameRelay.GuestAddress(); var i = game.LastIndexOf(':');
            if (i > 0 && ushort.TryParse(game.Substring(i + 1), out var p) && Connect(game.Substring(0, i), p)) Status = "connected a FishNet client to the host's game";
        }

        // ── FishNet via reflection (the package doesn't depend on FishNet) ──
        static Type T(string full) => AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType(full, false)).FirstOrDefault(t => t != null);
        static object Nm() { var t = T("FishNet.Managing.NetworkManager"); return t == null ? null : Object.FindFirstObjectByType(t); }
        static bool Flag(object o, string p) => o != null && o.GetType().GetProperty(p)?.GetValue(o) is true;
        static bool ServerStarted() => Flag(Nm(), "IsServerStarted");
        static bool ClientStarted() => Flag(Nm(), "IsClientStarted");

        static Object Tugboat() { var t = T("FishNet.Transporting.Tugboat.Tugboat"); return t == null ? null : Object.FindFirstObjectByType(t); }

        static bool GamePort(out int port)
        {
            port = 0;
            var tb = Tugboat();
            if (tb == null) return false;
            try { port = Convert.ToInt32(tb.GetType().GetMethod("GetPort", Type.EmptyTypes).Invoke(tb, null)); return port > 0; } catch { return false; }
        }

        static bool Connect(string address, ushort port)
        {
            try
            {
                var nm = Nm(); var tb = Tugboat();
                if (nm == null || tb == null) return false;
                tb.GetType().GetMethod("SetClientAddress").Invoke(tb, new object[] { address });
                tb.GetType().GetMethod("SetPort").Invoke(tb, new object[] { port });
                var cm = nm.GetType().GetProperty("ClientManager").GetValue(nm);
                var start = cm.GetType().GetMethods().First(m => m.Name == "StartConnection" && m.GetParameters().Length == 0);
                return start.Invoke(cm, null) is true;
            }
            catch (Exception e) { FlexLog.LogWarning("[live] could not connect a client to the host's game: " + e.Message); return false; }
        }
    }
}
