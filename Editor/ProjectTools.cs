using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

/// Makes a public static method of the project's editor code a tool of FlexLab's MCP server — for FlexLab AI and for any agent
/// connected to FlexLab. The description says what it does and what it gives back; the parameters become the tool's arguments
/// (int, float, bool, string, enums, Vector2/3, string[], GameObject as a hierarchy path); [Description("…")] on a parameter
/// explains it. A Markdown file with the script's name beside it (SpawnTools.cs → SpawnTools.md) is `help {topic:"<tool>"}`.
///
///   [FlexLabTool("Spawns enemies around a point; returns their paths")]
///   public static string SpawnEnemies([Description("how many")] int count, Vector3 at = default) { … }
[AttributeUsage(AttributeTargets.Method)]
public sealed class FlexLabToolAttribute : Attribute
{
    public readonly string Description;
    /// The tool's name (default: the method's name in snake_case).
    public string Name;
    /// It only reads: an agent may call it beside other reading tools at once.
    public bool ReadOnly;
    public FlexLabToolAttribute(string description) { Description = description; }
}

namespace FlexLab.Live
{
    /// The project's own tools ([FlexLabTool] methods), found with TypeCache after every script reload.
    static class ProjectTools
    {
        sealed class Entry { public string name, description; public MethodInfo method; public bool readOnly; public string doc; }
        static Dictionary<string, Entry> tools;
        static readonly string[] Taken = { "run", "api", "inspect", "help", "pausepoint", "tasks", "chats", "message", "permission", "context", "pins", "recorder", "inbox", "tools", "call", "dialog", "input", "video", "changes" };

        static Dictionary<string, Entry> All
        {
            get
            {
                if (tools != null) return tools;
                var d = new Dictionary<string, Entry>();
                foreach (var m in TypeCache.GetMethodsWithAttribute<FlexLabToolAttribute>())
                {
                    if (!m.IsStatic || !m.IsPublic) { FlexLog.LogWarning($"[flexlab] [FlexLabTool] {m.DeclaringType?.Name}.{m.Name}: make it public static to be a tool"); continue; }
                    var at = m.GetCustomAttribute<FlexLabToolAttribute>();
                    var name = string.IsNullOrWhiteSpace(at.Name) ? Snake(m.Name) : at.Name.Trim();
                    if (Taken.Contains(name)) name = "project_" + name;
                    if (d.ContainsKey(name)) { FlexLog.LogWarning($"[flexlab] [FlexLabTool] two tools named {name}: {m.DeclaringType?.FullName}.{m.Name} is left out"); continue; }
                    d[name] = new Entry { name = name, description = at.Description, method = m, readOnly = at.ReadOnly, doc = DocOf(m) };
                }
                return tools = d;
            }
        }
        // tools/list is answered on the server's threads: the list is made on the main thread after each script reload and kept
        static volatile JObject[] listed = new JObject[0];
        [InitializeOnLoadMethod] static void Reset()
        {
            tools = null;
            try { listed = Make().ToArray(); } catch (Exception e) { FlexLog.LogWarning("[flexlab] project tools: " + e.Message); }
        }

        static string Snake(string s) => string.Concat(s.Select((c, i) => i > 0 && char.IsUpper(c) && !char.IsUpper(s[i - 1]) ? "_" + char.ToLowerInvariant(c) : char.ToLowerInvariant(c).ToString()));

        /// SpawnTools.cs → SpawnTools.md beside it (its project path), or null.
        static string DocOf(MethodInfo m)
        {
            try
            {
                foreach (var guid in AssetDatabase.FindAssets(m.DeclaringType.Name + " t:MonoScript"))
                {
                    var p = AssetDatabase.GUIDToAssetPath(guid);
                    if (Path.GetFileNameWithoutExtension(p) != m.DeclaringType.Name) continue;
                    var md = Path.ChangeExtension(p, ".md");
                    if (File.Exists(md)) return md;
                }
            }
            catch { }
            return null;
        }

        public static bool Has(string name) => All.ContainsKey(name);
        public static bool IsReadOnly(string name) => All.TryGetValue(name, out var e) && e.readOnly;

        /// The tools for tools/list (any thread): copies of the list made after the last script reload.
        public static IEnumerable<JObject> List() => listed.Select(t => (JObject)t.DeepClone());

        static IEnumerable<JObject> Make()
        {
            foreach (var e in All.Values.OrderBy(x => x.name))
            {
                var props = new JObject(); var req = new JArray();
                foreach (var p in e.method.GetParameters())
                {
                    var s = Schema(p.ParameterType);
                    if (p.GetCustomAttribute<DescriptionAttribute>() is DescriptionAttribute d) s["description"] = d.Description;
                    else if (p.ParameterType == typeof(GameObject)) s["description"] = "hierarchy path";
                    props[p.Name] = s;
                    if (!p.HasDefaultValue) req.Add(p.Name);
                }
                var schema = new JObject { ["type"] = "object", ["properties"] = props };
                if (req.Count > 0) schema["required"] = req;
                yield return new JObject
                {
                    ["name"] = e.name,
                    ["description"] = $"(this project's own tool, {e.method.DeclaringType?.Name}.{e.method.Name}) {e.description}" + (e.doc != null ? $" More: help {{topic:\"{e.name}\"}}." : ""),
                    ["inputSchema"] = schema,
                    ["annotations"] = new JObject { ["readOnlyHint"] = e.readOnly },
                };
            }
        }

