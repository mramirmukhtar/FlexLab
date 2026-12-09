using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace FlexLab.Live
{
    /// The `help {topic}` tool: one topic of the agent rules on demand. AGENT.md (sent with every request) is the short core with an
    /// index of topics; each topic is a `## <name> — <what>` section of AGENT-MORE.md.
    static class AgentHelp
    {
        static string unity, project, names = "";   // read on the main thread: Instructions() and the tool list are asked on the server's threads
        [UnityEditor.InitializeOnLoadMethod] static void Remember()
        {
            unity = UnityEngine.Application.unityVersion; project = Path.GetFullPath(".");
            try { names = string.Join(", ", Topics().Select(t => t.name)); } catch { }
        }

        public static string Run(JObject a)
        {
            var topics = Topics();
            if (topics.Count == 0) return "no topics: AGENT-MORE.md of the FlexLab package wasn't found";
            var asked = ((string)a["topic"] ?? "").Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(t => t.Trim().ToLowerInvariant()).ToList();
            var own = ProjectTools.DocNames.ToList();
            var index = "topics: rules — all the core rules (AGENT.md) · " + string.Join(" · ", topics.Select(t => t.title)) + (own.Count > 0 ? " · this project's tools: " + string.Join(", ", own) : "");
            if (asked.Count == 0) return index;
            var parts = new List<string>();
            foreach (var q in asked)
            {
                if (q == "rules") { parts.Add(Core()); continue; }
                if (ProjectTools.Doc(own.FirstOrDefault(n => n.Equals(q, StringComparison.OrdinalIgnoreCase)) ?? q) is string doc) { parts.Add(doc); continue; }
                var hit = topics.FirstOrDefault(t => t.name == q) ?? topics.FirstOrDefault(t => t.name.StartsWith(q) || q.StartsWith(t.name))
                          ?? topics.FirstOrDefault(t => t.title.ToLowerInvariant().Contains(q));
                parts.Add(hit != null ? "## " + hit.title + "\n" + hit.body.Trim() : $"no topic '{q}'");
            }
            if (parts.Any(p => p.StartsWith("no topic"))) parts.Add(index);
            return string.Join("\n\n", parts);
        }

        /// The topic names, for the help tool's description: a guessed topic costs a call.
        public static string TopicNames() => names;

        static string PackageFile(string name)
        {
            var pkg = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(AgentHelp).Assembly);
            return Path.Combine(pkg != null ? pkg.resolvedPath : Path.GetFullPath("Packages/com.flexlab.live"), name);
        }

        /// AGENT.md's rules (from "## Objects in the scene" on): what CLAUDE.local.md carries for Claude Code.
        public static string Core()
        {
            var f = PackageFile("AGENT.md");
            if (!File.Exists(f)) return "AGENT.md of the FlexLab package wasn't found";
            var all = File.ReadAllText(f).Replace("\r\n", "\n");
            var at = all.IndexOf("\n## Objects in the scene", StringComparison.Ordinal) + 1;
            return (at > 0 ? all.Substring(at) : all).TrimEnd();
        }

        /// The MCP server's `instructions` for an agent outside FlexLab AI (any client: Claude Desktop, Cursor, Codex, Claude Code):
        /// the few rules that matter most, and where the rest are.
        public static string Instructions()
        {
            return $"FlexLab: these tools work in the open Unity editor ({unity}) of the project at {project} — " +
                "files you read or write are in that folder. Core rules:\n" +
                "- Change scene objects, prefabs and materials by running C# in the open editor with `run` (Edit mode or Play; Hot.Find(\"Path/Obj\"), Hot.Obj(id)). " +
                "Never edit .unity/.prefab/.mat/.asset files as text and never revert an open scene with git. In Edit mode: Undo.RecordObject before a change, then save the scene (EditorSceneManager.SaveScene).\n" +
                "- Before writing code that uses the project's classes or objects, take the real names from `api` and `inspect` — don't guess.\n" +
                "- In Play, saving a .cs swaps it into the running game in about half a second; `run` applies saved code first and says if it doesn't compile.\n" +
                "- Prove each requirement by running it: `run` with one Hot.Expect row per requirement; anything that happens at runtime needs Play (`run {play:\"on\"}`); leave Play with `run {play:\"off\"}` when you're done.\n" +
                "- What the person did in Unity and what they selected (\"this\"): `context` at the start of each request about the game. \"Pin 2\", \"this path\": `pins`. " +
                "\"It glitched just now\": `recorder`. \"Pick up my FlexLab parcel\": `inbox`.\n" +
                "- A request with more than one step: write your task list first (TodoWrite / TaskCreate — the person watches it in Unity too), " +
                "keep exactly one item in progress, tick each as soon as it is done and checked.\n" +
                "- Never commit or push unless the person asks.\n" +
                "Read `help {topic:\"rules\"}` once before your first change in this project (all the rules) and `help {topic:\"outside\"}` for your own tools (pins, recorder, inbox, changes); `help` lists the other topics.";
        }

        sealed class Topic { public string name, title, body; }

        static List<Topic> Topics()
        {
            var f = PackageFile("AGENT-MORE.md");
            var list = new List<Topic>();
            if (!File.Exists(f)) return list;
            Topic cur = null;
            foreach (var line in File.ReadAllLines(f))
            {
                if (line.StartsWith("## "))
                {
                    var title = line.Substring(3).Trim();
                    list.Add(cur = new Topic { title = title, name = title.Split(' ')[0].ToLowerInvariant(), body = "" });
                }
                else if (cur != null) cur.body += line + "\n";
            }
            return list;
        }
    }
}
