using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

namespace FlexLab.Live
{
    /// Rooms over the internet: the host runs a Cloudflare quick tunnel (`cloudflared tunnel --url http://127.0.0.1:<port>`,
    /// free, no account) and gets a room code like "abc-def-ghi.trycloudflare.com". Guests paste the code instead of an address
    /// and connect over wss (LiveNet + WsStream) from anywhere; nothing to install for them, the room key still guards entry.
    /// The code changes each time the tunnel starts. cloudflared itself is installed with one click (brew / winget).
    [InitializeOnLoad]
    public static class FlexTunnel
    {
        public static string Code { get => SessionState.GetString("FlexLab.Live.TunnelCode", ""); private set => SessionState.SetString("FlexLab.Live.TunnelCode", value ?? ""); }
        static int Pid { get => SessionState.GetInt("FlexLab.Live.TunnelPid", 0); set => SessionState.SetInt("FlexLab.Live.TunnelPid", value); }
        public static string Status { get; private set; } = "";
        public static bool Running => Pid != 0 && Alive(Pid);
        public static event Action Changed;
        static string url, failed;
        static double nextCheck, nextRead, readyAt, closedSince;
        static long logPos;
        // cloudflared logs into this file, not into a pipe to Unity: a script reload (entering Play) closes Unity's end of a pipe,
        // and cloudflared (Go) dies on its next log line — the room link would be gone and guests couldn't come back
        static string LogFile => Path.GetFullPath(Path.Combine("Library", "FlexLabLive", "tunnel.log"));
        static bool win => Application.platform == RuntimePlatform.WindowsEditor;

        static FlexTunnel()
        {
            EditorApplication.update += Tick;
            EditorApplication.quitting += Stop;
            if (Pid != 0 && !Alive(Pid)) { Pid = 0; Code = ""; }   // after a script reload: still running → keep its code
        }

