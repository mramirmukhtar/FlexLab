# What's new in FlexLab

## Unreleased
- FlexLab AI in a window of its own, outside Unity (FlexLab → FlexLab AI Window, or the chat window's ⋮ → Open outside Unity): the same chat with the same look, served by FlexLab's tools front, so it stays usable while Unity compiles and reloads scripts. Type, switch chats, scroll, attach; a message sent during a reload shows "sending…" and goes the moment Unity is back, and a bar says what Unity is doing. Files and folders come in with their real paths through the system's own Open dialog (+ → Files… / Folder…) or by copying them in Finder / Explorer and pasting; a dropped or pasted picture is kept as a file. It opens as a Chrome / Edge app window, or a tab of the default browser.
- The FlexLab AI window outside Unity does what the chat window in Unity does: dictation (same language and engine), `@` mentions of objects, their components and assets, one-click attaching of what is selected in Unity, the + menu (Pins, Sketch, Record my input, Copy for another agent, Send via FlexLab MCP…), `/` skill hints and the Tab suggestion, paste of things copied in Unity, real paths for files and folders dropped on it (macOS), the file panel beside the chat with picture zoom and links to scene objects, Open in Claude, Commit, Replay, the "New" line, the update bar, the window menu (New window, Rewind outside agent's last turn…, Open conversation from Claude app or terminal), double-click rename, Cmd-click for a new window and the right-click menu on text. Long chats stay cheap: only the changed end of a chat is sent.
- The FlexLab AI window outside Unity keeps what you send: a message typed while Unity is closed, compiling or reloading waits in the page and goes when Unity is back (one that waited over 10 minutes is held with Edit and Resend instead), each one goes once and in order, and a message Unity refuses shows why under it. Drafts and attachments survive a page reload; dropping or pasting several files attaches all of them. Rewind asks its question in the page; an agent error shows with Fix this; setup problems (no Claude Code found) show a card with what FlexLab looked at; the limits card, model and mode menus match the Unity window. The page and its files are served with a strict content policy and only from FlexLab's own folders. A close-up `Hot.Film` puts the game speed back if Play stops mid-film, uses the game camera's look, and frames falling sparks with their gravity.
- The FlexLab AI window outside Unity, for a team and for long reloads: each window of the page keeps its own chat and a new chat is made in the page at once (no wait for Unity); Stop, rename and a message to the Claude app asked during a long reload are kept, not dropped; an open page loads itself again after FlexLab updates; its drafts are kept per project; a file dropped without its path (Windows) is still the project's own file when the project has one with the same name and bytes, and a remaining copy says "copy" on its tile; `@name` has a pill and a tile can be dragged into the text; links work in every answer of a chat; no notice or beep while the page is the window in front; an Undo of a commit that conflicts leaves nothing half done.

## 0.6.111 — 2026-12-12
- `Hot.Shot`: `Hot.Shot("name", cam)` with a camera of your own is that camera's view (it used to frame the camera object itself — a picture of a wall). A close shot of a thing now sees meshes without colliders as in the way and, in a closed room, stands where there is room, with a wider lens when it must. Its result line says whether the thing is in clear view, partly hidden, or a BAD PICTURE and what hides it, and a run whose shot is bad no longer says a look check isn't needed.
- A Play that an agent's own run code entered is the agent's Play: no restart window there — the agent's next run restarts it by itself. A Play you started still asks.
- Fewer restart asks after an edit: only a field that keeps an old value under a new initializer counts; added or removed fields and attribute-only edits no longer ask.

## 0.6.110 — 2026-12-11
- A frozen Unity is restarted by FlexLab itself (macOS): when Unity's main thread stops for good (a deadlock: no processor use, waiting on a lock) while agents use its tools, FlexLab's tools front — outside Unity — checks that it really is frozen (not compiling, importing, in a dialog or under a debugger), asks the person with a dialog that goes on by itself after a minute, force-quits only that project's Unity, checks there is enough free memory and opens the project again in the same Unity. Every agent keeps the same address and its waiting call goes on; the answer says what happened and that unsaved scene edits are lost. An agent can ask for it with `run {play:"restart-editor"}`; Unity's own scene backup is put aside in Library/FlexLabLive/scene-backups.

## 0.6.109 — 2026-12-11
- FlexLab AI no longer says "done" before its own final check: a request ends when FlexLab's end-of-request check lets it, so when that check sends the agent back (tasks left on its list, the project doesn't compile) the files stay held and the Play stays on until the work is really finished.
- Every request is about 3,000 characters cheaper: FlexLab's tool descriptions are shorter, and `input` / `recorder` are left out of the list while there are no input recordings or Replay is off (they still answer if called).
- Two outside agents working with one Unity no longer get each other's results: a run that answered "still running" goes back only to the agent that started it.

## 0.6.108 — 2026-12-11
- A chat whose Claude Code conversation was deleted (in the Claude app, or cleaned up) works again: instead of "Not sent" on every message, the message goes into a new conversation that gets a summary of what the chat kept, and the chat says so in one line.
- With Replay switched off, the Replay / Last replay button no longer shows in the chat or the send window.
- A check outside Play is no longer stopped by "loop ran longer than 5 s" when its own compile or its earlier steps took that long: the limit counts one uninterrupted stretch of the check's code, 5 s in Play and 20 s outside it, and the error says how to allow a long job.
- Typing in the FlexLab AI chat is no longer cut by a script reload or a Play switch after a pause to think: with an unsent message in the input (or the cursor in another FlexLab text field) they wait up to 30 s after the last key, not 5; the lock is taken at the key itself; FlexLab leaving a forgotten Play waits for the typing too.

## 0.6.107 — 2026-12-11
- The first request after a script reload or an editor restart starts sooner: the slow parts of the project facts are kept on disk (they took 21 s to rebuild in a large project).
- FlexLab AI answers in Russian when the request is Russian with many class names in it, and follows its rules on how to talk to the person again (short answers, no jargon).
- A Play that FlexLab AI starts for its checks runs without sound; the sound is back when that Play ends. EditorPrefs `FlexLab.Live.AgentPlaySound` = true keeps it.
- After a check the game is put back more fully: public and serialized fields (`public int hp`) go back too, except what you changed in the Inspector since; so do values of code made in this Play and `Time.timeScale`; held mouse buttons are released.
- `run {done:[...]}` closes several tasks with one check and works with `recheck`; project tests compile saved code first; `Hot.Path` and `Hot.Log` work; `UnityEngine.UI`, `TMPro` and `Random` resolve in a check without a using.
- The agent can see an effect that lives a few frames (sparks, a muzzle or hit flash, a short particle burst): `Hot.Film("name", effect, 0.2f)` films the effect itself up close, every game frame as one picture, optionally slowed down (`slow: 4`), and tells when the picture changed frame by frame (`diff: true` adds a picture of only the change). No Python, ffmpeg or OpenCV needed.
- A check that starts from the savepoint (`fresh`) now also puts back the runtime state of the game's own scripts: health left, ammo, timers, flags and the like (simple fields the Inspector doesn't hold, and each script's enabled flag). A second run of a check no longer fails because the first one left a dummy at 40 HP. Values you tune in the Inspector are never put back.
- Going back to the savepoint no longer destroys objects that a list in the game's own code still holds (a sound or effect pool filled on first use). Before, the game's next sound threw `MissingReferenceException` and the check's rows after it failed. Objects with the game's scripts made since (a mine, an enemy) are still removed. The result line says what was left.
- `run {play:"restart", recheck:true}` restarts Play and then rechecks; before, the restart was dropped without a word. A named check reruns by name after a Play restart even if it never fully passed, and a bare `recheck` in a Play with nothing kept yet runs the saved checks.
- When a check reports lag, the agent can now name the method behind it: its help says how to record 200 frames with Unity's profiler from the command line and read the game's heaviest methods and allocations (about 10 s). Tried on a shooting-range scene.
- The Console no longer shows "FlexLab AI script check: couldn't start: Exception has been thrown by the target of an invocation" after the agent's first run: that was the script check's warm-up being stopped, as it should be, for a script reload. A real failure of the check now says its own cause.

## 0.6.106 — 2026-12-10
- FlexLab → Branches: the team's branch graph (the Branch Storyline extension's own page and graph code, used where it is installed) in its own window beside Unity, current by itself, with Fetch. View only: its menu actions stay in VS Code or Rider.
- The FlexLab MCP menu item is just "FlexLab MCP".
- A message to FlexLab AI shows in the chat the moment you press Enter, marked "sending…"; the work before it reaches the agent (a checkpoint, project facts, starting Claude Code) runs right after, and Unity no longer sits frozen with your text gone and no message. If it doesn't get through, or Claude Code refuses it at once (sign-in, limit, a model you don't have), the message says why with Resend and Edit (Edit puts the text and its attachments back in the input).
- A click or scroll in the FlexLab AI window holds a script reload for 2 s, so it doesn't freeze the window in the middle of what you do.
- Replay (the Black Box) is off by default, for everyone, and its switch is in the FlexLab window itself, under the in-Play buttons (no longer in Advanced). Off means nothing at all runs: no capture, no console hook, its textures and buffers freed. On, it costs less: the moving things are found every 5 s with their paths and components taken then (not 10 times a second), frames are 960 wide. In a Play the agent entered for its checks nothing is recorded until an agent asks for the recorder, so its checks and their lag numbers aren't slowed by it. An agent asking for a replay while it is off is told so and what to use instead.

