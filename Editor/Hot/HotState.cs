using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace FlexLab.Live.Hot
{
    /// Game state survives a Play restart (the one FlexLab does for edits that can't be swapped in on the fly):
    /// object positions and active state, simple fields of your own scripts (health, ammo, timers). It is restored onto the same objects
    /// by scene path — and onto respawned ones (player, NPCs) as soon as they appear.
    public static class HotState
    {
        public static bool Enabled { get => EditorPrefs.GetBool("FlexLab.Hot.KeepState", true); set => EditorPrefs.SetBool("FlexLab.Hot.KeepState", value); }
        const string File_ = "Library/FlexLabLive/play-state.json", Flag = "FlexLab.Hot.RestoreState";

        [Serializable] class Field { public string name, value; }
        [Serializable] class Comp { public string type; public int index; public List<Field> fields = new(); }
        [Serializable] class Obj { public string path; public bool active; public Vector3 pos; public Quaternion rot; public Vector3 scale; public List<Comp> comps = new(); }
        [Serializable] class Snap { public List<Obj> objs = new(); }

        const BindingFlags F = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        static bool User(Type t)
        {
            var a = t.Assembly.GetName().Name;
            return !(a.StartsWith("Unity") || a.StartsWith("FishNet") || a.StartsWith("System") || a == "mscorlib" || a == "netstandard" || a.StartsWith("FlexLab.Live") || a.StartsWith("Mono."));
        }

        static IEnumerable<GameObject> Roots()
        {
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var s = SceneManager.GetSceneAt(i);
                if (s.isLoaded) foreach (var g in s.GetRootGameObjects()) yield return g;
            }
            // DontDestroyOnLoad (network, managers)
            var probe = new GameObject("__flexlab_probe");
            Object.DontDestroyOnLoad(probe);
            var ddol = probe.scene.GetRootGameObjects().Where(g => g != probe).ToList();
            Object.DestroyImmediate(probe);
            foreach (var g in ddol) yield return g;
        }

        static readonly System.Text.RegularExpressions.Regex TimeLike =
            new System.Text.RegularExpressions.Regex(@"(?i)(time|next|last|until|since|stamp|timer|elapsed|started|ended)|At$|^t$");

        static string PathOf(Transform t) => (t.gameObject.scene.name ?? "") + ":" + HotTweaks.Path(t);

        public static void Capture()
        {
            if (!Enabled || !EditorApplication.isPlaying) return;
            var snap = new Snap();
            foreach (var root in Roots())
                foreach (var t in root.GetComponentsInChildren<Transform>(true))
                {
                    var o = new Obj { path = PathOf(t), active = t.gameObject.activeSelf, pos = t.localPosition, rot = t.localRotation, scale = t.localScale };
                    foreach (var c in t.GetComponents<MonoBehaviour>())
                    {
                        if (!c || !User(c.GetType())) continue;
                        var comp = new Comp { type = c.GetType().FullName, index = Array.IndexOf(t.GetComponents(c.GetType()), c) };
                        for (var ty = c.GetType(); ty != null && User(ty); ty = ty.BaseType)
                            foreach (var f in ty.GetFields(F))
                            {
                                if (f.IsLiteral || f.IsInitOnly || f.Name.Contains("<") && !f.Name.Contains("k__BackingField")) continue;
                                // Timestamps (nextShot = Time.time + …) are meaningless after a restart — time starts from zero again.
                                if ((f.FieldType == typeof(float) || f.FieldType == typeof(double)) && TimeLike.IsMatch(f.Name)) continue;
                                var v = ToStr(f.GetValue(c), f.FieldType);
                                if (v != null) comp.fields.Add(new Field { name = ty.FullName + "|" + f.Name, value = v });
                            }
                        if (comp.fields.Count > 0) o.comps.Add(comp);
                    }
                    snap.objs.Add(o);
                }
            Directory.CreateDirectory(Path.GetDirectoryName(File_));
            File.WriteAllText(File_, JsonUtility.ToJson(snap));
            SessionState.SetBool(Flag, true);
        }

        static Snap pending; static double until; static int restored;

        /// After entering Play: restore state while objects appear (up to 8 s).
        public static void BeginRestore()
        {
            if (!SessionState.GetBool(Flag, false)) return;
            SessionState.SetBool(Flag, false);
            if (!File.Exists(File_)) return;
            pending = JsonUtility.FromJson<Snap>(File.ReadAllText(File_));
            until = EditorApplication.timeSinceStartup + 8; restored = 0;
            EditorApplication.update -= Step; EditorApplication.update += Step;
        }

        static double nextTry;
        static void Step()
        {
            if (pending == null || !EditorApplication.isPlaying || EditorApplication.timeSinceStartup < nextTry) return;
            nextTry = EditorApplication.timeSinceStartup + 0.25;
            var byPath = new Dictionary<string, Transform>();
            foreach (var root in Roots()) foreach (var t in root.GetComponentsInChildren<Transform>(true)) byPath[PathOf(t)] = t;
            foreach (var o in pending.objs.ToList())
            {
                if (!byPath.TryGetValue(o.path, out var t)) continue;
                pending.objs.Remove(o);
                try { Apply(o, t); restored++; } catch (Exception e) { FlexLog.LogWarning("[hot] state " + o.path + ": " + e.Message); }
            }
            if (pending.objs.Count == 0 || EditorApplication.timeSinceStartup > until)
            {
                EditorApplication.update -= Step;
                var msg = $"Play restarted, game state restored ({restored} objects" + (pending.objs.Count > 0 ? $", {pending.objs.Count} not found" : "") + ")";
                pending = null;
                FlexLog.Log("[hot] " + msg);
                HotReload.Report("OK", msg, new string[0]);
            }
        }

        static void Apply(Obj o, Transform t)
        {
            var cc = t.GetComponent<CharacterController>();
            if (cc && cc.enabled) { cc.enabled = false; Set(t, o); cc.enabled = true; } else Set(t, o);
            var rb = t.GetComponent<Rigidbody>();
            if (rb) { rb.position = t.position; rb.rotation = t.rotation; }
            if (t.gameObject.activeSelf != o.active) t.gameObject.SetActive(o.active);
            foreach (var comp in o.comps)
            {
                var all = t.GetComponents<MonoBehaviour>().Where(c => c && c.GetType().FullName == comp.type).ToArray();
                if (comp.index >= all.Length) continue;
                var c = all[comp.index];
                foreach (var fv in comp.fields)
                {
                    var q = fv.name.Split('|');
                    Type ty = null;
                    for (var x = c.GetType(); x != null; x = x.BaseType) if (x.FullName == q[0]) { ty = x; break; }
                    var f = ty?.GetField(q[1], F);
                    if (f == null || f.IsInitOnly) continue;
                    if (FromStr(fv.value, f.FieldType, out var v)) f.SetValue(c, v);
                }
            }
        }

        static void Set(Transform t, Obj o) { t.localPosition = o.pos; t.localRotation = o.rot; t.localScale = o.scale; }

        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        static string ToStr(object v, Type t)
        {
            if (v == null) return t == typeof(string) ? "\u0000null" : null;
            if (t.IsEnum) return Convert.ToInt64(v).ToString(Inv);
            if (t.IsPrimitive || t == typeof(decimal)) return Convert.ToString(v, Inv);
            if (t == typeof(string)) return (string)v;
            if (t == typeof(Vector2) || t == typeof(Vector3) || t == typeof(Vector4) || t == typeof(Quaternion) || t == typeof(Color) || t == typeof(Vector2Int) || t == typeof(Vector3Int))
                return JsonUtility.ToJson(v);
            return null;
        }

        static bool FromStr(string s, Type t, out object v)
        {
            v = null;
            try
            {
                if (t == typeof(string)) { v = s == "\u0000null" ? null : s; return true; }
                if (t.IsEnum) { v = Enum.ToObject(t, long.Parse(s, Inv)); return true; }
                if (t.IsPrimitive || t == typeof(decimal)) { v = Convert.ChangeType(s, t, Inv); return true; }
                v = JsonUtility.FromJson(s, t); return v != null;
            }
            catch { return false; }
        }
    }
}
