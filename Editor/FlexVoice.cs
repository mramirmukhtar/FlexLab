using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
using static FlexLab.Live.FlexUI;

namespace FlexLab.Live
{
    /// Voice chat of the FlexLab room: everyone hears everyone, not by distance. The sound goes straight between
    /// teammates (WebRTC in the hidden Chrome — Opus, echo cancellation); the room only introduces them. Mute the mic,
    /// mute everyone's sound, or talk only while holding a key (walkie-talkie). In the corner of the Scene view: who is in the
    /// room and who is talking right now.
    [InitializeOnLoad]
    public static class FlexVoice
    {
        public static bool Enabled { get => EditorPrefs.GetBool("FlexLab.Live.Voice", true); set { EditorPrefs.SetBool("FlexLab.Live.Voice", value); Changed?.Invoke(); } }
        public static bool Muted { get => EditorPrefs.GetBool("FlexLab.Live.VoiceMuted", false); set { EditorPrefs.SetBool("FlexLab.Live.VoiceMuted", value); Push(); } }
        public static bool Deafened { get => EditorPrefs.GetBool("FlexLab.Live.VoiceDeaf", false); set { EditorPrefs.SetBool("FlexLab.Live.VoiceDeaf", value); Push(); } }
        /// Walkie-talkie: the mic is on only while the key is held.
        public static bool PushToTalk { get => EditorPrefs.GetBool("FlexLab.Live.VoicePtt", false); set { EditorPrefs.SetBool("FlexLab.Live.VoicePtt", value); Push(); } }
        public static KeyCode TalkKey => KeyCode.BackQuote;   // ` (left of 1): free in Unity, easy to hold

        public class Person { public int id; public string name; public bool inVoice, muted, speaking; public double seen; }
        static readonly Dictionary<int, Person> people = new();
        /// Everyone in the room (you first), with voice state.
        public static List<Person> People => people.Values.OrderBy(p => p.id == myId ? -1 : p.id).ToList();
        public static string Status { get; private set; } = "";
        public static event Action Changed;

        static bool joined, held; static int myId = -1; static double nextTick, nextHello; static string lastPeers = "";

        static FlexVoice()
        {
            EditorApplication.update += Tick;
            FlexDictation.FromPage += OnPage;
            SceneView.duringSceneGui += Overlay;
            // the walkie-talkie key, held anywhere in Unity
            var f = typeof(EditorApplication).GetField("globalEventHandler", BindingFlags.Static | BindingFlags.NonPublic);
            if (f != null) { var d = (EditorApplication.CallbackFunction)f.GetValue(null); d -= OnKey; d += OnKey; f.SetValue(null, d); }
        }

        static void OnKey()
        {
            var e = Event.current;
            if (e == null || !joined || !PushToTalk || e.keyCode != TalkKey || EditorGUIUtility.editingTextField) return;
            if (e.rawType == EventType.KeyDown && !held) { held = true; Push(); }
            else if (e.rawType == EventType.KeyUp && held) { held = false; Push(); }
        }

        // while you dictate into FlexLab AI (the chat mic) the room doesn't hear you
        static bool Talking => !Muted && !dictating && (!PushToTalk || held);
        static bool dictating;

        static void Tick()
        {
            var now = EditorApplication.timeSinceStartup;
            if (now < nextTick) return;
            nextTick = now + 0.25;
            if (held && !UnityEditorInternal.InternalEditorUtility.isApplicationActive) { held = false; Push(); }   // Unity lost focus while holding
            if (dictating != FlexDictation.Active) { dictating = FlexDictation.Active; Push(); }
            // never in batchmode: test editors on one machine would open mics and echo each other
            bool want = Enabled && !Application.isBatchMode && Environment.GetEnvironmentVariable("FLEXLAB_NO_VOICE") != "1" && LiveSession.Active && LiveSession.Net != null;
            if (want && !joined && EditorApplication.timeSinceStartup > retryAt) Join();
            else if (!want && joined) Leave();
            if (!joined) return;
            FlexDictation.EnsureBrowser();
            // who is in the room (names from the room; voice state from their announcements)
            foreach (var id in LiveSession.Peers().Append(myId))
                if (!people.TryGetValue(id, out var p)) people[id] = new Person { id = id, name = LiveSession.NameOf(id) };
                else p.name = id == myId ? LiveSession.Name : LiveSession.NameOf(id);
            var present = new HashSet<int>(LiveSession.Peers().Append(myId));
            foreach (var gone in people.Keys.Where(k => !present.Contains(k)).ToList()) people.Remove(gone);
            if (now > nextHello) { nextHello = now + 3; Announce(); }   // also tells late joiners we're here
            var ids = people.Values.Where(p => p.inVoice && p.id != myId).Select(p => p.id).OrderBy(x => x).ToList();
            var key = string.Join(",", ids);
            if (key != lastPeers) { lastPeers = key; FlexDictation.ToPage(new JObject { ["type"] = "peers", ["ids"] = new JArray(ids) }); }
        }

