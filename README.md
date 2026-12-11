# FlexLab

Work on one Unity project together, live: code, mechanics, prefabs, particles, materials, data and scenes reach everyone
at once, with no commits or pulls in the middle of work. Editor only: the game, its networking and builds stay as they are. Windows and Mac.


## Install (once, ~2 minutes)
You need Unity 6000.3+ and the Claude Code you already use (VS Code, Cursor, Antigravity, the Claude app or a terminal), signed in.
The repository is public — no GitHub login needed.

**The easy way**: open your Claude Code in the game project's folder and tell it:
*"Install FlexLab from https://github.com/mramirmukhtar/FlexLab into this Unity project and connect yourself to it."*
It adds the package, connects itself to FlexLab AI and checks that everything works ([INSTALL.md](INSTALL.md) is what it follows).
Keep the Unity window in front while it installs.

**By hand**:
1. Unity → Window → Package Manager → **+** → *Add package from git URL* → `https://github.com/mramirmukhtar/FlexLab.git` → Add.
   The **FlexLab** menu appears. (Unity downloads it with git: on Windows git must be installed — it usually is.)
2. If FlexLab AI isn't connected to your Claude Code yet, the FlexLab window says so: **Copy the prompt**, paste it into your
   Claude Code — it connects itself. Then **Sign in** if needed. Your Claude Code (terminal, VS Code, the Claude app) also gets FlexLab's tools (`run`, …) in this project by itself, and the
   rules for agents go into `CLAUDE.local.md` (kept out of git); the address stays the same when Unity restarts. Optional parts
   are at the end of *Advanced* in the FlexLab window:
   - **Unity CLI + com.unity.pipeline** → **Install**: lets the agent change the open scene through Unity's own command line.
3. FlexLab checks itself once after install; to run it again: FlexLab → **FlexLab** → *Check that everything works* (~15 s).

**Updates**: when a new version is out, the FlexLab window shows **Update FlexLab** with what changed — click it; Unity downloads
it and reloads scripts, then shows "Updated to … — what's new" once (all versions: [CHANGELOG.md](CHANGELOG.md)).

## What you get
- **Code in Play without recompiling.** You're in Play, you edit `GunTool.cs`, you save — ~0.4 s later (up to ~1 s) the game runs
  the new code (measured on RustianSparks: all 134 game scripts). Unity does not recompile or reload the domain, Play is not interrupted. You can change methods and **add
  fields, properties, methods, classes and components** (`AddComponent<Rocket>()` of a new class). The file goes to your teammates, and for those
  in Play it is swapped in the same way. No third-party plugins: the compiler is the Roslyn that ships with Unity itself.
- **Code outside Play.** Save it and the file reaches everyone in the room; everyone's Unity recompiles as usual.
- **Prefabs, particles, materials, ScriptableObjects (WeaponData…), shaders, animations, textures** — save the file (including
  from Prefab Mode) → everyone has it, together with its .meta.
- **Scenes** — live editing: component properties, new objects and prefabs, deletion, reparenting; you see who has selected what.
- **Script reloads don't break the session**: whoever recompiles comes back within seconds and receives everything
  they missed (the host keeps a journal); anything they did while disconnected is sent on.

## Errors and feedback reach the FlexLab team
Every Console error/exception and every FlexLab AI failure is collected (the same one is counted, not repeated) and sent every 10 minutes as
a GitHub issue in the FlexLab repository — one issue per person per day, sent with FlexLab's own token, which can only open issues there (no GitHub login needed; without it your `gh` login is used).
Two shared keys ship in the code, for everyone: this report token and a Groq key for dictation through Groq. No other keys are in the code.
Not signed in / no `gh` — kept on disk and sent later. FlexLab → **Feedback to the FlexLab team**: a small window, write what went wrong
(recent errors can be attached). Settings: "Send errors to the FlexLab team".

