using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace FlexLab.Live
{
    /// What FlexLab needs besides itself, checked when Unity starts: the Unity CLI (FlexLab AI changes the open scene through
    /// it), the com.unity.pipeline package (the CLI's door into this editor) — both installed with one click; Claude Code (for
    /// FlexLab AI) — a link. Missing things show in FlexLab; the first time also a question.
    [InitializeOnLoad]
    public static class FlexSetup
    {
        public const string PipelinePackage = "com.unity.pipeline", PipelineVersion = "1.0.0";
        public static event Action Changed;
        public static string Note { get; private set; } = "";
        static Task<string> installing;
        static bool win => Application.platform == RuntimePlatform.WindowsEditor;
        static readonly string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        static FlexSetup()
        {
            if (Application.isBatchMode) return;
            EditorApplication.update += Tick;
        }

        public static bool HasPipeline
        {
            get
            {
                if (Directory.Exists(Path.Combine("Packages", PipelinePackage))) return true;
                try { return File.ReadAllText(Path.Combine("Packages", "manifest.json")).Contains("\"" + PipelinePackage + "\""); } catch { return true; }
            }
        }
        /// An older com.unity.pipeline (0.x): FlexLab's CLI commands need 1.0.0+ (they are left out below it, the project still compiles).
        public static bool OldPipeline
        {
            get
            {
                try
                {
                    var v = (string)Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(Path.Combine("Packages", "manifest.json")))["dependencies"]?[PipelinePackage];
                    return v != null && System.Text.RegularExpressions.Regex.IsMatch(v, @"^0\.");
                }
                catch { return false; }
            }
        }
        public static string UnityCli
        {
            get
            {
                var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
                    .Concat(new[] { Path.Combine(home, ".unity", "bin"), Path.Combine(home, ".local", "bin"), "/usr/local/bin", "/opt/homebrew/bin" });
                foreach (var d in dirs) { if (string.IsNullOrEmpty(d)) continue; var p = Path.Combine(d, win ? "unity.exe" : "unity"); if (File.Exists(p)) return p; }
                return null;
            }
        }
        public static bool HasClaude => !string.IsNullOrEmpty(LiveAgent.ClaudePath);

        /// "Unity CLI, com.unity.pipeline" — what can be installed with one click and is missing.
        public static List<string> Missing()
        {
            var l = new List<string>();
            if (UnityCli == null) l.Add("Unity CLI");
            if (!HasPipeline) l.Add(PipelinePackage);
            else if (OldPipeline) l.Add(PipelinePackage + " " + PipelineVersion + " (yours is older)");
            return l;
        }
        public static bool Busy => installing != null;
        /// The same, checked every few seconds (for windows that draw often); Claude Code too.
        public static List<string> Now { get; private set; } = new();
        public static bool ClaudeMissing { get; private set; }
        static double checkedAt;

        static double askAt = EditorApplication.timeSinceStartup + 8;
        static void Tick()
        {
            if (EditorApplication.timeSinceStartup - checkedAt > 5)
            {
                checkedAt = EditorApplication.timeSinceStartup;
                var m = Missing(); var c = !HasClaude;
                if (string.Join(",", m) != string.Join(",", Now) || c != ClaudeMissing) { Now = m; ClaudeMissing = c; Changed?.Invoke(); }
            }
            if (installing != null && installing.IsCompleted)
            {
                Note = installing.IsFaulted ? "couldn't install: " + installing.Exception?.InnerException?.Message : installing.Result;
                installing = null; Debug.Log("[flexlab] " + Note); Changed?.Invoke();
            }
            if (askAt <= 0 || EditorApplication.timeSinceStartup < askAt) return;
            askAt = 0;
            if (SessionState.GetBool("FlexLab.Live.SetupAsked", false)) return;   // once per Unity start
            SessionState.SetBool("FlexLab.Live.SetupAsked", true);
            var miss = Missing();
            if (miss.Count == 0 || EditorPrefs.GetBool("FlexLab.Live.SetupNever." + Application.productName, false)) return;
            int a = EditorUtility.DisplayDialogComplex("FlexLab", $"FlexLab AI needs {string.Join(" and ", miss)} to change the open scene. Install now? (about a minute)", "Install", "Later", "Don't ask again");
            if (a == 0) Install();
            else if (a == 2) EditorPrefs.SetBool("FlexLab.Live.SetupNever." + Application.productName, true);
        }

        /// Install what is missing: the package through Package Manager, the CLI with Unity's own installer.
        public static void Install()
        {
            if (Busy) return;
            if (!HasPipeline || OldPipeline) { Client.Add(PipelinePackage + "@" + PipelineVersion); Note = (HasPipeline ? "updating " : "adding ") + PipelinePackage + "…"; }
            if (UnityCli == null)
            {
                Note = "installing the Unity CLI…";
                var psi = win
                    ? new ProcessStartInfo("powershell", "-NoProfile -ExecutionPolicy Bypass -Command \"irm https://unity.com/install.ps1 | iex\"")
                    : new ProcessStartInfo("/bin/bash", "-c \"curl -fsSL https://unity.com/install.sh | bash\"");
                psi.UseShellExecute = false; psi.CreateNoWindow = true; psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
                if (!win) psi.EnvironmentVariables["PATH"] = (Environment.GetEnvironmentVariable("PATH") ?? "") + ":/usr/bin:/bin:/usr/local/bin:/opt/homebrew/bin";
                installing = Task.Run(() =>
                {
                    using var p = Process.Start(psi);
                    var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
                    if (!p.WaitForExit(300000)) { try { p.Kill(); } catch { } return "the Unity CLI installer didn't finish in 5 minutes"; }
                    if (UnityCli != null) return "Unity CLI installed";
                    var err = (e.Result + o.Result).Trim().Split('\n').LastOrDefault() ?? "";
                    return "the Unity CLI didn't install: " + err;
                });
            }
            Changed?.Invoke();
        }
    }
}