        static double retryAt;
        static void Join()
        {
            myId = LiveSession.Net.MyId; joined = true; lastPeers = ""; Status = "connecting…";
            if (!FlexDictation.EnsureBrowser()) { Status = "voice needs Google Chrome or Microsoft Edge"; joined = false; retryAt = EditorApplication.timeSinceStartup + 30; return; }
            people[myId] = new Person { id = myId, name = LiveSession.Name, inVoice = true };
            SendJoin();
            Announce();
            Changed?.Invoke();
        }
        static void SendJoin()
        {
            FlexDictation.ToPage(new JObject { ["type"] = "join", ["me"] = myId });
            FlexDictation.ToPage(new JObject { ["type"] = "mute", ["on"] = Muted });
            FlexDictation.ToPage(new JObject { ["type"] = "talk", ["on"] = !dictating && (!PushToTalk || held) });
            FlexDictation.ToPage(new JObject { ["type"] = "deaf", ["on"] = Deafened });
            lastPeers = "";
        }

        static void Leave()
        {
            joined = false;
            FlexDictation.ToPage(new JObject { ["type"] = "leave" });
            if (LiveSession.Net != null) LiveSession.Net.Send(new JObject { ["op"] = "voice.state", ["inVoice"] = false });
            people.Clear(); Status = ""; Changed?.Invoke();
        }

        /// Mute / deafen / walkie-talkie changed — tell the page and the room.
        static void Push()
        {
            if (joined)
            {
                FlexDictation.ToPage(new JObject { ["type"] = "mute", ["on"] = Muted });
                FlexDictation.ToPage(new JObject { ["type"] = "talk", ["on"] = !dictating && (!PushToTalk || held) });
                FlexDictation.ToPage(new JObject { ["type"] = "deaf", ["on"] = Deafened });
                Announce();
            }
            if (people.TryGetValue(myId, out var me)) me.muted = !Talking;
            Changed?.Invoke(); SceneView.RepaintAll();
        }

        static void Announce()
        {
            if (LiveSession.Net == null) return;
            LiveSession.Net.Send(new JObject { ["op"] = "voice.state", ["inVoice"] = joined, ["muted"] = !Talking, ["name"] = LiveSession.Name });
        }

        /// Room messages: someone's voice state; a WebRTC signal for me.
        internal static void OnNet(int from, JObject m)
        {
            if ((string)m["op"] == "voice.state")
            {
                if (!people.TryGetValue(from, out var p)) people[from] = p = new Person { id = from, name = LiveSession.NameOf(from) };
                p.inVoice = (bool?)m["inVoice"] == true; p.muted = (bool?)m["muted"] == true; p.seen = EditorApplication.timeSinceStartup;
                if (!p.inVoice) p.speaking = false;
                Changed?.Invoke(); SceneView.RepaintAll();
            }
            else if ((string)m["op"] == "voice.a" && joined && from != myId)
                FlexDictation.ToPage(new JObject { ["type"] = "vin", ["from"] = from, ["d"] = m["d"], ["sr"] = m["sr"], ["ch"] = m["ch"] });
            else if ((string)m["op"] == "voice.sig" && joined && (int?)m["to"] == myId)
                FlexDictation.ToPage(new JObject { ["type"] = "signal", ["from"] = from, ["data"] = m["data"] });
        }

        /// Messages from the page: signals to send, who is speaking, errors.
        static void OnPage(JObject m)
        {
            switch ((string)m["type"])
            {
                case "hello": if (joined) SendJoin(); break;   // the page (re)loaded — tell it again
                case "joined": Status = ""; Changed?.Invoke(); break;
                case "error": Status = "voice: " + (string)m["text"]; Changed?.Invoke(); break;
                case "vframes":   // voice through the room (the direct link to someone didn't come up): to everyone, ephemeral
                    if (joined && LiveSession.Net != null)
                        LiveSession.Net.Send(new JObject { ["op"] = "voice.a", ["d"] = m["d"], ["sr"] = m["sr"], ["ch"] = m["ch"] });
                    break;
                case "signal":
                    if (joined && LiveSession.Net != null)
                        LiveSession.Net.Send(new JObject { ["op"] = "voice.sig", ["to"] = m["to"], ["data"] = m["data"] });
                    break;
                case "speaking":
                    if (m["who"] is JObject who)
                        foreach (var kv in who)
                            if (int.TryParse(kv.Key, out var id) && people.TryGetValue(id, out var p)) p.speaking = (bool)kv.Value;
                    Changed?.Invoke(); SceneView.RepaintAll();
                    break;
            }
        }

