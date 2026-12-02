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
    }
}
