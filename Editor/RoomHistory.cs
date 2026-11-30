using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace FlexLab.Live
{
    /// The room's short history: who did what that matters (a script, a prefab, an object added/deleted/changed, FlexLab AI's task,
    /// a commit). Each person sends their own lines ("hist", not journaled); the same person on the same thing within 90 s is one line.
    /// Shown in the FlexLab window → Team.
    public static class RoomHistory
    {
        public class Line { public DateTime at; public string who, text, key; }
        public static readonly List<Line> Lines = new();
        public static event Action Changed;
        const int Max = 60;

        /// Something I did: shown here and sent to the room.
        public static void Mine(string text, string key)
        {
            if (!LiveSession.Active || LiveSession.Net == null) return;
            if (Add(LiveSession.Name, text, key)) LiveSession.Net.Send(new JObject { ["op"] = "hist", ["text"] = text, ["key"] = key });
        }

        /// A teammate's line.
        public static void OnMessage(string who, JObject m) => Add(who, (string)m["text"], (string)m["key"]);

        /// false = merged into the previous line of the same person and thing (not sent again).
        static bool Add(string who, string text, string key)
        {
            if (string.IsNullOrEmpty(text)) return false;
            var now = DateTime.Now;
            var same = Lines.FindLast(l => l.who == who && l.key == key && (now - l.at).TotalSeconds < 90);
            bool fresh = same == null;
            if (same != null) { Lines.Remove(same); same.at = now; same.text = text; Lines.Add(same); }
            else Lines.Add(new Line { at = now, who = who, text = text, key = key });
            if (Lines.Count > Max) Lines.RemoveRange(0, Lines.Count - Max);
            Changed?.Invoke();
            return fresh;
        }

        public static void Clear() { Lines.Clear(); Changed?.Invoke(); }
    }
}
