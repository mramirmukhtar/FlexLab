using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using static FlexLab.Live.FlexUI;

namespace FlexLab.Live
{
    /// Window → FlexLab: what is happening now, in big text; FlexLab AI and the main actions as big buttons; team, settings
    /// and history folded below. For game designers and anyone who doesn't want to dig into details. Drawn by hand (FlexUI).
    public class LiveWindow : EditorWindow
    {
        string address, key, hostKey, port, joinHint = "";
        float hostH = 230, joinH = 260;   // Team card heights, measured on the previous pass
        Vector2 scroll; float contentH = 600;
        static bool showTeam, showSettings, showLog;
        string fbText = "", fbSent = ""; bool fbErrors = true; System.Threading.Tasks.Task<string> fbSending; string fbResult = "";
        readonly System.Collections.Generic.List<string> fbFiles = new();
        static string FeedbackDir => Path.Combine("Library", "FlexLabLive", "feedback");

        [MenuItem("FlexLab/FlexLab", false, 0)]
        public static void Open() => GetWindow<LiveWindow>("FlexLab").minSize = new Vector2(320, 320);

        void OnEnable()
        {
            FlexUpdate.CheckSoon();
            titleContent = new GUIContent("FlexLab");   // a window kept from an older version still has its old title
            address = EditorPrefs.GetString("FlexLab.Live.Address", "");
            if (address == "127.0.0.1") address = "";   // the old default: a guest joining itself
            key = EditorPrefs.GetString("FlexLab.Live.Key", "");
            hostKey = EditorPrefs.GetString("FlexLab.Live.HostKey", key);
            port = EditorPrefs.GetInt("FlexLab.Live.Port", LiveNet.DefaultPort).ToString();
            showTeam = EditorPrefs.GetBool("FlexLab.Live.UI.Team", LiveSession.Active);
            wantsMouseMove = true;
            LiveSession.Changed += Repaint; CodeGate.Changed += Repaint; LiveAgent.Changed += Repaint; FlexGit.Changed += Repaint; FlexVoice.Changed += Repaint; FlexReport.Changed += Repaint; FlexUpdate.Changed += Repaint; FlexSetup.Changed += Repaint; RoomHistory.Changed += Repaint; FlexTunnel.Changed += Repaint;
            EditorApplication.playModeStateChanged += Changed;
        }
        void OnDisable() { commit?.Stop(); commit = null; restore?.Stop(); restore = null; LiveSession.Changed -= Repaint; CodeGate.Changed -= Repaint; LiveAgent.Changed -= Repaint; FlexGit.Changed -= Repaint; FlexVoice.Changed -= Repaint; FlexReport.Changed -= Repaint; FlexUpdate.Changed -= Repaint; FlexSetup.Changed -= Repaint; RoomHistory.Changed -= Repaint; FlexTunnel.Changed -= Repaint; EditorApplication.playModeStateChanged -= Changed; }
        void Changed(PlayModeStateChange _) => Repaint();
        void OnInspectorUpdate() => Repaint();
        void Update() => Blink(this);
        bool fbFocused;
        CommitPopup commit;   // "Commit" opens inline under the buttons and pushes the rest down
        RestorePanel restore;   // so does "Restore"
        // what the person just opened or asked for: scroll so all of it is in view (things open below the fold)
        string reveal = "", lastUpState = "", lastFb = "0|"; float revTop = -1, revBot;
        void Mark(string key, float top, float bottom) { if (reveal == key && Paint) { revTop = top; revBot = bottom; } }   // the report text had the cursor on the last repaint (names aren't known yet early in a command event)

        static Color Green => green; static Color Orange => warn; static Color Red => bad;   // OK, needs attention, error (FlexUI)
        const float MaxW = 420;   // the content is a compact column: it never spreads across a wide window
        static bool showReport;

