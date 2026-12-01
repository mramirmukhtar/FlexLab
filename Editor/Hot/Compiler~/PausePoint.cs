// Pause-point probe writer (Roslyn shipped with Unity). Unity doesn't compile this file (folder with "~"):
// FlexLab compiles it itself the first time `pausepoint` is used and caches it in Library/FlexLabLive.
//
// It takes a script's text and a line, finds the statement there (or the next one), and returns the same text with one probe
// put before that statement on the same line (so every line number stays as it was):
//   if (PausePoints.Armed[slot]) { try { if (condition) PausePoints.Hit(slot, new object[] { local1, local2, this, watch1 }); } catch … }
// The values are the locals and parameters in scope there that are surely assigned (Roslyn's data flow), `this` when there is one,
// and the watch expressions. The text is never written to disk: FlexLab hot-applies it in memory.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace FlexLab.Live.PausePointWriter
{
    public static class Writer
    {
        const string Api = "global::FlexLab.Live.PausePoints.";
        static readonly Dictionary<string, MetadataReference> cache = new Dictionary<string, MetadataReference>();

        static MetadataReference Ref(string path)
        {
            MetadataReference r;
            if (!cache.TryGetValue(path, out r)) cache[path] = r = MetadataReference.CreateFromFile(path);
            return r;
        }

        static bool IsProbe(SyntaxNode n) => n is IfStatementSyntax i && i.Condition.ToString().StartsWith(Api + "Armed[");

        static bool InBody(StatementSyntax s) => s.Ancestors().Any(a => a is BaseMethodDeclarationSyntax || a is AccessorDeclarationSyntax
            || a is LocalFunctionStatementSyntax || a is AnonymousFunctionExpressionSyntax);

        static string Name(string n) => SyntaxFacts.GetKeywordKind(n) != SyntaxKind.None ? "@" + n : n;

        static IMethodSymbol Member(ISymbol s)
        {
            for (; s != null; s = s.ContainingSymbol)
                if (s is IMethodSymbol m && m.MethodKind != MethodKind.AnonymousFunction && m.MethodKind != MethodKind.LocalFunction) return m;
            return null;
        }

        static bool HasThis(ISymbol s)
        {
            for (; s != null; s = s.ContainingSymbol)
            {
                if (s is IMethodSymbol m)
                {
                    if (m.IsStatic) return false;
                    if (m.MethodKind == MethodKind.AnonymousFunction || m.MethodKind == MethodKind.LocalFunction) continue;
                    return m.ContainingType != null && !m.ContainingType.IsRefLikeType;
                }
                if (s is INamedTypeSymbol) return false;
            }
            return false;
        }

        static bool Boxable(ITypeSymbol t) => t != null && !t.IsRefLikeType && t.TypeKind != TypeKind.Pointer && t.TypeKind != TypeKind.FunctionPointer
            && t.SpecialType != SpecialType.System_Void;

        /// Put a probe before the statement at `line` (1-based). null — done; otherwise why not.
        /// names/kinds: what each value of the probe's array is (kind: param, local, this, watch).
        /// info: [0] the line of the statement used, [1] that statement (its first line), [2] Type.Member, then notes.
        public static string Insert(string path, string source, int line, string condition, string[] watch, int slot,
            string[] refPaths, string[] defines, out string probed, out string[] names, out string[] kinds, out string[] info)
        {
            probed = null; names = new string[0]; kinds = new string[0]; info = new string[0];
            var parse = new CSharpParseOptions(LanguageVersion.Preview, DocumentationMode.None, SourceCodeKind.Regular, defines);
            var tree = CSharpSyntaxTree.ParseText(source, parse, path, Encoding.UTF8);
            var text = tree.GetText();
            if (line < 1 || line > text.Lines.Count) return $"{path} has {text.Lines.Count} lines — line {line} is outside it";
            int lineStart = text.Lines[line - 1].Start;
            var stmt = tree.GetRoot().DescendantNodes().OfType<StatementSyntax>()
                .Where(s => !(s is BlockSyntax) && s.SpanStart >= lineStart && InBody(s) && !s.AncestorsAndSelf().Any(IsProbe))
                .OrderBy(s => s.SpanStart).ThenByDescending(s => s.Span.Length).FirstOrDefault();
            if (stmt == null) return $"no statement in a method body at or after line {line} of {path}";
            int used = text.Lines.GetLineFromPosition(stmt.SpanStart).LineNumber + 1;
            var notes = new List<string>();
            var asked = text.Lines[line - 1].ToString().Trim();
            if (used != line)
                notes.Add($"line {line} has no statement of its own ({(asked.Length == 0 ? "empty" : "`" + Cut(asked) + "`")}) — the probe is before the next statement, line {used}");

            var comp = CSharpCompilation.Create("FlexLabPausePoint", new[] { tree }, refPaths.Distinct().Select(Ref),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
            var model = comp.GetSemanticModel(tree);
            var assigned = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            bool flow = false;
            try { var df = model.AnalyzeDataFlow(stmt); if (df != null && df.Succeeded) { flow = true; foreach (var s in df.DefinitelyAssignedOnEntry) assigned.Add(s); } } catch { }

            var items = new List<(string name, string kind, string expr)>();
            var notYet = new List<string>();
            var symbols = model.LookupSymbols(stmt.SpanStart).Where(s => s is ILocalSymbol || s is IParameterSymbol)
                .Select(s => (s, at: s.DeclaringSyntaxReferences.FirstOrDefault()?.Span.Start ?? -1)).Where(x => x.at >= 0 && x.at < stmt.SpanStart)
                .OrderBy(x => x.s is IParameterSymbol ? 0 : 1).ThenBy(x => x.at).Select(x => x.s).ToList();
            foreach (var s in symbols)
            {
                if (s is ILocalSymbol l)
                {
                    if (!Boxable(l.Type)) continue;
                    if (!l.IsConst && flow && !assigned.Contains(l)) { notYet.Add(l.Name); continue; }
                    items.Add((l.Name, "local", "(object)" + Name(l.Name)));
                }
                else if (s is IParameterSymbol p)
                {
                    if (!Boxable(p.Type) || p.IsThis) continue;
                    if (p.RefKind == RefKind.Out && (!flow || !assigned.Contains(p))) { notYet.Add(p.Name); continue; }
                    items.Add((p.Name, "param", "(object)" + Name(p.Name)));
                }
            }
            if (notYet.Count > 0) notes.Add("not assigned yet at this point (left out): " + string.Join(", ", notYet));
            var enclosing = model.GetEnclosingSymbol(stmt.SpanStart);
            if (HasThis(enclosing)) items.Add(("this", "this", "(object)this"));
            foreach (var w in (watch ?? new string[0]).Where(w => !string.IsNullOrWhiteSpace(w))) items.Add((w.Trim(), "watch", "(object)(" + w.Trim() + ")"));
            var member = Member(enclosing);
            var where = member == null ? "?" : member.ContainingType.Name + "." + (member.MethodKind == MethodKind.Constructor ? member.ContainingType.Name : member.Name);
            bool embedded = !(stmt.Parent is BlockSyntax || stmt.Parent is SwitchSectionSyntax);
            var cond = string.IsNullOrWhiteSpace(condition) ? "true" : condition.Trim();
            foreach (var (what, expr) in new[] { ("condition", cond) }.Concat(items.Where(x => x.kind == "watch").Select(x => ("watch", x.name))))
            {
                var e = SyntaxFactory.ParseExpression(expr, 0, parse, true);
                var bad = e.GetDiagnostics().FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error);   // the whole text must be one expression
                if (bad != null) return $"{what} `{expr}` isn't a C# expression: {bad.Id} {bad.GetMessage()}";
            }

            for (int tries = 0; tries < 12; tries++)
            {
                // the probe text, and where each value and the condition sit in it
                var sb = new StringBuilder();
                sb.Append("if (" + Api + "Armed[" + slot + "]) { try { if (");
                var condAt = sb.Length; sb.Append(cond); var condEnd = sb.Length;
                sb.Append(") " + Api + "Hit(" + slot + ", new object[] { ");
                var spans = new List<(int from, int to)>();
                for (int i = 0; i < items.Count; i++) { if (i > 0) sb.Append(", "); var a = sb.Length; sb.Append(items[i].expr); spans.Add((a, sb.Length)); }
                sb.Append(" }); } catch (global::System.Exception __flexlabProbeError) { " + Api + "Failed(" + slot + ", __flexlabProbeError); } } ");
                var probe = sb.ToString();
                var at = stmt.SpanStart + (embedded ? 2 : 0);
                var result = embedded ? source.Insert(stmt.Span.End, " }").Insert(stmt.SpanStart, "{ " + probe) : source.Insert(stmt.SpanStart, probe);
                var tree2 = CSharpSyntaxTree.ParseText(result, parse, path, Encoding.UTF8);
                var model2 = comp.ReplaceSyntaxTree(tree, tree2).GetSemanticModel(tree2);
                var errors = model2.GetDiagnostics(new Microsoft.CodeAnalysis.Text.TextSpan(at, probe.Length)).Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
                errors.AddRange(tree2.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error && d.Location.SourceSpan.Start >= at && d.Location.SourceSpan.Start < at + probe.Length));
                if (errors.Count == 0)
                {
                    probed = result;
                    names = items.Select(x => x.name).ToArray();
                    kinds = items.Select(x => x.kind).ToArray();
                    info = new[] { used.ToString(), Cut(text.Lines[used - 1].ToString().Trim()), where }.Concat(notes).ToArray();
                    return null;
                }
                var e = errors[0];
                int pos = e.Location.SourceSpan.Start - at;
                if (pos >= condAt && pos < condEnd) return $"condition `{cond}` doesn't compile at line {used} ({where}): {e.Id} {e.GetMessage()}";
                int k = spans.FindIndex(s => pos >= s.from && pos < s.to);
                if (k < 0) return $"the probe doesn't compile at line {used} ({where}): {e.Id} {e.GetMessage()}";
                if (items[k].kind == "watch") return $"watch `{items[k].name}` doesn't compile at line {used} ({where}): {e.Id} {e.GetMessage()}";
                notes.Add($"{items[k].name} can't be read there ({e.Id}) — left out");
                items.RemoveAt(k);
            }
            return "the probe kept failing to compile at line " + used;
        }

        static string Cut(string s) => s.Length > 120 ? s.Substring(0, 117) + "…" : s;
    }
}
