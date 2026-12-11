using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace FlexLab.Live
{
    /// What the open editor already knows about the project, handed to FlexLab AI with each request so it doesn't spend
    /// steps looking it up: Unity and render pipeline, input, the project's layers, conventions, the main camera, the project's
    /// own scripts in the open scene — each with its file and an object that has it — the shared services they use, which editor
    /// method builds what, and a map of the scene; per request, the facts around what the request names. Capped in size.
    static class ProjectFacts
    {
        const int MaxScripts = 40;

        public static string Describe()
        {
            try
            {
                LoadKept();
                var sb = new StringBuilder("Project facts from the open editor (current, from the editor):\n");
                var rp = UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline;
                bool inputSystem = AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "Unity.InputSystem");
                sb.Append($"- Unity {Application.unityVersion}, {(rp ? rp.GetType().Name : "Built-in render pipeline")}, " +
                          $"{(inputSystem ? "Input System package" : "old Input Manager")}\n");
                var builtIn = new[] { "Default", "TransparentFX", "Ignore Raycast", "Water", "UI" };
                var layers = Enumerable.Range(0, 32).Select(i => (i, n: LayerMask.LayerToName(i))).Where(x => x.n.Length > 0 && !builtIn.Contains(x.n)).Select(x => $"{x.i} {x.n}").ToList();
                if (layers.Count > 0) sb.Append("- project layers: " + string.Join(", ", layers) + "\n");
                sb.Append(AgentContext.Settings());
                var project = new Lazy<AgentApi.Project>(() => { AgentApi.ClearDecls(); return AgentApi.Load(); });
                sb.Append(Conventions());
                var rules = RuleFiles();
                // CLAUDE.md is in the context already; the other rule docs come whole below (RulesInline) as far as they fit, the rest by path
                if (rules.Any(AutoLoaded.Contains)) sb.Append("- the project's rules: " + InContext(rules) + (rules.Count(AutoLoaded.Contains) > 1 ? " — don't read them again\n" : " — don't read it again\n"));
                var rest = Docs(rules).rest;
                if (rest.Count > 0) sb.Append("- the project's other rule docs (too big to inline here; read one when the work needs it): " + string.Join(", ", rest) + "\n");
                var cam = Camera.main;
                if (cam) sb.Append($"- main camera: {(global::Hot.PathOf(cam.gameObject))} at {V(cam.transform.position)} looking {V(cam.transform.forward)}\n");

                // the project's own scripts in the open scenes: where they sit and which file each one is
                var files = new Dictionary<Type, string>();
                string FileOf(MonoBehaviour m)
                {
                    var t = m.GetType();
                    if (!files.TryGetValue(t, out var f)) { var s = MonoScript.FromMonoBehaviour(m); f = s ? AssetDatabase.GetAssetPath(s) : ""; files[t] = f; }
                    return f;
                }
                var own = Object.FindObjectsByType<MonoBehaviour>(FindObjectsInactive.Include, FindObjectsSortMode.None)
                    .Where(m => m && m.gameObject.scene.IsValid() && Own(FileOf(m)))
                    .GroupBy(m => m.GetType()).OrderBy(g => files[g.Key]).ToList();
                Inputs(sb, own.Select(g => files[g.Key]).Distinct().ToList());
                if (own.Count > 0)
                {
                    sb.Append("- the project's scripts in the open scene (script = file: objects):\n");
                    foreach (var g in own.Take(MaxScripts))
                    {
                        var objs = g.Select(m => m.gameObject).Distinct().OrderBy(o => global::Hot.PathOf(o), StringComparer.Ordinal).ToList();   // the same example each time: the facts don't "change"
                        sb.Append($"  {g.Key.Name} = {files[g.Key]}: {(global::Hot.PathOf(objs[0]))}" +
                                  (objs.Count > 1 ? $" (+{objs.Count - 1} more)" : "") + "\n");
                    }
                    if (own.Count > MaxScripts) sb.Append($"  … {own.Count - MaxScripts} more scripts\n");
                }
                sb.Append(Services(project, own.Select(g => files[g.Key]).Distinct().ToList()));
                sb.Append(Map(project, own.Select(g => g.Key).ToList()));
                Scene(sb, project);
                SaveKept();
                return sb.Append('\n').ToString();
            }
            catch (Exception e) { return "(project facts unavailable: " + e.Message + ")\n\n"; }
        }

        // The slow parts (who builds what, entry points, conventions, the game map, services) are kept with their keys beside the
        // project, so the first request after a script reload or an editor start doesn't work them out again: in a large project
        // that was 20 s of a frozen editor before the agent got the message. A key holds what its part was made from.
        static readonly string KeptFile = System.IO.Path.Combine("Library", "FlexLabLive", "facts-kept.json");
        static bool keptLoaded; static string keptWas;
        static string[] KeptNow() => new[] { whoKey, whoText, entryKey, entryText, convKey, convText, mapKey, mapCmds, svcKey, svcText };
        static void LoadKept()
        {
            if (keptLoaded) return; keptLoaded = true;
            try
            {
                if (!System.IO.File.Exists(KeptFile)) return;
                var a = Newtonsoft.Json.JsonConvert.DeserializeObject<string[]>(System.IO.File.ReadAllText(KeptFile));
                if (a == null || a.Length != 11 || a[10] != KeptVersion) return;
                whoKey = a[0]; whoText = a[1]; entryKey = a[2]; entryText = a[3]; convKey = a[4]; convText = a[5]; mapKey = a[6]; mapCmds = a[7]; svcKey = a[8]; svcText = a[9];
                if (whoText == null) whoKey = null; if (entryText == null) entryKey = null; if (convText == null) convKey = null; if (mapCmds == null) mapKey = null; if (svcText == null) svcKey = null;
                keptWas = string.Join("\u0001", KeptNow());
            }
            catch { }
        }
        // the package's own version: a new FlexLab may build these parts differently
        static string KeptVersion => UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(ProjectFacts).Assembly)?.version ?? "";
        static void SaveKept()
        {
            try
            {
                var now = KeptNow(); var sig = string.Join("\u0001", now);
                if (sig == keptWas) return; keptWas = sig;
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(KeptFile));
                System.IO.File.WriteAllText(KeptFile, Newtonsoft.Json.JsonConvert.SerializeObject(now.Append(KeptVersion).ToArray()));
            }
            catch { }
        }

        const int MaxRoots = 30, MaxSurfaces = 12;

        /// Where things are in the open scenes, so a new mechanic can be placed and checked without exploring first: the top-level
        /// objects with the space they take, the largest static surfaces (floors, walls, terrain — where things stand or get shot at),
        /// what is selected and where the person looks in the Scene view. Capped, so a big scene costs the same few hundred tokens.
        static void Scene(StringBuilder sb, Lazy<AgentApi.Project> project)
        {
            var scenes = Enumerable.Range(0, SceneManager.sceneCount).Select(SceneManager.GetSceneAt).Where(x => x.isLoaded).ToList();
            if (scenes.Count == 0) return;
            var roots = scenes.SelectMany(x => x.GetRootGameObjects()).ToList();
            var renderers = Object.FindObjectsByType<Renderer>(FindObjectsSortMode.None);
            var colliders = Object.FindObjectsByType<Collider>(FindObjectsSortMode.None);
            sb.Append($"- open scene: {string.Join(", ", scenes.Select(x => x.path))} — {roots.Sum(r => r.GetComponentsInChildren<Transform>(true).Length)} objects\n");
            var builders = Builders(scenes.Select(x => System.IO.Path.GetFileName(x.path)).Where(n => n.Length > 0).ToList());
            if (builders.Count > 0)
            {
                sb.Append("- editor scripts that build or set up this scene (new scene content may belong there — see the project's rules; read such a file whole, once):\n");
                foreach (var f in builders.Take(4)) sb.Append("  " + Outline(f) + "\n");
            }
            sb.Append(WhoBuilds(project));
            sb.Append(EntryPoints());

            // space each top-level object takes: renderers and colliders under it together
            var area = new Dictionary<Transform, Bounds>();
            void Grow(Transform root, Bounds b) { if (area.TryGetValue(root, out var a)) { a.Encapsulate(b); area[root] = a; } else area[root] = b; }
            foreach (var r in renderers) if (r.enabled && !(r is ParticleSystemRenderer)) Grow(r.transform.root, r.bounds);
            foreach (var c in colliders) if (c.enabled) Grow(c.transform.root, c.bounds);
            sb.Append("- top-level objects (children; centre, size), and what is inside (same-named siblings once, ×count; [components; materials]):\n");
            int lines = 0;
            foreach (var r in roots.Take(MaxRoots))
            {
                sb.Append($"  {r.name}{(r.activeSelf ? "" : " (off)")}: {r.transform.childCount}" +
                          (area.TryGetValue(r.transform, out var b) ? $"; {V(b.center)}, {V(b.size)}" : "") + "\n");
                Inside(sb, r.transform, "    ", 0, ref lines);
            }
            if (roots.Count > MaxRoots) sb.Append($"  … {roots.Count - MaxRoots} more\n");

            var surfaces = colliders.Where(c => c.enabled && !c.isTrigger && !c.attachedRigidbody && c.gameObject.activeInHierarchy)
                .OrderByDescending(c => { var e = c.bounds.size; return e.x * e.z + e.x * e.y + e.y * e.z; }).Take(MaxSurfaces).ToList();
            if (surfaces.Count > 0)
            {
                sb.Append("- largest static surfaces (collider; centre, size):\n");
                foreach (var c in surfaces) sb.Append($"  {(global::Hot.PathOf(c.gameObject))} ({c.GetType().Name}); {V(c.bounds.center)}, {V(c.bounds.size)}\n");
            }
            // the player: the object above the main camera that moves it (a CharacterController or a Rigidbody), else the camera's parent
            var player = !Camera.main ? null : Camera.main.GetComponentInParent<CharacterController>() ? Camera.main.GetComponentInParent<CharacterController>().transform
                       : Camera.main.GetComponentInParent<Rigidbody>() ? Camera.main.GetComponentInParent<Rigidbody>().transform : Camera.main.transform.parent ?? Camera.main.transform;
            if (player) sb.Append("- " + Room(player) + "\n");
            var sv = SceneView.lastActiveSceneView;
            if (sv && sv.camera) sb.Append($"- the person's Scene view looks at {V(sv.pivot)} from {V(sv.camera.transform.position)}\n");
        }

        const int MaxInsideLines = 45;

        // children of an object, same names once with ×count; an empty "folder" object (only a Transform) is opened one level deeper
        static void Inside(StringBuilder sb, Transform t, string pad, int depth, ref int lines)
        {
            if (depth > 2 || t.childCount == 0) return;
            foreach (var g in Enumerable.Range(0, t.childCount).Select(t.GetChild).GroupBy(c => c.name).Take(10))
            {
                if (lines >= MaxInsideLines) { if (lines++ == MaxInsideLines) sb.Append(pad + "…\n"); return; }
                var c = g.First(); var comps = c.GetComponents<Component>().Where(x => x && !(x is Transform)).ToList();
                var kinds = comps.Select(x => x is MonoBehaviour m && Own(AssetDatabase.GetAssetPath(MonoScript.FromMonoBehaviour(m))) ? x.GetType().Name
                                        : x is Light l ? "Light " + l.type : x is Camera ? "Camera" : x is Collider ? x.GetType().Name
                                        : x is Rigidbody rb ? Body(rb) : null).Where(k => k != null).Distinct();
                var mats = c.GetComponentsInChildren<Renderer>(true).SelectMany(r => r.sharedMaterials).Where(m => m).Distinct().Take(3).Select(m => m.name + Shared(m));
                var info = string.Join("; ", new[] { string.Join(", ", kinds), string.Join(", ", mats) }.Where(x => x.Length > 0));
                sb.Append($"{pad}{c.name}{(g.Count() > 1 ? " ×" + g.Count() : "")}{(info.Length > 0 ? " [" + info + "]" : "")}\n"); lines++;
                if (comps.Count == 0) Inside(sb, c, pad + "  ", depth + 1, ref lines);   // a folder: what it holds
            }
        }

        // CLAUDE.md / AGENTS.md (and .local) at the root, and the .md files they name
        static List<string> RuleFiles()
        {
            var found = new List<string>();
            foreach (var f in new[] { "CLAUDE.md", "CLAUDE.local.md", "AGENTS.md" })
            {
                if (!System.IO.File.Exists(f)) continue;
                if (!found.Contains(f)) found.Add(f);
                string text; try { text = System.IO.File.ReadAllText(f); } catch { continue; }
                foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text, @"[\w./-]+\.md\b"))
                    if (System.IO.File.Exists(m.Value) && !found.Contains(m.Value)) found.Add(m.Value);
            }
            return found.Take(8).ToList();
        }

        const int RulesInlineMax = 14 * 1024;

        // Claude Code puts these in the agent's context by itself (from the project folder it runs in): never repeated here
        static readonly string[] AutoLoaded = { "CLAUDE.md", "CLAUDE.local.md" };

        static string InContext(List<string> rules)
        {
            var a = rules.Where(AutoLoaded.Contains).ToList();
            return string.Join(" and ", a) + (a.Count > 1 ? " are" : " is") + " already in your context — Claude Code loads " + (a.Count > 1 ? "them" : "it");
        }

        static long RulesSize(List<string> files) => files.Sum(f => { try { return new System.IO.FileInfo(f).Length; } catch { return 0L; } });

        // the rule docs Claude Code doesn't load by itself, in order (AGENTS.md first, then the docs the rules name): those that fit in
        // 14 KB together are inlined, the rest listed by path
        static (List<string> inline, List<string> rest) Docs(List<string> rules)
        {
            var inline = new List<string>(); var rest = new List<string>(); long size = 0;
            foreach (var f in rules.Where(f => !AutoLoaded.Contains(f)))
            {
                var n = RulesSize(new List<string> { f });
                if (size + n <= RulesInlineMax) { inline.Add(f); size += n; } else rest.Add(f);
            }
            return (inline, rest);
        }

        /// The project's rule docs that Claude Code doesn't load by itself (AGENTS.md and the .md files CLAUDE.md / AGENTS.md name) whole,
        /// as many as fit in 14 KB together (AGENTS.md first) — for the first message of a chat; "" when there are none (the facts list
        /// the ones that didn't fit by path).
        public static string RulesInline()
        {
            try
            {
                var files = Docs(RuleFiles()).inline;
                if (files.Count == 0) return "";
                var sb = new StringBuilder($"The project's rule docs, whole, as they are on disk now (no need to read them): {string.Join(", ", files)}:\n");
                foreach (var f in files) sb.Append($"===== {f} =====\n{System.IO.File.ReadAllText(f).TrimEnd()}\n");
                return sb.Append("===== end of the project's rules =====\n\n").ToString();
            }
            catch { return ""; }
        }

        // the project's own editor scripts that name the open scene's file: scene builders and setup tools
        static List<string> Builders(List<string> sceneFiles)
        {
            if (sceneFiles.Count == 0) return new List<string>();
            var found = new List<string>();
            foreach (var f in System.IO.Directory.EnumerateFiles("Assets", "*.cs", System.IO.SearchOption.AllDirectories))
            {
                var rel = f.Replace('\\', '/');
                if (!rel.Contains("/Editor/") || !Own(rel)) continue;
                string text; try { text = System.IO.File.ReadAllText(f); } catch { continue; }
                if (sceneFiles.Any(n => text.Contains(n))) found.Add(rel);
            }
            return found;
        }

        // a script's size and its methods with their lines, so the place to edit is known without reading it in slices
        static string Outline(string file)
        {
            string[] lines; try { lines = System.IO.File.ReadAllLines(file); } catch { return file; }
            var re = new System.Text.RegularExpressions.Regex(@"^\s*(?:(?:public|private|internal|protected|static|override|virtual|async)\s+)+[\w<>\[\],\s]+?\s(\w+)\s*\(");
            var methods = lines.Select((l, i) => (m: re.Match(l), i)).Where(x => x.m.Success).Select(x => $"{x.m.Groups[1].Value}:{x.i + 1}").Take(25);
            return $"{file} ({lines.Length} lines): " + string.Join(", ", methods);
        }

        // free room around the camera's object at chest height (a test walk or a placement needs it; a wall 2 m ahead blocks a run test)
        static string Room(Transform t)
        {
            var fwd = Vector3.ProjectOnPlane(t.forward, Vector3.up).normalized;
            if (fwd.sqrMagnitude < 0.01f) fwd = Vector3.forward;
            var right = Vector3.Cross(Vector3.up, fwd);
            string D(Vector3 d)
            {   // the nearer hit at knee and chest height (a low bench stops a walk too)
                RaycastHit best = default; bool any = false;
                foreach (var hgt in new[] { 0.3f, 1.0f })
                    if (Physics.Raycast(t.position + Vector3.up * hgt, d, out var h, 25f, ~0, QueryTriggerInteraction.Ignore) && (!any || h.distance < best.distance)) { best = h; any = true; }
                return any ? $"{best.distance:0.#} m ({best.collider.name})" : "25+ m";
            }
            return $"free room around {t.name} at {V(t.position)}: ahead {D(fwd)}, behind {D(-fwd)}, left {D(-right)}, right {D(right)}";
        }

        // a material other scenes use too: changing it in place changes them as well
        static string Shared(Material m)
        {
            var path = AssetDatabase.GetAssetPath(m);
            if (string.IsNullOrEmpty(path) || !path.StartsWith("Assets/")) return "";
            var open = Enumerable.Range(0, SceneManager.sceneCount).Select(i => SceneManager.GetSceneAt(i).path).ToList();
            var others = AssetUsers.Of(path, scenesOnly: true).Where(f => !open.Contains(f)).Select(System.IO.Path.GetFileName).ToList();
            return others.Count == 0 ? "" : " (shared: also in " + string.Join(", ", others.Take(2)) + (others.Count > 2 ? $" +{others.Count - 2}" : "") + ")";
        }

        // keys and mouse buttons the project's own scripts in the scene already read, so a new control doesn't clash
        static void Inputs(StringBuilder sb, List<string> files)
        {
            var used = new SortedDictionary<string, SortedSet<string>>();
            var re = new System.Text.RegularExpressions.Regex(@"\.(\w+?)Key\b(?=\s*\.)|\[Key\.(\w+)\]|\.(left|right|middle|forward|back)Button\b|KeyCode\.(\w+)|GetMouseButton\w*\((\d)\)|<Keyboard>/(\w+)|<Mouse>/(\w+)");
            foreach (var f in files)
            {
                string text; try { text = System.IO.File.ReadAllText(f); } catch { continue; }
                if (!text.Contains("Keyboard") && !text.Contains("Mouse") && !text.Contains("Input.")) continue;
                foreach (System.Text.RegularExpressions.Match m in re.Matches(text))
                {
                    var k = Enumerable.Range(1, 7).Select(i => m.Groups[i]).First(g => g.Success).Value;
                    if (m.Groups[1].Success && k == "any") continue;
                    if (m.Groups[3].Success || m.Groups[5].Success || m.Groups[7].Success) k = "mouse " + (m.Groups[5].Success ? new[] { "left", "right", "middle" }[Math.Min(2, int.Parse(k))] : k.Replace("Button", ""));
                    if (!used.TryGetValue(k, out var set)) used[k] = set = new SortedSet<string>();
                    set.Add(System.IO.Path.GetFileName(f));
                }
            }
            if (used.Count > 0) sb.Append("- keys and buttons the scene's scripts already read: " + string.Join(", ", used.Take(40).Select(kv => $"{kv.Key} ({string.Join(" ", kv.Value.Take(2))})")) + "\n");
        }

        // ── who builds what: cached per project ──

        static string whoKey, whoText;
        static readonly Regex MethodDecl = new(@"^\s*(?:(?:public|private|internal|protected|static|override|virtual|async)\s+)+[\w<>\[\],.?\s]+?\s(\w+)\s*\(([^)]*)\)?");
        static readonly Regex ClassDecl = new(@"\b(?:class|struct)\s+(\w+)");

        /// For the scene's top-level objects (a folder object's children too) and canvases: the editor method that makes each, found by a
        /// string literal in the project's editor scripts equal to the object's name; per method also the project components it adds
        /// and what it adds to the components' list fields (tools.Add…). About 1 KB.
        static string WhoBuilds(Lazy<AgentApi.Project> project)
        {
            var scenes = Loaded();
            var objs = new List<GameObject>();
            foreach (var r in scenes.SelectMany(x => x.GetRootGameObjects()))
            {
                objs.Add(r);
                if (r.GetComponents<Component>().Length == 1) objs.AddRange(Enumerable.Range(0, r.transform.childCount).Select(i => r.transform.GetChild(i).gameObject));
            }
            objs.AddRange(Object.FindObjectsByType<Canvas>(FindObjectsInactive.Include, FindObjectsSortMode.None).Where(c => c.isRootCanvas && c.gameObject.scene.IsValid()).Select(c => c.gameObject));
            var names = objs.Select(o => o.name).Where(n => n.Length >= 3).Distinct().ToList();
            var files = EditorFiles();
            var key = string.Join("|", scenes.Select(x => x.path)) + "#" + string.Join("|", names) + "#" + files.Count + "@" + files.Select(f => System.IO.File.GetLastWriteTimeUtc(f).Ticks).DefaultIfEmpty().Max();
            if (key == whoKey) return whoText;
            whoKey = key;
            var p = project.Value;
            var projectTypes = new HashSet<string>(p.types.Where(t => typeof(Component).IsAssignableFrom(t)).Select(AgentApi.Short));
            var listFields = new HashSet<string>(p.types.Where(t => typeof(Component).IsAssignableFrom(t))
                .SelectMany(t => t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                .Where(f => f.FieldType.IsArray || f.FieldType.IsGenericType && f.FieldType.GetGenericTypeDefinition() == typeof(List<>)).Select(f => f.Name));
            // name → (file, method line, score): `new GameObject("X"` beats `.name = "X"` beats any other use of the literal
            var best = new Dictionary<string, (string file, int line, int score)>();
            var sceneFiles = scenes.Select(x => System.IO.Path.GetFileName(x.path)).Where(n => n.Length > 0).ToList();
            var texts = new Dictionary<string, string[]>();
            foreach (var f in files)
            {
                string[] lines; try { lines = System.IO.File.ReadAllLines(f); } catch { continue; }
                texts[f] = lines;
                bool forScene = sceneFiles.Any(n => lines.Any(l => l.Contains(n)));   // a builder of the open scene wins a tie of names
                for (int i = 0; i < lines.Length; i++)
                {
                    var l = lines[i];
                    if (l.IndexOf('"') < 0) continue;
                    foreach (var n in names)
                    {
                        int at = l.IndexOf("\"" + n + "\"", StringComparison.Ordinal);
                        if (at < 0) continue;
                        var before = l.Substring(0, at);
                        if (Regex.IsMatch(before, @"(Find\w*|Tag|NameToLayer|LayerMask\.GetMask|Log\w*)\s*\(\s*$|tag\s*==?\s*$")) continue;
                        int score = (forScene ? 0 : 3) + (Regex.IsMatch(before, @"new\s+GameObject\s*\(\s*$") ? 0 : Regex.IsMatch(before, @"\.name\s*=\s*$") ? 1 : 2);
                        int m = i; while (m >= 0 && !MethodDecl.IsMatch(lines[m])) m--;
                        if (m < 0) continue;
                        if (!best.TryGetValue(n, out var b) || score < b.score) best[n] = (f, m, score);
                    }
                }
            }
            var sb = new StringBuilder();
            foreach (var g in best.GroupBy(kv => (kv.Value.file, kv.Value.line)).OrderBy(g => g.Key.file).ThenBy(g => g.Key.line))
            {
                var lines = texts[g.Key.file]; int m = g.Key.line;
                var decl = MethodDecl.Match(lines[m]);
                var cls = ClassAt(g.Key.file, m) ?? System.IO.Path.GetFileNameWithoutExtension(g.Key.file);
                int end = m + 1; while (end < lines.Length && !MethodDecl.IsMatch(lines[end])) end++;
                var adds = new List<string>(); var lists = new List<string>();
                for (int i = m; i < end; i++)
                {
                    foreach (Match a in Regex.Matches(lines[i], @"AddComponent\s*(?:<\s*(\w+)\s*>|\(\s*typeof\s*\(\s*(\w+)\s*\))"))
                    {
                        var t = a.Groups[1].Success ? a.Groups[1].Value : a.Groups[2].Value;
                        if (projectTypes.Contains(t) && !adds.Contains(t)) adds.Add(t);
                    }
                    foreach (Match a in Regex.Matches(lines[i], @"(\w+)\.(\w+)\.(Add|AddRange|Insert)\s*\("))
                        if (listFields.Contains(a.Groups[2].Value)) lists.Add($"{a.Groups[1].Value}.{a.Groups[2].Value}.{a.Groups[3].Value} :{i + 1}");
                }
                var made = g.Select(kv => kv.Key).ToList();
                sb.Append($"  {cls}.{decl.Groups[1].Value}({decl.Groups[2].Value.Trim()}) {g.Key.file}:{m + 1} → " + string.Join(", ", made.Take(6)) + (made.Count > 6 ? $" +{made.Count - 6}" : "") +
                          (adds.Count > 0 ? "; adds " + string.Join(", ", adds.Take(12)) + (adds.Count > 12 ? $" +{adds.Count - 12}" : "") : "") +
                          (lists.Count > 0 ? "; " + string.Join(", ", lists.Take(3)) : "") + "\n");
            }
            whoText = sb.Length == 0 ? "" : "- who builds what (by name match: the editor method whose string literal equals the scene object's name; with the project components it adds):\n" + sb;
            return whoText;
        }

        // the innermost class whose body holds that line
        static string ClassAt(string file, int line)
        {
            var (_, clean, starts) = CsSource.Read(file);
            if (clean == null || line >= starts.Length) return null;
            int at = starts[line]; string name = null; int best = -1;
            foreach (Match c in ClassDecl.Matches(clean))
                if (c.Index < at && c.Index > best && CsSource.DeclEnd(clean, c.Index) > at) { best = c.Index; name = c.Groups[1].Value; }
            return name;
        }

        static string entryKey, entryText;
        static readonly Regex MenuAttr = new(@"\[MenuItem\(\s*""([^""]+)""");

        /// The project's editor entry points: each [MenuItem] with its method, file:line and the scenes (.unity) that file names —
        /// which builder makes which scene, so it isn't searched for. About 1 KB at most.
        static string EntryPoints()
        {
            var files = EditorFiles();
            var key = files.Count + "@" + files.Select(f => { try { return System.IO.File.GetLastWriteTimeUtc(f).Ticks; } catch { return 0L; } }).DefaultIfEmpty().Max();
            if (key == entryKey) return entryText;
            entryKey = key;
            var items = new List<string>();
            foreach (var f in files)
            {
                string[] lines; try { lines = System.IO.File.ReadAllLines(f); } catch { continue; }
                var scenes = lines.SelectMany(l => Regex.Matches(l, @"[\w./-]+\.unity\b").Cast<Match>().Select(m => System.IO.Path.GetFileName(m.Value))).Distinct().Take(3).ToList();
                for (int i = 0; i < lines.Length; i++)
                {
                    var m = MenuAttr.Match(lines[i]);
                    if (!m.Success || m.Groups[1].Value.Contains("validate", StringComparison.OrdinalIgnoreCase)) continue;
                    int d = i; while (d < lines.Length && d < i + 4 && !MethodDecl.IsMatch(lines[d])) d++;
                    var method = d < lines.Length ? MethodDecl.Match(lines[d]) : Match.Empty;
                    if (!method.Success) continue;
                    var cls = ClassAt(f, d) ?? System.IO.Path.GetFileNameWithoutExtension(f);
                    items.Add($"  \"{m.Groups[1].Value}\" → {cls}.{method.Groups[1].Value}() {f}:{d + 1}" + (scenes.Count > 0 ? " · names " + string.Join(", ", scenes) : ""));
                }
            }
            entryText = items.Count == 0 ? "" : "- editor entry points of the project (menu → method; the scenes its file names):\n" + string.Join("\n", items.Take(14)) +
                (items.Count > 14 ? $"\n  … {items.Count - 14} more" : "") + "\n";
            return entryText;
        }

        // the project's own editor scripts
        static List<string> EditorFiles()
        {
            try
            {
                return System.IO.Directory.EnumerateFiles("Assets", "*.cs", System.IO.SearchOption.AllDirectories).Select(f => f.Replace('\\', '/'))
                    .Where(f => f.Contains("/Editor/") && Own(f)).ToList();
            }
            catch { return new List<string>(); }
        }

        // ── conventions: cached ──

        static string convKey, convText;

        /// asmdefs or none; the project's own shader folder and name prefix; the UI system in use and its font. About 300 bytes.
        static string Conventions()
        {
            var scenes = Loaded();
            var key = string.Join("|", scenes.Select(x => x.path));
            if (key == convKey) return convText;
            convKey = key;
            var parts = new List<string>();
            List<string> Files(string pattern)
            {
                try { return System.IO.Directory.EnumerateFiles("Assets", pattern, System.IO.SearchOption.AllDirectories).Select(f => f.Replace('\\', '/')).Where(Own).ToList(); }
                catch { return new List<string>(); }
            }
            var asmdefs = Files("*.asmdef");
            parts.Add(asmdefs.Count == 0 ? "no asmdefs (scripts in Assembly-CSharp, Editor folders in Assembly-CSharp-Editor)"
                                         : "asmdefs: " + string.Join(", ", asmdefs.Take(6).Select(System.IO.Path.GetFileNameWithoutExtension)) + (asmdefs.Count > 6 ? $" +{asmdefs.Count - 6}" : ""));
            var shaders = Files("*.shader");
            var graphs = Files("*.shadergraph").Count;
            if (shaders.Count > 0)
            {
                string NameOf(string f) { try { var m = Regex.Match(System.IO.File.ReadAllText(f), @"Shader\s+""([^""]+)"""); return m.Success ? m.Groups[1].Value : "?"; } catch { return "?"; } }
                string Prefix(string n) => n.Contains('/') ? n.Substring(0, n.LastIndexOf('/') + 1) + "…" : n;
                // per folder: how many and their name prefixes ("RustianSparks/…")
                var dirs = shaders.GroupBy(f => System.IO.Path.GetDirectoryName(f).Replace('\\', '/')).OrderByDescending(g => g.Count()).Take(3)
                    .Select(g => $"{g.Key} ({string.Join(", ", g.Select(NameOf).GroupBy(Prefix).OrderByDescending(x => x.Count()).Select(x => $"\"{x.Key}\" ×{x.Count()}"))})");
                parts.Add("shaders: " + string.Join("; ", dirs) + (graphs > 0 ? $"; {graphs} Shader Graph(s)" : "; no Shader Graphs"));
            }
            else parts.Add($"shaders: none of its own" + (graphs > 0 ? $"; {graphs} Shader Graph(s)" : ""));
            // UI: what the open scene uses, else what the scripts use
            var comps = Object.FindObjectsByType<Component>(FindObjectsInactive.Include, FindObjectsSortMode.None).Where(c => c && c.gameObject.scene.IsValid()).ToList();
            int canvases = comps.Count(c => c is Canvas), docs = comps.Count(c => c.GetType().Name == "UIDocument");
            var texts = comps.Where(c => c.GetType().FullName == "UnityEngine.UI.Text" || c.GetType().Namespace == "TMPro" && c.GetType().Name.StartsWith("TextMeshPro")).ToList();
            var fonts = texts.Select(t => t.GetType().GetProperty("font")?.GetValue(t) as Object).Where(f => f).GroupBy(f => f.name).OrderByDescending(g => g.Count()).Select(g => g.Key).Take(2).ToList();
            var ui = new List<string>();
            if (canvases > 0) ui.Add($"UGUI ({canvases} canvas(es) in the scene" + (texts.Count > 0 ? $", {string.Join("/", texts.Select(t => t.GetType().Name).Distinct())}" : "") + (fonts.Count > 0 ? ", font " + string.Join(", ", fonts) : "") + ")");
            if (docs > 0) ui.Add($"UI Toolkit ({docs} UIDocument(s))");
            var scripts = Files("*.cs").Where(f => !f.Contains("/Editor/")).ToList();
            int tmp = scripts.Count(f => { try { return System.IO.File.ReadAllText(f).Contains("using TMPro"); } catch { return false; } });
            ui.Add(tmp > 0 ? $"TextMeshPro used in {tmp} script(s)" : "no TextMeshPro in the scripts");
            parts.Add("UI: " + string.Join("; ", ui));
            convText = "- conventions: " + string.Join(" · ", parts) + "\n";
            return convText;
        }

        // ── the game map: how to reach a state without exploring — debug commands, input actions, saved stages and checks ──
        static string mapKey, mapCmds;
        static string Map(Lazy<AgentApi.Project> project, List<Type> sceneTypes)
        {
            var parts = new List<string>();
            var key = string.Join("|", sceneTypes.Select(t => t.FullName));
            if (key != mapKey)
            {
                mapKey = key;
                var cmds = new List<string>();
                var rx = new Regex(@"Admin|Debug|Cheat|DevTools|DevMenu|^GM|Console");
                foreach (var t in project.Value.types.Where(t => !t.IsNested && rx.IsMatch(t.Name) && !t.Assembly.GetName().Name.Contains("Editor") && Own(AgentApi.Where(project.Value, t))))
                {
                    bool single = t.GetProperties(BindingFlags.Public | BindingFlags.Static).Any(x => x.PropertyType == t) || t.GetFields(BindingFlags.Public | BindingFlags.Static).Any(x => x.FieldType == t);
                    foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly).Where(m => !m.IsSpecialName && (m.IsStatic || single)).Take(6))
                        cmds.Add($"{t.Name}.{m.Name}(" + string.Join(", ", m.GetParameters().Select(p => p.ParameterType.IsEnum
                            ? p.Name + ": " + string.Join("|", Enum.GetNames(p.ParameterType).Take(6)) : AgentApi.TypeName(p.ParameterType) + " " + p.Name)) + ")");
                }
                foreach (var t in sceneTypes)
                    foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly).Where(m => m.GetCustomAttribute<ContextMenu>() != null).Take(4))
                        cmds.Add($"{t.Name} [ContextMenu] {m.Name}");
                var text = string.Join(" · ", cmds);
                mapCmds = text.Length > 600 ? text.Substring(0, 600) + "…" : text;
            }
            if (mapCmds.Length > 0) parts.Add("  debug commands: " + mapCmds);
            try
            {
                var hi = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("FlexLab.Live.HotInput", false)).FirstOrDefault(x => x != null);
                if (hi?.GetMethod("MapText")?.Invoke(null, null) is string inputs && inputs.Length > 0) parts.Add("  input actions: " + inputs);
            }
            catch { }
            var stages = Hot.HotReload.StageList();
            if (stages.Count > 0) parts.Add("  stages (yield return Hot.Stage(\"name\");): " + string.Join(" · ", stages));
            var checks = Hot.HotReload.CheckList();
            if (checks.Count > 0) parts.Add("  saved checks (run {recheck:true, saved:true}): " + string.Join(" · ", checks));
            if (parts.Count == 0) return "";
            var all = "- game map:\n" + string.Join("\n", parts) + "\n";
            return all.Length > 1500 ? all.Substring(0, 1500) + "…\n" : all;
        }

        // ── shared services: cached ──

        static string svcKey, svcText;
        const int SvcCap = 860;

        /// Static classes and singletons (a public static property or field of its own type) that the scene's scripts use, by how often
        /// they name them: their public members as short signatures and their enums with values. Under 0.9 KB, at most 6.
        static string Services(Lazy<AgentApi.Project> project, List<string> sceneFiles)
        {
            var key = string.Join("|", sceneFiles) + "#" + sceneFiles.Select(f => { try { return System.IO.File.GetLastWriteTimeUtc(f).Ticks; } catch { return 0L; } }).DefaultIfEmpty().Max();
            if (key == svcKey) return svcText;
            svcKey = key;
            var p = project.Value;
            var texts = sceneFiles.Select(f => { try { return (f, System.IO.File.ReadAllText(f)); } catch { return (f, ""); } }).ToList();
            const BindingFlags Pub = BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;
            var cands = new List<(Type t, string head, int uses, int files)>();
            foreach (var t in p.types.Where(t => !t.IsNested && !t.IsGenericTypeDefinition && !t.Assembly.GetName().Name.Contains("Editor")))
            {
                // a singleton: a class with one public static property or field of its own type (several are named values, like enum members)
                var own = t.GetProperties(BindingFlags.Public | BindingFlags.Static).Where(x => x.PropertyType == t).Select(x => x.Name)
                    .Concat(t.GetFields(BindingFlags.Public | BindingFlags.Static).Where(x => x.FieldType == t).Select(x => x.Name)).ToList();
                var inst = own.Count == 1 && t.IsClass ? own[0] : null;
                bool isStatic = t.IsAbstract && t.IsSealed;
                if (inst == null && !isStatic) continue;
                var re = new Regex(@"\b" + Regex.Escape(t.Name) + @"\.");
                if (!texts.Any(x => re.IsMatch(x.Item2))) continue;
                var file = AgentApi.Where(p, t);
                if (!Own(file)) continue;
                int uses = texts.Where(x => !file.StartsWith(x.f + ":")).Sum(x => re.Matches(x.Item2).Count);
                int inFiles = texts.Count(x => !file.StartsWith(x.f + ":") && re.IsMatch(x.Item2));
                if (uses > 0) cands.Add((t, inst != null ? t.Name + "." + inst : t.Name, uses, inFiles));
            }
            string P(MethodInfo m) => m.Name + "(" + string.Join(", ", m.GetParameters().Select(x => AgentApi.TypeName(x.ParameterType))) + ")";
            var sb = new StringBuilder();
            foreach (var (t, head, _, _) in cands.OrderByDescending(c => c.files).ThenByDescending(c => c.uses).Take(6))
            {
                bool single = head.Contains('.');
                var members = t.GetMembers(Pub).Where(m => !m.Name.Contains("<") && !(m is MethodInfo mi && (mi.IsSpecialName || mi.DeclaringType != t)) && !(m is ConstructorInfo) && !(m is Type)
                                                          && !(m is PropertyInfo pi && pi.PropertyType == t))
                    .Where(m => single || (m is MethodInfo mm ? mm.IsStatic : m is FieldInfo ff ? ff.IsStatic : m is PropertyInfo pp && (pp.GetGetMethod()?.IsStatic ?? false)))
                    .Where(m => !(m is MethodInfo x && (x.IsVirtual && x.GetBaseDefinition().DeclaringType != t)))
                    .Select(m => m is MethodInfo mi ? (mi.IsStatic && single ? "static " : "") + P(mi) : m is FieldInfo fi && (!single || fi.IsStatic) ? (single ? "static " : "") + fi.Name : m is PropertyInfo pi2 ? pi2.Name : null)
                    .Where(x => x != null).Distinct().ToList();
                var enums = t.GetNestedTypes(BindingFlags.Public).Where(n => n.IsEnum).Select(n => $"enum {n.Name}: {string.Join(", ", Enum.GetNames(n).Take(14))}" + (Enum.GetNames(n).Length > 14 ? " …" : ""));
                string inScene = "";
                if (single && typeof(Component).IsAssignableFrom(t))
                {
                    var o = Object.FindFirstObjectByType(t, FindObjectsInactive.Include) as Component;
                    inScene = o ? "" : " (none in the open scene)";
                }
                var line = $"  {head} ({System.IO.Path.GetFileName(AgentApi.Where(p, t))}){inScene}: " + string.Join(", ", members.Take(4)) + (members.Count > 4 ? $" +{members.Count - 4}" : "") +
                           (enums.Any() ? "; " + string.Join("; ", enums) : "") + "\n";
                if (sb.Length + line.Length > SvcCap && sb.Length > 0) break;
                sb.Append(line);
            }
            svcText = sb.Length == 0 ? "" : "- shared services the scene's scripts use (static classes and singletons, used by the most scripts first; public members):\n" + sb;
            return svcText;
        }

        // ── around what the request names: per request ──

        const int AroundCap = 4096;
        static readonly Regex Ident = new(@"[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*");

        /// Facts around what the request names literally — the project's types written in it and scene objects whose exact names
        /// it contains (requests are often in another language than the identifiers, so only literal matches count; nothing
        /// matched, nothing is said) — and one or two hops out: the objects that carry those types, the components on them,
        /// the element types of their list fields, derived types, the camera's URP renderer features. Signatures with file:line,
        /// no bodies, about 4 KB at most.
        public static string Around(string request)
        {
            if (string.IsNullOrWhiteSpace(request)) return "";
            try
            {
                AgentApi.ClearDecls();
                var p = AgentApi.Load();
                var mine = new Dictionary<Type, bool>();   // the project's own code, not third-party code kept in Assets (Plugins)
                bool Mine(Type t) { if (!mine.TryGetValue(t, out var m)) mine[t] = m = p.types.Contains(t) && Own(AgentApi.Where(p, t)); return m; }
                var byName = p.types.Where(t => !AgentApi.HotSuffix.IsMatch(t.Name)).GroupBy(AgentApi.Short).ToDictionary(g => g.Key, g => g.ToList());
                var seedTypes = new List<Type>();
                foreach (Match m in Ident.Matches(request))
                {
                    var full = p.types.Where(t => t.FullName == m.Value || t.FullName?.Replace('+', '.') == m.Value).ToList();
                    var hit = full.Count > 0 ? full : m.Value.Split('.').Where(x => x.Length >= 3 && byName.ContainsKey(x)).SelectMany(x => byName[x]).ToList();
                    foreach (var t in hit) if (!seedTypes.Contains(t) && Mine(t)) seedTypes.Add(t);
                }
                // plain words ("the plane's flaps") name no type: the project's own types whose name parts are the request's words
                var wordTypes = seedTypes.Count >= 3 ? new List<(Type t, string w)>() : WordTypes(request, p.types.Where(t => !AgentApi.HotSuffix.IsMatch(t.Name) && !seedTypes.Contains(t)))
                    .Where(x => Mine(x.t)).Take(3 - seedTypes.Count).ToList();   // words first: finding a type's file (Mine) for every type took seconds in a big project
                var all = Loaded().SelectMany(x => x.GetRootGameObjects()).SelectMany(r => r.GetComponentsInChildren<Transform>(true)).Select(t => t.gameObject).ToList();
                var seedNames = all.GroupBy(o => o.name).Where(g => g.Key.Length >= 3 && Literal(request, g.Key)).ToList();
                if (seedTypes.Count == 0 && seedNames.Count == 0 && wordTypes.Count == 0) return "";
                var wordWhy = wordTypes.ToDictionary(x => x.t, x => $"word “{x.w}”");
                seedTypes.AddRange(wordTypes.Select(x => x.t));

                // the objects: named ones, and those that carry a named component type
                var objs = new List<(GameObject go, string why)>();
                foreach (var g in seedNames) foreach (var o in g.Take(2)) objs.Add((o, "named"));
                foreach (var t in seedTypes.Where(t => typeof(Component).IsAssignableFrom(t) && !t.IsGenericTypeDefinition))
                {
                    Object[] found; try { found = Object.FindObjectsByType(t, FindObjectsInactive.Include, FindObjectsSortMode.None); } catch { found = new Object[0]; }
                    foreach (var c in found.OfType<Component>().Take(3)) if (!objs.Any(x => x.go == c.gameObject)) objs.Add((c.gameObject, "has " + t.Name));
                }
                objs = objs.Take(4).ToList();

                var cards = new List<(Type t, int level, string why)>();
                void Add(Type t, int level, string why) { if (t != null && !cards.Any(c => c.t == t) && Mine(t)) cards.Add((t, level, why)); }
                foreach (var t in seedTypes.Take(6)) Add(t, 0, wordWhy.TryGetValue(t, out var ww) ? ww : "named");
                foreach (var (go, _) in objs)
                    foreach (var c in go.GetComponents<Component>()) if (c) Add(c.GetType(), 1, "on " + go.name);
                // element types of the list/array fields of the types so far (ToolBelt.tools → HeldTool)
                foreach (var (t, level, _) in cards.ToList())
                    foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).Where(f => f.IsPublic || f.IsDefined(typeof(SerializeField), true)))
                    {
                        var e = f.FieldType.IsArray ? f.FieldType.GetElementType() : f.FieldType.IsGenericType && f.FieldType.GetGenericTypeDefinition() == typeof(List<>) ? f.FieldType.GetGenericArguments()[0] : null;
                        if (e != null) Add(e, 2, $"element of {t.Name}.{f.Name} ({AgentApi.TypeName(f.FieldType)})");
                    }

                var entries = new List<(string full, string brief, string name)>();
                foreach (var (t, _, why) in cards.Where(c => c.level == 0)) entries.Add(Card(p, t, why, 12));
                foreach (var (go, why) in objs) { var line = ObjectLine(go, why); entries.Add((line, line, go.name)); }
                var cams = objs.SelectMany(o => o.go.GetComponentsInChildren<Camera>(true)).Distinct().Take(2).ToList();
                foreach (var cam in cams)
                {
                    var (line, features) = Features(cam);
                    if (line == null) continue;
                    entries.Add((line, line, cam.name));
                    foreach (var ft in features) Add(ft, 2, "renderer feature of " + cam.name);
                }
                var bases = cards.Where(c => c.level == 2).Select(c => c.t).ToList();
                foreach (var t in bases)
                    entries.Add(Card(p, t, cards.First(c => c.t == t).why, t.IsAbstract || p.types.Any(x => x != t && t.IsAssignableFrom(x)) ? 16 : 5));
                // the components on the objects last: first those not covered by a base type's card above (a tool's card adds less than ToolBelt's)
                int fixedCount = entries.Count;
                var near = cards.Where(c => c.level == 1).OrderBy(c => bases.Any(b => b != c.t && b.IsAssignableFrom(c.t)) ? 1 : 0).ToList();
                var cardsFull = near.Select(c => Card(p, c.t, c.why, 5)).ToList();
                entries.AddRange(cardsFull.Select(e => (e.brief, e.brief, e.name)));

                // within the cap: the components get their members in that order while they fit; over it, the last entries become a list of names
                int Size() => entries.Sum(e => Encoding.UTF8.GetByteCount(e.full) + 3);
                const int Room = AroundCap - 450;   // the heading line
                for (int i = 0; i < cardsFull.Count; i++)
                {
                    var was = entries[fixedCount + i];
                    entries[fixedCount + i] = cardsFull[i];
                    if (Size() > Room) entries[fixedCount + i] = was;
                }
                var dropped = new List<string>();
                while (entries.Count > 1 && Size() > Room) { dropped.Insert(0, entries[^1].name); entries.RemoveAt(entries.Count - 1); }
                var named = seedTypes.Where(t => !wordWhy.ContainsKey(t)).Select(t => t.Name).Concat(seedNames.Select(g => "\"" + g.Key + "\"")).Concat(wordWhy.Select(x => $"{x.Key.Name} ({x.Value})")).Distinct();
                var sb = new StringBuilder("Around what the request names (facts from the open editor and the project's code; names found in the request: " +
                    string.Join(", ", named) + "; then the objects carrying them, their components, element types of list fields, derived types, the camera's " +
                    "renderer features — signatures with file:line, no bodies):\n");
                foreach (var e in entries) sb.Append("- " + e.full + "\n");
                if (dropped.Count > 0) sb.Append("- also (not shown, over 4 KB): " + string.Join(", ", dropped.Distinct()) + "\n");
                return sb.Append('\n').ToString();
            }
            catch (Exception e) { return "(facts around the request unavailable: " + e.Message + ")\n\n"; }
        }

        // the request's English words against the parts of the project's type names (FlapController ← "flaps"): most words matched first
        static readonly HashSet<string> stopWords = new(StringComparer.OrdinalIgnoreCase) { "this", "that", "with", "from", "make", "when", "should", "there", "have", "what",
            "into", "then", "than", "them", "they", "your", "some", "more", "does", "will", "just", "like", "also", "only", "test", "check", "game", "work", "works",
            "unity", "scene", "script", "code", "class", "value", "thing", "please", "need", "want", "fix", "add", "after", "before", "about", "over", "under" };
        static string Stem(string w) { w = w.ToLowerInvariant(); foreach (var e in new[] { "ing", "es", "ed", "s" }) if (w.EndsWith(e) && w.Length - e.Length >= 4) return w.Substring(0, w.Length - e.Length); return w; }
        static IEnumerable<(Type t, string w)> WordTypes(string request, IEnumerable<Type> types)
        {
            var words = Regex.Matches(request, @"(?<![A-Za-z0-9_.])[A-Za-z]{4,}(?![A-Za-z0-9_])").Cast<Match>().Select(m => m.Value).Where(w => !stopWords.Contains(w))
                .GroupBy(Stem).ToDictionary(g => g.Key, g => g.First());
            if (words.Count == 0) yield break;
            var scored = new List<(Type t, string w, int n, int parts)>();
            foreach (var t in types)
            {
                if (t.IsNested || t.Name.Contains('<') || t.Name.Contains('`')) continue;
                var parts = Regex.Matches(t.Name, @"[A-Z]+(?![a-z])|[A-Z]?[a-z]+|\d+").Cast<Match>().Select(m => Stem(m.Value)).ToList();
                var hit = words.Where(kv => parts.Contains(kv.Key)).Select(kv => kv.Value).ToList();
                if (hit.Count > 0) scored.Add((t, string.Join(", ", hit), hit.Count, parts.Count));
            }
            foreach (var x in scored.OrderByDescending(x => x.n).ThenBy(x => typeof(Component).IsAssignableFrom(x.t) ? 0 : 1).ThenBy(x => x.parts).ThenBy(x => x.t.Name.Length))
                yield return (x.t, x.w);
        }

        static (string full, string brief, string name) Card(AgentApi.Project p, Type t, string why, int members)
        {
            var tag = why == "named" ? "" : "  [" + why + "]";
            var text = AgentApi.Brief(p, t, members);
            var lines = text.Split('\n');
            return (lines[0] + tag + (lines.Length > 1 ? "\n" + string.Join("\n", lines.Skip(1)) : ""), lines[0] + tag, t.Name);
        }

        // an object: where it is, its components, and its children with theirs
        static string ObjectLine(GameObject go, string why)
        {
            string Comps(GameObject o) => string.Join(", ", o.GetComponents<Component>().Where(c => c && !(c is Transform)).Select(c => c is Rigidbody rb ? Body(rb) : c.GetType().Name)
                .GroupBy(n => n).Select(g => g.Key + (g.Count() > 1 ? " ×" + g.Count() : "")));
            var groups = Enumerable.Range(0, go.transform.childCount).Select(go.transform.GetChild).GroupBy(c => c.name).ToList();
            var kids = groups.Take(8).Select(g => g.Key + (g.Count() > 1 ? " ×" + g.Count() : "") + (Comps(g.First().gameObject) is var cs && cs.Length > 0 ? " [" + cs + "]" : "")).ToList();
            return $"object {(global::Hot.PathOf(go))}{(go.activeInHierarchy ? "" : " (inactive)")} [{why}] at {V(go.transform.position)}: {Comps(go)}" +
                   (kids.Count > 0 ? "; children: " + string.Join(", ", kids) + (groups.Count > kids.Count ? $" … +{groups.Count - kids.Count}" : "") : "");
        }

        // the camera's URP renderer and its features (read from the serialized assets, so no URP reference is needed)
        static (string line, List<Type> features) Features(Camera cam)
        {
            var rp = UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline;
            if (!rp) return (null, null);
            var rso = new SerializedObject(rp);
            var list = rso.FindProperty("m_RendererDataList");
            if (list == null || !list.isArray || list.arraySize == 0) return (null, null);
            int idx = -1;
            var data = cam.GetComponent("UniversalAdditionalCameraData");
            if (data) idx = new SerializedObject(data).FindProperty("m_RendererIndex")?.intValue ?? -1;
            if (idx < 0 || idx >= list.arraySize) idx = rso.FindProperty("m_DefaultRendererIndex")?.intValue ?? 0;
            var rd = idx < list.arraySize ? list.GetArrayElementAtIndex(idx).objectReferenceValue : null;
            if (!rd) return (null, null);
            var feats = new SerializedObject(rd).FindProperty("m_RendererFeatures");
            var names = new List<string>(); var types = new List<Type>();
            for (int i = 0; feats != null && i < feats.arraySize; i++)
            {
                var f = feats.GetArrayElementAtIndex(i).objectReferenceValue;
                if (!f) continue;
                var active = new SerializedObject(f).FindProperty("m_Active");
                var ms = f is ScriptableObject so ? MonoScript.FromScriptableObject(so) : null;
                var file = ms ? AssetDatabase.GetAssetPath(ms) : "";
                names.Add(f.GetType().Name + (f.name != f.GetType().Name && f.name.Length > 0 ? $" “{f.name}”" : "") + (active != null && !active.boolValue ? " (off)" : "") + (Own(file) ? " (" + file + ")" : ""));
                if (Own(file)) types.Add(f.GetType());
            }
            return ($"camera {(global::Hot.PathOf(cam.gameObject))} renders with {rd.name} ({AssetDatabase.GetAssetPath(rd)}) of {rp.name}; renderer features: " +
                    (names.Count > 0 ? string.Join(", ", names) : "none"), types);
        }

        // the name written in the request as itself, not inside a longer identifier
        static bool Literal(string text, string name)
        {
            for (int i = text.IndexOf(name, StringComparison.Ordinal); i >= 0; i = text.IndexOf(name, i + 1, StringComparison.Ordinal))
            {
                bool before = i > 0 && IsId(text[i - 1]) && IsId(name[0]), after = i + name.Length < text.Length && IsId(text[i + name.Length]) && IsId(name[^1]);
                if (!before && !after) return true;
            }
            return false;
        }
        static bool IsId(char c) => c < 128 && (char.IsLetterOrDigit(c) || c == '_');

        static List<UnityEngine.SceneManagement.Scene> Loaded() => Enumerable.Range(0, SceneManager.sceneCount).Select(SceneManager.GetSceneAt).Where(x => x.isLoaded).ToList();

        static string Body(Rigidbody rb) => $"Rigidbody {(rb.isKinematic ? "kinematic" : "dynamic")} {rb.mass:0.##} kg" +
            (rb.constraints != RigidbodyConstraints.None ? " " + rb.constraints.ToString().Replace(", ", "+") : "") + (rb.useGravity ? "" : " no gravity");

        static string V(Vector3 v) => $"({v.x:0.#}, {v.y:0.#}, {v.z:0.#})";

        // the project's own code — not third-party code kept in Assets (Plugins, ThirdParty)
        static bool Own(string file) => file.StartsWith("Assets/") && !file.StartsWith("Assets/Plugins/") && file.IndexOf("/ThirdParty/", StringComparison.OrdinalIgnoreCase) < 0;

    }
}