## Voice chat in the room
In a FlexLab room everyone hears everyone — not by distance. The sound goes straight between teammates (WebRTC in a hidden Chrome:
Opus, echo cancellation; the room only introduces them; needs Google Chrome or Microsoft Edge). Bottom right of the Scene view — one small
row: your mic (click: mute; right-click: mute everyone's sound, walkie-talkie — hold ` to talk) and a circle per teammate (green ring —
talking, red dot — mic off, faded — no voice; hover shows the name). the FlexLab window → "Team" lists them too; macOS may ask once
to let Chrome use the microphone.

## AI agent inside Unity
**FlexLab → FlexLab → FlexLab AI** (the big button) — a tab next to the Inspector.
You describe what you want in words ("add a dash on Shift"), and this computer's Claude Code (your subscription) works in this project: it edits
code — if the game is in Play, right inside it, without recompiling — and checks the result in the game itself. The window shows its steps as it
works ("editing Health.cs", "checking in the game"), then the answer.
- Chats are listed on the left (handy: one chat per mechanic); "+" starts a new chat; "…" on a chat (or right-click): Rename, Archive,
  Delete; archived chats are under "Archived" at the bottom (opening one brings it back); double-click renames. Each chat
  is its own Claude Code conversation.
- Below the input: the model chip (Auto / Opus / Fable / Sonnet / Haiku, with the real versions shown; older versions under "More models")
  and the effort chip (Low / Medium / High / Extra high / Max, that's `--effort`). The 5-hour and weekly limits are shown next to the send button; ■ stops.
- Enter sends, Shift+Enter adds a new line. Chats survive leaving Play and script reloads (`Library/FlexLabLive/agent/chats`).
- A component of an object: type `@` and part of the name → pick the object → pick its component (or the whole object); or drag the
  component's header from the Inspector into the chat; or the component's ⋮ menu → "Add to FlexLab AI". It goes with its field values.
- Put anything into a message — it shows as chips above the text, the agent gets what it is:
  - **Cmd/Ctrl+C on anything in Unity** (objects in Hierarchy or Scene, assets in Project), then **Cmd/Ctrl+V** in the chat;
    a component: its ⋮ menu → "Add to FlexLab AI" (goes with its field values); right-click in Hierarchy/Project → "Add to FlexLab AI";
  - selected objects: the "+ Player, Gun" chip above the input; or drag them from Hierarchy / files from Finder into the window;
  - Cmd/Ctrl+V of a screenshot, a picture copied in a browser, files copied in Finder; "+" → "Screenshot — select an area", Files…, Folder….
  The agent reads attached files (folders outside the project too) and can search the web.
- 🎙 dictation — speech recognition of Chrome (or Edge), free, no key, Mac and Windows. Nothing opens:
  a separate Chrome with its own profile runs hidden in the background (your Chrome isn't touched) and closes with Unity. Click the mic,
  speak — the words appear in the input as you go; click again to finish, or just press send (Enter) — it sends at once and dictation stops. Language: Russian by default (if the system has it),
  right-click the mic to change. Needs the internet; macOS may ask once to let Chrome use the microphone.
- **Mode** (the chip next to the model, as in the Claude app): **Auto** (recommended) — Claude handles permission decisions and
  asks on a card only before a risky step; it works like your own Claude Code (your MCP servers — Blender, Maya, audio tools…,
  skills, plugins, any program); **Manual** — always asks before making changes; **Accept edits** — file edits go, commands and
  other programs ask; **Plan** — creates a plan before making changes, a card starts the work; **Bypass permissions** — never asks.
- **Skills** — the same as in your Claude Code (terminal and the desktop app share `~/.claude`: skills, plugins, agents); the agent
  picks them by itself, or type `/name what to do` (typing `/` shows the matching skills above the input).
- **Commit** — the ⊸ button at the top of FlexLab AI: it lists what was done, point by point, all ticked, with a commit message;
  untick what shouldn't go in → **Commit** (only those files). Or tell FlexLab AI "commit", or "Save to git" in FlexLab.
  A local commit, never a push (pushing is yours). Works in Play
  too (what was done in the game is committed again right after Play). In a room only the host can (one commit for everyone's files);
  guests see what the host saved. Setting: "Save to git after every Play".
- Writing while it works is fine: the message waits ("queued") and goes right after, in the same conversation. A sound plays when
  it finishes while you're in another app.
- **The same chat in the Claude app**: ↗ at the top of a chat (or "Open in Claude app" in its "…" menu) opens its conversation in
  the Claude desktop app (Code tab), in this project's folder, under the chat's title. Go on there, then come back: what was said
  there (messages, answers, steps in short) shows in the chat, and FlexLab AI remembers it. Take turns, not both at once: a message
  written here while the conversation works in the app waits and goes when the app finishes; the other way round, a message sent
  in the app (or a terminal) while FlexLab AI works on it waits and goes when FlexLab AI finishes, with what FlexLab AI said
  meanwhile (Connect adds this check to `.claude/settings.local.json`; Disconnect takes it out). In the app the conversation
  reads as it was written: your messages, without FlexLab's context about Unity (that reaches the agent unseen). Conversations started in the Claude
  app or a terminal for this project open here as chats too: window menu (⋮) → "Open conversation from Claude app or terminal".
  The app has FlexLab's tools and rules only with FlexLab connected (Connect in FlexLab's settings; the button offers it).
- New model versions show up on their own: the chips use Claude Code's aliases (always the newest of each family), the real
  version is checked for free on each Unity start and every 3 h; older versions stay under "More models".

All it needs is Claude Code signed in to a subscription (see Install, step 3); the agent does not need a FlexLab room.

## First 5 minutes (for everyone on the team)
1. Install the package (see above), open the project, wait for it to compile.
2. **FlexLab → FlexLab → Check that everything works** — ~15 s: Play, a code edit, a new field/method/class, a check in the game,
   "keep after Play". You should see "RESULT: everything works (N s)" and the window "✓ FlexLab works". If you get
   "✗ Not everything works: N" instead, send the text from the window (**Copy report**; it is also in
   `Library/FlexLabLive/selfcheck.txt`, together with the OS and CPU — especially important on Windows).
3. A new mechanic: enter Play → write a new `.cs` (or ask the agent) → save → ~0.5 s later it works in the game.
   The agent checks by itself (`run.cs` / `unity command flexlab run`) and keeps what it made after Play (`Hot.Keep`). Rules for
   the agent are in `AGENT.md` (copy it into the project's `CLAUDE.local.md` — personal, not the team's `CLAUDE.md`).
4. If you see `RESTART …` — press "▶ Restart the game (≈5 s, everything comes back as it was)" in the FlexLab window.

## Nothing gets lost
- **Autosave to git without touching your work**: every 2 minutes (if something changed), on leaving Play, on restart and when
  Unity closes, a snapshot of all project files (respecting `.gitignore` and Git LFS) goes to a hidden ref
  `refs/flexlab/autosave/<name>` in your local git. Branch, index and commits are not changed. Before the snapshot, unsaved
  scenes and assets are written to disk (for a room guest, the host writes the scenes). **Restore from autosave** (a button in the FlexLab window) — a list of
  snapshots, what differs from now, "Restore" a file or "Restore everything" (a snapshot of the current state is taken first).
- **Unity crashes in the middle of Play**: what you did in Play (`Hot.Keep`, by hand in Hierarchy/Inspector, tweaks) is written to a
  journal on disk every 3 s — on the next Unity start it all comes back to the scene and the scene is saved.
- **Lost connection / host crash**: edits made offline are queued on disk and sent when the connection comes back (a guest reconnects by
  itself, however long it takes); the host saves the scene by itself ~30 s after teammates' edits.
- **Large files** (models, animations, textures — up to 2 GB): in 1 MB chunks, a little per frame, with a hash check; if the transfer
  breaks midway, the missing chunks are requested again, and the file is put in place only when complete.

## Checks on everyone's machine and the same code
`unity command flexlab run --everywhere --code '…'` (or the file `Library/FlexLabLive/run-all.cs`) runs a check in the game of
everyone in the room, with answers by name. After each applied edit, participants compare code versions: if someone has a different
version of a file, there is a line in the FlexLab window and `VERSION: <name> has a different <file>` in hot-status (for the agent).

## Play together (game multiplayer)
The room host enters Play — their game hosts as usual, and everyone else in the room enters Play **automatically** and joins the host's game
as clients: everyone plays as game characters, while code and data edits go through the room. The host leaves — everyone leaves (same for
restarting Play: the host restarts, everyone follows). Setting "Play together: everyone joins the host's game" in the FlexLab window.
It works wherever the room works — the LAN or a room link over the internet: the game's own traffic (FishNet over UDP) rides the room
connection (`GameRelay`). The game receives the address to connect to through the environment variable `FLEXLAB_JOIN="127.0.0.1:port"`
(FlexLab's relay on this computer — connect there, not to the host directly). If the game doesn't start networking itself,
FlexLab connects a FishNet client (Tugboat) on its own. If the game hosts itself in the editor, add this at the start of its launcher:
```csharp
#if UNITY_EDITOR
var flexJoin = System.Environment.GetEnvironmentVariable("FLEXLAB_JOIN");   // FlexLab: "Play together"
if (!string.IsNullOrEmpty(flexJoin)) { /* join as a client at address:port from flexJoin instead of hosting */ return; }
#endif
```

## How to work together
1. Everyone is on **the same branch** (`git pull`). Joining late is fine: the host sends a new member every file that differs from
   their commit (and what isn't committed yet) plus a snapshot of each open scene with its unsaved edits — they see exactly what the host
   sees. Their own differing files go to `Library/FlexLabLive/Backups`. Several scenes: edits to a scene you don't have open wait;
   when you open it, it comes from the host as it is now.
2. One person, **FlexLab → FlexLab → Team → Host a room**: makes up a room key → **Open room** (the host saves the scene).
   The **room link** (`https://abc-def-ghi.trycloudflare.com`, a free Cloudflare quick tunnel, no account; `cloudflared` installs once with
   one click) appears → **Copy** → send it with the key. It works over the internet (Europe, Ukraine, Baku…) and changes
   each time the room opens. Everyone else, **Join a room**: paste the link, type the key → **Join**. Nothing to install for them.
   (A LAN address or Tailscale `100.x.x.x` in the link field works too.)
   Voice over the internet goes peer to peer (WebRTC); behind very strict networks it may not connect (no TURN server yet).
3. Work as usual: code, Inspector, Prefab Mode, Scene. Save — everyone has it.
4. The **host** clicks **Save to git** (a local commit — FlexLab never pushes; for everyone else Ctrl+S does not write the scene),
   then pushes it themselves. Everyone else does `git pull` afterwards.
5. Code in Play: just enter Play, edit and save. The Console shows `[hot] ✓ GunTool.cs: 6 methods in 2 classes…` or a compile
   error linking to the line (the game then keeps running the old code). After leaving Play, Unity compiles everything for real once.
   To turn it off — the "Edit code right in the game" checkbox under Settings in the FlexLab window (takes effect from the next script reload).

## Code in Play: how it works
The changed file is compiled in memory (Roslyn from Unity), the class gets a new name (`Gun__hot3`) and the same field layout
as the running one; a jump to the new methods is written at the start of the old methods' machine code (Windows/Linux x64 — `VirtualProtect`/
`mprotect`; Apple Silicon — through its own tiny function outside JIT memory). New fields live next to the object
(`HotFields`), static fields are shared with the old code, `this` and singletons are the same object. Inlining of short
methods in Mono is turned off so that unchanged code also sees the swap (in the editor, code made of many small calls is about
1.6× slower, a normal frame — a few percent; the game build is not affected). Self-checks — `Tests~` (see the README there).

It also works for **FishNet** networking code: RPCs stay networked — their logic is swapped (`RpcLogic___…`, where FishNet
moves the body at build time), `[Server]`/`[Client]` are checked the same way FishNet does, `Awake` is swapped without breaking network
initialization. Nested classes and enums, partial classes across several files — too. New fields show up in the Inspector in a
"New in Play" block, and you can tweak them by hand. The outcome of every edit is in `Library/FlexLabLive/hot-status.txt` (for the agent).

Also immediate: removing a field and changing its type (the value starts over, from the code); new `Awake`/`OnEnable`/`Start`/
`OnDisable`/`OnDestroy`, `OnTrigger…`/`OnCollision…`/`OnMouse…` and other Unity messages — including on already created objects (a hidden
proxy `HotMessages`; new objects are picked up within ~0.1 s); a new `override` — of an empty base (FishNet `OnStartClient`…: base
method → dispatcher) and of a non-empty one (the base class is rebuilt from source with a check at the start of the method; `base.X()` runs the old
body); a new `virtual`; **a new interface** on an old class — through an adapter (`is`/`as`/casts/`GetComponent<I>` in new code
go through it; files that mention the interface are recompiled automatically); **new FishNet RPCs** — their own channel on top of FishNet messages
(FishNet serializers, RequireOwnership/ExcludeOwner/ExcludeServer/RunLocally; on teammates' machines — once the file has reached them).

Data in Play: `.asset`/`.prefab`/materials/`.json`… changed on disk are reloaded in the game right away (FlexLab AI changes them through `flexlab run`, not as text).

What can't be swapped in a running game, FlexLab marks `RESTART` (in the Console and `hot-status.txt`) and restarts Play itself —
via the button in the FlexLab window or the file `Library/FlexLabLive/restart-play` (that's what the agent does): leave Play, Unity compiles only
what changed, Play again without a second domain reload (RustianSparks — ~5 s). These are: changing the base class; editing an already
existing generic class (shared code for different `T` crashes Mono if an old object is passed in — verified; new generic classes work right
away); new fields in a `struct`; `[Replicate]`/`[Reconcile]`; Unity/FishNet/.NET interfaces on an existing class. Outside Play, the outcome of Unity's normal compile is also in `hot-status.txt`.

## Tools
- **Game errors after an edit** — in `hot-status.txt` as `GAME_ERROR (Nx) … Assets/File.cs:line` lines (the agent sees that its code fails).
- **Checks in the game** — C# lines in `Library/FlexLabLive/run.cs` run in Play, the outcome goes to `run-result.txt` (the `Hot` helper:
  find objects, `Hot.Say`, `Hot.Shot` — a Game view screenshot with UI, `yield return seconds` — wait,
  `Hot.Until(condition, seconds)` — wait for a condition, `Hot.Step(n)` — exactly n frames, then the check goes on). The result says how many frames ran
  (`game frames: 0` — "WARNING: the game is frozen", the check is unreliable). The game doesn't freeze when Unity is out of focus: Run In Background
  is turned on for Play, and the editor ticks by itself (setting "Game keeps running when Unity is not in focus" in the window).
- **What you make in Play stays** — objects and components added in Play by hand (Hierarchy, Inspector) or by the agent via
  `Hot.Keep(object)` appear in the scene after leaving Play; `Hot.Keep` on an object that was already in the scene keeps its current
  values (position, material, component fields — even if the game moves it); all of these come back with their values and references (the scene saves itself if there are no other
  unsaved edits); `Hot.Keep(component, "Assets/…prefab")` — into a prefab (for spawned objects). Values of new fields
  set in the "New in Play" block are moved into the real fields after compiling. A scene changed on disk during Play is reloaded by
  FlexLab. After Play, the code compiles right away (even without focus on Unity).
- **Input like a player** (Input System): `Hot.Press("LeftShift")`, `Hot.Hold/Release`, `Hot.Mouse(dx, dy)`, `Hot.Click()`,
  `Hot.LockCursor()` — the state is written straight into the game's frames, so it works without focus and in batchmode.
- **A new `SyncVar<T>`** in a network component works over the network right away (the server sets it, everyone sees it, including late joiners). New generic classes — right away.
- **Unity CLI commands** (if the project has `com.unity.pipeline`): `unity command flexlab status|wait|run|undo|restart|shot|commit
  --project-path <project>` — the agent gets the outcome immediately, without polling files. `flexlab run` also works outside Play (C# in the editor: change scene objects, materials, prefabs).
- **Inspector tweaks during Play are kept** after leaving (on the same scene objects; fields that the game code itself changes are not).
- **Restarting Play keeps the state** (positions, active flags, simple fields of your scripts; timestamps are not kept).
- **Undo the last edit** — "Undo last code edit" in the FlexLab window or the file `Library/FlexLabLive/undo`.
- **The first edit in a Play session is fast** — the compiler warms up in the background when entering Play.
- **Copies of unsaved scenes** before entering Play — `Library/FlexLabLive/SceneBackups`.

## Safety nets
- **Only working code goes to teammates.** A saved `.cs` goes to the room once it compiles (outside Play — after Unity's compile, in Play —
  after the hot edit and 3.5 s without an auto-rollback). With an error it stays with the author; the window and `hot-status.txt` show
  `SHARE: <file>: NOT sent to teammates while it doesn't compile`.
- **"Send my code to the team only by button"** (setting in the window): working code waits for the "Send to team: …" button or a passed
  agent check (`run.cs`).
- **Infinite loops / infinite recursion** in hot code are stopped with an exception (5 s per frame, depth 3000) — Unity doesn't hang or crash.
- **Auto-rollback**: an edit after which the game throws a burst of new errors (30+) in the first 3 s is rolled back automatically (status `ROLLBACK`).

## For an AI agent
FlexLab AI passes [AGENT.md](AGENT.md) to Claude Code with every request by itself. For your own Claude Code, FlexLab writes it by itself into the project's `CLAUDE.local.md` (personal, kept out of git) and registers FlexLab's tools; for
Codex copy it there by hand (the team's `CLAUDE.md`/`AGENTS.md` only if everyone uses FlexLab): the agent will know that in Play it's enough to save the file, how to change scene
objects through the open editor (never the scene file as text), where to look for the result, and what applies only after Play.

**Other agents.** FlexLab → Settings → "Use Unity from your other agents" → **Connect** registers FlexLab's tools with every agent installed
on this computer: Claude Code (this project only), Claude Desktop's chat (`claude_desktop_config.json`), Cursor (`~/.cursor/mcp.json`) and Codex
(`~/.codex/config.toml`). Each gets one entry named after the project (`flexlab-<project>-<n>`), so two Unity projects don't overwrite
each other; nothing else in those files is touched, and each file is copied beside itself (`<file>.before-flexlab`, in your home folder) before FlexLab
first writes it. Restart Claude Desktop (quit and open it) to see the tools. **Disconnect** removes all these entries. The address carries a secret
token: it stays in your home folder and `Library/` (never in git or in logs). Any agent also gets the core rules with the tools themselves
(the MCP server's instructions); `help {topic:"rules"}` gives all of them.

Outside FlexLab AI's window (your own Claude Code, Claude Desktop, Cursor connected to FlexLab's address from `Library/FlexLabLive/mcp.json`)
the agent also gets what the window hands FlexLab AI: `context` (what happened in Unity since its last call, the selection), `pins`
(Scene view marks), `recorder` (the flight recorder's last 20 s: frames as pictures, movement, console, your Replay marks) and `inbox`
(parcels from Unity). To hand it one: **FlexLab → FlexLab MCP** or **Cmd/Ctrl+Alt+S** (rebind in Edit → Shortcuts → FlexLab; also in
FlexLab AI's window menu). A small window, docked beside FlexLab AI: write what to do, drop scene objects, components (by their Inspector
header), assets or files on it, or press **+** (FlexLab AI's menu: selected objects, pins, a sketch, your recorded input, a file or
folder); in Play **Replay** catches the last 20 s and its Send puts the clip in the message; **Copy**
(Cmd/Ctrl+Enter) and paste it in your agent's chat. What is copied is your text plus a line per attachment and where to find it: files
and pictures open by their path, the `inbox` tool gives the rest (pictures, components' fields). FlexLab AI's **↗** button next to the
mic copies its draft the same way. (The earlier version that wrote straight into Claude Code chats and showed their talk is kept on the
branch `mcp-chat-window`.) A small FlexLab process holds the tools' address while the editor
runs, so every agent's tool calls wait through compiles and Play entry instead of failing (up to 10 minutes; read-only calls cut by a
reload are sent again).

More for every agent: `dialog` reads an open Unity dialog and presses a button only when told which (macOS and Windows; other tools keep answering
while a dialog is open), `input` replays the play you recorded (FlexLab AI window → + → **Record my input**, in Play) at 0.25–4x,
`video` records an mp4 of the Game view (up to 300 s, needs ffmpeg) into `Library/FlexLabLive/video`, `Hot.UiShot()` / `Hot.UiClick` /
`Hot.UiDrag` see and use the game's uGUI like a pointer, and `pins` lets the agent place its own violet marks in the Scene view.
An outside agent's turn (its calls less than 90 s apart, and the files it edits between them) is recorded: `changes` lists it, and
FlexLab AI window menu → **Rewind outside agent's last turn…** takes it back after showing the files (edits you made during that turn are listed too).
For an agent with a small context (Cursor, Codex) FlexLab settings → **Tool lists…** gives it two tools instead of all: `tools` (names, then one in full) and `call`.

**Your project's own tools.** Mark a `public static` method in an editor script with `[FlexLabTool("what it does and returns")]`:
it becomes a tool for FlexLab AI and every connected agent, its parameters the arguments (`[Description("…")]` explains one; a GameObject
is passed as a hierarchy path), its scene edits one Undo step. A Markdown file with the script's name beside it is the tool's `help` page.
```csharp
[FlexLabTool("Spawns enemies around a point; returns their paths")]
public static string SpawnEnemies([Description("how many")] int count, Vector3 at = default) { … }
```

## Windows
- The first time the host presses "Open a room (I'm the host)", Windows asks about the firewall — allow Unity (port 7810, private network).
- Paths and git (from PATH) work as on Mac; for line endings set up `.gitattributes` (`* text=auto`) so that files from
  Windows and Mac are identical.

## Rooms per branch
A room = repository + branch. If someone joining is on a different branch or commit, the window warns them. Merging branches is done through git,
as usual.

**FlexLab → Branches** opens the project's branch graph (Release → Epic → Task, with the workflow's errors and warnings) in its own
window beside Unity. The graph is the team's Branch Storyline extension: FlexLab uses it from VS Code's (or Cursor's) extensions
folder, or from a folder you choose once, and builds nothing of its own. It shows the graph and keeps it current (a commit, a
branch, a checkout from anywhere); Fetch works there. Merge, squash, checkout and the other menu actions stay in VS Code or Rider.
Needs Chrome or Edge for its own window (else it opens in your browser).

## Limitations
- Two people editing the same file at the same time: the last one wins; FlexLab puts your version in
  `Library/FlexLabLive/Backups`.
- Animation curves, gradients and `[SerializeReference]` are not transferred in scenes.
- `git pull`/`checkout` (more than 150 files at once) is not broadcast — with everyone on the same commit it's identical anyway.