## 0.6.105 — 2026-12-10
- The "New code needs a restart" window no longer comes up in a Play the agent started for its checks. Nobody plays there, and the agent's next check restarts Play by itself. In a Play you started yourself it still asks.

## 0.6.104 — 2026-12-10
- `Hot.Shot(name, target)` is one picture of the thing itself, framed close from its open side, not a 2×2 sheet; its result line says whether the game camera sees it (how much of the view, or what hides it). It frames the meshes the game camera draws: particles, trails, lines, shadow-only parts and trigger zones no longer pull the camera hundreds of metres away so the thing is a dot. `Hot.Shot(name, cam: c)` now really shows that camera's view.
- A sound changed on disk during Play is reloaded with the game's sources that play it stopped first and resumed after, from where they were: Unity's audio thread no longer plays a clip while it is being replaced.
- FlexLab never writes to Unity's Console from a background thread: its messages from timers, sockets and tasks wait for the main thread. One such warning (`run` ended, Unity's main thread had stopped) crashed Unity once its allocator table was full.
- A message from the Claude app or a terminal that waited for FlexLab AI stands after the answer it waited for when the conversation is opened in the Claude app (before, it stood above that answer, and its own reply read as the end of FlexLab AI's).

## 0.6.103 — 2026-12-09
- The FlexLab MCP window shows attachments as the same cards as FlexLab AI's input. Pictures appear as thumbnails, and objects, files, pins, paths and areas as tiles. The cards scroll sideways, a click shows the thing in Unity, and × removes it. A card dragged into the text puts its "@name" where it is dropped, with the same pill behind it. Both windows now use one shared strip (AttachStrip).

## 0.6.102 — 2026-12-09
- The FlexLab MCP window lists the Scene's pins, paths and areas with the other attachments, and the list updates as they are placed. They always went with the copied message, but the window didn't show them. The × on a mark removes it from the Scene.

## 0.6.101 — 2026-12-09
- A message typed in the Claude app now shows in the FlexLab AI chat. The Claude app puts its own reminder block before the person's words, and FlexLab skipped the whole message as Claude Code's own text. Now it reads past the reminder.
- The pictures attached in FlexLab AI go in the message itself, before its text. The conversation opened in the Claude app shows them on the message, and the model sees them right away instead of reading each file. Other attachments (documents, scene objects, pins) stay in the context. Pictures over 3.5 MB, or of kinds the model doesn't take (TGA, BMP), are still read from the file.

## 0.6.100 — 2026-12-09
- The unlabeled ↗ buttons in FlexLab AI are gone. In the chat header, the chat now has an "Open in Claude" button that continues it in the Claude app. In the composer, handing the message to your own agent outside Unity moved into the + menu: "Copy for another agent" and "Send via FlexLab MCP…". Both items are greyed out until there is a message. In a narrow window the header button hides, and "Open in Claude" stays in the chat's menu.

## 0.6.99 — 2026-12-09
- Sending a message in FlexLab AI no longer freezes Unity for seconds. Matching the request's words to the project's classes (added in 0.6.87) looked up the source file of every class before comparing words. Now it compares words first and looks up files only for the few matches. With 2400 classes, preparing a request went from 14.9 s to 0.2 s. A request that still takes over a second to prepare is logged with where the time went.
- Dictation stays on Groq. A silent start (a microphone waking up, Bluetooth headphones) no longer switches dictation to Chrome until Unity restarts. Unity's recording is now judged after 3 s instead of 1.2 s. A first silent start sends only that one dictation through Chrome, and Chrome stays only after a second silent start.

## 0.6.98 — 2026-12-09
- Tasks card: when the list is folded, "Tasks 6/6" sits in the middle of the card. A bigger chevron at the right end opens and closes the finished tasks.
- A commit task now shows its commit ("committed 7ddf8ce"). Before, it showed whatever ran in the game while it was open ("ran in the game").
- Hovering a task's proof explains it. "checks 3/3 pass" means the agent's checks in the game passed. "ran in the game" means code ran in Play but nothing checked the result. "not checked" means the task was marked done with no check of its own.

## 0.6.97 — 2026-12-09
- "Suggest next step" is always on, and its switch is gone from the model menu. The grey guess still shows only when it fits: after a turn, in an empty input, with no question waiting.

## 0.6.96 — 2026-12-09
- Removed "Helpers for big tasks" (the model menu switch, the helper agent and its paragraph in requests). It sped up only the file writing, a small part of a run, and added a plan, extra rule reads and seam fixes. Agents rarely used it, and no run measured a gain. Independent tasks still run in parallel as sub-chats.

## 0.6.95 — 2026-12-09
- The limits ring is sharp. It's drawn from smooth textures with rounded ends instead of lines, which blurred when thick.

## 0.6.94 — 2026-12-09
- The limits ring is back to its earlier size, with a thicker stroke.

## 0.6.93 — 2026-12-09
- The limits ring is bigger and thicker. It's always there and shows the last known limits right away, then updates. Before, it showed up only after the limits came in.
- Hovering the ring shows only the percents ("Week 27% · Fable week 8%"), and nothing while the card is open.
- The limits card's bottom is now really level with the bottom of the message box. Menus were placed from the window's position, which is off by the tab's height. They are now placed from the window's own drawing origin.
- The text under the box ("Opus 5.5 High", "Auto") is a bit bigger.

## 0.6.92 — 2026-12-09
- While dictating, there is no "listening · Russian" text under the message box. The orange mic is enough. Only a problem with dictation is shown there.

## 0.6.91 — 2026-12-09
- The message box looks like Claude Code's. Inside it: + on the left, then the text, then send and the mic on the right. Send is a plain ↵ and shows only when there is something to send. While dictating, the mic lights up in an orange rounded square.
- Under the box, on the right: "Opus 5.5 High" (one menu for model and effort), the mode ("Auto", "Bypass permissions"…), and a ring for the plan's limit. The ring shows the 5-hour limit, or the week when the plan has no 5-hour limit. A click opens all the limits. On the left: dictation status, the chat's context and Play.

## 0.6.90 — 2026-12-09
- The limits card is back to its own size by the chip, and its bottom is level with the bottom of the message box.
- Chat text is 1 pt smaller, and lines inside a paragraph sit a little closer. The space between paragraphs stays the same.

## 0.6.89 — 2026-12-09
- The limits card opens just above the message box and as wide as it, lined up with the chat, instead of over the box.

## 0.6.88 — 2026-12-09
- Every menu in FlexLab AI's window (model, effort, mode, +, the chat's and a picture's menus, context, language, the limits card) is drawn in the window: rounded corners, the dark card background, the chat's font. Checks are orange, and "Recommended" is an orange tag.
- More colour in the chat, kept quiet: `code` in the text is warm orange, list bullets and numbers are orange, quote bars are orange.
- Tasks: the count ("Tasks 2/3") is orange, and passing proofs ("checks 3/3 pass") are green.
- What came while you were away from the window is marked with a "New" line between two wavy orange lines, like in Claude Code. It goes away when you send the next message.

## 0.6.87 — 2026-12-09
- A check that runs past 50 s answers "still running" before the client cuts the call (60 s in Claude Desktop, Cursor and HTTP clients). The check goes on, and the next `run {}` gives its outcome.
- A wait that times out keeps watching a little (up to 3x its time, at most 30 s more). The row still fails, and the result says when the condition became true ("became true at 7.2 s"), so the agent fixes the wait instead of rerunning to find it.
- The `time:` line covers the whole call, including the wait for Unity's turn, Play and saved scripts before the check, and the work after it.
- The agent gets the project's types that match the request's plain English words ("flaps" → `FlapController`), with file:line, in FlexLab AI and with every message from Claude Code outside Unity. Fewer searches before the first edit.
- A Play restart right after an edit that already applied to the running game says it wasn't needed for the code.
- `run {done:"task"}` marks that task completed in FlexLab AI's plan when all its rows pass. No separate `tasks` call is needed.
- Long waits are no longer kept at 1x by a script that only stamps the time (`DateTime.Now.ToString`, a seed, a log line).
- A click on the limits ("5-hour 4% · Week 28%") opens a card with each limit, when it resets and a bar, like in Claude Desktop. The send button and the bars are orange.

## 0.6.86 — 2026-12-09
- A failed check explains itself in one `why:` block: what it tried, what its wait was reading (each part of the condition: last value, nearest value and when), the steps before, input the game didn't take, the game's own types it named with their objects and which of their methods ran this Play (`×0 never ran`), and the console and lag around that moment. Fewer reruns spent guessing.
- The console is read while the check runs: each new error comes with its moment, file and line, the caller, the wait it came in and the row it came before. A check that passes while logging a new error says so and isn't saved. Errors from before the check are counted, not repeated.
- Lag in every check: usual, p95 and worst frame time, and hitches with what caused them (scripts, physics, rendering, GC, what was made in that frame). A pass that hitched says `— but lag`. `Hot.Lag` asserts it, and a saved check remembers its lag.
- Long waits speed up only where the game can't tell. A wait of 5 s or more steps 50 ms of game time per frame, like a 20 fps player, with physics at its usual step: 20 s of game time in about a second when the editor is fast. It proves it by counting the physics steps. It stays at 1x when the game reads real time, is networked or paused, a video is recording, or the editor is slow, and the result says why. The old 2x/4x fast waits and their automatic reruns are gone.
- `Hot.Need` ends a check at a row the rest depends on. Every row and event carries its moment on one clock, and the result ends with where the time went: apply, restore, compile, check, shots.
- Stages and a game map: the facts list the game's debug commands, input actions, saved stages and saved checks. `run {stage:"name", code}` saves the way to a state, and `yield return Hot.Stage("name")` starts a check from it. A stage that no longer works says so instead of failing the check.
- The checker costs under 2 ms a frame even with 30,000 objects in the scene.
- Claude Code in the Claude app or a terminal no longer leaves the game in Play, paused, after its task: when its turn ends, FlexLab leaves the Play the agent entered. From apps that can't signal it (Claude Desktop, Cursor), a paused Play that no agent has used for 10 minutes is left. Your own Play is never stopped.

## 0.6.85 — 2026-12-09
- Saved checks: a named check that fully passes in Play is saved to `FlexLabChecks/<name>.check`, so a mechanic keeps its proof after Play and for teammates. `run {recheck:true, saved:true}` reruns them all as the project's regression suite.
- A check's report names the sounds the game started, each animation clip change and the particle effects that started, so "did it make its sound" is answered by a row instead of a question to you. It also says what a frame cost (frame time, scripts, garbage per frame) and flags a jump since the previous check.
- UI event interfaces (`IPointerClickHandler`, `IDragHandler`, `ISubmitHandler`…) added in Play to a class already in the game work at once, with no Play restart.
- Checks can press a gamepad: `Hot.Press("PadA")`, `Hot.Hold("PadRT")`, `Hot.Stick("left", 0, 1)`.
- FlexLab MCP's `run` takes `everywhere`, so Claude Desktop and Cursor can check a mechanic for everyone in the room, not only the CLI.
- FlexLab AI's rules sent with every request are a third shorter. The details moved into help topics the agent reads when it needs them.

## 0.6.84 — 2026-12-09
- Restore (FlexLab → Restore) never deletes a file git couldn't read (Git LFS, a slow read): before, such a file was deleted as if it wasn't in the snapshot. Nothing is restored unless your project was saved first, and files that couldn't be read are named.
- After a reboot FlexLab no longer takes a terminal shell that got an old chat's process number for that chat (it could end it and what ran in it).
- Rooms: a teammate's delete keeps your unsent edits (Backups) and moves the file to the system trash; a teammate whose laptop sleeps or loses Wi-Fi no longer freezes the host's editor; importing a huge file no longer reads it into memory whole.
- Save with a non-ASCII file name (Cyrillic, CJK) works on Windows.
- Pasting a picture into the feedback field no longer freezes Unity; a port another program holds no longer delays every script reload by seconds.
- The room tunnel works from a folder with an apostrophe in its path; Linux: the setup terminal and dictation's browser are found.
- Play changes' journal can't be left half-written by a crash; Hot undo keeps a script's BOM.

## 0.6.83 — 2026-12-08
- Windows: nothing to check by hand after updating. Once per Unity session FlexLab ends what earlier FlexLab AI chats left running and what still holds the game's ports ("port in use"): a chat's feed, Claude Code or tools relay that no live Unity stands above, and a dictation browser started before. Your own Claude app and terminal are left alone.
- A frozen Unity (a debugger break, a deadlock) no longer holds your Claude Code messages in the project: after 10 s without any answer from Unity the message goes.
- Pasting a picture or files into FlexLab AI's chat no longer freezes Unity while the clipboard is read (seconds on Windows).

## 0.6.82 — 2026-12-08
- Windows: right after updating, a FlexLab AI chat that an older FlexLab started (holding the game's ports, "port in use" on the next Play) is restarted cleanly; its request goes on.
- Windows: the dictation and voice browser, FlexLab MCP's tools front and the room tunnel no longer hold copies of Unity's handles (the game's ports).
- A chat process left from an earlier Unity is taken over only if it is still that chat's shell, never a program that got its number after a reboot (FlexLab could have ended that program later).
- Windows: closing the dictation browser works again (its close command ended itself first).

## 0.6.81 — 2026-12-08
- Unity no longer crashes after a script reload while an agent waits for it (macOS): FlexLab's check for an open dialog, queued while Unity was busy, ran after the reload into code that was gone.
- A hung or busy Unity no longer holds the messages of every Claude Code chat in the project (the Claude app, a terminal): FlexLab's message check waits for Unity at most 1.5 s, up to a minute during a compile, reload or Play change, then the message goes. Before, it could wait 21 minutes.
- Windows: a FlexLab AI message sent during Play no longer leaves the game's ports taken ("port in use" on the next Play, FishNet, FMOD): FlexLab AI's chat process no longer inherits Unity's handles.
- When a `run`'s own code hangs Unity, the agent is told so (end Unity and open it again; don't send that code again) instead of "a dialog or a long import"; its rules forbid native calls on guessed handles and blocking waits in `run`.

## 0.6.80 — 2026-12-08
- Several agents in one Unity take turns instead of breaking each other's work: FlexLab AI chats, your own Claude Code through FlexLab MCP (the Claude app, a terminal, VS Code) and `unity command flexlab run`. A `run`'s compile, Play change and check go one at a time, first come first served, so another agent's compile or Play restart no longer lands in the middle of a check. A call that waits too long answers "Not run yet" with who is ahead and for how long, and nothing of it ran.
- No script reload cuts a check off: one that another agent's saved script or Unity's own refresh would cause waits until the check has answered.
- One Play, several agents: none stops or restarts a Play another agent is checking in (the answer says who uses it). `play:"off"` means "I'm done"; the last one out stops the game. An edit that needs a restart runs on the old code while another agent is in the game. A fresh check in a shared Play puts the game back afterwards as it was (positions, parents, active flags, velocities, objects made during the check; not script fields).
- Your own Claude Code in the project (the Claude app, a terminal) and FlexLab AI's chats keep off each other's files: a file one of them is changing right now is refused to the other for a few seconds, both ways. While other agents work, broad git commands (`add -A`, `commit -a`, `stash`, `reset --hard`, `checkout .`, `clean`) are refused, with how to commit only your own files. Connect adds this check to `.claude/settings.local.json`; Disconnect removes it.
- FlexLab MCP follows Unity when its port moves (another program took it while Unity restarted): the Claude app's and FlexLab AI's tools find the new port by themselves, and a call stuck on the old one ends in seconds instead of 2–15 minutes.

## 0.6.79 — 2026-12-08
- A FlexLab AI chat no longer hangs on "Thinking" for minutes when another session's message reaches it: the Claude app's wait-your-turn check held that message until FlexLab AI finished, which was waiting for the message.
- The busy line says when Claude Code waits on a hook ("Waiting… for Claude Code's UserPromptSubmit hook — 30 s") instead of "Thinking".
- A message's context (Unity's state, the rules) goes with that message only, not again with every later prompt in the same run.
- "Check in the game" pictures show the thing that changed: `Hot.Shot` frames it from the side it can be seen from (never from inside a wall or a hull), a hole or decal straight on, at an angle and wider, and the game camera's view only when that camera sees it.
- A finished request stops the game for good: the Play it entered, or one left paused, ends instead of staying paused. A game you play stays, and so does one another agent (FlexLab MCP from the Claude app, VS Code…) checks in.
- FlexLab AI keeps writing in your language even when FlexLab's notes and other sessions' notices are in English; another session's "finished a turn" notice after the chat's turn is over no longer starts a turn that buries the chat's question.
- A background Unity (tests, CI, another agent's) opens no FlexLab AI window and sends no notices (one opened over a full-screen browser).

## 0.6.78 — 2026-12-08
- Chats don't hang over a compile, a script reload, a Play switch or a dialog: file-edit and shell checks wait on Unity at most 1.5 s (was up to 29 s), FlexLab's tools answer them even while Unity reloads, and a call caught by a dialog ends after 5 s with the dialog's text instead of waiting.
- The chat says what Unity is doing while the agent waits: "Unity is compiling scripts — 12 s", entering or leaving Play, importing.
- Task list: a chevron right of "Tasks 2/3" shows or hides the finished tasks; what a finished request left undone reads "needs your input" when it ended with a question, otherwise "not done".
- FlexLab MCP shows your own Claude Code's task list live (Claude app, VS Code, a terminal), with ticks; finished tasks fold away.
- A task checked in Play no longer reads "not checked": entering Play reloaded scripts and FlexLab forgot when the task began.
- FlexLab AI answers in your language all the way through a long chat (it used to drift into English after a few turns of Russian).
- Windows: sockets of calls in progress can't be held by programs Unity starts either.

## 0.6.77 — 2026-12-08
- A message sent in the Claude app or a terminal while FlexLab AI works on that conversation in Unity waits and goes when it finishes, with what FlexLab AI said meanwhile, so that window goes on knowing all of it; nothing is refused (Connect adds a `UserPromptSubmit` check to `.claude/settings.local.json`; Disconnect takes it out).
- A FlexLab AI chat opened in the Claude app reads as it was written: each message is the person's own words. FlexLab's context for it (Unity's state, the project's facts, the rules) reaches the agent through its own hooks, unseen.
- `run` no longer hangs until its timeout when its own code reloads scripts (asks for a compile, refreshes changed files) right after it waited out a compile: it answers that the check ran and Unity reloaded.
- `run` notices changed scripts of a project kept in a hidden folder, such as a Claude Code worktree under `.claude/worktrees/`: before, every package script there was skipped and edits waited for Unity's focus.
- Windows: a script reload no longer leaves a running FlexLab AI chat hanging (its check waiting up to 15 minutes, every edit ~30 s): programs Unity starts no longer keep FlexLab's tools port taken. A call Unity doesn't answer at all for 2 minutes ends with a clear message.

## 0.6.76 — 2026-12-08
- A FlexLab AI chat and the Claude desktop app take turns on one conversation: ↗ at the top of a chat opens it in the Claude app (in this project's folder, under the chat's title); what was said there shows in the chat when you come back, and both sides remember every turn. A message written while the app works on it waits. Conversations started in the Claude app or a terminal open as FlexLab AI chats (window menu).
- A chat that came with a Library copied from another project folder goes on in this folder as its own copy of the conversation (before, it kept working in the other folder's conversation).
- FlexLab AI's runs start clean when an agent opened Unity: they no longer pass for that agent's Claude app session (its entry point, its child session, its message channel).
- Two Unity editors on worktrees of one repository each reach their own chats: Claude Code keeps one local entry for all worktrees, so FlexLab registers there through the folder's own `.mcp.json` (approved in `.claude/settings.local.json`, both kept out of git). A project folder copied with its Library gets its own address. FlexLab checks the registration on every start and reload and puts it back when something changed it.
- Your own Claude Code (or Claude Desktop, Cursor) connected to FlexLab gets what FlexLab AI's window gets: what changed in Unity and what's selected (`context`), Scene view pins (`pins`), the flight recorder's last 20 s as pictures with your Replay marks (`recorder`), and parcels you send it (`inbox`).
- Connect in FlexLab's settings also gives the tools to Claude Desktop's chat, Cursor and Codex (whichever you have), one entry per project; Disconnect removes them. Any agent gets FlexLab's core rules with the tools.
- **FlexLab → FlexLab MCP** (Cmd/Ctrl+Alt+S): a small window to hand your own agent what you mean — a message with scene objects, components, assets, files, pins, sketches or the flight recorder's last 20 s (the same + menu and Replay button as FlexLab AI); **Copy** puts it all on the clipboard to paste in any agent's chat (attachments also wait for its `inbox` tool). FlexLab AI's **↗** copies the same way.
- Tool calls caught by a script reload are sent again more often instead of coming back "cut off": a call counts as begun only when its own work starts, calls that only read are always sent again, and calls under way get up to 3 s to finish first.
- Many tool calls at once no longer stall typing in Unity: their main-thread work runs a few milliseconds per editor frame; a single step that holds the editor over 250 ms is named in the Console.
- No agent's tool call fails during a compile or Play entry any more (Claude Code chats already open included): a small FlexLab process keeps the tools' address while Unity reloads and the call goes through when it is back.
- The agent can mark spots for you in the Scene view (violet, numbered, with a caption) and clear them.
- Your project's own tools: a static editor method with `[FlexLabTool("…")]` becomes a tool every agent can call, with a help page from a `.md` beside it.
- A short tool list (two tools) for agents with a small context: FlexLab settings → "Tool lists…" per agent (Cursor, Codex).
- An open Unity dialog no longer just stalls the agent (macOS and Windows): it reads it and presses a button you've told it to; other tools keep answering meanwhile.
- UI checks: a screenshot with every clickable element numbered, and clicks, long presses and drags that go through the EventSystem like a real pointer.
- Record your play in Play (+ → Record my input); the agent replays your exact keys and mouse at 0.25–4x to reproduce a bug or re-check a fix.
- The agent can record an mp4 of the Game view (up to 5 minutes; needs ffmpeg).
- What your own agent changed in its last turn can be rewound: FlexLab AI window menu → "Rewind outside agent's last turn…". One Ctrl+Z takes back all scene edits of one check.
## 0.6.75 — 2026-12-04
- The agent's check screenshots show in the chat under each check.
- The agent is told when it keeps several tasks in progress or closes tasks without checking each one.
## 0.6.74 — 2026-12-04
- A huge answer from a check no longer floods the agent: it gets the start and the end, the whole of it in a file.
- Long chats keep everything you and the agent said; only old tool steps go.
- Code changes in Play work for `protected override` methods of networked objects (FishNet) too.
## 0.6.73 — 2026-12-04
- A finished task shows only its own checks, and failing ones in yellow ("checks 2/8 pass — 6 failing").
- A full disk is said plainly: the agent is told to ask you to free space, instead of a server error and checks stuck "already running"; under 1 GB free, checks don't start.
- Rewind copies of scenes take about ten times less disk.
## 0.6.72 — 2026-12-04
- Dictation through Groq is on whenever Unity starts; turning it off, or a silent microphone, lasts only until Unity restarts.

## 0.6.71 — 2026-12-04
- Typing in the chat is no longer cut off while the agent works: Play started by FlexLab doesn't take the keyboard focus, and the restart countdown gives the cursor back.

## 0.6.70 — 2026-12-04
- After FlexLab updates, the agent gets the new rules on its next request (the conversation goes on).

## 0.6.69 — 2026-12-04
- Faster checks: long waits can run at 4x (`Hot.Until(..., fast: true)`, `Hot.Wait(s, fast: true)`), while the lines that judge always run at normal speed.
- A wait for a condition right after a timed wait no longer stalls the check.

## 0.6.68 — 2026-12-04
- A check that fails at fast game speed (`Hot.Fast`) is run again at normal speed by itself, so the speed no longer gives false fails.

## 0.6.67 — 2026-12-03
- Fewer, sharper checks in the game: only real checks show as "Checked" (reading the game is "Looked", scene edits "Changed").
- A check starts from a clean scene by itself, so leftovers of earlier runs don't fail it.
- `Hot.Require` for a check's setup: when the setup isn't met it says SETUP instead of a false fail.
- A guessed name in a check gets the game's real names right away.

## 0.6.66 — 2026-12-03
- Update pressed in Play no longer seems to do nothing: the bar says FlexLab updates when Play ends, and it updates then by itself.

## 0.6.65 — 2026-12-03
- A narrow chat window no longer squeezes the input bar: buttons that don't fit hide (the model first); the mic and Send always stay.

## 0.6.64 — 2026-12-03
- Tasks stay pinned above the chat: the newest 6, older finished ones go off the top; click "Tasks" to see every task of the chat. They are no longer repeated inside the chat.
- After FlexLab's end-of-request check the agent no longer repeats its answer or question, and keeps your language.

## 0.6.63 — 2026-12-03
- Type and dictate in the chat at any moment: while you write (and 5 s after, to press Send) Unity doesn't reload scripts, and FlexLab AI doesn't switch Play — they wait.
- A link dropped into your text is followed by a space, with the cursor after it, so you keep typing.
- FlexLab cleans up its own files once per Unity launch: old screenshots, chat pictures, scene backups and Rewind copies.

## 0.6.62 — 2026-12-03
- FlexLab AI agents left running after Unity crashed are closed by themselves (once a minute), so they no longer eat the computer's memory.

## 0.6.61 — 2026-12-03
- Scene marks go with your message like attachments (a tile in the message) and leave the Scene after Send; the next pin goes on from their number (pin 2 after pin 1) within the chat.
- Double-click a mark's tile to name it — then write @Spawn.

## 0.6.60 — 2026-12-03
- Scene pins, paths and areas are tiles above the input, each kind with its own glyph and colour (pin orange, path blue, area green — in the Scene view too); ✕ removes one, a click shows it.
- Drag any tile into your text: it becomes a link like @Floor, @Floor[1] or @pin 1, on a coloured pill, that points to exactly that object or mark.
- The tile strip scrolls sideways.
- The input no longer selects all its text by itself — only your own Cmd/Ctrl+A, drag, double or triple click.

## 0.6.59 — 2026-12-03
- No screenshot button (it captured the whole desktop): paste a picture with Cmd/Ctrl+V or drag it in — in FlexLab AI and in Report a problem.

## 0.6.58 — 2026-12-03
- Much less text in FlexLab AI: short tooltips (or none), short menus, hints and statuses; the usage tip is just the percentages.
- The recorder is the Black Box; its button is Replay (Last replay after Play).

## 0.6.57 — 2026-12-03
- The + menu is short and clean (Screenshot, Selected objects, Pins, Sketch, File, Folder); a small card beside an item says what it does.
- Pins and sketches: a small line at the top of the Scene view while you place them (no big notice); right-click a pin or a line to remove just that one.
- Fewer hover tips: none on the model, effort, mode and context chips — each menu says what it is at its top. The "+" at the chat's top right is gone (New chat is in the chat list).
- Report a problem: the text clears the moment you press Send (and comes back if it couldn't be sent); reports carry only FlexLab's own errors, not your game's.

## 0.6.56 — 2026-12-03
- Fixed a Unity crash: a pause point (or a live code change) in a FishNet network class with a virtual Awake gave wrong values and could crash the editor. Now its virtual members run right; a change that still can't be swapped safely is refused with a clear note.
- Sub-chats open with your own words; the main chat's brief is a note in your language; a sub-chat's tasks are what you asked, not its steps. A sub-chat that ends on a question passes the question on.
- Tasks left open when the agent asked you something carry over to your answer; something you added while it worked is not dropped at the end.
- Compile errors in files the agent is changing right now are yellow warnings, not red errors.
- The rules for tasks, questions and commits are in one place, so the agent asks when your answer matters.

## 0.6.55 — 2026-12-03
- Tasks left in the list are done before the agent stops, unless it asked you something or a sub-chat works on them.
- The agent asks again when your answer changes the result (and only then); a question no longer gets pushed past by the task check.
- A correction you add while it works is just followed; only a new thing goes into the task list. One bug or feature is one line in it.

## 0.6.54 — 2026-12-03
- The task list stays above the chat when you add a message while the agent works, and shows even with one task; the list under the answer and the changed files no longer vanish after such a message.
- The agent tells you in a short line what it found, what it does now and what is left while it works.

## 0.6.53 — 2026-12-03
- What you add while the agent works goes into its task list; a separate job goes to its own sub-chat, the same system stays with the agent, in order.
- The task list is used for one bug or feature too, not only for several.

## 0.6.52 — 2026-12-03
- Replay: each part goes on up to 2 sheets of 48 frames — every frame when it is short, every 2nd when it is long, so nothing in between is lost.
- A bug only you can reproduce by playing: the agent sets a pause point in your Play and waits for it, instead of asking you to copy logs.

## 0.6.51 — 2026-12-03
- The notes above the input (Fix this, Compact) have a quiet button, and a click on the text opens the whole note.

## 0.6.50 — 2026-12-03
- Replay: send right away — say what's wrong there or in the chat. Mark 1 covers the whole clip from the start: drag its ends to trim. Each part goes to the agent frame by frame on one sheet; your words go into the chat message as 1, 2, 3. No red except the paint.
- The Clip button lights and blinks only while it records; paused or after Play it is the quiet "Last clip".
- Checks sped up with Hot.Fast say so in their result, a stopped check no longer leaves the game fast, and the agent uses Fast only to skip waiting.

## 0.6.49 — 2026-12-03
- The agent no longer says Play is still on after it finished: FlexLab leaves its Play when the request ends, and the agent knows it.
- Checks of a number have a tolerance: `Hot.Expect("speed", v, 3)` passes within 2%, so a value off target is no longer reported as passing.
- Shorter, consistent agent instructions: one rule for Play, repeats removed.
- No more "socket has been shut down" warnings in the Console.

## 0.6.48 — 2026-12-02
- Flight recorder: the last 20 s of Play. "Clip 20 s" opens Replay — mark several problems, each over its own stretch of time, with smooth red paint and a required "what's wrong", then send them all to the chat. The last 20 s stay after you leave Play; a paused game doesn't use them up. On/off in FlexLab → Advanced.
- A big task list can be split: the main chat opens up to 3 sub-chats that work in parallel and report back.
- Tool calls survive a script reload: no more failed calls while Unity recompiles.
- Chats from another git branch open read only ("On another branch: X").
- FlexLab AI opens with the project, beside the Inspector, until you close it.
- Before it finishes, the agent checks what the request changed (compile, missing scripts and references, unsaved scenes, new errors); each finished task shows what proved it and how long it took.
- Each request carries what happened since the last one: new Console errors, your play and scene edits, the selection.
- A big idle chat suggests Compact; long messages fold to their first lines.
- When you stop or pause Play during a check, the check ends at once and the agent is told.
- Watchdog asks Wait / Restart before restarting Unity; autosave skips snapshots when nothing changed.
- Less editor overhead; rounded buttons in every theme.

## 0.6.47 — 2026-12-02
- FlexLab AI no longer hangs on "Checks in the game…" when you stop Play during its check: the check ends, the agent is told, and it reads your new messages.

## 0.6.46 — 2026-12-02
- Several chats at once stay out of each other's way in the scene too: if a chat changes an object another chat is working on, its change is undone, it finishes the rest, and it goes on by itself once that chat is done.
- A chat's commit takes only the files that chat changed.

## 0.6.45 — 2026-12-02
- The agent doesn't commit on its own. If you ask for work and a commit together, it does the work, tells you what to check and asks "Commit now?" first.
- Commits are one per task, not everything in one.

## 0.6.44 — 2026-12-02
- The task list above the chat no longer stays at 0/7 when the agent is done: before it finishes, FlexLab has it mark what it did.

## 0.6.43 — 2026-12-02
- No separate FlexLab → Setup window: what's missing shows in the FlexLab window, and the optional parts (using Unity from your other Claude Code, Unity CLI) are at the end of Advanced.
- Your Claude Code (VS Code, a terminal, the Claude app) gets FlexLab's tools in the project by itself — no button.
- Steps fold into one line ("5 steps · ran 3 commands ›") once the agent moves on.
- A picture beside the chat zooms: the wheel, + / −, double click; drag to move it when zoomed; **Back to chat** at the bottom.

## 0.6.42 — 2026-12-02
- **Mode** in the chat, next to the model, as in the Claude app: **Auto** (recommended), **Manual**, **Accept edits**, **Plan** (a card with the plan: Start, or tell it what to change), **Bypass permissions**.
- Dictation: what it is hearing shows grey in the input and turns white when you stop or send.
- Error reports to the FlexLab team now carry only FlexLab's own errors — never your game's — and no project name, names or file paths.

## 0.6.41 — 2026-12-02
- Install with one sentence to your own Claude Code (VS Code, Cursor, Antigravity, the Claude app, a terminal): "Install FlexLab from https://github.com/mramirmukhtar/FlexLab into this Unity project and connect yourself to it" — it installs FlexLab and connects itself.
- Not connected yet? The FlexLab window has **Copy the prompt**: paste it into your Claude Code and it connects itself; Unity picks it up in a few seconds.
- FlexLab never downloads git: it finds the one you have, also inside GitHub Desktop, Fork or SourceTree.
- Sign in works with non-Latin folder names and brackets in paths on Windows, and ignores an API key set on the computer (FlexLab runs on your subscription).

## 0.6.40 — 2026-12-02
- A picture's right-click menu is simply Copy image and Save image.

## 0.6.39 — 2026-12-02
- Pictures in the chat: a click opens one beside the chat, sized to the panel; drag it out as a file (into the Project window, the input…); right click to copy the picture itself, copy its path or show it in the folder.

## 0.6.38 — 2026-12-02
- Windows: code in the chat shows properly (Consolas / Cascadia Mono), with no flood of "Unable to load font face for [Menlo]" warnings in the console.

## 0.6.37 — 2026-12-02
- The task list above the chat shows up on every real job: the agent lists what you asked first (even one big task, as its steps), then ticks them off one by one.

## 0.6.36 — 2026-12-02
- A question from the agent always gets its answer buttons, also when it lists the options as (a) / (b) in the middle of its answer.

## 0.6.35 — 2026-12-02
- The chat's background is a touch darker again.

## 0.6.34 — 2026-12-02
- Easier on the eyes: the chat's text is a size larger and its background a little lighter, closer to Unity's panels.

## 0.6.33 — 2026-12-02
- The commit menu suggests several commits — one per thing done, its name the message — and one button makes them all. No explanations, no message field.
- Project settings are listed apart and left unticked; FlexLab installed only for you (its line in manifest.json) and Unity's leftovers are never offered.
- Committing never asks where to save an untitled scene.
- Softer text contrast. On a narrow window the chat list pushes the chat aside instead of covering it.

## 0.6.32 — 2026-12-02
- Unity no longer hangs in a script reload; if it ever does, FlexLab opens the project again by itself, and the chats go on from where they stopped.
- No more waiting on Unity's dialogs: a test run saves the open scenes first, and a scene the agent changed on disk (git) is opened again by itself.
- A task list above the chat: ✓ done · ● now · ○ next, and "Finished: …" in the chat for each task — the agent does several tasks one at a time.
- Cmd/Ctrl+Z in the input undoes typing, not the scene; typing goes on across Play switches and script reloads.
- Links are blue; a file link opens beside the chat (Markdown, code, pictures); Copy and Fork under answers; a ↓ button when scrolled up; folded steps show +added −removed.
- Screenshots and files in the chat stay (copies are kept), also under folded steps; selecting text scrolls the chat.
- The agent saves scenes itself and never reverts an open scene with git. The self-check no longer runs by itself after an update.
- The chat list looks like Claude's: Today / Yesterday / This week, one line per chat, forks as a tree. A chat opens in a window of its own (its menu, or Cmd/Ctrl+click).
- The commit menu shows your commits as a timeline, newest on top: open one to see its files, undo it (a new commit takes it back), copy its id.
- "No answer from Claude — trying again, 3 of 10" instead of a Thinking that never moves; a notice with a sound when the agent finishes while you're away from Unity.

## 0.6.31 — 2026-12-02
- The game in Play pauses by itself while nobody needs it (FlexLab AI is thinking, or you left Unity), so the computer doesn't heat up; a check or going back to the Game view continues it.
- A long message in the input scrolls and follows what you type or dictate.
- The flask is back on the Working line.

## 0.6.30 — 2026-12-02
- Question cards work like Claude Code's: every option shows in full, and the last row takes your own answer (type it, press Enter).

## 0.6.29 — 2026-12-02
- Chats follow your git branch: each chat remembers the branch it was started on, the list shows the current branch's chats, and switching branches opens that branch's chat. Other branches' chats wait under "Other branches" at the bottom of the list.

## 0.6.28 — 2026-12-02
- FlexLab AI looks and reads like the Claude app: Claude's dark greys, larger text, bold, italic, strikethrough, code and links kept in answers.
- The answer appears as it is written; each step is its own line (Read, Edited +1 −1 with the change in red and green, Ran, Checked in the game with what it found), failures in red; Thinking / Working with time, then "Done in N s".
- Screenshots the agent takes or looks at show in the chat right under their step; click one to open it.

## 0.6.27 — 2026-12-01
- Faster again on everyday tasks: Unity compiles in the background while the agent thinks; edits across several files are no longer refused one by one; a check can be patched instead of resent; Hot.Trace follows several objects at once. Six small tasks: 450 s (was 527 s), all six verified in the game.
- Rewind is one button: it undoes only what FlexLab AI changed for that message — its files and scene edits; your own later edits and other chats' changes stay, conflicts are shown.
- Answers read like Claude Code: headings, lists, code with colours and Copy, clickable links; `Player.cs:42` opens the script at that line, a scene path selects the object.
- Tab takes Claude Code's suggested next step from the empty input.
- The chat list pushes the chat aside and closes again; "+" works; an answer on a question card always reaches its own chat; a chat waiting for you is marked (and macOS notifies you when Unity isn't in front); a second FlexLab AI window can show another chat.
- Setup finds Claude Code wherever it is on Windows and Mac (VS Code, Cursor, the Claude app, npm, the installer) or lets you pick it; the optional Unity CLI install works and shows its progress; dictation switches to Chrome by itself when Unity gets no microphone.

## 0.6.26 — 2026-12-01
- Install is simpler: the repository is public, so Unity's Package Manager → Add package from git URL works without a GitHub login. FlexLab AI uses the Claude Code you already have (VS Code, the Claude app or a terminal).
- "Game restart needed" shows above everything, in any layout (Game, Scene or FlexLab AI maximized), and still restarts on time when Unity isn't in front. A changed Awake/Start/OnEnable or field default of an object already in the game now counts as a reason to restart. "Not now" keeps you playing; the agent keeps working and knows those checks wait for the restart.
- The FlexLab AI window comes back after any maximized view or restart.

## 0.6.25 — 2026-12-01
- FlexLab AI is faster on everyday tasks: it stays in Play while it checks (paused between checks, left at the end of the request), compiles before it checks, and gets the project's facts up front. On six small tasks: 527 s instead of 727 s, all six verified in the game.
- Fewer, clearer tools: `run` also reruns kept checks, changes Play and runs the project's own Unity tests (`tests: editmode/playmode`).
- With full access off, the agent asks on a card in the chat: Allow, Allow for this chat, or Deny.
- The FlexLab window is simpler: the most used buttons first, Restore opens inside the window and shows what each save changed, the self-check runs by itself once per version, settings are folded into Advanced.
- Chat: the list slides in over the chat and closes by its button, a click outside or Esc; message buttons show a clear hover card; "Fix this" appears only for errors in your project's files.

## 0.6.24 — 2026-12-01
- FlexLab AI gets its own tools in Unity: **api** (a project class: members, docs, file:line, where it's used), **inspect** (an object or asset with its values, references, prefab overrides, and which lights reach it), **probe** (what a ray hits, floors, walls of a given size), **play** (enter/leave/restart Play and answer once the game runs), **recheck** (rerun the checks it wrote). Shader errors come back as soon as a shader is saved.
- `run` compiles scripts saved outside Play by itself (no separate wait) and can run a check in Play from Edit mode (`play: true`).
- Every check result says what happened in the game meanwhile (made, destroyed, fell through the floor, input received), which saved files were applied, and when start-up code (Awake/Start/OnEnable) changed in Play — the objects already in the game don't rerun it, so restart Play instead of changing more code. New helpers: Hot.Walk, Hot.Launch, Hot.Save/Restore, Hot.Var; ColorAt gives the material colour and the on-screen colour.
- Chats: the list slides in and out and can be resized; forks show as branches under their chat; the agent's steps show as one line like in Claude Code, opening to each command, edit and check with its pictures; failures are marked.
- The FlexLab AI window comes back if Unity drops it after a maximized Play.

## 0.6.23 — 2026-12-01
- FlexLab AI finds Claude Code wherever it is installed: the VS Code extension (also Cursor, Windsurf), the Claude desktop app, the native installer, npm or nvm, or wherever `claude` works in your terminal. Before, a Claude Code that came with the VS Code extension wasn't found.

## 0.6.22 — 2026-12-01
- FlexLab AI no longer tells the agent to hurry: no "be quick", "answer in 2–4 lines", "one check", "don't investigate" and no turn limit. How careful it is follows your model and effort setting; FlexLab only gives it the tools (checks in the running game, the scene map, the check helpers) and explains them.
- The agent enters Play itself when a check needs the game running.

## 0.6.21 — 2026-12-01
- Fixed: Edit under a message threw "Index was out of range" (the chat changed while it was being drawn).
- The buttons under a message show what they do on hover (and why when they can't now), like Claude Code.
- No "Changed files" card after a request — Rewind under the message does that, like Claude Code.
- Claude Code's own progress counters ("11 tool calls, no reply yet") are no longer shown as steps.

## 0.6.20 — 2026-12-01
- Fixed (Windows): more places where the chat could break on unusual characters — file names with Cyrillic in the changed-files card, quoted folders in PATH, scene paths of teammates, paths in the agent's commands.
- Report a problem and error reports now go straight to the FlexLab team from anyone — no GitHub login or tools needed.
- Settings: your own Groq key is optional (a built-in one is used without it).
- The agent's rules no longer tell it how much to think — that is what the effort setting is for (low/medium for quick work, high/xhigh for careful work).

## 0.6.19 — 2026-12-01
- Fixed (Windows): the FlexLab AI chat broke with "Illegal characters in path" after attaching a scene object.
- Under each message, like Claude Code: when it was sent, **Fork from here** (a new chat from that point; this one stays as it is), **Rewind** (the conversation, the files, or both, back to before the message), **Edit** (change the message and send it again), **Copy**.
- FlexLab checks for updates every time Unity starts and when its windows open; a new version shows as a bar at the top of FlexLab AI with **Update**.
- Voice dictation works through Groq for everyone right away (no key needed); if Groq is out, it switches to Chrome by itself.
- Report a problem: when it can't be sent yet (GitHub CLI isn't set up), it says so plainly, with a button to get it.

## 0.6.18 — 2026-12-01
- FlexLab AI: **Fork** a chat (its menu): a copy with the same history to try another way; from its next request it is its own conversation and the original stays as it was. Subagents work as in Claude Code — ask the agent to start one.

## 0.6.17 — 2026-12-01
- FlexLab AI is about 2× faster than Claude Code + Unity CLI or Unity MCP on the same tasks, at about half the cost (measured on a portal gun and six everyday tasks).
- Each chat has its own Claude Code: several chats work at once, and a message written while it works reaches it right away. Two chats never change one file at the same time.
- While the model thinks, the chat shows what it is doing. After a request, a card lists the files it changed, each with its diff and its own undo.
- Stop interrupts the request and keeps the chat ready for the next one. A chat no longer hangs when Claude Code fails: you see its error (and how to sign in, if that's the problem).
- Check results and their pictures show in the chat. Compile errors in Play come back as soon as a file is saved.
- New check helpers for the agent: one row per requirement (`Hot.Expect`), safe test teleports that put things back (`Hot.Place`), per-frame position traces with jumps, a warning when a test drops something through the floor, and a receipt for what is kept after Play.
- "Auto" model is always Opus. Windows: launch options no longer break on quotes; Russian text reaches the agent intact.
- Setting "Big tasks with helpers" (off by default): a big mechanic is split into parts that helpers build at the same time — faster, costs more.

## 0.6.16 — 2026-12-01
- FlexLab AI: **Revert this request** under each request — files and scenes go back to how they were before it.
- FlexLab AI: the latest Console error shows above the input with **Fix this** (one click sends it with its stack).
- **Pins and sketches** in the Scene view (+ menu): click to drop numbered pins, draw a path or an area; FlexLab AI gets them with your message ("put a lamp at pin 1").
- FlexLab AI shows how full the chat's context is (% next to the model); past ~80% start a new chat.
- The agent's rules are 62% shorter per request (details are read only when needed) — faster, cheaper turns.
- `Hot.Film`: the agent films a few seconds of play as one image of frames to check movement and animation.
- No modal "install com.unity.pipeline?" dialog any more — the FlexLab window shows an Install banner instead.

## 0.6.15 — 2026-12-01
- Autosave never writes your scene file any more: unsaved scenes go into the snapshot as copies (it once saved a room's runaway duplicates into the real scene). The room host no longer auto-saves scenes either — saving is yours.
- Ctrl+Z undoes your own edits, not a teammate's value changes that just arrived.
- The room journal keeps only its tail (it grew to 50 MB in a day and was re-read on every Play); someone further behind gets the current state instead.
- Big messages (scenes, files) travel in pieces, so game traffic in Play and edits get through in between.
- Play together: guests are called whenever the host's game server comes up (also later, from the game's own menu) and let go when it stops; a guest already in Play joins then.
- Voice: if the direct link to someone doesn't come up (strict NAT), voice to them goes through the room (Opus).

## 0.6.14 — 2026-11-30
- Play together over the internet: the game's own network traffic (FishNet over UDP) now rides the room connection, so everyone in a room — on the LAN or by a room link — joins the host's game in Play and runs around together. The game connects to `FLEXLAB_JOIN` (FlexLab's relay on 127.0.0.1); see README, "Play together".

## 0.6.13 — 2026-11-30
- Fixed: two people in a room could start duplicating objects in a loop (Barrel (5)…(25)) and Unity froze. Changes to an object a teammate holds are no longer undone with Undo — only its values are put back; a delete, move or component change goes through with a warning.
- Leaving Play no longer counts FlexLab's own restore of your Play tweaks as your edit (no more "your change was undone" flood).
- "X is working on …" shows once per object in 10 s, not per frame; no lock marks in Play.

## 0.6.12 — 2026-11-30
- Joining a room goes to the host's scene by itself; Team shows which scene each person is in, with Open for another one.
- Joining while the host (or you) is in Play: no more "cannot be used during play mode" error — the host's scene comes when Play ends.
- Voice no longer stays on "connecting…" after pressing Play.
- Install no longer writes FlexLab's agent rules into the team's AGENTS.md / CLAUDE.md (a personal CLAUDE.local.md instead).

## 0.6.11 — 2026-11-30
- The room link survives the host pressing Play: guests who joined by the link are no longer dropped — they come back by themselves in a few seconds (the tunnel used to die on the script reload).

## 0.6.10 — 2026-11-30
- Commit opens right under the tiles, full width, and pushes the rest down (in the FlexLab AI window it stays a popup, now sized to what's in it).
- Whatever you open or ask for — Check for updates, Update, What's new, Settings, Team, Commit, a sent report — scrolls into view by itself.

## 0.6.9 — 2026-11-30
- Cmd/Ctrl+V of a screenshot or files really attaches them now — in Report a problem and in FlexLab AI (the key press was pasting the file name).

## 0.6.8 — 2026-11-30
- Report a problem: Ctrl/Cmd+V of a screenshot or files attaches them (not their names as text); attachments show above the text like in a chat — picture thumbnails, file chips, ✕ to remove.
- The text cursor blinks in every FlexLab text field.

## 0.6.7 — 2026-11-30
- "Game restart needed" window: a 12-second countdown, then the game restarts by itself at the same spot (the Scene view camera stays too). "Not now" keeps you playing; FlexLab AI waits.
- "Report a problem or an idea" sits above Settings with a text field right there; attach screenshots or any file with + or Ctrl/Cmd+V.
- Commit window: each point opens to show its files.
- Settings is a clear card that opens; Check for updates and What's new are real buttons, with a moving bar while it checks or downloads.

## 0.6.6 — 2026-11-30
- A big "Report a problem or an idea" button right under FlexLab AI; it shows how many Console errors will be attached.

## 0.6.5 — 2026-11-30
- Windows: pasting a screenshot or files into FlexLab AI with Ctrl+V works more reliably (slow PowerShell start no longer cuts it off).

## 0.6.4 — 2026-11-30
- Team cards say less: "Room key", "Room link", "Open room", "Join". The Open room button is at the bottom of its card.
- Room link instead of room code: the host copies a full https link, guests paste it.
- Grey hints in fields stay grey — they don't light up under the mouse or while typing.

## 0.6.3 — 2026-11-30
- One FlexLab version per room: when you join, FlexLab compares your version with the host's. Whoever is behind gets a banner with Update (one click); the other side sees who is behind. People outside the room aren't touched.

## 0.6.2 — 2026-11-30
- Team: your name on top, then two separate cards — "Host a room" and "Join a room" — each with a line saying what it's for.
- "Check for updates" answers right under the button (green: newest version; a new one shows its banner with Update) — no more warning popup.

## 0.6.1 — 2026-11-30
- Team: two clear blocks. "Host a room": make up a key, open the room — the room code appears right under the button, send it with the key. "Join a room": paste the code, type the key, join.
- The join field starts empty with a hint (no more 127.0.0.1).
- "Join the room of this branch" is gone: no more room issues in the game's GitHub repo, no "become the host". Rooms are joined by code only.
- Feedback, Check for updates, What's new are real buttons now: bigger, highlighted under the mouse.

## 0.6.0 — 2026-11-30
- Commit button at the top of FlexLab AI: the changes as points with ticks, FlexLab AI names them and writes the message; commit only what's ticked.
- Unity junk (Library, Temp, .csproj, .vscode, crash recovery scenes…) is never committed.
- FlexLab checks what FlexLab AI needs (Unity CLI, com.unity.pipeline) and installs it with one click.
- One menu item: FlexLab → FlexLab. Updates and "what's new" live in the FlexLab window.
- Voice chat goes quiet while you dictate to FlexLab AI.
- Rooms over the internet: "Open to the internet" gives a room code (Cloudflare quick tunnel); teammates anywhere join by the code.
- Locks: the first to select an object holds it; others' edits to it are undone. Objects FlexLab AI is changing show as "· AI".
- Team history: who changed which script, prefab, object; FlexLab AI tasks; commits. A warning when two people edit one file.
- Mechanic notes: FlexLab AI keeps a short .md next to every mechanic, so anyone's agent understands it.
- Join a room any time: the host sends the files that differ and a snapshot of its open scenes (unsaved edits included).
- Several scenes: edits to a scene that's closed for you wait; when you open it, you get the host's current version.
- Projects with an older com.unity.pipeline (0.x) don't break; FlexLab offers the update.
- Fix: materials, meshes and other references set by a teammate no longer arrive empty.
- Fixes: code compiles after Play even when Unity is in the background; error reports, updates and git can't get stuck.

## 0.5.0 — 2026-11-30
- FlexLab AI asks questions with buttons and shows its plan as a checklist.
- Voice chat in a room: one row of circles in the Scene view, mute, walkie-talkie.
- Errors and feedback go to the FlexLab team as GitHub issues.
- Updates from the FlexLab window.
