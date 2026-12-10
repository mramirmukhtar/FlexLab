using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using UnityEditor;
using UnityEngine;

namespace FlexLab.Live
{
    /// Unity's Console from any thread. Debug.Log* off the main thread can crash the editor: Unity registers a temporary
    /// allocator for every thread that logs, and with its table already full one warning from a timer thread was a SIGSEGV
    /// (Dear-Passanger, 2026-12-10). So a message from another thread waits for the main thread (its next editor update, a
    /// script reload, quitting), and is also written at once to Library/FlexLabLive/background.log: if the main thread never
    /// comes back, it is still on disk.
    public static class FlexLog
    {
        static volatile int main = -1;   // the main thread, once known; until then every message waits (no guessing)
        static readonly ConcurrentQueue<(LogType type, object message, Exception e, UnityEngine.Object context)> later = new();
        static int waiting;
        const int MaxWaiting = 500;   // the main thread may be stopped for long: messages past this are dropped
        const string FileRel = "Library/FlexLabLive/background.log";
        static readonly string file = Path.GetFullPath(FileRel);   // resolved now: Unity's current folder is the project
        static readonly object fileLock = new();

        [InitializeOnLoadMethod]
        static void Init()
        {
            main = Thread.CurrentThread.ManagedThreadId;
            EditorApplication.update -= Drain; EditorApplication.update += Drain;
            AssemblyReloadEvents.beforeAssemblyReload -= Drain; AssemblyReloadEvents.beforeAssemblyReload += Drain;
            EditorApplication.quitting -= Drain; EditorApplication.quitting += Drain;
            Drain();
        }
        static bool OnMain => main >= 0 && Thread.CurrentThread.ManagedThreadId == main;

        /// True while a message from another thread is written on the main thread: Application.logMessageReceived never got those
        /// before (Unity calls it for the main thread's messages only), so its listeners skip them.
        public static bool Replaying { get; private set; }
        static void Drain()
        {
            if (!OnMain) return;
            while (later.TryDequeue(out var m))
            {
                Interlocked.Decrement(ref waiting);
                Replaying = true;
                try { Write(m.type, m.message, m.e, m.context); } catch { }
                finally { Replaying = false; }
            }
        }
        [HideInCallstack]
        static void Write(LogType type, object message, Exception e, UnityEngine.Object context)
        {
            if (e != null) Debug.LogException(e, context);
            else if (type == LogType.Warning) Debug.LogWarning(message, context);
            else if (type == LogType.Error) Debug.LogError(message, context);
            else Debug.Log(message, context);
        }
        [HideInCallstack]
        static void Say(LogType type, object message, Exception e, UnityEngine.Object context)
        {
            if (OnMain) { Write(type, message, e, context); return; }
            ToFile(type, e != null ? e.ToString() : message?.ToString());
            if (Interlocked.Increment(ref waiting) > MaxWaiting) { Interlocked.Decrement(ref waiting); return; }
            later.Enqueue((type, message, e, context));
        }
        // plain file writes: safe on any thread (no Unity API)
        static void ToFile(LogType type, string text)
        {
            try
            {
                lock (fileLock)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(file));
                    if (File.Exists(file) && new FileInfo(file).Length > 512 * 1024) File.Delete(file);
                    File.AppendAllText(file, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {type}: {text}\n");
                }
            }
            catch { }
        }

        [HideInCallstack] public static void Log(object message) => Say(LogType.Log, message, null, null);
        [HideInCallstack] public static void Log(object message, UnityEngine.Object context) => Say(LogType.Log, message, null, context);
        [HideInCallstack] public static void LogWarning(object message) => Say(LogType.Warning, message, null, null);
        [HideInCallstack] public static void LogWarning(object message, UnityEngine.Object context) => Say(LogType.Warning, message, null, context);
        [HideInCallstack] public static void LogError(object message) => Say(LogType.Error, message, null, null);
        [HideInCallstack] public static void LogError(object message, UnityEngine.Object context) => Say(LogType.Error, message, null, context);
        [HideInCallstack] public static void LogException(Exception e) => Say(LogType.Exception, null, e, null);
        [HideInCallstack] public static void LogException(Exception e, UnityEngine.Object context) => Say(LogType.Exception, null, e, context);
    }
}
