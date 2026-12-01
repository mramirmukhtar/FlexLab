// Script gate compiler (Roslyn shipped with Unity). Unity doesn't compile this file (folder with "~"):
// FlexLab compiles it itself the first time FlexLab AI starts and caches it in Library/FlexLabLive.
//
// Answers one question before the agent's write reaches the disk: would this .cs, with its new text, compile together with the
// other files of its assembly (as they are on disk) against the compiled assemblies it references? Only the written file is
// checked (its semantic model), so a pending multi-file edit can't make it fail through another file. Parsed files and the
// compilation are kept between calls and updated per file, so a check after the first one costs little.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace FlexLab.Live.GateCompiler
{
    public static class Gate
    {
        sealed class Asm
        {
            public string key;                                                 // references, defines, unsafe: a new one starts over
            public CSharpCompilation comp;                                     // the files as on disk
            public readonly Dictionary<string, (long stamp, SyntaxTree tree, HashSet<string> names)> files = new Dictionary<string, (long, SyntaxTree, HashSet<string>)>();
            public CSharpParseOptions parse;
            public HashSet<string> metaTypes;                                  // type and namespace names in the references
        }

        static readonly object busy = new object();
        static readonly Dictionary<string, Asm> asms = new Dictionary<string, Asm>();
        static readonly Dictionary<string, (long stamp, MetadataReference r)> refCache = new Dictionary<string, (long, MetadataReference)>();
        // errors a pending multi-file edit usually causes (a type or member the agent hasn't written yet)
        static readonly Regex notYet = new Regex("^CS(0246|0234|0103|1061|0117)$");
        static readonly Regex quoted = new Regex("'([^']*)'");

        static long Stamp(string p) { var f = new FileInfo(p); return f.Exists ? f.LastWriteTimeUtc.Ticks ^ (f.Length << 1) : 0; }

        static MetadataReference Ref(string path)
        {
            var s = Stamp(path);
            if (refCache.TryGetValue(path, out var c) && c.stamp == s) return c.r;
            var r = MetadataReference.CreateFromFile(path);
            refCache[path] = (s, r);
            return r;
        }

        static HashSet<string> Declared(SyntaxTree t)
        {
            var set = new HashSet<string>();
            foreach (var n in t.GetRoot().DescendantNodes())
                switch (n)
                {
                    case BaseTypeDeclarationSyntax b: set.Add(b.Identifier.ValueText); break;
                    case DelegateDeclarationSyntax d: set.Add(d.Identifier.ValueText); break;
                    case MethodDeclarationSyntax m: set.Add(m.Identifier.ValueText); break;
                    case PropertyDeclarationSyntax p: set.Add(p.Identifier.ValueText); break;
                    case EventDeclarationSyntax e: set.Add(e.Identifier.ValueText); break;
                    case EnumMemberDeclarationSyntax em: set.Add(em.Identifier.ValueText); break;
                    case VariableDeclaratorSyntax v when v.Parent?.Parent is BaseFieldDeclarationSyntax: set.Add(v.Identifier.ValueText); break;
                    case NamespaceDeclarationSyntax ns: foreach (var part in ns.Name.ToString().Split('.')) set.Add(part.Trim()); break;
                }
            return set;
        }

        static void Names(INamespaceSymbol ns, HashSet<string> into)
        {
            foreach (var m in ns.GetMembers())
            {
                into.Add(m.Name);
                if (m is INamespaceSymbol sub) Names(sub, into);
                else if (m is INamedTypeSymbol t) foreach (var nested in t.GetTypeMembers()) into.Add(nested.Name);
            }
        }

        /// The written file's compile errors as "path(line,col): error CSxxxx: message" lines (at most `max`), or null when it compiles.
        /// Errors that refer to names not declared anywhere in the project (yet) are left out, and so are errors the file on disk
        /// already has. `paths`: the assembly's source files; `target`: the written file (may be new); `text`: its new text.
        public static string Check(string asmName, string[] paths, string[] refPaths, string[] defines, bool allowUnsafe,
            string target, string text, int max, int waitMs)
        {
            if (!System.Threading.Monitor.TryEnter(busy, waitMs)) throw new TimeoutException("the gate is busy");
            try
            {
                var key = string.Join("|", refPaths.OrderBy(x => x)) + "#" + string.Join(";", defines.OrderBy(x => x)) + "#" + allowUnsafe;
                if (!asms.TryGetValue(asmName, out var a) || a.key != key)
                {
                    a = asms[asmName] = new Asm { key = key, parse = new CSharpParseOptions(LanguageVersion.Latest, DocumentationMode.None, SourceCodeKind.Regular, defines) };
                    var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: allowUnsafe, concurrentBuild: true);
                    a.comp = CSharpCompilation.Create(asmName, new SyntaxTree[0], refPaths.Distinct().Where(File.Exists).Select(Ref), options);
                }
                // the assembly's files as they are on disk now: parse what is new or changed, drop what is gone
                var all = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
                foreach (var gone in a.files.Keys.Where(p => !all.Contains(p)).ToList()) { a.comp = a.comp.RemoveSyntaxTrees(a.files[gone].tree); a.files.Remove(gone); }
                foreach (var p in paths)
                {
                    var s = Stamp(p);
                    if (s == 0) continue;
                    if (a.files.TryGetValue(p, out var f) && f.stamp == s) continue;
                    var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(p), a.parse, p, Encoding.UTF8);
                    a.comp = f.tree != null ? a.comp.ReplaceSyntaxTree(f.tree, tree) : a.comp.AddSyntaxTrees(tree);
                    a.files[p] = (s, tree, Declared(tree));
                }

                var newTree = CSharpSyntaxTree.ParseText(text, a.parse, target, Encoding.UTF8);
                a.files.TryGetValue(target, out var old);
                var comp = old.tree != null ? a.comp.ReplaceSyntaxTree(old.tree, newTree) : a.comp.AddSyntaxTrees(newTree);
                var errs = Errors(comp, newTree);
                if (errs.Count == 0) return null;

                // names the project declares (the other files and this one's new text) and the references' type and namespace names
                var declared = new HashSet<string>(Declared(newTree));
                foreach (var f in a.files) if (!string.Equals(f.Key, target, StringComparison.OrdinalIgnoreCase)) declared.UnionWith(f.Value.names);
                errs = errs.Where(d =>
                {
                    if (!notYet.IsMatch(d.Id)) return true;
                    var q = quoted.Matches(d.GetMessage(CultureInfo.InvariantCulture)).Cast<Match>().Select(m => m.Groups[1].Value).ToList();
                    var name = (d.Id == "CS1061" || d.Id == "CS0117") && q.Count > 1 ? q[1] : q.FirstOrDefault();
                    if (string.IsNullOrEmpty(name)) return true;
                    name = name.Split('<')[0].Split('.').Last();
                    if (declared.Contains(name)) return true;
                    if (d.Id == "CS1061" || d.Id == "CS0117") return false;   // a member nobody declares yet: the next file may add it
                    if (a.metaTypes == null) { a.metaTypes = new HashSet<string>(); Names(a.comp.GlobalNamespace, a.metaTypes); }
                    return a.metaTypes.Contains(name);                         // a known type/namespace: a missing using, a real error
                }).ToList();
                // errors the file already has on disk are not this edit's
                if (errs.Count > 0 && old.tree != null)
                {
                    var before = Errors(a.comp, old.tree).Select(Sig).ToList();
                    errs = errs.Where(d => { var s = Sig(d); var i = before.IndexOf(s); if (i < 0) return true; before.RemoveAt(i); return false; }).ToList();
                }
                if (errs.Count == 0) return null;
                return string.Join("\n", errs.OrderBy(d => d.Location.SourceSpan.Start).Take(max).Select(d =>
                {
                    var l = d.Location.GetLineSpan();
                    return $"{l.Path}({l.StartLinePosition.Line + 1},{l.StartLinePosition.Character + 1}): error {d.Id}: {d.GetMessage(CultureInfo.InvariantCulture)}";
                }));
            }
            finally { System.Threading.Monitor.Exit(busy); }
        }

        static string Sig(Diagnostic d) => d.Id + " " + d.GetMessage(CultureInfo.InvariantCulture);

        static List<Diagnostic> Errors(CSharpCompilation comp, SyntaxTree tree)
            => tree.GetDiagnostics().Concat(comp.GetSemanticModel(tree).GetDiagnostics())
                .Where(d => d.Severity == DiagnosticSeverity.Error).GroupBy(d => d.Id + d.Location.SourceSpan).Select(g => g.First()).ToList();
    }
}
