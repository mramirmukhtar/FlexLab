using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;

namespace FlexLab.Live
{
    /// The next step, like in Claude Code: after a turn the empty input shows a grey guess at what the person may ask next;
    /// Tab puts it into the input (to edit, or send with Enter), typing or Escape drops it. It is never sent by itself.
    /// The guess is Claude Code's own (`--prompt-suggestions`: a `prompt_suggestion` line after the turn's result). Claude Code
    /// makes it with the chat's model reading the conversation once more (mostly from its cache), after the answer is out, so the
    /// chat never waits for it; a new request cancels one still being made. Its cost is the session's total right after it
    /// (`get_usage`) less the total at the turn's result. Per chat; off in the model menu.
    public static class AgentSuggest
    {
        const string Key = "FlexLab.Live.AgentSuggest", StateKey = "FlexLab.Live.AgentSuggestState", CostId = "flexlab-suggest-cost";
        public static bool On
        {
            get => EditorPrefs.GetBool(Key, true);
            set { EditorPrefs.SetBool(Key, value); if (!value) { State.Clear(); Save(); } }   // off: no process asks for one again (its setup changes)
        }

        /// Goes into a chat process's command line: on, and this Claude Code knows the option (an older one would refuse to start).
        public static bool Flag => On && Supported();

        [Serializable] class Item { public string text; public double spentAtResult = -1, cost = -1; public bool dropped; }
        static Dictionary<string, Item> state;
        static Dictionary<string, Item> State => state ??= JsonConvert.DeserializeObject<Dictionary<string, Item>>(SessionState.GetString(StateKey, "{}")) ?? new Dictionary<string, Item>();
        static void Save() => SessionState.SetString(StateKey, JsonConvert.SerializeObject(State));
        static Item Of(string chat) { if (!State.TryGetValue(chat, out var i)) State[chat] = i = new Item(); return i; }

        /// The chat's suggestion and what making it cost (USD, -1 not known yet); null when there is none.
        public static (string text, double cost)? For(string chat) =>
            On && chat != null && State.TryGetValue(chat, out var i) && !i.dropped && !string.IsNullOrWhiteSpace(i.text) ? (i.text, i.cost) : null;

        /// A request goes out in the chat: the old suggestion goes, a new one may come after its turn.
        public static void NewTurn(string chat) { if (chat == null || !State.ContainsKey(chat)) return; State[chat] = new Item { spentAtResult = State[chat].spentAtResult }; Save(); }
        /// Tab took it, the person typed or pressed Escape: gone, and one still on its way for this turn isn't shown either.
        public static void Drop(string chat) { if (chat == null) return; var i = Of(chat); if (i.dropped && i.text == null) return; i.dropped = true; i.text = null; Save(); }

        /// The turn's result: the session's total cost so far (the suggestion's cost is the total after it less this).
        public static void Result(string chat, JObject ev) { if ((double?)ev["total_cost_usd"] is double t) { Of(chat).spentAtResult = t; Save(); } }

        /// A `prompt_suggestion` line. True: keep it — then ask the session's total cost (the answer gives its cost).
        public static bool Got(string chat, string text)
        {
            if (!On || string.IsNullOrWhiteSpace(text)) return false;
            var i = Of(chat);
            if (i.dropped) return false;
            i.text = text.Trim(); i.cost = -1; Save();
            return true;
        }
        /// Asks Claude Code for the session's totals (its own usage request, without the slow scan of old transcripts).
        public static JObject CostRequest() => new() { ["type"] = "control_request", ["request_id"] = CostId + "-" + Guid.NewGuid().ToString("N").Substring(0, 8),
            ["request"] = new JObject { ["subtype"] = "get_usage", ["skip_behaviors"] = true } };
        /// The answer to CostRequest. True: it was one.
        public static bool CostAnswer(string chat, JObject ev)
        {
            var r = ev["response"] as JObject;
            if (!((string)r?["request_id"] ?? "").StartsWith(CostId)) return false;
            var i = Of(chat);
            if ((double?)r["response"]?["session"]?["total_cost_usd"] is double total && i.spentAtResult >= 0 && i.text != null) { i.cost = Math.Max(0, total - i.spentAtResult); i.spentAtResult = total; Save(); }
            return true;
        }

        public static string Money(double usd) => usd < 0 ? "" : usd < 0.01 ? "$" + usd.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) : "$" + usd.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);

        // ── does this Claude Code know --prompt-suggestions: its --help says, asked once per Claude Code file (in the background) ──
        static string checkedFor; static int known = -1; static volatile int answer = -1; static bool asking;
        static bool Supported()
        {
            var path = LiveAgent.ClaudePath;
            if (path.Length == 0) return false;
            if (path == checkedFor && known >= 0) return known == 1;
            string id; try { id = path + "|" + File.GetLastWriteTimeUtc(path).Ticks; } catch { return false; }   // a new version of the same file is asked again
            var key = "FlexLab.Live.SuggestFlag." + Hash(id);
            if (checkedFor != path) { checkedFor = path; known = EditorPrefs.GetInt(key, -1); }
            if (known >= 0) return known == 1;
            if (answer >= 0) { known = answer; answer = -1; asking = false; EditorPrefs.SetInt(key, known); return known == 1; }   // the background ask is done
            if (asking) return false;
            asking = true;
            new Thread(() =>
            {
                int got = 0;
                try
                {
                    var psi = new ProcessStartInfo(path, "--help") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
                    using var p = Process.Start(psi);
                    var outp = p.StandardOutput.ReadToEnd(); p.WaitForExit(15000);
                    got = outp.Contains("--prompt-suggestions") ? 1 : 0;
                }
                catch { got = 0; }
                answer = got;   // picked up on the main thread at the next look
            }) { IsBackground = true }.Start();
            return false;
        }
        static string Hash(string s) { uint h = 2166136261; foreach (var c in s) h = (h ^ c) * 16777619; return h.ToString("x8"); }   // the same in every editor session
    }
}
