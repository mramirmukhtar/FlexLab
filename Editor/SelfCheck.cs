using System;
using System.IO;
using System.Linq;
using System.Text;
using FlexLab.Live.Hot;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace FlexLab.Live
{
    /// FlexLab self-check in your own project (Windows and Mac): the "Check that everything works" button in the FlexLab window.
    /// In a temporary scene and folder it walks the path of a new mechanic: Play → method edit, new field, new method, new class →
    /// check in the game → frames are running → "keep after Play". At the end it cleans up and reopens the previous scene.
    /// Result: a window and Library/FlexLabLive/selfcheck.txt. Without a window: -executeMethod FlexLab.Live.SelfCheck.RunBatch (exit code 0/1).
    [InitializeOnLoad]
    public static class SelfCheck
    {
        const string K = "FlexLab.SelfCheck.Step", Dir = "Assets/__FlexLabSelfCheck", Scene = Dir + "/SelfCheck.unity", Probe = Dir + "/FlexSelfCheckProbe.cs";
        const string Report = "Library/FlexLabLive/selfcheck.txt";
        static double t0; static System.Threading.Tasks.Task<string> run;
        static System.Threading.Tasks.Task<System.Collections.Generic.List<(bool ok, string text)>> setup;

        const string V1 = "using UnityEngine;\npublic class FlexSelfCheckProbe : MonoBehaviour { public int a = 1; public int Value() => a; }\n";
        const string V2 = "using UnityEngine;\npublic class FlexSelfCheckProbe : MonoBehaviour { public int a = 1; public int b = 5; public int Value() => a * 10; public int Sum() => a + b; }\n" +
                          "public class FlexSelfCheckNew : MonoBehaviour { public int x = 3; }\n";

        public static void Run()
        {
            if (EditorApplication.isPlaying) { EditorUtility.DisplayDialog("FlexLab", "Exit Play and run the check again.", "OK"); return; }
            if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
            Start();
        }

        public static void RunBatch() { SessionState.SetBool("FlexLab.SelfCheck.Batch", true); Start(); }

        /// The self-check started by FlexLab itself (after an install or update, after a failed compile is fixed): no window;
        /// the FlexLab window shows a line only when it fails.
        public static void RunQuiet() { SessionState.SetBool(Quiet, true); Start(); }
        const string Quiet = "FlexLab.SelfCheck.Quiet";

        static void Start()
        {
            SessionState.SetString("FlexLab.SelfCheck.Prev", EditorSceneManager.GetActiveScene().path);
            SessionState.SetString("FlexLab.SelfCheck.Log", "");
            SessionState.SetInt("FlexLab.SelfCheck.Fail", 0);
            SessionState.SetInt("FlexLab.SelfCheck.Setup", 0);
            AgentMcp.ConfigEntry();   // FlexLab's tools' server is up (in batch mode it starts on demand)
            SessionState.SetFloat("FlexLab.SelfCheck.T", (float)EditorApplication.timeSinceStartup);
            Directory.CreateDirectory(Dir);
            File.WriteAllText(Probe, V1);
            Line($"FlexLab — self-check · {SystemInfo.operatingSystem} · {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture} · Unity {Application.unityVersion}");
            if (!HotReload.Enabled) Line("WARNING: code editing in Play is off in the FlexLab window. Turn it on.");
            SessionState.SetInt(K, 1);
            SessionState.SetString("FlexLab.SelfCheck.Done", "");
            if (!SessionState.GetBool("FlexLab.SelfCheck.Batch", false) && !SessionState.GetBool(Quiet, false)) SelfCheckResult.Open();
            AssetDatabase.Refresh();
            EditorApplication.update -= Tick; EditorApplication.update += Tick;
        }

        static SelfCheck() { if (SessionState.GetInt(K, 0) != 0) { EditorApplication.update -= Tick; EditorApplication.update += Tick; } }

        static void Line(string s) { SessionState.SetString("FlexLab.SelfCheck.Log", SessionState.GetString("FlexLab.SelfCheck.Log", "") + s + "\n"); FlexLog.Log("[selfcheck] " + s); }
        static void Check(bool ok, string s) { if (!ok) SessionState.SetInt("FlexLab.SelfCheck.Fail", SessionState.GetInt("FlexLab.SelfCheck.Fail", 0) + 1); Line((ok ? "✓ " : "✗ ") + s); }
        static Type T(string n) => AppDomain.CurrentDomain.GetAssemblies().Where(a => !a.GetName().Name.StartsWith("FlexLabHot")).Select(a => a.GetType(n, false)).FirstOrDefault(t => t != null);
        static string Status() { try { return File.Exists(HotReload.StatusFile) ? File.ReadAllText(HotReload.StatusFile) : ""; } catch { return ""; } }
        static void Next(int s) { SessionState.SetInt(K, s); t0 = EditorApplication.timeSinceStartup; }

        static void Tick()
        {
            int s = SessionState.GetInt(K, 0);
            if (s == 0) { EditorApplication.update -= Tick; return; }
            if (EditorApplication.isCompiling || EditorApplication.isUpdating) return;
            var now = EditorApplication.timeSinceStartup;
            if (t0 == 0) t0 = now;
            if (now - SessionState.GetFloat("FlexLab.SelfCheck.T", 0) > 600) { Check(false, "the check did not finish in 10 minutes (step " + s + ")"); Finish(); return; }
            switch (s)
            {
                case 1: // class compiled: scene with an object, Play
                    // first what FlexLab needs around it: Claude Code, sign-in, its tools' server, the outside registration
                    // (off the main thread: the tools' server answers on it)
                    if (SessionState.GetInt("FlexLab.SelfCheck.Setup", 0) == 0)
                    {
                        setup ??= System.Threading.Tasks.Task.Run(FlexSetup.CheckLines);
                        if (!setup.IsCompleted) return;
                        if (setup.IsFaulted) Check(false, "setup checks: " + setup.Exception?.GetBaseException().Message);
                        // the automatic check after an install only notes them: the FlexLab window's checklist already shows what's
                        // missing, and its "self-check failed" banner is about editing code in Play
                        else foreach (var (ok, text) in setup.Result) { if (SessionState.GetBool(Quiet, false)) Line((ok ? "✓ " : "✗ ") + text); else Check(ok, text); }
                        setup = null; SessionState.SetInt("FlexLab.SelfCheck.Setup", 1);
                    }
                    if (T("FlexSelfCheckProbe") == null) return;
                    var scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
                    new GameObject("SelfCheck", T("FlexSelfCheckProbe"));
                    EditorSceneManager.SaveScene(scene, Scene);
                    Next(2); EditorApplication.EnterPlaymode(); return;
                case 2: // in Play: code edit
                    if (!EditorApplication.isPlaying || now - t0 < 1) return;
                    Check(HotReload.Active, "Play: code editing without recompiling is on");
                    File.WriteAllText(Probe, V2);
                    Next(3); return;
                case 3:
                    if (!EditorApplication.isPlaying) return;
                    var st = Status();
                    if (!st.Contains("FlexSelfCheckProbe") || now - t0 < 0.5)
                    {
                        if (now - t0 > 60) { Check(false, "the edit did not apply within 60 s: " + st.Split('\n')[0]); Next(5); EditorApplication.ExitPlaymode(); }
                        return;
                    }
                    var first = st.Split('\n')[0];
                    Check(first.Contains(" OK "), "the edit applied in the game without recompiling: " + first.Substring(Math.Min(9, first.Length)));
                    run = HotReload.RunAsync("var p = Hot.Find<FlexSelfCheckProbe>(); Hot.Say(\"value=\" + p.Value()); Hot.Say(\"sum=\" + p.Sum());\n" +
                        "var n = p.gameObject.AddComponent<FlexSelfCheckNew>(); n.x = 7; Hot.Keep(n); Hot.Say(\"x=\" + n.x);\nvar f = Hot.Frame; yield return 0.5f; Hot.Say(\"frames=\" + (Hot.Frame - f));");
                    Next(4); return;
                case 4:
                    if (run == null) { Check(false, "the in-game check got lost (scripts reloaded?)"); Next(5); EditorApplication.ExitPlaymode(); return; }
                    if (!run.IsCompleted) return;
                    var r = run.Result; run = null;
                    Check(r.Contains("value=10"), "new method code works in the game (Value → 10)");
                    Check(r.Contains("sum=6"), "new field and new method (Sum = 1 + 5 → 6)");
                    Check(r.Contains("x=7"), "new component class added in the game");
                    var fm = System.Text.RegularExpressions.Regex.Match(r, @"frames=(\d+)");
                    Check(fm.Success && int.Parse(fm.Groups[1].Value) > 3, "game frames are running (" + (fm.Success ? fm.Groups[1].Value : "?") + " in 0.5 s)");
                    if (!r.Contains(" OK ")) Line("  check result: " + r.Replace("\n", " | "));
                    Next(5); EditorApplication.ExitPlaymode(); return;
                case 5: // after Play: Unity compiles the code, FlexLab keeps the component
                    if (EditorApplication.isPlayingOrWillChangePlaymode) return;
                    if (now - t0 < 2) return;
                    var go = GameObject.Find("SelfCheck"); var nt = T("FlexSelfCheckNew");
                    if ((nt == null || !go || !go.GetComponent(nt)) && now - t0 < 90) return;
                    Check(nt != null, "after Play, Unity compiled the new class on its own");
                    var comp = go && nt != null ? go.GetComponent(nt) : null;
                    Check(comp && (int)nt.GetField("x").GetValue(comp) == 7, "Hot.Keep: the component from Play stayed in the scene with x=7");
                    Finish(); return;
            }
        }

        static void Finish()
        {
            SessionState.SetInt(K, 0);
            EditorApplication.update -= Tick;
            int fails = SessionState.GetInt("FlexLab.SelfCheck.Fail", 0);
            var secs = EditorApplication.timeSinceStartup - SessionState.GetFloat("FlexLab.SelfCheck.T", 0);
            Line(fails == 0 ? $"RESULT: everything works ({secs:F0} s)" : $"RESULT: {fails} failed. Send this text ({Report})");
            var text = SessionState.GetString("FlexLab.SelfCheck.Log", "");
            try { Directory.CreateDirectory(Path.GetDirectoryName(Report)); File.WriteAllText(Report, text); } catch { }
            // Clean up and reopen the previous scene.
            var prev = SessionState.GetString("FlexLab.SelfCheck.Prev", "");
            if (!string.IsNullOrEmpty(prev) && File.Exists(prev)) EditorSceneManager.OpenScene(prev, OpenSceneMode.Single);
            else EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Dir);
            if (SessionState.GetBool("FlexLab.SelfCheck.Batch", false)) { SessionState.SetBool("FlexLab.SelfCheck.Batch", false); EditorApplication.Exit(fails == 0 ? 0 : 1); return; }
            SessionState.SetString("FlexLab.SelfCheck.Done", fails + "|" + ((int)secs));
            if (SessionState.GetBool(Quiet, false)) { SessionState.SetBool(Quiet, false); return; }
            SelfCheckResult.Open();
        }
    }

    /// Self-check window: while running, the steps (done / now / ahead), what is happening and how long it has taken; at the end,
    /// the result, short and clear (details on a button). Survives entering Play and script reloads.
    public class SelfCheckResult : EditorWindow
    {
        bool more; Vector2 scroll;

        public static void Open()
        {
            var w = HasOpenInstances<SelfCheckResult>() ? GetWindow<SelfCheckResult>() : CreateInstance<SelfCheckResult>();
            w.titleContent = new GUIContent("FlexLab — check");
            w.minSize = w.maxSize = new Vector2(440, 260);
            w.ShowUtility(); w.Focus();
        }

        static readonly string[] Steps =
        {
            "Preparing a test script",
            "Starting the game (Play)",
            "Changing code right in the game",
            "Checking the new code in the game",
            "Leaving Play, Unity compiles the code",
            "Checking that what was made in Play stayed",
        };
        static int StepOf(int k) => k switch { 1 => 0, 2 => 1, 3 => 2, 4 => 3, 5 => 4, _ => 5 };

        void OnInspectorUpdate() => Repaint();

        void OnGUI()
        {
            var done = SessionState.GetString("FlexLab.SelfCheck.Done", "");
            var text = SessionState.GetString("FlexLab.SelfCheck.Log", "");
            var big = new GUIStyle(EditorStyles.boldLabel) { fontSize = 17, wordWrap = true };
            var body = new GUIStyle(EditorStyles.label) { fontSize = 12, wordWrap = true };
            GUILayout.Space(12);
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.Space(14);
                using (new EditorGUILayout.VerticalScope())
                {
                    if (done.Length == 0) Running(big, body);
                    else Result(done, big, body);
                }
                GUILayout.Space(14);
            }
            if (more)
            {
                scroll = EditorGUILayout.BeginScrollView(scroll);
                EditorGUILayout.SelectableLabel(text, EditorStyles.wordWrappedMiniLabel, GUILayout.ExpandHeight(true));
                EditorGUILayout.EndScrollView();
            }
            else GUILayout.FlexibleSpace();
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.Space(10);
                if (GUILayout.Button(more ? "Hide details" : "Details", GUILayout.Width(150)))
                {
                    more = !more; minSize = maxSize = new Vector2(440, more ? 460 : 260);
                }
                var fails = done.Length > 0 && int.TryParse(done.Split('|')[0], out var f) ? f : 0;
                if (fails > 0 && GUILayout.Button("Copy report", GUILayout.Width(150))) EditorGUIUtility.systemCopyBuffer = text;
                GUILayout.FlexibleSpace();
                if (done.Length > 0 && GUILayout.Button(fails == 0 ? "Got it" : "Close", GUILayout.Width(90))) Close();
                GUILayout.Space(10);
            }
            GUILayout.Space(10);
        }

        void Running(GUIStyle big, GUIStyle body)
        {
            var k = SessionState.GetInt("FlexLab.SelfCheck.Step", 0);
            var secs = EditorApplication.timeSinceStartup - SessionState.GetFloat("FlexLab.SelfCheck.T", (float)EditorApplication.timeSinceStartup);
            var dots = new string('.', 1 + (int)(EditorApplication.timeSinceStartup * 2) % 3);
            GUILayout.Label("Checking FlexLab" + dots, big);
            GUILayout.Label($"Takes about 20 seconds, please don't touch anything. Elapsed: {secs:F0} s", body);
            GUILayout.Space(6);
            int cur = StepOf(k);
            var dim = new GUIStyle(body); dim.normal.textColor = new Color(0.6f, 0.6f, 0.6f);
            var now = new GUIStyle(body) { fontStyle = FontStyle.Bold };
            for (int i = 0; i < Steps.Length; i++)
                GUILayout.Label((i < cur ? "✓  " : i == cur ? "●  " : "○  ") + Steps[i], i == cur ? now : i < cur ? body : dim);
        }

        void Result(string done, GUIStyle big, GUIStyle body)
        {
            var p = done.Split('|'); int fails = int.Parse(p[0]); var secs = p.Length > 1 ? p[1] : "?";
            big.normal.textColor = fails == 0 ? new Color(0.3f, 0.8f, 0.4f) : new Color(0.95f, 0.4f, 0.35f);
            GUILayout.Label(fails == 0 ? "✓ FlexLab works" : $"✗ Not everything works: {fails}", big);
            GUILayout.Space(6);
            GUILayout.Label(fails == 0 ? $"The check took {secs} s. Press Play, edit code and save: changes show up in the game right away."
                                       : "Click \"Copy report\" and send it to whoever set up FlexLab.", body);
        }
    }
}
