using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEditor;

namespace FlexLab.Live.Hot
{
    /// The C# compiler that ships with Unity itself (Roslyn for Mono): nothing is downloaded or added to the project.
    /// Used here only to build HotCompiler.cs (via reflection); after that HotCompiler works with Roslyn directly.
    static class Roslyn
    {
        static readonly string[] Names = { "System.Collections.Immutable", "System.Reflection.Metadata", "Microsoft.CodeAnalysis", "Microsoft.CodeAnalysis.CSharp" };
        public static readonly List<string> Files = new();
        static Assembly ca, cs;

        static string MonoDir()
        {
            var c = EditorApplication.applicationContentsPath;
            foreach (var d in new[] { Path.Combine(c, "MonoBleedingEdge", "lib", "mono", "4.5"), Path.Combine(c, "Resources", "Scripting", "MonoBleedingEdge", "lib", "mono", "4.5") })
                if (File.Exists(Path.Combine(d, "Microsoft.CodeAnalysis.CSharp.dll"))) return d;
            throw new Exception("couldn't find Roslyn in the Unity installation (" + c + ")");
        }

        public static IEnumerable<string> Facades()
        {
            string d;
            try { d = Path.Combine(MonoDir(), "Facades"); } catch { yield break; }
            foreach (var n in new[] { "netstandard.dll", "System.Runtime.dll" })
                if (File.Exists(Path.Combine(d, n))) yield return Path.Combine(d, n);
        }

        static bool hooked; [ThreadStatic] static bool resolving;
        public static void Load()
        {
            if (cs != null) return;
            var dir = MonoDir();
            Files.Clear();
            if (hooked) goto load;
            hooked = true;
            // Only for Roslyn's own needs: answering every unresolved name from Unity's Mono folder gave other tools
            // (e.g. the Unity CLI's script eval with its own Roslyn) a wrong System.Memory and broke them.
            AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
            {
                if (resolving) return null;   // our own lookups below must not come back here
                var n = new AssemblyName(e.Name).Name;
                var from = e.RequestingAssembly?.GetName().Name ?? "";
                if (!Names.Contains(n) && !Names.Contains(from) && !from.StartsWith("HotCompiler") && !from.StartsWith("FlexLab")) return null;
                // Already in Unity (System.Memory, Unsafe… — Unity's own, forwarding to mscorlib): use that one. A second copy
                // from the Mono folder (an older full System.Memory) makes two ReadOnlySpan types and breaks other tools.
                var have = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => !a.IsDynamic && a.GetName().Name == n);
                if (have != null) return have;
                try { resolving = true; var std = Assembly.Load(new AssemblyName(n)); if (std != null) return std; } catch { } finally { resolving = false; }
                foreach (var d in new[] { Path.Combine(dir, "Facades"), dir })
                    if (File.Exists(Path.Combine(d, n + ".dll"))) return Assembly.Load(File.ReadAllBytes(Path.Combine(d, n + ".dll")));
                return null;
            };
            load:
            foreach (var n in Names)
            {
                var loaded = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => !a.IsDynamic && a.GetName().Name == n);
                // from bytes, not LoadFrom: LoadFrom would pull its neighbours from the Mono folder by itself (an old System.Memory
                // that breaks other tools); this way every dependency comes through the resolver above
                var asm = loaded ?? Assembly.Load(File.ReadAllBytes(Path.Combine(dir, n + ".dll")));
                string loc = null;
                try { loc = asm.Location; } catch { }
                Files.Add(string.IsNullOrEmpty(loc) ? Path.Combine(dir, n + ".dll") : loc);
                if (n == "Microsoft.CodeAnalysis") ca = asm;
                if (n == "Microsoft.CodeAnalysis.CSharp") cs = asm;
            }
        }

        /// References for FlexLab's own code that uses Roslyn: exactly this Roslyn. Another package's renamed copy of it
        /// (Unity AI Assistant's Microsoft.CodeAnalysis_AIA, System.Collections.Immutable_AIA…) would make every Roslyn type ambiguous.
        public static string[] With(IEnumerable<string> refs)
            => refs.Where(r => { var n = Path.GetFileNameWithoutExtension(r); return !Names.Any(n.StartsWith); }).Concat(Files).ToArray();

        /// Compile one file into a dll. null — success, otherwise the error text.
        public static string Build(string source, string[] refs, string outDll, string name = "HotCompiler", bool exe = false)
        {
            var treeT = cs.GetType("Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree");
            var parse = treeT.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Where(m => m.Name == "ParseText" && m.GetParameters()[0].ParameterType == typeof(string)).OrderBy(m => m.GetParameters().Length).First();
            var tree = Call(parse, null, ("text", source), ("path", name + ".cs"));

            var mrT = ca.GetType("Microsoft.CodeAnalysis.MetadataReference");
            var fromFile = mrT.GetMethod("CreateFromFile", BindingFlags.Public | BindingFlags.Static);
            var refArr = Array.CreateInstance(mrT, refs.Length);
            for (int i = 0; i < refs.Length; i++) refArr.SetValue(Call(fromFile, null, ("path", refs[i])), i);

            var optT = cs.GetType("Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions");
            var kind = Enum.Parse(ca.GetType("Microsoft.CodeAnalysis.OutputKind"), exe ? "ConsoleApplication" : "DynamicallyLinkedLibrary");
            var ctor = optT.GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();
            var opts = Call(ctor, null, ("outputKind", kind));

            var treeBase = ca.GetType("Microsoft.CodeAnalysis.SyntaxTree");
            var trees = Array.CreateInstance(treeBase, 1); trees.SetValue(tree, 0);
            var compT = cs.GetType("Microsoft.CodeAnalysis.CSharp.CSharpCompilation");
            var create = compT.GetMethod("Create", BindingFlags.Public | BindingFlags.Static);
            var comp = Call(create, null, ("assemblyName", name), ("syntaxTrees", trees), ("references", refArr), ("options", opts));

            var emit = ca.GetType("Microsoft.CodeAnalysis.Compilation").GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Where(m => m.Name == "Emit" && m.GetParameters()[0].Name == "peStream").OrderByDescending(m => m.GetParameters().Length).First();
            using var ms = new MemoryStream();
            var res = Call(emit, comp, ("peStream", ms));
            if ((bool)res.GetType().GetProperty("Success").GetValue(res))
            {
                File.WriteAllBytes(outDll, ms.ToArray());
                return null;
            }
            var diags = (System.Collections.IEnumerable)res.GetType().GetProperty("Diagnostics").GetValue(res);
            return string.Join("\n", diags.Cast<object>().Select(d => d.ToString()).Where(s => s.Contains("error")).Take(20));
        }

        static object Call(MethodBase m, object target, params (string name, object value)[] given)
        {
            var ps = m.GetParameters();
            var a = new object[ps.Length];
            for (int i = 0; i < ps.Length; i++)
            {
                var g = given.FirstOrDefault(x => x.name == ps[i].Name);
                var t = ps[i].ParameterType;
                if (g.name != null) a[i] = g.value;
                else if (ps[i].HasDefaultValue && ps[i].DefaultValue != null && ps[i].DefaultValue != DBNull.Value)
                    a[i] = t.IsEnum && ps[i].DefaultValue.GetType() != t ? Enum.ToObject(t, ps[i].DefaultValue) : ps[i].DefaultValue;
                else a[i] = t.IsValueType ? Activator.CreateInstance(t) : null;
            }
            return m is ConstructorInfo c ? c.Invoke(a) : m.Invoke(target, a);
        }
    }
}
