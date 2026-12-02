// Script gate compiler (Roslyn shipped with Unity). Unity doesn't compile this file (folder with "~"):
// FlexLab compiles it itself the first time FlexLab AI starts and caches it in Library/FlexLabLive.
//
// Answers one question after the agent's writes: would Unity's compile of these assemblies pass with the files as they are on
// disk now? Each assembly is compiled whole against the assemblies it references; a project assembly whose scripts changed since
// Unity's last compile is referenced from memory (its compilation here), not from its stale .dll, so a member added in a runtime
// script and used by an editor script counts. Parsed files and compilations are kept between calls and updated per file.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace FlexLab.Live.GateCompiler
{
    public static class Gate
    {
        sealed class Asm
        {
            public string key;                                                 // reference paths, defines, unsafe: a new one starts over
            public CSharpCompilation comp;                                     // the files as on disk
            public readonly Dictionary<string, (long stamp, SyntaxTree tree)> files = new Dictionary<string, (long, SyntaxTree)>();
            public readonly Dictionary<string, MetadataReference> refs = new Dictionary<string, MetadataReference>();   // path → the reference in use
            public CSharpParseOptions parse;
            public int version;                                                // changes with every change of `comp`
            public (int version, MetadataReference r) asRef;                   // this compilation as a reference for the others
            public string projectAt;                                           // the whole assembly's errors ("" none; null: not known yet)
        }

        static readonly object busy = new object();
        // Unity is about to reload scripts: stop at once, or the reload waits for this thread forever (Unity hangs)
        static readonly System.Threading.CancellationTokenSource stop = new System.Threading.CancellationTokenSource();
        public static void Cancel() { try { stop.Cancel(); } catch { } }
        static readonly Dictionary<string, Asm> asms = new Dictionary<string, Asm>();
        static readonly Dictionary<string, (long stamp, MetadataReference r)> refCache = new Dictionary<string, (long, MetadataReference)>();

        static long Stamp(string p) { var f = new FileInfo(p); return f.Exists ? f.LastWriteTimeUtc.Ticks ^ (f.Length << 1) : 0; }

        static MetadataReference Ref(string path)
        {
            var s = Stamp(path);
            if (refCache.TryGetValue(path, out var c) && c.stamp == s) return c.r;
            var r = MetadataReference.CreateFromFile(path);
            refCache[path] = (s, r);
            return r;
        }

        // the assembly's files as they are on disk now: parse what is new or changed, drop what is gone; references: a rebuilt .dll is
        // read again, and a project assembly named in `live` comes from its compilation here
        static Asm Sync(string asmName, string[] paths, string[] refPaths, string[] defines, bool allowUnsafe, string[] live)
        {
            refPaths = refPaths.Distinct().Where(File.Exists).ToArray();
            var key = string.Join("|", refPaths.OrderBy(x => x)) + "#" + string.Join(";", defines.OrderBy(x => x)) + "#" + allowUnsafe;
            if (!asms.TryGetValue(asmName, out var a) || a.key != key)
            {
                a = asms[asmName] = new Asm { key = key, parse = new CSharpParseOptions(LanguageVersion.Preview, DocumentationMode.None, SourceCodeKind.Regular, defines) };
                var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: allowUnsafe, concurrentBuild: true);
                foreach (var p in refPaths) a.refs[p] = Ref(p);
                a.comp = CSharpCompilation.Create(asmName, new SyntaxTree[0], a.refs.Values, options);
            }
            void Changed() { a.projectAt = null; a.version++; }
            foreach (var p in a.refs.Keys.ToList())
            {
                var n = Path.GetFileNameWithoutExtension(p);
                var want = live.Contains(n) && n != asmName && asms.TryGetValue(n, out var y) ? AsRef(y) : Ref(p);
                if (ReferenceEquals(want, a.refs[p])) continue;
                a.comp = a.comp.ReplaceReference(a.refs[p], want); a.refs[p] = want; Changed();
            }
            var all = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
            foreach (var gone in a.files.Keys.Where(p => !all.Contains(p)).ToList()) { a.comp = a.comp.RemoveSyntaxTrees(a.files[gone].tree); a.files.Remove(gone); Changed(); }
            foreach (var p in paths)
            {
                var s = Stamp(p);
                if (s == 0) { if (a.files.TryGetValue(p, out var g)) { a.comp = a.comp.RemoveSyntaxTrees(g.tree); a.files.Remove(p); Changed(); } continue; }   // deleted
                if (a.files.TryGetValue(p, out var f) && f.stamp == s) continue;
                stop.Token.ThrowIfCancellationRequested();
                var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(p), a.parse, p, Encoding.UTF8, stop.Token);
                a.comp = f.tree != null ? a.comp.ReplaceSyntaxTree(f.tree, tree) : a.comp.AddSyntaxTrees(tree);
                a.files[p] = (s, tree);
                Changed();
            }
            return a;
        }

        static MetadataReference AsRef(Asm y)
        {
            if (y.asRef.r == null || y.asRef.version != y.version) y.asRef = (y.version, y.comp.ToMetadataReference());
            return y.asRef.r;
        }

        /// The whole assembly as it is on disk: its compile errors as "path(line,col): error CSxxxx: message" lines (at most `max`,
        /// then a count of the rest), or null when it compiles. Every error counts, a name the next file of a change adds too: the
        /// question is whether Unity's compile of the assembly would pass now. `live`: project assemblies to reference from memory
        /// (checked before this one in the same round).
        public static string Project(string asmName, string[] paths, string[] refPaths, string[] defines, bool allowUnsafe, string[] live, int max, int waitMs)
        {
            stop.Token.ThrowIfCancellationRequested();
            if (!System.Threading.Monitor.TryEnter(busy, waitMs)) throw new TimeoutException("the gate is busy");
            try
            {
                stop.Token.ThrowIfCancellationRequested();
                var a = Sync(asmName, paths, refPaths, defines, allowUnsafe, live ?? new string[0]);
                if (a.projectAt != null) return a.projectAt.Length == 0 ? null : a.projectAt;
                var errs = a.comp.GetDiagnostics(stop.Token).Where(d => d.Severity == DiagnosticSeverity.Error && d.Location.IsInSource).ToList();
                var text = string.Join("\n", errs.OrderBy(d => d.Location.SourceTree?.FilePath).ThenBy(d => d.Location.SourceSpan.Start).Take(max).Select(d =>
                {
                    var l = d.Location.GetLineSpan();
                    return $"{l.Path}({l.StartLinePosition.Line + 1},{l.StartLinePosition.Character + 1}): error {d.Id}: {d.GetMessage(CultureInfo.InvariantCulture)}";
                })) + (errs.Count > max ? $"\n... {errs.Count - max} more" : "");
                a.projectAt = errs.Count == 0 ? "" : text;
                return errs.Count == 0 ? null : text;
            }
            finally { System.Threading.Monitor.Exit(busy); }
        }

        /// Where project symbols are used, found by meaning (not text): for each query ("Health", "Health.TakeDamage", "TakeDamage",
        /// "Player.speed") its declaration, then every use grouped by file with the member it sits in and its kind (call, write, read,
        /// type), and for a type its derived types and implementers, for a method its overrides. Assemblies come in dependency order.
        public static string Usages(string[] names, string[][] paths, string[][] refPaths, string[][] defines, bool[] allowUnsafe, string[] queries, int max, int waitMs)
        {
            stop.Token.ThrowIfCancellationRequested();
            if (!System.Threading.Monitor.TryEnter(busy, waitMs)) throw new TimeoutException("the gate is busy");
            try
            {
                var comps = new List<Asm>();
                for (int i = 0; i < names.Length; i++) comps.Add(Sync(names[i], paths[i], refPaths[i], defines[i], allowUnsafe[i], names));
                var sb = new StringBuilder();
                foreach (var q0 in queries)
                {
                    var q = q0.Trim(); if (q.Length == 0) continue;
                    var parts = q.Split('.'); var name = parts[parts.Length - 1]; var owner = parts.Length > 1 ? parts[parts.Length - 2] : null;
                    // the symbols the query means: declared in the project's source
                    var targets = new List<ISymbol>();
                    foreach (var a in comps)
                        foreach (var sym in a.comp.GetSymbolsWithName(n => n == name, SymbolFilter.TypeAndMember, stop.Token))
                            if (owner == null || sym.ContainingType?.Name == owner || sym is INamedTypeSymbol && sym.ContainingNamespace?.ToDisplayString().EndsWith(owner) == true)
                                if (!targets.Any(t => Id(t) == Id(sym))) targets.Add(sym);
                    if (targets.Count == 0) { sb.AppendLine($"## {q}: not declared in the project's scripts (a Unity or package API? use the docs)"); continue; }
                    if (targets.Count > 6) { sb.AppendLine($"## {q}: {targets.Count} declarations — name the type too: " + string.Join(", ", targets.Take(8).Select(t => t.ContainingType != null ? t.ContainingType.Name + "." + t.Name : t.Name).Distinct())); continue; }
                    var ids = new HashSet<string>(targets.Select(Id));
                    // calls through an interface the member implements count too ("via IDamageable")
                    var via = new Dictionary<string, string>();
                    foreach (var t in targets.Where(t => (t is IMethodSymbol || t is IPropertySymbol) && t.ContainingType != null))
                        foreach (var iface in t.ContainingType.AllInterfaces)
                            foreach (var im in iface.GetMembers(t.Name))
                                if (Id(t.ContainingType.FindImplementationForInterfaceMember(im)) == Id(t)) via[Id(im)] = iface.Name;
                    foreach (var t in targets) sb.AppendLine($"## {Show(t)} — {Kind(t)}, {Where(t.Locations.FirstOrDefault())}");
                    var hits = new List<(string file, int line, int col, string inMember, string kind, string code)>();
                    var related = new List<string>();
                    foreach (var a in comps)
                        foreach (var tree in a.files.Values.Select(f => f.tree))
                        {
                            var text = tree.GetText(stop.Token);
                            if (text.ToString().IndexOf(name, StringComparison.Ordinal) < 0) continue;
                            var model = a.comp.GetSemanticModel(tree, true);
                            var root = tree.GetRoot(stop.Token);
                            foreach (var tok in root.DescendantTokens().Where(k => k.IsKind(SyntaxKind.IdentifierToken) && k.ValueText == name))
                            {
                                var node = tok.Parent;
                                var decl = model.GetDeclaredSymbol(node, stop.Token);
                                if (decl != null)
                                {   // overrides and implementations of a target, derived types
                                    if (decl is IMethodSymbol dm && dm.OverriddenMethod != null && ids.Contains(Id(dm.OverriddenMethod))) related.Add($"override {Show(dm)} {Where(tok.GetLocation())}");
                                    continue;
                                }
                                var si = model.GetSymbolInfo(node, stop.Token);
                                var sym = si.Symbol ?? si.CandidateSymbols.FirstOrDefault();
                                if (sym == null) continue;
                                if (sym is IMethodSymbol ms && ms.MethodKind == MethodKind.Constructor) sym = ms.ContainingType;
                                var sid = Id(sym.OriginalDefinition);
                                if (!ids.Contains(sid) && !via.ContainsKey(sid)) continue;
                                var line = tok.GetLocation().GetLineSpan();
                                var member = node.AncestorsAndSelf().Select(n => model.GetDeclaredSymbol(n, stop.Token)).FirstOrDefault(d => d is IMethodSymbol || d is IPropertySymbol || d is IFieldSymbol || d is INamedTypeSymbol);
                                var code = text.Lines[line.StartLinePosition.Line].ToString().Trim();
                                hits.Add((line.Path, line.StartLinePosition.Line + 1, line.StartLinePosition.Character, member == null ? "" : (member.ContainingType != null ? member.ContainingType.Name + "." : "") + member.Name, UseKind(node, sym) + (via.TryGetValue(sid, out var vi) ? " via " + vi : ""), code.Length > 110 ? code.Substring(0, 110) + "…" : code));
                            }
                        }
                    foreach (var t in targets.OfType<INamedTypeSymbol>())
                        foreach (var a in comps)
                            foreach (var d in a.comp.GetSymbolsWithName(_ => true, SymbolFilter.Type, stop.Token).OfType<INamedTypeSymbol>())
                            {
                                if (d.BaseType != null && Id(d.BaseType.OriginalDefinition) == Id(t)) related.Add($"derived {d.Name} {Where(d.Locations.FirstOrDefault())}");
                                else if (d.Interfaces.Any(i => Id(i.OriginalDefinition) == Id(t))) related.Add($"implements {d.Name} {Where(d.Locations.FirstOrDefault())}");
                            }
                    foreach (var r in related.Distinct()) sb.AppendLine("  " + r);
                    var uses = hits.Distinct().ToList();
                    sb.AppendLine(uses.Count == 0 ? "  no uses in the project's scripts" : $"  {uses.Count} use(s) in {uses.Select(h => h.file).Distinct().Count()} file(s):");
                    foreach (var g in uses.GroupBy(h => h.file).Take(40))
                    {
                        sb.AppendLine("  " + g.Key);
                        var lines = g.GroupBy(h => (h.line, h.inMember)).ToList();
                        foreach (var l in lines.Take(12)) sb.AppendLine($"    :{l.Key.line} {l.Key.inMember} [{string.Join(", ", l.Select(h => h.kind).Distinct())}{(l.Count() > 1 ? $" ×{l.Count()}" : "")}]  {l.First().code}");
                        if (lines.Count > 12) sb.AppendLine($"    … {lines.Count - 12} more lines here");
                    }
                    int files = uses.Select(h => h.file).Distinct().Count();
                    if (files > 40) sb.AppendLine($"  … {files - 40} more files (narrow the query to see them)");
                    if (sb.Length > max) { sb.AppendLine("… cut here (too long): query fewer names"); break; }
                }
                if (sb.Length > 0) sb.AppendLine("Not covered: names in strings (SendMessage, Invoke), UnityEvents and animation events in scenes/prefabs, `#if` code not compiled now, code outside Assets — grep the name for those before a rename.");
                return sb.ToString();
            }
            finally { System.Threading.Monitor.Exit(busy); }
        }

        static string Id(ISymbol s) => s == null ? "" : (s.GetDocumentationCommentId() ?? s.ToDisplayString());
        static string Show(ISymbol s) => s is INamedTypeSymbol ? s.ToDisplayString() : s.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat);
        static string Kind(ISymbol s) => s is INamedTypeSymbol t ? t.TypeKind.ToString().ToLowerInvariant() : s.Kind.ToString().ToLowerInvariant();
        static string Where(Location l) { if (l == null || !l.IsInSource) return ""; var p = l.GetLineSpan(); return $"{p.Path}:{p.StartLinePosition.Line + 1}"; }

        static string UseKind(SyntaxNode node, ISymbol sym)
        {
            var n = node;
            while (n.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.MemberAccessExpressionSyntax ma && ma.Name == n || n.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.MemberBindingExpressionSyntax) n = n.Parent;
            if (sym is INamedTypeSymbol) return "type";
            if (sym is IMethodSymbol) return n.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax ? "call" : "ref";
            if (n.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.AssignmentExpressionSyntax asg && asg.Left == n) return asg.IsKind(SyntaxKind.SimpleAssignmentExpression) ? "write" : "read+write";
            if (n.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.PostfixUnaryExpressionSyntax || n.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.PrefixUnaryExpressionSyntax pu && (pu.IsKind(SyntaxKind.PreIncrementExpression) || pu.IsKind(SyntaxKind.PreDecrementExpression))) return "read+write";
            if (n.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.ArgumentSyntax arg && !arg.RefKindKeyword.IsKind(SyntaxKind.None)) return "ref/out";
            return "read";
        }
    }
}
