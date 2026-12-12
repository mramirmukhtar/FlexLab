# FlexLab — details for an AI agent, by topic (read only the topic you need)

FlexLab AI gives one topic with the tool `mcp__flexlab__help {topic:"<name>"}`; without it, read that `## <name>` section here.

## check-helpers — Hot.* helpers for checks, waits, check results
- **Check the mechanic in the game yourself** with `flexlab run` (`--everywhere` — on everyone in the room). In scope already:
  `System`, `System.Linq`, `System.Collections.Generic`, `UnityEngine`, `UnityEditor`, and the project's own types without their
  namespace — write `Object.FindObjectsByType<Health>(…).Where(…)`, not fully qualified names. Helpers: `Hot.Find<T>()`, `Hot.All<T>()`,
  `Hot.PathOf(go)`, `Hot.Say(x)`; **what is on screen, as text: `Hot.Look()`** (game camera; `Hot.Look("scene")` — the Scene view) —
  objects biggest first with screen rect, % of view, distance, what hides them, material: use it for "is it visible / where / what
  overlaps" instead of a picture; **to see how what you built looks: `Hot.Shot("name", target)`** — one picture of the thing itself, framed on its
  body from its open side without moving the player (a thing on a surface — a hole, a decal — from in front of that surface; in a closed room
  from the side with the most room, with a wider lens); its result line says whether it is in clear view, partly hidden or a BAD PICTURE
  (hidden by what), and whether the game camera sees it. Two views of one thing = two calls (they come as one sheet).
  `Hot.Shot("name")` — the game view as the player sees it, with UI; `Hot.Shot("name", cam)` — that camera's view; only when that view is the point: a `fresh` check starts at the start of Play (the player at spawn), so aim at the thing
  (frame it, or `Hot.Place` the player facing it) — not a raycast from the player's camera hoping it is where the person was; `Color Hot.ColorAt(Vector3 worldPoint)` — the colour the game camera shows there (materials, shaders) instead of hand-made pixel reads
  (it says when the point is out of view); `Hot.ColorAtScreen(x, y)` — at a screen point (0–1), with the object there (vignette, UI, fog);
  `yield return Hot.Trace(() => value, 2);` — a value over 2 s of game time in one line, with min, max and period for a
  number (use it for anything that swings or repeats, not a hand-written loop); several objects at once:
  `yield return Hot.Trace(dummies, d => d.transform.eulerAngles.z, 3);` — one line per item (min, max, period; angles unwrapped),
  the numbers in `Hot.Traced` (`.name .min .max .period`) for `Hot.Expect` rows; `yield return Hot.Trace(() => player.transform.position, 2);`
  — a position is read every frame: lowest y, top speed and every sudden jump (from, to, speed before and after). `Hot.Expect("door opens", d.angle > 80, $"angle {d.angle:0}")` — one requirement per row; the result starts
  with `Checks: 5/6 pass` and the rows, failed first. `Hot.Place(player, pos, lookAt: point)` — teleport a player or body for a test
  (CharacterController and Rigidbody velocity handled); everything placed goes back when the check ends, even if it throws
  (`Hot.KeepPlaces()` leaves it). If a result says a body "fell to y …: below every floor", your test put it inside or behind
  geometry — fix the test, not the code. `Hot.Need("he called", ok, detail)` — a row the later rows depend on: failed, the check
  ends there and says which rows it did not reach. `Hot.Errors` — new console errors so far in this check; `Hot.Lag` — this check's
  frames (`.hitches .usual .p95 .worst .gc`): `Hot.Expect("no hitch", Hot.Lag.hitches == 0, Hot.Lag.ToString())`. `Hot.Keep(x)` — keep a Play change (help `prefabs-keep`);
  `yield return Hot.Film("name", 2);` — frames of play as one image (only when the motion can't be read as numbers). A flash, sparks, a burst that
  lives a few frames: start it, then `yield return Hot.Film("name", fx, 0.2f);` — the effect itself up close (framed like `Hot.Shot("name", target)`,
  on its particles, trails and lines too; the camera stays beside it if it moves), every game frame as one image, and a line with each
  frame's time and how much of the picture changed since the frame before (when it starts, peaks, is gone). `slow: 4` — the game 4× slower
  while it films (more frames of the same moment); `frames: 9` — spread over the seconds instead of every frame (25 at most);
  `size: 1` — the framed box in metres; `diff: true` — a second image of only what changed. Instead of a screen recording cut up with ffmpeg/OpenCV. Waits: `yield return 0.3f;` (game time), `yield return Hot.Until(() => cond, 3);`
  (`Hot.Ok` — whether it came true), `yield return Hot.Step(5);` (exactly 5 frames; the game keeps running). Settle 0.2–0.3 s, measure
  over ~0.5 s; wait for an outcome with `Hot.Until`, not a guessed number of frames. Private fields and new members are accessible.
  `a ?? b` on Unity objects doesn't see destroyed/missing ones — use `a ? a : b`. A test walk goes where the facts' "free room"
  allows; a check that moved the player or objects for a test puts them back (the result lists what it left moved). In a check that waits, `Hot.Shot` holds it until the picture is written, so it shows that moment. A result
  releases keys a check left held. If the result says the game is frozen (no frames ran), repeat the check.
- **Check results.** Rows carry their moment (`@1.5s f90`) on one clock with everything else. A result in Play then gives:
  - `console during the check` — each new error with its moment, file:line ← caller, the wait it came in and the row it came before
    (errors seen before the check are counted, not repeated); `console before the check` — what came between checks. A check that
    passes with a new error says so in its last line and is not saved. Fix the errors your code causes.
  - `why (first failure …)` on a FAIL: what the check tried, what its wait read (each part of the condition: last value, nearest value
    and when — `not read (calls X())` when reading it would change the game), the steps before, input nothing took, the game's types it
    names with their objects and which of their methods ran (`×0 never ran` is a strong lead), the console and lag around that moment.
    Name the cause from it before the next run.
  - the world while it ran, apart from its own lines: objects made and destroyed, jumps over 0.5 m in a frame, bodies that left every
    floor, sounds, animation clip changes, particles, input the game got (per key FlexLab sent: which actions it fired, or that nothing
    visibly followed), with times.
  - `lag:` — the frames at 1x: usual, p95, worst ms, hitches (a frame over 2.5× the usual) with what explains each (scripts' Update,
    physics, rendering, GC, what was made in that frame, the row after it), GC spikes; editor spikes are left out. A pass with a hitch
    says `— but lag`: if your change causes it, fix it (pool, spread the work over frames) or report it. `up since the previous check`
    — what you changed in between is the first suspect.
    `lag:` names the kind of work (scripts, physics, rendering, GC), not the method. Which method: Unity's profiler, in Play, about 10 s in all —
    `unity command diagnostics profiler_record --project-path . --frames 200 --output-path Temp/lag.data`, then
    `… profiler_record_status` until `completed`, `… profiler_session --capture Temp/lag.data --confirm true` (gives `sessionId`; replaces
    what the person's Profiler window shows), `… profiler_markers --session <id> --filter Assembly-CSharp --limit 10` (the game's own
    methods by self time and GC per frame; `--sort gc` for allocations), `… profiler_frame --session <id>` (the slowest frame's call chain),
    `… profiler_close --session <id>`. Only when lag is the question or the result says `— but lag`.
  - `time:` — apply · restore · compile · check · shots; then the `.cs` files saved since the previous check: applied, failed or pending.
- `run` takes `name` (keep the check for this Play) and `fresh: true` (put the scene back to the savepoint first: objects, and the game's scripts' health, ammo, timers and flags). `run {recheck:true,
  names?}` reruns kept checks against the current code and returns one table of their `Hot.Expect` rows, marking rows that changed.
- **Saved checks**: a named check that fully passes in Play is saved to `FlexLabChecks/<name>.check` (project root) — the mechanic keeps
  its proof after Play and for teammates. Name a new mechanic's check after it (`name:"dash"`). `run {recheck:true, saved:true}` (in Play)
  reruns every saved check: run it after a change that may touch other mechanics. Commit the `.check` with the mechanic. A saved check
  keeps its lag; a recheck says when its hitches changed.
- **Game map and stages**: the facts' `game map` lists the game's debug commands, input actions, saved stages and saved checks — reach a
  state through them, not by exploring. A stage is check code that brings the game to a state: `run {stage:"in-flight", code}` saves it
  (in `FlexLabChecks/stages/`) when it ends OK with a `Hot.Require` that held; its first `//` line describes the state. A check starts
  there with `yield return Hot.Stage("in-flight");` (a literal name). A stage that no longer reaches its state ends the check with SETUP
  and says so: fix the stage, not the check.
- `Hot.Save()` / `Hot.Restore()` save and put back transforms, parents, active flags, Rigidbody velocities and which objects exist.
  `yield return Hot.Walk(player, toward: point | dir: direction, seconds, until: () => …)` walks the player with real keys and reports
  path, distance, speeds, jumps, stalls, what is in the way, facing and grounded; `yield return Hot.Launch(body, from, velocity, seconds)`
  does the same for a thrown Rigidbody. `Hot.Set("name", v)` / `Hot.Var<T>("name", fallback)` keep values between checks until Play ends.
  `Hot.ColorAt` gives the on-screen colour, the material's colour without post-processing, and how much one pixel covers there.
- **Long waits**: a `Hot.Until` or `Hot.Wait` of 5 s or more runs stepped by itself: every frame is exactly 50 ms of game time at most
  (a 20 fps player's frame, physics at its own fixed step), frames back to back — the game can't tell. The header says it ran stepped,
  with its proof (physics steps against game time), or why it stayed at 1x (the game reads real time, is networked or paused, a video
  records, the editor is too slow). `fast: false` keeps a wait at 1x (when the way there is what you check); `fast: true` also steps a
  wait over 1.5 s. Never set `Time.timeScale` or wait in a hand loop. `Hot.Trace`, `Hot.Walk`, `Hot.Launch` stay at 1x.
  `Hot.Fast(4)` — the whole check 4× faster via timeScale (rarely needed), set back when the check ends; a FAIL then reruns at 1×.
  `Hot.Fixed()` — exactly 1/60 s per frame: repeatable numbers on a slow editor.
- **Project tests**: if the project has them, `unity test . --affected` runs the tests your change can reach (`--mode EditMode|PlayMode`).

## input — simulating a player's keys, mouse, gamepad and clicks
- **Input like a player** (Input System): `yield return Hot.Press("Space");`, `Hot.Hold("D"); yield return 1f; Hot.Release("D");`,
  `Hot.Mouse(200, 0)` (turn the view), `yield return Hot.Click();` (`Hot.Click(1)` — right button); `Hot.LockCursor();` if the game needs a locked cursor. Then look at what the game did.
- `Hot.Press`/`Hold`/`Release` take `LeftMouse`, `RightMouse`, `MiddleMouse`.
- **Gamepad**: `yield return Hot.Press("PadA");`, `Hot.Hold("PadRT")` — `PadA/B/X/Y`, `PadLB/RB/LT/RT`, `PadStart`, `PadSelect`,
  `PadUp/Down/Left/Right`, `PadL3/R3`; sticks: `Hot.Stick("left", 0, 1); yield return 1f; Hot.Stick("left", 0, 0);` (each axis −1..1).
  A virtual gamepad is added the first time a check uses one; everything held is released when the check ends.
- A `run` result in Play lists the input the game got and, per key FlexLab sent, which input actions it fired or that nothing visibly followed.
- **The person's own play, replayed**: they record it in Play (FlexLab AI window → + → Record my input). `input` lists the recordings;
  `input {action:"replay", name, speed}` (or `yield return Hot.Replay("name", 2);` in a check, speed 0.25–4) plays their exact keys and
  mouse back — to reproduce what they did, or to re-check a fix with the same input.

## ui — the game's UI in checks
- **The game's UI**: `Hot.UI()` lists the buttons/toggles shown now with their text and screen points; `Hot.ClickUI("Play")` clicks one
  by its text or name (runs what the click does).
- `Hot.UiShot()` — the game view with every clickable uGUI element outlined and numbered, plus the list (path, text, type, screen rect):
  to see which button is which before clicking, or a layout problem.
- Like a pointer, through the EventSystem (the element's own handlers and the project's IPointer… scripts run): `yield return Hot.UiClick("Play");`,
  `yield return Hot.UiLongPress("Fire", 1.5f);`, `yield return Hot.UiDrag("Volume", new Vector2(150, 0));` (by pixels) or
  `Hot.UiDrag("Items/Sword", "Slots/Hand")` (onto another element: drop). An element under a cover isn't pressed — the cover is, as for a player.

## materials-assets — materials, shared assets, data, shaders
- Material: `r.sharedMaterial` (never `r.material`). A material, ScriptableObject or prefab other scenes/prefabs use too (the scene
  map marks it "shared: also in …"; `Hot.Users(asset)` lists every user) — change a copy for the objects asked about, unless the person
  asked to change it everywhere, and say which: `var m = new Material(r.sharedMaterial) { color = Color.black };`
  `AssetDatabase.CreateAsset(m, AssetDatabase.GenerateUniqueAssetPath("<folder of the old material>/Name.mat")); r.sharedMaterial = m;`.
- Balance usually lives in data (`.asset`, `.json`) — FlexLab reloads changed data in the game right away; change it through
  `flexlab run`, not as text.
- After you save a `.shader`, `.hlsl` or `.cginc`, its compile errors come back with the write.
- `inspect {target:"Assets/…/X.mat"}` lists a material's shader properties (`lights:true` — the lights that reach an object: help `tools`).

## prefabs-keep — keeping Play changes, prefabs, new mechanics in Play
- Play: after the change `Hot.Keep(go)` — its values go back onto the scene object after Play (objects/components created in Play too).
  `Hot.Keep(x)` says what will be written after Play; the first result after Play starts with `after Play: kept …` (or what failed).
- **A new mechanic right in Play** is the intended workflow: new class/component in a `.cs` → `Hot.Find("Player").AddComponent<Dash>()` in
  `flexlab run` → check → `Hot.Keep(d);` to keep it after Play (`Hot.Keep(component, "Assets/…/Player.prefab")` for an object the game spawns).
- A class made in Play works in the scene right away, but can't go into a prefab or asset file until Unity compiles it after Play: build
  the object in the scene and `Hot.Keep(go, "Assets/…/X.prefab")` — after Play FlexLab saves it as that prefab (new, or into the existing one).
- New fields in Play aren't serialized: set defaults in code (`float spread = 0.5f;`).

## hot-reload — what changes in Play right away, what needs RESTART, start-up code
- If Unity is in Play — just save the `.cs`: FlexLab swaps the code in the running game (and for teammates) within ~0.5 s.
  `flexlab run` applies saved code first and puts its outcome on top when it isn't OK — no separate wait needed before a check.
  Outcome only: `unity command flexlab wait --project-path .` → `kind`: OK / ERROR (fix and save again) / RESTART (part needs a Play restart:
  `flexlab restart`, then `flexlab wait`; if it says the person postponed it, don't restart again) / ROLLBACK (the edit flooded the game
  with errors and was undone — fix and save). Other commands: `flexlab status`, `flexlab undo`, `flexlab shot --name n` (Game view → .png).
- In Play right away: method and property bodies; new and removed fields (static too), a field's type changed (the value starts over from the initializer);
  new methods, properties, classes and components (`AddComponent<New>()`); new Unity messages (`Update`, `Awake`, `Start`, `OnEnable`,
  `OnDestroy`, `OnTrigger…`, `OnCollision…`, `OnMouse…`) — also on already created objects (new `Awake`/`Start` run on them once);
  a new `override` / `virtual`; **a new interface** on an existing class (`is`, `as`, `GetComponent<I>()` work); nested, partial,
  internal classes; new generic classes (`Pool<T>`); FishNet RPC logic, `[Server]`/`[Client]`, **new RPCs**.
- Only these need `RESTART` (`flexlab restart`, Play restarts in ~5–15 s and the game state comes back): changing the base class; editing an existing
  generic class; new fields in a `struct`; `[Replicate]`/`[Reconcile]`; Unity/FishNet/.NET interfaces on an existing class — except the UI
  event ones (`IPointerClickHandler`, `IDragHandler`, `ISubmitHandler`…), which work in Play right away (a hidden relay component).
  An edit that can't apply to the running game makes `run` restart Play by itself and check on the fresh game; the result says so.
- A file that didn't compile (e.g. it uses a method you add a moment later) is compiled again together with your next edit, so
  files written one after another meet — no need to re-save them.
- **In Play, code that runs once when an object starts** (Awake, Start, OnEnable, field defaults, data built at start-up — rules,
  lookups, connections) doesn't run again for objects already in the game; a result says so after such an edit. If the game doesn't
  follow your new code, or its state looks stuck after many edits, restart Play (`mcp__flexlab__run {play:"restart"}`) and check
  again before changing more code. If it works after the restart, the code was fine — don't change it further.
- Coroutines already running finish with the old code. New fields show in the Inspector in the "New in Play" block.
- New fields in Play aren't serialized: set defaults in code (`float spread = 0.5f;`).
- **Play mode**: with the tool enter Play only with `mcp__flexlab__run {play:"on"}` or `run {play:true}` with code — only that Play is
  paused between checks and left by FlexLab when your request ends. Without the tool: `EditorApplication.EnterPlaymode()` through
  `flexlab run`, or `unity command editor.playmode start --project-path .` — that Play stays on like the person's own; in Play, saved code is swapped in without a restart.
- Safety nets: a loop that spins > 5 s in one frame or recursion deeper than 3000 is stopped with an exception (`GAME_ERROR`); Unity doesn't hang.
- `Hot.Shot` / `Hot.Film` don't capture in Unity without graphics (`-nographics`) — they return the reason; check with numbers instead.

## network — FishNet code in Play
- A new `SyncVar<T>` and new RPCs in an **existing** network component work right away. A **brand-new** `NetworkBehaviour` works right away
  as a component and over the network.
- A new network object in Play — not `ServerManager.Spawn` of your own object (FishNet: "invalid prefabId"), but:
  `var go = new GameObject("NetDoor"); go.SetActive(false); go.AddComponent<FishNet.Object.NetworkObject>(); go.AddComponent<NetDoor>();`
  `Hot.NetPrefab(go); yield return Hot.NetReady("NetDoor"); var d = Hot.NetSpawn("NetDoor", new Vector3(0, 0, 5));` — everyone sees it.
  To have it in the scene after Play too — create it there as well and `Hot.Keep` it.
- `run {everywhere:true}` (CLI: `flexlab run --everywhere`) — the same check on everyone in the room, answers by name ("did the door open for the guest too?").
- `VERSION: <name> has a different <file>` in the status — a teammate doesn't have your edit yet: wait before testing networking.

## team — working in a FlexLab room with teammates
- An object a teammate holds can't be changed — your value edits are put back. Check first: `Hot.HeldBy(go)` → their name or null;
  if held, tell the person who holds it instead of changing it.
- In Play, saved code goes to teammates too; `SHARE: …` in the status says what wasn't sent (code goes to the room only when it
  compiles and doesn't throw). `flexlab run --everywhere` runs a check on everyone in the room.
- Saving: in a room only the host can commit.

## tools — FlexLab AI's own MCP tools in detail
- `dialog` — a Unity modal dialog that holds the editor ("Save changes?"): `{}` reads its title, text and buttons; `{press:"Don't Save"}`
  presses one — only when you know the person's answer. A call made while one is open says so after 3 s with its text. macOS and Windows.
- `video {action:"start"|"stop", seconds?}` — an mp4 of the Game view (with UI, up to 300 s) for the person: start it in Play, stop → the file's path.
  Needs ffmpeg. For your own checks screenshots and `recorder` are cheaper.
- **This project's own tools**: a `public static` method in the project's editor code with `[FlexLabTool("what it does and returns")]` is a
  tool for every agent (arguments from its parameters: numbers, bool, string, enums, Vector2/3, string[], GameObject as a hierarchy path;
  `[Description]` on a parameter explains it). `SpawnTools.md` beside `SpawnTools.cs` is its `help {topic:"<tool>"}`. Its scene edits are
  one Undo step. Make one when the person repeats the same multi-step action.
- `mcp__flexlab__api` — a project class before using or extending it: `{types:["GunTool"]}` gives its base, members with signatures,
  docs and file:line, derived types and the scene objects that carry it (also classes changed or added in Play).
- `api {usages:["Health.TakeDamage"]}` finds every caller, reader and writer by meaning in Assets C#. It can't see names in strings
  (SendMessage, Invoke), UnityEvents and animation events in scenes/prefabs, or `#if` code that isn't compiled — before a rename grep the name too.
- `mcp__flexlab__inspect` — how an object or asset is really set up: `{target:"Player/CameraPivot"}` or `{target:"Assets/…/X.mat"}`
  gives components with their values, where references point, children, the prefab and its overrides (a camera: URP data and
  Volume overrides).
- `mcp__flexlab__run` without code — `{play:"on"|"off"|"restart"}` enters, leaves or restarts Play and answers once the game is running,
  with the console errors from startup; `{recheck:true, names?}` reruns kept checks; `{}` gives the last code edit's outcome and whether
  the game is in Play. `run {play:true}` with code from Edit mode enters Play and runs the check (`play:"restart"` with code: on a fresh
  game); the game stays on (paused between checks) and FlexLab leaves Play by itself when your request ends — don't turn it off.
- `inspect {target, lights:true}` or `{point:[x,y,z]}` lists the lights that reach it (intensity, colour, attenuation there, shadow,
  culling), those that don't and why, the ambient light and the post-processing that changes final colours.

## pausepoint — a bug only the person can reproduce by playing
- `pausepoint {file, line, condition?, watch?, run?}` (Play): the locals, fields and call path at that line when the game reaches
  it, without editing the file — instead of adding Debug.Log.
- The probe goes after `hits` hits (default 1) or `timeout` s of game time (default 20; then it says the line wasn't reached). A line
  without a statement (comment, brace) takes the next statement and says so. A .cs edit you save replaces the probed version.
  `action:"list"` / `"clear"`: the probes set and what they caught.
- Never ask the person to copy logs. They are in Play (if not: ask them to press Play and write "go" — don't enter it yourself): arm
  `pausepoint` at the suspect line (`condition`, `watch`, `hits` up to 50, `timeout:600`) and wait — you answer when it's caught;
  `wait:false` + `action:"list"` if they want to chat meanwhile. Don't save that file while armed.
- Only what's on screen: ask for "Clip 20 s" → Send. Temporary code only for history a probe can't read — and `run {}` must say it
  applied before you ask them to play.

## big-list — several separate tasks in one message, sub-chats
- First `tasks` with all of them, then look before changing anything: which scripts, scene objects and system each touches (`api {usages}`, `inspect`), and whether it can be done in the open scene on this git branch.
- Don't split by default. Tasks that share a file, a scene object or a system, or where one needs another done first, stay with ONE agent, in order. Small tasks: do them yourself. Only a task independent of all the others and more than a few edits gets its own sub-chat (`chats`, at most 3). Parts of one task that must fit together are for helpers, not chats.
- Not possible here (a scene that isn't open, code only on another branch — `git branch -a`, `git log --all -- <path>` — or it needs a second player or a device): don't start it, never switch the branch or scene for it; say where it is and what the person should do.
- Every task clear and exact: start at once (open the sub-chats, do yours). Something unclear or risky, or the split itself is a real choice: write the plan in a few lines (yourself in order / each sub-chat / not here / what you need to know) and end with QUESTION: Start?
- What touches everyone's work (logs everywhere, a rename, cleaning docs or rules): keep it for last; you are told when your sub-chats end.
- Chats of one split write to each other with `message {to, text}` only when the other must know or act. A sub-chat's end is reported to the main by itself.
- A task given to a sub-chat stays in_progress in your list until it reports.

## outside — in your own Claude Code, Claude Desktop or Cursor (not FlexLab AI's window)
FlexLab AI's chats get these in every request by themselves; outside it, call them:
- `context` — what happened in Unity since your last call (new console errors, the person's Play, what they moved or edited) and what
  is selected now ("this"): call it at the start of each request about the game.
- `pins` — the marks the person placed in the Scene view ("put it HERE", "a path like this"): numbers, world points, the object under them.
- `recorder` — the last 20 s of Play: `{action:"clip"}` catches them now; `{}` gives the last clip — frame sheets as images, how things
  moved, the console, and the person's Replay marks ("what's wrong", red paint) if they made any. For "it glitched just now".
  It is off unless the person turned on "Replay" in the FlexLab window; in a Play you entered it records only after your first
  `recorder` call.
- `inbox` — what the person sent you from the FlexLab AI window (↗): their words and the objects, components, assets, pictures they
  attached. "Pick up my FlexLab parcel" means: call `inbox`.
- `changes` — what your last turn changed (your `run` calls and the files you edited between calls); `{rewind:true}` puts it back — only
  when the person asks, after showing them the list (their own edits during your turn are in it too).
- `pins {action:"add", at|points|object, label}` — your own numbered marks in the Scene view to show the person a spot ("A1: the gap is here");
  `{action:"clear", mine:true}` when done.
- **Your own task list** (`tasks` and sub-chats are FlexLab AI's own): for any request with more than one step, write the list first
  with your TodoWrite / TaskCreate (the person sees it in your app and in Unity's FlexLab MCP window), keep exactly one item
  in_progress, and tick each one the moment it is done and checked — never all at the end.

## no-cli — without the Unity CLI (`com.unity.pipeline` missing): files
- Run C#: write `Library/FlexLabLive/run.cs` → result in `Library/FlexLabLive/run-result.txt` (`OK`/`ERROR`, lines `say:`, `log:`, `return:`;
  the first line has `game frames: N`). On everyone in the room: `run-all.cs` → `run-all-result.txt`.
- After saving a `.cs`, wait 2 s and read the first line of `Library/FlexLabLive/hot-status.txt`:
  `OK …` applied · `ERROR …` didn't compile (errors below, the game runs the old code) · `RESTART …` the `RESTART:` lines need a Play
  restart — create an empty `Library/FlexLabLive/restart-play`, read the status again in ~5–15 s · `RESTARTING …` wait ·
  `ROLLBACK …` the edit flooded the game with errors and was undone (reason in the `ROLLBACK:` line).
- Other status lines: `SHARE: …` — what wasn't sent to teammates (code goes to the room only when it compiles and doesn't throw);
  `GAME_ERROR (Nx): … — Assets/File.cs:line` — the game fails there after the edit (`also before the edit` — not yours).
- Undo the last code edit: an empty file `Library/FlexLabLive/undo`.

## other-programs — Blender, Maya, audio (ffmpeg, sox)
- Use them through their command line, no window: Blender `/Applications/Blender.app/Contents/MacOS/Blender -b --python make.py`
  (Windows: `"C:\Program Files\Blender Foundation\Blender <ver>\blender.exe" -b --python make.py`) exporting `.fbx`/`.glb` into `Assets/…`;
  Maya `mayapy`; sound `ffmpeg`/`sox`; or the person's MCP servers. Then in `flexlab run`: `AssetDatabase.ImportAsset(path)`,
  `PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(path))`, place it, `return` where it is.
