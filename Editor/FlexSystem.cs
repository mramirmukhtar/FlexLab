using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;

namespace FlexLab.Live
{
    /// Small bridges to the operating system: files and pictures on the clipboard.
    public static class FlexSystem
    {
        static bool Windows => Application.platform == RuntimePlatform.WindowsEditor;
        static bool Mac => Application.platform == RuntimePlatform.OSXEditor;

        // ── clipboard ──
        /// Files or a picture on the clipboard (copied in Finder/Explorer, a screenshot, an image copied in a browser).
        /// A picture is saved as PNG into `saveDir`. Empty list — there is only text (or nothing).
        // ── a quick look at the clipboard, in-process (no script): are there files or a picture at all? ──
        [DllImport("/usr/lib/libobjc.A.dylib")] static extern IntPtr objc_getClass(string name);
        [DllImport("/usr/lib/libobjc.A.dylib")] static extern IntPtr sel_registerName(string name);
        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")] static extern IntPtr Msg(IntPtr r, IntPtr sel);
        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")] static extern ulong MsgU(IntPtr r, IntPtr sel);
        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")] static extern IntPtr MsgAt(IntPtr r, IntPtr sel, ulong i);
        [DllImport("user32.dll")] static extern bool IsClipboardFormatAvailable(uint format);
        [DllImport("user32.dll")] static extern uint GetClipboardSequenceNumber();

        /// True if the clipboard may hold files or a picture (only then the slower script runs).
        public static bool ClipboardHasFilesOrImage()
        {
            try
            {
                if (Windows) return IsClipboardFormatAvailable(15) || IsClipboardFormatAvailable(8) || IsClipboardFormatAvailable(17);   // files, picture
                if (!Mac) return false;
                var pb = Msg(objc_getClass("NSPasteboard"), sel_registerName("generalPasteboard"));
                var types = Msg(pb, sel_registerName("types"));
                if (types == IntPtr.Zero) return false;
                ulong n = MsgU(types, sel_registerName("count"));
                for (ulong i = 0; i < n; i++)
                {
                    var t = Marshal.PtrToStringAnsi(Msg(MsgAt(types, sel_registerName("objectAtIndex:"), i), sel_registerName("UTF8String"))) ?? "";
                    if (t == "public.file-url" || t == "public.png" || t == "public.tiff" || t == "NSFilenamesPboardType") return true;
                }
                return false;
            }
            catch { return true; }   // can't tell — let the script look
        }
        /// Changes every time something is copied (Windows) — to wait for a new screenshot without running scripts.
        public static uint ClipboardVersion() { try { return Windows ? GetClipboardSequenceNumber() : 0; } catch { return 0; } }

        public static List<string> ClipboardFiles(string saveDir)
        {
            if (!ClipboardHasFilesOrImage()) return new List<string>();
            var png = Path.GetFullPath(Path.Combine(saveDir, $"pasted-{DateTime.Now:HHmmss-fff}.png"));
            Directory.CreateDirectory(saveDir);
            string outText = null;
            try
            {
                if (Mac)
                {
                    const string js = @"ObjC.import('AppKit');
function run(argv){
  var pb=$.NSPasteboard.generalPasteboard, out=[], items=pb.pasteboardItems;
  for (var i=0;i<items.count;i++){ var u=ObjC.unwrap(items.objectAtIndex(i).stringForType('public.file-url')); if (u) out.push(ObjC.unwrap($.NSURL.URLWithString(u).path)); }
  if (out.length) return out.join('\n');
  var d=pb.dataForType('public.png');
  if (!d || d.isNil()) { var t=pb.dataForType('public.tiff'); if (t && !t.isNil()) d=$.NSBitmapImageRep.imageRepWithData(t).representationUsingTypeProperties(4, $({})); }
  if (d && !d.isNil()) { d.writeToFileAtomically(argv[0], true); return 'image:'+argv[0]; }
  return '';
}";
                    outText = Run("/usr/bin/osascript", new[] { "-l", "JavaScript", "-e", js, png });
                }
                else if (Windows)
                {
                    var ps = "Add-Type -AssemblyName System.Windows.Forms; $f=[Windows.Forms.Clipboard]::GetFileDropList(); " +
                             "if ($f.Count) { $f -join \"`n\" } elseif ([Windows.Forms.Clipboard]::ContainsImage()) { [Windows.Forms.Clipboard]::GetImage().Save('" + png.Replace("'", "''") + "'); 'image:" + png.Replace("'", "''") + "' }";
                    // -EncodedCommand: no quoting troubles with paths/quotes; PowerShell + WinForms can take several seconds to start cold
                    var enc = Convert.ToBase64String(Encoding.Unicode.GetBytes(ps));
                    outText = Run("powershell", new[] { "-NoProfile", "-NonInteractive", "-STA", "-ExecutionPolicy", "Bypass", "-EncodedCommand", enc }, 20000);
                    if (string.IsNullOrWhiteSpace(outText)) UnityEngine.Debug.LogWarning("[flexlab] couldn't read files/picture from the clipboard (PowerShell gave nothing)");
                }
            }
            catch { }
            var list = new List<string>();
            foreach (var l in (outText ?? "").Split('\n').Select(x => x.Trim()).Where(x => x.Length > 0))
            {
                var p = l.StartsWith("image:") ? l.Substring(6) : l;
                if (File.Exists(p) || Directory.Exists(p)) list.Add(p);
            }
            return list;
        }

