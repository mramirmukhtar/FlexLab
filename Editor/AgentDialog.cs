using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace FlexLab.Live
{
    /// Unity's own modal dialogs ("Save the scene?", "Reload?", a script's DisplayDialog): while one is open Unity's main thread waits
    /// in it, so every other tool waits too. This reads it from the server's thread — its title, text and buttons — and presses a
    /// button only when the agent names one. macOS: through the editor's own AppKit objects (in-process: no Accessibility permission
    /// needed). Windows: the editor's own dialog windows through Win32 (in-process too). Elsewhere it says it can't.
    static class AgentDialog
    {
        public const string Description =
            "Unity's open modal dialog (\"Save changes?\", \"Reload scene?\", a script's DisplayDialog): while one is open Unity waits in it and every " +
            "other tool waits too. Without arguments it reads the dialog: its title, text and buttons. `press` (a button's text, as read) presses that " +
            "button — only when you know which answer the person wants (theirs to decide: \"Don't Save\" loses their work — ask when unsure). " +
            "When it can't read one it says so, and you ask the person to close the dialog.";
        public static JObject Props => new JObject
        {
            ["press"] = new JObject { ["type"] = "string", ["description"] = "the button's text, exactly as `dialog` read it (case doesn't matter)" },
        };

        public sealed class Dialog { public string title; public List<string> texts = new(); public List<(string title, IntPtr button)> buttons = new(); }

        static bool Mac => Application.platform == RuntimePlatform.OSXEditor;
        static bool Win => Application.platform == RuntimePlatform.WindowsEditor;
        public static bool Supported => Mac || Win;

        // macOS: AppKit on the main dispatch queue (served inside the modal loop). Windows: Win32 from this thread (the dialog's own
        // message loop answers WM_GETTEXT; the click is posted).
        static Dialog ReadAny(int ms = 3000) => Mac ? OnMain(Read, ms) : WinRead();
        // the button is found again at the press, in the same step: a pointer from an earlier read may be gone (the person answered)
        static bool PressAny(string title)
        {
            if (Mac) return OnMain(() => { var b = Find(Read(), title); if (b == IntPtr.Zero) return false; Press(b); return true; });
            var w = Find(WinRead(), title); if (w == IntPtr.Zero) return false; WinPress(w); return true;
        }
        static IntPtr Find(Dialog d, string title) => d?.buttons.FirstOrDefault(b => string.Equals(b.title, title, StringComparison.OrdinalIgnoreCase)).button ?? IntPtr.Zero;

        /// The tool: read, or press. Runs on the server's thread (the main thread is the one waiting in the dialog).
        public static (string text, bool error) Call(JObject a)
        {
            if (!Supported) return ("Reading Unity's dialogs works on macOS and Windows only. Ask the person to look at the Unity window and answer the dialog.", true);
            Dialog d;
            try { d = ReadAny(); }
            catch (Exception e) { return ("couldn't read the dialog: " + e.Message + " — ask the person to look at the Unity window.", true); }
            if (d == null) return ("No modal dialog is open in Unity.", false);
            var press = ((string)a?["press"])?.Trim();
            if (d.buttons.Count == 0) return (Describe(d) + "\n\nIts buttons can't be read here — ask the person to answer it in the Unity window.", false);
            if (string.IsNullOrEmpty(press)) return (Describe(d) + "\n\nTo answer it: dialog {press:\"<button>\"} — only when you know the person's answer.", false);
            var hit = d.buttons.FirstOrDefault(b => string.Equals(b.title, press, StringComparison.OrdinalIgnoreCase));
            if (hit.button == IntPtr.Zero) return ($"no button \"{press}\" — the buttons: {string.Join(", ", d.buttons.Select(b => "\"" + b.title + "\""))}", true);
            bool pressed; try { pressed = PressAny(hit.title); } catch (Exception e) { return ("couldn't press it: " + e.Message, true); }
            if (!pressed) return ("the dialog changed or closed before the press — read it again with `dialog`", true);
            for (int i = 0; i < 20; i++)
            {
                System.Threading.Thread.Sleep(100);
                Dialog now; try { now = ReadAny(500); } catch { continue; }   // closed: the main thread may be busy with what the answer started
                if (now == null) return ($"pressed \"{hit.title}\" — the dialog is closed", false);
            }
            return ($"pressed \"{hit.title}\"; a dialog is still open — read it again with `dialog`", false);
        }

        /// The open dialog as text, or null. For the "Unity isn't answering" reply.
        /// One read at a time, shared for a second: while Unity's main thread is held, every waiting call asks, and a read blocks
        /// its thread up to 1.5 s — many at once starved the thread pool (hooks then waited seconds for a thread).
        public static string Peek()
        {
            if (!Supported) return null;
            if (System.Diagnostics.Stopwatch.GetTimestamp() - peekedAt < System.Diagnostics.Stopwatch.Frequency || System.Threading.Interlocked.Exchange(ref peeking, 1) == 1) return peeked;
            try { var d = ReadAny(1500); peeked = d == null ? null : Describe(d); } catch { peeked = null; }
            finally { peekedAt = System.Diagnostics.Stopwatch.GetTimestamp(); System.Threading.Interlocked.Exchange(ref peeking, 0); }
            return peeked;
        }
        static volatile string peeked; static long peekedAt; static int peeking;

        public static string Describe(Dialog d)
        {
            var sb = new StringBuilder("A dialog is open in Unity");
            if (!string.IsNullOrWhiteSpace(d.title)) sb.Append($" — window \"{d.title}\"");
            sb.Append(":\n");
            foreach (var t in d.texts) sb.Append(t).Append('\n');
            sb.Append("buttons: ").Append(string.Join(", ", d.buttons.Select(b => "\"" + b.title + "\"")));
            return sb.ToString();
        }

        // ── macOS: the Objective-C runtime of the editor's own process ──
        const string Objc = "/usr/lib/libobjc.A.dylib";
        [DllImport(Objc)] static extern IntPtr objc_getClass(string name);
        [DllImport(Objc)] static extern IntPtr sel_registerName(string name);
        [DllImport(Objc, EntryPoint = "objc_msgSend")] static extern IntPtr Send(IntPtr self, IntPtr sel);
        [DllImport(Objc, EntryPoint = "objc_msgSend")] static extern IntPtr Send(IntPtr self, IntPtr sel, IntPtr a);
        [DllImport(Objc, EntryPoint = "objc_msgSend")] static extern IntPtr Send(IntPtr self, IntPtr sel, ulong a);
        [DllImport(Objc, EntryPoint = "objc_msgSend")] static extern bool SendBool(IntPtr self, IntPtr sel, IntPtr a);
        [DllImport(Objc, EntryPoint = "objc_msgSend")] static extern ulong SendU(IntPtr self, IntPtr sel);

        static IntPtr S(string s) => sel_registerName(s);
        static IntPtr C(string s) => objc_getClass(s);

        static string Str(IntPtr ns)
        {
            if (ns == IntPtr.Zero) return null;
            var p = Send(ns, S("UTF8String"));
            if (p == IntPtr.Zero) return null;
            int n = 0; while (Marshal.ReadByte(p, n) != 0) n++;
            var bytes = new byte[n]; Marshal.Copy(p, bytes, 0, n);
            return Encoding.UTF8.GetString(bytes);
        }

        static bool Is(IntPtr obj, string cls) => SendBool(obj, S("isKindOfClass:"), C(cls));

        /// [NSApp modalWindow] — the window a modal session runs for (NSAlert.runModal: Unity's DisplayDialog) — or null.
        static Dialog Read()
        {
            var app = Send(C("NSApplication"), S("sharedApplication"));
            var win = app == IntPtr.Zero ? IntPtr.Zero : Send(app, S("modalWindow"));
            if (win == IntPtr.Zero) return null;
            var d = new Dialog { title = Str(Send(win, S("title"))) };
            Walk(Send(win, S("contentView")), d, 0);
            return d;
        }

        static void Walk(IntPtr view, Dialog d, int depth)
        {
            if (view == IntPtr.Zero || depth > 12) return;
            if (SendBool(view, S("isHidden"), IntPtr.Zero)) return;
            if (Is(view, "NSButton"))
            {
                var t = Str(Send(view, S("title")));
                if (!string.IsNullOrWhiteSpace(t)) d.buttons.Add((t, view));
                return;
            }
            if (Is(view, "NSTextField") || Is(view, "NSTextView"))
            {
                var t = Str(Send(view, S(Is(view, "NSTextView") ? "string" : "stringValue")));
                if (!string.IsNullOrWhiteSpace(t)) d.texts.Add(t.Trim());
                return;
            }
            var subs = Send(view, S("subviews"));
            ulong n = subs == IntPtr.Zero ? 0 : SendU(subs, S("count"));
            for (ulong i = 0; i < n; i++) Walk(Send(subs, S("objectAtIndex:"), i), d, depth + 1);
        }

        static void Press(IntPtr button) => Send(button, S("performClick:"), IntPtr.Zero);

        // AppKit belongs to the main thread: called from another while a modal session runs, it waits until the dialog closes. The main
        // dispatch queue is served inside the modal loop, so the work goes there; the caller waits at most `ms`.
        [DllImport("/usr/lib/libSystem.dylib")] static extern IntPtr dlopen(string path, int mode);
        [DllImport("/usr/lib/libSystem.dylib")] static extern IntPtr dlsym(IntPtr handle, string name);
        [DllImport("/usr/lib/libSystem.dylib")] static extern void dispatch_async_f(IntPtr queue, IntPtr context, Work work);
        delegate void Work(IntPtr context);
        static readonly Work work = Run;   // kept: native code holds it
        static IntPtr mainQueue;
        static readonly System.Collections.Concurrent.ConcurrentDictionary<long, Action> jobs = new();
        static long next;

        static void Run(IntPtr context) { System.Threading.Interlocked.Decrement(ref queued); if (jobs.TryRemove(context.ToInt64(), out var job)) job(); }

        // A queued job calls back into this domain's code. A script reload unloads that code, and a job still queued then (its caller
        // gave up waiting while Unity was busy — "Unity isn't answering" asks every second) ran into freed code and crashed Unity
        // (SIGSEGV in mono, called from libdispatch). So nothing is queued once a reload begins, and the reload first runs every job
        // still in the queue, here, while this domain's code is still loaded.
        static readonly object gate = new();
        static bool reloading;
        static int queued;

        [UnityEditor.InitializeOnLoadMethod]
        static void HookReload() { if (Mac) UnityEditor.AssemblyReloadEvents.beforeAssemblyReload += Drain; }

        [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")] static extern int CFRunLoopRunInMode(IntPtr mode, double seconds, byte returnAfterSourceHandled);

        static void Drain()
        {
            lock (gate) reloading = true;
            UnityEditor.EditorApplication.delayCall += () => { lock (gate) reloading = false; };   // runs only if the reload didn't happen
            if (System.Threading.Volatile.Read(ref queued) <= 0) return;
            var mode = Marshal.ReadIntPtr(dlsym(dlopen("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", 1), "kCFRunLoopDefaultMode"));
            var until = DateTime.UtcNow.AddSeconds(2);
            while (System.Threading.Volatile.Read(ref queued) > 0 && DateTime.UtcNow < until) CFRunLoopRunInMode(mode, 0.01, 1);
            if (queued > 0) FlexLog.LogWarning($"[FlexLab] {queued} dialog read(s) still queued at a script reload");
        }

        static T OnMain<T>(Func<T> f, int ms = 3000)
        {
            if (mainQueue == IntPtr.Zero) mainQueue = dlsym(dlopen("/usr/lib/libSystem.dylib", 1), "_dispatch_main_q");
            if (mainQueue == IntPtr.Zero) throw new Exception("no main dispatch queue");
            T result = default; Exception error = null;
            using var done = new System.Threading.ManualResetEventSlim();
            var id = System.Threading.Interlocked.Increment(ref next);
            jobs[id] = () => { try { result = f(); } catch (Exception e) { error = e; } finally { try { done.Set(); } catch { } } };
            lock (gate)
            {
                if (reloading) { jobs.TryRemove(id, out _); throw new TimeoutException("Unity is reloading scripts"); }
                System.Threading.Interlocked.Increment(ref queued);
                dispatch_async_f(mainQueue, new IntPtr(id), work);
            }
            if (!done.Wait(ms)) { jobs.TryRemove(id, out _); throw new TimeoutException("Unity's main thread didn't answer"); }
            if (error != null) throw error;
            return result;
        }
    
        // ── Windows: the editor process's own visible dialog windows (class #32770: Unity's DisplayDialog, MessageBox) ──
        delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc f, IntPtr l);
        [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr parent, EnumProc f, IntPtr l);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr hwnd, StringBuilder s, int max);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint msg, IntPtr w, StringBuilder l, uint flags, uint ms, out IntPtr result);
        [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] static extern int GetDlgCtrlID(IntPtr hwnd);
        [DllImport("user32.dll")] static extern IntPtr GetParent(IntPtr hwnd);
        const uint WM_GETTEXT = 0x000D, WM_COMMAND = 0x0111, SMTO_ABORTIFHUNG = 0x0002;

        static string WinClass(IntPtr h) { var sb = new StringBuilder(256); GetClassName(h, sb, sb.Capacity); return sb.ToString(); }
        static string WinText(IntPtr h)
        {
            var sb = new StringBuilder(2048);
            return SendMessageTimeout(h, WM_GETTEXT, (IntPtr)sb.Capacity, sb, SMTO_ABORTIFHUNG, 1000, out _) == IntPtr.Zero ? "" : sb.ToString();
        }

        static Dialog WinRead()
        {
            uint me = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
            IntPtr found = IntPtr.Zero;
            EnumWindows((h, _) =>
            {
                GetWindowThreadProcessId(h, out var pid);
                if (pid == me && IsWindowVisible(h) && WinClass(h) == "#32770") { found = h; return false; }
                return true;
            }, IntPtr.Zero);
            if (found == IntPtr.Zero) return null;
            var d = new Dialog { title = WinText(found) };
            EnumChildWindows(found, (h, _) =>
            {
                if (!IsWindowVisible(h)) return true;
                var cls = WinClass(h); var t = WinText(h).Trim();
                if (t.Length == 0) return true;
                if (cls == "Button") d.buttons.Add((t.Replace("&&", "\u0001").Replace("&", "").Replace("\u0001", "&"), h));
                else if (cls == "Static" || cls == "Edit" || cls == "RichEdit20W") d.texts.Add(t);
                return true;
            }, IntPtr.Zero);
            return d;
        }

        /// The button's click as its dialog gets it (WM_COMMAND / BN_CLICKED to the parent): no focus or mouse needed.
        static void WinPress(IntPtr button) => PostMessage(GetParent(button), WM_COMMAND, (IntPtr)(GetDlgCtrlID(button) & 0xFFFF), button);
    }
}
