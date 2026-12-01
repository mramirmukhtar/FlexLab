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
        public static string Run(JObject a)
        {
            var topics = Topics();
            if (topics.Count == 0) return "no topics: AGENT-MORE.md of the FlexLab package wasn't found";
            var asked = ((string)a["topic"] ?? "").Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(t => t.Trim().ToLowerInvariant()).ToList();
            var index = "topics: " + string.Join(" · ", topics.Select(t => t.title));
            if (asked.Count == 0) return index;
            var parts = new List<string>();
            foreach (var q in asked)
            {
                var hit = topics.FirstOrDefault(t => t.name == q) ?? topics.FirstOrDefault(t => t.name.StartsWith(q) || q.StartsWith(t.name))
                          ?? topics.FirstOrDefault(t => t.title.ToLowerInvariant().Contains(q));
                parts.Add(hit != null ? "## " + hit.title + "\n" + hit.body.Trim() : $"no topic '{q}'");
            }
            if (parts.Any(p => p.StartsWith("no topic"))) parts.Add(index);
            return string.Join("\n\n", parts);
        }

        sealed class Topic { public string name, title, body; }

        static List<Topic> Topics()
        {
            var pkg = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(AgentHelp).Assembly);
            var f = Path.Combine(pkg != null ? pkg.resolvedPath : Path.GetFullPath("Packages/com.flexlab.live"), "AGENT-MORE.md");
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
