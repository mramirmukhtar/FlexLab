// Hot-edit compiler (Roslyn shipped with Unity). Unity doesn't compile this file (folder with "~"):
// FlexLab compiles it itself on the first Play and caches it in Library/FlexLabLive.
//
// What it does with changed files:
//  • a class already in the game (Gun) is compiled under a new name (Gun__hot3) with the same field layout —
//    old fields in the old order, removed ones stay as placeholders; the old class's methods are then redirected to the new ones;
//  • new fields and auto-properties → properties with side storage (HotFields), the object in memory doesn't change;
//  • static fields → references to the old class's fields (shared with old code);
//  • `this` as a value → (Gun)(object)this — the object in the game is still of the old type;
//  • access from another file to a new member (gun.Overheat()) → HotFields.As<Gun__hot3>(gun).Overheat();
//  • new classes and components are compiled as they are.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace FlexLab.Live.HotCompiler
{
    public static class Compiler
    {
        const string HF = "global::FlexLab.Live.Hot.HotFields";
        static readonly CSharpParseOptions Opts = new CSharpParseOptions(LanguageVersion.Preview); // our code uses the same language version as the project
        static readonly SyntaxAnnotation Gen = new SyntaxAnnotation("flexlab-hot"); // our own members (references to old fields) — don't rewrite
        static readonly Dictionary<string, MetadataReference> cache = new Dictionary<string, MetadataReference>();

        static MetadataReference Ref(string path)
        {
            MetadataReference r;
            if (!cache.TryGetValue(path, out r)) cache[path] = r = MetadataReference.CreateFromFile(path);
            return r;
        }

        /// Compile the files. null — success (assembly in outDll/outPdb), otherwise errors in Unity console format.
        /// map: "old type|new type" for swapping; notes: what only works after Play.
        public static string Compile(string asmName, string[] paths, string[] sources, string[] refPaths, string[] defines,
            string suffix, string outDll, string outPdb, string[] known, out string[] map, out string[] notes)
        {
            var mapL = new List<string>();
            var noteL = new List<string>();
            map = new string[0]; notes = new string[0];
            var parse = new CSharpParseOptions(LanguageVersion.Preview, DocumentationMode.None, SourceCodeKind.Regular, defines);
            var refs = refPaths.Distinct().Select(Ref).ToList();
            var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Debug,
                allowUnsafe: true, concurrentBuild: true).WithMetadataImportOptions(MetadataImportOptions.All);
            options = IgnoreAccessibility(options);

            var probe = CSharpCompilation.Create(asmName, new SyntaxTree[0], refs, options);
            var asms = refs.Select(r => probe.GetAssemblyOrModuleSymbol(r) as IAssemblySymbol).Where(a => a != null).ToList();
            Func<string, INamedTypeSymbol> find = name =>
            {
                foreach (var a in asms) { var t = a.GetTypeByMetadataName(name); if (t != null) return t; }
                return null;
            };

            var trees = new List<SyntaxTree>();
            var hotOf = new Dictionary<string, string>(); // old type (metadata) → new (C#)
            // Classes swapped by earlier edits (their files aren't compiled now): references to them go to their latest version.
            foreach (var k in (known ?? new string[0]).Where(x => !x.StartsWith("hook|") && !x.StartsWith("nobase|") && !x.StartsWith("iface|") && !x.StartsWith("net|")))
            {
                var i = k.IndexOf('|');
                hotOf[k.Substring(0, i)] = "global::" + System.Text.RegularExpressions.Regex.Replace(k.Substring(i + 1), @"`\d+", "").Replace('+', '.');
            }
            var origAsms = new HashSet<string>();
            var parsed = new List<SyntaxTree>();
            var orders = new List<int>();
            var dispatchers = new Dictionary<string, string>();
            for (int i = 0; i < sources.Length; i++) parsed.Add(CSharpSyntaxTree.ParseText(sources[i], parse, paths[i], Encoding.UTF8));
            // a check's own source: what its waits read is reported when they fail, and each yield marks its line
            bool noProbe = (known ?? new string[0]).Contains("noprobe|1");
            for (int i = 0; i < parsed.Count; i++)
                if (!noProbe && Path.GetFileName(paths[i]) == "run.cs") parsed[i] = parsed[i].WithRootAndOptions(new CheckProbe().Visit(parsed[i].GetRoot()), parse);
            // partial class from several files: all parts compile together, fields go in the first part.
            var parts = new Dictionary<string, List<TypeDeclarationSyntax>>();
            foreach (var t in parsed) Walk(t.GetRoot(), "", parts);
            // Field types in the new code (for "field type changed"): binding of the source as is.
            var declared = new Dictionary<SyntaxNode, string>();
            var pre = CSharpCompilation.Create(asmName, parsed, refs, options);
            {
                var fmt = SymbolDisplayFormat.FullyQualifiedFormat.RemoveMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.UseSpecialTypes);
                foreach (var t in parsed)
                {
                    var model = pre.GetSemanticModel(t);
                    foreach (var ts in t.GetRoot().DescendantNodes().Where(n => n is FieldDeclarationSyntax || n is EventFieldDeclarationSyntax || n is PropertyDeclarationSyntax))
                    {
                        var type = ts is FieldDeclarationSyntax f ? f.Declaration.Type : ts is EventFieldDeclarationSyntax e ? e.Declaration.Type : ((PropertyDeclarationSyntax)ts).Type;
                        var sym = model.GetTypeInfo(type).Type;
                        if (sym != null && !(sym is IErrorTypeSymbol)) declared[ts] = TypeKey(sym, fmt);
                    }
                }
            }
            // New overrides of non-empty methods: the base class is compiled too (from source) — with a check at the start of the method.
            var hooks = new Dictionary<string, List<(string mn, string key, int argc)>>();
            var activeHooks = new HashSet<string>();
            foreach (var k in (known ?? new string[0]).Where(x => x.StartsWith("hook|")))
            {
                var q = k.Split('|'); // hook|base|method|key|parameter count
                if (!hooks.TryGetValue(q[1], out var hl)) hooks[q[1]] = hl = new List<(string, string, int)>();
                hl.Add((q[2], q[3], int.Parse(q[4]))); activeHooks.Add(q[3]);
            }
            var ifaces = new HashSet<string>((known ?? new string[0]).Where(x => x.StartsWith("iface|")).Select(x => x.Substring(6)));
            var needBase = new HashSet<string>();
            foreach (var t in parsed) Rewriter.CollectBaseHooks(t.GetRoot(), "", find, hooks, needBase, activeHooks);
            var declaredHere = new HashSet<string>();
            foreach (var t in parsed) Rewriter.DeclaredTypes(t.GetRoot(), "", declaredHere);
            var noBase = new HashSet<string>((known ?? new string[0]).Where(x => x.StartsWith("nobase|")).Select(x => x.Substring(7)));
            foreach (var nb in noBase) hooks.Remove(nb);
            var missing = needBase.Where(b => !declaredHere.Contains(b) && !noBase.Contains(b)).ToList();
            if (missing.Count > 0) return "NEEDBASE|" + string.Join(",", missing);

            for (int i = 0; i < sources.Length; i++)
            {
                var tree = parsed[i];
                var rw = new Rewriter(find, suffix, mapL, noteL, hotOf, origAsms, Path.GetFileName(paths[i]), parts, declared) { Hooks = hooks, NoBase = noBase, NetBridge = (known ?? new string[0]).Contains("net|1"), Pre = pre, Ifaces = ifaces };
                var root = (CompilationUnitSyntax)rw.Visit(tree.GetRoot());
                if (rw.Aliases.Count > 0)
                    root = root.AddUsings(rw.Aliases.Select(a => SyntaxFactory.ParseCompilationUnit("using " + a.Key + " = " + a.Value + ";", options: Opts).Usings[0]).ToArray());
                trees.Add(tree.WithRootAndOptions(root, parse));
                orders.Add(rw.Order);
                foreach (var d in rw.Dispatchers) dispatchers[d.Key] = d.Value;
                foreach (var d in rw.Adapters) dispatchers[d.Key] = d.Value;
            }
            // partial classes: files in the order of their fields in the old layout.
            trees = trees.Select((t, i) => (t, i)).OrderBy(x => orders[x.i]).ThenBy(x => x.i).Select(x => x.t).ToList();
            if (dispatchers.Count > 0) trees.Add(CSharpSyntaxTree.ParseText(string.Join("\n", dispatchers.Values), parse, "FlexLabHotDispatch.cs", Encoding.UTF8));
            // Safety net: a time check in loops, a depth counter in recursive methods (a frozen Unity is worse than an error).
            for (int ti = 0; ti < trees.Count; ti++)
                trees[ti] = trees[ti].WithRootAndOptions(new LoopGuard().Visit(trees[ti].GetRoot()), parse);
            // the game's code applied in Play counts its method calls while a check runs ("OnTriggerEnter ×0 never ran")
            for (int ti = 0; ti < trees.Count; ti++)
                if ((trees[ti].FilePath ?? "").Replace('\\', '/') is string fp && (fp.StartsWith("Assets/") || fp.Contains("/Assets/")))
                    trees[ti] = trees[ti].WithRootAndOptions(new CallCount().Visit(trees[ti].GetRoot()), parse);
            var attrs = new StringBuilder();
            foreach (var a in origAsms) attrs.Append("[assembly: System.Runtime.CompilerServices.IgnoresAccessChecksTo(\"" + a + "\")]\n");
            attrs.Append("namespace System.Runtime.CompilerServices { [System.AttributeUsage(System.AttributeTargets.Assembly, AllowMultiple = true)] " +
                "internal sealed class IgnoresAccessChecksToAttribute : System.Attribute { public IgnoresAccessChecksToAttribute(string a) { } } }\n");
            trees.Add(CSharpSyntaxTree.ParseText(attrs.ToString(), parse, "FlexLabHotAttributes.cs", Encoding.UTF8));

            // Accesses to members of changed classes (gun.Damage(), Gun.Instance, gun.Overheat() — a new one) go straight to the new
            // version: HotFields.As<Gun__hot>(gun).Damage(). That way new code doesn't depend on the JIT inlining old methods.
            // Virtual members are left alone — their calls go through the old object's table and land in the swapped method.
            // Virtual members of a swapped class used on `this` (Reach => GrabDistance + 0.4f) are called through the OLD class:
            // ((Carryable)(object)this).GrabDistance. A call through the new class takes the slot number from the new class's method
            // table, but the object's table is the old class's — and a generator can add virtual methods to the old class (FishNet:
            // Awake_UserLogic_… for a virtual Awake), which moves its slots: the call would land in a neighbouring method (garbage, NaN,
            // endless recursion — a crashed Unity).
            var origOfHot = new Dictionary<string, string>();
            foreach (var kv in hotOf.Where(kv => !kv.Key.Contains("`"))) origOfHot[kv.Value] = "global::" + kv.Key.Replace('+', '.');
            CSharpCompilation comp = null;
            for (int round = 0; round < 10; round++)
            {
                comp = CSharpCompilation.Create(asmName, trees, refs, options);
                var allErr = comp.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
                // CS1929/CS1928: the new method isn't in the old class, and with using System.Linq the compiler picked an extension method
                // with the same name (Sum, Count, Max, Any…) — that's a "new member" too, route it to the new version.
                var errs = allErr.Where(d => d.Id == "CS1061" || d.Id == "CS0117" || d.Id == "CS1929" || d.Id == "CS1928").ToLookup(d => d.Location.SourceTree);
                var convErrs = allErr.Where(d => d.Id == "CS1503" || d.Id == "CS0266" || d.Id == "CS0029").ToLookup(d => d.Location.SourceTree);
                bool changed = false;
                for (int ti = 0; ti < trees.Count - 1; ti++)
                {
                    var tree = trees[ti];
                    var model = comp.GetSemanticModel(tree);
                    var root = tree.GetRoot();
                    var repl = new Dictionary<SyntaxNode, SyntaxNode>();
                    Action<ExpressionSyntax, bool> route = (expr, isStatic) =>
                    {
                        string hot;
                        if (isStatic)
                        {
                            var ts = model.GetSymbolInfo(expr).Symbol as INamedTypeSymbol;
                            if (ts != null && hotOf.TryGetValue(Meta(ts), out hot)) repl[expr] = SyntaxFactory.ParseExpression(WithArgs(hot, ts), options: Opts).WithTriviaFrom(expr);
                            return;
                        }
                        var t = model.GetTypeInfo(expr).Type as INamedTypeSymbol;
                        if (t != null && t.TypeKind == TypeKind.Class && hotOf.TryGetValue(Meta(t), out hot))
                            repl[expr] = SyntaxFactory.ParseExpression(HF + ".As<" + WithArgs(hot, t) + ">(" + expr + ")", options: Opts).WithTriviaFrom(expr);
                    };
                    foreach (var ma in root.DescendantNodes().OfType<MemberAccessExpressionSyntax>())
                    {
                        var sym = model.GetSymbolInfo(ma).Symbol;
                        if (sym == null || !Routable(sym) || ma.Ancestors().Any(x => x.HasAnnotation(Gen))) continue;
                        var ct = sym.ContainingType;
                        if (ct == null || !hotOf.ContainsKey(Meta(ct))) continue;
                        route(ma.Expression, sym.IsStatic);
                    }
                    foreach (var mb in root.DescendantNodes().OfType<MemberBindingExpressionSyntax>())
                    {
                        var sym = model.GetSymbolInfo(mb).Symbol;
                        var ca = mb.Ancestors().OfType<ConditionalAccessExpressionSyntax>().FirstOrDefault();
                        if (sym == null || ca == null || sym.IsStatic || !Routable(sym) || sym.ContainingType == null || !hotOf.ContainsKey(Meta(sym.ContainingType))) continue;
                        route(ca.Expression, false);
                    }
                    foreach (var sn in root.DescendantNodes().OfType<SimpleNameSyntax>())
                    {
                        ExpressionSyntax at = sn;
                        if (sn.Parent is MemberAccessExpressionSyntax pa && pa.Name == sn) { if (!(pa.Expression is ThisExpressionSyntax)) continue; at = pa; }
                        else if (sn.Parent is QualifiedNameSyntax || sn.Parent is MemberBindingExpressionSyntax || sn.Parent is AliasQualifiedNameSyntax) continue;
                        if (sn.Parent is AssignmentExpressionSyntax asg && asg.Left == sn && asg.Parent is InitializerExpressionSyntax) continue;   // new X { Prop = 1 }
                        if (sn.Ancestors().Any(x => x.HasAnnotation(Gen)) || sn.Ancestors().OfType<InvocationExpressionSyntax>().Any(i => i.Expression is IdentifierNameSyntax n && n.Identifier.Text == "nameof")) continue;
                        var si = model.GetSymbolInfo(sn);
                        var sym = si.Symbol ?? si.CandidateSymbols.FirstOrDefault();
                        if (sym == null || sym.IsStatic || sym.IsOverride || !(sym.IsVirtual || sym.IsAbstract)) continue;
                        if (!(sym is IMethodSymbol || sym is IPropertySymbol || sym is IEventSymbol) || sym.ContainingType == null) continue;
                        if (!origOfHot.TryGetValue(sym.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), out var origCs)) continue;
                        repl[at] = SyntaxFactory.ParseExpression("((" + origCs + ")(object)this)." + sn.WithoutTrivia(), options: Opts).WithTriviaFrom(at);
                    }
                    // A new member of an old class (not in the game yet): also to the new version.
                    foreach (var d in errs[tree])
                    {
                        var node = root.FindNode(d.Location.SourceSpan, getInnermostNodeForTie: true);
                        var ma = node.AncestorsAndSelf().Concat(node.DescendantNodes()).OfType<MemberAccessExpressionSyntax>()
                            .FirstOrDefault(m => m.Name.Span.Contains(d.Location.SourceSpan) || d.Location.SourceSpan.Contains(m.Name.Span)
                                              || ((d.Id == "CS1929" || d.Id == "CS1928") && m.Expression.Span.Contains(d.Location.SourceSpan)));
                        if (ma != null)
                        {
                            var ts = model.GetSymbolInfo(ma.Expression).Symbol as INamedTypeSymbol;
                            route(ma.Expression, ts != null);
                            continue;
                        }
                        var ca = node.AncestorsAndSelf().OfType<MemberBindingExpressionSyntax>().FirstOrDefault()?.Ancestors().OfType<ConditionalAccessExpressionSyntax>().FirstOrDefault();
                        if (ca != null) route(ca.Expression, false);
                    }
                    // New interfaces on old classes: is / as / cast / GetComponent<I> — through adapters.
                    if (ifaces.Count > 0)
                    {
                        Func<TypeSyntax, string> iface = ts =>
                        {
                            var it = model.GetTypeInfo(ts).Type as INamedTypeSymbol;
                            return it != null && it.TypeKind == TypeKind.Interface && ifaces.Contains(Meta(it)) ? it.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) : null;
                        };
                        foreach (var n in root.DescendantNodes())
                        {
                            string I;
                            if (n is BinaryExpressionSyntax be && (be.IsKind(SyntaxKind.IsExpression) || be.IsKind(SyntaxKind.AsExpression)) && be.Right is TypeSyntax rt && (I = iface(rt)) != null)
                                repl[be] = SyntaxFactory.ParseExpression(HF + (be.IsKind(SyntaxKind.IsExpression) ? ".Is<" : ".AsIface<") + I + ">(" + be.Left + ")", options: Opts).WithTriviaFrom(be);
                            else if (n is IsPatternExpressionSyntax ip && ip.Pattern is DeclarationPatternSyntax dp && dp.Designation is SingleVariableDesignationSyntax sv && (I = iface(dp.Type)) != null)
                                repl[ip] = SyntaxFactory.ParseExpression(HF + ".TryCast<" + I + ">(" + ip.Expression + ", out var " + sv.Identifier.Text + ")", options: Opts).WithTriviaFrom(ip);
                            else if (n is CastExpressionSyntax ce && (I = iface(ce.Type)) != null)
                                repl[ce] = SyntaxFactory.ParseExpression("(" + HF + ".CastTo<" + I + ">(" + ce.Expression + "))", options: Opts).WithTriviaFrom(ce);
                            else if (n is InvocationExpressionSyntax iv)
                            {
                                var gn = iv.Expression as GenericNameSyntax ?? (iv.Expression as MemberAccessExpressionSyntax)?.Name as GenericNameSyntax;
                                if (gn == null || gn.TypeArgumentList.Arguments.Count != 1 || (I = iface(gn.TypeArgumentList.Arguments[0])) == null) continue;
                                var nm = gn.Identifier.Text;
                                if (nm != "GetComponent" && nm != "TryGetComponent" && nm != "GetComponents" && nm != "GetComponentInChildren" && nm != "GetComponentsInChildren"
                                    && nm != "GetComponentInParent" && nm != "GetComponentsInParent") continue;
                                var recv = iv.Expression is MemberAccessExpressionSyntax mae ? mae.Expression.ToString() : "this";
                                if (recv.Contains("FlexLab.Live.Hot.HotFields")) continue; // already rewritten
                                var rest = string.Concat(iv.ArgumentList.Arguments.Select(a => ", " + a));
                                repl[iv] = SyntaxFactory.ParseExpression(HF + "." + nm + "<" + I + ">(" + recv + rest + ")", options: Opts).WithTriviaFrom(iv);
                            }
                        }
                        // An old object where a new interface is expected (targets.Add(this), IHittable h = enemy): through an adapter.
                        foreach (var d in convErrs[tree])
                        {
                            var node = root.FindNode(d.Location.SourceSpan, getInnermostNodeForTie: true);
                            var ex = node as ExpressionSyntax ?? (node as ArgumentSyntax)?.Expression ?? node.AncestorsAndSelf().OfType<ExpressionSyntax>().FirstOrDefault();
                            if (ex == null) continue;
                            var tinfo = model.GetTypeInfo(ex);
                            var target = tinfo.ConvertedType as INamedTypeSymbol;
                            if (target == null || target.TypeKind != TypeKind.Interface || !ifaces.Contains(Meta(target)) || SymbolEqualityComparer.Default.Equals(tinfo.Type, target)) continue;
                            repl[ex] = SyntaxFactory.ParseExpression("(" + HF + ".CastTo<" + target.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + ">(" + ex + "))", options: Opts).WithTriviaFrom(ex);
                        }
                    }
                    // Outer nodes first: nested ones on the next pass.
                    var outer = repl.Keys.Where(k => !repl.Keys.Any(o => o != k && o.Span.Contains(k.Span))).ToList();
                    if (outer.Count == 0) continue;
                    trees[ti] = tree.WithRootAndOptions(root.ReplaceNodes(outer, (o, _) => repl[o]), parse);
                    changed = true;
                }
                if (!changed) break;
            }

            using (var pe = new FileStream(outDll, FileMode.Create))
            using (var pdb = new FileStream(outPdb, FileMode.Create))
            {
                var res = comp.Emit(pe, pdb, options: new Microsoft.CodeAnalysis.Emit.EmitOptions(debugInformationFormat: Microsoft.CodeAnalysis.Emit.DebugInformationFormat.PortablePdb));
                if (!res.Success)
                {
                    var sb = new StringBuilder();
                    foreach (var d in res.Diagnostics.Where(x => x.Severity == DiagnosticSeverity.Error).Take(20))
                    {
                        var p = d.Location.GetMappedLineSpan();   // a check (run.cs) counts its own lines, not the wrapper around them
                        sb.AppendLine(p.Path + "(" + (p.StartLinePosition.Line + 1) + "," + (p.StartLinePosition.Character + 1) + "): error " + d.Id + ": " + d.GetMessage());
                    }
                    return sb.ToString();
                }
            }
            map = mapL.ToArray(); notes = noteL.ToArray();
            return null;
        }

        static void Walk(SyntaxNode n, string ns, Dictionary<string, List<TypeDeclarationSyntax>> parts)
        {
            foreach (var c in n.ChildNodes())
            {
                if (c is NamespaceDeclarationSyntax nd) Walk(nd, (ns.Length == 0 ? "" : ns + ".") + nd.Name.ToString().Replace(" ", ""), parts);
                else if ((c is ClassDeclarationSyntax || c is StructDeclarationSyntax) && ((TypeDeclarationSyntax)c).Modifiers.Any(SyntaxKind.PartialKeyword))
                {
                    var td = (TypeDeclarationSyntax)c;
                    var key = (ns.Length == 0 ? "" : ns + ".") + td.Identifier.Text + (td.TypeParameterList == null ? "" : "`" + td.TypeParameterList.Parameters.Count);
                    List<TypeDeclarationSyntax> l;
                    if (!parts.TryGetValue(key, out l)) parts[key] = l = new List<TypeDeclarationSyntax>();
                    l.Add(td);
                }
            }
        }

        static readonly HashSet<string> Kept = new HashSet<string> { "ReplicateAttribute", "ReconcileAttribute" };

        /// Type name written the same way Rewriter.Cs writes a type from the running game: no tuple element names, int? and (a, b).
        static string TypeKey(ITypeSymbol t, SymbolDisplayFormat fmt)
        {
            if (t is IArrayTypeSymbol a) return TypeKey(a.ElementType, fmt) + "[" + new string(',', a.Rank - 1) + "]";
            if (t is INamedTypeSymbol n && n.IsGenericType)
            {
                if (n.IsTupleType) return "(" + string.Join(", ", n.TupleElements.Select(e => TypeKey(e.Type, fmt))) + ")";
                var args = n.TypeArguments.Select(x => TypeKey(x, fmt)).ToList();
                if (n.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T) return args[0] + "?";
                return n.OriginalDefinition.ToDisplayString(fmt.WithGenericsOptions(SymbolDisplayGenericsOptions.None)) + "<" + string.Join(", ", args) + ">";
            }
            return t.ToDisplayString(fmt);
        }

        /// New version of a generic class with the arguments in place: Pool<Bullet> → Pool__hot3<Bullet>.
        static string WithArgs(string hot, INamedTypeSymbol t) =>
            t.IsGenericType && !hot.Contains("<") ? hot + "<" + string.Join(", ", t.TypeArguments.Select(a => a.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))) + ">" : hot;

        static bool Routable(ISymbol s)
        {
            if (s.IsVirtual || s.IsAbstract || s.IsOverride) return false;
            if (s.GetAttributes().Any(a => a.AttributeClass != null && Kept.Contains(a.AttributeClass.Name))) return false;
            if (s is IMethodSymbol m) return m.MethodKind == MethodKind.Ordinary;
            if (s is IFieldSymbol f) return !f.IsConst;
            return s is IPropertySymbol || s is IEventSymbol;
        }

        /// Reference assembly of the game built from its sources (metadata only) with InternalsVisibleTo for the hot assemblies FlexLabHot1…N:
        /// so new code can use the game's internal classes (class SaveData without public). Sources are as of the last Unity compile.
        public static string BuildRef(string asmName, string[] paths, string[] sources, string[] refPaths, string[] defines, bool allowUnsafe, int hotNames, string outDll)
        {
            var parse = new CSharpParseOptions(LanguageVersion.Preview, DocumentationMode.None, SourceCodeKind.Regular, defines);
            var trees = new List<SyntaxTree>();
            for (int i = 0; i < sources.Length; i++) trees.Add(CSharpSyntaxTree.ParseText(sources[i], parse, paths[i], Encoding.UTF8));
            var ivt = new StringBuilder();
            for (int i = 1; i <= hotNames; i++) ivt.Append("[assembly: System.Runtime.CompilerServices.InternalsVisibleTo(\"FlexLabHot" + i + "\")]\n");
            trees.Add(CSharpSyntaxTree.ParseText(ivt.ToString(), parse, "FlexLabRefIvt.cs", Encoding.UTF8));
            var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: allowUnsafe, concurrentBuild: true);
            var comp = CSharpCompilation.Create(asmName, trees, refPaths.Distinct().Select(Ref), options);
            using (var pe = new FileStream(outDll, FileMode.Create))
            {
                var res = comp.Emit(pe, options: new Microsoft.CodeAnalysis.Emit.EmitOptions(metadataOnly: true));
                if (res.Success) return null;
                return string.Join("\n", res.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Take(10).Select(d => d.ToString()));
            }
        }

        static string Meta(INamedTypeSymbol t)
        {
            t = t.OriginalDefinition;
            var name = t.MetadataName;
            for (var c = t.ContainingType; c != null; c = c.ContainingType) name = c.MetadataName + "+" + name;
            var ns = t.ContainingNamespace;
            return ns == null || ns.IsGlobalNamespace ? name : ns.ToDisplayString() + "." + name;
        }

        static CSharpCompilationOptions IgnoreAccessibility(CSharpCompilationOptions o)
        {
            var flags = typeof(CSharpCompilation).Assembly.GetType("Microsoft.CodeAnalysis.CSharp.BinderFlags");
            var with = typeof(CSharpCompilationOptions).GetMethod("WithTopLevelBinderFlags", BindingFlags.NonPublic | BindingFlags.Instance);
            if (flags == null || with == null) return o;
            return (CSharpCompilationOptions)with.Invoke(o, new[] { Enum.Parse(flags, "IgnoreAccessibility") });
        }

        class Rewriter : CSharpSyntaxRewriter
        {
            readonly Func<string, INamedTypeSymbol> find;
            readonly string suffix, file;
            readonly List<string> map, notes;
            readonly Dictionary<string, string> hotOf;
            readonly HashSet<string> origAsms;
            readonly Dictionary<string, List<TypeDeclarationSyntax>> parts;
            public readonly Dictionary<string, string> Aliases = new Dictionary<string, string>();
            /// A file's order in the compile: index of the partial class's first field in it (so the layout matches the old one).
            public int Order = int.MaxValue;
            readonly Stack<string> ns = new Stack<string>();

            readonly Dictionary<SyntaxNode, string> declared;
            public Rewriter(Func<string, INamedTypeSymbol> find, string suffix, List<string> map, List<string> notes, Dictionary<string, string> hotOf,
                HashSet<string> origAsms, string file, Dictionary<string, List<TypeDeclarationSyntax>> parts, Dictionary<SyntaxNode, string> declared)
            { this.find = find; this.suffix = suffix; this.map = map; this.notes = notes; this.hotOf = hotOf; this.origAsms = origAsms; this.file = file; this.parts = parts; this.declared = declared; }

            string Ns => string.Join(".", ns.Reverse());
            string Full(string name) => ns.Count == 0 ? name : Ns + "." + name;

            public override SyntaxNode VisitNamespaceDeclaration(NamespaceDeclarationSyntax node)
            {
                foreach (var part in node.Name.ToString().Split('.')) ns.Push(part.Trim());
                var r = base.VisitNamespaceDeclaration(node);
                foreach (var _ in node.Name.ToString().Split('.')) ns.Pop();
                return r;
            }

            // Top-level enums, interfaces and delegates that are already in the game stay as the old ones.
            public override SyntaxNode VisitEnumDeclaration(EnumDeclarationSyntax node) => find(Full(node.Identifier.Text)) != null ? null : node;
            public override SyntaxNode VisitDelegateDeclaration(DelegateDeclarationSyntax node) => find(Full(node.Identifier.Text + Arity(node.TypeParameterList))) != null ? null : node;
            public override SyntaxNode VisitInterfaceDeclaration(InterfaceDeclarationSyntax node) => find(Full(node.Identifier.Text + Arity(node.TypeParameterList))) != null ? null : node;
            public override SyntaxNode VisitClassDeclaration(ClassDeclarationSyntax node) => Type(node);
            public override SyntaxNode VisitStructDeclaration(StructDeclarationSyntax node) => Type(node);

            static string Arity(TypeParameterListSyntax p) => p == null ? "" : "`" + p.Parameters.Count;

            SyntaxNode Type(TypeDeclarationSyntax node)
            {
                var name = node.Identifier.Text;
                var key = Full(name + Arity(node.TypeParameterList));
                var orig = find(key);
                if (orig == null) return NetBridge && IsNetworkBehaviour(node) ? NewNetworkClass(node) : node; // new type — as is
                var hotName = name + suffix;
                var hotMeta = ns.Count == 0 ? hotName : Ns + "." + hotName;
                List<TypeDeclarationSyntax> ps;
                parts.TryGetValue(key, out ps);
                if (node.TypeParameterList != null)
                {
                    // Generic: shared machine code for different T takes the type description from the object itself — an old object under a new
                    // class version crashes Mono (verified). So it goes through a Play restart (the agent does it itself).
                    notes.Add("RESTART: " + name + ": generic class — edits apply after restarting Play");
                    return null;
                }
                return Hot(node, orig, hotName, "global::" + hotMeta, hotMeta, ps);
            }

            /// New version of a class: same field layout as the running one (orig), new methods.
            TypeDeclarationSyntax Hot(TypeDeclarationSyntax node, INamedTypeSymbol orig, string hotName, string hotCs, string hotMeta, List<TypeDeclarationSyntax> ps)
            {
                var name = node.Identifier.Text;
                var prevHot = CurrentHot; CurrentHot = hotCs;
                bool isStruct = node is StructDeclarationSyntax;
                var origFull = "global::" + orig.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).Replace("global::", "");
                if (node.TypeParameterList != null)
                    origFull = "global::" + orig.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat.WithGenericsOptions(SymbolDisplayGenericsOptions.None)).Replace("global::", "")
                               + "<" + string.Join(", ", node.TypeParameterList.Parameters.Select(p => p.Identifier.Text)) + ">";
                origAsms.Add(orig.ContainingAssembly.Name);
                var all = ps != null && ps.Count > 1 ? ps : new List<TypeDeclarationSyntax> { node };
                bool first = all[0] == node;

                // Layout comes from the running game (via reflection): Roslyn doesn't show hidden fields of events and auto-properties.
                var layout = Layout(orig);
                // A field changed type (int → float, List → array…): the old one stays as a placeholder, the new one acts as a new field (with its initial value).
                var retyped = new HashSet<string>();
                var runtimeType = layout.ToDictionary(f => f.Name, f => Cs(f.FieldType));
                foreach (var part in all)
                    foreach (var m in part.Members)
                    {
                        string dt;
                        if (!declared.TryGetValue(m, out dt)) continue;
                        IEnumerable<string> names =
                            m is FieldDeclarationSyntax f ? f.Declaration.Variables.Select(v => v.Identifier.Text) :
                            m is EventFieldDeclarationSyntax e ? e.Declaration.Variables.Select(v => v.Identifier.Text) :
                            m is PropertyDeclarationSyntax p && IsAuto(p) ? new[] { "<" + p.Identifier.Text + ">k__BackingField" } : new string[0];
                        var mods = m is BaseFieldDeclarationSyntax bf ? bf.Modifiers : ((BasePropertyDeclarationSyntax)m).Modifiers;
                        if (mods.Any(SyntaxKind.StaticKeyword)) continue;
                        foreach (var n in names)
                        {
                            string rt;
                            if (runtimeType.TryGetValue(n, out rt) && rt != dt) retyped.Add(n);
                        }
                    }
                var oldInst = new HashSet<string>(layout.Where(f => !f.IsStatic && !retyped.Contains(f.Name)).Select(f => f.Name));
                var oldStatic = new HashSet<string>(layout.Where(f => f.IsStatic).Select(f => f.Name));
                foreach (var r in retyped) notes.Add(file + ": '" + r.Replace("k__BackingField", "").Trim('<', '>') + "' in " + name + " changed type — value starts over (from code)");
                var pool = Pool(all, oldInst);
                // Private nested types get their own copy: a static field of such a type can't be made a reference to the old one.
                var privateNested = new HashSet<string>(node.Members.OfType<BaseTypeDeclarationSyntax>().Select(b => b.Identifier.Text)
                    .Where(n => orig.GetTypeMembers(n).Any(t => t.DeclaredAccessibility == Accessibility.Private || t.DeclaredAccessibility == Accessibility.Protected
                                                                 || t.DeclaredAccessibility == Accessibility.ProtectedAndInternal)));
                Func<TypeSyntax, bool> usesPrivate = ts => ts.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Any(id => privateNested.Contains(id.Identifier.Text));
                var others = new List<MemberDeclarationSyntax>();
                var added = new List<string>();

                foreach (var m in node.Members)
                {
                    if (m is FieldDeclarationSyntax fd)
                    {
                        if (fd.Modifiers.Any(SyntaxKind.ConstKeyword)) { others.Add(fd); continue; }
                        bool st = fd.Modifiers.Any(SyntaxKind.StaticKeyword);
                        var type = fd.Declaration.Type.ToString();
                        foreach (var v in fd.Declaration.Variables)
                        {
                            var n = v.Identifier.Text;
                            var init = v.Initializer?.Value.ToString();
                            if (!st && oldInst.Contains(n)) continue; // in the layout
                            if (st && oldStatic.Contains(n) && usesPrivate(fd.Declaration.Type))
                            {
                                others.Add(fd.WithDeclaration(fd.Declaration.WithVariables(SyntaxFactory.SingletonSeparatedList(v))));
                                map.Add("copy|" + Meta(orig) + "|" + n);
                            }
                            else if (st && oldStatic.Contains(n))
                                others.Add(Member(Access(fd.Modifiers) + " static ref " + (fd.Modifiers.Any(SyntaxKind.ReadOnlyKeyword) ? "readonly " : "") + type + " " + n + " => ref " + origFull + "." + n + ";"));
                            else
                            {
                                if (isStruct) { notes.Add("RESTART: " + name + ": new field in a struct — after restarting Play"); return null; }
                                var ftype = type;
                                // New SyncVar<T>: FishNet doesn't know it (no codegen) — our own SyncVar via the FlexLab bridge.
                                var sv = !st && NetBridge ? System.Text.RegularExpressions.Regex.Match(type, @"^(global::)?(FishNet\.Object\.Synchronizing\.)?SyncVar<(.+)>$") : null;
                                if (sv != null && sv.Success)
                                {
                                    var ia = v.Initializer?.Value is ObjectCreationExpressionSyntax oc ? oc.ArgumentList?.Arguments.ToString()
                                           : v.Initializer?.Value is ImplicitObjectCreationExpressionSyntax ioc ? ioc.ArgumentList.Arguments.ToString() : "";
                                    ftype = "global::FlexLab.Live.HotRuntime.HotSyncVar<" + sv.Groups[3].Value + ">";
                                    init = "new " + ftype + "(" + (ia ?? "") + ").Bind(this, \"" + n + "\")";
                                    notes.Add(file + ": new SyncVar '" + n + "' in " + name + " — networked right away (via FlexLab: the server sets it, everyone gets it, including late joiners)");
                                }
                                others.AddRange(NewStorage(fd.Modifiers, ftype, n, init, st, origFull));
                                added.Add(n);
                            }
                        }
                    }
                    else if (m is EventFieldDeclarationSyntax ef)
                    {
                        bool st = ef.Modifiers.Any(SyntaxKind.StaticKeyword);
                        foreach (var v in ef.Declaration.Variables)
                        {
                            var n = v.Identifier.Text;
                            if (!st && oldInst.Contains(n)) continue; // in the layout
                            if (st && oldStatic.Contains(n)) { others.Add(ef.WithDeclaration(ef.Declaration.WithVariables(SyntaxFactory.SingletonSeparatedList(v)))); map.Add("copy|" + Meta(orig) + "|" + n); }
                            else
                            {
                                if (isStruct) { notes.Add("RESTART: " + name + ": new event in a struct — after restarting Play"); return null; }
                                others.AddRange(NewStorage(ef.Modifiers, ef.Declaration.Type.ToString(), n, null, st, origFull));
                                added.Add(n);
                            }
                        }
                    }
                    else if (m is PropertyDeclarationSyntax p && IsAuto(p))
                    {
                        var n = p.Identifier.Text;
                        var bk = "<" + n + ">k__BackingField";
                        bool st = p.Modifiers.Any(SyntaxKind.StaticKeyword);
                        var type = p.Type.ToString();
                        var init = p.Initializer?.Value.ToString();
                        if (st && oldStatic.Contains(bk)) { others.Add(p); map.Add("copy|" + Meta(orig) + "|" + bk); }
                        else if (!st && oldInst.Contains(bk)) others.Add(Prop(p, "__bk_" + n, "__bk_" + n + " = value"));
                        else
                        {
                            if (isStruct) { notes.Add("RESTART: " + name + ": new property in a struct — after restarting Play"); return null; }
                            var r = "__nf_" + n;
                            others.AddRange(NewStorage(p.Modifiers, type, n, init, st, origFull, r));
                            others.Add(Prop(p, r, r + " = value"));
                            added.Add(n);
                        }
                    }
                    else if (m is MethodDeclarationSyntax md) Method(md, orig, origFull, others);
                    else if (m is ConstructorDeclarationSyntax c) others.Add(c.WithIdentifier(SyntaxFactory.Identifier(hotName)));
                    else if (m is DestructorDeclarationSyntax ds) others.Add(ds.WithIdentifier(SyntaxFactory.Identifier(hotName)));
                    else if (m is BaseTypeDeclarationSyntax || m is DelegateDeclarationSyntax)
                    {
                        var nn = m is BaseTypeDeclarationSyntax bt ? bt.Identifier.Text : ((DelegateDeclarationSyntax)m).Identifier.Text;
                        var tp = (m as TypeDeclarationSyntax)?.TypeParameterList ?? (m as DelegateDeclarationSyntax)?.TypeParameterList;
                        var old = orig.GetTypeMembers(nn, tp?.Parameters.Count ?? 0).FirstOrDefault();
                        // A nested type visible from outside (public/internal): stays the old one — other files pass it around; its methods
                        // are swapped through a new version under another name. Private: its own copy with the same name (not visible outside).
                        bool open = old.DeclaredAccessibility == Accessibility.Public || old.DeclaredAccessibility == Accessibility.Internal
                                    || old.DeclaredAccessibility == Accessibility.ProtectedOrInternal;
                        if (old == null) others.Add(m); // new nested type
                        else if (open || tp != null || m is InterfaceDeclarationSyntax || m is DelegateDeclarationSyntax)
                        {
                            if (!Aliases.ContainsKey(nn)) Aliases[nn] = origFull + "." + nn;
                            if ((m is ClassDeclarationSyntax || m is StructDeclarationSyntax) && tp == null)
                            {
                                var hn = nn + suffix;
                                var nested = Hot((TypeDeclarationSyntax)m, old, hn, hotCs + "." + hn, hotMeta + "+" + hn, null);
                                if (nested != null) others.Add(nested);
                            }
                        }
                        else if (m is EnumDeclarationSyntax)
                        {
                            others.Add(m);
                            map.Add("twin|" + Meta(old) + "|" + hotMeta + "+" + nn);
                        }
                        else if (m is ClassDeclarationSyntax || m is StructDeclarationSyntax)
                        {
                            var nested = Hot((TypeDeclarationSyntax)m, old, nn, hotCs + "." + nn, hotMeta + "+" + nn, null);
                            if (nested != null) { others.Add(nested); map.Add("twin|" + Meta(old) + "|" + hotMeta + "+" + nn); }
                            else if (!Aliases.ContainsKey(nn)) Aliases[nn] = origFull + "." + nn;
                        }
                    }
                    else others.Add(m);
                }

                // Instance fields — exactly in the old order and old types: the object in memory is the same. In a partial class each part keeps
                // its own fields (its usings are there); a removed field's placeholder goes to the part whose field precedes it; files then follow field order.
                var fields = new List<MemberDeclarationSyntax>();
                {
                    int k = 0, index = 0;
                    var owner = all[0];
                    foreach (var f in layout.Where(x => !x.IsStatic))
                    {
                        index++;
                        (MemberDeclarationSyntax decl, TypeDeclarationSyntax part) d;
                        if (pool.TryGetValue(f.Name, out d))
                        {
                            owner = d.part;
                            if (owner == node) { fields.Add(d.decl); if (Order == int.MaxValue) Order = index; }
                        }
                        else if (owner == node) fields.Add(Member("private " + Dummy(f.FieldType) + " __removed" + (k++) + ";"));
                        else k++;
                    }
                }

                var body = node.WithIdentifier(SyntaxFactory.Identifier(hotName).WithTriviaFrom(node.Identifier))
                    .WithMembers(SyntaxFactory.List(fields.Concat(others)));
                if (!isStruct) body = (TypeDeclarationSyntax)new ThisCast(origFull).Visit(body);
                hotOf[Meta(orig)] = hotCs;
                if (!isStruct) NewInterfaces(node, orig, hotCs);
                CurrentHot = prevHot;
                if (first) map.Add(Meta(orig) + "|" + hotMeta);
                foreach (var a in added) notes.Add(file + ": new '" + a + "' in " + name + " — stored on the side (shown in the Inspector in the \"New in Play\" block)");
                return body;
            }

            static IEnumerable<string> RuntimeMethods(INamedTypeSymbol orig)
            {
                var t = Runtime(orig);
                return t == null ? Enumerable.Empty<string>() : t.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly).Select(m => m.Name);
            }

            static Type Runtime(INamedTypeSymbol orig)
            {
                var name = Meta(orig);
                foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (a.IsDynamic) continue;
                    try { var t = a.GetType(name, false); if (t != null) return t; } catch { }
                }
                return null;
            }

            static List<FieldInfo> Layout(INamedTypeSymbol orig)
            {
                var name = Meta(orig);
                foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (a.IsDynamic) continue;
                    Type t;
                    try { t = a.GetType(name, false); } catch { continue; }
                    if (t == null) continue;
                    return t.GetFields(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                        .Where(f => !f.IsLiteral).OrderBy(f => f.MetadataToken).ToList();
                }
                return new List<FieldInfo>();
            }

            // Placeholder type for a removed field: a reference type → object (same memory slot), an enum → its number, otherwise the type itself.
            static string Dummy(Type t)
            {
                if (t.IsGenericParameter) return t.Name;
                if (!t.IsValueType) return "object";
                if (t.IsEnum) return Cs(Enum.GetUnderlyingType(t));
                return Cs(t);
            }

            static string Cs(Type t)
            {
                if (t.IsGenericParameter) return t.Name;
                if (t.IsArray) return Cs(t.GetElementType()) + "[" + new string(',', t.GetArrayRank() - 1) + "]";
                if (t.IsGenericType)
                {
                    var def = t.GetGenericTypeDefinition().FullName;
                    // That's how Roslyn writes them: int? and (int, float).
                    if (def == "System.Nullable`1") return Cs(t.GetGenericArguments()[0]) + "?";
                    if (def.StartsWith("System.ValueTuple`") && t.GetGenericArguments().Length < 8) return "(" + string.Join(", ", t.GetGenericArguments().Select(Cs)) + ")";
                    return "global::" + def.Substring(0, def.IndexOf('`')).Replace('+', '.') + "<" + string.Join(", ", t.GetGenericArguments().Select(Cs)) + ">";
                }
                return "global::" + t.FullName.Replace('+', '.');
            }

            static Dictionary<string, (MemberDeclarationSyntax decl, TypeDeclarationSyntax part)> Pool(List<TypeDeclarationSyntax> all, HashSet<string> oldInst)
            {
                var pool = new Dictionary<string, (MemberDeclarationSyntax, TypeDeclarationSyntax)>();
                foreach (var part in all)
                    foreach (var m in part.Members)
                    {
                        if (m is FieldDeclarationSyntax fd && !fd.Modifiers.Any(SyntaxKind.ConstKeyword) && !fd.Modifiers.Any(SyntaxKind.StaticKeyword))
                        {
                            foreach (var v in fd.Declaration.Variables)
                                if (oldInst.Contains(v.Identifier.Text)) pool[v.Identifier.Text] = (fd.WithDeclaration(fd.Declaration.WithVariables(SyntaxFactory.SingletonSeparatedList(v))), part);
                        }
                        else if (m is EventFieldDeclarationSyntax ef && !ef.Modifiers.Any(SyntaxKind.StaticKeyword))
                        {
                            foreach (var v in ef.Declaration.Variables)
                                if (oldInst.Contains(v.Identifier.Text)) pool[v.Identifier.Text] = (ef.WithDeclaration(ef.Declaration.WithVariables(SyntaxFactory.SingletonSeparatedList(v))), part);
                        }
                        else if (m is PropertyDeclarationSyntax p && IsAuto(p) && !p.Modifiers.Any(SyntaxKind.StaticKeyword))
                        {
                            var bk = "<" + p.Identifier.Text + ">k__BackingField";
                            if (oldInst.Contains(bk))
                                pool[bk] = (Member("private " + p.Type + " __bk_" + p.Identifier.Text + (p.Initializer != null ? " = " + p.Initializer.Value : "") + ";"), part);
                        }
                    }
                return pool;
            }

            // ── FishNet and similar: code rewritten by a generator at build time (IL weaving) ──
            static readonly string[] RpcAttrs = { "ServerRpc", "ObserversRpc", "TargetRpc", "Rpc" };

            static HashSet<string> AttrNames(MethodDeclarationSyntax md) => new HashSet<string>(md.AttributeLists.SelectMany(l => l.Attributes).Select(a =>
            {
                var s = a.Name.ToString();
                s = s.Substring(s.LastIndexOf('.') + 1);
                return s.EndsWith("Attribute") ? s.Substring(0, s.Length - 9) : s;
            }));

            void Method(MethodDeclarationSyntax md, INamedTypeSymbol orig, string origFull, List<MemberDeclarationSyntax> others)
            {
                var an = AttrNames(md);
                var mn = md.Identifier.Text;
                if (Hooks != null && Hooks.TryGetValue(Meta(orig), out var hl))
                    foreach (var h in hl.Where(h => h.mn == mn && h.argc == md.ParameterList.Parameters.Count && !md.Modifiers.Any(SyntaxKind.StaticKeyword)))
                        md = Prologue(md, h.key);
                if (RpcAttrs.Any(an.Contains))
                {
                    // RPC: the old method already sends over the network, and FishNet moved its body into RpcLogic___<name>___<hash>.
                    // The new body replaces RpcLogic, and RPC calls in new code go to the old (networked) method.
                    if (RuntimeMethods(orig).Any(x => x.StartsWith("RpcLogic___" + mn + "___")))
                    {
                        var mods = SyntaxFactory.TokenList(md.Modifiers.Where(t => !t.IsKind(SyntaxKind.VirtualKeyword) && !t.IsKind(SyntaxKind.OverrideKeyword)));
                        others.Add(md.WithIdentifier(SyntaxFactory.Identifier("__rpclogic_" + mn)).WithAttributeLists(default(SyntaxList<AttributeListSyntax>)).WithModifiers(mods));
                        var args = string.Join(", ", md.ParameterList.Parameters.Select(p =>
                            (p.Modifiers.Any(SyntaxKind.RefKeyword) ? "ref " : p.Modifiers.Any(SyntaxKind.OutKeyword) ? "out " : "") + p.Identifier.Text));
                        others.Add(Member(Access(md.Modifiers) + " void " + mn + md.ParameterList + " => ((" + origFull + ")(object)this)." + mn + "(" + args + ");"));
                        map.Add("rpc|" + Meta(orig) + "|" + mn);
                    }
                    else if (NetBridge && NewRpc(md, an, others)) { }
                    else
                    {
                        notes.Add("RESTART: " + file + ": new RPC '" + mn + "' — networking works after restarting Play (for now it runs as a regular method)");
                        others.Add(md);
                    }
                    return;
                }
                if (an.Contains("Replicate") || an.Contains("Reconcile"))
                {
                    notes.Add("RESTART: " + file + ": '" + mn + "' with [" + (an.Contains("Replicate") ? "Replicate" : "Reconcile") + "] (FishNet prediction) — edit applies after restarting Play");
                    map.Add("keep|" + Meta(orig) + "|" + mn);
                    others.Add(md);
                    return;
                }
                if (an.Contains("Server") || an.Contains("Client"))
                {
                    // [Server]/[Client]: FishNet inserts a check at the start of the method — we insert the same one.
                    // Exactly like FishNet (NetworkBehaviourHelper.CreateIsServerCheck/CreateIsClientCheck).
                    Func<string, bool> arg = k => md.AttributeLists.SelectMany(l => l.Attributes).Any(a => a.ArgumentList != null && a.ArgumentList.ToString().Replace(" ", "").Contains(k + "=true"));
                    bool nb = false;
                    for (var t = orig; t != null; t = t.BaseType) if (t.ToDisplayString() == "FishNet.Object.NetworkBehaviour") nb = true;
                    bool useStatic = md.Modifiers.Any(SyntaxKind.StaticKeyword) || !nb || arg("UseIsStarted");
                    string cond;
                    if (an.Contains("Server")) cond = useStatic ? "!global::FishNet.InstanceFinder.IsServerStarted" : "!base.GetIsNetworked() || !base.IsServerInitialized";
                    else if (arg("RequireOwnership") && !useStatic) cond = "!base.IsOwner";
                    else cond = useStatic ? "!global::FishNet.InstanceFinder.IsClientStarted" : "!base.GetIsNetworked() && !base.IsClientInitialized";
                    others.Add(Guard(md, cond));
                    return;
                }
                // New virtual on a class whose objects are already in the game: it isn't in their method table — a call through it would land
                // in the wrong place. We make it a regular method (overrides in subclasses — after Play).
                if (md.Modifiers.Any(SyntaxKind.VirtualKeyword) && !RuntimeMethods(orig).Contains(mn))
                {
                    md = md.WithModifiers(SyntaxFactory.TokenList(md.Modifiers.Where(t => !t.IsKind(SyntaxKind.VirtualKeyword))));
                    notes.Add(file + ": new virtual '" + mn + "' in " + orig.Name + " — a regular method for now, overrides in subclasses — after Play");
                }
                else if (md.Modifiers.Any(SyntaxKind.OverrideKeyword) && !RuntimeMethods(orig).Contains(mn))
                {
                    if (NewOverride(md, orig, others)) return;
                    notes.Add("RESTART: " + file + ": new override '" + mn + "' in " + orig.Name + " — calls through the base class work after restarting Play");
                }
                others.Add(md);
            }

            // New override on a class whose objects are already in the game: their method table holds the base method. If it's empty
            // (like FishNet's OnStartClient/OnStartServer), the base method is redirected to a dispatcher: for this class —
            // the new code, for others — as before (nothing). The new method itself is regular (not override), to avoid a loop.
            bool NewOverride(MethodDeclarationSyntax md, INamedTypeSymbol orig, List<MemberDeclarationSyntax> others)
            {
                var mn = md.Identifier.Text;
                if (md.TypeParameterList != null || md.ParameterList.Parameters.Any(p => p.Modifiers.Count > 0)) return false;
                var bm = FindBase(orig, md);
                if (bm == null || bm.IsAbstract) return false;
                bool empty = EmptyBase(bm);
                if (empty && !bm.ReturnsVoid) return false;
                if (!empty && NoBase.Contains(Meta(bm.ContainingType))) return false; // can't recompile the base — needs a restart
                var fq = SymbolDisplayFormat.FullyQualifiedFormat;
                var key = Key(bm);
                var hooked = HF + ".Hooked(\"" + key + "\")";
                var body = (MethodDeclarationSyntax)new BaseCallGuard(mn, hooked).Visit(md);
                var mods = SyntaxFactory.TokenList(body.Modifiers.Where(t => !t.IsKind(SyntaxKind.OverrideKeyword)).Concat(new[] { SyntaxFactory.Token(SyntaxKind.NewKeyword).WithTrailingTrivia(SyntaxFactory.Space) }));
                others.Add(body.WithModifiers(mods));
                var ps = bm.Parameters.Select((p, i) => p.Type.ToDisplayString(fq) + " __a" + i).ToList();
                var args = string.Join(", ", bm.Parameters.Select((p, i) => "__a" + i));
                others.Add(Member("public static " + (bm.ReturnsVoid ? "void" : bm.ReturnType.ToDisplayString(fq)) + " __ovr_" + mn + "(object __self" + string.Concat(ps.Select(x => ", " + x)) + ") => " +
                                  HF + ".As<" + CurrentHot + ">(__self)." + mn + "(" + args + ");"));
                if (!empty)
                {
                    // Non-empty base: its new version (compiled together) checks for the override at the start of the method itself.
                    map.Add("override|" + Meta(orig) + "|" + mn + "|" + key + "||" + bm.Parameters.Length + "|" + Meta(bm.ContainingType));
                    notes.Add(file + ": new override '" + mn + "' in " + orig.Name + " — hooked up via " + bm.ContainingType.Name);
                    return true;
                }
                var disp = "__hotdispatch_" + Math.Abs(key.GetHashCode()).ToString("x");
                Dispatchers[disp] = "public static class " + disp + " { public static void D(" + bm.ContainingType.ToDisplayString(fq) + " __self" +
                    string.Concat(ps.Select(x => ", " + x)) + ") { var d = " + HF + ".Override(__self, \"" + key + "\"); if (d != null) d.DynamicInvoke(new object[] { __self" +
                    string.Concat(bm.Parameters.Select((p, i) => ", __a" + i)) + " }); } }";
                map.Add("override|" + Meta(orig) + "|" + mn + "|" + key + "|" + disp + "|" + bm.Parameters.Length);
                notes.Add(file + ": new override '" + mn + "' in " + orig.Name + " — hooked up via the base class");
                return true;
            }
            public bool NetBridge;
            public HashSet<string> genericHot = new HashSet<string>();
            public CSharpCompilation Pre;
            public HashSet<string> Ifaces = new HashSet<string>();
            public readonly Dictionary<string, string> Adapters = new Dictionary<string, string>();

            static bool IsMono(INamedTypeSymbol t) { for (var b = t?.BaseType; b != null; b = b.BaseType) if (b.ToDisplayString() == "UnityEngine.MonoBehaviour") return true; return false; }

            /// New interfaces of a class (not on the running type): your own ones — adapter; UI event ones (IPointerClickHandler…) — a relay
            /// component; other Unity/FishNet/.NET ones — restart.
            void NewInterfaces(TypeDeclarationSyntax node, INamedTypeSymbol orig, string hotCs)
            {
                if (node.BaseList == null || Pre == null) return;
                var rt = Runtime(orig);
                var have = new HashSet<string>((rt?.GetInterfaces() ?? new Type[0]).Select(i => i.FullName));
                var model = Pre.GetSemanticModel(node.SyntaxTree);
                foreach (var bt in node.BaseList.Types)
                {
                    var it = model.GetTypeInfo(bt.Type).Type as INamedTypeSymbol;
                    if (it == null || it.TypeKind != TypeKind.Interface || have.Contains(Meta(it))) continue;
                    var asm = it.ContainingAssembly?.Name ?? "";
                    // a UI event interface (IPointerClickHandler…) on a MonoBehaviour: a hidden relay component per interface on its objects
                    if (!it.IsGenericType && it.ContainingNamespace?.ToDisplayString() == "UnityEngine.EventSystems" && it.AllInterfaces.Any(x => x.Name == "IEventSystemHandler")
                        && IsMono(orig) && it.GetMembers().OfType<IMethodSymbol>().All(m => m.MethodKind == MethodKind.Ordinary && m.Parameters.Length == 1))
                    {
                        map.Add("uievent|" + Meta(orig) + "|" + it.Name + "|" + string.Join(",", it.GetMembers().OfType<IMethodSymbol>().Select(m => m.Name)));
                        notes.Add(file + ": " + orig.Name + " — new UI event interface " + it.Name + " (for existing objects — via a hidden relay component)");
                        continue;
                    }
                    if (it.IsGenericType || asm.StartsWith("Unity") || asm.StartsWith("FishNet") || asm.StartsWith("System") || asm == "mscorlib" || asm == "netstandard")
                    {
                        notes.Add("RESTART: " + file + ": " + orig.Name + " — new interface " + it.Name + " (Unity/FishNet/.NET or generic) — for existing objects after restarting Play");
                        continue;
                    }
                    var fq = SymbolDisplayFormat.FullyQualifiedFormat;
                    var ifq = it.ToDisplayString(fq);
                    var an = "__hotadapt_" + Math.Abs((hotCs + Meta(it)).GetHashCode()).ToString("x");
                    var sb = new StringBuilder("public sealed class " + an + " : " + ifq + ", global::FlexLab.Live.Hot.IHotAdapter { public object Target { get; } public " + an + "(object t) { Target = t; } ");
                    var tgt = HF + ".As<" + hotCs + ">(Target)";
                    bool ok = true;
                    foreach (var m in new[] { it }.Concat(it.AllInterfaces).SelectMany(i => i.GetMembers()))
                    {
                        if (m is IMethodSymbol ms && ms.MethodKind == MethodKind.Ordinary)
                        {
                            if (ms.IsGenericMethod) { ok = false; break; }
                            var ps = string.Join(", ", ms.Parameters.Select(x => (x.RefKind == RefKind.Ref ? "ref " : x.RefKind == RefKind.Out ? "out " : "") + x.Type.ToDisplayString(fq) + " " + x.Name));
                            var args = string.Join(", ", ms.Parameters.Select(x => (x.RefKind == RefKind.Ref ? "ref " : x.RefKind == RefKind.Out ? "out " : "") + x.Name));
                            sb.Append((ms.ReturnsVoid ? "void" : ms.ReturnType.ToDisplayString(fq)) + " " + ms.ContainingType.ToDisplayString(fq) + "." + ms.Name + "(" + ps + ") => " + tgt + "." + ms.Name + "(" + args + "); ");
                        }
                        else if (m is IPropertySymbol pr && !pr.IsIndexer)
                        {
                            sb.Append(pr.Type.ToDisplayString(fq) + " " + pr.ContainingType.ToDisplayString(fq) + "." + pr.Name + " { " + (pr.GetMethod != null ? "get => " + tgt + "." + pr.Name + "; " : "") +
                                      (pr.SetMethod != null ? "set => " + tgt + "." + pr.Name + " = value; " : "") + "} ");
                        }
                        else if (m is IEventSymbol ev)
                            sb.Append("event " + ev.Type.ToDisplayString(fq) + " " + ev.ContainingType.ToDisplayString(fq) + "." + ev.Name + " { add => " + tgt + "." + ev.Name + " += value; remove => " + tgt + "." + ev.Name + " -= value; } ");
                        else if (m is IPropertySymbol) { ok = false; break; }
                    }
                    if (!ok) { notes.Add("RESTART: " + file + ": " + orig.Name + " — new interface " + it.Name + " with generic methods/indexers — after restarting Play"); continue; }
                    sb.Append("}");
                    Adapters[an] = sb.ToString();
                    Ifaces.Add(Meta(it));
                    map.Add("iface|" + Meta(orig) + "|" + Meta(it) + "|" + an);
                    notes.Add(file + ": " + orig.Name + " — new interface " + it.Name + " (for existing objects — via an adapter)");
                }
            }

            /// Brand-new network class: FishNet generated no code for it (RPC, SyncVar) — its RPCs go as a FlexLab message,
            /// SyncVars become HotSyncVar (like new members of existing classes). Everything else is as is.
            bool IsNetworkBehaviour(TypeDeclarationSyntax node)
            {
                foreach (var b in node.BaseList?.Types ?? default(SeparatedSyntaxList<BaseTypeSyntax>))
                {
                    var bn = b.Type.ToString(); bn = bn.Contains("<") ? bn.Substring(0, bn.IndexOf('<')) : bn;
                    if (bn == "NetworkBehaviour" || bn.EndsWith(".NetworkBehaviour")) return true;
                    var sym = find(Full(bn)) ?? find(bn);
                    for (var t = sym; t != null; t = t.BaseType) if (t.ToDisplayString() == "FishNet.Object.NetworkBehaviour") return true;
                }
                return false;
            }

            SyntaxNode NewNetworkClass(TypeDeclarationSyntax node)
            {
                var prevHot = CurrentHot; CurrentHot = node.Identifier.Text;
                var members = new List<MemberDeclarationSyntax>();
                int rpcs = 0, vars = 0;
                foreach (var m in node.Members)
                {
                    if (m is MethodDeclarationSyntax md)
                    {
                        var an = new HashSet<string>(md.AttributeLists.SelectMany(l => l.Attributes).Select(a => a.Name.ToString().Split('.').Last().Replace("Attribute", "")));
                        if ((an.Contains("ServerRpc") || an.Contains("ObserversRpc") || an.Contains("TargetRpc")) && NewRpc(md, an, members)) { rpcs++; continue; }
                        members.Add(m); continue;
                    }
                    if (m is FieldDeclarationSyntax fd && !fd.Modifiers.Any(SyntaxKind.StaticKeyword))
                    {
                        var sv = System.Text.RegularExpressions.Regex.Match(fd.Declaration.Type.ToString(), @"^(global::)?(FishNet\.Object\.Synchronizing\.)?SyncVar<(.+)>$");
                        if (sv.Success)
                        {
                            foreach (var v in fd.Declaration.Variables)
                            {
                                var ia = v.Initializer?.Value is ObjectCreationExpressionSyntax oc ? oc.ArgumentList?.Arguments.ToString()
                                       : v.Initializer?.Value is ImplicitObjectCreationExpressionSyntax ioc ? ioc.ArgumentList.Arguments.ToString() : "";
                                var t = "global::FlexLab.Live.HotRuntime.HotSyncVar<" + sv.Groups[3].Value + ">";
                                var n = v.Identifier.Text;
                                members.Add(Member(t + " __sv_" + n + ";"));
                                members.Add(Member(Access(fd.Modifiers) + " " + t + " " + n + " => __sv_" + n + " ?? (__sv_" + n + " = new " + t + "(" + (ia ?? "") + ").Bind(this, \"" + n + "\"));"));
                                vars++;
                            }
                            continue;
                        }
                    }
                    members.Add(m);
                }
                CurrentHot = prevHot;
                if (rpcs + vars > 0) notes.Add(file + ": new network class " + node.Identifier.Text + " — RPC (" + rpcs + ") and SyncVar (" + vars + ") networked right away via FlexLab; new network object — Hot.NetPrefab/Hot.NetSpawn");
                return node.WithMembers(SyntaxFactory.List(members));
            }

            /// New RPC: the body is the logic, the method itself sends the call as its own message (FlexLab.Live.HotRuntime.HotNet); on the other
            /// side a static __rpcrecv_ receives it and calls the logic. Parameters go through FishNet serializers.
            bool NewRpc(MethodDeclarationSyntax md, HashSet<string> an, List<MemberDeclarationSyntax> others)
            {
                var mn = md.Identifier.Text;
                if (md.ReturnType.ToString() != "void" || md.TypeParameterList != null || md.ParameterList.Parameters.Any(p => p.Modifiers.Count > 0)) return false;
                int kind = an.Contains("ServerRpc") ? 0 : an.Contains("ObserversRpc") ? 1 : an.Contains("TargetRpc") ? 2 : -1;
                if (kind < 0) return false;
                Func<string, bool?> arg = k =>
                {
                    foreach (var a in md.AttributeLists.SelectMany(l => l.Attributes))
                    {
                        var t = a.ArgumentList?.ToString().Replace(" ", "") ?? "";
                        if (t.Contains(k + "=true")) return true;
                        if (t.Contains(k + "=false")) return false;
                    }
                    return null;
                };
                bool req = kind == 0 && (arg("RequireOwnership") ?? true), local = arg("RunLocally") ?? false;
                bool exOwner = arg("ExcludeOwner") ?? false, exServer = arg("ExcludeServer") ?? false;
                var ps = md.ParameterList.Parameters.ToList();
                Func<ParameterSyntax, bool> isConn = p => p.Type.ToString().EndsWith("NetworkConnection");
                string target = "null";
                if (kind == 2 && ps.Count > 0 && isConn(ps[0])) target = ps[0].Identifier.Text;
                var data = ps.Where((p, i) => !isConn(p)).ToList();
                var mods = SyntaxFactory.TokenList(md.Modifiers.Where(t => !t.IsKind(SyntaxKind.VirtualKeyword) && !t.IsKind(SyntaxKind.OverrideKeyword)));
                others.Add(md.WithIdentifier(SyntaxFactory.Identifier("__rpclogic_" + mn)).WithAttributeLists(default(SyntaxList<AttributeListSyntax>)).WithModifiers(mods));
                var write = string.Concat(data.Select(p => "__w.Write<" + p.Type + ">(" + p.Identifier.Text + "); "));
                var all = string.Join(", ", ps.Select(p => p.Identifier.Text));
                others.Add(Member(Access(md.Modifiers) + " void " + mn + md.ParameterList + " { " +
                    "global::FlexLab.Live.HotRuntime.HotNet.Send(this, \"" + mn + "\", " + kind + ", " + (req ? "true" : "false") + ", " + (exOwner ? "true" : "false") + ", " +
                    (exServer ? "true" : "false") + ", " + target + ", __w => { " + write + "}); " + (local ? "__rpclogic_" + mn + "(" + all + "); " : "") + "}"));
                var read = new StringBuilder("var __rd = (global::FishNet.Serializing.Reader)__r; ");
                var call = new List<string>();
                for (int i = 0; i < ps.Count; i++)
                {
                    if (isConn(ps[i])) { call.Add("(global::FishNet.Connection.NetworkConnection)__c"); continue; }
                    read.Append("var __a" + i + " = __rd.Read<" + ps[i].Type + ">(); ");
                    call.Add("__a" + i);
                }
                others.Add(Member("static void __rpcrecv_" + mn + "(object __self, object __r, object __c) { " + read + HF + ".As<" + CurrentHot + ">(__self).__rpclogic_" + mn + "(" + string.Join(", ", call) + "); }"));
                notes.Add(file + ": new RPC '" + mn + "' — networked right away (FlexLab channel; for teammates once the file reaches them)");
                return true;
            }

            public readonly Dictionary<string, string> Dispatchers = new Dictionary<string, string>();
            public Dictionary<string, List<(string mn, string key, int argc)>> Hooks;
            public HashSet<string> NoBase = new HashSet<string>();
            string CurrentHot;

            static IMethodSymbol FindBase(INamedTypeSymbol orig, MethodDeclarationSyntax md)
            {
                for (var t = orig.BaseType; t != null; t = t.BaseType)
                {
                    var bm = t.GetMembers(md.Identifier.Text).OfType<IMethodSymbol>()
                        .FirstOrDefault(m => (m.IsVirtual || m.IsOverride || m.IsAbstract) && m.Parameters.Length == md.ParameterList.Parameters.Count);
                    if (bm != null) return bm;
                }
                return null;
            }

            static string Key(IMethodSymbol bm) =>
                Meta(bm.ContainingType) + "." + bm.Name + "(" + string.Join(",", bm.Parameters.Select(p => p.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))) + ")";

            /// The base method is empty (only nop/ret) — it can be replaced by a dispatcher without losing code.
            static bool EmptyBase(IMethodSymbol bm)
            {
                var t = Runtime(bm.ContainingType);
                var m = t?.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                    .FirstOrDefault(x => x.Name == bm.Name && x.GetParameters().Length == bm.Parameters.Length);
                var il = m?.GetMethodBody()?.GetILAsByteArray();
                return il != null && il.All(b => b == 0x00 || b == 0x2A);
            }

            public static void CollectBaseHooks(SyntaxNode n, string ns, Func<string, INamedTypeSymbol> find,
                Dictionary<string, List<(string mn, string key, int argc)>> hooks, HashSet<string> need, HashSet<string> active)
            {
                foreach (var c in n.ChildNodes())
                {
                    if (c is NamespaceDeclarationSyntax nd) { CollectBaseHooks(nd, (ns.Length == 0 ? "" : ns + ".") + nd.Name.ToString().Replace(" ", ""), find, hooks, need, active); continue; }
                    if (!(c is ClassDeclarationSyntax cd) || cd.TypeParameterList != null) continue;
                    var orig = find((ns.Length == 0 ? "" : ns + ".") + cd.Identifier.Text);
                    if (orig == null) continue;
                    var have = new HashSet<string>(RuntimeMethods(orig));
                    foreach (var md in cd.Members.OfType<MethodDeclarationSyntax>())
                    {
                        if (!md.Modifiers.Any(SyntaxKind.OverrideKeyword) || have.Contains(md.Identifier.Text) || md.TypeParameterList != null) continue;
                        var bm = FindBase(orig, md);
                        if (bm == null || bm.IsAbstract || EmptyBase(bm)) continue;
                        var key = Key(bm);
                        var bmeta = Meta(bm.ContainingType);
                        if (!hooks.TryGetValue(bmeta, out var hl)) hooks[bmeta] = hl = new List<(string, string, int)>();
                        if (!hl.Any(h => h.key == key)) hl.Add((bm.Name, key, bm.Parameters.Length));
                        if (!active.Contains(key)) need.Add(bmeta);
                    }
                }
            }

            public static void DeclaredTypes(SyntaxNode n, string ns, HashSet<string> set)
            {
                foreach (var c in n.ChildNodes())
                {
                    if (c is NamespaceDeclarationSyntax nd) DeclaredTypes(nd, (ns.Length == 0 ? "" : ns + ".") + nd.Name.ToString().Replace(" ", ""), set);
                    else if (c is TypeDeclarationSyntax td) set.Add((ns.Length == 0 ? "" : ns + ".") + td.Identifier.Text + (td.TypeParameterList == null ? "" : "`" + td.TypeParameterList.Parameters.Count));
                }
            }

            /// Check at the start of the base method: if the object has a new override — call it (except for base.X() called from it).
            MethodDeclarationSyntax Prologue(MethodDeclarationSyntax md, string key)
            {
                bool isVoid = md.ReturnType.ToString() == "void";
                var args = string.Concat(md.ParameterList.Parameters.Select(p => ", " + p.Identifier.Text));
                var call = "__d.DynamicInvoke(new object[] { this" + args + " })";
                var code = "{ if (!" + HF + ".InBase(this, \"" + key + "\")) { var __d = " + HF + ".Override(this, \"" + key + "\"); if (__d != null) { " +
                           HF + ".EnterBase(this, \"" + key + "\"); try { " + (isVoid ? call + "; return;" : "return (" + md.ReturnType + ")" + call + ";") +
                           " } finally { " + HF + ".ExitBase(this, \"" + key + "\"); } } } }";
                var guard = SyntaxFactory.ParseStatement(code, options: Opts);
                if (md.Body != null) return md.WithBody(md.Body.WithStatements(md.Body.Statements.Insert(0, guard)));
                if (md.ExpressionBody == null) return md;
                var e = md.ExpressionBody.Expression;
                StatementSyntax st = isVoid ? (StatementSyntax)SyntaxFactory.ExpressionStatement(e) : SyntaxFactory.ReturnStatement(e);
                return md.WithExpressionBody(null).WithSemicolonToken(default(SyntaxToken)).WithBody(SyntaxFactory.Block(guard, st));
            }

            static MethodDeclarationSyntax Guard(MethodDeclarationSyntax md, string cond)
            {
                bool isVoid = md.ReturnType.ToString() == "void";
                bool iter = md.DescendantNodes().OfType<YieldStatementSyntax>().Any();
                var guard = SyntaxFactory.ParseStatement("if (" + cond + ") " + (iter ? "yield break;" : isVoid ? "return;" : "return default;"), options: Opts);
                if (md.Body != null) return md.WithBody(md.Body.WithStatements(md.Body.Statements.Insert(0, guard)));
                if (md.ExpressionBody == null) return md;
                var e = md.ExpressionBody.Expression;
                StatementSyntax stmt = isVoid ? (StatementSyntax)SyntaxFactory.ExpressionStatement(e) : SyntaxFactory.ReturnStatement(e);
                return md.WithExpressionBody(null).WithSemicolonToken(default(SyntaxToken)).WithBody(SyntaxFactory.Block(guard, stmt));
            }

            static bool IsAuto(PropertyDeclarationSyntax p) =>
                p.AccessorList != null && p.ExpressionBody == null && !p.Modifiers.Any(SyntaxKind.AbstractKeyword) && !p.Modifiers.Any(SyntaxKind.ExternKeyword)
                && p.AccessorList.Accessors.All(a => a.Body == null && a.ExpressionBody == null);

            static string Access(SyntaxTokenList mods)
            {
                var keep = mods.Where(t => t.IsKind(SyntaxKind.PublicKeyword) || t.IsKind(SyntaxKind.PrivateKeyword) || t.IsKind(SyntaxKind.ProtectedKeyword)
                                           || t.IsKind(SyntaxKind.InternalKeyword) || t.IsKind(SyntaxKind.NewKeyword)).Select(t => t.Text);
                var s = string.Join(" ", keep);
                return s.Length == 0 ? "private" : s;
            }

            static string Store(string type, string n, string init, bool st, string origFull) =>
                st ? HF + ".Static<" + type + ">(typeof(" + origFull + "), \"" + n + "\", () => " + (init ?? "default(" + type + ")") + ")"
                   : HF + ".Ref<" + type + ">(this, \"" + n + "\", () => " + (init ?? "default(" + type + ")") + ")";

            // New instance field: its own value table (HotFields.Slot), initial value — no lambda, only on first access.
            static IEnumerable<MemberDeclarationSyntax> NewStorage(SyntaxTokenList mods, string type, string n, string init, bool st, string origFull, string member = null)
            {
                var access = member == null ? Access(mods) : "private";
                member = member ?? n;
                if (st) return new[] { Member(access + " static ref " + type + " " + member + " => ref " + Store(type, n, init, true, origFull) + ";") };
                var slot = "__slot_" + n;
                return new[]
                {
                    Member("static readonly " + HF + ".Slot<" + type + "> " + slot + " = " + HF + ".SlotOf<" + type + ">(typeof(" + origFull + "), \"" + n + "\");"),
                    Member(access + " ref " + type + " " + member + " { get { var __b = " + slot + ".Of(this); if (__b.Fresh) { __b.Fresh = false; __b.V = " + (init ?? "default(" + type + ")") + "; } return ref __b.V; } }"),
                };
            }

            static MemberDeclarationSyntax Prop(PropertyDeclarationSyntax p, string get, string set)
            {
                var sb = new StringBuilder();
                sb.Append(p.Modifiers.ToString()).Append(' ').Append(p.Type).Append(' ').Append(p.ExplicitInterfaceSpecifier?.ToString() ?? "").Append(p.Identifier.Text).Append(" { ");
                foreach (var a in p.AccessorList.Accessors)
                {
                    var get_ = a.Keyword.IsKind(SyntaxKind.GetKeyword);
                    sb.Append(a.Modifiers.ToString()).Append(' ').Append(get_ ? "get" : "set").Append(" => ").Append(get_ ? get : set).Append("; ");
                }
                // A get-only auto-property is assigned in the constructor — needs a hidden set.
                if (!p.AccessorList.Accessors.Any(a => !a.Keyword.IsKind(SyntaxKind.GetKeyword)))
                    sb.Append(Access(p.Modifiers) == "private" ? "" : "private ").Append("set => ").Append(set).Append("; ");
                sb.Append("}");
                return Member(sb.ToString());
            }

            static MemberDeclarationSyntax Member(string code) => SyntaxFactory.ParseMemberDeclaration(code, options: Opts).WithAdditionalAnnotations(Gen);
        }

        /// A check (run.cs): Hot.Until(() => a && b, …) → Hot.Probe(Hot.Until(…), line, "a && b", leaves) so a wait that fails says the last
        /// and nearest values of what it read; `yield return x;` → `{ Hot.Line = n; yield return x; }` so a stuck check says where it stood.
        /// An operand is read a second time only when it can't change anything (no assignment, ++, new, await; only known reading calls).
        class CheckProbe : CSharpSyntaxRewriter
        {
            static readonly HashSet<string> Reads = new HashSet<string> { "Count", "Any", "All", "Contains", "ContainsKey", "First", "FirstOrDefault", "Last", "LastOrDefault", "Sum", "Min", "Max",
                "Where", "Select", "OfType", "Distance", "Angle", "Dot", "Abs", "GetComponent", "GetComponentInChildren", "GetComponentInParent", "GetComponents", "Find",
                "FindObjectsByType", "FindFirstObjectByType", "FindAnyObjectByType", "CompareTag", "ToString", "Equals", "Approximately", "Round", "Floor", "Clamp", "Sqrt" };
            static int Line(SyntaxNode n) => n.GetLocation().GetMappedLineSpan().StartLinePosition.Line + 1;
            static string Impure(ExpressionSyntax e)
            {
                foreach (var n in e.DescendantNodesAndSelf())
                {
                    if (n is AssignmentExpressionSyntax || n is ObjectCreationExpressionSyntax || n is ImplicitObjectCreationExpressionSyntax || n is AwaitExpressionSyntax
                        || n.IsKind(SyntaxKind.PostIncrementExpression) || n.IsKind(SyntaxKind.PostDecrementExpression) || n.IsKind(SyntaxKind.PreIncrementExpression) || n.IsKind(SyntaxKind.PreDecrementExpression))
                        return n.ToString().Length > 30 ? n.ToString().Substring(0, 30) + "…" : n.ToString();
                    if (n is InvocationExpressionSyntax inv)
                    {
                        var ma = inv.Expression as MemberAccessExpressionSyntax;
                        string name = ma != null ? ma.Name.Identifier.Text : inv.Expression is SimpleNameSyntax sn ? sn.Identifier.Text : "";
                        string recv = ma != null ? ma.Expression.ToString() : "";
                        bool ok = new[] { "Mathf", "Vector2", "Vector3", "Quaternion", "Math", "System.Math", "Hot" }.Contains(recv) || Reads.Contains(name)
                                  || name.StartsWith("Get") || name.StartsWith("Is") || name.StartsWith("Has");
                        if (!ok) return "calls " + name + "()";
                    }
                }
                return null;
            }
            static void Leaves(ExpressionSyntax e, List<ExpressionSyntax> into)
            {
                while (e is ParenthesizedExpressionSyntax p) e = p.Expression;
                if (e is BinaryExpressionSyntax b && b.IsKind(SyntaxKind.LogicalAndExpression)) { Leaves(b.Left, into); Leaves(b.Right, into); }
                else into.Add(e);
            }
            static string Lit(string s) => SyntaxFactory.LiteralExpression(SyntaxKind.StringLiteralExpression, SyntaxFactory.Literal(s)).ToString();
            public override SyntaxNode VisitInvocationExpression(InvocationExpressionSyntax node)
            {
                int line = Line(node);
                var visited = (InvocationExpressionSyntax)base.VisitInvocationExpression(node);
                if (!(node.Expression is MemberAccessExpressionSyntax ma) || ma.Name.Identifier.Text != "Until" || !(ma.Expression.ToString() == "Hot" || ma.Expression.ToString() == "global::Hot")) return visited;
                var args = node.ArgumentList.Arguments;
                if (args.Count == 0 || !(args[0].Expression is LambdaExpressionSyntax lam) || !(lam.Body is ExpressionSyntax body)) return visited;
                var leaves = new List<ExpressionSyntax>(); Leaves(body, leaves);
                var parts = new List<string>();
                foreach (var l in leaves.Take(6))
                {
                    var text = Lit(System.Text.RegularExpressions.Regex.Replace(l.ToString(), @"\s+", " "));
                    var why = Impure(l);
                    if (why != null) { parts.Add($"new global::Hot.ProbeLeaf({text}, null, null, null, {Lit(why)})"); continue; }
                    if (l is BinaryExpressionSyntax c && (c.IsKind(SyntaxKind.LessThanExpression) || c.IsKind(SyntaxKind.GreaterThanExpression) || c.IsKind(SyntaxKind.LessThanOrEqualExpression)
                        || c.IsKind(SyntaxKind.GreaterThanOrEqualExpression) || c.IsKind(SyntaxKind.EqualsExpression) || c.IsKind(SyntaxKind.NotEqualsExpression)))
                        parts.Add($"new global::Hot.ProbeLeaf({text}, () => ({l}), () => (object)({c.Left}), () => (object)({c.Right}), null)");
                    else parts.Add($"new global::Hot.ProbeLeaf({text}, () => ({l}), null, null, null)");
                }
                var src = Lit(System.Text.RegularExpressions.Regex.Replace(body.ToString(), @"\s+", " "));
                var wrapped = SyntaxFactory.ParseExpression($"global::Hot.Probe({visited.WithoutTrivia()}, {line}, {src}{string.Concat(parts.Select(p => ", " + p))})", options: Opts);
                return wrapped.WithTriviaFrom(visited);
            }
            public override SyntaxNode VisitYieldStatement(YieldStatementSyntax node)
            {
                int line = Line(node);
                var visited = (YieldStatementSyntax)base.VisitYieldStatement(node);
                if (!visited.IsKind(SyntaxKind.YieldReturnStatement)) return visited;
                var mark = SyntaxFactory.ParseStatement($"global::Hot.Line = {line};", options: Opts);
                return SyntaxFactory.Block(mark, visited.WithoutTrivia()).WithTriviaFrom(visited);
            }
            // a lambda or local function inside a check is its own code: its yields can't be marked from outside, and probes stay
            public override SyntaxNode VisitLocalFunctionStatement(LocalFunctionStatementSyntax node) => node;
        }

        /// Hot-applied game code: Hit("Type.Method") as the first statement of each method, counted only while a check runs.
        class CallCount : CSharpSyntaxRewriter
        {
            public override SyntaxNode VisitMethodDeclaration(MethodDeclarationSyntax orig)
            {
                var type = orig.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault();   // the rewritten node has no parents yet
                var md = (MethodDeclarationSyntax)base.VisitMethodDeclaration(orig);
                if (md.Body == null && md.ExpressionBody == null) return md;
                if (type == null || md.Modifiers.Any(SyntaxKind.AbstractKeyword)) return md;
                var key = System.Text.RegularExpressions.Regex.Replace(type.Identifier.Text, @"__hot\w*$", "") + "." + md.Identifier.Text;
                var hit = SyntaxFactory.ParseStatement(HF + ".Hit(\"" + key + "\");", options: Opts);
                if (md.Body != null) return md.WithBody(md.Body.WithStatements(md.Body.Statements.Insert(0, hit)));
                var e = md.ExpressionBody.Expression;
                bool isVoid = md.ReturnType.ToString() == "void" || md.Modifiers.Any(SyntaxKind.AsyncKeyword) && md.ReturnType.ToString() == "Task";
                var body = SyntaxFactory.Block(hit, isVoid ? (StatementSyntax)SyntaxFactory.ExpressionStatement(e) : SyntaxFactory.ReturnStatement(e));
                return md.WithExpressionBody(null).WithSemicolonToken(default(SyntaxToken)).WithBody(body);
            }
        }

        class LoopGuard : CSharpSyntaxRewriter
        {
            static readonly StatementSyntax tick = SyntaxFactory.ParseStatement(HF + ".Loop();", options: Opts);
            static BlockSyntax Guarded(StatementSyntax body) =>
                body is BlockSyntax b ? b.WithStatements(b.Statements.Insert(0, tick)) : SyntaxFactory.Block(tick, body);
            public override SyntaxNode VisitWhileStatement(WhileStatementSyntax n) { n = (WhileStatementSyntax)base.VisitWhileStatement(n); return n.WithStatement(Guarded(n.Statement)); }
            public override SyntaxNode VisitDoStatement(DoStatementSyntax n) { n = (DoStatementSyntax)base.VisitDoStatement(n); return n.WithStatement(Guarded(n.Statement)); }
            public override SyntaxNode VisitForStatement(ForStatementSyntax n) { n = (ForStatementSyntax)base.VisitForStatement(n); return n.WithStatement(Guarded(n.Statement)); }
            public override SyntaxNode VisitForEachStatement(ForEachStatementSyntax n) { n = (ForEachStatementSyntax)base.VisitForEachStatement(n); return n.WithStatement(Guarded(n.Statement)); }
            public override SyntaxNode VisitMethodDeclaration(MethodDeclarationSyntax md)
            {
                md = (MethodDeclarationSyntax)base.VisitMethodDeclaration(md);
                var name = md.Identifier.Text;
                bool recursive = md.DescendantNodes().OfType<InvocationExpressionSyntax>().Any(iv =>
                    iv.Expression is IdentifierNameSyntax id && id.Identifier.Text == name ||
                    iv.Expression is MemberAccessExpressionSyntax ma && ma.Expression is ThisExpressionSyntax && ma.Name.Identifier.Text == name);
                if (!recursive || md.DescendantNodes().OfType<YieldStatementSyntax>().Any() || md.Modifiers.Any(SyntaxKind.AsyncKeyword)) return md;
                BlockSyntax body = md.Body;
                if (body == null && md.ExpressionBody != null)
                {
                    var e = md.ExpressionBody.Expression;
                    body = SyntaxFactory.Block(md.ReturnType.ToString() == "void" ? (StatementSyntax)SyntaxFactory.ExpressionStatement(e) : SyntaxFactory.ReturnStatement(e));
                    md = md.WithExpressionBody(null).WithSemicolonToken(default(SyntaxToken));
                }
                if (body == null) return md;
                var wrapped = SyntaxFactory.Block(SyntaxFactory.ParseStatement(HF + ".Enter();", options: Opts),
                    SyntaxFactory.TryStatement(body, default(SyntaxList<CatchClauseSyntax>), SyntaxFactory.FinallyClause(SyntaxFactory.Block(SyntaxFactory.ParseStatement(HF + ".Exit();", options: Opts)))));
                return md.WithBody(wrapped);
            }
        }

        /// base.X(...) inside a new override: if the base method is redirected to a dispatcher — don't call it (it's empty), otherwise as is.
        class BaseCallGuard : CSharpSyntaxRewriter
        {
            readonly string name, hooked;
            public BaseCallGuard(string name, string hooked) { this.name = name; this.hooked = hooked; }
            public override SyntaxNode VisitExpressionStatement(ExpressionStatementSyntax node)
            {
                if (node.Expression is InvocationExpressionSyntax inv && inv.Expression is MemberAccessExpressionSyntax ma && ma.Expression is BaseExpressionSyntax && ma.Name.Identifier.Text == name)
                    return SyntaxFactory.ParseStatement("if (!" + hooked + ") " + node.ToString().Trim(), options: Opts).WithTriviaFrom(node);
                return base.VisitExpressionStatement(node);
            }
        }

        /// `this` as a value → (Old)(object)this: the object in the game is of the old type, so GetComponent<Old>, singletons, lists stay the same.
        class ThisCast : CSharpSyntaxRewriter
        {
            readonly ExpressionSyntax cast;
            public ThisCast(string origFull) { cast = SyntaxFactory.ParseExpression("((" + origFull + ")(object)this)", options: Opts); }
            public override SyntaxNode VisitThisExpression(ThisExpressionSyntax node)
            {
                var p = node.Parent;
                if (p is MemberAccessExpressionSyntax ma && ma.Expression == node) return node;
                if (p is ElementAccessExpressionSyntax) return node;
                if (p is ArgumentSyntax a && !a.RefKindKeyword.IsKind(SyntaxKind.None)) return node;
                return cast.WithTriviaFrom(node);
            }
            // Inside nested new types `this` is their own.
            public override SyntaxNode VisitClassDeclaration(ClassDeclarationSyntax node) => node.Parent is TypeDeclarationSyntax ? node : base.VisitClassDeclaration(node);
            public override SyntaxNode VisitStructDeclaration(StructDeclarationSyntax node) => node.Parent is TypeDeclarationSyntax ? node : base.VisitStructDeclaration(node);
        }
    }
}
