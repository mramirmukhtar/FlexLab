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
                s["type"] = "stdio"; s["command"] = mono; s["args"] = new JArray(exe, url); s["env"] = new JObject { ["MONO_PATH"] = lib };
                var t = o.ToString(Newtonsoft.Json.Formatting.None); return t.Substring(1, t.Length - 2);
            }
            catch (Exception e) { Debug.LogWarning("[live] FlexLab AI: tools go without the reload relay (" + e.Message + ")"); return entry; }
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
                var built = Path.GetFullPath(Path.Combine("Library", "FlexLabLive", "McpRelay-" + Hash(src + Application.unityVersion) + ".exe"));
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
            catch (Exception e) { Debug.LogWarning("[live] FlexLab AI: tools go without the reload relay (" + e.Message + ")"); }
            return exe != null;
        }

        static string Hash(string s) { using var sha = System.Security.Cryptography.SHA256.Create(); return BitConverter.ToString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(s))).Replace("-", "").Substring(0, 12); }
    }
}
