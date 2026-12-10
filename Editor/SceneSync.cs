using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace FlexLab.Live
{
    /// Edits to the project's real scenes, for everyone in the room. What a person does in Hierarchy/Scene/Inspector (Unity reports
    /// it through ObjectChangeEvents, along with Undo) goes to the others and is repeated there:
    ///   properties of any component (SerializedObject: numbers, strings, colors, vectors, references to assets and scene objects),
    ///   new objects (project prefabs and plain ones), deletes, moves in Hierarchy, adding/removing components.
    /// Objects are matched by GlobalObjectId, which is the same for everyone on the same commit; new ones get their own number for the session.
    public class SceneSync
    {
        readonly LiveNet net;
        readonly Dictionary<string, GameObject> byId = new();
        readonly Dictionary<int, string> idOf = new();                              // GameObject instance → number
        readonly Dictionary<string, Dictionary<string, string>> snap = new();      // what we saw last (object key → path → value)
        readonly HashSet<int> echo = new();                                          // created/deleted by us: don't send our own event
        readonly HashSet<int> structureEcho = new();                                 // we changed the component list: don't send it back
        public int Sent, Applied;
        public string LastNote;

        public SceneSync(LiveNet net) => this.net = net;

        public void Start()
        {
            RestoreIds();
            IndexScenes();
            ObjectChangeEvents.changesPublished += OnChanges;
        }

        public void Stop() => ObjectChangeEvents.changesPublished -= OnChanges;

        void IndexScenes()
        {
            for (int s = 0; s < UnityEngine.SceneManagement.SceneManager.sceneCount; s++)
            {
                var scene = UnityEngine.SceneManagement.SceneManager.GetSceneAt(s);
                if (!scene.isLoaded) continue;
                foreach (var root in scene.GetRootGameObjects())
                    foreach (var t in root.GetComponentsInChildren<Transform>(true)) Id(t.gameObject);
            }
        }

        // ── who is who ──
        public string Id(GameObject go)
        {
            if (!go) return "";
            int iid = go.GetInstanceID();
            if (idOf.TryGetValue(iid, out var id) && byId.TryGetValue(id, out var g) && g == go) return id;
            var gid = GlobalObjectId.GetGlobalObjectIdSlow(go);
            id = gid.identifierType != 0 && gid.targetObjectId != 0 ? gid.ToString() : "n:" + Guid.NewGuid().ToString("N");
            Register(id, go);
            return id;
        }

        /// Who is who, kept across a script reload (objects survive it, the dictionary doesn't). All mappings:
        /// a new object gets its own GlobalObjectId for each person even before the scene is saved, and "host's capsule" = "my capsule"
        /// is known only from the session.
        public void SaveIds()
        {
            var j = new JObject();
            foreach (var (id, go) in byId) if (go) j[go.GetInstanceID().ToString()] = id;
            SessionState.SetString("FlexLab.Live.Ids", j.ToString(Newtonsoft.Json.Formatting.None));
        }

        void RestoreIds()
        {
            var s = SessionState.GetString("FlexLab.Live.Ids", "");
            if (s.Length == 0) return;
            foreach (var p in JObject.Parse(s).Properties())
                if (int.TryParse(p.Name, out var iid) && EditorUtility.InstanceIDToObject(iid) is GameObject go) Register((string)p.Value, go);
        }

        void Register(string id, GameObject go) { byId[id] = go; idOf[go.GetInstanceID()] = id; nameOf[id] = go.name; sceneOf[id] = go.scene.path; }
        readonly Dictionary<string, string> sceneOf = new();                        // number → its scene path (ops say where they belong)
        readonly Dictionary<string, List<JObject>> waiting = new();                  // ops for scenes not open here, until they are

        // ── several scenes, late joiners: a scene's current state as a file + who is who in it ──
        /// "0/3/1": root index, then child indices — the same in the same file on every computer.
        static string PathIn(Transform t) { var parts = new List<int>(); for (; t.parent; t = t.parent) parts.Add(t.GetSiblingIndex()); parts.Add(t.GetSiblingIndex()); parts.Reverse(); return string.Join("/", parts); }
        static GameObject ByPath(UnityEngine.SceneManagement.Scene scene, string path)
        {
            var idx = path.Split('/').Select(int.Parse).ToArray(); var roots = scene.GetRootGameObjects();
            if (idx.Length == 0 || idx[0] >= roots.Length) return null;
            var t = roots[idx[0]].transform;
            for (int i = 1; i < idx.Length; i++) { if (idx[i] >= t.childCount) return null; t = t.GetChild(idx[i]); }
            return t.gameObject;
        }

        /// Send one open scene as it is now (unsaved edits included) and our numbers for its objects. Host → one member.
        /// In Play the edit-mode scene can't be saved (only its play copy is open): "later" — the member asks again until it comes.
        public bool SendSnapshot(int peer, string path)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode) { net.SendTo(peer, new JObject { ["op"] = "scene.later", ["path"] = path }); return false; }
            var scene = UnityEngine.SceneManagement.SceneManager.GetSceneByPath(path);
            if (!scene.IsValid() || !scene.isLoaded) { net.SendTo(peer, new JObject { ["op"] = "scene.none", ["path"] = path }); return false; }
            var tmp = "Temp/FlexLabSnapshot.unity";
            if (!UnityEditor.SceneManagement.EditorSceneManager.SaveScene(scene, tmp, true)) return false;
            var ids = new JArray();
            foreach (var root in scene.GetRootGameObjects())
                foreach (var t in root.GetComponentsInChildren<Transform>(true)) ids.Add(new JArray(Id(t.gameObject), PathIn(t)));
            net.SendTo(peer, new JObject { ["op"] = "scene.snap", ["path"] = path, ["gz"] = LiveNet.Pack(System.IO.File.ReadAllBytes(tmp)),
                ["gzIds"] = LiveNet.Pack(System.Text.Encoding.UTF8.GetBytes(ids.ToString(Newtonsoft.Json.Formatting.None))) });
            return true;
        }

        // Member: the host's scenes are still to come — a snapshot or edits came while I was in Play (a scene can't be swapped then),
        // or the host was in Play. Asked again every few seconds, out of Play, until a snapshot arrives. Survives script reloads.
        static bool NeedScenes { get => SessionState.GetBool("FlexLab.Live.NeedScenes", false); set => SessionState.SetBool("FlexLab.Live.NeedScenes", value); }
        double nextAsk;
        void Need(string why) { if (!NeedScenes) LiveSession.Note(why); NeedScenes = true; }
        /// "scene.later": the host is in Play.
        public void Later() => Need("the host is in Play — their scene comes when they leave it");
        public void AskAgain()
        {
            if (!NeedScenes || net.IsHost || !net.Connected || EditorApplication.isPlayingOrWillChangePlaymode) return;
            var now = EditorApplication.timeSinceStartup;
            if (now < nextAsk) return;
            nextAsk = now + 5;
            for (int i = 0; i < UnityEngine.SceneManagement.SceneManager.sceneCount; i++)
            {
                var s = UnityEngine.SceneManagement.SceneManager.GetSceneAt(i);
                if (s.isLoaded && s.path.Length > 0) net.Send(new JObject { ["op"] = "scene.need", ["path"] = s.path, ["_private"] = true });
            }
        }

        /// A scene as another person has it: becomes this scene's file (mine goes to Backups), reopened if open, numbers matched.
        public void OnSnapshot(JObject m)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode) { Need("the host's scene comes in when you leave Play"); return; }
            NeedScenes = false;
            var path = (string)m["path"];
            var data = m["gz"] != null ? System.Text.Encoding.UTF8.GetString(LiveNet.Unpack((string)m["gz"])) : (string)m["data"];
            if (m["gzIds"] != null) m["ids"] = JArray.Parse(System.Text.Encoding.UTF8.GetString(LiveNet.Unpack((string)m["gzIds"])));
            if (string.IsNullOrEmpty(path) || !path.StartsWith("Assets/") || !path.EndsWith(".unity") || data == null) return;
            var scene = UnityEngine.SceneManagement.SceneManager.GetSceneByPath(path);
            bool open = scene.IsValid() && scene.isLoaded, active = open && UnityEngine.SceneManagement.SceneManager.GetActiveScene() == scene;
            bool same = System.IO.File.Exists(path) && System.IO.File.ReadAllText(path) == data && !(open && scene.isDirty);
            if (!same)
            {
                var bak = System.IO.Path.Combine("Library", "FlexLabLive", "Backups", DateTime.Now.ToString("yyyyMMdd-HHmmss"), path);
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(bak));
                if (open && scene.isDirty) UnityEditor.SceneManagement.EditorSceneManager.SaveScene(scene, bak, true);
                else if (System.IO.File.Exists(path)) System.IO.File.Copy(path, bak, true);
                System.IO.File.WriteAllText(path, data);
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
                if (open)
                {
                    reopening = true;
                    int count = UnityEngine.SceneManagement.SceneManager.sceneCount;
                    if (count == 1) UnityEditor.SceneManagement.EditorSceneManager.OpenScene(path, UnityEditor.SceneManagement.OpenSceneMode.Single);
                    else { UnityEditor.SceneManagement.EditorSceneManager.CloseScene(scene, true); var s2 = UnityEditor.SceneManagement.EditorSceneManager.OpenScene(path, UnityEditor.SceneManagement.OpenSceneMode.Additive); if (active) UnityEngine.SceneManagement.SceneManager.SetActiveScene(s2); }
                    reopening = false;
                }
            }
            waiting.Remove(path);
            scene = UnityEngine.SceneManagement.SceneManager.GetSceneByPath(path);
            if (scene.IsValid() && scene.isLoaded && m["ids"] is JArray ids)
            {
                foreach (JArray pair in ids) { var go = ByPath(scene, (string)pair[1]); if (go) Register((string)pair[0], go); }
                foreach (var root in scene.GetRootGameObjects())
                    foreach (var t in root.GetComponentsInChildren<Component>(true)) if (t) { snap.Remove("c:" + CompKey(t)); }
                foreach (var root in scene.GetRootGameObjects()) foreach (var t in root.GetComponentsInChildren<Transform>(true)) snap.Remove("go:" + Id(t.gameObject));
            }
            LiveSession.Note(same ? $"{path}: same as the host's" : $"{path}: now as the host has it (yours is in Library/FlexLabLive/Backups)");
        }

        /// Nobody has that scene open: apply what came for it while it was closed here.
        public void NoSnapshot(string path)
        {
            NeedScenes = false;
            if (!waiting.TryGetValue(path, out var list)) return;
            waiting.Remove(path);
            foreach (var m in list) OnMessage(-1, m);
        }

        /// I opened a scene in a room: ask the host for its current state (it answers with a snapshot, or "none" if it's closed there).
        bool reopening;
        public void SceneOpened(UnityEngine.SceneManagement.Scene scene)
        {
            if (reopening || !net.Connected || string.IsNullOrEmpty(scene.path)) return;
            foreach (var root in scene.GetRootGameObjects()) foreach (var t in root.GetComponentsInChildren<Transform>(true)) Id(t.gameObject);
            if (net.IsHost) NoSnapshot(scene.path);
            else net.Send(new JObject { ["op"] = "scene.need", ["path"] = scene.path, ["_private"] = true });
        }
        readonly Dictionary<string, string> nameOf = new();                         // number → name (for history lines after a delete)
        readonly Dictionary<int, (string comps, Transform parent)> shape = new();    // held objects: components and parent, to check an undo

        /// A teammate holds this object: remember its values now, so my edit to it can be put back.
        public void Remember(GameObject go)
        {
            if (!go) return;
            if (!snap.ContainsKey("go:" + Id(go))) Diff("go:" + Id(go), go);
            foreach (var c in go.GetComponents<Component>()) if (c && !snap.ContainsKey("c:" + CompKey(c))) Diff("c:" + CompKey(c), c);
            shape[go.GetInstanceID()] = (CompList(go), go.transform.parent);
        }
        static string CompList(GameObject go) => string.Join(",", go.GetComponents<Component>().Select(c => c ? c.GetType().Name : "?"));

        /// My edit touched an object a teammate holds: put the values back (nothing is sent). True if it was held.
        bool PutBack(Object o, string key)
        {
            var go = o is GameObject g ? g : o is Component c ? c.gameObject : null;
            if (EditorApplication.timeSinceStartup < quietUntil) return false;   // FlexLab's own writes right after Play (kept tweaks) aren't the person's edits
            var who = LiveSession.HeldByOther(go);
            if (who == null) return false;
            if (snap.TryGetValue(key, out var was))
            {
                var back = new JArray();
                foreach (var (path, value) in Props(o)) if (was.TryGetValue(path, out var old) && old != value) back.Add(new JArray(path, old));
                if (back.Count > 0) { Apply(key, o, back); Blocked(who, go); }
            }
            return true;
        }

        /// A delete / move / component change of a held object goes through, with a warning. It used to be undone with
        /// Undo.PerformUndo — but the top of the undo stack is often a teammate's edit that just arrived, so the wrong thing
        /// was undone, sent back, undone there… two editors duplicated objects in a loop. Only values are put back (PutBack).
        void WarnHeld(GameObject go)
        {
            if (LiveSession.HeldByOther(go) is string who) Blocked(who, go, false);
        }

        // right after Play FlexLab writes the kept tweaks back into the scene: not the person's edits, never put back
        double quietUntil;
        public void Quiet(double seconds) => quietUntil = EditorApplication.timeSinceStartup + seconds;

        readonly Dictionary<string, double> noted = new();
        void Blocked(string who, GameObject go, bool undone = true)
        {
            var name = go ? go.name : "this";
            LastNote = undone ? $"{who} is working on {name} — your change was undone. Ask them to let go (deselect)." : $"{who} is working on {name} — you changed it too";
            // once per object and person in 10 s, not a line per frame of a drag
            var k = who + "|" + name; var now = EditorApplication.timeSinceStartup;
            if (noted.TryGetValue(k, out var t) && now - t < 10) return;
            noted[k] = now;
            LiveSession.Note(LastNote);
            if (go) SceneView.lastActiveSceneView?.ShowNotification(new GUIContent($"🔒 {who} is working on {name}"), 2);
        }

        /// One history line for a change of mine ("changed Barrel"); with FlexLab AI working, the object shows as its.
        void Mine(string verb, GameObject go, string id)
        {
            if (!go) { RoomHistory.Mine(verb + " " + (nameOf.TryGetValue(id, out var n) ? n : "an object"), "obj:" + id); return; }
            nameOf[id] = go.name;
            LiveSession.Activity();
            if (LiveAgent.Busy) LiveSession.AiTouched(id);
            RoomHistory.Mine((LiveAgent.Busy ? "FlexLab AI " : "") + verb + " " + go.name, "obj:" + id + (verb == "changed" ? "" : ":" + verb));
        }

        public GameObject Find(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            if (byId.TryGetValue(id, out var go) && go) return go;
            if (id.StartsWith("GlobalObjectId") && GlobalObjectId.TryParse(id, out var gid) && GlobalObjectId.GlobalObjectIdentifierToObjectSlow(gid) is GameObject g) { Register(id, g); return g; }
            return null;
        }

        // ── properties ──
        static readonly HashSet<string> Skip = new()
        {
            "m_ObjectHideFlags", "m_CorrespondingSourceObject", "m_PrefabInstance", "m_PrefabAsset", "m_GameObject", "m_Father", "m_Children",
            "m_Component", "m_Script", "m_EditorHideFlags", "m_EditorClassIdentifier", "m_PrefabInternal", "m_PrefabParentObject",
        };

        /// All leaf properties of a Unity object: path → value as a string (order as in SerializedObject).
        List<(string path, string value)> Props(Object o)
        {
            var list = new List<(string, string)>();
            var so = new SerializedObject(o);
            var it = so.GetIterator();
            bool enter = true;
            while (it.Next(enter))
            {
                enter = true;
                var root = it.propertyPath.Split('.')[0];
                if (Skip.Contains(root)) { enter = false; continue; }
                var v = Encode(it, ref enter);
                if (v != null) list.Add((it.propertyPath, v));
            }
            return list;
        }

        static string F(double d) => d.ToString("R", CultureInfo.InvariantCulture);

        string Encode(SerializedProperty p, ref bool enter)
        {
            switch (p.propertyType)
            {
                case SerializedPropertyType.Integer: case SerializedPropertyType.LayerMask: case SerializedPropertyType.Character: return p.longValue.ToString(CultureInfo.InvariantCulture);
                case SerializedPropertyType.Enum: return p.intValue.ToString(CultureInfo.InvariantCulture);
                case SerializedPropertyType.Boolean: return p.boolValue ? "1" : "0";
                case SerializedPropertyType.Float: return F(p.doubleValue);
                case SerializedPropertyType.String: return p.stringValue;
                case SerializedPropertyType.ArraySize: return p.intValue.ToString(CultureInfo.InvariantCulture);
                case SerializedPropertyType.Color: { enter = false; var c = p.colorValue; return $"{F(c.r)},{F(c.g)},{F(c.b)},{F(c.a)}"; }
                case SerializedPropertyType.ObjectReference: enter = false; return Ref(p.objectReferenceValue);   // not its m_FileID/m_PathID: local numbers, wrong on another computer
                case SerializedPropertyType.AnimationCurve: case SerializedPropertyType.Gradient: case SerializedPropertyType.ManagedReference:
                case SerializedPropertyType.ExposedReference: case SerializedPropertyType.Hash128: enter = false; return null;
                default: return null; // compound ones (vectors, structs): by their leaves
            }
        }

        string Ref(Object o)
        {
            if (!o) return "";
            if (EditorUtility.IsPersistent(o)) return "a:" + GlobalObjectId.GetGlobalObjectIdSlow(o);
            if (o is GameObject go) return "g:" + Id(go);
            if (o is Component c) return "c:" + CompKey(c);
            return "";
        }

        Object Deref(string v)
        {
            if (string.IsNullOrEmpty(v)) return null;
            if (v.StartsWith("a:") && GlobalObjectId.TryParse(v.Substring(2), out var gid)) return GlobalObjectId.GlobalObjectIdentifierToObjectSlow(gid);
            if (v.StartsWith("g:")) return Find(v.Substring(2));
            if (v.StartsWith("c:")) return FindComp(v.Substring(2));
            return null;
        }

        void Decode(SerializedProperty p, string v)
        {
            var inv = CultureInfo.InvariantCulture;
            switch (p.propertyType)
            {
                case SerializedPropertyType.Integer: case SerializedPropertyType.LayerMask: case SerializedPropertyType.Character: p.longValue = long.Parse(v, inv); break;
                case SerializedPropertyType.Enum: p.intValue = int.Parse(v, inv); break;
                case SerializedPropertyType.Boolean: p.boolValue = v == "1"; break;
                case SerializedPropertyType.Float: p.doubleValue = double.Parse(v, inv); break;
                case SerializedPropertyType.String: p.stringValue = v; break;
                case SerializedPropertyType.ArraySize: p.intValue = int.Parse(v, inv); break;
                case SerializedPropertyType.Color: { var a = v.Split(','); p.colorValue = new Color(float.Parse(a[0], inv), float.Parse(a[1], inv), float.Parse(a[2], inv), float.Parse(a[3], inv)); break; }
                case SerializedPropertyType.ObjectReference: p.objectReferenceValue = Deref(v); break;
            }
        }

        // Component: object number | type | index among the same type.
        string CompKey(Component c)
        {
            var same = c.gameObject.GetComponents(c.GetType());
            return Id(c.gameObject) + "|" + c.GetType().AssemblyQualifiedName + "|" + Array.IndexOf(same, c);
        }

        Component FindComp(string key)
        {
            var parts = key.Split('|');
            var go = Find(parts[0]);
            var type = Type.GetType(parts[1]);
            if (!go || type == null) return null;
            var same = go.GetComponents(type);
            int i = int.Parse(parts[2]);
            return i < same.Length ? same[i] : null;
        }

        /// Differences from what we saw last time (and remember the new state).
        JArray Diff(string key, Object o, bool full = false)
        {
            var now = Props(o);
            snap.TryGetValue(key, out var was);
            var arr = new JArray();
            foreach (var (path, value) in now)
                if (full || was == null || !was.TryGetValue(path, out var old) || old != value) arr.Add(new JArray(path, value));
            snap[key] = now.ToDictionary(x => x.path, x => x.value);
            return arr;
        }

        void Apply(string key, Object o, JArray props)
        {
            if (!o || props == null) return;
            var so = new SerializedObject(o);
            foreach (JArray pv in props)
            {
                var p = so.FindProperty((string)pv[0]);
                if (p == null) continue;
                try { Decode(p, (string)pv[1]); } catch { }
                // Array size first, so its elements appear.
                if (p.propertyType == SerializedPropertyType.ArraySize) { so.ApplyModifiedPropertiesWithoutUndo(); so.Update(); }
            }
            // not on this person's Undo stack: Ctrl+Z here undoes their own edits, not a teammate's (that undo would be sent back as theirs)
            so.ApplyModifiedPropertiesWithoutUndo();
            var owner = o is GameObject g0 ? g0 : o is Component c0 ? c0.gameObject : null;
            if (owner && owner.scene.IsValid()) UnityEditor.SceneManagement.EditorSceneManager.MarkSceneDirty(owner.scene);
            snap[key] = Props(o).ToDictionary(x => x.path, x => x.value); // our own applied change: not an echo
            Applied++;
        }

        // ── our edits → everyone ──
        void OnChanges(ref ObjectChangeEventStream stream)
        {
            if (!net.Connected || EditorApplication.isPlayingOrWillChangePlaymode) return;
            for (int i = 0; i < stream.length; i++)
            {
                try
                {
                    switch (stream.GetEventType(i))
                    {
                        case ObjectChangeKind.ChangeGameObjectOrComponentProperties:
                        {
                            stream.GetChangeGameObjectOrComponentPropertiesEvent(i, out var e);
                            var o = EditorUtility.InstanceIDToObject(e.instanceId);
                            if (o is GameObject go) { if (PutBack(go, "go:" + Id(go))) break; if (SendProps("go:" + Id(go), go, "go", Id(go))) Mine("changed", go, Id(go)); }
                            else if (o is Component c && c) { if (PutBack(c, "c:" + CompKey(c))) break; if (SendProps("c:" + CompKey(c), c, "comp", CompKey(c))) Mine("changed", c.gameObject, Id(c.gameObject)); }
                            break;
                        }
                        case ObjectChangeKind.ChangeGameObjectStructure:
                        {
                            stream.GetChangeGameObjectStructureEvent(i, out var e);
                            if (structureEcho.Remove(e.instanceId)) break;
                            if (EditorUtility.InstanceIDToObject(e.instanceId) is GameObject go)
                            {
                                void SendIt() { if (!go) return; Send(new JObject { ["op"] = "structure", ["id"] = Id(go), ["comps"] = Comps(go) }); Mine("changed components of", go, Id(go)); }
                                var was = shape.TryGetValue(go.GetInstanceID(), out var sh) ? sh.comps : null;
                                WarnHeld(go);
                                SendIt();
                            }
                            break;
                        }
                        case ObjectChangeKind.CreateGameObjectHierarchy:
                        {
                            stream.GetCreateGameObjectHierarchyEvent(i, out var e);
                            if (echo.Remove(e.instanceId)) break;
                            if (EditorUtility.InstanceIDToObject(e.instanceId) is GameObject go && go.scene.IsValid()) { Send(Create(go)); Mine("added", go, Id(go)); }
                            break;
                        }
                        case ObjectChangeKind.DestroyGameObjectHierarchy:
                        {
                            stream.GetDestroyGameObjectHierarchyEvent(i, out var e);
                            if (echo.Remove(e.instanceId)) break;
                            if (idOf.TryGetValue(e.instanceId, out var id))
                            {
                                var gid = id; var iid = e.instanceId;
                                void SendIt() { Send(new JObject { ["op"] = "destroy", ["id"] = gid }); Mine("deleted", null, gid); }
                                // the object is gone already: is it held? — by number (warned, not undone: see WarnHeld)
                                if (LiveSession.Selected.ContainsKey(gid) && LiveSession.HeldByOtherId(gid) is string who) Blocked(who, null, false);
                                SendIt();
                            }
                            break;
                        }
                        case ObjectChangeKind.ChangeGameObjectParent:
                        {
                            stream.GetChangeGameObjectParentEvent(i, out var e);
                            if (echo.Remove(e.instanceId)) break;
                            if (EditorUtility.InstanceIDToObject(e.instanceId) is GameObject go)
                            {
                                void SendIt() { if (!go) return; Send(new JObject { ["op"] = "parent", ["id"] = Id(go), ["parent"] = go.transform.parent ? Id(go.transform.parent.gameObject) : "", ["sibling"] = go.transform.GetSiblingIndex(), ["props"] = Diff("c:" + CompKey(go.transform), go.transform, true) }); Mine("moved", go, Id(go)); }
                                var wasParent = shape.TryGetValue(go.GetInstanceID(), out var sh) ? sh.parent : null;
                                if (shape.ContainsKey(go.GetInstanceID())) WarnHeld(go);
                                SendIt();
                            }
                            break;
                        }
                    }
                }
                catch (Exception ex) { FlexLog.LogWarning("[live] could not send edit: " + ex.Message); }
            }
        }

        bool SendProps(string key, Object o, string kind, string target)
        {
            var diff = Diff(key, o);
            if (diff.Count > 0) Send(new JObject { ["op"] = kind, ["id"] = target, ["props"] = diff });
            return diff.Count > 0;
        }

        void Send(JObject msg)
        {
            if (msg["scene"] == null && msg["id"] != null && sceneOf.TryGetValue((string)msg["id"], out var sp)) msg["scene"] = sp;
            net.Send(msg); Sent++;
        }

        JArray Comps(GameObject go)
        {
            var arr = new JArray();
            foreach (var c in go.GetComponents<Component>())
            {
                if (!c) continue; // missing script
                arr.Add(new JObject { ["type"] = c.GetType().AssemblyQualifiedName, ["props"] = Diff("c:" + CompKey(c), c, true) });
            }
            return arr;
        }

        /// New object: a project prefab as a reference to the asset (children are its own, numbered in traversal order), otherwise components and children.
        JObject Create(GameObject go)
        {
            var msg = new JObject
            {
                ["op"] = "create", ["id"] = Id(go), ["name"] = go.name, ["scene"] = go.scene.path,
                ["parent"] = go.transform.parent ? Id(go.transform.parent.gameObject) : "", ["sibling"] = go.transform.GetSiblingIndex(),
                ["goProps"] = Diff("go:" + Id(go), go, true),
            };
            if (PrefabUtility.IsAnyPrefabInstanceRoot(go) && PrefabUtility.GetCorrespondingObjectFromSource(go) is GameObject src)
            {
                msg["prefab"] = GlobalObjectId.GetGlobalObjectIdSlow(src).ToString();
                msg["ids"] = new JArray(go.GetComponentsInChildren<Transform>(true).Select(t => Id(t.gameObject)));
                msg["comps"] = Comps(go);
            }
            else
            {
                msg["comps"] = Comps(go);
                msg["children"] = new JArray(go.transform.Cast<Transform>().Select(t => Create(t.gameObject)));
            }
            return msg;
        }

        // ── others' edits → here ──
        public void OnMessage(int from, JObject m)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode) { if (!net.IsHost) NeedScenes = true; return; }   // after Play: the host's fresh scene instead
            var sp = (string)m["scene"];
            if (!string.IsNullOrEmpty(sp) && !UnityEngine.SceneManagement.SceneManager.GetSceneByPath(sp).isLoaded)
            {   // that scene is closed here: keep the edit until it's opened (then the host's snapshot or these edits bring it up to date)
                if (!waiting.TryGetValue(sp, out var list)) waiting[sp] = list = new List<JObject>();
                if (list.Count < 2000) list.Add(m);
                return;
            }
            try
            {
                switch ((string)m["op"])
                {
                    case "go": { var go = Find((string)m["id"]); if (go) Apply("go:" + (string)m["id"], go, (JArray)m["props"]); else Miss(m); break; }
                    case "comp": { var key = (string)m["id"]; var c = FindComp(key); if (c) Apply("c:" + key, c, (JArray)m["props"]); else Miss(m); break; }
                    case "structure": { var go = Find((string)m["id"]); if (go) ApplyComps(go, (JArray)m["comps"]); else Miss(m); break; }
                    case "create": DoCreate(m); break;
                    case "destroy":
                    {
                        var go = Find((string)m["id"]);
                        if (!go) break;
                        foreach (var t in go.GetComponentsInChildren<Transform>(true)) echo.Add(t.gameObject.GetInstanceID());
                        Undo.DestroyObjectImmediate(go);
                        Applied++;
                        break;
                    }
                    case "parent":
                    {
                        var go = Find((string)m["id"]);
                        if (!go) { Miss(m); break; }
                        var parent = Find((string)m["parent"]);
                        echo.Add(go.GetInstanceID());
                        Undo.SetTransformParent(go.transform, parent ? parent.transform : null, "FlexLab");
                        if (!parent) UnityEditor.SceneManagement.EditorSceneManager.MoveGameObjectToScene(go, go.scene);
                        go.transform.SetSiblingIndex((int)m["sibling"]);
                        Apply("c:" + CompKey(go.transform), go.transform, (JArray)m["props"]);
                        break;
                    }
                }
            }
            catch (Exception e) { FlexLog.LogWarning($"[live] could not apply \"{m["op"]}\": {e.Message}"); }
        }

        void Miss(JObject m) { LastNote = $"You don't have this object ({m["op"]}). Are you on the same commit? Do git pull."; FlexLog.LogWarning("[live] " + LastNote); }

        void ApplyComps(GameObject go, JArray comps)
        {
            // Components: add missing ones, remove extra ones (by type), then properties.
            var want = comps.Select(c => Type.GetType((string)c["type"])).ToList();
            int before = go.GetComponents<Component>().Length;
            foreach (var c in go.GetComponents<Component>())
            {
                if (!c || c is Transform) continue;
                int have = go.GetComponents(c.GetType()).Length, need = want.Count(t => t == c.GetType());
                if (have > need) Undo.DestroyObjectImmediate(c);
            }
            foreach (var t in want.Distinct())
            {
                if (t == null) continue;
                int need = want.Count(x => x == t), have = go.GetComponents(t).Length;
                for (; have < need; have++) Undo.AddComponent(go, t);
            }
            if (go.GetComponents<Component>().Length != before || want.Count != before) structureEcho.Add(go.GetInstanceID());
            var counter = new Dictionary<Type, int>();
            foreach (JObject c in comps)
            {
                var t = Type.GetType((string)c["type"]);
                if (t == null) continue;
                counter.TryGetValue(t, out var k); counter[t] = k + 1;
                var same = go.GetComponents(t);
                if (k < same.Length) Apply("c:" + CompKey(same[k]), same[k], (JArray)c["props"]);
            }
        }

        void DoCreate(JObject m)
        {
            var id = (string)m["id"];
            if (Find(id)) return; // already there
            GameObject go;
            var parent = Find((string)m["parent"]);
            if (m["prefab"] != null && GlobalObjectId.TryParse((string)m["prefab"], out var pg) && GlobalObjectId.GlobalObjectIdentifierToObjectSlow(pg) is GameObject src)
            {
                go = (GameObject)PrefabUtility.InstantiatePrefab(src, parent ? parent.scene : SceneFor((string)m["scene"]));
                if (parent) go.transform.SetParent(parent.transform, false);
                var all = go.GetComponentsInChildren<Transform>(true);
                var ids = (JArray)m["ids"];
                for (int i = 0; i < all.Length && i < ids.Count; i++) Register((string)ids[i], all[i].gameObject);
                foreach (var t in all) echo.Add(t.gameObject.GetInstanceID());
                Undo.RegisterCreatedObjectUndo(go, "FlexLab");
                ApplyComps(go, (JArray)m["comps"]);
            }
            else
            {
                go = Build(m, parent);
                Undo.RegisterCreatedObjectUndo(go, "FlexLab");
            }
            if (m["prefab"] != null && !go) { Miss(m); return; }
            go.transform.SetSiblingIndex((int)m["sibling"]);
            Apply("go:" + id, go, (JArray)m["goProps"]);
            Applied++;
        }

        GameObject Build(JObject m, GameObject parent)
        {
            var go = new GameObject((string)m["name"]);
            echo.Add(go.GetInstanceID());
            if (parent) go.transform.SetParent(parent.transform, false);
            else UnityEditor.SceneManagement.EditorSceneManager.MoveGameObjectToScene(go, SceneFor((string)m["scene"]));
            Register((string)m["id"], go);
            ApplyComps(go, (JArray)m["comps"]);
            Apply("go:" + (string)m["id"], go, (JArray)m["goProps"]);
            foreach (JObject child in (JArray)m["children"] ?? new JArray())
            {
                var c = Build(child, go);
                c.transform.SetSiblingIndex((int)child["sibling"]);
            }
            return go;
        }

        static UnityEngine.SceneManagement.Scene SceneFor(string path)
        {
            for (int s = 0; s < UnityEngine.SceneManagement.SceneManager.sceneCount; s++)
            {
                var scene = UnityEngine.SceneManagement.SceneManager.GetSceneAt(s);
                if (scene.path == path) return scene;
            }
            return UnityEngine.SceneManagement.SceneManager.GetActiveScene();
        }
    }
}