        static JObject Schema(Type t)
        {
            if (t == typeof(int) || t == typeof(long)) return new JObject { ["type"] = "integer" };
            if (t == typeof(float) || t == typeof(double)) return new JObject { ["type"] = "number" };
            if (t == typeof(bool)) return new JObject { ["type"] = "boolean" };
            if (t.IsEnum) return new JObject { ["type"] = "string", ["enum"] = new JArray(Enum.GetNames(t)) };
            if (t == typeof(Vector3)) return new JObject { ["type"] = "array", ["items"] = new JObject { ["type"] = "number" }, ["description"] = "[x,y,z]" };
            if (t == typeof(Vector2)) return new JObject { ["type"] = "array", ["items"] = new JObject { ["type"] = "number" }, ["description"] = "[x,y]" };
            if (t == typeof(string[]) || t == typeof(List<string>)) return new JObject { ["type"] = "array", ["items"] = new JObject { ["type"] = "string" } };
            if (t == typeof(JObject)) return new JObject { ["type"] = "object" };
            return new JObject { ["type"] = "string" };
        }

        static object Arg(ParameterInfo p, JToken v)
        {
            var t = p.ParameterType;
            if (v == null || v.Type == JTokenType.Null) return p.HasDefaultValue ? p.DefaultValue : t.IsValueType ? Activator.CreateInstance(t) : null;
            if (t == typeof(Vector3)) { var a = (JArray)v; return new Vector3((float)a[0], (float)a[1], a.Count > 2 ? (float)a[2] : 0); }
            if (t == typeof(Vector2)) { var a = (JArray)v; return new Vector2((float)a[0], (float)a[1]); }
            if (t.IsEnum) return Enum.Parse(t, (string)v, true);
            if (t == typeof(GameObject)) { var go = global::Hot.Find((string)v); if (!go) throw new ArgumentException($"{p.Name}: no object \"{v}\""); return go; }
            if (t == typeof(JObject)) return v as JObject;
            return v.ToObject(t);
        }

        /// Run it (main thread): its result as text; an exception says what went wrong.
        public static (string text, bool error) Call(string name, JObject a)
        {
            var e = All[name];
            object[] args;
            try { args = e.method.GetParameters().Select(p => Arg(p, a?[p.Name])).ToArray(); }
            catch (Exception x) { return ($"{name}: bad arguments — {x.Message}", true); }
            AgentContext.AgentActs++;   // what it changes is the agent's doing, not the person's
            Undo.IncrementCurrentGroup(); int group = Undo.GetCurrentGroup(); Undo.SetCurrentGroupName("FlexLab: " + name);
            try
            {
                var r = e.method.Invoke(null, args);
                return (Text(r), false);
            }
            catch (TargetInvocationException x) { var i = x.InnerException ?? x; return ($"{name} threw {i.GetType().Name}: {i.Message}\n{i.StackTrace?.Split('\n').FirstOrDefault(l => l.Contains("Assets/"))?.Trim()}", true); }
            finally { Undo.CollapseUndoOperations(group); AgentContext.AgentActs--; }
        }

        static string Text(object r)
        {
            if (r == null) return e_done;
            if (r is string s) return s;
            // a Task can't be waited for on the main thread (it may need that thread): a finished one gives its result, else it's said
            if (r is System.Threading.Tasks.Task task)
            {
                if (!task.IsCompleted) return "the tool returned a Task that hasn't finished — a [FlexLabTool] method should return its result directly";
                if (task.IsFaulted) return "the tool's Task failed: " + task.Exception?.GetBaseException().Message;
                var res = task.GetType().GetProperty("Result");
                return res == null || res.PropertyType.Name == "VoidTaskResult" ? e_done : Text(res.GetValue(task));
            }
            if (r is System.Collections.IEnumerator) return "the tool returned a coroutine — a [FlexLabTool] method should return its result directly";
            if (r is UnityEngine.Object o) return o is GameObject g ? global::Hot.PathOf(g) : o is UnityEngine.Component c ? $"{c.GetType().Name} on {(global::Hot.PathOf(c.gameObject))}" : o.name;
            if (r is Vector3 v) return AgentText.V(v);
            try { return JToken.FromObject(r, Newtonsoft.Json.JsonSerializer.Create(new Newtonsoft.Json.JsonSerializerSettings { ReferenceLoopHandling = Newtonsoft.Json.ReferenceLoopHandling.Ignore })).ToString(); }
            catch { return r.ToString(); }
        }
        const string e_done = "done";

        /// The tool's Markdown beside its script, for `help`.
        public static string Doc(string name) => All.TryGetValue(name, out var e) && e.doc != null ? $"## {name} ({e.doc})\n" + File.ReadAllText(e.doc).Trim() : null;
        public static IEnumerable<string> DocNames => All.Values.Where(e => e.doc != null).Select(e => e.name);
    }
}
