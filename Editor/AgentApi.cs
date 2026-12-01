using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;
using Object = UnityEngine.Object;
using Assembly = System.Reflection.Assembly;

namespace FlexLab.Live
{
    /// The `api` tool: cards of the project's own types (members with signatures and file:line, docs, derived types, scene
    /// objects that carry them) from the loaded assemblies — including classes changed or added in Play by hot reload —
    /// and `find`: one type's or member's declaration and body.
    static class AgentApi
    {
        const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        internal static readonly Regex HotSuffix = new(@"__hot\d+");

        internal sealed class Project
        {
            public readonly Dictionary<string, string[]> files = new();   // assembly name → its .cs files (project-relative)
            public readonly List<Type> types = new();                     // project types, plus classes that only exist in Play (new in a hot edit)
            public readonly Dictionary<string, Type> hot = new();         // full name → latest hot version of a project type
            public readonly Dictionary<Type, int> hotGen = new();
            public readonly HashSet<Type> newInPlay = new();
            public string[] allFiles;
        }

        internal static Project Load()
        {
            var p = new Project();
            foreach (var a in CompilationPipeline.GetAssemblies(AssembliesType.Editor))
            {
                // the project's own code: under Assets/, or a package folder that sits inside the project (embedded)
                if (!a.sourceFiles.Any(f => f.StartsWith("Assets/") || f.StartsWith("Packages/") && Directory.Exists(string.Join("/", f.Split('/').Take(2)))
                        && !Path.GetFullPath(string.Join("/", f.Split('/').Take(2))).Contains("PackageCache"))) continue;
                p.files[a.name] = a.sourceFiles;
            }
            p.allFiles = p.files.Values.SelectMany(f => f).Distinct().ToArray();
            var hotAsms = new List<(int gen, Assembly asm)>();
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (asm.IsDynamic) continue;
                var name = asm.GetName().Name;
                var m = Regex.Match(name, @"^FlexLabHot(\d+)$");
                if (m.Success) { hotAsms.Add((int.Parse(m.Groups[1].Value), asm)); continue; }
                if (!p.files.ContainsKey(name)) continue;
                p.types.AddRange(Types(asm));
            }
            var known = new HashSet<string>(p.types.Select(t => t.FullName));
            var fresh = new Dictionary<string, Type>();
            foreach (var (gen, asm) in hotAsms.OrderBy(h => h.gen))
                foreach (var t in Types(asm))
                {
                    var orig = HotSuffix.Replace(t.FullName, "");
                    if (orig != t.FullName) { p.hot[orig] = t; p.hotGen[t] = gen; }
                    else if (!known.Contains(t.FullName)) { fresh[t.FullName] = t; p.hotGen[t] = gen; }
                }
            foreach (var t in fresh.Values) { p.types.Add(t); p.newInPlay.Add(t); }
            return p;
        }

