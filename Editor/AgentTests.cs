using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
#if FLEXLAB_TEST_FRAMEWORK
using UnityEditor.TestTools.TestRunner.Api;
#endif

namespace FlexLab.Live
{
    /// `run {tests:"editmode"|"playmode", filter?}`: the project's own Unity tests through the Test Runner API, answered on the
    /// same request — passed/failed/skipped, each failure's name, message and first stack line, the duration. A PlayMode run
    /// reloads scripts on the way in and out: the request's socket is carried over (like `play`) and the callbacks come back
    /// registered in the new domain.
    [InitializeOnLoad]
    static class AgentTests
    {
        const string OpKey = "FlexLab.AgentTests.Op";
        // the run in progress: mode, filter, id (JSON-RPC), fd (carried socket, -1 none), started
        static JObject op;
        static TaskCompletionSource<JObject> waiting;
        static HttpListenerContext waitingCtx;
        static double Now => (DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds;

        static AgentTests()
        {
            var saved = SessionState.GetString(OpKey, "");
            if (saved.Length > 0) { try { op = JObject.Parse(saved); } catch { op = null; } }
#if FLEXLAB_TEST_FRAMEWORK
            ScriptableObject.CreateInstance<TestRunnerApi>().RegisterCallbacks(new Callbacks());
#endif
        }

        public static async Task<JObject> Run(JObject a, HttpListenerContext ctx, JToken id)
        {
            var mode = ((string)a["tests"] ?? "").Trim().ToLowerInvariant();
            if (mode != "editmode" && mode != "playmode") return Text("tests: \"editmode\" or \"playmode\"", true);
            var filter = ((string)a["filter"] ?? "").Trim();
#if !FLEXLAB_TEST_FRAMEWORK
            await Task.CompletedTask;
            return Text("This project has no Unity Test Framework (package com.unity.test-framework), so it has no tests to run. " +
                "Add it in Package Manager if the person wants tests.", true);
#else
            while (await AgentMcp.OnMain(() => TypingHold.Holding)) await Task.Delay(500);   // not while someone types in the chat: it freezes Unity
            var start = await AgentMcp.OnMain<(Task<JObject> wait, string error)>(() =>
            {
                if (op != null && Now - (double)op["started"] < 1800) return (null, "a test run is already going on — wait for its answer");
                if (EditorApplication.isPlayingOrWillChangePlaymode) return (null, "Unity is in Play: tests run outside Play — leave Play first, then call again");
                if (EditorApplication.isCompiling) return (null, "scripts are compiling — call again in a moment");
                // the Test Runner asks "save the scene?" before a run and waits for a click: save the open scenes here instead,
                // like Claude Code saves a file before running it (they are files in the project; git has the old state)
                var dirty = Enumerable.Range(0, UnityEditor.SceneManagement.EditorSceneManager.sceneCount)
                    .Select(i => UnityEditor.SceneManagement.EditorSceneManager.GetSceneAt(i)).Where(sc => sc.isDirty).ToList();
                if (dirty.Any(sc => string.IsNullOrEmpty(sc.path)))
                    return (null, "an open scene was never saved (no file) and the test run would stop on Unity's \"save the scene?\" dialog — " +
                        "save it as a file first (or close it), then call again");
                foreach (var sc in dirty)
                    if (!UnityEditor.SceneManagement.EditorSceneManager.SaveScene(sc)) return (null, "couldn't save the scene " + sc.path + " before the test run");
                op = new JObject { ["mode"] = mode, ["filter"] = filter, ["id"] = id?.ToString(Formatting.None), ["fd"] = -1L, ["started"] = Now };
                waiting = new TaskCompletionSource<JObject>(TaskCreationOptions.RunContinuationsAsynchronously); waitingCtx = ctx;
                var t = waiting.Task;
                var f = new Filter { testMode = mode == "playmode" ? TestMode.PlayMode : TestMode.EditMode };
                if (filter.Length > 0) f.groupNames = new[] { "^" + System.Text.RegularExpressions.Regex.Escape(filter) + @"(\.|$)" };
                try { ScriptableObject.CreateInstance<TestRunnerApi>().Execute(new ExecutionSettings(f)); }
                catch (Exception e) { op = null; waiting = null; waitingCtx = null; return (null, "the test run didn't start: " + e.Message); }
                return (t, null);
            });
            if (start.error != null) return Text(start.error, true);
            return await start.wait;
#endif
        }

        /// Right before scripts reload (AgentMcp calls it before closing its server): keep the waiting request's socket.
        public static void BeforeReload()
        {
            if (op == null) return;
            if (waiting != null && waitingCtx != null)
            {
                try { op["fd"] = AgentPlay.Carried.Take(waitingCtx); }
                catch (Exception e) { FlexLog.LogWarning("[live] FlexLab AI tests: the request can't wait over the script reload: " + e.Message); }
                waiting = null; waitingCtx = null;
            }
            SessionState.SetString(OpKey, op.ToString(Formatting.None));
        }

        static void Answer(string text, bool error)
        {
            var o = op; op = null; SessionState.EraseString(OpKey);
            if (o == null) return;
            var result = Text(text, error);
            if (waiting != null) { var w = waiting; waiting = null; waitingCtx = null; w.TrySetResult(result); return; }
            long fd = (long?)o["fd"] ?? -1;
            if (fd < 0) return;
            var id = (string)o["id"];
            var json = new JObject { ["jsonrpc"] = "2.0", ["id"] = id != null ? JToken.Parse(id) : null, ["result"] = result }.ToString(Formatting.None);
            var body = Encoding.UTF8.GetBytes(json);
            var head = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
            try { AgentPlay.Carried.Write(fd, head.Concat(body).ToArray()); }
            catch (Exception e) { FlexLog.LogWarning("[live] FlexLab AI tests: could not answer after the script reload: " + e.Message); }
        }

        static JObject Text(string text, bool error) => new JObject
        {
            ["content"] = new JArray { new JObject { ["type"] = "text", ["text"] = text } },
            ["isError"] = error,
        };

#if FLEXLAB_TEST_FRAMEWORK
        class Callbacks : ICallbacks
        {
            public void RunStarted(ITestAdaptor testsToRun) { }
            public void TestStarted(ITestAdaptor test) { }
            public void TestFinished(ITestResultAdaptor result) { }

            public void RunFinished(ITestResultAdaptor result)
            {
                if (op == null) return;   // a run the person started in the Test Runner window
                var mode = (string)op["mode"]; var filter = (string)op["filter"];
                var leaves = new List<ITestResultAdaptor>();
                void Walk(ITestResultAdaptor r) { if (r.HasChildren) foreach (var c in r.Children) Walk(c); else if (!r.Test.IsSuite) leaves.Add(r); }
                Walk(result);
                double seconds = Now - (double)op["started"];
                if (leaves.Count == 0)
                {
                    Answer(filter.Length > 0 ? $"no {mode} tests match \"{filter}\" in this project ({seconds:0.0} s)"
                        : $"this project has no {mode} tests ({seconds:0.0} s)", false);
                    return;
                }
                int passed = leaves.Count(r => r.TestStatus == TestStatus.Passed), failed = leaves.Count(r => r.TestStatus == TestStatus.Failed);
                int skipped = leaves.Count - passed - failed;
                var sb = new StringBuilder($"{mode} tests{(filter.Length > 0 ? " (" + filter + ")" : "")}: {passed} passed, {failed} failed, {skipped} skipped — {seconds:0.0} s (tests {result.Duration:0.00} s)");
                foreach (var f in leaves.Where(r => r.TestStatus == TestStatus.Failed).Take(30))
                {
                    var msg = (f.Message ?? "").Trim(); if (msg.Length > 600) msg = msg.Substring(0, 600) + "…";
                    var stack = System.Text.RegularExpressions.Regex.Replace((f.StackTrace ?? "").Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "", @"^at\s+", "");
                    sb.Append($"\n\nFAILED {f.Test.FullName}\n  {msg.Replace("\n", "\n  ")}" + (stack.Length > 0 ? "\n  at " + stack : ""));
                }
                if (failed > 30) sb.Append($"\n\n…and {failed - 30} more failures");
                Answer(sb.ToString(), failed > 0);
            }
        }
#endif
    }
}
