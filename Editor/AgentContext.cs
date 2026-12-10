using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace FlexLab.Live
{
    /// What happened in Unity since a chat's last message — new Console errors, the person playing, what they changed in the scene —
    /// and what they have selected now, in each request: the agent starts knowing what "this" and "the thing I just moved" mean
    /// and sees a new error without a tool call. Assets the person attaches or selects come with their real setup (AssetInfo).
    [InitializeOnLoad]
    public static class AgentContext
    {
        [Serializable] class Ev { public long n, at; public string kind, key, text; }
        [Serializable] class State { public long seq; public List<Ev> events = new(); public List<string> chats = new(); public List<long> seen = new(); }
        const string Key = "FlexLab.Live.AgentContext";
        const int MaxEvents = 120;
        static State st;
        static readonly Dictionary<int, string> names = new();   // instance id → path: a deleted object keeps its name
        static readonly System.Collections.Concurrent.ConcurrentQueue<(string text, string at)> logs = new();
        /// >0 while a FlexLab AI run or shell command changes things: those changes are the agent's, not the person's.
        public static int AgentActs;
        static double playStart;

        static AgentContext()
        {
            try { st = JsonUtility.FromJson<State>(SessionState.GetString(Key, "")) ?? new State(); } catch { st = new State(); }
            Application.logMessageReceivedThreaded += OnLog;
            EditorApplication.playModeStateChanged += OnPlay;
            ObjectChangeEvents.changesPublished += OnChanges;
            Selection.selectionChanged += () => { foreach (var g in Selection.gameObjects) if (g && g.scene.IsValid()) names[g.GetInstanceID()] = global::Hot.PathOf(g); };
            EditorApplication.update += () => { while (logs.TryDequeue(out var l)) Add("error", "err:" + l.text, l.text + (l.at.Length > 0 ? " — " + l.at : "")); };
        }

        static void Save() { try { SessionState.SetString(Key, JsonUtility.ToJson(st)); } catch { } }
        static void Add(string kind, string key, string text)
        {
            st.events.Add(new Ev { n = ++st.seq, at = DateTime.UtcNow.Ticks, kind = kind, key = key, text = text });
            if (st.events.Count > MaxEvents) st.events.RemoveRange(0, st.events.Count - MaxEvents);
            Save();
        }

        static bool AgentPlaying => SessionState.GetBool(AgentPlay.AgentPlayKey, false);

        /// Every error from the project's scripts (the agent's too), newest last: (local ticks, first line, Assets/…:line).
        public static readonly System.Collections.Concurrent.ConcurrentQueue<(long at, string text, string loc)> Errors = new();

        static void OnLog(string text, string stack, LogType type)
        {
            if ((type == LogType.Error || type == LogType.Exception) && text != null && !text.StartsWith("[live]") && !text.StartsWith("[flexlab") && !text.StartsWith("[hot]"))
            {
                var at = System.Text.RegularExpressions.Regex.Match((stack ?? "") + "\n" + text, @"(Assets/[^:()\s]+\.cs)(?:\(|:)(\d+)");
                if (at.Success) { Errors.Enqueue((DateTime.Now.Ticks, text.Split('\n')[0].Trim(), at.Groups[1].Value + ":" + at.Groups[2].Value)); while (Errors.Count > 80) Errors.TryDequeue(out _); }
            }   // the person's errors (an agent's run reports its own in its result): exceptions and errors the project's code can fix
            if (type != LogType.Error && type != LogType.Exception || AgentActs > 0 || text == null) return;
            if (text.StartsWith("[live]") || text.StartsWith("[flexlab") || text.StartsWith("[hot]")) return;
            if (!(text.Contains("Assets/") || (stack ?? "").Contains("Assets/"))) return;
            var m = System.Text.RegularExpressions.Regex.Match(stack ?? "", @"\(at (Assets/[^:)]+:\d+)\)");
            logs.Enqueue((text.Split('\n')[0].Trim(), m.Success ? m.Groups[1].Value : ""));
        }

        static void OnPlay(PlayModeStateChange s)
        {
            if (AgentPlaying) return;
            if (s == PlayModeStateChange.EnteredPlayMode) { playStart = EditorApplication.timeSinceStartup; SessionState.SetFloat(Key + ".play", (float)playStart); Add("play", "play", "the person entered Play"); }
            if (s == PlayModeStateChange.EnteredEditMode)
            {
                var start = SessionState.GetFloat(Key + ".play", 0);
                Add("play", "play", "the person played" + (start > 0 ? $" for {EditorApplication.timeSinceStartup - start:0} s" : "") + " and left Play");
            }
        }

        static void OnChanges(ref ObjectChangeEventStream stream)
        {
            if (AgentActs > 0 || EditorApplication.isPlayingOrWillChangePlaymode) return;
            for (int i = 0; i < stream.length; i++)
            {
                int id = 0; string verb = null;
                switch (stream.GetEventType(i))
                {
                    case ObjectChangeKind.CreateGameObjectHierarchy: stream.GetCreateGameObjectHierarchyEvent(i, out var c); id = c.instanceId; verb = "added"; break;
                    case ObjectChangeKind.DestroyGameObjectHierarchy: stream.GetDestroyGameObjectHierarchyEvent(i, out var d); id = d.instanceId; verb = "deleted"; break;
                    case ObjectChangeKind.ChangeGameObjectParent: stream.GetChangeGameObjectParentEvent(i, out var p); id = p.instanceId; verb = "re-parented"; break;
                    case ObjectChangeKind.ChangeGameObjectStructure: stream.GetChangeGameObjectStructureEvent(i, out var s1); id = s1.instanceId; verb = "components added/removed"; break;
                    case ObjectChangeKind.ChangeGameObjectOrComponentProperties:
                        stream.GetChangeGameObjectOrComponentPropertiesEvent(i, out var pr); id = pr.instanceId;
                        var o = EditorUtility.InstanceIDToObject(id);
                        if (o is Component comp) { id = comp.gameObject.GetInstanceID(); verb = comp is Transform ? "moved/rotated/scaled" : comp.GetType().Name + " edited"; }
                        else verb = "edited";
                        break;
                    case ObjectChangeKind.ChangeAssetObjectProperties:
                        stream.GetChangeAssetObjectPropertiesEvent(i, out var a);
                        var ap = AssetDatabase.GetAssetPath(a.instanceId);
                        if (!string.IsNullOrEmpty(ap)) Add("change", "asset:" + ap, "asset " + ap + " edited");
                        continue;
                    default: continue;
                }
                var go = EditorUtility.InstanceIDToObject(id) as GameObject;
                if (go != null && (go.hideFlags & HideFlags.DontSave) != 0) continue;
                if (go != null) names[id] = global::Hot.PathOf(go);
                Add("change", "obj:" + id, verb);
            }
        }

        static long SeenBy(string chat) { var i = chat == null ? -1 : st.chats.IndexOf(chat); return i < 0 ? -1 : st.seen[i]; }
        static void MarkSeen(string chat)
        {
            if (chat == null) return;
            var i = st.chats.IndexOf(chat);
            if (i < 0) { st.chats.Add(chat); st.seen.Add(st.seq); if (st.chats.Count > 40) { st.chats.RemoveAt(0); st.seen.RemoveAt(0); } }
            else st.seen[i] = st.seq;
            Save();
        }

        /// For a request: what happened since this chat's last one (a new chat: the last 10 minutes), and the selection now.
        public static string For(string chat)
        {
            try
            {
                var since = SeenBy(chat);
                var cutoff = since < 0 ? DateTime.UtcNow.AddMinutes(-10).Ticks : 0;
                var evs = st.events.Where(e => e.n > since && e.at >= cutoff).ToList();
                MarkSeen(chat);
                var sb = new StringBuilder();
                var errs = evs.Where(e => e.kind == "error").GroupBy(e => e.text).ToList();
                if (errs.Count > 0)
                {
                    sb.Append($"Console errors since {(since < 0 ? "the last minutes" : "your last answer")} ({errs.Sum(g => g.Count())}):\n");
                    foreach (var g in errs.Take(4)) sb.Append("- " + Cut(g.Key, 220) + (g.Count() > 1 ? $" ×{g.Count()}" : "") + "\n");
                    if (errs.Count > 4) sb.Append($"- … {errs.Count - 4} more different errors\n");
                }
                foreach (var e in evs.Where(e => e.kind == "play").TakeLast(2)) sb.Append("Since then " + e.text + ".\n");
                var changes = evs.Where(e => e.kind == "change").GroupBy(e => e.key).ToList();
                if (changes.Count > 0)
                {
                    sb.Append("Changed in the scene since " + (since < 0 ? "the last minutes" : "your last answer") + " (not by FlexLab AI runs — the person's own edits):\n");
                    foreach (var g in changes.Take(15))
                    {
                        var verbs = g.Select(e => e.text).Distinct().ToList();
                        if (g.Key.StartsWith("asset:")) { sb.Append("- " + verbs[0] + "\n"); continue; }
                        int id = int.Parse(g.Key.Substring(4));
                        var go = EditorUtility.InstanceIDToObject(id) as GameObject;
                        var path = go ? global::Hot.PathOf(go) : names.TryGetValue(id, out var n) ? n : "an object";
                        if (verbs.Contains("deleted")) { if (!verbs.Contains("added")) sb.Append($"- {path}: deleted\n"); continue; }
                        sb.Append($"- {path}: {string.Join(", ", verbs)}" + (go ? $" — now at {V(go.transform.position)}" + (go.transform.parent ? " under " + global::Hot.PathOf(go.transform.parent.gameObject) : "") : "") + "\n");
                    }
                    if (changes.Count > 15) sb.Append($"- … {changes.Count - 15} more objects\n");
                }
                sb.Append(Selected());
                return sb.Length == 0 ? "" : sb.Append('\n').ToString();
            }
            catch (Exception e) { FlexLog.LogWarning("[flexlab] request context: " + e.Message); return ""; }
        }

        /// What the person has selected in Unity now: objects with their components; one object or asset with its real values.
        static string Selected()
        {
            var gos = Selection.gameObjects.Where(g => g && g.scene.IsValid()).ToList();
            var assets = Selection.assetGUIDs.Select(AssetDatabase.GUIDToAssetPath).Where(p => !string.IsNullOrEmpty(p)).ToList();
            var stage = UnityEditor.SceneManagement.PrefabStageUtility.GetCurrentPrefabStage();
            var head = stage != null ? $"The person is editing the prefab {stage.assetPath} in Prefab Mode (\"this\" without a selection means it; its objects are under {stage.prefabContentsRoot.name}).\n" : "";
            if (gos.Count == 0 && assets.Count == 0) return head;
            var sb = new StringBuilder(head + "Selected in Unity now (\"this\", \"these\" in the request mean them):\n");
            foreach (var g in gos.Take(8))
                sb.Append($"- {(global::Hot.PathOf(g))}{(g.activeInHierarchy ? "" : " (inactive)")} — Hot.Obj({g.GetInstanceID()}) — at {V(g.transform.position)}: " +
                    string.Join(", ", g.GetComponents<Component>().Where(c => c && !(c is Transform)).Select(c => c.GetType().Name)) + "\n");
            if (gos.Count > 8) sb.Append($"- … {gos.Count - 8} more\n");
            if (gos.Count == 1)
                foreach (var c in gos[0].GetComponents<MonoBehaviour>().Where(c => c && Own(c)).Take(3))
                    sb.Append($"  {c.GetType().Name}: {string.Join("; ", Fields(c, 14))}\n");
            foreach (var a in assets.Take(5)) sb.Append("- " + AssetInfo(a) + "\n");
            return sb.ToString();
        }

        static string settingsKey, settingsText; static double settingsAt;
        /// Project settings an agent would otherwise have to dig for, non-default only: tags, layers that don't collide, physics and time,
        /// the build's scenes, installed packages, Input System actions. Cached until those files change.
        public static string Settings()
        {
            try
            {
                var key = string.Join("|", new[] { "ProjectSettings/TagManager.asset", "ProjectSettings/DynamicsManager.asset", "ProjectSettings/TimeManager.asset",
                    "ProjectSettings/EditorBuildSettings.asset", "Packages/manifest.json" }.Select(f => File.Exists(f) ? File.GetLastWriteTimeUtc(f).Ticks.ToString() : "-"));
                if (key == settingsKey && EditorApplication.timeSinceStartup - settingsAt < 120) return settingsText;
                var sb = new StringBuilder();
                var builtinTags = new[] { "Untagged", "Respawn", "Finish", "EditorOnly", "MainCamera", "Player", "GameController" };
                var tags = UnityEditorInternal.InternalEditorUtility.tags.Where(t => !builtinTags.Contains(t)).ToList();
                if (tags.Count > 0) sb.Append("- custom tags: " + string.Join(", ", tags.Take(30)) + "\n");
                var named = Enumerable.Range(0, 32).Where(i => LayerMask.LayerToName(i).Length > 0).ToList();
                var off = named.SelectMany(a => named.Where(b => b >= a && Physics.GetIgnoreLayerCollision(a, b)).Select(b => LayerMask.LayerToName(a) + "×" + LayerMask.LayerToName(b))).ToList();
                if (off.Count > 0) sb.Append("- physics layers that do NOT collide: " + string.Join(", ", off.Take(25)) + (off.Count > 25 ? " …" : "") + "\n");
                if (Physics.gravity != new Vector3(0, -9.81f, 0) || Math.Abs(Time.fixedDeltaTime - 0.02f) > 1e-5f)
                    sb.Append($"- physics: gravity {V(Physics.gravity)}, fixed timestep {Time.fixedDeltaTime:0.####} s\n");
                var scenes = EditorBuildSettings.scenes.Where(s => s.enabled).Select(s => s.path).ToList();
                if (scenes.Count > 0) sb.Append("- scenes in the build (in order): " + string.Join(", ", scenes.Take(10)) + (scenes.Count > 10 ? " …" : "") + "\n");
                if (File.Exists("Packages/manifest.json"))
                {
                    var deps = (Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText("Packages/manifest.json"))["dependencies"] as Newtonsoft.Json.Linq.JObject)?.Properties()
                        .Select(p => p.Name).Where(n => !n.StartsWith("com.unity.modules.") && !n.StartsWith("com.unity.ide.") && n != "com.unity.collab-proxy" && n != "com.unity.test-framework" && n != "com.unity.timeline" && n != "com.unity.ugui" && n != "com.unity.visualscripting").ToList();
                    if (deps != null && deps.Count > 0) sb.Append("- packages: " + string.Join(", ", deps.Take(30)) + "\n");
                }
                foreach (var f in AssetDatabase.FindAssets("glob:\"*.inputactions\"", new[] { "Assets" }).Select(AssetDatabase.GUIDToAssetPath).Take(3))
                {
                    try
                    {
                        var j = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(f));
                        var maps = j["maps"]?.Select(m => (string)m["name"] + ": " + string.Join(", ", m["actions"]?.Select(a => (string)a["name"] +
                            (m["bindings"]?.FirstOrDefault(b => (string)b["action"] == (string)a["name"] && ((string)b["path"] ?? "").Length > 0) is Newtonsoft.Json.Linq.JToken bd ? " " + (string)bd["path"] : "")) ?? new string[0]));
                        if (maps != null) sb.Append($"- input actions {f}: " + string.Join(" | ", maps) + "\n");
                    }
                    catch { }
                }
                settingsKey = key; settingsAt = EditorApplication.timeSinceStartup; settingsText = sb.ToString();
                return settingsText;
            }
            catch { return ""; }
        }

        static bool Own(MonoBehaviour c) { var s = MonoScript.FromMonoBehaviour(c); var p = s ? AssetDatabase.GetAssetPath(s) : ""; return p.StartsWith("Assets/"); }

        /// An asset as the agent needs it: its type and real setup (a material's shader and values, a prefab's components, a script's
        /// users in the scene, an animator's parameters…), so it doesn't need a tool call to look.
        public static string AssetInfo(string path)
        {
            try
            {
                if (Directory.Exists(path)) return path + "  (folder)";
                var main = AssetDatabase.LoadMainAssetAtPath(path);
                if (main == null) return path;
                string Of(string what) => $"{path} ({what})";
                switch (main)
                {
                    case Material m:
                        return Of("material, shader " + m.shader.name) + ": " + string.Join("; ", MatProps(m).Take(12));
                    case GameObject g when path.EndsWith(".prefab"):
                        var src = PrefabUtility.GetCorrespondingObjectFromSource(g);
                        return Of("prefab" + (src ? ", variant of " + AssetDatabase.GetAssetPath(src) : "")) + ": " +
                            string.Join(", ", g.GetComponents<Component>().Where(c => c && !(c is Transform)).Select(c => c.GetType().Name)) +
                            $"; {g.transform.childCount} children" + (g.GetComponents<MonoBehaviour>().FirstOrDefault(Own) is MonoBehaviour mb ? $"; {mb.GetType().Name}: " + string.Join("; ", Fields(mb, 10)) : "");
                    case GameObject g:
                        return Of("model") + ": parts " + string.Join(", ", AssetDatabase.LoadAllAssetsAtPath(path).Where(x => x is Mesh || x is AnimationClip && !x.name.StartsWith("__preview"))
                            .Select(x => x.name + (x is Mesh me ? $" ({me.vertexCount} verts)" : " (clip)")).Take(10));
                    case MonoScript s:
                        var t = s.GetClass();
                        if (t == null) return Of("script");
                        var users = typeof(Component).IsAssignableFrom(t) ? UnityEngine.Object.FindObjectsByType(t, FindObjectsInactive.Include, FindObjectsSortMode.None) : new UnityEngine.Object[0];
                        return Of($"script, class {t.Name} : {t.BaseType?.Name}") + (users.Length > 0 ? $"; on {users.Length} scene object(s): " +
                            string.Join(", ", users.Take(5).Select(u => global::Hot.PathOf(((Component)u).gameObject))) : typeof(Component).IsAssignableFrom(t) ? "; on no object in the open scene" : "");
                    case UnityEditor.Animations.AnimatorController ac:
                        return Of("animator") + ": parameters " + string.Join(", ", ac.parameters.Select(p => p.name + ":" + p.type)) + "; states " +
                            string.Join(", ", ac.layers.SelectMany(l => l.stateMachine.states).Select(x => x.state.name).Take(15));
                    case AnimationClip clip:
                        return Of($"animation, {clip.length:0.##} s{(clip.isLooping ? ", loops" : "")}, {clip.events.Length} events");
                    case Texture2D tex:
                        return Of($"texture {tex.width}×{tex.height}" + (AssetImporter.GetAtPath(path) is TextureImporter ti ? ", " + ti.textureType : ""));
                    case AudioClip au:
                        return Of($"sound, {au.length:0.##} s");
                    case SceneAsset:
                        return Of("scene");
                    case ScriptableObject so:
                        return Of(so.GetType().Name) + ": " + string.Join("; ", Fields(so, 14));
                    default:
                        return Of(main.GetType().Name);
                }
            }
            catch { return path; }
        }

        static IEnumerable<string> MatProps(Material m)
        {
            var sh = m.shader;
            for (int i = 0; i < sh.GetPropertyCount(); i++)
            {
                if ((sh.GetPropertyFlags(i) & UnityEngine.Rendering.ShaderPropertyFlags.HideInInspector) != 0) continue;
                var n = sh.GetPropertyName(i);
                string v = sh.GetPropertyType(i) switch
                {
                    UnityEngine.Rendering.ShaderPropertyType.Color => "#" + ColorUtility.ToHtmlStringRGBA(m.GetColor(n)),
                    UnityEngine.Rendering.ShaderPropertyType.Float or UnityEngine.Rendering.ShaderPropertyType.Range => m.GetFloat(n).ToString("0.###"),
                    UnityEngine.Rendering.ShaderPropertyType.Texture => m.GetTexture(n) ? m.GetTexture(n).name : null,
                    _ => null,
                };
                if (v != null) yield return n + " " + v;
            }
        }

        /// A component's or asset's serialized fields as "name = value" (a missing reference says so).
        public static IEnumerable<string> Fields(UnityEngine.Object o, int max)
        {
            var so = new SerializedObject(o); var it = so.GetIterator(); bool enter = true; int n = 0;
            while (it.NextVisible(enter))
            {
                enter = false;
                if (it.name == "m_Script") continue;
                yield return it.name + " = " + Val(it);
                if (++n >= max) { yield return "…"; yield break; }
            }
        }

        internal static string Val(SerializedProperty p)
        {
            switch (p.propertyType)
            {
                case SerializedPropertyType.Integer: return p.intValue.ToString();
                case SerializedPropertyType.Boolean: return p.boolValue ? "true" : "false";
                case SerializedPropertyType.Float: return p.floatValue.ToString("0.###");
                case SerializedPropertyType.String: return "\"" + Cut(p.stringValue, 40) + "\"";
                case SerializedPropertyType.Color: return "#" + ColorUtility.ToHtmlStringRGBA(p.colorValue);
                case SerializedPropertyType.Enum: return p.enumValueIndex >= 0 && p.enumValueIndex < p.enumDisplayNames.Length ? p.enumDisplayNames[p.enumValueIndex] : p.intValue.ToString();
                case SerializedPropertyType.Vector2: return p.vector2Value.ToString();
                case SerializedPropertyType.Vector3: return V(p.vector3Value);
                case SerializedPropertyType.ObjectReference:
                    if (p.objectReferenceValue) { var ap = AssetDatabase.GetAssetPath(p.objectReferenceValue); return ap.Length > 0 ? ap : p.objectReferenceValue is Component rc ? global::Hot.PathOf(rc.gameObject) : p.objectReferenceValue is GameObject rg ? global::Hot.PathOf(rg) : p.objectReferenceValue.name; }
                    return p.objectReferenceInstanceIDValue != 0 ? "MISSING (broken reference)" : "None";
                default: return p.isArray ? $"[{p.arraySize}]" : p.hasVisibleChildren ? "{…}" : p.propertyType.ToString();
            }
        }

        static string Cut(string s, int n) => s == null ? "" : s.Length > n ? s.Substring(0, n) + "…" : s;
        static string V(Vector3 v) => $"({v.x:0.##}, {v.y:0.##}, {v.z:0.##})";
    }
}
