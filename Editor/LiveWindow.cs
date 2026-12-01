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
        string fbText = ""; bool fbErrors = true; System.Threading.Tasks.Task<string> fbSending; string fbResult = "";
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
        void OnDisable() { commit?.Stop(); commit = null; LiveSession.Changed -= Repaint; CodeGate.Changed -= Repaint; LiveAgent.Changed -= Repaint; FlexGit.Changed -= Repaint; FlexVoice.Changed -= Repaint; FlexReport.Changed -= Repaint; FlexUpdate.Changed -= Repaint; FlexSetup.Changed -= Repaint; RoomHistory.Changed -= Repaint; FlexTunnel.Changed -= Repaint; EditorApplication.playModeStateChanged -= Changed; }
        void Changed(PlayModeStateChange _) => Repaint();
        void OnInspectorUpdate() => Repaint();
        void Update() => Blink(this);
        bool fbFocused;
        CommitPopup commit;   // "Commit" opens inline under the tiles and pushes the rest down
        // what the person just opened or asked for: scroll so all of it is in view (things open below the fold)
        string reveal = "", lastUpState = "", lastFb = "0|"; float revTop = -1, revBot;
        void Mark(string key, float top, float bottom) { if (reveal == key && Paint) { revTop = top; revBot = bottom; } }   // the report text had the cursor on the last repaint (names aren't known yet early in a command event)

        static readonly Color Green = Hex("#6CC27A"), Orange = Hex("#E8A33D"), Red = Hex("#E5685A");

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
                        var got = FlexSystem.ClipboardFiles(FeedbackDir);
                        foreach (var f in got) if (!fbFiles.Contains(f)) fbFiles.Add(f);
                    }
                    ev.Use();
                }
            }
            var e = Event.current;
            if (e.type == EventType.MouseMove) Repaint();
            float W = position.width, H = position.height;
            Box(new Rect(0, 0, W, H), bg, 0);
            bool bar = contentH > H;
            float vw = W - (bar ? 16 : 0), cw = Mathf.Min(vw - 32, 560), x = (vw - cw) / 2;
            scroll = GUI.BeginScrollView(new Rect(0, 0, W, H), scroll, new Rect(0, 0, vw, contentH), false, false, GUIStyle.none, GUI.skin.verticalScrollbar);
            float y = 18;

            var (head, hint, color, live) = State();

            // ── header: name, version, state ──
            GUI.Label(new Rect(x, y, cw, 24), "FlexLab", new GUIStyle(sTitle) { fontSize = 17 });
            var ts = new GUIStyle(sTitle) { fontSize = 17 }; float tw = ts.CalcSize(new GUIContent("FlexLab")).x;
            GUI.Label(new Rect(x + tw + 6, y + 5, 80, 18), FlexUpdate.Version, sSideSub);
            bool off = !Hot.HotReload.Enabled;
            if (color == faint && !off) color = Green;   // ready: green; running: green, pulsing; error: red; needs you: orange; off: grey
            var stText = off ? "Off" : live ? "Running" : color == Red ? "Error" : color == Orange ? "Needs you" : "Ready";
            var sts = new GUIStyle(sSideSub) { alignment = TextAnchor.MiddleRight, normal = { textColor = color == faint ? muted : color } };
            float sw = sts.CalcSize(new GUIContent(stText)).x;
            GUI.Label(new Rect(x + cw - sw, y + 3, sw, 20), stText, sts);
            float pa = live ? 0.6f + 0.4f * Mathf.Sin((float)EditorApplication.timeSinceStartup * 3) : 1;
            Box(new Rect(x + cw - sw - 14, y + 9, 8, 8), new Color(color.r, color.g, color.b, pa), 4);
            y += 36;

            // ── banners: just updated / an update / something missing ──
            var news = FlexUpdate.JustUpdated;
            if (news.Count > 0)
            {
                var body = string.Join("\n", news.Select(n => n.text));
                var bs = new GUIStyle(sMuted) { fontSize = 12, wordWrap = true };
                float bh = bs.CalcHeight(new GUIContent(body), cw - 28);
                var u = new Rect(x, y, cw, 40 + bh + 12);
                Box(u, new Color(accent.r, accent.g, accent.b, 0.16f), 10);
                GUI.Label(new Rect(u.x + 14, u.y + 10, cw - 90, 20), "Updated to " + FlexUpdate.Version + " — what's new", new GUIStyle(sSideTitle) { fontSize = 13 });
                if (GUI.Button(new Rect(u.xMax - 60, u.y + 8, 50, 24), "OK", new GUIStyle(sBtn) { normal = { textColor = accent } })) FlexUpdate.Seen();
                GUI.Label(new Rect(u.x + 14, u.y + 36, cw - 28, bh), body, bs);
                y += u.height + 10;
            }
            if (FlexUpdate.Available != null && Banner(ref y, x, cw, "A new version of FlexLab", FlexUpdate.Coming.Count > 0 ? FlexUpdate.Coming[0].text.Split('\n')[0].TrimStart('-', ' ') : FlexUpdate.Note, "Update")) FlexUpdate.Update();
            var fl = LiveSession.FlexLabNote;   // one FlexLab version per room
            if (fl.text != null && Banner(ref y, x, cw, fl.update ? "Update FlexLab to match the room" : "The room runs different FlexLab versions", fl.text, fl.update ? "Update" : "")) FlexUpdate.Update();
            if (FlexSetup.Busy) Banner(ref y, x, cw, "Installing…", FlexSetup.Note, "");
            else if (FlexSetup.Now.Count > 0) { if (Banner(ref y, x, cw, "FlexLab AI needs " + string.Join(" and ", FlexSetup.Now), FlexSetup.Note.Length > 0 ? FlexSetup.Note : "to change the open scene — about a minute", "Install")) FlexSetup.Install(); }
            else if (FlexSetup.ClaudeMissing && Banner(ref y, x, cw, "FlexLab AI needs Claude Code", "the Claude app or Claude Code, signed in to your subscription", "Get it")) Application.OpenURL("https://claude.ai/download");

            // ── FlexLab AI ──
            var ai = new Rect(x, y, cw, 52);
            bool aiHov = Over(ai);
            Box(ai, aiHov ? Color.Lerp(accent, Color.white, 0.1f) : accent, 12);
            IconTube(new Rect(ai.x + 14, ai.y, 26, ai.height), Color.white, 22);
            GUI.Label(new Rect(ai.x + 44, ai.y + 8, cw - 60, 18), "FlexLab AI", new GUIStyle(sTitle) { fontSize = 14, normal = { textColor = Color.white } });
            GUI.Label(new Rect(ai.x + 44, ai.y + 27, cw - 60, 16), Fit(LiveAgent.Busy ? "working: " + (LiveAgent.Now ?? "thinking") + "…" : "tell it what to make — it builds and checks it in the game", sSideSub, cw - 60),
                new GUIStyle(sSideSub) { normal = { textColor = new Color(1, 1, 1, 0.85f) } });
            if (GUI.Button(ai, GUIContent.none, GUIStyle.none)) LiveAgentWindow.Open();
            y += 52 + 8;

            // ── what is happening now: one line ──
            var hs = new GUIStyle(sMuted) { fontSize = 12, wordWrap = true };
            var line1 = head + (hint.Length > 0 ? " — " + hint : "");
            if (LiveNet.Expect > 0) line1 = $"Getting the room's state… {LiveNet.Got / 1048576f:0.0} of {LiveNet.Expect / 1048576f:0.0} MB ({100 * LiveNet.Got / Math.Max(1, LiveNet.Expect)}%)";
            float lh = hs.CalcHeight(new GUIContent(line1), cw - 20);
            Box(new Rect(x + 2, y + 5, 8, 8), new Color(color.r, color.g, color.b, pa), 4);
            GUI.Label(new Rect(x + 18, y, cw - 20, lh), line1, hs);
            y += lh + 10;

            // in Play: undo / restart; in a room: send code — small buttons
            var hot = Hot.HotReload.Active;
            var acts = new System.Collections.Generic.List<(string label, Action act)>();
            if (hot && Hot.HotReload.CanUndo) acts.Add(("↩ Undo last edit", (Action)Hot.HotReload.UndoLast));
            if (hot) acts.Add(("▶ Restart the game", (Action)RestartPrompt.RestartNow));
            if (CodeGate.Ready.Count > 0) acts.Add(("↑ Send to team (" + CodeGate.Ready.Count + ")", () => CodeGate.SendReady()));
            if (acts.Count > 0)
            {
                float bx = x;
                foreach (var (label, act) in acts)
                {
                    float bw = sBtn.CalcSize(new GUIContent(label)).x + 24;
                    if (Pill(new Rect(bx, y, bw, 28), label, false)) act();
                    bx += bw + 8;
                }
                y += 36;
            }
            foreach (var kv in CodeGate.Blocked) y = Note(x, y, cw, $"{Path.GetFileName(kv.Key)} hasn't gone to the team yet — it has an error:\n{kv.Value}", Orange) + 6;

            // ── four tiles ──
            var checkedAt = Checked();
            float gap = 8, tw4 = (cw - gap * 3) / 4, th = 70;
            var t1 = new Rect(x, y, tw4, th); var t2 = new Rect(x + (tw4 + gap), y, tw4, th); var t3 = new Rect(x + (tw4 + gap) * 2, y, tw4, th); var t4 = new Rect(x + (tw4 + gap) * 3, y, tw4, th);
            if (Tile(t1, "✓", "Check", checkedAt != null ? checkedAt : "~15 s", !EditorApplication.isPlaying, checkedAt != null ? Green : (Color?)null, "Check that everything works (self-check)")) SelfCheck.Run();
            if (Tile(t2, "⊸", "Commit", !FlexGit.CanSave ? "host only" : FlexGit.Busy ? "saving…" : "no push", FlexGit.CanSave && !FlexGit.Busy, commit != null ? accent : (Color?)null, "Commit to git: pick what goes in"))
            {
                if (commit == null) { commit = new CommitPopup(); commit.Start(this); reveal = "commit"; }
                else { commit.Stop(); commit = null; }
            }
            if (Tile(t3, "↺", "Restore", "autosave", true, null, "Restore from autosave (snapshots every 2 min)")) GetWindow<RestoreWindow>("Restore").Load();
            var teamSub = LiveSession.Active ? (LiveSession.IsHost ? "host" : "in a room") + " · " + (FlexVoice.People.Count > 0 ? FlexVoice.People.Count : (LiveSession.Net?.Peers.Count ?? 0) + 1) : "work together";
            if (Tile(t4, "☍", "Team", teamSub, true, LiveSession.Active ? Green : (Color?)null, "Open a room or join one; who is in it, voice")) { showTeam = !showTeam; EditorPrefs.SetBool("FlexLab.Live.UI.Team", showTeam); if (showTeam) reveal = "team"; }
            y += th + 10;
            if (commit != null) { float c0 = y; y = commit.Inline(x, y, cw) + 10; Mark("commit", c0, y); }
            else if (FlexGit.Last.Length > 0) y = Hint(x, y, cw, FlexGit.Last) + 4;
            if (showTeam) { float t0 = y; Box(new Rect(x, y, cw, 1), line, 0); y = Team(x, y + 10, cw); Mark("team", t0, y); }

            y = Report(x, y + 4, cw) + 12;

            // ── settings: a plaque that clearly opens ──
            float s0 = y;
            var sp = new Rect(x, y, cw, 48);
            bool spHov = Over(sp);
            Box(sp, spHov ? hover : field, 12); Frame(sp, line, 12);
            EditorGUIUtility.AddCursorRect(sp, MouseCursor.Link);
            GUI.Label(new Rect(x + 16, y + 7, cw - 60, 18), "Settings", new GUIStyle(sTitle) { fontSize = 13 });
            GUI.Label(new Rect(x + 16, y + 26, cw - 60, 16), "code in Play, voice, FlexLab AI access, autosave, dictation…", sSideSub);
            GUI.Label(new Rect(sp.xMax - 40, y, 26, 48), showSettings ? "▾" : "▸", new GUIStyle(sTitle) { fontSize = 16, alignment = TextAnchor.MiddleCenter, normal = { textColor = muted } });
            if (GUI.Button(sp, GUIContent.none, GUIStyle.none)) { showSettings = !showSettings; if (showSettings) reveal = "settings"; }
            y += 56;
            if (showSettings) { y = Settings(x, y, cw) + 6; Mark("settings", s0, y); }

            // ── updates: two real buttons; a moving bar while something loads ──
            float hw = (cw - 8) / 2, u0 = y;
            bool busy = FlexUpdate.Checking || FlexUpdate.Updating;
            var upLabel = FlexUpdate.Updating ? "Updating…" : FlexUpdate.Checking ? "Checking…" : FlexUpdate.Available != null ? "↓  Update FlexLab" : "↻  Check for updates";
            if (Pill(new Rect(x, y, hw, 36), upLabel, FlexUpdate.Available != null) && !busy) { if (FlexUpdate.Available != null) FlexUpdate.Update(); else FlexUpdate.CheckNow(); }
            if (Pill(new Rect(x + hw + 8, y, hw, 36), showLog ? "Hide what's new" : "What's new", false)) { showLog = !showLog; if (showLog) reveal = "update"; }
            y += 44;
            if (busy)
            {
                var track = new Rect(x, y, cw, 4);
                Box(track, field, 2);
                float t = (float)(EditorApplication.timeSinceStartup % 1.4 / 1.4);
                Box(new Rect(track.x + (track.width - track.width * 0.3f) * Mathf.PingPong(t * 2, 1), track.y, track.width * 0.3f, 4), accent, 2);
                y += 10;
                y = Hint(x, y, cw, FlexUpdate.Updating ? "Downloading the new FlexLab — Unity will reload scripts by itself in a moment." : "Checking GitHub for a newer FlexLab…");
                Repaint();
            }
            if (FlexUpdate.Asked && FlexUpdate.Note.Length > 0 && !busy)   // the answer to "Check for updates", right here instead of a popup (not while it's still working)
                y = Note(x + 4, y, cw - 4, FlexUpdate.UpToDate ? $"FlexLab {FlexUpdate.Version} is the newest version." : FlexUpdate.Available != null ? "A new version is out — press Update (what's new is at the top)." : FlexUpdate.Note, FlexUpdate.UpToDate ? Green : Orange) + 8;
            if (showLog) foreach (var c in FlexUpdate.Local.Take(3)) y = Hint(x + 4, y + 4, cw - 4, c.version + "\n" + c.text) + 4;

            Mark("update", u0, y);
            if (Paint)
            {
                contentH = y + 20;
                if (revTop >= 0)
                {   // the whole thing in view; if it's taller than the window, its top
                    scroll.y = Mathf.Max(0, Mathf.Min(Mathf.Max(scroll.y, revBot + 12 - H), revTop - 12));
                    revTop = -1; Repaint();
                }
                reveal = "";
                // after "Check for updates" / "Update": whatever the answer is, show it (it appears at the bottom)
                var upState = FlexUpdate.Asked ? (FlexUpdate.Checking + "|" + FlexUpdate.Updating + "|" + FlexUpdate.Available + "|" + FlexUpdate.Note) : "";
                if (upState != lastUpState) { if (upState.Length > 0) { reveal = "update"; Repaint(); } lastUpState = upState; }
            }
            GUI.EndScrollView();
        }

        /// "Report a problem or an idea" right in the window: a text field, the Console errors attached, Send → the FlexLab team.
        float Report(float x, float y, float cw)
        {
            if (fbSending != null && fbSending.IsCompleted)
            {
                fbResult = fbSending.IsFaulted ? "not sent: " + fbSending.Exception?.InnerException?.Message : fbSending.Result; fbSending = null;
                if (fbResult.StartsWith("sent"))
                {
                    fbText = "";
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

            var fbSig = fbFiles.Count + "|" + fbResult;   // a file attached or the answer to Send → show the card
            if (fbSig != lastFb) { reveal = "report"; lastFb = fbSig; Repaint(); }
            int errs = FlexReport.PendingCount;
            float attH = fbFiles.Count > 0 ? 58 : 0;
            float h = 172 + attH, y0 = y;
            var card = new Rect(x, y, cw, h);
            Box(card, field, 12); Frame(card, errs > 0 ? new Color(Red.r, Red.g, Red.b, 0.55f) : line, 12, errs > 0 ? 1.5f : 1);
            GUI.Label(new Rect(x + 14, y + 10, cw - 80, 20), "Report a problem or an idea", new GUIStyle(sTitle) { fontSize = 13 });
            if (errs > 0)
            {
                var badge = new GUIStyle(sBtn) { fontSize = 11, alignment = TextAnchor.MiddleCenter, normal = { textColor = Color.white } };
                var bt = errs > 99 ? "99+" : errs.ToString(); float bw = Mathf.Max(22, badge.CalcSize(new GUIContent(bt)).x + 12);
                Box(new Rect(card.xMax - 14 - bw, y + 10, bw, 20), Red, 10);
                GUI.Label(new Rect(card.xMax - 14 - bw, y + 10, bw, 20), new GUIContent(bt, "errors in the Console"), badge);
            }
            if (fbFiles.Count > 0)
            {   // attached, above the text — like in a chat: pictures as thumbnails, other files as chips; ✕ removes
                float ax = x + 12, ay = y + 36;
                foreach (var f in fbFiles.ToList())
                {
                    var name = Path.GetFileName(f);
                    var tex = FlexSystem.IsImage(f) ? LiveAgentWindow.Thumb(f) : null;
                    float tw = tex ? 50 : Mathf.Min(180, sChip.CalcSize(new GUIContent(name)).x + 52);
                    var tile = new Rect(ax, ay, tw, 50);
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
            var box = new Rect(x + 12, y + 38, cw - 24, 66);
            Box(box, bg, 8); Frame(box, line, 8);
            GUI.SetNextControlName("fbText");
            fbText = EditorGUI.TextArea(new Rect(box.x + 8, box.y + 6, box.width - 16, box.height - 12), fbText, sInput);
            if (Event.current.type == EventType.Repaint) fbFocused = GUI.GetNameOfFocusedControl() == "fbText";
            if (fbText.Length == 0) GUI.Label(new Rect(box.x + 8, box.y + 6, box.width - 16, 18), "What broke, or what you'd like… (Ctrl/Cmd+V a screenshot)", sHint);
            fbErrors = Switch(new Rect(x + 6, y + 110, cw - 170, 30), errs > 0 ? $"Attach Console errors ({errs})" : "Attach Console errors", fbErrors);
            var send = new Rect(card.xMax - 12 - 100, y + 112, 100, 28);
            if (Pill(send, fbSending != null ? "Sending…" : "Send", true) && fbSending == null && fbText.Trim().Length > 0) fbSending = FlexReport.SendFeedback(fbText, fbErrors, fbFiles.ToList());
            var plus = new Rect(send.x - 34, send.y, 28, 28);
            if (IconButton(plus, IconPlus, "Attach a screenshot or any file (or Ctrl/Cmd+V into the text)"))
            {
                var menu = new GenericMenu();
                menu.AddItem(new GUIContent("Screenshot of an area"), false, () => FlexSystem.AreaShot(FeedbackDir, p => { fbFiles.Add(p); Repaint(); }));
                menu.AddItem(new GUIContent("File…"), false, () => { var p = EditorUtility.OpenFilePanel("Attach a file", "", ""); if (!string.IsNullOrEmpty(p)) { fbFiles.Add(p); Repaint(); } });
                menu.DropDown(plus);
            }
            var msg = fbResult.Length > 0 ? fbResult : FlexReport.Status.Length > 0 ? FlexReport.Status : "goes straight to the FlexLab team";
            bool needGh = msg.Contains("GitHub CLI");
            if (needGh)
            {   // nothing goes out without the person's GitHub login: say it plainly and show where to get it
                var get = new Rect(card.xMax - 12 - 150, y + 143, 150, 22);
                GUI.Label(new Rect(x + 14, y + 146, cw - 190, 18), Fit("Saved, not sent yet — needs GitHub CLI (gh) signed in", sSideSub, cw - 190), new GUIStyle(sSideSub) { normal = { textColor = Orange } });
                if (Pill(get, "Get GitHub CLI", false))
                {
                    EditorGUIUtility.systemCopyBuffer = "gh auth login";
                    Application.OpenURL("https://cli.github.com");
                    fbResult = "install it, then run `gh auth login` in a terminal (copied) — saved reports go out by themselves";
                }
            }
            else GUI.Label(new Rect(x + 14, y + 146, cw - 28, 18), Fit(msg, sSideSub, cw - 28), new GUIStyle(sSideSub) { normal = { textColor = fbResult.StartsWith("sent") ? Green : muted } });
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
            if (first.Contains(" RESTART ")) return ("Game restart needed", "part of the edit applies after Restart the game (≈5 s, everything comes back)", Orange, false);
            if (first.Contains("RESTARTING")) return ("Restarting the game…", "", Orange, false);
            return ("Game is running", Hot.HotReload.Applied > 0 ? $"edits applied: {Hot.HotReload.Applied}" : "edit code and save — it's in the game in half a second", Green, true);
        }

        /// A square tile: icon, title, a grey line under it; true when clicked.
        static bool Tile(Rect r, string icon, string title, string sub, bool on, Color? tint, string tip)
        {
            bool hov = on && Over(r);
            Box(r, hov ? hover : field, 12); Frame(r, line, 12);
            var ic = tint ?? accent;
            GUI.Label(new Rect(r.x, r.y + 8, r.width, 22), icon, new GUIStyle(sBtn) { fontSize = 16, alignment = TextAnchor.MiddleCenter, normal = { textColor = on ? ic : faint } });
            GUI.Label(new Rect(r.x + 4, r.y + 31, r.width - 8, 18), title, new GUIStyle(sSideTitle) { fontSize = 12, alignment = TextAnchor.MiddleCenter, normal = { textColor = on ? text : faint } });
            var ss = new GUIStyle(sSideSub) { fontSize = 10, alignment = TextAnchor.MiddleCenter };
            GUI.Label(new Rect(r.x + 4, r.y + 48, r.width - 8, 16), Fit(sub, ss, r.width - 8), ss);
            return GUI.Button(r, new GUIContent("", tip), GUIStyle.none) && on;
        }

        /// A one-line banner with a button word on the right; true when clicked.
        static bool Banner(ref float y, float x, float cw, string title, string sub, string btn)
        {
            var s = new Rect(x, y, cw, 46);
            bool sh = btn.Length > 0 && Over(s);
            Box(s, new Color(accent.r, accent.g, accent.b, sh ? 0.28f : 0.18f), 10);
            GUI.Label(new Rect(s.x + 14, s.y + 5, cw - 110, 18), Fit(title, sSideTitle, cw - 110), new GUIStyle(sSideTitle) { fontSize = 12 });
            GUI.Label(new Rect(s.x + 14, s.y + 24, cw - 110, 16), Fit(sub ?? "", sSideSub, cw - 110), sSideSub);
            GUI.Label(new Rect(s.xMax - 100, s.y, 86, 46), btn, new GUIStyle(sBtn) { alignment = TextAnchor.MiddleRight, normal = { textColor = accent } });
            y += 54;
            return btn.Length > 0 && GUI.Button(s, GUIContent.none, GUIStyle.none);
        }

        /// A text button in a row ("Feedback · Update · What's new"): on hover it gets a rounded background and a hand cursor; true when clicked.
        static bool Link(ref float x, float y, string label, bool strong = false)
        {
            var st = new GUIStyle(sSideSub) { fontSize = 13, alignment = TextAnchor.MiddleCenter, normal = { textColor = strong ? accent : muted } };
            var sz = st.CalcSize(new GUIContent(label));
            var r = new Rect(x, y, sz.x + 24, 32);
            EditorGUIUtility.AddCursorRect(r, MouseCursor.Link);
            if (Over(r))
            {
                Box(r, hover, 8); Frame(r, line, 8);
                st.normal.textColor = strong ? Color.Lerp(accent, Color.white, 0.2f) : text;
            }
            GUI.Label(r, label, st);
            x += r.width + 6;
            return GUI.Button(r, GUIContent.none, GUIStyle.none);
        }

        /// A rounded card of action rows (icon, title, grey hint); runs the action on click.
        static float Card(float x, float y, float cw, (string icon, string title, string hint, bool on, Action act)[] rows)
        {
            var card = new Rect(x, y, cw, rows.Length * 44);
            Box(card, field, 12); Frame(card, line, 12);
            for (int i = 0; i < rows.Length; i++)
            {
                var r = new Rect(x, y + i * 44, cw, 44);
                if (i > 0) Box(new Rect(r.x + 48, r.y, r.width - 60, 1), line, 0);
                if (ActionRow(r, rows[i].icon, rows[i].title, rows[i].hint, rows[i].on)) rows[i].act();
            }
            return y + card.height;
        }

        static bool ActionRow(Rect r, string icon, string title, string hint, bool on)
        {
            bool hov = on && Over(r);
            if (hov) Box(new Rect(r.x + 4, r.y + 4, r.width - 8, r.height - 8), hover, 8);
            var ic = new Rect(r.x + 14, r.y + 10, 24, 24);
            Box(ic, new Color(accent.r, accent.g, accent.b, on ? 0.16f : 0.06f), 12);
            GUI.Label(ic, icon, new GUIStyle(sBtn) { fontSize = 12, normal = { textColor = on ? accent : faint } });
            var ts = new GUIStyle(sSideTitle) { fontSize = 13, alignment = TextAnchor.MiddleLeft, normal = { textColor = on ? text : faint } };
            float tw = ts.CalcSize(new GUIContent(title)).x;
            GUI.Label(new Rect(r.x + 48, r.y, tw + 4, r.height), title, ts);
            var hs = new GUIStyle(sSideSub) { alignment = TextAnchor.MiddleRight };
            float left = r.x + 48 + tw + 12, w = r.xMax - 14 - left;
            if (w > 40) GUI.Label(new Rect(left, r.y, w, r.height), Fit(hint, hs, w), hs);
            return on && GUI.Button(r, GUIContent.none, GUIStyle.none);
        }

        static float Note(float x, float y, float cw, string msg, Color c)
        {
            var st = new GUIStyle(sMuted) { fontSize = 11, normal = { textColor = c } };
            float h = st.CalcHeight(new GUIContent(msg), cw - 24) + 14;
            Box(new Rect(x, y, cw, h), new Color(c.r, c.g, c.b, 0.12f), 10);
            GUI.Label(new Rect(x + 12, y + 7, cw - 24, h - 14), msg, st);
            return y + h;
        }

        /// A section header: title and a chevron; click folds/unfolds. Returns true when clicked.
        static bool Section(ref float y, float x, float cw, string title, bool open, out bool now)
        {
            var r = new Rect(x, y, cw, 34);
            if (Over(r)) Box(r, hover, 8);
            GUI.Label(new Rect(x + 10, y, 16, 34), open ? "▾" : "▸", new GUIStyle(sChip) { normal = { textColor = muted } });
            GUI.Label(new Rect(x + 26, y, cw - 36, 34), title, new GUIStyle(sTitle) { fontSize = 13 });
            y += 36;
            now = !open;
            return GUI.Button(r, GUIContent.none, GUIStyle.none);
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
                if (Pill(new Rect(ix, y, iw, 34), "Open room", true)) { Save(); LiveSession.Start(true, null, Port(), hostKey); if (FlexTunnel.Exe() != null) FlexTunnel.Start(Port()); }
                y += 34 + 16;
                hostH = y - y0;
                y += 14;

                // Card 2 — join: the link and the key from the host
                y0 = y;
                CardBack(x, y0, cw, joinH);
                y = Heading(ix, y0 + 14, iw, "Join a room");
                address = Field(new Rect(ix, y, iw, 46), "Room link", address, false, "paste it here"); y += 54;
                key = Field(new Rect(ix, y, iw, 46), "Room key", key, true); y += 54;
                if (Pill(new Rect(ix, y, iw, 34), "Join", true))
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
                y = Hint(x, y, cw, "Save code, a prefab, a material, data: everyone gets it at once.");
                foreach (var (who, path) in CodeVersions.Mismatches().Take(5)) y = Note(x, y, cw, $"{who} has a different version of {Path.GetFileName(path)}. Wait until it arrives.", muted) + 6;
                if (LiveSession.Sync?.LastNote != null) y = Note(x, y, cw, LiveSession.Sync.LastNote, Orange) + 6;
                if (PlayTogether.Status.Length > 0) y = Hint(x, y, cw, PlayTogether.Status);
                if (Pill(new Rect(x, y + 4, cw, 30), net.IsHost ? "Close room" : "Leave room", false)) LiveSession.Stop();
                y += 40;
            }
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
            if (Pill(new Rect(x, y, cw, 30), label, false) && !FlexTunnel.Running && !FlexTunnel.Installing)
            {
                if (FlexTunnel.Exe() == null) FlexTunnel.Install(); else FlexTunnel.Start(Port());
            }
            y += 36;
            if (FlexTunnel.Status.Length > 0) y = Hint(x, y, cw, FlexTunnel.Status);
            return y;
        }

        float Settings(float x, float y, float cw)
        {
            x += 4; cw -= 4;
            void S(string label, bool v, Action<bool> set) { var n = Switch(new Rect(x, y, cw, 34), label, v); if (n != v) set(n); y += 36; }
            S("Edit code right in the game", Hot.HotReload.Enabled, v => Hot.HotReload.Enabled = v);
            S("Game restart keeps the game state", Hot.HotState.Enabled, v => Hot.HotState.Enabled = v);
            S("Numbers changed in Inspector during Play stay after Play", Hot.HotTweaks.Enabled, v => Hot.HotTweaks.Enabled = v);
            S("Things made in Play (objects, components) stay", Hot.HotKeep.Enabled, v => Hot.HotKeep.Enabled = v);
            S("A broken edit undoes itself", Hot.HotReload.AutoRollback, v => Hot.HotReload.AutoRollback = v);
            S("Game keeps running when Unity is not in focus", Hot.HotReload.KeepTicking, v => Hot.HotReload.KeepTicking = v);
            S("Play together: everyone joins the host's game", PlayTogether.Enabled, v => PlayTogether.Enabled = v);
            S("Send my code to the team only by button", CodeGate.LocalFirst, v => CodeGate.LocalFirst = v);
            S("Autosave (snapshots in git, every 2 min)", Autosave.Enabled, v => Autosave.Enabled = v);
            S("Save to git after every Play", FlexGit.AfterEveryPlay, v => FlexGit.AfterEveryPlay = v);
            S("Voice chat in the room (everyone hears everyone)", FlexVoice.Enabled, v => FlexVoice.Enabled = v);
            S("Walkie-talkie: talk only while holding ` (left of 1)", FlexVoice.PushToTalk, v => FlexVoice.PushToTalk = v);
            S("FlexLab AI: full access (your apps, MCP servers, any command)", LiveAgent.FullAccess, v => LiveAgent.FullAccess = v);
            S("Send errors to the FlexLab team (GitHub issues, your login)", FlexReport.Enabled, v => FlexReport.Enabled = v);
            S("Dictation through Groq (off — Chrome, words appear live)", FlexDictation.GroqOn, v => FlexDictation.GroqOn = v);
            if (FlexDictation.GroqOn)
            {
                var gk = Field(new Rect(x + 6, y + 4, cw - 6, 46), "Your own Groq key (optional — a built-in one is used without it; stays on this computer)", FlexDictation.GroqKey, true);
                if (gk != FlexDictation.GroqKey) FlexDictation.GroqKey = gk;
                y += 54;
            }
            port = Field(new Rect(x + 6, y + 4, 120, 46), "Room port", port);
            return y + 62;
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

        /// When the self-check last passed (from its report), or null.
        static DateTime checkedTime; static string checkedText;
        static string Checked()
        {
            const string f = "Library/FlexLabLive/selfcheck.txt";
            try
            {
                if (!File.Exists(f)) return null;
                var mt = File.GetLastWriteTime(f);
                if (mt != checkedTime) { checkedTime = mt; checkedText = File.ReadAllText(f); }   // read only when the report changed
                if (!checkedText.Contains("RESULT: everything works")) return null;
                var t = File.GetLastWriteTime(f);
                return (t.Date == DateTime.Today ? "today " : t.ToString("d MMM ", System.Globalization.CultureInfo.InvariantCulture)) + t.ToString("HH:mm");
            }
            catch { return null; }
        }

        int Port() => int.TryParse(port, out var p) ? p : LiveNet.DefaultPort;
        void Save() { EditorPrefs.SetString("FlexLab.Live.Address", address); EditorPrefs.SetString("FlexLab.Live.Key", key); EditorPrefs.SetString("FlexLab.Live.HostKey", hostKey); EditorPrefs.SetInt("FlexLab.Live.Port", Port()); }
    }
}
