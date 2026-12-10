using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace FlexLab.Live
{
    /// What FlexLab AI's chats get by themselves, for an agent outside Unity (the person's own Claude Code, Claude Desktop, Cursor —
    /// connected to FlexLab's MCP address, FlexConnect): `context` (what happened in Unity since its last call, the selection),
    /// `pins` (Scene view marks), `recorder` (the flight recorder's caught clip) and `inbox` (what the person sent it from the
    /// FlexLab AI window). Built on AgentContext, ScenePins, FlightRecorder/ReplayWindow and the window's attachments.
    static class AgentExternal
    {
        public static readonly string[] Names = { "context", "pins", "recorder", "inbox" };
        /// The outside agent's own "last call" mark in AgentContext, apart from FlexLab AI's chats.
        const string Me = "external-agent";
        const string ContextAtKey = "FlexLab.Live.External.ContextAt";
        const int MaxImages = 8;

        /// On the main thread.
        public static JObject Call(string name, JObject a) => name switch
        {
            "context" => Context(),
            "pins" => Pins(a),
            "recorder" => Recorder(a),
            "inbox" => Inbox(a),
            _ => Reply("no tool " + name, true),
        };

        // ── context ──
        static JObject Context()
        {
            var sb = new StringBuilder();
            var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
            sb.Append(EditorApplication.isPlaying ? EditorApplication.isPaused ? "Unity: in Play, paused" : "Unity: in Play" : "Unity: edit mode (not in Play)");
            sb.Append(EditorApplication.isCompiling ? ", compiling scripts" : "");
            sb.Append($"; scene {(string.IsNullOrEmpty(scene.path) ? scene.name : scene.path)}{(scene.isDirty ? " (unsaved changes)" : "")}.\n");
            var said = AgentContext.For(Me);
            sb.Append(said.Length > 0 ? said : "Nothing new since your last call (no console errors from the project's scripts, no Play, no edits by the person); nothing selected.\n");
            if (ScenePins.Marks.Count > 0) sb.Append($"{ScenePins.Marks.Count} mark(s) in the Scene view — `pins` lists them.\n");
            var waiting = AgentInbox.Waiting();
            if (waiting > 0) sb.Append($"{waiting} parcel(s) from the person wait — `inbox` gives them.\n");
            var clip = FlightRecorder.ClipTime;
            if (clip > DateTime.MinValue && clip.Ticks > long.Parse(SessionState.GetString(ContextAtKey, "0"), CultureInfo.InvariantCulture))
                sb.Append($"A Replay clip was caught {Ago(clip)} — `recorder` gives it.\n");
            SessionState.SetString(ContextAtKey, DateTime.Now.Ticks.ToString(CultureInfo.InvariantCulture));
            return Reply(sb.ToString().TrimEnd(), false);
        }

        // ── pins ──
        static JObject Pins(JObject a)
        {
            var action = ((string)a["action"] ?? "list").Trim().ToLowerInvariant();
            if (action == "add") return AddMark(a);
            if (action == "clear")
            {
                var which = a["n"] != null && a["n"].Type != JTokenType.Null ? ((string)a["n"]).Trim() : null;
                if (which != null && which.StartsWith("A", StringComparison.OrdinalIgnoreCase))
                {
                    if (!int.TryParse(which.Substring(1), out var an) || !ScenePins.RemoveAgent(an)) return Reply($"no mark of yours {which} — yours now: " + (ScenePins.Agent.Count == 0 ? "none" : string.Join(", ", ScenePins.Agent.Select(x => "A" + x.n))), true);
                    return Reply($"removed your mark {which.ToUpperInvariant()}.\n" + List(), false);
                }
                if ((bool?)a["mine"] == true) { int k = ScenePins.Agent.Count; ScenePins.ClearAgent(); return Reply($"cleared your {k} mark(s); the person's stay.", false); }
                if (which != null)
                {
                    if (!int.TryParse(which, out var n)) return Reply("n: the person's mark number (2) or yours (\"A2\")", true);
                    var m = ScenePins.Marks.FirstOrDefault(x => x.n == n);
                    if (m == null) return Reply($"no mark {n} — marks now: " + (ScenePins.Marks.Count == 0 ? "none" : string.Join(", ", ScenePins.Marks.Select(ScenePins.Name))), true);
                    var gone = ScenePins.Name(m);
                    ScenePins.Remove(m);
                    return Reply($"removed {gone} (the rest are numbered again).\n" + List(), false);
                }
                int count = ScenePins.Marks.Count;
                ScenePins.Clear();
                return Reply($"cleared {count} mark(s) from the Scene view.", false);
            }
            if (action != "list") return Reply("action: \"list\" (default), \"add\" (your mark for the person) or \"clear\" (the person's: all or `n`; yours: `n:\"A2\"` or `mine:true`)", true);
            return Reply(List(), false);
        }

        static string List() => PersonList() + (ScenePins.Agent.Count == 0 ? "" : "\n\nYour marks for the person (violet A1, A2… in the Scene view):\n" +
            string.Join("\n", ScenePins.Agent.Select(m => $"A{m.n}{(string.IsNullOrEmpty(m.label) ? "" : $" \"{m.label}\"")} " +
                (m.pts.Count == 1 ? "at " + AgentText.V(m.pts[0]) : "through " + string.Join(" ", m.pts.Select(AgentText.V))) + (string.IsNullOrEmpty(m.on) ? "" : $" on \"{m.on}\""))));

        /// pins {action:"add"}: a numbered mark of the agent's in the Scene view, with a caption — "here", "this way".
        static JObject AddMark(JObject a)
        {
            var pts = new List<Vector3>(); string on = null;
            Vector3? V(JToken t) => t is JArray v && v.Count == 3 ? new Vector3((float)v[0], (float)v[1], (float)v[2]) : null;
            if (V(a["at"]) is Vector3 at) pts.Add(at);
            if (a["points"] is JArray ps) foreach (var p in ps) if (V(p) is Vector3 q) pts.Add(q);
            if ((string)a["object"] is string path && path.Length > 0)
            {
                var go = global::Hot.Find(path);
                if (!go) return Reply($"no object \"{path}\" in the open scenes", true);
                on = global::Hot.PathOf(go);
                if (pts.Count == 0)
                {   // on top of what it shows (its renderers' bounds), else its position
                    var rs = go.GetComponentsInChildren<Renderer>();
                    if (rs.Length > 0) { var b = rs[0].bounds; foreach (var r in rs) b.Encapsulate(r.bounds); pts.Add(new Vector3(b.center.x, b.max.y, b.center.z)); }
                    else pts.Add(go.transform.position);
                }
            }
            if (pts.Count == 0) return Reply("add: give `at:[x,y,z]`, `points:[[x,y,z],…]` (a line) or `object:\"Path/In/Hierarchy\"`", true);
            var m = ScenePins.AddAgent(pts, ((string)a["label"])?.Trim(), on);
            if ((bool?)a["look"] != false && SceneView.lastActiveSceneView is SceneView sv)
            {   // the Scene view turns to it, keeping its zoom
                var b = new Bounds(pts[0], Vector3.zero); foreach (var p in pts) b.Encapsulate(p);
                sv.LookAt(b.center, sv.rotation, Mathf.Max(sv.size * 0.6f, b.extents.magnitude * 1.5f, 3f));
            }
            return Reply($"placed A{m.n}{(m.label != null ? $" \"{m.label}\"" : "")} at {AgentText.V(pts[0])}{(pts.Count > 1 ? $" (a line through {pts.Count} points)" : "")}{(on != null ? $" on \"{on}\"" : "")} — the person sees it in the Scene view (violet).", false);
        }

        static string PersonList()
        {
            if (ScenePins.Marks.Count == 0)
                return "No marks in the Scene view. The person places them from the FlexLab AI window (+ → Pin / Sketch): a click puts a pin on the surface under the mouse, a drag draws a path, a loop makes an area.";
            var sb = new StringBuilder("Marks the person placed in the Scene view (world coordinates; \"pin 2\", \"the path\" in their words mean these):\n");
            foreach (var m in ScenePins.Marks)
            {
                var kind = m.sketch ? m.area ? "area" : "path" : "pin";
                var name = string.IsNullOrEmpty(m.name) ? "" : $" \"{m.name}\"";
                var on = string.IsNullOrEmpty(m.on) ? "" : $" on \"{m.on}\"" + (Find(m.on) ? "" : " (that object is gone now)");
                if (!m.sketch) { sb.Append($"{m.n}. pin{name} at {AgentText.V(m.pts[0])}{on}\n"); continue; }
                float len = 0; for (int i = 1; i < m.pts.Count; i++) len += Vector3.Distance(m.pts[i - 1], m.pts[i]);
                var pts = m.pts.Count <= 12 ? m.pts : Enumerable.Range(0, 12).Select(i => m.pts[Mathf.RoundToInt(i * (m.pts.Count - 1) / 11f)]).ToList();
                sb.Append($"{m.n}. {kind}{name}{on}, {len:0.#} m long{(m.area ? " (closed outline)" : "")}, through {string.Join(" ", pts.Select(AgentText.V))}\n");
            }
            return sb.Append("`pins {action:\"clear\"}` removes them (`n` — one).").ToString();
        }

        static bool Find(string path) { try { return global::Hot.Find(path) != null; } catch { return false; } }

        // ── recorder ──
        static JObject Recorder(JObject a)
        {
            var action = ((string)a["action"] ?? "").Trim().ToLowerInvariant();
            string head = "";
            if (action == "clip")
            {
                if (!FlightRecorder.Enabled) return Reply("Replay (the Black Box) is off on this machine (it is off by default; the \"Replay\" switch in the FlexLab window), so nothing is recorded. " +
                    "Use Hot.Shot, video or a run check instead; ask to turn it on only if the person wants a replay.", true);
                if (!FlightRecorder.Recording && !FlightRecorder.Fresh)
                {
                    bool agents = EditorApplication.isPlaying && !FlightRecorder.Wanted && SessionState.GetBool(AgentPlay.AgentPlayKey, false);
                    FlightRecorder.Wanted = EditorApplication.isPlaying;   // a Play an agent entered records from now on
                    return Reply(agents
                        ? "Recording starts now: in a Play an agent entered nothing is recorded until an agent asks. Make the moment happen, then call recorder {action:\"clip\"} again."
                        : "Nothing recorded to catch: the recorder keeps the last 20 s of Play only while the game runs (and its last seconds after it). " +
                          "Enter Play (run {play:\"on\"}) or ask the person to play, then call recorder {action:\"clip\"} right after the moment.", true);
                }
                bool wasPlaying = EditorApplication.isPlaying;
                FlightRecorder.Catch();
                head = $"Caught the last {FlightRecorder.Caught?.Count ?? 0} frames now" + (wasPlaying ? " — the game is paused, as the Clip button does; the Replay window is open for the person." : " (after Play).") + "\n\n";
            }
            else if (action.Length > 0) return Reply("action: \"clip\" (catch the last 20 s now) or none (the last caught clip)", true);
            var (files, draft, marked) = ReplayWindow.Latest();
            if (files == null && !FlightRecorder.Enabled) return Reply("Replay (the Black Box) is off on this machine (it is off by default; the \"Replay\" switch in the FlexLab window), so nothing is recorded. " +
                    "Use Hot.Shot, video or a run check instead; ask to turn it on only if the person wants a replay.", false);
            if (files == null)
                return Reply(FlightRecorder.Recording ? $"No clip caught yet. Recording now ({FlightRecorder.Span:0} s kept): recorder {{action:\"clip\"}} catches it."
                    : "No clip caught yet. The recorder runs in Play: catch with recorder {action:\"clip\"} (or the person's Clip button).", false);
            var md = files.FirstOrDefault(f => f.EndsWith(".md"));
            var sb = new StringBuilder(head);
            if (marked) sb.Append("The person marked it in Replay" + (draft.Trim().Length > 0 ? " and wrote what's wrong:\n" + draft.Trim() + "\n\n" : " (no words).\n\n"));
            else sb.Append("Not marked in Replay: the whole clip. Ask the person what's wrong if it isn't plain.\n\n");
            if (md != null) sb.Append(File.ReadAllText(md));
            var r = Reply(sb.ToString().TrimEnd(), false);
            Images(r, files.Where(f => !f.EndsWith(".md")), 1568);
            return r;
        }

        // ── inbox ──
        static JObject Inbox(JObject a)
        {
            var got = (bool?)a["again"] == true ? AgentInbox.Last() : AgentInbox.TakeNew();
            if (got.Count == 0)
                return Reply((bool?)a["again"] == true ? "No parcel yet."
                    : "No new parcel. The person sends one from Unity: menu FlexLab → FlexLab MCP (drop objects, components, assets, files, a Game view " +
                      "picture; write what to do), or the ↗ button of the FlexLab AI window. `inbox {again:true}` gives the last one again.", false);
            var sb = new StringBuilder();
            var pics = new List<string>();
            foreach (var p in got)
            {
                sb.Append($"Parcel {p.id} from the person, sent {Ago(new DateTime(p.at))}:\n");
                sb.Append(p.text.Trim().Length > 0 ? "What to do: " + p.text.Trim() + "\n" : "What to do: (no words — act on what's attached, or ask)\n");
                if (p.items.Count > 0) sb.Append("Attached:\n");
                foreach (var it in p.items) sb.Append(Item(it, pics));
                sb.Append('\n');
            }
            if (ScenePins.Marks.Count > 0) sb.Append($"Also {ScenePins.Marks.Count} mark(s) in the Scene view now — `pins` lists them.\n");
            var r = Reply(sb.ToString().TrimEnd(), false);
            Images(r, pics, 1280);
            return r;
        }

        static readonly string[] PictureExt = { ".png", ".jpg", ".jpeg" };
        public static bool IsPicture(string path) { try { return PictureExt.Contains(Path.GetExtension(path).ToLowerInvariant()); } catch { return false; } }
        static readonly string[] TextExt = { ".md", ".txt", ".json", ".log", ".cs", ".shader", ".hlsl" };
        static string Item(string it, List<string> pics)
        {
            if (ScenePins.IsRef(it)) return "- " + ScenePins.Info(it) + "\n";
            if (LiveAgent.IsObjectRef(it))
            {
                var line = "- " + LiveAgent.AttachInfo(it) + "\n";
                // a whole object: its own scripts' values now (a component carries its own already)
                var f = it.Substring(4).Split('|');
                var id = f[1].Split(new[] { "@@" }, StringSplitOptions.None).ElementAtOrDefault(1);
                if (f.Length <= 4 && int.TryParse(id, out var iid) && global::Hot.Obj(iid) is GameObject g && g)
                    foreach (var c in g.GetComponents<MonoBehaviour>().Where(c => c && MonoScript.FromMonoBehaviour(c) is MonoScript ms && AssetDatabase.GetAssetPath(ms).StartsWith("Assets/")).Take(4))
                        if (AgentContext.Fields(c, 14).ToList() is { Count: > 0 } fs) line += $"  {c.GetType().Name}: {string.Join("; ", fs)}\n";
                return line;
            }
            var ext = Path.GetExtension(it).ToLowerInvariant();
            if (File.Exists(it) && PictureExt.Contains(ext)) { pics.Add(it); return $"- picture {it} (shown below)\n"; }
            if (File.Exists(it) && TextExt.Contains(ext) && !it.Replace('\\', '/').Contains("/Assets/") && !it.StartsWith("Assets/"))
            {
                // only the start is read: a big log would hang the editor
                long size = new FileInfo(it).Length; string t;
                using (var r = new StreamReader(it)) { var buf = new char[12000]; int n = r.ReadBlock(buf, 0, buf.Length); t = new string(buf, 0, n); }
                return $"- file {it}:\n" + (size > t.Length ? t + $"\n… (cut, {size / 1024} KB in all — read the file)" : t).TrimEnd() + "\n";
            }
            return "- " + LiveAgent.AttachInfo(it) + "\n";
        }

        // ── shared ──
        static JObject Reply(string text, bool error) => new()
        {
            ["content"] = new JArray { new JObject { ["type"] = "text", ["text"] = text } },
            ["isError"] = error,
        };

        static void Images(JObject r, IEnumerable<string> files, int max)
        {
            var list = files.Where(File.Exists).ToList();
            foreach (var f in list.Take(MaxImages))
                if (AgentMcp.Jpg64(f, max) is string b64) ((JArray)r["content"]).Add(new JObject { ["type"] = "image", ["data"] = b64, ["mimeType"] = "image/jpeg" });
            if (list.Count > MaxImages) ((JArray)r["content"]).Add(new JObject { ["type"] = "text", ["text"] = $"({list.Count - MaxImages} more picture(s) not shown: " + string.Join(", ", list.Skip(MaxImages)) + ")" });
        }

        static string Ago(DateTime t)
        {
            var s = (DateTime.Now - t).TotalSeconds;
            return s < 60 ? $"{s:0} s ago" : s < 3600 ? $"{s / 60:0} min ago" : $"at {t:HH:mm}";
        }
    }

    /// Parcels the person sends from the FlexLab AI window to their outside agent: words ("what to do") and the attachments as the
    /// window holds them (object refs, asset paths, pictures, Replay files). Kept in Library/FlexLabLive/inbox (not in git); the
    /// files that may go away (pasted pictures, Replay sends) are copied in. `inbox` gives the new ones and marks them taken.
    public static class AgentInbox
    {
        public class Parcel { public string id; public long at; public string text = ""; public List<string> items = new(); public bool taken; public string to; }
        static string Dir => Path.Combine("Library", "FlexLabLive", "inbox");
        static string File_ => Path.Combine(Dir, "inbox.json");
        public const string Phrase = "Pick up my FlexLab parcel (flexlab inbox)";
        public static event Action Changed;

        static List<Parcel> Load()
        {
            try { return File.Exists(File_) ? JsonConvert.DeserializeObject<List<Parcel>>(File.ReadAllText(File_)) ?? new() : new(); }
            catch { return new(); }
        }
        static void Save(List<Parcel> all)
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(File_, JsonConvert.SerializeObject(all, Formatting.Indented));
            Changed?.Invoke();
        }

        /// A new parcel; without `to` the phrase for the agent's chat goes to the clipboard. Returns its number.
        public static string Send(string text, IEnumerable<string> items, string to = null)
        {
            var all = Load();
            var id = ((all.Select(p => int.TryParse(p.id, out var n) ? n : 0).DefaultIfEmpty(0).Max()) + 1).ToString(CultureInfo.InvariantCulture);
            var mine = Path.Combine(Dir, id);
            var kept = new List<string>();
            foreach (var it in items.Distinct())
            {
                var item = it;
                try
                {   // files outside the project's assets (pasted pictures, Replay sends, Finder files) are copied: those folders are pruned
                    if (!ScenePins.IsRef(it) && !LiveAgent.IsObjectRef(it) && File.Exists(it) && !it.StartsWith("Assets/") && !it.StartsWith("Packages/") && new FileInfo(it).Length < 16 << 20)
                    {
                        Directory.CreateDirectory(mine);
                        var copy = Path.Combine(mine, Path.GetFileName(it));
                        if (File.Exists(copy)) copy = Path.Combine(mine, kept.Count + "_" + Path.GetFileName(it));
                        File.Copy(it, copy, true);
                        item = Path.GetFullPath(copy);
                    }
                }
                catch { item = it; }
                kept.Add(item);
            }
            all.Add(new Parcel { id = id, at = DateTime.Now.Ticks, text = text ?? "", items = kept, to = to, taken = to != null && kept.Count == 0 });
            // the last 20 stay
            foreach (var old in all.Take(Math.Max(0, all.Count - 20)).ToList())
            {
                all.Remove(old);
                try { var d = Path.Combine(Dir, old.id); if (Directory.Exists(d)) Directory.Delete(d, true); } catch { }
            }
            Save(all);
            if (to == null) EditorGUIUtility.systemCopyBuffer = Phrase;
            return id;
        }

        /// The message for any agent's chat, on the clipboard: the text, each attachment as a line, and the parcel for the `inbox` tool
        /// (pictures, components' fields). Returns the parcel's number ("" when nothing is attached: the text alone is copied).
        public static string Copy(string text, List<string> items)
        {
            var msg = new System.Text.StringBuilder(text?.Trim() ?? "");
            string id = "";
            if (items.Count > 0)
            {
                id = Send(text, items, "clipboard");
                var all = Load(); var mine = all.FirstOrDefault(p => p.id == id); if (mine != null) { mine.to = null; Save(all); }
                msg.Append(msg.Length > 0 ? "\n\n" : "").Append($"[From Unity — FlexLab parcel {id}, {items.Count} attached:]\n");
                foreach (var it in mine?.items ?? items) msg.Append("- ").Append(LiveAgent.AttachInfo(it)).Append('\n');
                msg.Append("The flexlab `inbox` tool shows all of it (pictures, components' fields); files and pictures above also open by their path (project folder: " + System.IO.Path.GetFullPath(".") + ").");
            }
            EditorGUIUtility.systemCopyBuffer = msg.ToString();
            return id;
        }

        /// Every parcel, the newest first (the Send window's history).
        public static List<Parcel> All() { var all = Load(); all.Reverse(); return all; }

        public static int Waiting() => Load().Count(p => !p.taken);

        public static List<Parcel> TakeNew()
        {
            var all = Load();
            var fresh = all.Where(p => !p.taken).ToList();
            if (fresh.Count == 0) return fresh;
            foreach (var p in fresh) p.taken = true;
            Save(all);
            return fresh;
        }

        public static List<Parcel> Last() { var all = Load(); return all.Skip(Math.Max(0, all.Count - 1)).ToList(); }
    }
}