        void OnGUI()
        {
            Init();
            {   // Ctrl/Cmd+V of a screenshot or files into the report text → attached, not their names as text
                var ev = Event.current;
                // the text field takes Cmd/Ctrl+V as a key press (not only as the Paste command): catch both
                bool keyV = ev.type == EventType.KeyDown && ev.keyCode == KeyCode.V && (ev.command || ev.control) && !ev.shift && !ev.alt;
                if ((keyV || ((ev.type == EventType.ValidateCommand || ev.type == EventType.ExecuteCommand) && ev.commandName == "Paste")) && fbFocused && FlexSystem.ClipboardHasFilesOrImage())
                {
                    if (ev.type != EventType.ValidateCommand)
                    {
                        // read off the main thread: on Windows a cold PowerShell takes seconds, and Unity would stand still
                        var dir = FeedbackDir;
                        System.Threading.Tasks.Task.Run(() => FlexSystem.ClipboardFiles(dir)).ContinueWith(t =>
                        {
                            var got = t.IsFaulted ? null : t.Result;
                            EditorApplication.delayCall += () => { if (this == null || got == null) return; foreach (var f in got) if (!fbFiles.Contains(f)) fbFiles.Add(f); Repaint(); };
                        });
                    }
                    ev.Use();
                }
            }
            var e = Event.current;
            if (e.type == EventType.MouseMove) Repaint();
            float W = position.width, H = position.height;
            Box(new Rect(0, 0, W, H), bg, 0);
            bool bar = contentH > H;
            float vw = W - (bar ? 16 : 0), cw = Mathf.Min(vw - 32, MaxW), x = Mathf.Max(16, (vw - cw) / 2);
            scroll = GUI.BeginScrollView(new Rect(0, 0, W, H), scroll, new Rect(0, 0, vw, contentH), false, false, GUIStyle.none, GUI.skin.verticalScrollbar);
            float y = 16;

            var (head, hint, color, live) = State();

            // ── header: name, version; the game's state on the right (what it means in the tooltip) ──
            var ts = new GUIStyle(sTitle) { fontSize = 17 };
            GUI.Label(new Rect(x, y, cw, 24), "FlexLab", ts);
            float tw = ts.CalcSize(new GUIContent("FlexLab")).x;
            GUI.Label(new Rect(x + tw + 6, y + 6, 80, 18), FlexUpdate.Version, sSideSub);
            bool off = !Hot.HotReload.Enabled;
            if (color == faint && !off) color = Green;   // ready: green; running: green, pulsing; error: red; needs you: orange; off: grey
            var stText = off ? "Off" : live ? "Running" : color == Red ? "Error" : color == Orange ? "Needs you" : "Ready";
            var sts = new GUIStyle(sSideTitle) { alignment = TextAnchor.MiddleRight, normal = { textColor = color == faint ? muted : color } };
            float sw = sts.CalcSize(new GUIContent(stText)).x;
            float pa = live ? 0.6f + 0.4f * Mathf.Sin((float)EditorApplication.timeSinceStartup * 3) : 1;
            var stRect = new Rect(x + cw - sw - 16, y + 2, sw + 16, 20);
            Box(new Rect(stRect.x, y + 8, 8, 8), new Color(color.r, color.g, color.b, pa), 4);
            GUI.Label(new Rect(x + cw - sw, y + 2, sw, 20), new GUIContent(stText, head + (hint.Length > 0 ? " — " + hint : "")), sts);
            y += 36;
            // something about the game needs attention: say it once, in its colour (nothing when all is well)
            if (off || color == Red || color == Orange) y = Note(x, y, cw, head + (hint.Length > 0 ? " — " + hint : ""), off ? muted : color) + 10;

            // ── the self-check (FlexLab runs it by itself): nothing when it passes ──
            var (chk, chkWhen) = CheckState();
            if (chk == -1 && Banner(ref y, x, cw, Red, "Self-check failed — editing code in Play may not work", "The check FlexLab ran " + chkWhen + " found a problem. Details shows what failed.", "Details") == 0) SelfCheckResult.Open();
            if (chk == 2) y = Note(x, y, cw, "Checking that FlexLab works — a short test in Play (~20 s), please wait.", muted) + 10;

            // ── banners: only when there is something to do ──
            if (FlexUpdate.JustUpdated.Count > 0)
                switch (Banner(ref y, x, cw, Green, "Updated to " + FlexUpdate.Version, string.Join("\n", FlexUpdate.JustUpdated.Take(3).Select(n => n.text.Split('\n')[0].TrimStart('-', ' '))), "What's new", "OK"))
                {
                    case 0: showLog = true; reveal = "update"; FlexUpdate.Seen(); break;
                    case 1: FlexUpdate.Seen(); break;
                }
            if (FlexUpdate.Available != null && Banner(ref y, x, cw, Orange, FlexUpdate.Updating ? "Updating FlexLab…" : $"FlexLab {FlexUpdate.Available} is out",
                "What's new: " + (FlexUpdate.Coming.Count > 0 ? FlexUpdate.Coming[0].text.Split('\n')[0].TrimStart('-', ' ') : FlexUpdate.Note), FlexUpdate.Updating ? null : "Update") == 0) FlexUpdate.Update();
            var fl = LiveSession.FlexLabNote;   // one FlexLab version per room
            if (fl.text != null && Banner(ref y, x, cw, Orange, fl.update ? "Update FlexLab to match the room" : "Teammates run other FlexLab versions", fl.text, fl.update ? "Update" : null) == 0) FlexUpdate.Update();
            FlexSetupPanel.Draw(ref y, x, cw);   // the setup checklist, only while something required is missing

            // ── FlexLab AI: the one main action ──
            var ai = new Rect(x, y, cw, 56);
            bool aiHov = Over(ai);
            Box(ai, aiHov ? Color.Lerp(accent, Color.white, 0.1f) : accent, 12);
            IconTube(new Rect(ai.x + 14, ai.y, 26, ai.height), Color.white, 22);
            GUI.Label(new Rect(ai.x + 48, ai.y + 10, cw - 60, 20), "FlexLab AI", new GUIStyle(sTitle) { fontSize = 15, normal = { textColor = Color.white } });
            var aiSub = LiveAgent.Busy ? "Working: " + (LiveAgent.Now ?? "thinking") + "…" : "Tell it what to make";
            GUI.Label(new Rect(ai.x + 48, ai.y + 31, cw - 60, 16), Fit(aiSub, sSideSub, cw - 60), new GUIStyle(sSideSub) { fontSize = 11, normal = { textColor = new Color(1, 1, 1, 0.85f) } });
            EditorGUIUtility.AddCursorRect(ai, MouseCursor.Link);
            if (GUI.Button(ai, new GUIContent("", "Open FlexLab AI: tell it what to make — it builds it and checks it in the game"), GUIStyle.none)) LiveAgentWindow.Open();
            y += ai.height + 12;

            // in Play: undo / restart; in a room: send code — only when they apply
            var hot = Hot.HotReload.Active;
            var acts = new System.Collections.Generic.List<(string label, string tip, Action act)>();
            if (hot && Hot.HotReload.CanUndo) acts.Add(("↩  Undo last edit", "Put back the code as it was before your last saved edit", Hot.HotReload.UndoLast));
            if (hot) acts.Add(("▶  Restart game", "Restart Play with the new code (≈5 s, everything comes back)", RestartPrompt.RestartNow));
            if (CodeGate.Ready.Count > 0) acts.Add(($"↑  Send to team ({CodeGate.Ready.Count})", "Send your saved code to everyone in the room", () => CodeGate.SendReady()));
            if (acts.Count > 0)
            {
                int hit = Buttons(ref y, x, cw, acts.Select(a => (a.label, a.tip, true, false)).ToArray());
                if (hit >= 0) acts[hit].act();
                y += 4;
            }
            foreach (var kv in CodeGate.Blocked) y = Note(x, y, cw, $"{Path.GetFileName(kv.Key)} wasn't sent to the team — it has an error:\n{kv.Value}", Orange) + 8;

            // ── Replay: off by default (it costs frame time in every Play), its own switch, not hidden in Advanced ──
            var rec = Switch(new Rect(x, y, cw, 46), "Replay", "The last 20 s of Play, to replay a glitch. Costs frame time.", FlightRecorder.Enabled);
            if (rec != FlightRecorder.Enabled) FlightRecorder.Enabled = rec;
            y += 54;

            // ── Work together: Team, with where you are ──
            y = Group(x, y, cw, "Work together");
            var (tText, tCol, tTip) = TeamStatus();
            float teamW = Mathf.Max(110, PillWidth("Team", 56));
            if (Pill(new Rect(x, y, teamW, 40), "Team", false, "Host a room or join one to work together", true, showTeam, 13)) ToggleTeam();
            StatusText(new Rect(x + teamW + 14, y, cw - teamW - 14, 40), tText, tCol, tTip);
            y += 48;
            if (showTeam) { float t0 = y; y = Team(x, y + 4, cw); Mark("team", t0, y); }

            // ── Save: Commit (often), Restore (rarely, smaller), autosave under them ──
            y = Group(x, y + 6, cw, "Save");
            var cLabel = FlexGit.Busy ? "Saving…" : "Commit";
            float comW = Mathf.Max(110, PillWidth(cLabel, 56)), resW = PillWidth("Restore", 28);
            if (Pill(new Rect(x, y, comW, 40), cLabel, false, !FlexGit.CanSave ? "In a team room only the host commits" : "Save your changes as a git commit on this computer — nothing is pushed", FlexGit.CanSave && !FlexGit.Busy, commit != null, 13))
            {
                if (commit == null) { commit = new CommitPopup(); commit.Start(this); reveal = "commit"; } else { commit.Stop(); commit = null; }
            }
            if (Pill(new Rect(x + comW + 8, y + 6, resW, 28), "Restore", false, "Go back to how the project was at an earlier moment", true, restore != null)) ToggleRestore();
            y += 46;
            y = AutosaveLine(x, y, cw) + 6;
            if (commit != null) { float c0 = y; y = commit.Inline(x, y, cw) + 10; Mark("commit", c0, y); }
            else if (FlexGit.Last.Length > 0) y = Hint(x, y, cw, FlexGit.Last) + 4;
            if (restore != null) { float r0 = y; y = restore.Inline(x, y, cw) + 10; Mark("restore", r0, y); }
            y += 6;

            // ── report a problem (a form that opens), what's new, updates: small, at the bottom ──
            Box(new Rect(x, y + 4, cw, 1), line, 0);
            y += 16;
            y = Report(x, y, cw) + 8;

            // ── what's new: the last versions, when asked ──
            float u0 = y;
            if (showLog)
            {
                GUI.Label(new Rect(x + 4, y, cw, 20), "What's new", new GUIStyle(sTitle) { fontSize = 13 });
                y += 24;
                // the latest three, then every earlier version below (the whole history, newest first)
                var all = FlexUpdate.Local;
                for (int i = 0; i < all.Count; i++)
                {
                    if (i == 3) { GUI.Label(new Rect(x + 4, y + 4, cw, 20), "Earlier updates", new GUIStyle(sTitle) { fontSize = 12, normal = { textColor = muted } }); y += 28; }
                    y = Hint(x + 4, y, cw - 4, all[i].version + "\n" + all[i].text) + 6;
                }
            }
            Mark("update", u0, y);

            // ── advanced: folded, at the bottom ──
            float s0 = y;
            var sp = new Rect(x, y, cw, 40);
            if (Over(sp)) Box(sp, hover, 10);
            EditorGUIUtility.AddCursorRect(sp, MouseCursor.Link);
            IconChevron(new Rect(x + 6, y, 18, 40), muted, showSettings);
            GUI.Label(new Rect(x + 28, y, cw - 40, 40), "Advanced", new GUIStyle(sTitle) { fontSize = 13, normal = { textColor = muted } });
            if (GUI.Button(sp, new GUIContent("", "How editing code in Play behaves, error reports, dictation"), GUIStyle.none)) { showSettings = !showSettings; if (showSettings) reveal = "settings"; }
            y += 44;
            if (showSettings) { y = Advanced(x, y, cw) + 6; Mark("settings", s0, y); }
            if (FlexUpdate.Checking || FlexUpdate.Updating) Repaint();   // the dot pulses while it works

            if (Paint)
            {
                contentH = y + 20;
                if (revTop >= 0)
                {   // the whole thing in view; if it's taller than the window, its top
                    scroll.y = Mathf.Max(0, Mathf.Min(Mathf.Max(scroll.y, revBot + 12 - H), revTop - 12));
                    revTop = -1; Repaint();
                }
                reveal = "";
            }
            GUI.EndScrollView();
        }