        static string Run(string exe, string[] args, int timeoutMs = 5000)
        {
            string Q(string a) => "\"" + a.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
            var psi = new ProcessStartInfo(exe, string.Join(" ", args.Select(Q)))
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8 };
            using var p = Process.Start(psi);
            p.ErrorDataReceived += (_, _) => { }; p.BeginErrorReadLine();
            var read = p.StandardOutput.ReadToEndAsync();
            if (!read.Wait(timeoutMs)) { try { p.Kill(); } catch { } return ""; }   // a stuck script must not freeze Unity
            p.WaitForExit(1000);
            return read.Result;
        }

        /// A screenshot of an area of the screen into dir: macOS — the usual area capture, Windows — the Snipping Tool (clipboard).
        public static void AreaShot(string dir, Action<string> done)
        {
            Directory.CreateDirectory(dir);
            var path = Path.GetFullPath(Path.Combine(dir, $"shot-{DateTime.Now:HHmmss}.png"));
            if (Mac)
            {
                var p = Process.Start(new ProcessStartInfo("/usr/sbin/screencapture", $"-i -x \"{path}\"") { UseShellExecute = false });
                UnityEditor.EditorApplication.CallbackFunction wait = null;
                wait = () => { if (p != null && !p.HasExited) return; UnityEditor.EditorApplication.update -= wait; if (File.Exists(path)) done(path); };
                UnityEditor.EditorApplication.update += wait;
            }
            else if (Windows)
            {
                var before = ClipboardVersion(); var t0 = UnityEditor.EditorApplication.timeSinceStartup;
                Application.OpenURL("ms-screenclip:");
                UnityEditor.EditorApplication.CallbackFunction poll = null;
                poll = () =>
                {
                    if (UnityEditor.EditorApplication.timeSinceStartup - t0 > 60) { UnityEditor.EditorApplication.update -= poll; return; }
                    if (ClipboardVersion() == before) return;
                    UnityEditor.EditorApplication.update -= poll;
                    foreach (var f in ClipboardFiles(dir).Where(IsImage)) done(f);
                };
                UnityEditor.EditorApplication.update += poll;
            }
        }

        /// The last part of a path, like Path.GetFileName but plain string work: on Windows Path.* throws on '|', '<', '"', a new line…
        /// (scene object refs, a teammate's paths, an agent's command text have them).
        public static string FileName(string path)
        {
            if (string.IsNullOrEmpty(path)) return path ?? "";
            return path.Substring(path.LastIndexOfAny(new[] { '/', '\\' }) + 1);
        }

        // by the name only (no Path call: on Windows it throws on '|', '<'… and an attached scene object "obj:…|…" has them)
        public static bool IsImage(string path)
        {
            if (string.IsNullOrEmpty(path) || path.StartsWith("obj:")) return false;
            int dot = path.LastIndexOf('.'); if (dot < 0 || dot < path.LastIndexOfAny(new[] { '/', '\\' })) return false;
            return new[] { ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".tif", ".tiff" }.Contains(path.Substring(dot).ToLowerInvariant());
        }
    }
}
