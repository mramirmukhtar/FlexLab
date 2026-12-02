using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using FlexLab.Live.Hot;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace FlexLab.Live
{
    /// What the probe line `pausepoint` puts into a game script (in memory only) calls. Public: hot-compiled game code calls it.
    public static class PausePoints
    {
        /// Per probe slot: is it still waiting. The probe line reads this before anything else, so a finished probe costs one array read.
        public static readonly bool[] Armed = new bool[64];
        public static void Hit(int slot, object[] values) => AgentProbePoint.Hit(slot, values);
        public static void Failed(int slot, Exception e) => AgentProbePoint.Failed(slot, e);
    }

    /// The `pausepoint` tool: a probe at a line of a game script in Play. The file's text with one probe line before that statement is
    /// hot-applied from memory (HotReload.ApplyInMemory — never written to disk); when the game reaches it, the locals, parameters, `this`'s
    /// fields, watch values, call path and frame are captured; after `hits` hits (or the timeout) the file's own text is applied again.
    static class AgentProbePoint
    {
        sealed class Point
        {
            public int Slot, AskedLine, Line, Want = 1, Count;
            public string Rel, Statement, Member, Condition, Run, State = "setting", FirstError, RemoveNote;   // armed once its text is applied
            public string[] Watch, Names, Kinds, Notes;
            public bool Pause;
            public float Timeout = 20, ArmedGame;
            public double ArmedWall;
            public int Errors;
            public readonly List<string> Hits = new();
            public Dictionary<string, string> First;
            public readonly TaskCompletionSource<bool> Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public bool Removing;
        }

        static readonly Dictionary<int, Point> points = new();
        static readonly List<Point> recent = new();
        static readonly Dictionary<string, string> fileText = new();   // file → the probed text applied now
        static bool ticking;

        static Task<T> OnMain<T>(Func<T> f) => AgentMcp.OnMain(f);

        public static async Task<(string text, bool error)> Run(JObject a)
        {
            var action = ((string)a["action"] ?? "set").Trim().ToLowerInvariant();
            if (action == "list") return (await OnMain(() => ListText((int?)a["id"])), false);
            if (action == "clear")
            {
                var all = await OnMain(() => { var ps = points.Values.Where(p => a["id"] == null || p.Slot + 1 == (int)a["id"]).ToList(); foreach (var p in ps) End(p, "cleared"); return ps; });
                await Task.WhenAny(Task.WhenAll(all.Select(p => p.Finished.Task)), Task.Delay(30000)).ConfigureAwait(false);
                return (all.Count == 0 ? "no pause points were set" : "cleared " + string.Join(", ", all.Select(p => $"#{p.Slot + 1} ({Path.GetFileName(p.Rel)}:{p.Line})")) + " — the game runs the files' own code again", false);
            }
            var file = (string)a["file"];
            var line = (int?)a["line"] ?? 0;
            if (string.IsNullOrWhiteSpace(file) || line <= 0) return ("give file (an Assets/… script or its name) and line", true);

            // set it up on the main thread: the file, the probe text, the apply
            var setup = await OnMain(() => Prepare(a, file, line));
            if (setup.error != null) return (setup.error, true);
            var p0 = setup.point;
            var applied = await Apply(p0.Rel, setup.text, true).ConfigureAwait(false);
            if (applied != null)
            {
                await OnMain(() => { points.Remove(p0.Slot); fileText.Remove(p0.Rel); RebuildText(p0.Rel, out var t); if (t != null) fileText[p0.Rel] = t; return true; });
                return ($"pause point not set: the probed {Path.GetFileName(p0.Rel)} didn't hot-apply — {applied}", true);
            }
            var check = await OnMain(() =>
            {
                p0.State = "armed"; p0.ArmedGame = Time.time; p0.ArmedWall = EditorApplication.timeSinceStartup;
                PausePoints.Armed[p0.Slot] = true;
                StartTicking();
                // the Play FlexLab AI entered stands paused between its checks: a probe needs the game running
                if (EditorApplication.isPaused && (SessionState.GetBool(PausedKey, false) || !string.IsNullOrEmpty(p0.Run)))
                { EditorApplication.isPaused = false; SessionState.SetBool(PausedKey, false); }
                return string.IsNullOrWhiteSpace(p0.Run) ? null : HotReload.RunAsync(p0.Run);
            });
            if ((bool?)a["wait"] == false)
                return ($"pause point #{p0.Slot + 1} set: {Where(p0)}{Notes(p0)}\nit is removed after {p0.Want} hit(s) or {p0.Timeout:0.#} s of game time; " +
                        $"`pausepoint {{action:\"list\", id:{p0.Slot + 1}}}` gives what it caught" + (check != null ? "\n(the check you gave runs now; its result is not reported here)" : ""), false);

            await p0.Finished.Task.ConfigureAwait(false);
            string ran = null;
            if (check != null)
            {
                var done = await Task.WhenAny(check, Task.Delay(120000)).ConfigureAwait(false);
                ran = done == check ? check.Result : "the check is still running after 120 s";
            }
            var text = await OnMain(() =>
            {
                if (p0.Pause && check != null && p0.State == "hit" && EditorApplication.isPlaying) { Hot.HotReload.OwnPause = true; EditorApplication.isPaused = true; }
                else if (!p0.Pause && EditorApplication.isPlaying && !EditorApplication.isPaused && SessionState.GetBool(AgentPlay.AgentPlayKey, false))
                { EditorApplication.isPaused = true; SessionState.SetBool(PausedKey, true); }
                return Describe(p0);
            });
            if (ran != null) text += "\n\ncheck run while waiting:\n" + Cap(ran.Trim(), 2500);
            return (text, false);
        }

        const string PausedKey = "FlexLab.Live.PausedBetweenChecks";   // the same key as AgentMcp's: the game paused between FlexLab AI's checks

        static (string error, Point point, string text) Prepare(JObject a, string file, int line)
        {
            if (!EditorApplication.isPlaying) return ("pause points work only in Play — enter Play first (`run {play:\"on\"}`); outside Play read the code instead", null, null);
            if (!HotReload.Active) return ("live code editing (FlexLab Hot) is off in this Play — pause points need it (FlexLab window → Hot)", null, null);
            var rel = Resolve(file, out var why);
            if (rel == null) return (why, null, null);
            int slot = Enumerable.Range(0, PausePoints.Armed.Length).FirstOrDefault(i => !points.ContainsKey(i) && !PausePoints.Armed[i]);
            if (points.ContainsKey(slot)) return ("too many pause points set — clear some (`pausepoint {action:\"clear\"}`)", null, null);
            var p = new Point
            {
                Slot = slot, Rel = rel, AskedLine = line, Condition = (string)a["condition"], Run = (string)a["run"],
                Want = Math.Max(1, Math.Min(50, (int?)a["hits"] ?? 1)), Timeout = Mathf.Clamp((float?)a["timeout"] ?? 20f, 0.1f, 600f),
                Pause = (bool?)a["pause"] ?? false,
                Watch = (a["watch"] as JArray)?.Select(x => (string)x).Where(x => !string.IsNullOrWhiteSpace(x)).ToArray() ?? (a["watch"] is JValue v && v.Type == JTokenType.String ? new[] { (string)v } : new string[0]),
            };
            var baseText = fileText.TryGetValue(rel, out var t) ? t : File.ReadAllText(rel);
            var err = Write(p, baseText, out var probed);
            if (err != null) return (err, null, null);
            points[slot] = p;
            fileText[rel] = probed;
            return (null, p, probed);
        }

        // the probe text for one point, put into `source` (the file's text, maybe with other probes already in it)
        static string Write(Point p, string source, out string probed)
        {
            probed = null;
            MethodInfo w;
            try { w = Writer(); } catch (Exception e) { return "the probe writer didn't build: " + e.Message; }
            var args = new object[] { p.Rel, source, p.AskedLine, p.Condition, p.Watch, p.Slot, HotReload.ReferencePaths(), EditorUserBuildSettings.activeScriptCompilationDefines, null, null, null, null };
            string err;
            try { err = (string)w.Invoke(null, args); } catch (Exception e) { return "the probe writer failed: " + e.GetBaseException().Message; }
            if (err != null) return err;
            probed = (string)args[8]; p.Names = (string[])args[9]; p.Kinds = (string[])args[10];
            var info = (string[])args[11];
            p.Line = int.Parse(info[0]); p.Statement = info[1]; p.Member = info[2]; p.Notes = info.Skip(3).ToArray();
            return null;
        }

        static MethodInfo writer;
        static MethodInfo Writer()
        {
            if (writer != null) return writer;
            var dir = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(AgentProbePoint).Assembly)?.resolvedPath ?? Path.GetFullPath("Packages/com.flexlab.live");
            var src = File.ReadAllText(Path.Combine(dir, "Editor", "Hot", "Compiler~", "PausePoint.cs"));
            FlexLab.Live.Hot.Roslyn.Load();
            Directory.CreateDirectory(Path.Combine("Library", "FlexLabLive"));
            var cached = Path.Combine("Library", "FlexLabLive", "PausePoint-" + Hash(src + Application.unityVersion) + ".dll");
            if (!File.Exists(cached))
            {
                var err = FlexLab.Live.Hot.Roslyn.Build(src, FlexLab.Live.Hot.Roslyn.With(HotReload.ReferencePaths()), cached, "FlexLabPausePointWriter");
                if (err != null) throw new Exception(err);
            }
            return writer = Assembly.Load(File.ReadAllBytes(cached)).GetType("FlexLab.Live.PausePointWriter.Writer").GetMethod("Insert");
        }

        static string Hash(string s) { using var sha = System.Security.Cryptography.SHA256.Create(); return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(s))).Replace("-", "").Substring(0, 16); }

        static string Resolve(string file, out string why)
        {
            why = null;
            var root = Path.GetFullPath(".").Replace('\\', '/').TrimEnd('/') + "/";
            var f = file.Trim().Replace('\\', '/');
            if (f.StartsWith(root)) f = f.Substring(root.Length);
            if (!f.EndsWith(".cs")) f += ".cs";
            if (f.StartsWith("Assets/") && File.Exists(f)) return f;
            var name = Path.GetFileName(f);
            var found = Directory.EnumerateFiles("Assets", name, SearchOption.AllDirectories).Select(x => x.Replace('\\', '/')).Where(x => x.EndsWith("/" + f) || f == name).ToList();
            if (found.Count == 1) return found[0];
            why = found.Count == 0 ? $"no script {file} under Assets/ (pause points work in the project's own game scripts)"
                                   : $"{name} is in several places — give the path: " + string.Join(", ", found.Take(6));
            return null;
        }

        // ── applying a text in memory ──
        static Task<string> Apply(string rel, string text, bool probe)
        {
            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            OnMain(() => { HotReload.ApplyInMemory(rel, text, probe, e => tcs.TrySetResult(e)); return true; });
            return Task.WhenAny(tcs.Task, Task.Delay(60000)).ContinueWith(t => t.Result == tcs.Task ? tcs.Task.Result : "the hot apply didn't finish in 60 s");
        }

        // the file's text with the probes still on it (null: none left — the file's own text)
        static void RebuildText(string rel, out string text)
        {
            text = null;
            var rest = points.Values.Where(p => p.Rel == rel && !p.Removing && (p.State == "armed" || p.State == "setting")).OrderBy(p => p.Slot).ToList();
            if (rest.Count == 0) return;
            var t = File.ReadAllText(rel);
            foreach (var p in rest)
            {
                if (Write(p, t, out var probed) != null) { End(p, "dropped"); continue; }
                t = probed;
            }
            text = t;
        }

        static void StartTicking() { if (ticking) return; ticking = true; EditorApplication.update += Tick; }

        static void Tick()
        {
            if (!EditorApplication.isPlaying || !HotReload.Active)
            {
                foreach (var p in points.Values.ToList()) { if (p.State == "armed") p.State = "ended"; p.RemoveNote = "Play ended"; PausePoints.Armed[p.Slot] = false; Keep(p); p.Finished.TrySetResult(true); }
                points.Clear(); fileText.Clear();
                EditorApplication.update -= Tick; ticking = false;
                return;
            }
            foreach (var p in points.Values.ToList())
            {
                if (p.State == "armed")
                {
                    if (fileText.TryGetValue(p.Rel, out var mine) && HotReload.SourceText(p.Rel) != mine) End(p, "replaced");
                    else if (Time.time - p.ArmedGame >= p.Timeout) End(p, "timeout");
                    else if (EditorApplication.timeSinceStartup - p.ArmedWall >= Math.Max(60, p.Timeout * 3)) End(p, "timeout");
                }
                if (p.State != "armed" && p.State != "setting" && !p.Removing) { p.Removing = true; _ = Remove(p); }
            }
        }

        static void End(Point p, string state) { if (p.State == "armed") p.State = state; PausePoints.Armed[p.Slot] = false; }

        static async Task Remove(Point p)
        {
            try
            {
                if (p.State == "replaced") { p.RemoveNote = "a saved edit of the file replaced the probed version (the probe went with it)"; await OnMain(() => { points.Remove(p.Slot); fileText.Remove(p.Rel); return true; }); return; }
                var text = await OnMain(() =>
                {
                    points.Remove(p.Slot);
                    RebuildText(p.Rel, out var t);
                    if (t == null) { fileText.Remove(p.Rel); return (text: File.ReadAllText(p.Rel), probe: false); }
                    fileText[p.Rel] = t; return (text: t, probe: true);
                });
                var err = await Apply(p.Rel, text.text, text.probe).ConfigureAwait(false);
                p.RemoveNote = err == null ? (text.probe ? "probe removed (other pause points in this file stay)" : "probe removed — the game runs the file's own code again")
                                           : "removing the probe didn't hot-apply (" + err + ") — it stays disarmed; the next save of the file replaces it";
            }
            catch (Exception e) { p.RemoveNote = "removing the probe failed: " + e.Message; }
            finally { await OnMain(() => { Keep(p); return true; }); p.Finished.TrySetResult(true); }
        }

        static void Keep(Point p) { recent.Remove(p); recent.Add(p); while (recent.Count > 8) recent.RemoveAt(0); }

        // ── the game reached a probe ──
        public static void Hit(int slot, object[] values)
        {
            if (!points.TryGetValue(slot, out var p) || p.State != "armed") { PausePoints.Armed[slot] = false; return; }
            p.Count++;
            try { p.Hits.Add(Capture(p, values)); } catch (Exception e) { p.Hits.Add($"hit {p.Count}: capture failed: {e.GetType().Name}: {e.Message}"); }
            if (p.Count < p.Want) return;
            End(p, "hit");
            if (p.Pause && string.IsNullOrWhiteSpace(p.Run)) { Hot.HotReload.OwnPause = true; EditorApplication.isPaused = true; }   // at the end of this frame
        }

        public static void Failed(int slot, Exception e)
        {
            if (!points.TryGetValue(slot, out var p)) { PausePoints.Armed[slot] = false; return; }
            if (p.Errors++ == 0) p.FirstError = $"{e.GetType().Name}: {e.Message}";
            if (p.Errors >= 200) End(p, "errors");
        }

        static string Capture(Point p, object[] values)
        {
            var sb = new StringBuilder();
            object self = null;
            for (int i = 0; i < p.Kinds.Length && i < values.Length; i++) if (p.Kinds[i] == "this") self = values[i];
            var on = self is Component c && c ? " · on " + PathOf(c.gameObject) : "";
            sb.AppendLine($"hit {p.Count}: frame {Time.frameCount} · game time {F(Time.time)} s{on}");
            bool first = p.First == null;
            var now = new Dictionary<string, string>();
            void Section(string title, string kind)
            {
                var rows = Enumerable.Range(0, Math.Min(values.Length, p.Kinds.Length)).Where(i => p.Kinds[i] == kind).ToList();
                if (rows.Count == 0) return;
                sb.AppendLine(title);
                foreach (var i in rows) { var s = Show(values[i], 1); now[kind + ":" + p.Names[i]] = s; sb.AppendLine($"  {p.Names[i]} ({TypeName(values[i])}) = {s}"); }
            }
            Section("parameters:", "param");
            Section("locals:", "local");
            Section("watch:", "watch");
            if (self != null)
            {
                var rows = Fields(self).ToList();
                var changed = new List<string>();
                foreach (var (name, type, val) in rows)
                {
                    now["field:" + name] = val;
                    if (first || p.First.TryGetValue("field:" + name, out var was) && was != val) changed.Add($"  {name} ({type}) = {val}");
                }
                if (first) { sb.AppendLine($"fields of this ({Clean(self.GetType().Name)}):"); foreach (var r in changed.Take(40)) sb.AppendLine(r); if (changed.Count > 40) sb.AppendLine($"  … {changed.Count - 40} more"); }
                else sb.AppendLine(changed.Count == 0 ? "fields of this: as at hit 1" : "fields of this that differ from hit 1:\n" + string.Join("\n", changed.Take(20)));
            }
            if (first || p.Want <= 3) sb.AppendLine("call path:\n" + Stack());
            if (first) p.First = now;
            return sb.ToString().TrimEnd();
        }

        static string Stack()
        {
            var lines = new List<string>();
            foreach (var f in new System.Diagnostics.StackTrace(1, true).GetFrames() ?? new System.Diagnostics.StackFrame[0])
            {
                var m = f.GetMethod();
                if (m == null || m.DeclaringType == typeof(AgentProbePoint) || m.DeclaringType == typeof(PausePoints)) continue;
                var file = f.GetFileName();
                if (!string.IsNullOrEmpty(file)) { file = file.Replace('\\', '/'); var i = file.IndexOf("/Assets/"); if (i >= 0) file = file.Substring(i + 1); }
                var at = string.IsNullOrEmpty(file) ? "" : $"  {Path.GetFileName(file)}:{f.GetFileLineNumber()}";
                lines.Add($"  {Clean(m.DeclaringType?.Name ?? "?")}.{m.Name}({string.Join(", ", m.GetParameters().Select(x => Clean(x.ParameterType.Name)))}){at}");
                if (lines.Count >= 8) break;
            }
            return string.Join("\n", lines);
        }

        static string PathOf(GameObject g) => global::Hot.PathOf(g);
        static string Clean(string n) => System.Text.RegularExpressions.Regex.Replace(n ?? "", @"__hot\d+", "");

        // ── values: names, types, and to depth 1 ──
        static IEnumerable<(string name, string type, string val)> Fields(object o)
        {
            var seen = new HashSet<string>();
            for (var t = o.GetType(); t != null && t != typeof(MonoBehaviour) && t != typeof(Behaviour) && t != typeof(Component) && t != typeof(Object) && t != typeof(object) && t != typeof(ScriptableObject); t = t.BaseType)
                foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    var name = f.Name.StartsWith("<") ? f.Name.Substring(1, Math.Max(0, f.Name.IndexOf('>') - 1)) : f.Name;
                    if (name.Length == 0 || !seen.Add(name)) continue;
                    object v; try { v = f.GetValue(o); } catch (Exception e) { v = "(" + e.GetType().Name + ")"; }
                    yield return (name, Clean(Short(f.FieldType)), Show(v, 0));
                }
        }

        static string TypeName(object v) => v == null ? "null" : Clean(Short(v.GetType()));
        static string Short(Type t)
        {
            if (t == typeof(float)) return "float"; if (t == typeof(int)) return "int"; if (t == typeof(bool)) return "bool"; if (t == typeof(string)) return "string"; if (t == typeof(double)) return "double";
            if (!t.IsGenericType) return t.IsArray ? Short(t.GetElementType()) + "[]" : t.Name;
            return t.Name.Substring(0, t.Name.IndexOf('`') < 0 ? t.Name.Length : t.Name.IndexOf('`')) + "<" + string.Join(", ", t.GetGenericArguments().Select(Short)) + ">";
        }

        static string F(float f) => f.ToString("0.###", CultureInfo.InvariantCulture);
        static string F(double f) => f.ToString("0.###", CultureInfo.InvariantCulture);
        static string V3(Vector3 v) => $"({F(v.x)}, {F(v.y)}, {F(v.z)})";

        static string Show(object v, int depth)
        {
            switch (v)
            {
                case null: return "null";
                case string s: return "\"" + (s.Length > 80 ? s.Substring(0, 77) + "…" : s) + "\"";
                case float f: return F(f);
                case double d: return F(d);
                case bool b: return b ? "true" : "false";
                case Enum e: return e.ToString();
                case Vector2 v2: return $"({F(v2.x)}, {F(v2.y)})";
                case Vector3 v3: return V3(v3);
                case Vector4 v4: return $"({F(v4.x)}, {F(v4.y)}, {F(v4.z)}, {F(v4.w)})";
                case Vector2Int vi: return $"({vi.x}, {vi.y})";
                case Vector3Int vj: return $"({vj.x}, {vj.y}, {vj.z})";
                case Quaternion q: return "euler " + V3(q.eulerAngles);
                case Color col: return $"RGBA({F(col.r)}, {F(col.g)}, {F(col.b)}, {F(col.a)})";
                case Bounds bo: return $"center {V3(bo.center)} size {V3(bo.size)}";
                case Object uo: return Unity(uo);
            }
            var t = v.GetType();
            if (t.IsPrimitive || v is decimal) return Convert.ToString(v, CultureInfo.InvariantCulture);
            if (v is Delegate del) return "delegate " + del.Method.Name;
            if (v is IDictionary dict) return $"{Short(t)} [{dict.Count}]" + (depth > 0 ? " { " + string.Join(", ", dict.Keys.Cast<object>().Take(6).Select(k => Show(k, 0) + ": " + Show(dict[k], 0))) + (dict.Count > 6 ? ", …" : "") + " }" : "");
            if (v is IEnumerable en)
            {
                var items = new List<string>(); int n = 0;
                foreach (var x in en) { if (n++ < 6 && depth > 0) items.Add(Show(x, 0)); if (n > 1000) break; }
                return $"{Clean(Short(t))} [{(n > 1000 ? "1000+" : n.ToString())}]" + (depth > 0 && n > 0 ? " { " + string.Join(", ", items) + (n > 6 ? ", …" : "") + " }" : "");
            }
            var ts = Overrides(t) ? Safe(v.ToString) : null;
            if (depth <= 0 || ts != null) return ts ?? Clean(Short(t));
            var fs = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Take(8)
                .Select(f => { object x; try { x = f.GetValue(v); } catch { x = "?"; } return (f.Name.StartsWith("<") ? f.Name.Substring(1, Math.Max(0, f.Name.IndexOf('>') - 1)) : f.Name) + "=" + Show(x, 0); }).ToList();
            return Clean(Short(t)) + " { " + string.Join(", ", fs) + " }";
        }

        static bool Overrides(Type t) { var m = t.GetMethod("ToString", Type.EmptyTypes); return m != null && m.DeclaringType != typeof(object) && m.DeclaringType != typeof(ValueType); }
        static string Safe(Func<string> f) { try { var s = f(); return s != null && s.Length > 120 ? s.Substring(0, 117) + "…" : s; } catch { return null; } }

        static string Unity(Object o)
        {
            if (!o) return $"destroyed {o.GetType().Name}";
            switch (o)
            {
                case GameObject g: return $"GameObject {PathOf(g)}{(g.activeInHierarchy ? "" : " (inactive)")} at {V3(g.transform.position)}";
                case Transform tr: return $"Transform of {PathOf(tr.gameObject)}: position {V3(tr.position)}, euler {V3(tr.eulerAngles)}" + (tr.lossyScale != Vector3.one ? $", scale {V3(tr.lossyScale)}" : "");
                case Rigidbody rb: return $"Rigidbody of {PathOf(rb.gameObject)}: velocity {V3(rb.linearVelocity)}, {(rb.isKinematic ? "kinematic" : "dynamic")}, mass {F(rb.mass)}";
                case CharacterController cc: return $"CharacterController of {PathOf(cc.gameObject)}: velocity {V3(cc.velocity)}, grounded {(cc.isGrounded ? "yes" : "no")}, at {V3(cc.transform.position)}";
                case Camera cam: return $"Camera {PathOf(cam.gameObject)}: fov {F(cam.fieldOfView)}, at {V3(cam.transform.position)}";
                case Collider col: return $"{col.GetType().Name} of {PathOf(col.gameObject)}: {(col.enabled ? "on" : "off")}{(col.isTrigger ? ", trigger" : "")}, bounds {V3(col.bounds.center)} size {V3(col.bounds.size)}";
                case Renderer r: return $"{r.GetType().Name} of {PathOf(r.gameObject)}: {(r.enabled ? "on" : "off")}, material {(r.sharedMaterial ? r.sharedMaterial.name : "none")}";
                case Behaviour b: return $"{Clean(b.GetType().Name)} on {PathOf(b.gameObject)}{(b.enabled ? "" : " (disabled)")}";
                case Component c: return $"{Clean(c.GetType().Name)} on {PathOf(c.gameObject)}";
                default: return $"{o.GetType().Name} \"{o.name}\"";
            }
        }

        // ── answers ──
        static string Where(Point p) => $"{p.Member}, {p.Rel}:{p.Line} `{p.Statement}` (the probe is before it" + (string.IsNullOrWhiteSpace(p.Condition) ? "" : $", when {p.Condition.Trim()}") + ")";
        static string Notes(Point p) => p.Notes == null || p.Notes.Length == 0 ? "" : "\n" + string.Join("\n", p.Notes.Select(n => "note: " + n));

        static string Describe(Point p)
        {
            var sb = new StringBuilder();
            var head = p.State switch
            {
                "hit" => $"pause point #{p.Slot + 1} hit {p.Count} time(s)",
                "timeout" => $"pause point #{p.Slot + 1} NOT hit — {(p.Count > 0 ? $"{p.Count} of {p.Want} hits" : "the game didn't reach it")} in {F(p.Timeout)} s of game time",
                "replaced" => $"pause point #{p.Slot + 1} gone after {p.Count} hit(s): the file was saved",
                "cleared" => $"pause point #{p.Slot + 1} cleared after {p.Count} hit(s)",
                "errors" => $"pause point #{p.Slot + 1} stopped: its condition or watch threw 200 times",
                "ended" => $"pause point #{p.Slot + 1}: Play ended after {p.Count} hit(s)",
                "armed" => $"pause point #{p.Slot + 1} waiting ({p.Count} of {p.Want} hits so far)",
                _ => $"pause point #{p.Slot + 1}: {p.State} after {p.Count} hit(s)",
            };
            sb.AppendLine(head + ": " + Where(p));
            var notes = Notes(p); if (notes.Length > 0) sb.AppendLine(notes.TrimStart('\n'));
            if (p.Errors > 0) sb.AppendLine($"the condition or a watch threw {p.Errors} time(s): {p.FirstError}");
            if (p.State == "timeout" && p.Count == 0)
                sb.AppendLine("that statement didn't run: the method isn't called (object inactive, no instance, another branch taken)" + (string.IsNullOrWhiteSpace(p.Condition) ? "" : ", or the condition stayed false") + " — check how the game gets there, or give `run` to drive it there");
            foreach (var h in p.Hits) { sb.AppendLine(); sb.AppendLine(h); }
            if (p.State == "hit" && p.Pause) sb.AppendLine("\nthe game is paused (Unity's Pause) right after that frame — Hot.Resume() in a check continues it");
            if (p.RemoveNote != null) sb.AppendLine("\n" + p.RemoveNote + "; the file on disk was never changed");
            return Cap(sb.ToString().TrimEnd(), 12000);
        }

        static string ListText(int? id)
        {
            var all = points.Values.Concat(recent.Where(r => !points.ContainsKey(r.Slot) || points[r.Slot] != r)).Where(p => id == null || p.Slot + 1 == id).ToList();
            if (all.Count == 0) return id == null ? "no pause points set or finished in this Play" : $"no pause point #{id}";
            if (id != null) return Describe(all[0]);
            return string.Join("\n", all.Select(p => $"#{p.Slot + 1} {p.State} · {p.Count}/{p.Want} hits · {Where(p)}")) + "\n`pausepoint {action:\"list\", id:N}` gives one with what it caught";
        }

        static string Cap(string s, int n) => s.Length <= n ? s : s.Substring(0, n) + "\n… (cut)";
    }
}