        void ToggleRestore(bool openOnly = false)
        {
            if (restore == null) { restore = new RestorePanel(); restore.Start(this); reveal = "restore"; }
            else if (!openOnly) { restore.Stop(); restore = null; }
            else reveal = "restore";
        }

        void ToggleTeam() { showTeam = !showTeam; EditorPrefs.SetBool("FlexLab.Live.UI.Team", showTeam); if (showTeam) reveal = "team"; }

        /// A small group label ("Work together", "Save").
        static float Group(float x, float y, float cw, string title)
        {
            GUI.Label(new Rect(x + 2, y, cw, 18), title, new GUIStyle(sSideSub) { fontSize = 11, fontStyle = FontStyle.Bold });
            return y + 22;
        }

        /// A status next to a button: a dot and a few words in their colour; what it means in the tooltip.
        static void StatusText(Rect r, string text, Color c, string tip)
        {
            Box(new Rect(r.x, r.center.y - 4, 8, 8), c, 4);
            var st = new GUIStyle(sSideSub) { fontSize = 12, alignment = TextAnchor.MiddleLeft, normal = { textColor = c == faint ? muted : c } };
            GUI.Label(new Rect(r.x + 14, r.y, r.width - 14, r.height), new GUIContent(Fit(text, st, r.width - 14), tip), st);
        }

        /// The team room in a few words: not in one, joining, connecting, hosting or joined (with how many people).
        static (string text, Color c, string tip) TeamStatus()
        {
            var net = LiveSession.Net;
            int people = FlexVoice.People.Count > 0 ? FlexVoice.People.Count : (net?.Peers.Count ?? 0) + 1;
            var who = people == 1 ? "just you" : people + " people";
            if (LiveNet.Expect > 0) return ($"Joining… {100 * LiveNet.Got / Math.Max(1, LiveNet.Expect)}%", Orange, $"Getting the room's state: {LiveNet.Got / 1048576f:0.0} of {LiveNet.Expect / 1048576f:0.0} MB");
            if (LiveSession.Active && net != null && !net.Connected) return ("Connecting…", Orange, net.Status);
            if (LiveSession.Active) return ((LiveSession.IsHost ? "Hosting · " : "In a room · ") + who, Green, "Everyone gets saved code, prefabs, materials and data at once");
            return ("Not in a room", faint, "Host a room or join one to work on this project together");
        }

