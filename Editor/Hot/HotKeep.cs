using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace FlexLab.Live.Hot
{
    /// What you make in Play stays after Play:
    /// - objects and components a person added by hand in Play (Hierarchy, Inspector, dragged-in prefab);
    /// - whatever the agent marked: Hot.Keep(object or component) — into the scene, Hot.Keep(x, "Assets/…prefab") — into a prefab;
    /// - values of new fields set in the Inspector in the "New in Play" block.
    /// After leaving Play (and Unity compiling, if code changed) all of this shows up in the scene/prefab with its values.
    /// The scene saves itself if it had no other unsaved edits; otherwise it is marked dirty.
    [InitializeOnLoad]
    public static class HotKeep
    {
        public static bool Enabled { get => EditorPrefs.GetBool("FlexLab.Hot.Keep", true); set => EditorPrefs.SetBool("FlexLab.Hot.Keep", value); }
        const string Key = "FlexLab.Hot.KeepData";

        [Serializable] internal class Prop { public string path, value, refId, refPath, refComp; public int type, refIndex; }
        [Serializable] internal class Comp { public string type; public int index; public List<Prop> props = new(); }
        [Serializable] internal class Obj
        {
            public string scene, prefab, path, name, tag; public bool created, active = true; public int layer, sibling = -1;
            public Vector3 pos, scale = Vector3.one; public Quaternion rot = Quaternion.identity;
            public List<Comp> comps = new(); [NonSerialized] public List<Obj> children = new(); public List<int> kids = new();
        }
        /// Flat in JSON (JsonUtility can't nest deeper than 10): roots in items, children in nodes by index.
        [Serializable] class Store
        {
            public List<Obj> items = new(); public List<Obj> nodes = new();
            public string Pack()
            {
                nodes.Clear();
                int Flat(Obj o) { o.kids = o.children.Select(Flat).ToList(); nodes.Add(o); return nodes.Count - 1; }
                foreach (var r in items) r.kids = r.children.Select(Flat).ToList();
                return JsonUtility.ToJson(this);
            }
            public static Store Unpack(string json)
            {
                var st = JsonUtility.FromJson<Store>(json);
                foreach (var o in st.items.Concat(st.nodes)) o.children = (o.kids ?? new List<int>()).Where(i => i >= 0 && i < st.nodes.Count).Select(i => st.nodes[i]).ToList();
                return st;
            }
        }

        static readonly HashSet<int> original = new();                 // scene objects and components when Play was entered
        static readonly Dictionary<int, string> keep = new();         // instanceID → prefab (or "")
        static readonly Dictionary<int, HashSet<string>> fieldEdits = new(); // component → new fields set in the Inspector

        static HotKeep()
        {
            EditorApplication.playModeStateChanged += s =>
            {
                if (s == PlayModeStateChange.EnteredPlayMode) { Remember(); }
                if (s == PlayModeStateChange.EnteredEditMode) { ReloadChangedScenes(); Later.Run(() => Apply(false)); }
                // Play is started again before the queue was processed (agent restart, RESTART) — apply before entering.
                if (s == PlayModeStateChange.ExitingEditMode && SessionState.GetString(Key, "").Length > 0)
                {
                    if (!Missing()) Apply(true, true);
                    else
                    {
                        // New classes aren't compiled yet (code changed in Play) — cancel this Play entry: compile, keep what was made, enter again.
                        EditorApplication.isPlaying = false;
                        SessionState.SetBool(ReenterKey, true);
                        FlexLog.Log("[hot] compiling code to keep what was made in Play in the scene — Play will start by itself");
                        Later.Run(() => AssetDatabase.Refresh());
                    }
                }
            };
            ObjectChangeEvents.changesPublished += OnChanges;
            EditorApplication.update += WriteJournal;
            // Unity crashed in Play (or before applying): the journal exists but memory is empty → apply on startup.
            if (!EditorApplication.isPlayingOrWillChangePlaymode && File.Exists(Journal) && SessionState.GetString(Key, "").Length == 0)
            {
                try { SessionState.SetString(Key, File.ReadAllText(Journal)); FlexLog.Log("[hot] Unity closed before Play ended — restoring what was made in Play from the journal"); } catch { }
            }
            // After a script reload (new classes now exist) — apply what was postponed.
            if (!EditorApplication.isPlayingOrWillChangePlaymode && SessionState.GetString(Key, "").Length > 0)
                Later.Run(() => Apply(true));
            else if (!EditorApplication.isPlayingOrWillChangePlaymode && SessionState.GetBool(ReenterKey, false))
                Later.Run(Reenter);
        }
        const string ReenterKey = "FlexLab.Hot.KeepReenter";
        static void Reenter()
        {
            if (!SessionState.GetBool(ReenterKey, false) || EditorApplication.isPlayingOrWillChangePlaymode) return;
            if (EditorApplication.isCompiling || TypingHold.Holding) { Later.Run(Reenter); return; }   // not while someone types in the chat: it freezes Unity
            SessionState.SetBool(ReenterKey, false);
            AgentPlay.EnterQuiet();
        }
        static bool Missing()
        {
            try { return Store.Unpack(SessionState.GetString(Key, "")).items.Any(o => AllComps(o).Any(c => Resolve(c.type) == null)); }
            catch { return false; }
        }

        // ── in Play ──
        const string TimesKey = "FlexLab.Hot.SceneTimes";
        /// The scene was edited on disk during Play (the agent wrote to the .unity) — after Play Unity would bring back the old one from memory.
        /// Reload it from disk if memory has no unsaved edits of its own. Runs before tweaks and "keep from Play".
        internal static void ReloadChangedScenes()
        {
            var times = SessionState.GetString(TimesKey, "");
            SessionState.EraseString(TimesKey);
            if (times.Length == 0 || EditorApplication.isPlayingOrWillChangePlaymode) return;
            var changed = new List<string>();
            foreach (var line in times.Split('\n'))
            {
                var i = line.LastIndexOf('|');
                if (i <= 0) continue;
                var path = line.Substring(0, i);
                if (!long.TryParse(line.Substring(i + 1), out var t) || !System.IO.File.Exists(path)) continue;
                if (System.IO.File.GetLastWriteTimeUtc(path).Ticks <= t) continue;
                var sc = SceneManager.GetSceneByPath(path);
                if (sc.IsValid() && sc.isLoaded && !sc.isDirty) changed.Add(path);
            }
            if (changed.Count == 0) return;
            bool single = SceneManager.sceneCount == 1;
            foreach (var path in changed)
            {
                if (single) EditorSceneManager.OpenScene(path, OpenSceneMode.Single);
                else { EditorSceneManager.CloseScene(SceneManager.GetSceneByPath(path), true); EditorSceneManager.OpenScene(path, OpenSceneMode.Additive); }
            }
            var msg = "scene changed on disk during Play — reloaded it from disk: " + string.Join(", ", changed.Select(System.IO.Path.GetFileNameWithoutExtension));
            FlexLog.Log("[hot] " + msg);
            HotReload.Report("OK", msg, new string[0]);
        }

        static void Remember()
        {
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var sc = SceneManager.GetSceneAt(i);
                if (!string.IsNullOrEmpty(sc.path) && System.IO.File.Exists(sc.path)) sb.Append(sc.path).Append('|').Append(System.IO.File.GetLastWriteTimeUtc(sc.path).Ticks).Append('\n');
            }
            if (sb.Length > 0) SessionState.SetString(TimesKey, sb.ToString());
            original.Clear();
            foreach (var go in Object.FindObjectsByType<GameObject>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                original.Add(go.GetInstanceID());
                foreach (var c in go.GetComponents<Component>()) if (c) original.Add(c.GetInstanceID());
            }
        }
        static void Forget() { original.Clear(); keep.Clear(); fieldEdits.Clear(); }
        /// Called from HotReload when leaving Play — before the values of new fields are reset.
        internal static void Exiting() { try { if (Enabled) Save(); } catch (Exception e) { FlexLog.LogWarning("[hot] could not record what was made in Play: " + e.Message); Receipt("NOT kept — could not record what was made in Play: " + e.Message); } Forget(); }

        /// Keep after Play: an object created in the game (whole, with children) or a component added in the game.
        /// prefab — path to a prefab: added components (and their values) go into it (for spawned objects); a prefab that
        /// doesn't exist yet is made from the whole object.
        /// Returns what will be written after Play (or why nothing will).
        public static string Keep(Object o, string prefab = null)
        {
            if (!EditorApplication.isPlaying) return "Hot.Keep: works only in Play — nothing will be kept";
            if (!o) return "Hot.Keep: no object — nothing will be kept";
            if (!Enabled) return "Hot.Keep: keeping what was made in Play is off (FlexLab settings) — nothing will be kept";
            var go = o as GameObject ?? (o as Component)?.gameObject;
            var what = o is Component oc ? $"component {go.name}.{oc.GetType().Name}" : go.name;
            if (!string.IsNullOrEmpty(prefab))
            {
                keep[o.GetInstanceID()] = prefab;
                return File.Exists(prefab) ? $"Hot.Keep: after Play {what} (components added in Play, with their values) goes into prefab {prefab}"
                                           : $"Hot.Keep: after Play {go.transform.root.name} (whole, with children) is saved as a new prefab {prefab}";
            }
            if (string.IsNullOrEmpty(go.scene.path))
                return $"Hot.Keep: {go.name} is in no saved scene (DontDestroyOnLoad or an unsaved scene) — nothing will be kept; keep it into a prefab: Hot.Keep(x, \"Assets/….prefab\")";
            keep[o.GetInstanceID()] = "";
            var scene = Path.GetFileNameWithoutExtension(go.scene.path);
            var top = go.transform; while (top.parent && !original.Contains(top.parent.gameObject.GetInstanceID())) top = top.parent;
            if (!original.Contains(top.gameObject.GetInstanceID())) return $"Hot.Keep: after Play the new object {top.name} (whole, with children) is added to scene {scene}";
            if (o is Component && !original.Contains(o.GetInstanceID())) return $"Hot.Keep: after Play {what} is added to {go.name} in scene {scene}";
            return $"Hot.Keep: after Play the current values of {what} (position, fields…{(o is GameObject ? ", components added in Play" : "")}) are put back in scene {scene}";
        }

        /// What was kept after Play (or what failed), one line — for the chat; the next check's result starts with it too.
        public static event Action<string> Kept;
        const string ReceiptKey = "FlexLab.Hot.KeptReceipt";
        internal static void Receipt(string line)
        {
            line = "after Play: " + line;
            SessionState.SetString(ReceiptKey, (SessionState.GetString(ReceiptKey, "") + "\n" + line).Trim());
            try { if (File.Exists(HotReload.RunResult)) File.AppendAllText(HotReload.RunResult, line + "\n"); } catch { }
            try { Kept?.Invoke(line); } catch (Exception e) { FlexLog.LogException(e); }
        }
        internal static string TakeReceipt() { var s = SessionState.GetString(ReceiptKey, ""); if (s.Length > 0) SessionState.EraseString(ReceiptKey); return s; }

        public static void FieldEdited(Component c, string field)
        {
            if (!EditorApplication.isPlaying || !c) return;
            if (!fieldEdits.TryGetValue(c.GetInstanceID(), out var set)) fieldEdits[c.GetInstanceID()] = set = new HashSet<string>();
            set.Add(field);
        }

        static void OnChanges(ref ObjectChangeEventStream stream)
        {
            if (!EditorApplication.isPlaying || !Enabled) return;
            for (int i = 0; i < stream.length; i++)
            {
                switch (stream.GetEventType(i))
                {
                    case ObjectChangeKind.CreateGameObjectHierarchy:
                        stream.GetCreateGameObjectHierarchyEvent(i, out var cr);
                        if (EditorUtility.InstanceIDToObject(cr.instanceId) is GameObject g && g.scene.IsValid()) keep[g.GetInstanceID()] = "";
                        break;
                    case ObjectChangeKind.ChangeGameObjectStructure:
                        stream.GetChangeGameObjectStructureEvent(i, out var st);
                        if (EditorUtility.InstanceIDToObject(st.instanceId) is GameObject sg)
                            foreach (var c in sg.GetComponents<Component>()) if (c && !original.Contains(c.GetInstanceID())) keep[c.GetInstanceID()] = "";
                        break;
                }
            }
        }

        // ── snapshot when leaving Play ──
        // Journal on disk: what was made in Play survives a Unity crash (applied on the next start).
        internal const string Journal = "Library/FlexLabLive/play-journal-keep.json";
        static double journalAt;
        static void WriteJournal()
        {
            if (!EditorApplication.isPlaying || EditorApplication.timeSinceStartup - journalAt < 3 || (keep.Count == 0 && fieldEdits.Count == 0)) return;
            journalAt = EditorApplication.timeSinceStartup;
            try
            {
                var st = Collect();
                var prev = SessionState.GetString(Key, "");
                if (prev.Length > 0) st.items.InsertRange(0, Store.Unpack(prev).items);
                if (st.items.Count == 0) return;
                Directory.CreateDirectory(Path.GetDirectoryName(Journal));
                File.WriteAllText(Journal + ".tmp", st.Pack());
                // swapped in whole (a crash mid-write leaves the previous journal, not half a file)
                if (File.Exists(Journal)) File.Replace(Journal + ".tmp", Journal, null); else File.Move(Journal + ".tmp", Journal);
            }
            catch { }
        }

        static void Save()
        {
            var store = Collect();
            if (store.items.Count == 0) return;
            var prev = SessionState.GetString(Key, "");   // not applied yet (Play restart) — don't lose it
            if (prev.Length > 0) { try { store.items.InsertRange(0, Store.Unpack(prev).items); } catch { } }
            SessionState.SetString(Key, store.Pack());
            try { Directory.CreateDirectory(Path.GetDirectoryName(Journal)); File.WriteAllText(Journal, SessionState.GetString(Key, "")); } catch { }
        }

        static Store Collect()
        {
            var store = new Store();
            var done = new HashSet<int>();
            foreach (var kv in keep)
            {
                var o = EditorUtility.InstanceIDToObject(kv.Key);
                if (!o || done.Contains(kv.Key)) continue;
                var go = o as GameObject ?? (o as Component)?.gameObject;
                if (!go || !go.scene.IsValid()) continue;
                var prefab = kv.Value;
                if (prefab.Length > 0)
                {
                    // Into a prefab: for an object — its components (and children's) beyond those already in the prefab; for a component — just it.
                    var root = go.transform.root;
                    Obj rec;
                    if (o is Component one)
                    {
                        rec = new Obj { name = root.name };
                        var cur = rec;
                        var chain = new List<Transform>();
                        for (var t = go.transform; t != root; t = t.parent) chain.Insert(0, t);
                        foreach (var t in chain) { var ch = new Obj { name = t.name }; cur.children.Add(ch); cur = ch; }
                        cur.comps.Add(SnapComp(one, go));
                        // index among components of the same type, but the prefab may have fewer: "add if missing"
                    }
                    else rec = Snap(root.gameObject, true, null);
                    rec.prefab = prefab; store.items.Add(rec); done.Add(kv.Key);
                    continue;
                }
                // An object created in Play — whole (from its topmost ancestor created in Play).
                var top = go;
                while (top.transform.parent && !original.Contains(top.transform.parent.gameObject.GetInstanceID())) top = top.transform.parent.gameObject;
                if (!original.Contains(top.GetInstanceID()))
                {
                    if (done.Add(top.GetInstanceID())) store.items.Add(Snap(top, true, null));
                    continue;
                }
                // A component added in Play to a scene object.
                if (o is Component comp)
                {
                    var rec = store.items.FirstOrDefault(r => !r.created && r.prefab == null && r.path == HotTweaks.Path(go.transform) && r.scene == go.scene.path);
                    if (rec == null) store.items.Add(rec = new Obj { scene = go.scene.path, path = HotTweaks.Path(go.transform), prefab = null });
                    rec.comps.Add(SnapComp(comp, go));
                    done.Add(kv.Key);
                }
                else // whole scene object: all components added in Play
                {
                    var rec = new Obj { scene = go.scene.path, path = HotTweaks.Path(go.transform), prefab = null };
                    foreach (var c in go.GetComponents<Component>()) if (c && !original.Contains(c.GetInstanceID())) rec.comps.Add(SnapComp(c, go));
                    if (rec.comps.Count > 0) store.items.Add(rec);
                    done.Add(kv.Key);
                }
            }
            // New fields set in the Inspector on scene objects.
            foreach (var kv in fieldEdits)
            {
                if (!(EditorUtility.InstanceIDToObject(kv.Key) is Component c) || !c || done.Contains(kv.Key)) continue;
                if (!original.Contains(c.GetInstanceID())) continue; // component from Play — its values are already in the snapshot if it was kept
                var go = c.gameObject;
                var comp = new Comp { type = TypeName(c.GetType()), index = Array.IndexOf(go.GetComponents(c.GetType()), c) };
                foreach (var (name, t, v, _) in HotFields.Of(c, false)) if (kv.Value.Contains(name)) comp.props.Add(Value(name, v, t, go));
                if (comp.props.Count == 0) continue;
                var rec = new Obj { scene = go.scene.path, path = HotTweaks.Path(go.transform), prefab = null };
                rec.comps.Add(comp); comp.type = "=" + comp.type; // "=" — existing component: only set values
                store.items.Add(rec);
            }
            return store;
        }

        static Obj Snap(GameObject go, bool created, Transform root)
        {
            var t = go.transform;
            var o = new Obj
            {
                scene = go.scene.path, created = created, name = go.name, tag = go.tag, layer = go.layer, active = go.activeSelf,
                path = t.parent ? HotTweaks.Path(t.parent) : "", sibling = t.GetSiblingIndex(),
                pos = t.localPosition, rot = t.localRotation, scale = t.localScale, prefab = null,
            };
            foreach (var c in go.GetComponents<Component>()) if (c && !(c is Transform)) o.comps.Add(SnapComp(c, go));
            foreach (Transform ch in t) o.children.Add(Snap(ch.gameObject, true, root ?? t));
            return o;
        }

        static readonly HashSet<string> skip = new() { "m_Script", "m_GameObject", "m_ObjectHideFlags", "m_CorrespondingSourceObject", "m_PrefabInstance", "m_PrefabAsset", "m_EditorHideFlags", "m_EditorClassIdentifier" };

        static Comp SnapComp(Component c, GameObject go)
        {
            var comp = new Comp { type = TypeName(c.GetType()), index = Array.IndexOf(go.GetComponents(c.GetType()), c) };
            try
            {
                var so = new SerializedObject(c);
                var it = so.GetIterator();
                bool enter = true;
                while (it.NextVisible(enter))
                {
                    enter = it.propertyType == SerializedPropertyType.Generic;
                    if (skip.Contains(it.propertyPath)) { enter = false; continue; }
                    var p = Leaf(it, go);
                    if (p != null) comp.props.Add(p);
                }
            }
            catch { }
            foreach (var (name, t, v, _) in HotFields.Of(c, false)) comp.props.Add(Value(name, v, t, go));
            return comp;
        }

        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        static string F(float f) => f.ToString("R", Inv);

        static Prop Leaf(SerializedProperty p, GameObject self)
        {
            var r = new Prop { path = p.propertyPath, type = (int)p.propertyType };
            switch (p.propertyType)
            {
                case SerializedPropertyType.Integer: case SerializedPropertyType.LayerMask: case SerializedPropertyType.Character: r.value = p.longValue.ToString(Inv); break;
                case SerializedPropertyType.ArraySize: r.value = p.intValue.ToString(Inv); break;
                case SerializedPropertyType.Enum: r.value = p.intValue.ToString(Inv); break;
                case SerializedPropertyType.Boolean: r.value = p.boolValue ? "1" : "0"; break;
                case SerializedPropertyType.Float: r.value = p.doubleValue.ToString("R", Inv); break;
                case SerializedPropertyType.String: r.value = p.stringValue; break;
                case SerializedPropertyType.Color: { var c = p.colorValue; r.value = $"{F(c.r)} {F(c.g)} {F(c.b)} {F(c.a)}"; break; }
                case SerializedPropertyType.Vector2: { var v = p.vector2Value; r.value = $"{F(v.x)} {F(v.y)}"; break; }
                case SerializedPropertyType.Vector3: { var v = p.vector3Value; r.value = $"{F(v.x)} {F(v.y)} {F(v.z)}"; break; }
                case SerializedPropertyType.Vector4: { var v = p.vector4Value; r.value = $"{F(v.x)} {F(v.y)} {F(v.z)} {F(v.w)}"; break; }
                case SerializedPropertyType.Quaternion: { var v = p.quaternionValue; r.value = $"{F(v.x)} {F(v.y)} {F(v.z)} {F(v.w)}"; break; }
                case SerializedPropertyType.ObjectReference: Ref(r, p.objectReferenceValue); break;
                default: return null;
            }
            return r;
        }

        static void Ref(Prop r, Object o)
        {
            r.type = (int)SerializedPropertyType.ObjectReference;
            if (!o) return;
            if (EditorUtility.IsPersistent(o)) { r.refId = GlobalObjectId.GetGlobalObjectIdSlow(o).ToString(); return; }
            var g = o as GameObject ?? (o as Component)?.gameObject;
            if (!g) return;
            r.refPath = HotTweaks.Path(g.transform);
            if (o is Component rc) { r.refComp = TypeName(rc.GetType()); r.refIndex = Array.IndexOf(g.GetComponents(rc.GetType()), rc); }
        }

        /// A new field's value (stored on the side, not in SerializedObject) — into the same record by field name.
        static Prop Value(string name, object v, Type t, GameObject self)
        {
            var r = new Prop { path = name };
            switch (v)
            {
                case Object o: Ref(r, o); break;
                case null when typeof(Object).IsAssignableFrom(t): r.type = (int)SerializedPropertyType.ObjectReference; break;
                case bool b: r.type = (int)SerializedPropertyType.Boolean; r.value = b ? "1" : "0"; break;
                case float f: r.type = (int)SerializedPropertyType.Float; r.value = F(f); break;
                case double d: r.type = (int)SerializedPropertyType.Float; r.value = d.ToString("R", Inv); break;
                case int i: r.type = (int)SerializedPropertyType.Integer; r.value = i.ToString(Inv); break;
                case long l: r.type = (int)SerializedPropertyType.Integer; r.value = l.ToString(Inv); break;
                case string s: r.type = (int)SerializedPropertyType.String; r.value = s; break;
                case Enum e: r.type = (int)SerializedPropertyType.Enum; r.value = Convert.ToInt32(e).ToString(Inv); break;
                case Vector2 v2: r.type = (int)SerializedPropertyType.Vector2; r.value = $"{F(v2.x)} {F(v2.y)}"; break;
                case Vector3 v3: r.type = (int)SerializedPropertyType.Vector3; r.value = $"{F(v3.x)} {F(v3.y)} {F(v3.z)}"; break;
                case Vector4 v4: r.type = (int)SerializedPropertyType.Vector4; r.value = $"{F(v4.x)} {F(v4.y)} {F(v4.z)} {F(v4.w)}"; break;
                case Color c: r.type = (int)SerializedPropertyType.Color; r.value = $"{F(c.r)} {F(c.g)} {F(c.b)} {F(c.a)}"; break;
                case Quaternion q: r.type = (int)SerializedPropertyType.Quaternion; r.value = $"{F(q.x)} {F(q.y)} {F(q.z)} {F(q.w)}"; break;
                default: r.type = -1; break;
            }
            return r;
        }

        static string TypeName(Type t) => Regex.Replace(t.FullName ?? t.Name, @"__hot\d+", "");

        // ── after Play ──
        /// Network object template: a snapshot (components, values, children) so teammates can build the same one.
        internal static string SnapshotTemplate(GameObject go) { var st = new Store(); var rec = Snap(go, true, null); rec.path = ""; st.items.Add(rec); return st.Pack(); }

        internal static GameObject BuildTemplate(string json, List<string> lost)
        {
            var st = Store.Unpack(json);
            if (st.items.Count == 0) return null;
            allowHot = true;
            try
            {
                var made = new List<(Obj, GameObject, Transform)>();
                var scene = SceneManager.GetActiveScene();
                var go = Build(st.items[0], null, scene, made, lost);
                go.transform.localPosition = Vector3.zero; go.transform.localRotation = Quaternion.identity;
                foreach (var (rec, g, _) in made)
                    foreach (var c in rec.comps)
                    {
                        var t = Resolve(c.type); if (t == null) continue;
                        if (t.FullName == "FishNet.Object.NetworkObject") continue;   // FishNet internals (scene/prefab ids) — different for everyone
                        var all = g.GetComponents(t);
                        if (c.index < all.Length) SetAll(all[c.index], c, scene, lost);
                    }
                return go;
            }
            finally { allowHot = false; }
        }
        static bool allowHot, waitingScene;
        /// All of the template's classes exist already (a new class's code may not have arrived from a teammate yet).
        internal static bool TemplateReady(string json, out string missing)
        {
            missing = null; allowHot = true;
            try { foreach (var o in Store.Unpack(json).items) foreach (var c in AllComps(o)) if (Resolve(c.type) == null) { missing = c.type; return false; } return true; }
            finally { allowHot = false; }
        }

        static Type Resolve(string name)
        {
            if (name.StartsWith("=")) name = name.Substring(1);
            if (allowHot)   // in Play: also classes compiled by FlexLab (new ones) — the latest version
                foreach (var a in AppDomain.CurrentDomain.GetAssemblies().Reverse())
                {
                    var t = a.GetType(name, false);
                    if (t != null && typeof(Component).IsAssignableFrom(t)) return t;
                }
            foreach (var t in TypeCache.GetTypesDerivedFrom<Component>())
                if (t.FullName == name && !t.Assembly.GetName().Name.StartsWith("FlexLab")) return t;
            foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (a.IsDynamic || a.GetName().Name.StartsWith("FlexLabHot") || a.GetName().Name.StartsWith("FlexLabRun")) continue;
                var t = a.GetType(name, false);
                if (t != null && typeof(Component).IsAssignableFrom(t)) return t;
            }
            return null;
        }

        static void Apply(bool afterReload, bool exiting = false)
        {
            if (exiting ? EditorApplication.isPlaying : EditorApplication.isPlayingOrWillChangePlaymode) return;
            if (EditorApplication.isCompiling && !exiting) { Later.Run(() => Apply(afterReload)); return; }
            var json = SessionState.GetString(Key, "");
            if (json.Length == 0) return;
            var store = Store.Unpack(json);
            // Required classes aren't compiled yet (code changed in Play) — wait for the script reload.
            bool missing = store.items.Any(o => AllComps(o).Any(c => Resolve(c.type) == null));
            if (missing && !afterReload) return;
            SessionState.EraseString(Key);
            try { File.Delete(Journal); } catch { }   // postponed ones (scene not open) are written again below
            if (SessionState.GetBool(ReenterKey, false)) Later.Run(Reenter);

            var report = new List<string>(); var lost = new List<string>(); var deferred = new List<Obj>();
            var wasDirty = new Dictionary<string, bool>();
            var touched = new HashSet<Scene>();
            var made = new List<(Obj rec, GameObject go, Transform root)>();
            foreach (var rec in store.items)
            {
                try
                {
                    if (!string.IsNullOrEmpty(rec.prefab)) { ToPrefab(rec, report, lost); continue; }
                    var scene = SceneManager.GetSceneByPath(rec.scene);
                    if (!scene.IsValid() || !scene.isLoaded) { deferred.Add(rec); continue; }   // scene isn't open — wait for it
                    if (!wasDirty.ContainsKey(rec.scene)) wasDirty[rec.scene] = scene.isDirty;
                    if (rec.created)
                    {
                        var parent = rec.path.Length > 0 ? HotTweaks.Find(scene, rec.path) : null;
                        var go = Build(rec, parent ? parent.transform : null, scene, made, lost);
                        Undo.RegisterCreatedObjectUndo(go, "FlexLab: object from Play");
                        report.Add(go.name);
                    }
                    else
                    {
                        var go = HotTweaks.Find(scene, rec.path);
                        if (!go) { lost.Add($"{rec.path}: object is not in the scene"); continue; }
                        foreach (var c in rec.comps)
                        {
                            var t = Resolve(c.type);
                            if (t == null) { lost.Add($"{go.name}.{c.type}: class not found"); continue; }
                            Component comp;
                            if (c.type.StartsWith("=")) { var all = go.GetComponents(t); if (c.index >= all.Length) continue; comp = all[c.index]; Undo.RecordObject(comp, "FlexLab: values from Play"); }
                            else comp = Undo.AddComponent(go, t);
                            if (!comp) continue;
                            made.Add((new Obj { comps = new List<Comp> { c } }, go, null));
                            report.Add(go.name + "." + t.Name);
                        }
                    }
                    touched.Add(scene);
                }
                catch (Exception e) { lost.Add((rec.name ?? rec.path) + ": " + e.Message); }
            }
            SetValues(made, lost);
            if (deferred.Count > 0)
            {
                var keepLater = new Store(); keepLater.items.AddRange(deferred);
                SessionState.SetString(Key, keepLater.Pack());
                try { File.WriteAllText(Journal, keepLater.Pack()); } catch { }
                if (!waitingScene) { waitingScene = true; EditorSceneManager.sceneOpened += (sc, m) => Later.Run(() => Apply(true)); }
                report.Add("waiting for the scene to open: " + string.Join(", ", deferred.Select(d => System.IO.Path.GetFileNameWithoutExtension(d.scene)).Distinct()));
            }
            foreach (var s in touched)
            {
                EditorSceneManager.MarkSceneDirty(s);
                if (wasDirty.TryGetValue(s.path, out var d) && !d && !string.IsNullOrEmpty(s.path)) EditorSceneManager.SaveScene(s);
            }
            if (report.Count > 0 || lost.Count > 0)
            {
                var saved = touched.All(s => !s.isDirty);
                var msg = $"kept what was made in Play ({report.Count}): {string.Join(", ", report.Distinct().Take(10))}" +
                          (touched.Count == 0 ? "" : saved ? " — scene saved" : " — scene changed, please save it");
                FlexLog.Log("[hot] " + msg);
                foreach (var l in lost) FlexLog.LogWarning("[hot] could not carry over from Play: " + l);
                HotReload.Report(lost.Count > 0 && report.Count == 0 ? "ERROR" : "OK", msg, lost.Select(l => "KEEP: could not carry over " + l));
                Receipt(msg + (lost.Count > 0 ? "; could NOT carry over: " + string.Join("; ", lost.Take(5)) : ""));
            }
        }

        static IEnumerable<Comp> AllComps(Obj o) => o.comps.Concat(o.children.SelectMany(AllComps));

        static GameObject Build(Obj rec, Transform parent, Scene scene, List<(Obj, GameObject, Transform)> made, List<string> lost)
        {
            var go = new GameObject(rec.name);
            if (!parent) SceneManager.MoveGameObjectToScene(go, scene);
            go.transform.SetParent(parent, false);
            if (rec.sibling >= 0) go.transform.SetSiblingIndex(rec.sibling);
            go.transform.localPosition = rec.pos; go.transform.localRotation = rec.rot; go.transform.localScale = rec.scale;
            go.layer = rec.layer;
            try { go.tag = rec.tag; } catch { }
            foreach (var c in rec.comps)
            {
                var t = Resolve(c.type);
                if (t == null) { lost.Add($"{rec.name}.{c.type}: class not found"); continue; }
                var have = go.GetComponents(t).Length;
                if (have <= c.index) go.AddComponent(t);   // some get added automatically (RequireComponent)
            }
            made.Add((rec, go, null));
            foreach (var ch in rec.children) Build(ch, go.transform, scene, made, lost);
            go.SetActive(rec.active);
            return go;
        }

        static void SetAll(Component comp, Comp c, Scene scene, List<string> lost)
        {
            var so = new SerializedObject(comp);
            foreach (var p in c.props)
            {
                var sp = so.FindProperty(p.path);
                if (sp == null) continue;
                try { Set(sp, p, scene); } catch { }
                if (p.type == (int)SerializedPropertyType.ArraySize) so.ApplyModifiedPropertiesWithoutUndo();
            }
            so.ApplyModifiedPropertiesWithoutUndo();
        }

        static float[] Fs(string v) => (v ?? "").Split(' ').Select(x => float.Parse(x, Inv)).ToArray();

        static void Set(SerializedProperty p, Prop r, Scene scene)
        {
            var v = r.value ?? "";
            switch (p.propertyType)
            {
                case SerializedPropertyType.Integer: case SerializedPropertyType.LayerMask: case SerializedPropertyType.Character: p.longValue = long.Parse(v, Inv); break;
                case SerializedPropertyType.ArraySize: p.intValue = int.Parse(v, Inv); break;
                case SerializedPropertyType.Enum: p.intValue = int.Parse(v, Inv); break;
                case SerializedPropertyType.Boolean: p.boolValue = v == "1"; break;
                case SerializedPropertyType.Float: p.doubleValue = double.Parse(v, Inv); break;
                case SerializedPropertyType.String: p.stringValue = v; break;
                case SerializedPropertyType.Color: { var f = Fs(v); p.colorValue = new Color(f[0], f[1], f[2], f[3]); break; }
                case SerializedPropertyType.Vector2: { var f = Fs(v); p.vector2Value = new Vector2(f[0], f[1]); break; }
                case SerializedPropertyType.Vector3: { var f = Fs(v); p.vector3Value = new Vector3(f[0], f[1], f[2]); break; }
                case SerializedPropertyType.Vector4: { var f = Fs(v); p.vector4Value = new Vector4(f[0], f[1], f[2], f[3]); break; }
                case SerializedPropertyType.Quaternion: { var f = Fs(v); p.quaternionValue = new Quaternion(f[0], f[1], f[2], f[3]); break; }
                case SerializedPropertyType.ObjectReference:
                    if (!string.IsNullOrEmpty(r.refId) && GlobalObjectId.TryParse(r.refId, out var gid)) p.objectReferenceValue = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(gid);
                    else if (!string.IsNullOrEmpty(r.refPath))
                    {
                        var g = HotTweaks.Find(scene, r.refPath);
                        if (!g) break;
                        if (string.IsNullOrEmpty(r.refComp)) p.objectReferenceValue = g;
                        else { var t = Resolve(r.refComp); var all = t != null ? g.GetComponents(t) : new Component[0]; p.objectReferenceValue = r.refIndex >= 0 && r.refIndex < all.Length ? all[r.refIndex] : all.FirstOrDefault(); }
                    }
                    else p.objectReferenceValue = null;
                    break;
            }
        }

        // ── into a prefab: components the prefab doesn't have, at the same relative paths ──
        // Values go in once all objects exist (they reference each other).
        static void SetValues(List<(Obj rec, GameObject go, Transform root)> made, List<string> lost)
        {
            foreach (var (rec, go, _) in made)
            {
                foreach (var c in rec.comps)
                {
                    var t = Resolve(c.type);
                    if (t == null) continue;
                    var all = go.GetComponents(t);
                    var comp = c.type.StartsWith("=") ? (c.index < all.Length ? all[c.index] : null) : all.LastOrDefault();
                    if (rec.created && c.index < all.Length) comp = all[c.index];
                    if (comp) SetAll(comp, c, go.scene, lost);
                }
            }
        }

        static void ToPrefab(Obj rec, List<string> report, List<string> lost)
        {
            // A prefab that doesn't exist yet (a new class can't go into an asset during Play): build the kept object, save it as one
            if (!File.Exists(rec.prefab))
            {
                var made = new List<(Obj, GameObject, Transform)>();
                var go = Build(rec, null, SceneManager.GetActiveScene(), made, lost);
                try
                {
                    SetValues(made, lost);
                    Directory.CreateDirectory(Path.GetDirectoryName(rec.prefab));
                    if (PrefabUtility.SaveAsPrefabAsset(go, rec.prefab)) report.Add(Shorten(rec.prefab) + " (new prefab)");
                    else lost.Add($"prefab {rec.prefab} could not be saved");
                }
                finally { Object.DestroyImmediate(go); }
                return;
            }
            var root = PrefabUtility.LoadPrefabContents(rec.prefab);
            if (!root) { lost.Add($"prefab {rec.prefab} not found"); return; }
            try
            {
                var adds = new List<(Component comp, Comp c)>();
                void Walk(Obj o, Transform t)
                {
                    foreach (var c in o.comps)
                    {
                        var ty = Resolve(c.type);
                        if (ty == null) { lost.Add($"{o.name}.{c.type}: class not found"); continue; }
                        if (t.GetComponents(ty).Length > c.index) continue;     // the prefab already has one
                        var comp = t.gameObject.AddComponent(ty);
                        if (comp) { adds.Add((comp, c)); report.Add($"{Shorten(rec.prefab)}:{t.name}.{ty.Name}"); }
                    }
                    foreach (var ch in o.children)
                    {
                        var ct = t.Cast<Transform>().FirstOrDefault(x => x.name == ch.name);
                        if (ct) Walk(ch, ct);
                    }
                }
                Walk(rec, root.transform);
                foreach (var (comp, c) in adds) SetAll(comp, c, root.scene, lost);
                if (adds.Count > 0) PrefabUtility.SaveAsPrefabAsset(root, rec.prefab);
            }
            finally { PrefabUtility.UnloadPrefabContents(root); }
        }
        static string Shorten(string p) => System.IO.Path.GetFileNameWithoutExtension(p);
    }
}