        public static string Exe()
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Concat(win
                ? new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "cloudflared"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "cloudflared"),
                          Path.Combine(home, "AppData", "Local", "Microsoft", "WinGet", "Links") }
                : new[] { "/opt/homebrew/bin", "/usr/local/bin" });
            foreach (var d in dirs) { if (string.IsNullOrEmpty(d)) continue; var p = Path.Combine(d, win ? "cloudflared.exe" : "cloudflared"); if (File.Exists(p)) return p; }
            return null;
        }

        /// Open the tunnel to this room's port (host only). The code shows up in a few seconds.
        static string Sq(string a) => "'" + a.Replace("'", "'\\''") + "'";   // for sh: a path with an apostrophe ("Amir's Game") too
        public static void Start(int port)
        {
            if (Running) return;
            var exe = Exe();
            if (exe == null) { Status = "needs cloudflared — click Install"; Changed?.Invoke(); return; }
            Code = ""; url = failed = null; readyAt = 0; logPos = 0;
            Directory.CreateDirectory(Path.GetDirectoryName(LogFile));
            try { File.Delete(LogFile); } catch { }
            // no pipes at all: on macOS its console output goes to /dev/null (exec keeps the same pid, so Stop still kills it)
            var psi = win ? new ProcessStartInfo(exe, $"tunnel --no-autoupdate --logfile \"{LogFile}\" --url http://127.0.0.1:{port}")
                          : new ProcessStartInfo("/bin/sh", $"-c \"exec {Sq(exe)} tunnel --no-autoupdate --logfile {Sq(LogFile)} --url http://127.0.0.1:{port} >/dev/null 2>&1\"");
            psi.UseShellExecute = false; psi.CreateNoWindow = true;
            try
            {
                Pid = win ? LiveAgent.StartNoInherit(psi) : Process.Start(psi).Id;   // Windows: without Unity's handles (the game's ports)
                Status = "opening the room to the internet…"; Changed?.Invoke();
            }
            catch (Exception e) { Status = "cloudflared didn't start: " + e.Message; Changed?.Invoke(); }
        }

        public static void Stop()
        {
            if (Pid != 0) { try { Process.GetProcessById(Pid).Kill(); } catch { } }
            Pid = 0; Code = ""; Status = ""; Changed?.Invoke();
        }

        /// New lines of cloudflared's log (after a script reload it reads from the start again — fine).
        static void ReadLog()
        {
            try
            {
                using var f = new FileStream(LogFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (f.Length < logPos) logPos = 0;
                f.Position = logPos;
                var bytes = new byte[f.Length - logPos]; int n = f.Read(bytes, 0, bytes.Length);
                int end = Array.LastIndexOf(bytes, (byte)'\n', Math.Max(0, n - 1));
                if (n == 0 || end < 0) return;
                logPos += end + 1;
                foreach (var l in System.Text.Encoding.UTF8.GetString(bytes, 0, end + 1).Split('\n'))
                {
                    var m = Regex.Match(l, @"https://([a-z0-9-]+\.trycloudflare\.com)");
                    if (m.Success) url = m.Groups[1].Value;
                    // the link works only once the tunnel is registered at Cloudflare (+ a few seconds for DNS) — share it then, not earlier
                    if (l.Contains("Registered tunnel connection") && url != null && readyAt == 0) readyAt = EditorApplication.timeSinceStartup + 6;
                    else if (l.Contains("\"level\":\"error\"") || l.Contains("\"level\":\"fatal\"")) failed ??= Regex.Match(l, "\"message\":\"([^\"]*)").Groups[1].Value;
                }
            }
            catch { }   // not there yet
        }

        static void Tick()
        {
            var now = EditorApplication.timeSinceStartup;
            if (Pid != 0 && Code.Length == 0 && now >= nextRead)
            {
                nextRead = now + 0.5;
                ReadLog();
                if (url != null && readyAt > 0 && now >= readyAt) { Code = url; Status = ""; Changed?.Invoke(); }
                else if (failed != null) { Status = "the tunnel didn't open: " + failed; failed = null; Changed?.Invoke(); }
            }
            if (now < nextCheck) return;
            nextCheck = now + 5;
            if (Pid != 0 && !Alive(Pid)) { Pid = 0; Code = ""; Status = "the tunnel stopped — open it again"; Changed?.Invoke(); }
            // the room closed (not just a script reload, after which the room comes back by itself): close the tunnel too
            if (Pid != 0 && !LiveSession.Active) { if (closedSince == 0) closedSince = now; else if (now - closedSince > 15) Stop(); }
            else closedSince = 0;
        }

        static bool Alive(int pid) { try { return !Process.GetProcessById(pid).HasExited; } catch { return false; } }

        static System.Threading.Tasks.Task<string> installing;
        public static bool Installing => installing != null && !installing.IsCompleted;
        /// One click: Homebrew on macOS, winget on Windows.
        public static void Install()
        {
            if (Installing) return;
            ProcessStartInfo psi;
            if (win) psi = new ProcessStartInfo("winget", "install --id Cloudflare.cloudflared -e --accept-source-agreements --accept-package-agreements --silent");
            else
            {
                var brew = new[] { "/opt/homebrew/bin/brew", "/usr/local/bin/brew" }.FirstOrDefault(File.Exists);
                if (brew == null) { Status = "install Homebrew first (brew.sh), or cloudflared from developers.cloudflare.com"; Changed?.Invoke(); return; }
                psi = new ProcessStartInfo(brew, "install cloudflared");
                psi.EnvironmentVariables["HOMEBREW_NO_AUTO_UPDATE"] = "1";
            }
            psi.UseShellExecute = false; psi.CreateNoWindow = true; psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
            Status = "installing cloudflared…"; Changed?.Invoke();
            installing = System.Threading.Tasks.Task.Run(() =>
            {
                using var p = Process.Start(psi);
                var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(300000)) { try { p.Kill(); } catch { } return "cloudflared install didn't finish in 5 minutes"; }
                return Exe() != null ? "" : "cloudflared didn't install: " + (e.Result + o.Result).Trim().Split('\n').LastOrDefault();
            });
            installing.ContinueWith(t => { Status = t.IsFaulted ? "cloudflared didn't install" : t.Result; });
        }
    }
}