        /// Autosave in one line under the Save buttons: on (and when it last saved), off with Turn on, or what went wrong.
        static float AutosaveLine(float x, float y, float cw)
        {
            var al = Autosave.Last;
            var saved = System.Text.RegularExpressions.Regex.Match(al, @"^(\d\d:\d\d):\d\d saved");
            var r = new Rect(x + 4, y, cw - 4, 22);
            if (!Autosave.Enabled)
            {
                float bw = PillWidth("Turn on", 20);
                StatusText(new Rect(r.x, r.y, r.width - bw - 8, r.height), "Autosave is off", Orange, "An old setting turned automatic saves off");
                if (Pill(new Rect(r.xMax - bw, r.y, bw, 22), "Turn on", false, "Save the project automatically again")) Autosave.Enabled = true;
            }
            else if (al.Contains("not in git")) StatusText(r, "Not saved automatically — the project isn't in git", Orange, al);
            else if (al.Contains("error")) StatusText(r, "Autosave failed", Red, al);
            else StatusText(r, "Autosave on" + (saved.Success ? " · saved " + saved.Groups[1].Value : ""), Green,
                $"The project is saved automatically every {Autosave.Minutes} min, apart from your commits; Restore goes back to one of those moments");
            return y + 22;
        }

        /// Buttons sized to their words, left to right, wrapping at the column's edge. Returns the one clicked (or -1); y moves under them.
        /// badge > 0: a red count on the button's right (errors waiting).
        static int Buttons(ref float y, float x, float cw, (string label, string tip, bool enabled, bool selected)[] bs, int badgeOn = -1, int badge = 0, float h = 32)
        {
            int hit = -1; float bx = x;
            float Natural(int i) => PillWidth(bs[i].label) + (i == badgeOn && badge > 0 ? 26 : 0);
            // a narrow window: when they don't fit in one line but would at equal widths, split the line evenly (no lone button on a second line)
            float even = (cw - 8 * (bs.Length - 1)) / bs.Length;
            bool split = Enumerable.Range(0, bs.Length).Sum(Natural) + 8 * (bs.Length - 1) > cw && Enumerable.Range(0, bs.Length).All(i => Natural(i) - 16 <= even);
            for (int i = 0; i < bs.Length; i++)
            {
                bool b = i == badgeOn && badge > 0;
                float bw = split ? even : Natural(i);
                if (bx > x && bx + bw > x + cw) { bx = x; y += h + 8; }
                var r = new Rect(bx, y, bw, h);
                if (Pill(r, b ? "" : bs[i].label, false, bs[i].tip, bs[i].enabled, bs[i].selected)) hit = i;
                if (b)
                {
                    GUI.Label(new Rect(r.x + 14, r.y, r.width - 40, h), bs[i].label, new GUIStyle(sBtn) { alignment = TextAnchor.MiddleLeft });
                    Badge(new Rect(r.x, r.y + (h - 16) / 2, r.width - 10, 16), badge, Red, badge + " Console error(s) not reported yet");
                }
                bx += bw + 8;
            }
            y += h + 8;
            return hit;
        }