        static IEnumerable<Type> Types(Assembly a)
        {
            Type[] ts;
            try { ts = a.GetTypes(); } catch (ReflectionTypeLoadException e) { ts = e.Types.Where(t => t != null).ToArray(); }
            return ts.Where(t => !t.Name.StartsWith("<") && !t.Name.Contains("<") && t.Namespace != "System.Runtime.CompilerServices"
                                 && !t.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), false));
        }

        internal static string Short(Type t) => t.Name.Split('`')[0];

        static List<Type> Resolve(Project p, string name)
        {
            name = name.Trim();
            var exact = p.types.Where(t => t.FullName == name || t.FullName?.Replace('+', '.') == name).ToList();
            if (exact.Count > 0) return exact;
            var bare = name.Split('<')[0];
            return p.types.Where(t => Short(t) == bare && !HotSuffix.IsMatch(t.Name)).ToList();
        }

        public static string Run(JObject a)
        {
            var p = Load();
            declCache.Clear();   // offsets into files that may have changed since the last call
            var sb = new StringBuilder();
            if (EditorApplication.isPlaying && p.hot.Count + p.newInPlay.Count > 0)
                sb.AppendLine($"(in Play: {p.hot.Count} class(es) changed and {p.newInPlay.Count} added by code edits — shown as they are now)");
            var find = (string)a["find"];
            if (!string.IsNullOrWhiteSpace(find)) { Find(p, find.Trim(), sb); return AgentText.Cap(sb, "the body is longer; read the file at the line given"); }
            var names = a["types"] is JArray arr ? arr.Select(x => (string)x).ToList()
                      : a["types"] is JValue v ? ((string)v).Split(',').ToList() : new List<string>();
            names = names.Where(n => !string.IsNullOrWhiteSpace(n)).ToList();
            if (names.Count == 0) return "give types (type names) or find (a type or member name)";
            bool all = (string)a["members"] == "all";
            foreach (var n in names)
            {
                var found = Resolve(p, n);
                if (found.Count == 0) { sb.AppendLine($"## {n}: no such type in the project's code{Elsewhere(n)}\n"); continue; }
                foreach (var t in found.Take(3)) Card(p, t, all, sb);
                if (found.Count > 3) sb.AppendLine($"… {found.Count - 3} more types named {n}: " + string.Join(", ", found.Skip(3).Select(t => t.FullName)));
            }
            return AgentText.Cap(sb, "ask for fewer types, or find one member");
        }

        // ── where a type is declared ──

        static readonly Dictionary<Type, List<(string file, int start, int end, int line)>> declCache = new();

        /// Each place the type is declared (more than one for a partial class): file, span of its { } in the cleaned text, line.
        static List<(string file, int start, int end, int line)> Decls(Project p, Type t)
        {
            var res = new List<(string, int, int, int)>();
            if (t.DeclaringType != null)
            {   // a nested type: inside its outer type's body
                foreach (var (file, start, end, _) in Decls(p, t.DeclaringType))
                {
                    var (_, clean, lines) = CsSource.Read(file);
                    foreach (Match m in DeclRe(t).Matches(clean.Substring(start, end - start)))
                    {
                        int o = start + m.Index;
                        res.Add((file, o, CsSource.DeclEnd(clean, o), CsSource.LineOf(lines, o)));
                    }
                }
                return res;
            }
            var asmName = t.Assembly.GetName().Name;
            IEnumerable<string> files = p.files.TryGetValue(asmName, out var f) ? f : p.allFiles;
            if (p.newInPlay.Contains(t) || p.hotGen.ContainsKey(t))
                files = p.allFiles.Concat(SafeFiles());   // a file added in Play is not in any assembly yet
            var list = files.Distinct().ToList();
            var byName = list.Where(x => Path.GetFileNameWithoutExtension(x) == Short(t)).ToList();
            var re = DeclRe(t);
            foreach (var file in byName.Concat(list.Except(byName)))
            {
                var (text, clean, lines) = CsSource.Read(file);
                if (clean == null || !text.Contains(Short(t))) continue;
                foreach (Match m in re.Matches(clean))
                {
                    // the right namespace (two classes with one name in different namespaces)
                    if (!string.IsNullOrEmpty(t.Namespace) && !Regex.IsMatch(clean.Substring(0, m.Index), @"namespace\s+" + Regex.Escape(t.Namespace) + @"\s*[{;]")) continue;
                    if (string.IsNullOrEmpty(t.Namespace) && Regex.IsMatch(clean.Substring(0, m.Index), @"namespace\s+[\w.]+\s*;")) continue;
                    res.Add((file, m.Index, CsSource.DeclEnd(clean, m.Index), CsSource.LineOf(lines, m.Index)));
                }
                if (res.Count > 0 && !LinePrefix(CsSource.Read(res[0].Item1).clean, res[0].Item2).Contains("partial")) break;   // a partial class goes on in other files
            }
            return res;
        }

        static IEnumerable<string> SafeFiles()
        {
            try { return Directory.EnumerateFiles("Assets", "*.cs", SearchOption.AllDirectories).Select(x => x.Replace('\\', '/')).ToList(); }
            catch { return Enumerable.Empty<string>(); }
        }

        static string LinePrefix(string clean, int at) { int s = clean.LastIndexOf('\n', Math.Max(0, at - 1)) + 1; return clean.Substring(s, at - s); }

        static Regex DeclRe(Type t) => new(@"\b(?:class|struct|interface|enum|record(?:\s+(?:class|struct))?|delegate\s+[\w<>\[\],.?\s]+?)\s+" + Regex.Escape(Short(t)) + @"\b");

        static List<(string file, int start, int end, int line)> DeclsCached(Project p, Type t)
        {
            if (!declCache.TryGetValue(t, out var d)) declCache[t] = d = Decls(p, t);
            return d;
        }

        // ── members ──

        /// Lines at depth 1 inside the type's body that declare `name` (a method, field, property, event or constructor).
        static List<(string file, int offset, int line)> MemberDecls(List<(string file, int start, int end, int line)> decls, string name, bool method)
        {
            var res = new List<(string, int, int)>();
            var re = method ? new Regex(@"(?<![.\w])" + Regex.Escape(name) + @"\s*(?:<[^()]*?>)?\s*\(")
                            : new Regex(@"(?<![.\w])" + Regex.Escape(name) + @"\s*(?:[=;,{]|=>|$)", RegexOptions.Multiline);
            foreach (var (file, start, end, _) in decls)
            {
                var (_, clean, lines) = CsSource.Read(file);
                if (clean == null) continue;
                int open = clean.IndexOf('{', start);
                if (open < 0 || open >= end) continue;
                // walk the declarations directly in the type's body: each runs from one ; or } to the next ; { or =>
                int depth = 0, segStart = open + 1;
                for (int i = open + 1; i < end - 1; i++)
                {
                    char c = clean[i];
                    if (depth == 0 && (c == '{' || c == ';' || c == '=' && i + 1 < end && clean[i + 1] == '>'))
                    {
                        var seg = clean.Substring(segStart, i - segStart + (c == '=' ? 2 : 1));
                        var m = re.Match(seg);
                        if (m.Success && !Regex.IsMatch(seg.Substring(0, m.Index), @"\b(?:class|struct|interface|enum|record)\s+\w+[^{]*$"))
                            res.Add((file, segStart + m.Index, CsSource.LineOf(lines, segStart + m.Index)));
                        if (c == '{') { depth = 1; continue; }
                        if (c == '=') { // an expression body: skip to its ;
                            int d = 0; int k = i + 2;
                            for (; k < end; k++) { if (clean[k] is '(' or '[' or '{') d++; else if (clean[k] is ')' or ']' or '}') d--; else if (clean[k] == ';' && d <= 0) break; }
                            i = k; segStart = k + 1; continue;
                        }
                        segStart = i + 1; continue;
                    }
                    if (depth > 0)
                    {
                        if (c == '{') depth++;
                        else if (c == '}' && --depth == 0) segStart = i + 1;   // `{ get; set; } = 5;` and `= new() { … };` leave a segment without a name
                    }
                }
            }
            // a field initializer like `int a = 1, b;` or a property `{ get; } = x;`: the same name may match twice in one segment chain — keep distinct lines
            return res.GroupBy(r => (r.Item1, r.Item3)).Select(g => g.First()).ToList();
        }

        static IEnumerable<MemberInfo> Members(Type t)
        {
            return t.GetMembers(Declared).Where(m =>
            {
                if (m.Name.Contains("<") || m.Name.StartsWith("__") || m.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), false)) return false;
                if (m is MethodInfo mi && mi.IsSpecialName) return false;          // get_/set_/add_/op_
                if (m is Type) return false;
                if (m is FieldInfo fi && (fi.IsSpecialName || fi.Name == "value__")) return false;
                return true;
            }).OrderBy(m => { try { return m.MetadataToken; } catch { return 0; } });
        }

        static bool Shown(MemberInfo m, bool all)
        {
            if (all) return true;
            switch (m)
            {
                case FieldInfo f: return f.IsPublic || f.IsFamily || f.IsFamilyOrAssembly || f.IsDefined(typeof(SerializeField), true) || f.IsDefined(typeof(SerializeReference), true);
                case MethodBase mb: return mb.IsPublic || mb.IsFamily || mb.IsFamilyOrAssembly;
                case PropertyInfo pi: return pi.GetAccessors(true).Any(x => x.IsPublic || x.IsFamily || x.IsFamilyOrAssembly);
                case EventInfo ei: var add = ei.GetAddMethod(true); return add != null && (add.IsPublic || add.IsFamily);
            }
            return false;
        }

        static readonly HashSet<string> UnityMessages = new()
        {
            "Awake", "Start", "Update", "FixedUpdate", "LateUpdate", "OnEnable", "OnDisable", "OnDestroy", "OnValidate", "Reset",
            "OnTriggerEnter", "OnTriggerExit", "OnTriggerStay", "OnCollisionEnter", "OnCollisionExit", "OnCollisionStay",
            "OnTriggerEnter2D", "OnTriggerExit2D", "OnCollisionEnter2D", "OnCollisionExit2D", "OnGUI", "OnDrawGizmos", "OnDrawGizmosSelected",
            "OnApplicationQuit", "OnApplicationFocus", "OnApplicationPause", "OnBecameVisible", "OnBecameInvisible", "OnAnimatorIK", "OnAnimatorMove",
            "OnControllerColliderHit", "OnMouseDown", "OnMouseUp", "OnRenderImage", "OnPreRender", "OnPostRender", "OnTransformParentChanged",
        };

        static void Card(Project p, Type t, bool all, StringBuilder sb)
        {
            var live = p.hot.TryGetValue(t.FullName, out var h) ? h : t;   // members as they are in the running game
            var decls = DeclsCached(p, t);
            var where = decls.Count > 0 ? $"{decls[0].file}:{decls[0].line}" + (decls.Count > 1 ? $" (+{decls.Count - 1} partial)" : "") : "file not found";
            var kind = t.IsInterface ? "interface" : t.IsEnum ? "enum" : t.IsValueType ? "struct" : typeof(Delegate).IsAssignableFrom(t) ? "delegate"
                     : t.IsAbstract && t.IsSealed ? "static class" : t.IsAbstract ? "abstract class" : t.IsSealed ? "sealed class" : "class";
            sb.Append($"## {TypeName(t)} — {kind}");
            if (!string.IsNullOrEmpty(t.Namespace)) sb.Append($" in {t.Namespace}");
            sb.Append($" ({t.Assembly.GetName().Name}) · {where}");
            if (p.newInPlay.Contains(t)) sb.Append($" · NEW in Play (hot edit #{p.hotGen[t]}; Unity compiles it after Play)");
            else if (live != t) sb.Append($" · changed in Play (hot edit #{p.hotGen[live]}): members as the game runs them now");
            sb.AppendLine();
            var chain = new List<string>();
            for (var b = t.BaseType; b != null && b != typeof(object) && b != typeof(ValueType) && b != typeof(Enum); b = b.BaseType) { chain.Add(TypeName(b)); if (b == typeof(MonoBehaviour) || b == typeof(ScriptableObject)) break; }
            var ifaces = t.GetInterfaces().Where(i => t.BaseType == null || !i.IsAssignableFrom(t.BaseType)).Select(TypeName).ToList();
            if (chain.Count > 0 || ifaces.Count > 0)
                sb.AppendLine((chain.Count > 0 ? "inherits " + string.Join(" → ", chain) : "") + (chain.Count > 0 && ifaces.Count > 0 ? " · " : "") + (ifaces.Count > 0 ? "implements " + string.Join(", ", ifaces) : ""));
            if (decls.Count > 0)
            {
                var (text, _, lines) = CsSource.Read(decls[0].file);
                var doc = CsSource.Doc(text, lines, decls[0].line, 400);
                if (doc != null) sb.AppendLine("/// " + doc);
            }

            if (t.IsEnum)
            {
                sb.AppendLine("values: " + string.Join(", ", Enum.GetNames(t).Zip(Enum.GetValues(t).Cast<object>(), (n, v) => $"{n}={Convert.ToInt64(v)}")));
            }
            else
            {
                var members = Members(live).ToList();
                var shown = members.Where(m => Shown(m, all)).ToList();
                var groups = new[] { ("fields", (Func<MemberInfo, bool>)(m => m is FieldInfo)), ("properties", m => m is PropertyInfo), ("events", m => m is EventInfo),
                                     ("constructors", m => m is ConstructorInfo), ("methods", m => m is MethodInfo) };
                var lineCache = new Dictionary<(string, bool), List<(string file, int offset, int line)>>();
                string At(MemberInfo m, int overload)
                {
                    bool method = m is MethodBase;
                    var name = m is ConstructorInfo ? Short(t) : m.Name;
                    if (!lineCache.TryGetValue((name, method), out var hits)) lineCache[(name, method)] = hits = MemberDecls(decls, name, method);
                    if (hits.Count == 0) return "";
                    var hit = hits[Math.Min(overload, hits.Count - 1)];
                    var (text, _, lines) = CsSource.Read(hit.file);
                    var doc = CsSource.Doc(text, lines, hit.line, 140);
                    return (hit.file == decls[0].file ? $"  :{hit.line}" : $"  {Path.GetFileName(hit.file)}:{hit.line}") + (doc != null ? "  — " + doc : "");
                }
                foreach (var (label, test) in groups)
                {
                    // the parameterless constructor the compiler adds by itself is not worth a line
                    var list = shown.Where(test).Where(m => !(m is ConstructorInfo c && c.GetParameters().Length == 0 && MemberDecls(decls, Short(t), true).Count == 0)).ToList();
                    if (list.Count == 0) continue;
                    sb.AppendLine(label + ":");
                    var seen = new Dictionary<string, int>();
                    foreach (var m in list)
                    {
                        var key = m is ConstructorInfo ? ".ctor" : m.Name;
                        seen.TryGetValue(key, out var k); seen[key] = k + 1;
                        // the k-th overload in metadata order is the k-th declaration in the file
                        int overload = m is MethodBase ? members.Where(x => x is MethodBase && (x is ConstructorInfo ? ".ctor" : x.Name) == key).ToList().IndexOf(m) : 0;
                        sb.AppendLine("  " + Sig(m) + At(m, overload));
                    }
                }
                if (!all)
                {
                    var hidden = members.Except(shown).ToList();
                    var msgs = hidden.OfType<MethodInfo>().Where(m => UnityMessages.Contains(m.Name)).Select(m => m.Name + At(m, 0).Split('—')[0].TrimEnd()).Distinct().ToList();
                    if (msgs.Count > 0) sb.AppendLine("Unity messages: " + string.Join(", ", msgs.Select(x => x.Replace("  :", " :").Replace("  ", " "))));
                    int rest = hidden.Count - msgs.Count;
                    if (rest > 0) sb.AppendLine($"(+{rest} private members: members:\"all\")");
                }
                // public members it gets from the project's own base types
                for (var b = t.BaseType; b != null && p.files.ContainsKey(b.Assembly.GetName().Name); b = b.BaseType)
                {
                    var bl = p.hot.TryGetValue(b.FullName, out var bh) ? bh : b;
                    var names = Members(bl).Where(m => Shown(m, false) && !(m is ConstructorInfo)).Select(m => m is MethodInfo ? m.Name + "()" : m.Name).Distinct().ToList();
                    if (names.Count > 0) sb.AppendLine($"from {TypeName(b)}: " + string.Join(", ", names.Take(30)) + (names.Count > 30 ? $" … +{names.Count - 30}" : ""));
                }
            }

            var derived = p.types.Where(x => x != t && !HotSuffix.IsMatch(x.Name) && (t.IsGenericTypeDefinition ? IsGenericSub(x, t) : t.IsAssignableFrom(x))).ToList();
            if (derived.Count > 0)
                sb.AppendLine((t.IsInterface ? "implemented by: " : "derived: ") + string.Join(", ", derived.Take(15).Select(x =>
                {
                    var d = DeclsCached(p, x);
                    return TypeName(x) + (d.Count > 0 ? $" ({d[0].file}:{d[0].line})" : "");
                })) + (derived.Count > 15 ? $" … +{derived.Count - 15}" : ""));
            if (typeof(Component).IsAssignableFrom(t) && !t.IsGenericTypeDefinition)
            {
                Object[] objs;
                try { objs = Object.FindObjectsByType(t, FindObjectsInactive.Include, FindObjectsSortMode.None); } catch { objs = new Object[0]; }
                // one entry per object; several components on one object (a base class) are named with it
                var paths = objs.OfType<Component>().GroupBy(c => c.gameObject).Select(g =>
                {
                    var kinds = g.GroupBy(c => c.GetType()).Select(k => k.Key == t ? null : TypeName(k.Key) + (k.Count() > 1 ? " ×" + k.Count() : "")).Where(x => x != null).ToList();
                    return global::Hot.PathOf(g.Key.gameObject) + (g.Key.activeInHierarchy ? "" : " (inactive)") + (kinds.Count > 0 ? $" ({string.Join(", ", kinds)})" : g.Count() > 1 ? $" (×{g.Count()})" : "");
                }).OrderBy(x => x).ToList();
                sb.AppendLine(paths.Count == 0 ? "in open scenes: none" : $"in open scenes ({paths.Count} object(s)): " + string.Join(", ", paths.Take(10)) + (paths.Count > 10 ? $" … +{paths.Count - 10}" : ""));
            }
            sb.AppendLine();
        }

        /// A short card for the project facts: kind, base type, file:line, up to `max` public or serialized members as signatures with
        /// their lines (methods first; no docs, no bodies), and the derived types with their files. Call ClearDecls() before a batch.
        internal static string Brief(Project p, Type t, int max, int maxDerived = 8)
        {
            var live = p.hot.TryGetValue(t.FullName, out var h) ? h : t;
            var decls = DeclsCached(p, t);
            var kind = t.IsInterface ? "interface" : t.IsEnum ? "enum" : t.IsValueType ? "struct" : t.IsAbstract && t.IsSealed ? "static class" : t.IsAbstract ? "abstract class" : "class";
            var b = t.BaseType;
            var sb = new StringBuilder(TypeName(t) + " — " + kind + (b != null && b != typeof(object) && b != typeof(ValueType) && b != typeof(Enum) ? " : " + TypeName(b) : ""));
            sb.Append(" · " + (decls.Count > 0 ? $"{decls[0].file}:{decls[0].line}" : "file not found"));
            if (t.IsEnum) return sb.Append("\n    values: " + string.Join(", ", Enum.GetNames(t))).ToString();
            if (max > 0)
            {
                var members = Members(live).ToList();
                // list and array fields first (where things are registered: ToolBelt.tools), then methods, properties, fields
                int Rank(MemberInfo m) => m is FieldInfo l && (l.FieldType.IsArray || l.FieldType.IsGenericType && l.FieldType.GetGenericTypeDefinition() == typeof(List<>)) ? 0
                    : m is MethodInfo ? 1 : m is PropertyInfo || m is EventInfo ? 2 : m is FieldInfo f && f.IsDefined(typeof(HideInInspector), true) ? 4 : 3;
                var shown = members.Where(m => Shown(m, false) && !(m is ConstructorInfo c && c.GetParameters().Length == 0)).OrderBy(Rank).ToList();
                var cache = new Dictionary<(string, bool), List<(string file, int offset, int line)>>();
                string At(MemberInfo m)
                {
                    bool method = m is MethodBase; var name = m is ConstructorInfo ? Short(t) : m.Name;
                    if (!cache.TryGetValue((name, method), out var hits)) cache[(name, method)] = hits = MemberDecls(decls, name, method);
                    if (hits.Count == 0) return "";
                    int overload = method ? Math.Max(0, members.Where(x => x is MethodBase && x.Name == m.Name).ToList().IndexOf(m)) : 0;
                    var hit = hits[Math.Min(overload, hits.Count - 1)];
                    return hit.file == decls[0].file ? $" :{hit.line}" : $" {Path.GetFileName(hit.file)}:{hit.line}";
                }
                string Compact(string sig) => Regex.Replace(sig, @"^((?:\[\w+\] )*)(public |private )", "$1");
                var parts = shown.Take(max).Select(m => Compact(Sig(m)) + At(m)).ToList();
                if (parts.Count > 0) sb.Append("\n    " + string.Join("; ", parts) + (shown.Count > max ? $"; … +{shown.Count - max} more" : ""));
            }
            if (maxDerived > 0)
            {
                var derived = p.types.Where(x => x != t && !HotSuffix.IsMatch(x.Name) && !x.IsGenericTypeDefinition && (t.IsGenericTypeDefinition ? IsGenericSub(x, t) : t.IsAssignableFrom(x))).ToList();
                if (derived.Count > 0)
                    sb.Append((t.IsInterface ? "\n    implemented by: " : "\n    derived: ") + string.Join(", ", derived.Take(maxDerived).Select(x =>
                    {
                        var d = DeclsCached(p, x);
                        return TypeName(x) + (d.Count > 0 ? $" ({d[0].file}:{d[0].line})" : "");
                    })) + (derived.Count > maxDerived ? $" … +{derived.Count - maxDerived}" : ""));
            }
            return sb.ToString();
        }

        internal static void ClearDecls() => declCache.Clear();

        internal static string Where(Project p, Type t) { var d = DeclsCached(p, t); return d.Count > 0 ? $"{d[0].file}:{d[0].line}" : "file not found"; }

        static bool IsGenericSub(Type x, Type gen)
        {
            for (var b = x.BaseType; b != null; b = b.BaseType) if (b.IsGenericType && b.GetGenericTypeDefinition() == gen) return true;
            return x.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == gen);
        }

        // ── signatures ──

        static readonly Dictionary<Type, string> Aliases = new()
        {
            [typeof(void)] = "void", [typeof(int)] = "int", [typeof(float)] = "float", [typeof(bool)] = "bool", [typeof(string)] = "string",
            [typeof(object)] = "object", [typeof(double)] = "double", [typeof(long)] = "long", [typeof(byte)] = "byte", [typeof(uint)] = "uint",
            [typeof(short)] = "short", [typeof(ushort)] = "ushort", [typeof(ulong)] = "ulong", [typeof(char)] = "char", [typeof(sbyte)] = "sbyte", [typeof(decimal)] = "decimal",
        };

        public static string TypeName(Type t)
        {
            if (t == null) return "?";
            if (t.IsByRef) return TypeName(t.GetElementType());
            if (Aliases.TryGetValue(t, out var a)) return a;
            if (t.IsArray) return TypeName(t.GetElementType()) + "[" + new string(',', t.GetArrayRank() - 1) + "]";
            if (t.IsGenericParameter) return t.Name;
            if (Nullable.GetUnderlyingType(t) is Type u) return TypeName(u) + "?";
            var name = HotSuffix.Replace(t.Name.Split('`')[0], "");
            if (t.IsNested && !t.IsGenericParameter) name = TypeName(t.DeclaringType).Split('<')[0] + "." + name;
            if (t.IsGenericType)
            {
                var args = t.GetGenericArguments();
                if (t.IsNested) args = args.Skip(t.DeclaringType.GetGenericArguments().Length).ToArray();
                if (args.Length > 0) name += "<" + string.Join(", ", args.Select(TypeName)) + ">";
            }
            return name;
        }

        static string Access(MethodBase m) => m == null ? "" : m.IsPublic ? "public" : m.IsFamily ? "protected" : m.IsFamilyOrAssembly ? "protected internal" : m.IsAssembly ? "internal" : "private";

        static string Mods(MethodBase m)
        {
            var s = Access(m);
            if (m.IsStatic) s += " static";
            if (m is MethodInfo mi)
            {
                if (mi.IsAbstract && !mi.DeclaringType.IsInterface) s += " abstract";
                else if (mi.IsVirtual && !mi.IsFinal)
                    s += mi.GetBaseDefinition().DeclaringType != mi.DeclaringType ? " override" : mi.DeclaringType.IsInterface ? "" : " virtual";
                else if (mi.IsVirtual && mi.IsFinal && mi.GetBaseDefinition().DeclaringType != mi.DeclaringType && !mi.Name.Contains(".")) s += " sealed override";
                if (mi.IsDefined(typeof(System.Runtime.CompilerServices.AsyncStateMachineAttribute), false)) s += " async";
            }
            return s;
        }

        static string Params(ParameterInfo[] ps) => string.Join(", ", ps.Select(p =>
        {
            var pre = p.ParameterType.IsByRef ? (p.IsOut ? "out " : p.IsIn ? "in " : "ref ") : p.IsDefined(typeof(ParamArrayAttribute), false) ? "params " : "";
            var def = "";
            if (p.HasDefaultValue)
            {
                var v = p.DefaultValue;
                def = " = " + (v == null ? (p.ParameterType.IsValueType ? "default" : "null") : v is string s ? $"\"{s}\"" : v is bool b ? (b ? "true" : "false")
                    : v is float f ? f.ToString(System.Globalization.CultureInfo.InvariantCulture) + "f" : p.ParameterType.IsEnum ? TypeName(p.ParameterType) + "." + Enum.GetName(p.ParameterType, v) : Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture));
            }
            return pre + TypeName(p.ParameterType) + " " + p.Name + def;
        }));

        static string Sig(MemberInfo m)
        {
            switch (m)
            {
                case FieldInfo f:
                {
                    var s = (f.IsDefined(typeof(SerializeField), true) ? "[SerializeField] " : "") + (f.IsDefined(typeof(SerializeReference), true) ? "[SerializeReference] " : "")
                          + (f.IsDefined(typeof(NonSerializedAttribute), false) && f.IsPublic ? "[NonSerialized] " : "")
                          + (f.IsPublic ? "public" : f.IsFamily ? "protected" : f.IsAssembly ? "internal" : "private")
                          + (f.IsLiteral ? " const" : f.IsStatic ? " static" : "") + (f.IsInitOnly ? " readonly" : "") + " " + TypeName(f.FieldType) + " " + f.Name;
                    if (f.IsLiteral) try { var v = f.GetRawConstantValue(); s += " = " + (v is string str ? $"\"{str}\"" : Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture)); } catch { }
                    var range = f.GetCustomAttribute<RangeAttribute>();
                    if (range != null) s += $"  [Range({range.min}, {range.max})]";
                    return s;
                }
                case PropertyInfo pi:
                {
                    var g = pi.GetGetMethod(true); var st = pi.GetSetMethod(true);
                    var main = new[] { g, st }.Where(x => x != null).OrderBy(x => x.IsPublic ? 0 : x.IsFamily ? 1 : 2).First();
                    var acc = (g != null ? (Access(g) != Access(main) ? Access(g) + " get; " : "get; ") : "") + (st != null ? (Access(st) != Access(main) ? Access(st) + " set; " : "set; ") : "");
                    var idx = pi.GetIndexParameters();
                    return $"{Mods(main)} {TypeName(pi.PropertyType)} " + (idx.Length > 0 ? $"this[{Params(idx)}]" : pi.Name) + " { " + acc + "}";
                }
                case EventInfo e: return $"{Mods(e.GetAddMethod(true))} event {TypeName(e.EventHandlerType)} {e.Name}";
                case ConstructorInfo c: return $"{Access(c)}{(c.IsStatic ? " static" : "")} {HotSuffix.Replace(c.DeclaringType.Name.Split('`')[0], "")}({Params(c.GetParameters())})";
                case MethodInfo mi:
                {
                    var gen = mi.IsGenericMethodDefinition ? "<" + string.Join(", ", mi.GetGenericArguments().Select(x => x.Name)) + ">" : "";
                    return $"{Mods(mi)} {TypeName(mi.ReturnType)} {mi.Name}{gen}({Params(mi.GetParameters())})";
                }
            }
            return m.Name;
        }

        // ── find: one declaration and its body ──

        static void Find(Project p, string name, StringBuilder sb)
        {
            string typePart = null, member = name;
            var dot = name.LastIndexOf('.');
            if (dot > 0) { typePart = name.Substring(0, dot); member = name.Substring(dot + 1); }
            member = member.Split('(')[0].Trim();
            int shown = 0;
            // a type with that name
            if (typePart == null || Resolve(p, name).Count > 0)
                foreach (var t in Resolve(p, name).Take(2))
                {
                    var d = DeclsCached(p, t);
                    if (d.Count == 0) { sb.AppendLine($"{TypeName(t)}: compiled, but its source file wasn't found"); continue; }
                    foreach (var (file, start, end, line) in d) Body(sb, $"{Kind(t)} {TypeName(t)}", file, start, end, line);
                    shown++;
                }
            if (shown > 0) return;
            // a member: Type.Member or a bare name in any project type
            var owners = typePart != null ? Resolve(p, typePart) : p.types.Where(t => !HotSuffix.IsMatch(t.Name)).ToList();
            var hits = new List<(Type t, MemberInfo m)>();
            foreach (var t in owners)
            {
                var live = p.hot.TryGetValue(t.FullName, out var h) ? h : t;
                foreach (var m in Members(live).Where(m => m.Name == member || m is ConstructorInfo && Short(t) == member)) { hits.Add((t, m)); }
                if (hits.Count > 12) break;
            }
            foreach (var group in hits.GroupBy(x => x.t).Take(4))
            {
                var t = group.Key;
                var decls = DeclsCached(p, t);
                bool method = group.First().m is MethodBase;
                var at = MemberDecls(decls, member, method);
                if (at.Count == 0 && !method) at = MemberDecls(decls, member, true);
                if (at.Count == 0) { foreach (var (_, m) in group) sb.AppendLine($"{TypeName(t)}.{Sig(m)} — declaration not found in source"); continue; }
                foreach (var (file, offset, line) in at.Take(4))
                {
                    var (_, clean, _) = CsSource.Read(file);
                    Body(sb, $"{TypeName(t)}.{member}", file, StartOfDecl(clean, offset), CsSource.DeclEnd(clean, offset), CsSource.LineOf(CsSource.Read(file).lines, StartOfDecl(clean, offset)));
                }
                shown++;
            }
            if (hits.GroupBy(x => x.t).Count() > 4) sb.AppendLine($"… also in: " + string.Join(", ", hits.GroupBy(x => x.t).Skip(4).Select(g => TypeName(g.Key))));
            if (shown == 0) sb.AppendLine($"{name}: no type or member with that name in the project's code{Elsewhere(member)}");
        }

        static string Kind(Type t) => t.IsInterface ? "interface" : t.IsEnum ? "enum" : t.IsValueType ? "struct" : "class";

        // back from a member's name to the start of its declaration line (modifiers, return type)
        static int StartOfDecl(string clean, int offset) { int s = clean.LastIndexOf('\n', Math.Max(0, offset - 1)) + 1; while (s < offset && char.IsWhiteSpace(clean[s])) s++; return s; }

        static void Body(StringBuilder sb, string title, string file, int start, int end, int line)
        {
            var (text, _, lines) = CsSource.Read(file);
            int s = StartOfDecl(text, start);
            int endLine = CsSource.LineOf(lines, Math.Max(start, end - 1));
            sb.AppendLine($"### {title} — {file}:{line}-{endLine}");
            var body = text.Substring(s, Math.Max(0, Math.Min(end, text.Length) - s));
            // dedent by the declaration's own indent
            int indent = start - (text.LastIndexOf('\n', Math.Max(0, start - 1)) + 1);
            var outLines = body.Split('\n').Select((l, i) => i == 0 ? l.TrimStart() : l.Length >= indent && l.Substring(0, indent).Trim().Length == 0 ? l.Substring(indent) : l.TrimStart()).Select(l => l.TrimEnd('\r'));
            sb.AppendLine(string.Join("\n", outLines));
            sb.AppendLine();
        }

        /// Not code: scene objects and assets with that name, so the agent knows where to look instead.
        static string Elsewhere(string name)
        {
            var sb = new StringBuilder();
            try
            {
                var objs = Object.FindObjectsByType<Transform>(FindObjectsInactive.Include, FindObjectsSortMode.None).Where(t => t.name == name).Select(t => global::Hot.PathOf(t.gameObject)).Take(5).ToList();
                if (objs.Count > 0) sb.Append(" · scene objects with that name: " + string.Join(", ", objs) + " (inspect them)");
                var assets = AssetDatabase.FindAssets(name).Select(AssetDatabase.GUIDToAssetPath).Where(x => Path.GetFileNameWithoutExtension(x) == name).Take(5).ToList();
                if (assets.Count > 0) sb.Append(" · assets: " + string.Join(", ", assets));
            }
            catch { }
            return sb.ToString();
        }
    }
}
