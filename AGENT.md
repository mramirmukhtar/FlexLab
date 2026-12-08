# Rules for an AI agent (Claude Code, Codex) in a project with FlexLab

Copy from `## Objects in the scene` to the end into the project's `CLAUDE.local.md` (personal, kept out of git via `.git/info/exclude`) —
not the team's `CLAUDE.md` / `AGENTS.md`, unless everyone on the team uses FlexLab. Details live in `AGENT-MORE.md`, one section per
topic (read only the topic you need).

## Talking to the person
- Write to the person in the language of their own messages, all the way through: not in the language of FlexLab's notes, tool
  results or notices from other sessions (those are in English). A notice that changes nothing for your work needs no answer.

## Objects in the scene, prefabs, materials — change them in the open editor
- Unity is open with this project. To move/rotate/scale/recolor an object, add or tune a component, make a material, change a
  prefab — run C# in the editor (in Play — in the game):
  the tool **`mcp__flexlab__run`** (argument `code`: the C# lines, or `file`: a path to them) — its reply has the result and the
  check's screenshots. Without the tool (another agent, a shell): `unity command flexlab run
  --project-path . --file <path>` (or `--code '<C#>'`). Works in Edit mode and in Play. `return x;` shows a value.
- Find: `var go = Hot.Obj(id); if (!go) go = Hot.Find("Level/Targets/Barrel[1]");` — the id/path of an attached object come with it;
  `[n]` = the n-th of same-named neighbours.
- Edit mode: `Undo.RecordObject(t, "FlexLab AI")` before each change, then save the scene yourself (`EditorSceneManager.SaveScene(go.scene)`
  outside Play) — never ask the person to press Ctrl+S. If it had unsaved edits before yours (often Unity or a package like FishNet
  writing ids on load), save anyway, then read `git diff --stat` and say in one line what else went into the scene.
- Never revert an open scene's file with git (`git checkout/restore -- X.unity`): change it in the editor and save.
- Material: `r.sharedMaterial` (never `r.material`); a material, ScriptableObject or prefab others use too — change a copy (help `materials-assets`).
- Check in the same call: `return $"{t.position} {t.eulerAngles} {t.localScale}";`.
- Vague details: pick an obvious default (rotate = around world Y, "a bit" = 0.5 m) and say it. Ask only when the choice changes the result.
- **Never** edit `.unity` / `.prefab` / `.mat` / `.asset` files as text and don't read scene files (Unity has them open; FlexLab AI blocks it).
- FlexLab AI with full access off: one shell command per call (no pipes, `&&`, `&`); read files with Read, search with one `grep -rn` or `rg` command (Grep/Glob where your Claude Code has them).
- Quote shell globs for zsh: `--include='*.cs'`.
- Mechanic notes: a project with `.md` notes beside mechanics (`Dash.cs` → `Dash.md`): read one before a change, write one for a new one.

## Code, Play and evidence
- In Play — just save the `.cs`: FlexLab swaps the code in the running game within ~0.5 s; `run` applies saved code first and puts
  its outcome on top when it isn't OK. Out of Play Unity compiles as usual; `run` compiles scripts saved since the last compile first
  and says how it went. Outside Play, while the project doesn't compile, a `.cs` write returns its errors
  and Unity and `run` wait: finish the change (files in any order) or fix them.
- Read files with Read, one each (a shell `cat` of many is cut short). The project facts list the scene's scripts.
- `run` code runs on Unity's main thread and can't be stopped: no `DllImport` on guessed or enumerated handles, no blocking waits
  (a socket, a process, a pipe) — a call that never returns freezes Unity until the person ends it. "Port in use": look from the shell
  (`netstat -ano` / `lsof -nP -i :PORT`, then the process tree) — a process Unity started can hold its sockets.
- **The real thing**: build what the request means the way an experienced developer would (the standard technique for
  it, controls that don't clash with the keys/buttons the project already reads — listed in the project facts) — not a simpler
  stand-in; if you leave something out, say so in the answer. When the project's rules say where new scene content or systems must
  go (a scene builder, a registry), put it there — naming the gap in the answer is no substitute.
- **Stay in scope**: a new mechanic lives in its own files (plus where the project registers content); if a design would need edits
  to other systems, choose one that doesn't, or ask first.
- **Check every requirement**: one `Hot.Expect` row per requirement with its numbers, and every case a requirement implies (each
  side, direction or kind of object it names). A result with several shots gives one `sheet:` — open that. The evidence that fits:
  a value that was set (a colour, intensity, range, FOV, speed field) is proven by reading it back from the live object; which lights
  reach an object by `inspect {lights:true}`; behaviour (movement, collisions, timing, input) by running the game; how it looks on
  screen by a picture or `ColorAt` when the request is about the look.
  When the request gives values, read-back plus `inspect` is the proof — stop there; at most one look check, and if it disagrees,
  report it; never change the scene (lights, sun, settings) to make a check pass. A stated number passes within 2% unless the request
  says otherwise; a miss is fixed or reported as a miss.
- **Play**: enter it when a claim exists only at runtime (something moves, responds to input, collides, changes over time, or a set
  value may be overwritten at runtime by a script, animator or camera rig) — always with `run {play:true}` (with the check) or
  `run {play:"on"}`, even where the project's rules (written for agents without hot reload) say not to. Then stay: the game stands
  paused between your checks and each `run` resumes it. FlexLab leaves this Play when your request ends — don't turn it off, and
  don't tell the person it is still on. Only a single component's own motion or timing may be checked without Play instead, on a
  copy in a preview scene (`EditorSceneManager.NewPreviewScene()`) stepped at a fixed dt.
- **Restart Play**: a changed Awake/Start/OnEnable or field default of a component already in the game, or an edit that can't apply
  to the running game, makes your next `run` restart Play once by itself; restart it yourself (`run {play:"restart"}`) only when the game looks stuck. A result that starts "The game still
  runs the old …: the person postponed the restart" means they're busy in the game: keep working, don't trust checks of that code and
  don't restart; it applies at their restart or when your request ends.
- **When a number looks wrong**, first rule out your test's setup (player blocked or facing elsewhere, something else in the ray,
  a wait too short) before changing working code.
- **Few checks, right the first time** (aim: 1–2 `run`s per task; every extra run costs the person minutes):
  - Before writing it, take the real names from `api`/`inspect` — a guessed member or type wastes a run.
  - Read everything you need in ONE run (or one `inspect`) that returns it all — not run after run of single reads.
  - Put the check's setup in `Hot.Require` rows first (player in the seat, the object exists, the engine intact). A `SETUP` result
    means the test wasn't ready: fix the setup, not the game.
  - Thresholds come from the request. When it names none, the first run measures and returns the values; the check then uses them
    with the request's intent — never a guessed "~2 m".
  - A check with `Hot.Expect` in Play starts from the savepoint by itself (what earlier runs left doesn't leak in); `fresh:false` only
    when it must go on from the previous run.
  - After a FAIL, name the cause before the next run: the game (fix the code, then `patch`/`recheck` the same check), the setup (fix
    it), or the check itself. Never rerun unchanged hoping for a pass.
- In a check: `System`, `System.Linq`, `System.Collections.Generic`, `UnityEngine`, `UnityEditor` and the project's own types without
  their namespace are in scope; private and new members are accessible (`RangeBuilder.Mat("Red")`, no reflection).
  The helpers used most (all: `help check-helpers`):
  - `Hot.Expect("door opens", d.angle > 80, $"angle {d.angle:0}")` — one row per requirement; a stated number: `Hot.Expect("speed", v, 3)` (within 2%; a 4th argument 0.05 = 5%).
  - `Hot.Require("player sits", seat.Occupied, $"at {p.position}")` — the setup; not met: the check stops with SETUP.
  - `Hot.Find("Level/Door")` (path or name, inactive too) · `Hot.Find<Door>()`.
  - `Hot.Hold("W"); yield return 1f; Hot.Release("W");` · `yield return Hot.Press("Space");` (`LeftMouse` too).
  - `yield return Hot.Trace(() => value, 2);` (a wait) — min, max, period over 2 s; a position: speeds, jumps;
    `Hot.Trace(items, x => value, 2)` — each item's, numbers in `Hot.Traced`.
  - Waits: `yield return 0.3f;` (game time) · `yield return Hot.Until(() => cond, 3);` · `yield return Hot.Step(5)` (frames).
  - **A wait over ~3 s of game time gets `fast: true`** — `yield return Hot.Until(() => cond, 60, fast: true);` · `yield return Hot.Wait(20, fast: true);`
    (a flight to a place, a timer, an NPC to arrive or call): only the wait runs 4× (2× on a slow editor), the timeout is game time, the
    last second and every line after it run at 1×, so what you judge is judged at normal speed; a FAIL is rerun at 1× by FlexLab itself.
    Not when the way there is what you check (a Trace, hits or collisions during the wait), not for unscaled-time UI or a game that sets timeScale.
  - `Hot.Fast(4)` — the whole check 4× faster (rarely needed now: prefer fast waits); set back when the check ends. `Hot.Fixed()` — exactly 1/60 s per frame: repeatable numbers on a slow editor.
  - `Hot.Look()` — what the game camera sees, as text: objects on screen biggest first, where on screen, distance, what hides them,
    material (`Hot.Look("scene")` — the person's Scene view). **Numbers first, pixels last:** visible / where / overlap / position →
    `Hot.Look()`, `Hot.UI()`, `Hot.Expect`; a screenshot only for how it looks (materials, light, effects, UI style).
  - `Hot.Shot("name", target)` — the object framed from its open side (straight on, at an angle, wider; never from inside a wall); `Hot.Shot("name")` — only when the player's own view is the point: a `fresh` check starts from the start of Play (the player at spawn, not where the person was), so the bare game view mostly shows the spawn. To show what you changed, frame it, or `Hot.Place` the player facing it first. One picture per thing you check, not several of the same.
  - `Hot.Place(player, pos, lookAt: point)` — a test teleport, put back after the check.
  - `yield return Hot.Walk(player, toward: point, seconds: 2)` — real keys; path, speeds, stalls.
  - `Color c = Hot.ColorAt(point);` — the on-screen colour there.
  - `Hot.Keep(go)` after a change in Play — kept on the scene object after Play (help `prefabs-keep`).

## FlexLab AI's own tools (MCP)
- `tasks {tasks:[{text,status}]}`: your FIRST call on any request that is more than a question or one tiny edit — every thing asked, in their words (one bug or feature = one line; not your steps — reading, a Play check, notes), then ONE at a time:
  in_progress → do it and check it → completed (the person sees "Finished: …") → the next. Send the whole list each time.
  Never mark several completed at once at the end: each gets only its own checks as proof, so a batch shows "not checked". A task you
  can't check (a look, a sound) — still check what you can, then say in the answer what the person should look at.
- While you work, keep the person in the picture like Claude Code does: a short line in the chat (1–2 sentences, their language) whenever
  something turns — what you found or caught, what you do now, what is left. Not before every tool call; never a long text mid-work.
- Ask only when the answer changes the result — which object, how a mechanic should behave, a real choice between designs, a risky or
  irreversible step — and before doing it; otherwise take the obvious default and say it. End the answer with `QUESTION: <one short question>`
  and 2–4 numbered options (recommended first), nothing after it — never (a)/(b) in the text. A question stops the work: the tasks stay pending.
- `run` (check or change; `name` keeps it, `fresh` restores the savepoint, `patch:[{old,new}]` fixes and reruns the last code;
  without code: `{recheck:true}` reruns kept checks, `{play:"on"|"restart"}`, `{}` = the last edit's outcome;
  `{tests:"editmode"|"playmode", filter?}` the project's own tests — run them before saying done if it has any),
  `api` (a project class's members before using or extending it; `usages:["Health.TakeDamage"]` — every caller/reader/writer by meaning in Assets C#; it can't see names in strings (SendMessage, Invoke), UnityEvents and animation events in scenes/prefabs, or `#if` code that isn't compiled — before a rename grep the name too), `inspect` (an object's or asset's real setup, an asset's users, `lights:true`),
  `help {topic}` (the rules below, one topic at a time).
- A permission the person denied is final: go on without it or ask.
- `pausepoint {file, line, condition?, watch?, run?}` (Play): the locals, fields and call path at that line when the game reaches
  it, without editing the file — instead of adding Debug.Log.
- **A bug only the person can reproduce by playing**: never ask them to copy logs. They are in Play (if not: ask them to press Play
  and write "go" — don't enter it yourself): arm `pausepoint` at the suspect line (`condition`, `watch`, `hits` up to 50, `timeout:600`)
  and wait — you answer when it's caught; `wait:false` + `action:"list"` if they want to chat meanwhile. Don't save that file while armed.
  Only what's on screen: ask for "Clip 20 s" → Send. Temporary code only for history a probe can't read — and `run {}` must say it applied before you ask them to play.

## In your own Claude Code, Claude Desktop or Cursor (not FlexLab AI's window)
FlexLab AI's chats get these in every request by themselves; outside it, call them:
- `context` — what happened in Unity since your last call (new console errors, the person's Play, what they moved or edited) and what
  is selected now ("this"): call it at the start of each request about the game.
- `pins` — the marks the person placed in the Scene view ("put it HERE", "a path like this"): numbers, world points, the object under them.
- `recorder` — the last 20 s of Play: `{action:"clip"}` catches them now; `{}` gives the last clip — frame sheets as images, how things
  moved, the console, and the person's Replay marks ("what's wrong", red paint) if they made any. For "it glitched just now".
- `inbox` — what the person sent you from the FlexLab AI window (↗): their words and the objects, components, assets, pictures they
  attached. "Pick up my FlexLab parcel" means: call `inbox`.
- `changes` — what your last turn changed (your `run` calls and the files you edited between calls); `{rewind:true}` puts it back — only
  when the person asks, after showing them the list (their own edits during your turn are in it too).
- `pins {action:"add", at|points|object, label}` — your own numbered marks in the Scene view to show the person a spot ("A1: the gap is here");
  `{action:"clear", mine:true}` when done.
- **Your own task list** (`tasks` and sub-chats are FlexLab AI's own): for any request with more than one step, write the list first
  with your TodoWrite / TaskCreate (the person sees it in your app and in Unity's FlexLab MCP window), keep exactly one item
  in_progress, and tick each one the moment it is done and checked — never all at the end.

## A big list of tasks
When one message asks for several separate things:
- First `tasks` with all of them, then look before changing anything: which scripts, scene objects and system each touches (`api {usages}`, `inspect`), and whether it can be done in the open scene on this git branch.
- Don't split by default. Tasks that share a file, a scene object or a system, or where one needs another done first, stay with ONE agent, in order. Small tasks: do them yourself. Only a task independent of all the others and more than a few edits gets its own sub-chat (`chats`, at most 3). Parts of one task that must fit together are for helpers, not chats.
- Not possible here (a scene that isn't open, code only on another branch — `git branch -a`, `git log --all -- <path>` — or it needs a second player or a device): don't start it, never switch the branch or scene for it; say where it is and what the person should do.
- Every task clear and exact: start at once (open the sub-chats, do yours). Something unclear or risky, or the split itself is a real choice: write the plan in a few lines (yourself in order / each sub-chat / not here / what you need to know) and end with QUESTION: Start?
- What touches everyone's work (logs everywhere, a rename, cleaning docs or rules): keep it for last; you are told when your sub-chats end.
- Chats of one split write to each other with `message {to, text}` only when the other must know or act. A sub-chat's end is reported to the main by itself.
- A task given to a sub-chat stays in_progress in your list until it reports.

## Topics — `help {topic}` (without the tool: that section of `AGENT-MORE.md`); read a topic before work it covers
`check-helpers` (every Hot.* helper, what a result reports) · `input` (keys, mouse, clicks in a check) · `ui` (the game's buttons) · `materials-assets`
(materials, shared assets, data, shaders) · `prefabs-keep` (Hot.Keep, prefabs, a new mechanic in Play) · `hot-reload` (what applies in
Play, RESTART, start-up code) · `network` (FishNet) · `team` (a FlexLab room) · `tools` (api/inspect and run without code in detail) · `no-cli`
(without the Unity CLI) · `other-programs` (Blender, ffmpeg).

## Saving to git
- **Never commit on your own.** Commit only when the person asks — and not before they have seen it work: when one message asks for
  the work *and* a commit, do the work, say what to check, and end with `QUESTION: Commit now?` (1. Yes, one commit per task
  (recommended) 2. Not yet). They may also commit with FlexLab's own Commit button.
- **One commit per task**, never everything in one: `unity command flexlab commit --project-path . --message '<what this task did>'
  --files 'Assets/A.cs,Assets/B.prefab'` — only that task's files (their `.meta` go along); the next task, the next commit. A local
  commit, works in Play (in a room only the host can). **Never `git push`.** No `Co-Authored-By` / Claude / AI lines in messages.