        /// "Report a problem" (with the count of Console errors waiting) and "What's new"; the report form opens under them.
        float Report(float x, float y, float cw)
        {
            if (fbSending != null && fbSending.IsCompleted)
            {
                fbResult = fbSending.IsFaulted ? "not sent: " + fbSending.Exception?.InnerException?.Message : fbSending.Result; fbSending = null;
                if (!fbResult.StartsWith("sent") && fbText.Length == 0) fbText = fbSent;   // not sent: the text comes back to send again
                if (fbResult.StartsWith("sent"))
                {
                    // GitHub lets only its website attach files: open the new issue and show the files to drag into a comment
                    var m = System.Text.RegularExpressions.Regex.Match(fbResult, @"https://github\.com/\S+/issues/\d+");
                    if (fbFiles.Count > 0 && m.Success)
                    {
                        Application.OpenURL(m.Value);
                        EditorUtility.RevealInFinder(fbFiles[0]);
                        fbResult = "sent — now drag the files into a comment in the browser (it just opened)";
                    }
                    fbFiles.Clear();
                }
            }
            var fbSig = fbFiles.Count + "|" + fbResult;   // a file attached or the answer to Send → show the form
            if (fbSig != lastFb) { if (lastFb != "0|" || fbSig != "0|") { showReport = true; reveal = "report"; } lastFb = fbSig; Repaint(); }

            int errs = FlexReport.PendingCount;
            float y0 = y;
            bool upBusy = FlexUpdate.Checking || FlexUpdate.Updating;
            int hit = Buttons(ref y, x, cw, new[]
            {
                ("Report a problem", "Tell the FlexLab team what broke or what you'd like", true, showReport),
                (showLog ? "Hide what's new" : "What's new", "What changed in the last versions of FlexLab", true, showLog),
                (FlexUpdate.Updating ? "Updating…" : FlexUpdate.Checking ? "Checking…" : "Check for updates", "Look for a newer FlexLab", !upBusy, false),
            }, 0, errs, 28);
            if (hit == 2) FlexUpdate.CheckNow();
            if (FlexUpdate.Asked && !upBusy && FlexUpdate.Available == null && FlexUpdate.Note.Length > 0)   // the answer to Check for updates (a new version shows at the top)
            {
                bool ok = FlexUpdate.UpToDate, local = FlexUpdate.Note.Contains("from a folder");
                StatusText(new Rect(x + 4, y - 2, cw - 4, 22), ok ? $"FlexLab {FlexUpdate.Version} is the newest version" : local ? "Installed from a folder — updates come from there" : "Couldn't check: " + FlexUpdate.Note,
                    ok ? Green : local ? faint : Orange, FlexUpdate.Note);
                y += 26;
            }
            if (hit == 0) { showReport = !showReport; if (showReport) reveal = "report"; }
            if (hit == 1) { showLog = !showLog; if (showLog) reveal = "update"; }
            if (!showReport) return y;

            // the form: attached files, the text, Console errors on/off, + and Send
            float attH = fbFiles.Count > 0 ? 58 : 0;
            bool narrow = cw < 360;
            var msg = fbResult.Length > 0 ? fbResult : FlexReport.Status;
            bool needGh = msg.Contains("GitHub CLI");
            float h = 12 + attH + 72 + 10 + (narrow ? 34 + 34 : 34) + (msg.Length > 0 ? 26 : 0) + 10;
            var card = new Rect(x, y, cw, h); y0 = y;
            Box(card, field, 12); Frame(card, line, 12);
            y += 12;
            if (fbFiles.Count > 0)
            {   // attached, above the text — like in a chat: pictures as thumbnails, other files as chips; ✕ removes
                float ax = x + 12;
                foreach (var f in fbFiles.ToList())
                {
                    var name = Path.GetFileName(f);
                    var tex = FlexSystem.IsImage(f) ? LiveAgentWindow.Thumb(f) : null;
                    float tw = tex ? 50 : Mathf.Min(180, sChip.CalcSize(new GUIContent(name)).x + 52);
                    var tile = new Rect(ax, y, tw, 50);
                    if (tile.xMax > card.xMax - 12) break;
                    Box(tile, bg, 8); Frame(tile, line, 8);
                    if (tex) GUI.DrawTexture(new Rect(tile.x + 2, tile.y + 2, tile.width - 4, tile.height - 4), tex, ScaleMode.ScaleAndCrop);
                    else { IconFile(new Rect(tile.x + 4, tile.y, 22, tile.height), muted); GUI.Label(new Rect(tile.x + 26, tile.y, tile.width - 44, tile.height), Fit(name, sChip, tile.width - 44), sChip); }
                    var x2 = new Rect(tile.xMax - 17, tile.y + 1, 16, 16);
                    Box(x2, new Color(0, 0, 0, 0.55f), 8);
                    if (GUI.Button(x2, new GUIContent("✕", name), new GUIStyle(sChip) { fontSize = 9, alignment = TextAnchor.MiddleCenter, normal = { textColor = Color.white } })) fbFiles.Remove(f);
                    ax += tw + 6;
                }
                y += attH;
            }
            var box = new Rect(x + 12, y, cw - 24, 72);
            Box(box, bg, 8); Frame(box, line, 8);
            GUI.SetNextControlName("fbText");
            fbText = EditorGUI.TextArea(new Rect(box.x + 8, box.y + 6, box.width - 16, box.height - 12), fbText, sInput);
            if (Event.current.type == EventType.Repaint) fbFocused = GUI.GetNameOfFocusedControl() == "fbText";
            if (fbText.Length == 0) GUI.Label(new Rect(box.x + 8, box.y + 6, box.width - 16, 18), Fit("What broke, or what you'd like…", sHint, box.width - 16), sHint);
            y += 72 + 10;
            fbErrors = Switch(new Rect(x + 6, y, narrow ? cw - 12 : cw - 170, 30), errs > 0 ? $"Include Console errors ({errs})" : "Include Console errors", fbErrors,
                "Adds the errors from Unity's Console to the report");
            if (narrow) y += 34;
            var send = new Rect(card.xMax - 12 - 90, y + 1, 90, 28);
            if (Pill(send, fbSending != null ? "Sending…" : "Send", true, "Goes straight to the FlexLab team") && fbSending == null && fbText.Trim().Length > 0)
            {
                fbSent = fbText; fbSending = FlexReport.SendFeedback(fbText, fbErrors, fbFiles.ToList());
                fbText = ""; GUIUtility.keyboardControl = 0;   // gone at once, not when GitHub answers (a focused field keeps drawing its old text)
            }
            var plus = new Rect(send.x - 34, send.y, 28, 28);
            if (IconButton(plus, IconPlus, null))
            {   // a file; a picture goes in with Ctrl/Cmd+V
                var p = EditorUtility.OpenFilePanel("Attach a file", "", ""); if (!string.IsNullOrEmpty(p)) { fbFiles.Add(p); Repaint(); }
            }
            y += 34;
            if (needGh)
            {   // nothing goes out without the person's GitHub login: say it plainly and show where to get it
                float gw = PillWidth("Get GitHub CLI", 20);
                GUI.Label(new Rect(x + 14, y, cw - 40 - gw, 22), new GUIContent(Fit("Saved, not sent — needs GitHub CLI", sSideSub, cw - 40 - gw), "Reports go out with your GitHub login (GitHub CLI, gh), signed in"), new GUIStyle(sSideSub) { fontSize = 11, alignment = TextAnchor.MiddleLeft, normal = { textColor = Orange } });
                if (Pill(new Rect(card.xMax - 12 - gw, y, gw, 22), "Get GitHub CLI", false, "Opens cli.github.com and copies `gh auth login`"))
                {
                    EditorGUIUtility.systemCopyBuffer = "gh auth login";
                    Application.OpenURL("https://cli.github.com");
                    fbResult = "install it, then run `gh auth login` in a terminal (copied) — saved reports go out by themselves";
                }
            }
            else if (msg.Length > 0) GUI.Label(new Rect(x + 14, y, cw - 28, 22), new GUIContent(Fit(msg, sSideSub, cw - 28), msg), new GUIStyle(sSideSub) { fontSize = 11, alignment = TextAnchor.MiddleLeft, normal = { textColor = fbResult.StartsWith("sent") ? Green : fbResult.StartsWith("not sent") ? Red : muted } });
            Mark("report", y0, y0 + h);
            return y0 + h;
        }

        /// What is happening now: a short head, a hint, its color; live = the game runs and takes edits.
        static (string head, string hint, Color color, bool live) State()
        {
            var st = Hot.HotReload.StatusText();
            var first = st.Split('\n')[0];
            if (!Hot.HotReload.Enabled) return ("Code editing in the game is off", "turn it on in Settings", faint, false);
            if (!EditorApplication.isPlaying) return ("Press Play", "then edit code right in the game: save a file, half a second later it works", faint, false);
            if (first.Contains(" ERROR ")) return ("Error in code", "the game runs the old code. " + (st.Split('\n').Skip(1).FirstOrDefault(l => l.Contains("error")) ?? "Details are in the Console."), Red, false);
            if (first.Contains(" ROLLBACK ")) return ("Edit undone automatically", "it kept throwing errors, the previous version is back (Console has details)", Orange, false);
            if (first.Contains(" RESTART ")) return ("Game restart needed", "part of the edit applies after Restart game (≈5 s, everything comes back)", Orange, false);
            if (first.Contains("RESTARTING")) return ("Restarting the game…", "", Orange, false);
            return ("Game is running", Hot.HotReload.Applied > 0 ? $"edits applied: {Hot.HotReload.Applied}" : "edit code and save — it's in the game in half a second", Green, true);
        }

