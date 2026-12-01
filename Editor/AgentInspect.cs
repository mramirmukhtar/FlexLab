using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace FlexLab.Live
{
    /// The `inspect` tool: a scene object or an asset with its components, serialized values, where its references point,
    /// children (same-named siblings collapsed), the prefab it comes from and its overrides; a camera's URP data and the
    /// Volume overrides that reach it; a material's shader properties.
    static class AgentInspect
    {
        const int PerComponent = 1400, ArrayItems = 3;

        public static string Run(JObject a)
        {
            var target = ((string)a["target"] ?? "").Trim();
            // what lights an object or a point
            var point = AgentText.Vec(a["point"]);
            if ((bool?)a["lights"] == true || point != null && target.Length == 0)
            {
                if (target.Length == 0) return point != null ? AgentLights.Run(null, point) : "give target (an object) or point:[x,y,z]";
                var lit = global::Hot.Find(target);
                return lit != null ? AgentText.Cap(new StringBuilder(AgentLights.Run(lit, point)), "") : $"not found: {target} ({(EditorApplication.isPlaying ? "in Play" : "edit mode")})";
            }
            if (target.Length == 0) return "give target: a hierarchy path (\"Player/CameraPivot\") or an asset path (\"Assets/…\")";
            int depth = Math.Max(0, Math.Min(6, (int?)a["depth"] ?? 2));
            bool fields = (bool?)a["fields"] ?? true;
            var sb = new StringBuilder();
            var assetPath = target.Replace('\\', '/');
            var asset = assetPath.StartsWith("Assets/") || assetPath.StartsWith("Packages/") ? AssetDatabase.LoadMainAssetAtPath(assetPath) : null;
            if (asset != null)
            {
                Asset(asset, assetPath, depth, fields, sb);
                // who uses it: the project files that reference its GUID (scenes, prefabs, materials, other assets)
                List<string> users; try { users = AssetUsers.Of(assetPath); } catch { users = null; }
                if (users != null)
                    sb.AppendLine(users.Count == 0 ? "used by: no other project file references it" :
                        $"used by {users.Count} file(s): " + string.Join(", ", users.Take(25)) + (users.Count > 25 ? $", +{users.Count - 25} more" : ""));
            }
            else
            {
                var go = global::Hot.Find(target);
                if (go == null)
                {
                    var last = target.Split('/').Last();
                    var like = Object.FindObjectsByType<Transform>(FindObjectsInactive.Include, FindObjectsSortMode.None)
                        .Where(t => t.name.IndexOf(Regex.Replace(last, @"\[\d+\]$", ""), StringComparison.OrdinalIgnoreCase) >= 0).Select(t => global::Hot.PathOf(t.gameObject)).Take(8).ToList();
                    return $"not found: {target} ({(EditorApplication.isPlaying ? "in Play" : "edit mode")})" + (like.Count > 0 ? "\nsimilar: " + string.Join(", ", like) : "");
                }
                GameObjectCard(go, depth, fields, sb);
            }
            return AgentText.Cap(sb, "use fields:false, a smaller depth, or inspect a child");
        }

        // ── objects ──

        static void GameObjectCard(GameObject go, int depth, bool fields, StringBuilder sb)
        {
            var persistent = EditorUtility.IsPersistent(go);
            sb.Append($"# {(global::Hot.PathOf(go))}");
            if (!persistent && go.scene.IsValid()) sb.Append($" — scene {go.scene.name}" + (string.IsNullOrEmpty(go.scene.path) ? "" : $" ({go.scene.path})"));
            sb.Append(go.activeInHierarchy || persistent && go.activeSelf ? " · active" : go.activeSelf ? " · inactive (a parent is off)" : " · inactive");
            sb.Append($" · layer {LayerMask.LayerToName(go.layer)}");
            if (!go.CompareTag("Untagged")) sb.Append($" · tag {go.tag}");
            if (go.isStatic) sb.Append(" · static");
            sb.AppendLine();
            var t = go.transform;
            sb.AppendLine($"position {AgentText.V(t.position)} · rotation {AgentText.V(t.eulerAngles)} · local scale {AgentText.V(t.localScale)}"
                          + (t.parent != null ? $" · local position {AgentText.V(t.localPosition)}" : ""));
            var rs = go.GetComponentsInChildren<Renderer>(false);
            if (rs.Length > 0)
            {
                var b = rs[0].bounds; foreach (var r in rs.Skip(1)) b.Encapsulate(r.bounds);
                sb.AppendLine($"bounds (with children) centre {AgentText.V(b.center)} size {AgentText.V(b.size)}");
            }
            Prefab(go, sb);
            var comps = go.GetComponents<Component>();
            var cs = new StringBuilder();
            cs.AppendLine(comps.Length == 1 ? "components: Transform only" : $"components ({comps.Length - 1} besides Transform):");
            foreach (var c in comps)
            {
                if (c == null) { cs.AppendLine("- Missing script!"); continue; }
                if (c is Transform && !(c is RectTransform)) continue;
                var script = c is MonoBehaviour mb ? MonoScript.FromMonoBehaviour(mb) : null;
                var sp = script != null ? AssetDatabase.GetAssetPath(script) : null;
                var on = c is Behaviour be && !be.enabled ? " (disabled)" : c is Renderer re && !re.enabled ? " (disabled)" : c is Collider co && !co.enabled ? " (disabled)" : "";
                cs.AppendLine($"- {c.GetType().Name}{on}" + (string.IsNullOrEmpty(sp) ? "" : $"  ({sp})"));
                if (fields) Fields(c, cs, "    ", !(c is MonoBehaviour));
                if (c is Camera cam) CameraExtra(cam, cs);
            }
            var kids = new StringBuilder();
            if (depth > 0 && t.childCount > 0)
            {
                kids.AppendLine($"children ({t.childCount}{(depth > 1 ? $", {depth} levels" : "")}):");
                Children(t, depth, 1, kids);
                if (kids.Length > 2500) { kids.Length = kids.ToString().LastIndexOf('\n', 2500) + 1; kids.AppendLine("  … more children: ask with a smaller depth or inspect a child"); }
            }
            // the children always fit: the component values give way first
            int room = AgentText.Limit - sb.Length - kids.Length - 120;
            if (cs.Length > room && room > 500)
            {
                cs.Length = cs.ToString().LastIndexOf('\n', room) + 1;
                cs.AppendLine("… more components' values cut: inspect with fields:false for the list, or fewer objects");
            }
            sb.Append(cs).Append(kids);
        }

        static void Prefab(GameObject go, StringBuilder sb)
        {
            try
            {
                if (EditorUtility.IsPersistent(go))
                {
                    var type = PrefabUtility.GetPrefabAssetType(go);
                    var src = type == PrefabAssetType.Variant ? PrefabUtility.GetCorrespondingObjectFromSource(go) : null;
                    sb.AppendLine($"prefab asset ({type})" + (src != null ? $" · variant of {AssetDatabase.GetAssetPath(src)}" : ""));
                    return;
                }
                if (!PrefabUtility.IsPartOfPrefabInstance(go)) return;
                if (PrefabUtility.IsPrefabAssetMissing(go)) { sb.AppendLine("prefab: instance of a prefab whose asset is missing"); return; }
                var root = PrefabUtility.GetOutermostPrefabInstanceRoot(go);
                var path = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(go);
                var mods = (PrefabUtility.GetPropertyModifications(root) ?? new PropertyModification[0]).Where(m => !PrefabUtility.IsDefaultOverride(m)).ToList();
                int added = PrefabUtility.GetAddedComponents(root).Count, addedGo = PrefabUtility.GetAddedGameObjects(root).Count, removed = PrefabUtility.GetRemovedComponents(root).Count;
                var parts = new List<string>();
                if (mods.Count > 0) parts.Add($"{mods.Count} changed value(s): " + string.Join(", ", mods.Take(4).Select(m => (m.target != null ? m.target.GetType().Name + "." : "") + m.propertyPath)) + (mods.Count > 4 ? " …" : ""));
                if (added > 0) parts.Add($"{added} added component(s)");
                if (addedGo > 0) parts.Add($"{addedGo} added child object(s)");
                if (removed > 0) parts.Add($"{removed} removed component(s)");
                sb.AppendLine($"prefab: instance of {path}" + (root != go ? $" (instance root: {(global::Hot.PathOf(root))})" : "") + " · overrides: " + (parts.Count == 0 ? "none" : string.Join("; ", parts)));
            }
            catch (Exception e) { sb.AppendLine("prefab: " + e.Message); }
        }

        static string Key(string name) => Regex.Replace(name, @"\s*\(\d+\)$", "");

        static void Children(Transform t, int depth, int level, StringBuilder sb)
        {
            var indent = new string(' ', level * 2);
            var groups = Enumerable.Range(0, t.childCount).Select(t.GetChild).GroupBy(c => Key(c.name)).ToList();
            int n = 0;
            foreach (var g in groups)
            {
                if (n++ >= 25) { sb.AppendLine($"{indent}… {groups.Count - 25} more"); break; }
                var first = g.First();
                var count = g.Count();
                var label = count == 1 ? first.name : g.All(c => c.name == first.name) ? $"{first.name} ×{count}" : $"{g.Key} (1…) ×{count}";
                var comps = first.GetComponents<Component>().Where(c => !(c is Transform) || c is RectTransform).Select(c => c == null ? "Missing script" : c.GetType().Name).ToList();
                int off = g.Count(c => !c.gameObject.activeSelf);
                var prefab = PrefabUtility.IsAnyPrefabInstanceRoot(first.gameObject) ? " ⟨" + Path.GetFileNameWithoutExtension(PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(first.gameObject)) + "⟩" : "";
                sb.AppendLine(indent + label + (comps.Count > 0 ? " [" + string.Join(", ", comps) + "]" : "") + prefab
                              + (off == 0 ? "" : count == 1 ? " (inactive)" : $" ({off} inactive)")
                              + (count > 1 && first.childCount > 0 ? $" — each with {first.childCount} children" : ""));
                if (count == 1 && level < depth && first.childCount > 0) Children(first, depth, level + 1, sb);
                else if (count == 1 && first.childCount > 0) sb.AppendLine($"{indent}  ({first.childCount} children, deeper)");
            }
        }

        // ── serialized values ──

        static void Fields(Object o, StringBuilder sb, string indent, bool builtin, int cap = PerComponent)
        {
            SerializedObject so;
            try { so = new SerializedObject(o); } catch { return; }
            var it = so.GetIterator();
            int start = sb.Length, more = 0;
            var unset = new List<string>();   // None / 0 / false / "" / zero vectors: one line for all of them
            bool enter = true;
            while (it.NextVisible(enter))
            {
                enter = false;
                if (it.name is "m_Script" or "m_ObjectHideFlags" or "m_EditorClassIdentifier") continue;
                if (sb.Length - start > cap) { more++; continue; }
                string v; try { v = Value(it, 0); } catch (Exception e) { v = "? " + e.Message; }
                if (v is "None" or "0" or "false" or "\"\"" or "(0, 0, 0)" or "(0, 0)" or "[0]" or "Nothing") { unset.Add(Label(it.name, builtin)); continue; }
                sb.Append(indent).Append(Label(it.name, builtin)).Append(": ").AppendLine(v);
            }
            if (unset.Count > 0) sb.Append(indent).AppendLine("unset (None/0/false/empty): " + string.Join(", ", unset));
            if (more > 0) sb.AppendLine($"{indent}… {more} more field(s) not shown");
        }

        static string Label(string name, bool builtin) => builtin && name.StartsWith("m_") ? name.Substring(2) : name;

        internal static string F(float f) => float.IsInfinity(f) || float.IsNaN(f) ? f.ToString() : f.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

        static string Value(SerializedProperty p, int level)
        {
            switch (p.propertyType)
            {
                case SerializedPropertyType.Integer: return p.type == "long" || p.type == "ulong" ? p.longValue.ToString() : p.intValue.ToString();
                case SerializedPropertyType.Boolean: return p.boolValue ? "true" : "false";
                case SerializedPropertyType.Float: return F(p.floatValue);
                case SerializedPropertyType.String: var s = p.stringValue ?? ""; return "\"" + (s.Length > 80 ? s.Substring(0, 80) + "…" : s).Replace("\n", "\\n") + "\"";
                case SerializedPropertyType.Color: var c = p.colorValue; return $"rgba({F(c.r)}, {F(c.g)}, {F(c.b)}, {F(c.a)})";
                case SerializedPropertyType.ObjectReference:
                    if (p.objectReferenceValue == null) return p.objectReferenceInstanceIDValue != 0 ? "Missing!" : "None";
                    return AgentText.Ref(p.objectReferenceValue);
                case SerializedPropertyType.Enum:
                    var names = p.enumDisplayNames;
                    return p.enumValueIndex >= 0 && p.enumValueIndex < names.Length ? names[p.enumValueIndex] : p.intValue.ToString();
                case SerializedPropertyType.LayerMask: return Layers(p.intValue);
                case SerializedPropertyType.Vector2: return AgentText.V2(p.vector2Value);
                case SerializedPropertyType.Vector3: return AgentText.V(p.vector3Value);
                case SerializedPropertyType.Vector4: var v4 = p.vector4Value; return $"({F(v4.x)}, {F(v4.y)}, {F(v4.z)}, {F(v4.w)})";
                case SerializedPropertyType.Vector2Int: return p.vector2IntValue.ToString();
                case SerializedPropertyType.Vector3Int: return p.vector3IntValue.ToString();
                case SerializedPropertyType.Quaternion: return "euler " + AgentText.V(p.quaternionValue.eulerAngles);
                case SerializedPropertyType.Rect: var r = p.rectValue; return $"x {F(r.x)} y {F(r.y)} w {F(r.width)} h {F(r.height)}";
                case SerializedPropertyType.Bounds: var b = p.boundsValue; return $"centre {AgentText.V(b.center)} size {AgentText.V(b.size)}";
                case SerializedPropertyType.AnimationCurve: var ac = p.animationCurveValue; return ac == null ? "curve" : $"curve, {ac.length} keys" + (ac.length > 0 ? $" ({F(ac.keys[0].time)}→{F(ac.keys[ac.length - 1].time)}, values {F(ac.keys.Min(k => k.value))}…{F(ac.keys.Max(k => k.value))})" : "");
                case SerializedPropertyType.Gradient: return "gradient";
                case SerializedPropertyType.Character: return "'" + (char)p.intValue + "'";
                case SerializedPropertyType.ExposedReference: return p.exposedReferenceValue != null ? AgentText.Ref(p.exposedReferenceValue) : "None";
                case SerializedPropertyType.ManagedReference:
                    var full = p.managedReferenceFullTypename;
                    return string.IsNullOrEmpty(full) ? "null" : full.Split(' ').Last().Split('.').Last() + " " + Children(p, level);
            }
            if (p.isArray && p.propertyType == SerializedPropertyType.Generic)
            {
                int n = p.arraySize;
                if (n == 0) return "[0]";
                var items = new List<string>();
                for (int i = 0; i < Math.Min(n, ArrayItems); i++) items.Add(Value(p.GetArrayElementAtIndex(i), level + 1));
                return $"[{n}] " + string.Join(", ", items) + (n > ArrayItems ? ", …" : "");
            }
            if (p.propertyType == SerializedPropertyType.Generic) return Children(p, level);
            return p.type;
        }

        static string Children(SerializedProperty p, int level)
        {
            if (level >= 2) return "{…}";
            var parts = new List<string>();
            var it = p.Copy(); var end = p.GetEndProperty();
            bool enter = true;
            while (it.NextVisible(enter) && !SerializedProperty.EqualContents(it, end))
            {
                enter = false;
                if (parts.Count >= 8) { parts.Add("…"); break; }
                parts.Add(it.name + ": " + Value(it, level + 1));
            }
            return "{" + string.Join(", ", parts) + "}";
        }

        internal static string Layers(int mask)
        {
            if (mask == -1) return "Everything";
            if (mask == 0) return "Nothing";
            string Name(int i) { var n = LayerMask.LayerToName(i); return string.IsNullOrEmpty(n) ? "#" + i : n; }
            var on = Enumerable.Range(0, 32).Where(i => (mask & (1 << i)) != 0).ToList();
            if (on.Count <= 16) return string.Join(", ", on.Select(Name));
            var off = Enumerable.Range(0, 32).Where(i => (mask & (1 << i)) == 0).ToList();
            return "everything except " + string.Join(", ", off.Select(Name));
        }

        // ── camera: URP data and the Volume overrides that reach it (by reflection: the package builds without URP) ──

        internal static object Get(object o, string name)
        {
            if (o == null) return null;
            try
            {
                var t = o.GetType();
                var pr = t.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (pr != null && pr.GetIndexParameters().Length == 0) return pr.GetValue(o);
                return t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(o);
            }
            catch { return null; }
        }

        internal static string Plain(object v) => v switch
        {
            null => "None",
            float f => F(f),
            bool b => b ? "true" : "false",
            Color c => $"rgba({F(c.r)}, {F(c.g)}, {F(c.b)}, {F(c.a)})",
            Vector2 v2 => AgentText.V2(v2),
            Vector3 v3 => AgentText.V(v3),
            Vector4 v4 => $"({F(v4.x)}, {F(v4.y)}, {F(v4.z)}, {F(v4.w)})",
            LayerMask lm => Layers(lm.value),
            Object o => o ? AgentText.Ref(o) : "None",
            _ => v.ToString(),
        };

        static void CameraExtra(Camera cam, StringBuilder sb)
        {
            var rp = GraphicsSettings.currentRenderPipeline;
            sb.AppendLine($"    render pipeline: {(rp == null ? "built-in" : rp.GetType().Name + " " + AgentText.Ref(rp))}");
            var dataType = Type.GetType("UnityEngine.Rendering.Universal.UniversalAdditionalCameraData, Unity.RenderPipelines.Universal.Runtime");
            var data = dataType != null ? cam.GetComponent(dataType) : null;
            int volumeMask = 1;
            Transform trigger = cam.transform;
            if (data != null)
            {
                var parts = new List<string>();
                foreach (var n in new[] { "renderType", "renderPostProcessing", "antialiasing", "antialiasingQuality", "renderShadows", "requiresDepthTexture", "requiresColorTexture", "volumeLayerMask", "volumeTrigger", "stopNaN", "dithering" })
                {
                    var v = Get(data, n);
                    if (v != null || n == "volumeTrigger") parts.Add($"{n} {Plain(v)}");
                }
                if (Get(data, "cameraStack") is IList stack && stack.Count > 0) parts.Add("cameraStack " + string.Join(", ", stack.Cast<Object>().Select(AgentText.Ref)));
                try { var r = Get(data, "scriptableRenderer"); if (r != null) parts.Add("renderer " + r.GetType().Name); } catch { }
                sb.AppendLine("    URP camera: " + string.Join(" · ", parts));
                if (Get(data, "volumeLayerMask") is LayerMask lm) volumeMask = lm.value;
                if (Get(data, "volumeTrigger") is Transform tr && tr) trigger = tr;
            }
            Volumes(trigger.position, volumeMask, sb);
        }

        /// The Volumes that reach a point (for a camera: its volume trigger and mask) and the overrides they set.
        internal static void Volumes(Vector3 pos, int volumeMask, StringBuilder sb)
        {
            var volumeType = Type.GetType("UnityEngine.Rendering.Volume, Unity.RenderPipelines.Core.Runtime");
            if (volumeType == null) return;
            var paramType = Type.GetType("UnityEngine.Rendering.VolumeParameter, Unity.RenderPipelines.Core.Runtime");
            var lines = new List<string>();
            foreach (var v in Object.FindObjectsByType(volumeType, FindObjectsInactive.Exclude, FindObjectsSortMode.None).OfType<Behaviour>())
            {
                if (!v.isActiveAndEnabled) continue;
                bool inMask = (volumeMask & (1 << v.gameObject.layer)) != 0;
                bool global = Get(v, "isGlobal") is bool g && g;
                float blend = Get(v, "blendDistance") is float bd ? bd : 0f;
                float weight = Get(v, "weight") is float w ? w : 1f;
                string reach;
                if (!inMask) reach = $"not in the camera's volume mask (layer {LayerMask.LayerToName(v.gameObject.layer)})";
                else if (global) reach = "global";
                else
                {
                    var cols = v.GetComponents<Collider>().Where(c => c.enabled).ToList();
                    float d = cols.Count == 0 ? float.MaxValue : cols.Min(c => Vector3.Distance(c.ClosestPoint(pos), pos));
                    reach = d <= 0.001f ? "local, inside it" : d <= blend ? $"local, {F(d)} m away (blend {F(blend)})" : $"local, outside ({(d == float.MaxValue ? "no collider" : F(d) + " m away")})";
                }
                var profile = Get(v, "sharedProfile") as Object;
                var head = $"    - {(global::Hot.PathOf(v.gameObject))}: {reach}, weight {F(weight)}, priority {Plain(Get(v, "priority"))}, profile {(profile ? AgentText.Ref(profile) : "None")}";
                lines.Add(head);
                if (!profile || paramType == null || reach.StartsWith("not") || reach.Contains("outside")) continue;
                if (Get(profile, "components") is IList comps)
                    foreach (var comp in comps.Cast<object>().Where(c => c != null))
                    {
                        if (Get(comp, "active") is bool act && !act) continue;
                        var ov = new List<string>();
                        foreach (var f in comp.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance).Where(f => paramType.IsAssignableFrom(f.FieldType)))
                        {
                            var prm = f.GetValue(comp);
                            if (Get(prm, "overrideState") is bool os && os) ov.Add($"{f.Name} {Plain(Get(prm, "value"))}");
                        }
                        lines.Add($"        {comp.GetType().Name}: " + (ov.Count == 0 ? "(no overrides)" : string.Join(", ", ov)));
                    }
            }
            sb.AppendLine(lines.Count == 0 ? "    volumes: none active in open scenes" : "    volumes:\n" + string.Join("\n", lines));
        }

        // ── assets ──

        static void Asset(Object asset, string path, int depth, bool fields, StringBuilder sb)
        {
            if (asset is GameObject go) { sb.AppendLine($"asset {path}"); GameObjectCard(go, depth, fields, sb); }
            else if (asset is Material m) MaterialCard(m, path, sb);
            else if (asset is SceneAsset)
            {
                var scene = UnityEngine.SceneManagement.SceneManager.GetSceneByPath(path);
                sb.AppendLine($"# scene {path} — " + (scene.isLoaded ? "open" : "not open"));
                if (scene.isLoaded)
                {
                    var roots = scene.GetRootGameObjects();
                    sb.AppendLine($"root objects ({roots.Length}):");
                    var holder = roots.Select(r => r.transform).ToList();
                    foreach (var g in holder.GroupBy(r => Key(r.name)).Take(40))
                    {
                        var f = g.First();
                        sb.AppendLine($"  {(g.Count() == 1 ? f.name : f.name + " ×" + g.Count())} [{string.Join(", ", f.GetComponents<Component>().Where(c => !(c is Transform)).Select(c => c == null ? "Missing script" : c.GetType().Name))}]"
                                      + (f.childCount > 0 ? $" — {f.childCount} children" : "") + (f.gameObject.activeSelf ? "" : " (inactive)"));
                    }
                }
            }
            else
            {
                var script = asset is ScriptableObject so ? MonoScript.FromScriptableObject(so) : null;
                sb.AppendLine($"# {path} — {asset.GetType().Name}" + (script != null ? $" ({AssetDatabase.GetAssetPath(script)})" : ""));
                if (asset is Texture tex) sb.AppendLine($"{tex.width}×{tex.height}" + (asset is Texture2D t2 ? $" {t2.format}, {t2.mipmapCount} mips" : "") + $", filter {tex.filterMode}, wrap {tex.wrapMode}");
                if (asset is Shader sh)
                {
                    var msgs = ShaderUtil.GetShaderMessages(sh).Where(x => x.severity == UnityEditor.Rendering.ShaderCompilerMessageSeverity.Error).ToList();
                    sb.AppendLine($"shader “{sh.name}”, {sh.passCount} passes, {sh.GetPropertyCount()} properties" + (msgs.Count > 0 ? $", {msgs.Count} error(s): " + string.Join("; ", msgs.Take(3).Select(x => $"{x.message} (line {x.line})")) : ", no errors"));
                }
                if (fields) Fields(asset, sb, "  ", !(asset is MonoBehaviour || asset is ScriptableObject), 3000);
                var importer = AssetImporter.GetAtPath(path);
                if (importer != null && fields && !(importer is MonoImporter) && importer.GetType() != typeof(AssetImporter))
                {
                    sb.AppendLine($"import settings ({importer.GetType().Name}):");
                    Fields(importer, sb, "  ", true, 1200);
                }
            }
            var subs = AssetDatabase.LoadAllAssetRepresentationsAtPath(path).Where(x => x != null).ToList();
            if (subs.Count > 0) sb.AppendLine($"sub-assets ({subs.Count}): " + string.Join(", ", subs.Take(10).Select(x => $"{x.name} ({x.GetType().Name})")) + (subs.Count > 10 ? " …" : ""));
            var deps = AssetDatabase.GetDependencies(path, false).Where(d => d != path && !d.EndsWith(".cs")).ToList();
            if (deps.Count > 0) sb.AppendLine($"uses ({deps.Count}): " + string.Join(", ", deps.Take(15)) + (deps.Count > 15 ? " …" : ""));
        }

        static void MaterialCard(Material m, string path, StringBuilder sb)
        {
            var sh = m.shader;
            sb.AppendLine($"# {path} — Material · shader “{(sh ? sh.name : "missing")}”" + (sh ? $" ({AgentText.Ref(sh)})" : "") + $" · render queue {m.renderQueue}"
                          + (m.parent != null ? $" · variant of {AssetDatabase.GetAssetPath(m.parent)}" : ""));
            var kw = m.shaderKeywords;
            if (kw.Length > 0) sb.AppendLine("keywords: " + string.Join(", ", kw));
            if (!sh) return;
            sb.AppendLine("properties:");
            for (int i = 0; i < sh.GetPropertyCount(); i++)
            {
                var name = sh.GetPropertyName(i);
                if ((sh.GetPropertyFlags(i) & ShaderPropertyFlags.HideInInspector) != 0) continue;
                string v;
                switch (sh.GetPropertyType(i))
                {
                    case ShaderPropertyType.Color: var c = m.GetColor(name); v = $"rgba({F(c.r)}, {F(c.g)}, {F(c.b)}, {F(c.a)})"; break;
                    case ShaderPropertyType.Vector: var x = m.GetVector(name); v = $"({F(x.x)}, {F(x.y)}, {F(x.z)}, {F(x.w)})"; break;
                    case ShaderPropertyType.Range: var lim = sh.GetPropertyRangeLimits(i); v = $"{F(m.GetFloat(name))} (range {F(lim.x)}–{F(lim.y)})"; break;
                    case ShaderPropertyType.Texture:
                        var tex = m.GetTexture(name);
                        var sc = m.GetTextureScale(name); var of = m.GetTextureOffset(name);
                        v = (tex ? AgentText.Ref(tex) : "None") + (sc != Vector2.one || of != Vector2.zero ? $" tiling {AgentText.V2(sc)} offset {AgentText.V2(of)}" : "");
                        break;
                    case ShaderPropertyType.Int: v = m.GetInteger(name).ToString(); break;
                    default: v = F(m.GetFloat(name)); break;
                }
                sb.AppendLine($"  {name} ({sh.GetPropertyDescription(i)}): {v}");
            }
        }
    }
}
