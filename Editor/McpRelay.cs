using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace FlexLab.Live
{
    /// The relay between a chat's Claude Code and FlexLab's tools (McpRelay~/McpRelay.cs): while Unity reloads scripts FlexLab's
    /// server is down for a few seconds, and a tool call then would fail; through the relay it waits and goes through.
    /// Runs on the Mono inside the Unity install (no new dependency), built once; if anything is missing the chat keeps the direct address.
    static class McpRelay
    {
        static string mono, lib, exe; static bool tried;

        /// "flexlab":{type:http,url,…} → the same server through the relay (stdio); unchanged when the relay isn't available.
        public static string Wrap(string entry)
        {
            if (string.IsNullOrEmpty(entry) || !Ready()) return entry;
            try
            {
                var o = JObject.Parse("{" + entry + "}"); var s = (JObject)o["flexlab"];
                var url = (string)s["url"]; s.Remove("url");
                s["type"] = "stdio"; s["command"] = mono; s["args"] = new JArray(exe, url, Config); s["env"] = new JObject { ["MONO_PATH"] = lib };
                var t = o.ToString(Newtonsoft.Json.Formatting.None); return t.Substring(1, t.Length - 2);
            }
            catch (Exception e) { FlexLog.LogWarning("[live] FlexLab AI: tools go without the reload relay (" + e.Message + ")"); return entry; }
        }

        /// The relay as a stdio server for an outside client's config (Claude Desktop, Cursor, Codex): command, its arguments and
        /// MONO_PATH; null when the relay isn't available here.
        public static (string command, string[] args, string monoPath)? Stdio(string url) => Ready() ? (mono, new[] { exe, url, Config }, lib) : null;

        // the project's address file: a relay follows FlexLab's port through it when the port moves
        static string Config => Path.GetFullPath(Path.Combine("Library", "FlexLabLive", "mcp.json"));

        const string FrontPid = "FlexLab.Front.Pid", FrontPort = "FlexLab.Front.Port", FrontInner = "FlexLab.Front.Inner", FrontExe = "FlexLab.Front.Exe";

        /// FlexLab's front for this editor (McpRelay~ --front): it holds the public tools address over script reloads and passes
        /// requests on to the server here, which listens on an inner port behind it. `listen(port)` starts the server here on a port,
        /// `stop()` stops it. The public port, or 0 when there is no front (the server then takes the public port itself).
        public static int Front(System.Collections.Generic.IEnumerable<int> ports, Func<int, bool> listen, Action stop)
        {
            // the front started before this script reload: still running the same build → back behind it on the same inner port
            int pid = SessionState.GetInt(FrontPid, 0), pub = SessionState.GetInt(FrontPort, 0), inner = SessionState.GetInt(FrontInner, 0);
            if (pid > 0 && Alive(pid) && SessionState.GetString(FrontExe, "") == Built() && listen(inner)) return pub;
            if (pid > 0) { try { using var old = Process.GetProcessById(pid); old.Kill(); old.WaitForExit(2000); } catch { } SessionState.EraseInt(FrontPid); }
            if (!Ready()) return 0;
            inner = FreePort();
            if (inner == 0 || !listen(inner)) return 0;
            // the front left by this project's last editor, which FlexLab force-quit after it froze (McpRelay~: Reopen): taken over,
            // so every agent keeps the same address and the calls waiting in it go on here
            var first = ports.FirstOrDefault();
            if (first > 0 && Get(first, $"/flexlab-front/adopt/{Process.GetCurrentProcess().Id}/{inner}", 3000) is string took && took.StartsWith("adopted "))
            {
                var t = took.Split(new[] { ' ' }, 3);
                SessionState.SetInt(FrontPid, int.Parse(t[1])); SessionState.SetInt(FrontPort, first); SessionState.SetInt(FrontInner, inner); SessionState.SetString(FrontExe, t.Length > 2 ? t[2].Trim() : "");
                FlexLog.Log("[live] FlexLab: Unity was restarted after it froze — the tools front on port " + first + " goes on with this editor");
                return first;
            }
            foreach (var p in ports.Take(5))
            {
                // a port another program holds is passed over at once (the front would try it for 4 s while Unity waits); only the
                // port of the front just ended here gets that time to be let go
                if (p != pub && !PortFree(p)) continue;
                try
                {
                    var psi = new ProcessStartInfo(mono, $"\"{exe}\" --front {p} {inner} {Process.GetCurrentProcess().Id}") { UseShellExecute = false, CreateNoWindow = true };
                    psi.EnvironmentVariables["MONO_PATH"] = lib;
                    // Windows: without Unity's handles — it lives as long as Unity and would keep the game's ports
                    var proc = Application.platform == RuntimePlatform.WindowsEditor ? Process.GetProcessById(LiveAgent.StartNoInherit(psi)) : Process.Start(psi);
                    for (var until = DateTime.UtcNow.AddSeconds(6); DateTime.UtcNow < until && !proc.HasExited; System.Threading.Thread.Sleep(100))
                        if (Says(p, "flexlab-front " + Process.GetCurrentProcess().Id))
                        {
                            SessionState.SetInt(FrontPid, proc.Id); SessionState.SetInt(FrontPort, p); SessionState.SetInt(FrontInner, inner); SessionState.SetString(FrontExe, exe);
                            return p;
                        }
                    if (!proc.HasExited) proc.Kill();   // the port is someone else's: the next one
                }
                catch (Exception e) { FlexLog.LogWarning("[live] FlexLab AI: tools front didn't start (" + e.Message + ")"); break; }
            }
            stop();
            return 0;
        }

        /// The public port of this editor's front while it runs (FlexLab AI's own window is served from it), else 0.
        public static int RunningPort { get { int pid = SessionState.GetInt(FrontPid, 0); return pid > 0 && Alive(pid) ? SessionState.GetInt(FrontPort, 0) : 0; } }

        static bool Alive(int pid) { try { using var p = Process.GetProcessById(pid); return !p.HasExited; } catch { return false; } }

        static bool PortFree(int port)
        {
            try
            {   // with ReuseAddress off Windows: connections of an earlier run still closing (TIME_WAIT) don't count as taken
                var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, port);
                if (Application.platform != RuntimePlatform.WindowsEditor) l.Server.SetSocketOption(System.Net.Sockets.SocketOptionLevel.Socket, System.Net.Sockets.SocketOptionName.ReuseAddress, true);
                l.Start(); l.Stop(); return true;
            }
            catch { return false; }
        }

        static int FreePort()
        {
            try { var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); l.Start(); var p = ((System.Net.IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p; }
            catch { return 0; }
        }

        static bool Says(int port, string what) => Get(port, "/flexlab-front")?.EndsWith(what) == true;

        // a GET to a local port: the answer's body, or null
        static string Get(int port, string path, int readMs = 500)
        {
            try
            {
                using var tcp = new System.Net.Sockets.TcpClient();
                if (!tcp.ConnectAsync("127.0.0.1", port).Wait(300)) return null;
                tcp.ReceiveTimeout = readMs;
                var s = tcp.GetStream();
                var req = System.Text.Encoding.ASCII.GetBytes($"GET {path} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nConnection: close\r\n\r\n");
                s.Write(req, 0, req.Length);
                var all = new System.IO.MemoryStream(); var buf = new byte[1024]; int n;
                while ((n = s.Read(buf, 0, buf.Length)) > 0) all.Write(buf, 0, n);
                var text = System.Text.Encoding.UTF8.GetString(all.ToArray());
                var at = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                return at < 0 ? null : text.Substring(at + 4);
            }
            catch { return null; }
        }

        /// Where this FlexLab version's relay is built (cheap: no build, no start).
        static string Built()
        {
            try { return Path.GetFullPath(Path.Combine("Library", "FlexLabLive", "McpRelay-" + Hash(File.ReadAllText(Path.Combine(Hot.HotReload.PackageDir(), "Editor", "McpRelay~", "McpRelay.cs")) + Application.unityVersion) + ".exe")); }
            catch { return null; }
        }

        static bool Ready()
        {
            if (tried) return exe != null;
            tried = true;
            try
            {
                var c = EditorApplication.applicationContentsPath;
                bool win = Application.platform == RuntimePlatform.WindowsEditor;
                var os = win ? "win32" : Application.platform == RuntimePlatform.OSXEditor ? "macos" : "linux";
                foreach (var root in new[] { Path.Combine(c, "Resources", "Scripting", "MonoBleedingEdge"), Path.Combine(c, "MonoBleedingEdge") })
                {
                    var m = Path.Combine(root, "bin", win ? "mono.exe" : "mono"); var l = Path.Combine(root, "lib", "mono", "unityjit-" + os);
                    if (File.Exists(m) && File.Exists(Path.Combine(l, "mscorlib.dll"))) { mono = m; lib = l; break; }
                }
                if (mono == null) throw new Exception("no Mono in the Unity install");
                var src = File.ReadAllText(Path.Combine(Hot.HotReload.PackageDir(), "Editor", "McpRelay~", "McpRelay.cs"));
                var built = Built();
                if (!File.Exists(built))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(built));
                    Hot.Roslyn.Load();
                    var refs = new[] { "mscorlib.dll", "System.dll", "System.Core.dll", "System.Web.Extensions.dll" }.Select(n => Path.Combine(lib, n)).ToArray();
                    var err = Hot.Roslyn.Build(src, refs, built, "McpRelay", exe: true);
                    if (err != null) throw new Exception(err);
                }
                // it must really start here (Unity's Mono outside the editor): "ok" on --ping, else the chat keeps the direct address
                var psi = new ProcessStartInfo(mono, "\"" + built + "\" --ping") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
                psi.EnvironmentVariables["MONO_PATH"] = lib;
                using var p = Process.Start(psi);
                var said = p.StandardOutput.ReadToEndAsync();
                if (!p.WaitForExit(5000) || said.Result.Trim() != "ok") throw new Exception("it didn't start");
                exe = built;
            }
            catch (Exception e) { FlexLog.LogWarning("[live] FlexLab AI: tools go without the reload relay (" + e.Message + ")"); }
            return exe != null;
        }

        static string Hash(string s) { using var sha = System.Security.Cryptography.SHA256.Create(); return BitConverter.ToString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(s))).Replace("-", "").Substring(0, 12); }
    }
}