        /// A banner in a status colour: a dot, the title (the details in its tooltip) and buttons sized to their words on the right.
        /// Returns the index of the button clicked, or -1.
        static int Banner(ref float y, float x, float cw, Color c, string title, string tip, params string[] btns)
        {
            btns = btns.Where(b => !string.IsNullOrEmpty(b)).ToArray();
            var s = new Rect(x, y, cw, 40);
            Box(s, new Color(c.r, c.g, c.b, 0.14f), 10);
            Box(new Rect(s.x + 12, s.y + 16, 8, 8), c, 4);
            float bx = s.xMax - 6; int hit = -1;
            for (int i = btns.Length - 1; i >= 0; i--)
            {
                float bw = PillWidth(btns[i], 22); bx -= bw;
                if (Pill(new Rect(bx, s.y + 6, bw, 28), btns[i], false, tip)) hit = i;
                bx -= 6;
            }
            float tw = bx - (s.x + 28) - 4;
            GUI.Label(new Rect(s.x + 28, s.y, tw, 40), new GUIContent(Fit(title, sSideTitle, tw), tip), new GUIStyle(sSideTitle) { fontSize = 12, alignment = TextAnchor.MiddleLeft });
            y += 48;
            return hit;
        }

        static float Note(float x, float y, float cw, string msg, Color c)
        {
            var st = new GUIStyle(sMuted) { fontSize = 11, normal = { textColor = c } };
            float h = st.CalcHeight(new GUIContent(msg), cw - 24) + 14;
            Box(new Rect(x, y, cw, h), new Color(c.r, c.g, c.b, 0.12f), 10);
            GUI.Label(new Rect(x + 12, y + 7, cw - 24, h - 14), msg, st);
            return y + h;
        }

        float Team(float x, float y, float cw)
        {
            x += 8; cw -= 8;
            var net = LiveSession.Net;
            if (!LiveSession.Active && (net == null || net.Status == "" || net.Status.StartsWith("not ")))
            {
                var name = Field(new Rect(x, y, cw, 46), "Your name", LiveSession.Name);
                if (name != LiveSession.Name) EditorPrefs.SetString("FlexLab.Live.Name", name);
                y += 62;

                // Card 1 — host: key, the room link (appears once the room is open), the button last
                float ix = x + 16, iw = cw - 32, y0 = y;
                CardBack(x, y0, cw, hostH);
                y = Heading(ix, y0 + 14, iw, "Host a room");
                hostKey = Field(new Rect(ix, y, iw, 46), "Room key", hostKey, true); y += 54;
                GUI.Label(new Rect(ix + 2, y, iw, 16), "Room link", sSideSub);
                var slot = new Rect(ix, y + 17, iw, 29);   // not a field: nothing to click until the room is open
                Box(slot, field, 8); Frame(slot, line, 8);
                GUI.Label(new Rect(slot.x + 9, slot.y, slot.width - 18, slot.height), "appears here", new GUIStyle(sHint) { fontSize = 12, alignment = TextAnchor.MiddleLeft });
                y += 54;
                if (Pill(new Rect(ix, y, PillWidth("Open room", 48), 34), "Open room", true, "Start a room on this computer; teammates join with its link and key")) { Save(); LiveSession.Start(true, null, Port(), hostKey); if (FlexTunnel.Exe() != null) FlexTunnel.Start(Port()); }
                y += 34 + 16;
                hostH = y - y0;
                y += 14;

                // Card 2 — join: the link and the key from the host
                y0 = y;
                CardBack(x, y0, cw, joinH);
                y = Heading(ix, y0 + 14, iw, "Join a room");
                address = Field(new Rect(ix, y, iw, 46), "Room link", address, false, "paste it here"); y += 54;
                key = Field(new Rect(ix, y, iw, 46), "Room key", key, true); y += 54;
                if (Pill(new Rect(ix, y, PillWidth("Join", 64), 34), "Join", true, "Join the room with the link and key from its host"))
                {
                    Save();
                    joinHint = address.Trim().Length == 0 ? "Paste the room link." : "";
                    if (joinHint.Length == 0) LiveSession.Start(false, address.Trim(), Port(), key);
                }
                y += 42;
                if (joinHint.Length > 0) y = Note(ix, y, iw, joinHint, Orange) + 6;
                if (net != null && net.Status.Length > 0) y = Note(ix, y, iw, net.Status, Orange) + 6;
                y += 10;
                joinH = y - y0;
                y += 12;
            }
            else
            {
                // who is in the room — a dot lights up while someone talks
                var people = FlexVoice.People;
                if (people.Count == 0) people = new[] { new FlexVoice.Person { id = net.MyId, name = LiveSession.Name + " (you)" } }.Concat(LiveSession.Peers().Select(id => new FlexVoice.Person { id = id, name = LiveSession.NameOf(id) })).ToList();
                var myScene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().path;
                foreach (var p in people)
                {
                    bool talk = p.speaking && !p.muted, me = p.id == net.MyId;
                    Box(new Rect(x + 2, y + 6, 8, 8), talk ? Green : p.inVoice ? faint : new Color(faint.r, faint.g, faint.b, 0.4f), 4);
                    var label = p.name + (me && FlexVoice.People.Count > 0 ? " (you)" : "") + (p.inVoice && p.muted ? "  · mic off" : "");
                    // their scene on the right; another one than mine → orange, with "Open"
                    var where = me ? myScene : LiveSession.SceneOf(p.id);
                    bool other = !me && !string.IsNullOrEmpty(where) && where != myScene;
                    float bw = other ? 54 : 0, sw = string.IsNullOrEmpty(where) ? 0 : cw * 0.5f - bw;
                    GUI.Label(new Rect(x + 16, y, cw - 16 - sw - bw, 20), Fit(label, sSideTitle, cw - 16 - sw - bw), new GUIStyle(sSideTitle) { fontSize = 12, normal = { textColor = talk ? Green : text } });
                    if (sw > 0)
                    {
                        var ss = new GUIStyle(sSideSub) { fontSize = 11, alignment = TextAnchor.MiddleRight, normal = { textColor = other ? Orange : muted } };
                        var sn = FlexSystem.FileName(where); if (sn.LastIndexOf('.') > 0) sn = sn.Substring(0, sn.LastIndexOf('.'));   // a teammate's scene path: no Path call (Windows throws on odd characters)
                        GUI.Label(new Rect(x + cw - bw - sw - 6, y, sw, 20), new GUIContent(Fit(sn, ss, sw), where), ss);
                    }
                    if (other && Pill(new Rect(x + cw - bw, y + 1, bw, 19), "Open", false)) LiveSession.OpenScene(where);
                    y += 22;
                }
                if (FlexVoice.Status.Length > 0) y = Note(x, y + 2, cw, FlexVoice.Status, Orange) + 4;
                y += 4;
                if (net.IsHost) y = Internet(x, y, cw);
                if (!net.Connected) y = Note(x, y, cw, net.Status, Orange) + 6;
                foreach (var (who, path) in CodeVersions.Mismatches().Take(5)) y = Note(x, y, cw, $"{who} has a different version of {Path.GetFileName(path)}. Wait until it arrives.", muted) + 6;
                if (LiveSession.Sync?.LastNote != null) y = Note(x, y, cw, LiveSession.Sync.LastNote, Orange) + 6;
                if (PlayTogether.Status.Length > 0) y = Hint(x, y, cw, PlayTogether.Status);
                var leave = net.IsHost ? "Close room" : "Leave room";
                if (Pill(new Rect(x, y + 4, PillWidth(leave), 30), leave, false, net.IsHost ? "Close the room for everyone" : "Leave the room")) LiveSession.Stop();
                y += 40;
            }
            y = TeamOptions(x, y, cw);
            if (RoomHistory.Lines.Count > 0)
            {
                GUI.Label(new Rect(x, y, cw, 18), "What the team did", new GUIStyle(sSideTitle) { fontSize = 12 });
                y += 20;
                for (int i = RoomHistory.Lines.Count - 1, n = 0; i >= 0 && n < 15; i--, n++)
                {
                    var l = RoomHistory.Lines[i];
                    var st = new GUIStyle(sSideSub) { fontSize = 11, wordWrap = false };
                    GUI.Label(new Rect(x, y, 40, 16), l.at.ToString("HH:mm"), st);
                    var wst = new GUIStyle(sSideTitle) { fontSize = 11 }; float ww = Mathf.Min(110, wst.CalcSize(new GUIContent(l.who)).x);
                    GUI.Label(new Rect(x + 40, y, ww, 16), Fit(l.who, wst, ww), wst);
                    GUI.Label(new Rect(x + 46 + ww, y, cw - 50 - ww, 16), Fit(l.text, st, cw - 50 - ww), st);
                    y += 17;
                }
                y += 8;
            }
            return Log(x - 8, y, cw + 8);
        }

