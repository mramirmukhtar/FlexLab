using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace FlexLab.Live.Hot
{
    /// Inspector tweaks made during Play are not lost: after leaving Play they are applied to the same scene objects
    /// (the scene is marked dirty — save as usual). Only a person's Inspector edits (values the game code doesn't change).
    [InitializeOnLoad]
    public static class HotTweaks
    {
        public static bool Enabled { get => EditorPrefs.GetBool("FlexLab.Hot.KeepTweaks", true); set => EditorPrefs.SetBool("FlexLab.Hot.KeepTweaks", value); }
        const string Key = "FlexLab.Hot.Tweaks";

        [Serializable] class Tweak { public string scene, path, comp, prop, value, refPath, refAsset, refComp; public int index; public bool forced; }
        [Serializable] class List { public List<Tweak> items = new(); }

        static readonly Dictionary<string, Tweak> tweaks = new();

        const string Journal = "Library/FlexLabLive/play-journal-tweaks.json";
        static bool waiting;
        static HotTweaks()
        {
            Undo.postprocessModifications += OnModified;
            // Unity crashed in Play: tweaks come from the journal on disk.
            if (!EditorApplication.isPlayingOrWillChangePlaymode && System.IO.File.Exists(Journal) && SessionState.GetString(Key, "").Length == 0)
            {
                try { SessionState.SetString(Key, System.IO.File.ReadAllText(Journal)); Later.Run(Apply); } catch { }
            }
            EditorApplication.playModeStateChanged += s =>
            {
                if (s == PlayModeStateChange.ExitingPlayMode && tweaks.Count > 0)
                {
                    var keep = tweaks.Values.Where(t => t.forced || StillSame(t)).ToList(); // the game code changes this field itself — not a person's tweak (unless kept on purpose)
                    var json = JsonUtility.ToJson(new List { items = keep });
                    SessionState.SetString(Key, json);
                }
                if (s == PlayModeStateChange.EnteredPlayMode) tweaks.Clear();
                if (s == PlayModeStateChange.EnteredEditMode) Apply();
            };
        }

        static readonly HashSet<string> Skip = new() { "m_ObjectHideFlags", "m_CorrespondingSourceObject", "m_PrefabInstance", "m_PrefabAsset", "m_GameObject",
            "m_Father", "m_Children", "m_Component", "m_Script", "m_EditorHideFlags", "m_EditorClassIdentifier", "m_RootOrder" };

        /// Keep the values an existing scene object (or one component) has right now: after Play they are put back on the same
        /// scene object — even if the game itself changes them (Hot.Keep on an object that was already in the scene).
        public static int KeepValues(Object obj)
        {
            if (!EditorApplication.isPlaying || obj == null) return 0;
            var go = obj is Component oc ? oc.gameObject : obj as GameObject;
            if (!go || !go.scene.IsValid()) return 0;
            var targets = obj is Component one ? new Object[] { one } : new Object[] { go }.Concat(go.GetComponents<Component>().Where(c => c)).ToArray();
            int n = 0;
            foreach (var target in targets)
            {
                var so = new SerializedObject(target); var it = so.GetIterator();
                for (bool enter = true; it.Next(enter); )
                {
                    // into structs and vectors (position x/y/z, rotation x/y/z/w, colors…), not into strings or references
                    enter = it.hasChildren && !Skip.Contains(it.name) && it.propertyType != SerializedPropertyType.String && it.propertyType != SerializedPropertyType.ObjectReference;
                    if (Skip.Contains(it.name) || it.propertyPath.Contains("m_Children")) { enter = false; continue; }
                    var t = new Tweak { scene = go.scene.path, path = Path(go.transform), comp = target is Component ? target.GetType().FullName : "",
                        index = target is Component cc ? Array.IndexOf(go.GetComponents(cc.GetType()), cc) : 0, prop = it.propertyPath, forced = true };
                    if (it.propertyType == SerializedPropertyType.ObjectReference)
                    {
                        var r = it.objectReferenceValue;
                        if (r && EditorUtility.IsPersistent(r)) t.refAsset = AssetDatabase.GetAssetPath(r) + "|" + r.name;
                        else if (r) { var rg = r is Component rc ? rc.gameObject : r as GameObject; if (!rg || !rg.scene.IsValid()) continue; t.refPath = Path(rg.transform); t.refComp = r is Component ? r.GetType().FullName : ""; }
                    }
                    else if (it.propertyType is SerializedPropertyType.Integer or SerializedPropertyType.LayerMask or SerializedPropertyType.Character
                             or SerializedPropertyType.Enum or SerializedPropertyType.Boolean or SerializedPropertyType.Float or SerializedPropertyType.String)
                        t.value = Str(it);
                    else continue;
                    tweaks[t.scene + "|" + t.path + "|" + t.comp + "|" + t.index + "|" + t.prop] = t; n++;
                }
            }
            try { System.IO.Directory.CreateDirectory("Library/FlexLabLive"); System.IO.File.WriteAllText(Journal, JsonUtility.ToJson(new List { items = tweaks.Values.ToList() })); } catch { }
            return n;
        }

        /// What the person changed in the Inspector in Play since the last savepoint (object id, field): a savepoint restore leaves these.
        internal static readonly HashSet<(int id, string field)> Touched = new();
        static UndoPropertyModification[] OnModified(UndoPropertyModification[] mods)
        {
            if (EditorApplication.isPlaying)
                foreach (var m in mods)
                    if (m.currentValue?.target is Object to && to && m.currentValue.propertyPath is string pp)
                        Touched.Add((to.GetInstanceID(), pp.Split('.')[0]));
            if (!EditorApplication.isPlaying || !Enabled) return mods;
            foreach (var m in mods)
            {
                var cur = m.currentValue;
                if (cur?.target == null || EditorUtility.IsPersistent(cur.target)) continue; // assets are saved anyway
                var go = cur.target is Component c ? c.gameObject : cur.target as GameObject;
                if (!go || !go.scene.IsValid()) continue;
                var t = new Tweak
                {
                    scene = go.scene.path, path = Path(go.transform),
                    comp = cur.target is Component ? cur.target.GetType().FullName : "",
                    index = cur.target is Component cc ? Array.IndexOf(go.GetComponents(cc.GetType()), cc) : 0,
                    prop = cur.propertyPath, value = cur.value,
                };
                if (cur.objectReference)
                {
                    if (EditorUtility.IsPersistent(cur.objectReference)) t.refAsset = AssetDatabase.GetAssetPath(cur.objectReference) + "|" + cur.objectReference.name;
                    else
                    {
                        var rg = cur.objectReference is Component rc ? rc.gameObject : cur.objectReference as GameObject;
                        if (rg) { t.refPath = Path(rg.transform); t.refComp = cur.objectReference is Component ? cur.objectReference.GetType().FullName : ""; }
                    }
                }
                var key = t.scene + "|" + t.path + "|" + t.comp + "|" + t.index + "|" + t.prop;
                if (tweaks.TryGetValue(key, out var was) && was.forced) continue;   // kept on purpose (Hot.Keep): its value as it was then
                tweaks[key] = t;
            }
            if (tweaks.Count > 0)
                try { System.IO.Directory.CreateDirectory("Library/FlexLabLive"); System.IO.File.WriteAllText(Journal, JsonUtility.ToJson(new List { items = tweaks.Values.ToList() })); } catch { }
            return mods;
        }

        static bool StillSame(Tweak t)
        {
            try
            {
                var scene = SceneManager.GetSceneByPath(t.scene);
                var go = scene.IsValid() ? Find(scene, t.path) : null;
                if (!go) return false;
                Object target = go;
                if (t.comp.Length > 0)
                {
                    var comps = go.GetComponents<Component>().Where(c => c && c.GetType().FullName == t.comp).ToArray();
                    if (t.index >= comps.Length) return false;
                    target = comps[t.index];
                }
                var p = new SerializedObject(target).FindProperty(t.prop);
                if (p == null) return false;
                if (p.propertyType == SerializedPropertyType.ObjectReference) return true;
                return Str(p) == (t.value ?? "");
            }
            catch { return false; }
        }

        static string Str(SerializedProperty p)
        {
            var inv = CultureInfo.InvariantCulture;
            switch (p.propertyType)
            {
                case SerializedPropertyType.Integer: case SerializedPropertyType.LayerMask: case SerializedPropertyType.Character: return p.longValue.ToString(inv);
                case SerializedPropertyType.Enum: return p.intValue.ToString(inv);
                case SerializedPropertyType.Boolean: return p.boolValue ? "1" : "0";
                case SerializedPropertyType.Float: return p.floatValue.ToString(inv);
                case SerializedPropertyType.String: return p.stringValue;
                default: return "";
            }
        }

        internal static string Path(Transform t)
        {
            var parts = new List<string>();
            for (; t; t = t.parent) parts.Insert(0, t.name + "#" + t.GetSiblingIndex());
            return string.Join("/", parts);
        }

        internal static GameObject Find(Scene scene, string path)
        {
            var parts = path.Split('/');
            Transform cur = null;
            foreach (var p in parts)
            {
                var name = p.Substring(0, p.LastIndexOf('#')); int idx = int.Parse(p.Substring(p.LastIndexOf('#') + 1));
                IEnumerable<Transform> kids = cur ? cur.Cast<Transform>() : scene.GetRootGameObjects().Select(g => g.transform);
                var list = kids.ToList();
                cur = idx < list.Count && list[idx].name == name ? list[idx] : list.FirstOrDefault(k => k.name == name);
                if (!cur) return null;
            }
            return cur ? cur.gameObject : null;
        }

        static void Apply()
        {
            HotKeep.ReloadChangedScenes();   // first, a scene that was changed on disk during Play
            var json = SessionState.GetString(Key, "");
            SessionState.EraseString(Key);
            try { System.IO.File.Delete(Journal); } catch { }
            if (json.Length == 0) return;
            var list = JsonUtility.FromJson<List>(json).items;
            int ok = 0; var names = new List<string>(); var later = new List<Tweak>(); var cleanBefore = new Dictionary<string, bool>();
            // all values of one object go in one step: a rotation set x, then y… one by one gets re-normalized each time and drifts
            var pending = new Dictionary<Object, SerializedObject>();
            foreach (var t in list)
            {
                var scene = SceneManager.GetSceneByPath(t.scene);
                if (!scene.IsValid() || !scene.isLoaded) { later.Add(t); continue; }   // scene isn't open — wait for it
                var go = Find(scene, t.path);
                if (!go) continue;
                Object target = go;
                if (t.comp.Length > 0)
                {
                    var comps = go.GetComponents<Component>().Where(c => c && c.GetType().FullName == t.comp).ToArray();
                    if (t.index >= comps.Length) continue;
                    target = comps[t.index];
                }
                if (!pending.TryGetValue(target, out var so)) pending[target] = so = new SerializedObject(target);
                var p = so.FindProperty(t.prop);
                if (p == null || !Set(p, t, scene)) continue;
                if (!cleanBefore.ContainsKey(scene.path)) cleanBefore[scene.path] = !scene.isDirty;
                EditorSceneManager.MarkSceneDirty(scene);
                ok++; names.Add(go.name + (t.comp.Length > 0 ? "." + t.comp.Split('.').Last() : "") + "." + t.prop);
            }
            foreach (var kv in pending) { Undo.RecordObject(kv.Key, "FlexLab: tweak from Play"); kv.Value.ApplyModifiedProperties(); }
            if (later.Count > 0)
            {
                var j = JsonUtility.ToJson(new List { items = later });
                SessionState.SetString(Key, j);
                try { System.IO.File.WriteAllText(Journal, j); } catch { }
                if (!waiting) { waiting = true; EditorSceneManager.sceneOpened += (sc, m) => Later.Run(Apply); }
            }
            if (ok > 0)
            {
                // The scene had no unsaved edits of its own — save it right away (so tweaks aren't lost in a crash).
                bool saved = true;
                foreach (var kv in cleanBefore) { var sc = SceneManager.GetSceneByPath(kv.Key); if (kv.Value && sc.IsValid()) EditorSceneManager.SaveScene(sc); else saved = false; }
                var msg = $"kept tweaks from Play ({ok}): {string.Join(", ", names.Distinct().Take(8))} — " + (saved ? "scene saved" : "scene changed, please save it");
                FlexLog.Log("[hot] " + msg);
                HotReload.Report("OK", msg, new string[0]);
                HotKeep.Receipt(msg);
            }
        }

        static bool Set(SerializedProperty p, Tweak t, Scene scene)
        {
            var v = t.value ?? "";
            var inv = CultureInfo.InvariantCulture;
            switch (p.propertyType)
            {
                case SerializedPropertyType.Integer: case SerializedPropertyType.LayerMask: case SerializedPropertyType.Character:
                    if (long.TryParse(v, NumberStyles.Any, inv, out var l)) { p.longValue = l; return true; } return false;
                case SerializedPropertyType.Enum: if (int.TryParse(v, out var e)) { p.intValue = e; return true; } return false;
                case SerializedPropertyType.Boolean: p.boolValue = v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase); return true;
                case SerializedPropertyType.Float: if (double.TryParse(v, NumberStyles.Any, inv, out var d)) { p.doubleValue = d; return true; } return false;
                case SerializedPropertyType.String: p.stringValue = v; return true;
                case SerializedPropertyType.ObjectReference:
                    if (!string.IsNullOrEmpty(t.refAsset))
                    {
                        var q = t.refAsset.Split('|');
                        p.objectReferenceValue = AssetDatabase.LoadAllAssetsAtPath(q[0]).FirstOrDefault(a => a.name == q[1]) ?? AssetDatabase.LoadMainAssetAtPath(q[0]);
                        return true;
                    }
                    if (!string.IsNullOrEmpty(t.refPath))
                    {
                        var g = Find(scene, t.refPath);
                        if (!g) return false;
                        p.objectReferenceValue = string.IsNullOrEmpty(t.refComp) ? (Object)g : g.GetComponents<Component>().FirstOrDefault(c => c && c.GetType().FullName == t.refComp);
                        return true;
                    }
                    p.objectReferenceValue = null; return true;
                default: return false;
            }
        }
    }
}
