using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using static FlexLab.Live.FlexUI;

namespace FlexLab.Live
{
    /// An agent's task list as one card: ✓ done · ● now · ○ next. FlexLab AI's chat pins it above the talk (newest few, a click on
    /// the head shows them all); the FlexLab MCP window shows an outside agent's list with the finished ones hidden
    /// (the chevron by "Tasks d/n" shows them) and, once the agent's turn has ended, what it left unticked marked "needs your input" or "not done".
    public static class TaskChecklist
    {
        public sealed class Item
        {
            public string st, tx, proof;   // st: completed · in_progress · pending; proof: what checked a finished one (FlexLab AI)
            public bool left;              // not done and its request is over: the agent left it open
            internal float fitW = -1; internal string fit;
        }
        /// The card's own state (kept by the window that draws it).
        public sealed class View { public bool all; public Vector2 scroll; }

        public const float Row = 20, Head = 26;

        /// Height of the card for `items`; draws it when `draw`. `fold`: finished items are hidden; a chevron right of "Tasks d/n"
        /// shows them; `ended`: the agent's turn is over, so everything not done is marked (or per item: Item.left) — "needs your input"
        /// when `asks` (it ended on a question to the person), else "not done". `title`: the head's text after "Tasks d/n";
        /// `onTitle` set: a click on the title calls it (otherwise the head shows all / the newest few).
        public static float Draw(Rect r, List<Item> items, View v, bool draw, float maxH, int few = 6, bool fold = false, bool ended = false,
            string title = null, Action<Rect> onTitle = null, bool asks = false)
        {
            if (items == null || items.Count == 0) return 0;
            int done = 0; foreach (var it in items) if (it.st == "completed") done++;
            int maxAll = Mathf.Max(few, (int)((maxH - Head) / Row));
            int rows;   // what the card shows, the fold line counted
            if (fold) rows = done == 0 || v.all ? items.Count : items.Count - done;
            else rows = items.Count;
            bool scrolls = (fold || v.all) && rows > maxAll;
            int shown = fold || v.all ? Mathf.Min(rows, maxAll) : Mathf.Min(rows, few);
            float h = Head + shown * Row + 6;
            if (!draw) return h;
            Styles();
            r.height = h;
            Box(r, Color.Lerp(bg, hover, 0.6f), 8); Frame(r, line, 8);
            var head = new Rect(r.x, r.y, r.width, Head);
            float hy = r.y + ((shown == 0 ? h : Head) - 20) / 2;   // the head's line: in the middle when it is all there is
            bool more = !fold && items.Count > few, folds = fold && done > 0;
            var hd = (more ? v.all ? "▾  " : "▸  " : "") + "Tasks  " + done + "/" + items.Count;
            float hw = sHead.CalcSize(new GUIContent(hd)).x;
            // "Tasks" in the text's colour, its count in the accent
            var count = done + "/" + items.Count; float cw = sHeadCount.CalcSize(new GUIContent(count)).x;
            GUI.Label(new Rect(r.x + 10, hy, hw - cw + 4, 20), hd.Substring(0, hd.Length - count.Length), sHead);
            GUI.Label(new Rect(r.x + 10 + hw - cw, hy, cw + 4, 20), count, sHeadCount);
            var toggle = new Rect(r.x, r.y, 10 + hw + (folds ? 24 : 4), Head);   // "Tasks d/n" and its chevron: shows / hides the finished ones
            if (folds && onTitle == null)
            {   // nothing else on the line: a bigger chevron at the right end, the whole head toggles
                toggle = head;
                var cc = head.Contains(Event.current.mousePosition) ? text : muted;
                IconChevronBig(new Rect(r.xMax - 30, hy, 20, 20), cc, v.all);
            }
            else if (folds)
            {
                var cr = new Rect(r.x + 10 + hw + 4, hy + 2, 16, 16);
                var cc = toggle.Contains(Event.current.mousePosition) ? text : muted;
                if (v.all) IconChevronUp(cr, cc); else IconChevron(cr, cc, true);
                hw += 20;
            }
            if (!string.IsNullOrEmpty(title))
            {
                float tw = r.width - 20 - hw - 12 - (onTitle != null ? 18 : 0);
                if (onTitle != null) IconChevron(new Rect(r.xMax - 26, hy + 2, 16, 16), muted, true);   // more to pick from
                GUI.Label(new Rect(r.x + 10 + hw + 10, hy, tw, 20), new GUIContent(Fit(title, sTitleSub, tw), title), sTitleSub);
            }
            if (onTitle != null || more || folds)
            {
                EditorGUIUtility.AddCursorRect(head, MouseCursor.Link);
                if (Event.current.type == EventType.MouseDown && Event.current.button == 0 && head.Contains(Event.current.mousePosition))
                {
                    if (onTitle != null && !(folds && toggle.Contains(Event.current.mousePosition))) onTitle(head);
                    else if (folds || more) { v.all = !v.all; v.scroll = new Vector2(0, fold ? 0 : 1e6f); }
                    Event.current.Use(); GUI.changed = true;
                }
            }
            var body = new Rect(r.x, r.y + Head, r.width, shown * Row);
            float w = body.width - (scrolls ? 16 : 0);
            if (scrolls) v.scroll = GUI.BeginScrollView(body, v.scroll, new Rect(0, 0, w, rows * Row), false, false, GUIStyle.none, GUI.skin.verticalScrollbar);
            else GUI.BeginGroup(body);
            if (fold)
            {
                float py = 0;
                foreach (var it in items)
                    if (v.all || it.st != "completed") { RowAt(py, w, it, ended, asks); py += Row; }
            }
            else
            {   // the newest few, the current one in view: older ones go off the top (all of them, scrolled, when unfolded)
                int from = 0;
                if (!v.all)
                {
                    int cur = items.FindIndex(x => x.st != "completed"); if (cur < 0) cur = items.Count - 1;
                    from = Mathf.Clamp(cur - 2, 0, Mathf.Max(0, items.Count - shown));
                }
                int n = v.all ? items.Count : shown;
                for (int i = 0; i < n; i++) RowAt(i * Row, w, items[from + i], ended, asks);
            }
            if (scrolls) GUI.EndScrollView(); else GUI.EndGroup();
            return h;
        }

