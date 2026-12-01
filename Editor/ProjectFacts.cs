using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace FlexLab.Live
{
    /// What the open editor already knows about the project, handed to FlexLab AI with each request so it doesn't spend
    /// steps looking it up: Unity and render pipeline, input, the project's layers, the main camera, the project's own
    /// scripts in the open scene — each with its file and an object that has it — and a map of the scene. Capped in size.
    static class ProjectFacts
    {
        const int MaxScripts = 40;

        public static string Describe()
        {
            try
            {
                var sb = new StringBuilder("Project facts from the open editor (current — no need to look these up):\n");
                var rp = UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline;
                bool inputSystem = AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "Unity.InputSystem");
                sb.Append($"- Unity {Application.unityVersion}, {(rp ? rp.GetType().Name : "Built-in render pipeline")}, " +
                          $"{(inputSystem ? "Input System package" : "old Input Manager")}\n");
                var builtIn = new[] { "Default", "TransparentFX", "Ignore Raycast", "Water", "UI" };
                var layers = Enumerable.Range(0, 32).Select(i => (i, n: LayerMask.LayerToName(i))).Where(x => x.n.Length > 0 && !builtIn.Contains(x.n)).Select(x => $"{x.i} {x.n}").ToList();
                if (layers.Count > 0) sb.Append("- project layers: " + string.Join(", ", layers) + "\n");
                var rules = RuleFiles();
                if (rules.Count > 0) sb.Append("- the project's rules and the docs they point to — read all you need of them in ONE message, before designing: " + string.Join(", ", rules) + "\n");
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
                        var objs = g.Select(m => m.gameObject).Distinct().ToList();
                        sb.Append($"  {g.Key.Name} = {files[g.Key]}: {(global::Hot.PathOf(objs[0]))}" +
                                  (objs.Count > 1 ? $" (+{objs.Count - 1} more)" : "") + "\n");
                    }
                    if (own.Count > MaxScripts) sb.Append($"  … {own.Count - MaxScripts} more scripts\n");
                }
                Scene(sb);
                return sb.Append('\n').ToString();
            }
            catch (Exception e) { return "(project facts unavailable: " + e.Message + ")\n\n"; }
        }

        const int MaxRoots = 30, MaxSurfaces = 12;

        /// Where things are in the open scenes, so a new mechanic can be placed and checked without exploring first: the top-level
        /// objects with the space they take, the largest static surfaces (floors, walls, terrain — where things stand or get shot at),
        /// what is selected and where the person looks in the Scene view. Capped, so a big scene costs the same few hundred tokens.
        static void Scene(StringBuilder sb)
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
            var sel = Selection.activeGameObject;
            if (sel && sel.scene.IsValid()) sb.Append($"- selected in the editor: {(global::Hot.PathOf(sel))} at {V(sel.transform.position)}\n");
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
                                        : x is Rigidbody rb ? (rb.isKinematic ? "Rigidbody kinematic" : "Rigidbody") : null).Where(k => k != null).Distinct();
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
                found.Add(f);
                string text; try { text = System.IO.File.ReadAllText(f); } catch { continue; }
                foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text, @"[\w./-]+\.md\b"))
                    if (System.IO.File.Exists(m.Value) && !found.Contains(m.Value)) found.Add(m.Value);
            }
            return found.Take(8).ToList();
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

        static string V(Vector3 v) => $"({v.x:0.#}, {v.y:0.#}, {v.z:0.#})";

        // the project's own code — not third-party code kept in Assets (Plugins, ThirdParty)
        static bool Own(string file) => file.StartsWith("Assets/") && !file.StartsWith("Assets/Plugins/") && file.IndexOf("/ThirdParty/", StringComparison.OrdinalIgnoreCase) < 0;

    }
}