        // ── the corner of the Scene view: one quiet row — your mic, then a small circle per person ──
        // green ring = talking, red mark = mic off, faded = no voice; hover — the name. Right-click the mic: sound off, walkie-talkie.
        static void Overlay(SceneView view)
        {
            if (!joined || people.Count == 0) return;
            Init();
            Handles.BeginGUI();
            var e = Event.current;
            var list = People;
            const float d = 22, gap = 5;
            var vp = view.cameraViewport;
            float w = d + 8 + (list.Count - 1) * (d + gap) + 6;
            var r = new Rect(vp.width - w - 10, vp.height - d - 22, w, d + 10);
            Box(r, new Color(bg.r, bg.g, bg.b, 0.78f), (d + 10) / 2);

            // your mic
            var mic = new Rect(r.x + 5, r.y + 5, d, d);
            bool live = Talking, hov = Over(mic);
            Box(mic, Muted ? new Color(errText.r, errText.g, errText.b, 0.25f) : live ? new Color(accent.r, accent.g, accent.b, hov ? 1 : 0.9f) : (hov ? sel : hover), d / 2);
            IconMic(mic, Muted ? errText : live ? Color.white : muted);
            if (Muted) Slash(mic, errText);
            if (Deafened) Box(new Rect(mic.xMax - 7, mic.y - 1, 8, 8), errText, 4);   // you hear nobody
            var tip = Muted ? "Mic off — click to talk" : dictating ? "Off while you dictate to FlexLab AI" : PushToTalk ? (held ? "Talking (holding `)" : "Walkie-talkie: hold ` to talk") : "Mic on — click to mute";
            GUI.Label(mic, new GUIContent("", tip + (Deafened ? " · sound off" : "") + "\nRight-click: more"));
            if (e.type == EventType.MouseDown && mic.Contains(e.mousePosition))
            {
                if (e.button == 1) Menu(); else Muted = !Muted;
                e.Use();
            }

            // people
            float x = mic.xMax + 8;
            foreach (var p in list.Where(p => p.id != myId))
            {
                var c = new Rect(x, r.y + 5, d, d);
                bool talk = p.speaking && !p.muted && !Deafened;
                if (talk) { float a = 0.5f + 0.5f * Mathf.Sin((float)EditorApplication.timeSinceStartup * 10); Box(new Rect(c.x - 2.5f, c.y - 2.5f, d + 5, d + 5), new Color(0.42f, 0.76f, 0.48f, 0.55f + 0.45f * a), (d + 5) / 2); }
                var col = Tint(p.name); if (!p.inVoice) col.a = 0.35f;
                Box(c, col, d / 2);
                var st = new GUIStyle(sBtn) { fontSize = 11, normal = { textColor = new Color(1, 1, 1, p.inVoice ? 0.95f : 0.5f) } };
                GUI.Label(c, (string.IsNullOrEmpty(p.name) ? "?" : p.name.Substring(0, 1).ToUpperInvariant()), st);
                if (p.inVoice && p.muted) { Box(new Rect(c.xMax - 7, c.yMax - 7, 8, 8), bg, 4); Box(new Rect(c.xMax - 6, c.yMax - 6, 6, 6), errText, 3); }
                GUI.Label(c, new GUIContent("", p.name + (p.id == 0 ? " · host" : "") + (!p.inVoice ? " · no voice" : p.muted ? " · mic off" : talk ? " · talking" : "")));
                x += d + gap;
            }
            if (Status.Length > 0) GUI.Label(new Rect(r.x - 200, r.y + 8, 194, 16), Status, new GUIStyle(sSideSub) { alignment = TextAnchor.MiddleRight, normal = { textColor = errText } });
            Handles.EndGUI();
            if (list.Any(p => p.speaking)) view.Repaint();
        }

        static void Menu()
        {
            var m = new GenericMenu();
            m.AddItem(new GUIContent("Mute my mic"), Muted, () => Muted = !Muted);
            m.AddItem(new GUIContent("Mute everyone's sound"), Deafened, () => Deafened = !Deafened);
            m.AddItem(new GUIContent("Walkie-talkie (hold ` to talk)"), PushToTalk, () => PushToTalk = !PushToTalk);
            m.ShowAsContext();
        }

        /// A soft color per person (the same name — the same color).
        static Color Tint(string name)
        {
            uint h = 2166136261; foreach (var ch in name ?? "") { h ^= ch; h *= 16777619; }
            return Color.HSVToRGB((h % 360) / 360f, 0.38f, 0.62f);
        }
        static void Slash(Rect r, Color c)
        {
            for (int i = -7; i <= 7; i++) Box(new Rect(r.center.x + i - 0.9f, r.center.y - i - 0.9f, 1.8f, 1.8f), c, 0.9f);
        }
    }
}