        /// Host: open the room to the internet (Cloudflare quick tunnel) and show the code to send to teammates.
        float Internet(float x, float y, float cw)
        {
            if (FlexTunnel.Code.Length > 0)
            {
                var link = "https://" + FlexTunnel.Code;   // the guest takes the link as it is
                GUI.Label(new Rect(x, y, cw, 16), "Room link — send it with the key", new GUIStyle(sSideSub) { fontSize = 11 });
                y += 18;
                var box = new Rect(x, y, cw, 30);
                Box(box, field, 8); Frame(box, line, 8);
                EditorGUI.SelectableLabel(new Rect(box.x + 8, box.y + 6, cw - 90, 18), link, sInput);
                if (Pill(new Rect(box.xMax - 74, box.y + 3, 70, 24), "Copy", true)) { EditorGUIUtility.systemCopyBuffer = link; LiveSession.Note("room link copied"); }
                return y + 38;
            }
            string label = FlexTunnel.Exe() == null ? (FlexTunnel.Installing ? "Installing cloudflared…" : "Make a room link — install cloudflared (one click)") : FlexTunnel.Running ? "Making the room link…" : "Make a room link";
            if (Pill(new Rect(x, y, Mathf.Min(cw, PillWidth(label)), 30), Fit(label, sBtn, cw - 28), false, "A link teammates can use from anywhere (a Cloudflare tunnel)") && !FlexTunnel.Running && !FlexTunnel.Installing)
            {
                if (FlexTunnel.Exe() == null) FlexTunnel.Install(); else FlexTunnel.Start(Port());
            }
            y += 36;
            if (FlexTunnel.Status.Length > 0) y = Hint(x, y, cw, FlexTunnel.Status);
            return y;
        }

        /// The rarely changed settings, each with a plain one-line explanation. (The team's options are in the Team panel,
        /// FlexLab AI's full access in its own menu; autosave is always on.)
        float Advanced(float x, float y, float cw)
        {
            void S(string label, string sub, bool v, Action<bool> set) { var n = Switch(new Rect(x, y, cw, 46), label, sub, v); if (n != v) set(n); y += 48; }
            S("Edit code while playing", "Save a script during Play — the game has it half a second later.", Hot.HotReload.Enabled, v => Hot.HotReload.Enabled = v);
            S("Keep game state on restart", "Restart game brings the game back as it was.", Hot.HotState.Enabled, v => Hot.HotState.Enabled = v);
            S("Keep Inspector changes", "Numbers changed in the Inspector during Play stay after Play.", Hot.HotTweaks.Enabled, v => Hot.HotTweaks.Enabled = v);
            S("Keep things made in Play", "Objects and components added during Play stay after Play.", Hot.HotKeep.Enabled, v => Hot.HotKeep.Enabled = v);
            S("Undo broken edits by itself", "An edit that keeps throwing errors is taken back.", Hot.HotReload.AutoRollback, v => Hot.HotReload.AutoRollback = v);
            S("Run in the background", "The game keeps running when Unity is not in focus.", Hot.HotReload.KeepTicking, v => Hot.HotReload.KeepTicking = v);
            S("Send errors to FlexLab", "Only FlexLab's own errors, without your project, name or file paths.", FlexReport.Enabled, v => FlexReport.Enabled = v);
            S("Dictation through Groq", FlexDictation.MicDenied ? "Off: Unity got no sound from the microphone, so Chrome is used. On tries again." : "Voice typing in FlexLab AI through Groq; off uses Chrome.",
              FlexDictation.GroqOn && !FlexDictation.MicDenied, v => FlexDictation.GroqOn = v);
            if (FlexDictation.GroqOn && !FlexDictation.MicDenied)
            {
                var gk = Field(new Rect(x + 10, y + 2, cw - 10, 46), "Your Groq key (optional, stays on this computer)", FlexDictation.GroqKey, true);
                if (gk != FlexDictation.GroqKey) FlexDictation.GroqKey = gk;
                y += 56;
            }
            y = FlexSetupPanel.Extras(x + 6, y + 4, cw - 12);   // optional parts: your other Claude Code, Unity CLI
            return y + 6;
        }