        /// What a task's proof means, for its hover tip
        public static string ProofTip(string pf) =>
            pf == null ? null
            : pf.EndsWith(" failing") ? "The agent's checks in the game since this task started: some of them failed."
            : pf.EndsWith(" pass") ? "The agent's checks in the game since this task started: all of them passed."
            : pf.StartsWith("tests:") ? "Unity tests the agent ran since this task started passed."
            : pf == "ran in the game" ? "Code ran in Play since this task started, but nothing checked the result."
            : pf == "read back" ? "The agent read values back in the editor since this task started; nothing was checked in the game."
            : pf.StartsWith("committed ") ? "Done by this commit."
            : pf == "not checked" ? "Marked done with no check of its own since it started (often several tasks closed at once)."
            : null;

        static void RowAt(float py, float w, Item it, bool ended, bool asks)
        {
            bool d = it.st == "completed", open = (ended || it.left) && !d, n = it.st == "in_progress" && !open;
            if (n) Box(new Rect(4, py + 1, w - 8, Row - 2), new Color(accent.r, accent.g, accent.b, 0.1f), 5);   // the one at work stands out
            GUI.Label(new Rect(10, py, 16, Row), d ? "✓" : open ? asks ? "?" : "!" : n ? "●" : "○", d ? sDoneMark : open ? asks ? sNowMark : sOpenMark : n ? sNowMark : sNextMark);
            var pf = d ? it.proof : open ? asks ? "needs your input" : "not done" : null;
            float pw = 0;
            if (pf != null)
            {
                var fs = open && asks ? sProofAsk : open || pf == "not checked" || pf.EndsWith(" failing") ? sProofWarn : pf.EndsWith(" pass") ? sProofOk : sProof;
                pw = Mathf.Min(fs.CalcSize(new GUIContent(pf)).x + 8, w * 0.4f);
                GUI.Label(new Rect(w - 8 - pw, py, pw, Row), new GUIContent(pf, d ? ProofTip(pf) : null), fs);
            }
            float tw = w - 36 - pw;
            var ps = d ? sDone : open ? asks ? sNow : sOpen : n ? sNow : sNext;
            if (it.fitW != tw || it.fit == null) { it.fit = Fit(it.tx, ps, tw); it.fitW = tw; }
            GUI.Label(new Rect(28, py, tw, Row), it.fit == it.tx ? new GUIContent(it.fit) : new GUIContent(it.fit, it.tx), ps);
        }

        static bool stylesDark, stylesMade;
        static GUIStyle sHead, sHeadCount, sProofOk, sTitleSub, sFold, sDone, sNow, sNext, sOpen, sDoneMark, sNowMark, sNextMark, sOpenMark, sProof, sProofWarn, sProofAsk;
        static GUIStyle St(int size, Color c, FontStyle f = FontStyle.Normal, TextAnchor a = TextAnchor.MiddleLeft)
            => new GUIStyle(sStep) { fontSize = size, fontStyle = f, alignment = a, normal = { textColor = c }, hover = { textColor = c } };
        static void Styles()
        {
            if (stylesMade && stylesDark == dark) return;
            stylesMade = true; stylesDark = dark;
            sHead = St(12, text, FontStyle.Bold); sHeadCount = St(12, accent, FontStyle.Bold);
            sProofOk = St(11, new Color(green.r, green.g, green.b, 0.8f), FontStyle.Normal, TextAnchor.MiddleRight);   // "checks 3/3 pass": quietly green sTitleSub = St(12, muted); sFold = St(12, faint);
            sDone = St(12, faint); sNow = St(12, text); sNext = St(12, muted); sOpen = St(12, warn);
            sDoneMark = St(12, green); sNowMark = St(12, accent); sNextMark = St(12, faint); sOpenMark = St(12, warn, FontStyle.Bold);
            sProof = St(11, faint, FontStyle.Normal, TextAnchor.MiddleRight); sProofWarn = St(11, warn, FontStyle.Normal, TextAnchor.MiddleRight); sProofAsk = St(11, accent, FontStyle.Normal, TextAnchor.MiddleRight);
        }
    }
}