        /// The room's options, in the Team panel: playing together, sharing code, voice, the port.
        float TeamOptions(float x, float y, float cw)
        {
            GUI.Label(new Rect(x + 2, y, cw, 20), "Room options", new GUIStyle(sTitle) { fontSize = 12, normal = { textColor = muted } });
            y += 24;
            void S(string label, string sub, bool v, Action<bool> set) { var n = Switch(new Rect(x - 8, y, cw + 8, 46), label, sub, v); if (n != v) set(n); y += 48; }
            S("Play together", "Everyone in the room joins the host's game.", PlayTogether.Enabled, v => PlayTogether.Enabled = v);
            S("Share my code by button", "Your saved code goes to the team only when you press Send to team.", CodeGate.LocalFirst, v => CodeGate.LocalFirst = v);
            S("Voice chat", "Everyone in the room hears everyone.", FlexVoice.Enabled, v => FlexVoice.Enabled = v);
            S("Push to talk", "Talk only while holding ` (left of 1).", FlexVoice.PushToTalk, v => FlexVoice.PushToTalk = v);
            if (!LiveSession.Active) { port = Field(new Rect(x, y + 2, 120, 46), "Room port", port); y += 56; }
            return y + 8;
        }

        float Log(float x, float y, float cw)
        {
            x += 8; cw -= 8;
            var lines = new System.Collections.Generic.List<string>();
            if (Hot.HotReload.Status.Length > 0) lines.Add(Hot.HotReload.Status);
            if (Autosave.Last.Length > 0) lines.Add("Autosave: " + Autosave.Last);
            for (int i = LiveSession.Log.Count - 1; i >= 0 && i >= LiveSession.Log.Count - 40; i--) lines.Add(LiveSession.Log[i]);
            foreach (var l in lines) y = Hint(x, y, cw, l) + 2;
            return y + 10;
        }

        /// The title of a Team card ("Host a room", "Join a room").
        static float Heading(float x, float y, float cw, string title)
        {
            GUI.Label(new Rect(x + 2, y, cw, 22), title, new GUIStyle(sTitle) { fontSize = 15 });
            return y + 32;
        }

        /// The background of a Team card. Its height comes from the last layout pass (the card is drawn before what's in it).
        static void CardBack(float x, float y, float cw, float h)
        {
            var r = new Rect(x, y, cw, h);
            Box(r, side, 12); Frame(r, line, 12);
        }

        static float Hint(float x, float y, float cw, string msg)
        {
            var st = new GUIStyle(sSideSub) { wordWrap = true, fontSize = 11 };
            float h = st.CalcHeight(new GUIContent(msg), cw);
            GUI.Label(new Rect(x, y, cw, h), msg, st);
            return y + h + 4;
        }

        /// The last self-check from its report: 1 passed, -1 failed, 2 running, 0 never; and when.
        static DateTime checkedTime; static string checkedText;
        static (int state, string when) CheckState()
        {
            const string f = "Library/FlexLabLive/selfcheck.txt";
            try
            {
                if (!File.Exists(f)) return (SessionState.GetInt("FlexLab.SelfCheck.Step", 0) != 0 ? 2 : 0, "");
                var t = File.GetLastWriteTime(f);
                if (t != checkedTime) { checkedTime = t; checkedText = File.ReadAllText(f); }   // read only when the report changed
                var when = (t.Date == DateTime.Today ? "today " : t.ToString("d MMM ", System.Globalization.CultureInfo.InvariantCulture)) + t.ToString("HH:mm");
                if (SessionState.GetInt("FlexLab.SelfCheck.Step", 0) != 0) return (2, when);
                return checkedText.Contains("RESULT: everything works") ? (1, when) : checkedText.Contains("RESULT:") ? (-1, when) : (0, "");
            }
            catch { return (0, ""); }
        }

        int Port() => int.TryParse(port, out var p) ? p : LiveNet.DefaultPort;
        void Save() { EditorPrefs.SetString("FlexLab.Live.Address", address); EditorPrefs.SetString("FlexLab.Live.Key", key); EditorPrefs.SetString("FlexLab.Live.HostKey", hostKey); EditorPrefs.SetInt("FlexLab.Live.Port", Port()); }
    }
}

namespace FlexLab.Live
{
    /// The self-check runs by itself, quietly: once per FlexLab version in this project (after an install or update). Only when the editor is free: not playing or compiling, no unsaved scene, not in a team room, FlexLab AI
    /// idle, code editing in Play on. Never in batch mode, with -executeMethod, or with FLEXLAB_NO_AUTOCHECK=1 (tests, builds).
    [InitializeOnLoad]
    static class AutoCheck
    {
        const string Done = "Library/FlexLabLive/selfcheck-version.txt", Broken = "FlexLab.AutoCheck.Broken", Pending = "FlexLab.AutoCheck.Pending";
        static double next;

        static AutoCheck()
        {
            // off: on a real project it opened its own scene and entered Play by itself after an update (and after Unity was
            // reopened) — in the way of the person and of FlexLab AI. The self-check runs when someone starts it.
            const bool auto = false;
            if (!auto) return;
            if (Application.isBatchMode || Environment.GetEnvironmentVariable("FLEXLAB_NO_AUTOCHECK") == "1"
                || Environment.GetCommandLineArgs().Any(a => a.Equals("-executeMethod", StringComparison.OrdinalIgnoreCase))) return;
            // scripts just reloaded: if the compile before failed, it is fixed now
            // not after every fixed compile error: the check enters Play for ~20 s, too often and too heavy on a big project
            next = EditorApplication.timeSinceStartup + 20;   // let the editor settle first
            EditorApplication.update += Tick;
        }

        static void Tick()
        {
            if (EditorApplication.timeSinceStartup < next) return;
            next = EditorApplication.timeSinceStartup + 3;
            var ver = FlexUpdate.Version;
            if (ver.Length == 0) return;
            string checkedFor = "";
            try { if (File.Exists(Done)) checkedFor = File.ReadAllText(Done).Trim(); } catch { }
            if (checkedFor != ver) SessionState.SetBool(Pending, true);
            if (!SessionState.GetBool(Pending, false)) { EditorApplication.update -= Tick; return; }
            if (EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling || EditorApplication.isUpdating || EditorUtility.scriptCompilationFailed) return;
            if (SessionState.GetInt("FlexLab.SelfCheck.Step", 0) != 0 || !Hot.HotReload.Enabled || LiveSession.Active || LiveAgent.Busy) return;
            for (int i = 0; i < UnityEngine.SceneManagement.SceneManager.sceneCount; i++)
                if (UnityEngine.SceneManagement.SceneManager.GetSceneAt(i).isDirty) return;   // never asks to save: waits until the scene is saved
            EditorApplication.update -= Tick;
            SessionState.SetBool(Pending, false);
            try { Directory.CreateDirectory(Path.GetDirectoryName(Done)); File.WriteAllText(Done, ver); } catch { }
            SelfCheck.RunQuiet();
        }
    }
}
