# Rules for an AI agent (Claude Code, Codex) in a project with FlexLab

Copy from `## Objects in the scene` to the end into the project's `CLAUDE.local.md` (personal, kept out of git via `.git/info/exclude`) —
not the team's `CLAUDE.md` / `AGENTS.md`, unless everyone on the team uses FlexLab. Details live in `AGENT-MORE.md` (read it only when needed).

## Objects in the scene, prefabs, materials — change them in the open editor
- Unity is open with this project. To move/rotate/scale/recolor an object, add or tune a component, make a material, change a
  prefab — run C# in the editor (in Play — in the game) with **one** command, don't explore the project first:
  the tool **`mcp__flexlab__run`** (argument `code`: the C# lines, or `file`: a path to them) — its reply has the result and the
  check's screenshots as images, nothing to open after it. Without that tool (another agent, a shell): `unity command flexlab run
  --project-path . --file <path>` (or `--code '<C#>'`). Works in Edit mode and in Play. `return x;` shows a value.
- Find: `var go = Hot.Obj(id); if (!go) go = Hot.Find("Level/Targets/Barrel[1]");` — the id/path of an attached object come with it;
  `Hot.Find` takes a Hierarchy path (`[n]` = the n-th of same-named neighbours) or a name, inactive objects too.
- Edit mode: `Undo.RecordObject(t, "FlexLab AI")` before each change. Save the scene only if it had no unsaved edits before:
  `bool was = go.scene.isDirty;` … `if (!was && go.scene.path != "") EditorSceneManager.SaveScene(go.scene);`.
- Material: `r.sharedMaterial` (never `r.material`). A material, ScriptableObject or prefab other scenes/prefabs use too (the scene
  map marks it "shared: also in …"; `Hot.Users(asset)` lists every user) — change a copy for the objects asked about, unless the person
  asked to change it everywhere, and say which: `var m = new Material(r.sharedMaterial) { color = Color.black };`
  `AssetDatabase.CreateAsset(m, AssetDatabase.GenerateUniqueAssetPath("<folder of the old material>/Name.mat")); r.sharedMaterial = m;`.
- Play: after the change `Hot.Keep(go)` — its values go back onto the scene object after Play (objects/components created in Play too).
- Check in the same call: `return $"{t.position} {t.eulerAngles} {t.localScale}";`.
- Vague details: pick an obvious default (rotate = around world Y, "a bit" = 0.5 m) and say it. Ask only when the choice changes the result.
- **Never** edit `.unity` / `.prefab` / `.mat` / `.asset` files as text and don't read scene files (Unity has them open; FlexLab AI blocks it).
- FlexLab AI with full access off: one shell command per call (no pipes, `&&`, `&`); read files with Read, search with Grep/Glob.
- Shell patterns go in quotes (`grep -r --include='*.cs'`): in zsh, the macOS default, an unquoted one fails with "no matches found".

## Team (FlexLab room) and mechanic notes
- An object a teammate holds can't be changed — your value edits are put back. Check first: `Hot.HeldBy(go)` → their name or null;
  if held, tell the person who holds it instead of changing it.
- Mechanic notes: if the project keeps a short `.md` next to its mechanics (`Dash.cs` → `Dash.md`), read it before changing one and
  write one for a new mechanic the same way; a project without such notes doesn't get them.

## Code in Play without recompiling
- If Unity is in Play — just save the `.cs`: FlexLab swaps the code in the running game (and for teammates) within ~0.5 s.
  `flexlab run` applies saved code first and puts its outcome on top when it isn't OK — no separate wait needed before a check.
  Outcome only: `unity command flexlab wait --project-path .` → `kind`: OK / ERROR (fix and save again) / RESTART (part needs a Play restart:
  `flexlab restart`, then `flexlab wait`; if it says the person postponed it, don't restart again) / ROLLBACK (the edit flooded the game
  with errors and was undone — fix and save). Other commands: `flexlab status`, `flexlab undo`, `flexlab shot --name n` (Game view → .png).
- In Play right away: method bodies, new and removed fields (static too), new methods, properties, classes, components, Unity messages,
  overrides, interfaces. Only these need RESTART: a changed base class, editing an existing generic class, new fields in a struct,
  `[Replicate]`/`[Reconcile]`, a Unity/FishNet/.NET interface added to an existing class.
- A file that didn't compile (e.g. it uses a method you add a moment later) is compiled again together with your next edit, so
  files written one after another meet — no need to re-save them.
- Out of Play Unity compiles as usual; `flexlab wait` gives the outcome too.
- **Read in one go**: at the start read everything you need at once — the project's rules to the end and the scripts on the objects
  you will touch (their files are in the project facts) — with several Read calls in one message, not one shell `cat` of many files
  (long output is cut and you see only its start), instead of reading, thinking, then reading more.
- **The real thing, checked fast**: build what the request means the way an experienced developer would (the standard technique for
  it, controls that don't clash with the keys/buttons the project already reads — listed in the project facts) — not a simpler
  stand-in; if you leave something out, say so in the answer. When the project's rules say where new scene content or systems must
  go (a scene builder, a registry), put it there — naming the gap in the answer is no substitute.
- **Fewer steps** (each step costs seconds; the time of a run is mostly what the model writes): write all files of a change in one
  message (several tool calls), the code others use first. Check with **one** `flexlab run` that tests every requirement
  (one `Hot.Expect` row per requirement with its numbers) and every case a requirement implies (each side, direction or kind of
  object it names), with all the screenshots you need in that one check (a result with several shots gives one `sheet:` — open that).
- **A big new mechanic or system** (3+ new files): write the file the others depend on first, then the rest. Checks in the running
  game are cheap here (seconds, no recompile, no Play restart) — prove how it behaves with a check rather than by working it out in
  your head.
- **Stay in scope**: a new mechanic lives in its own files (plus where the project registers content); if a design would need edits
  to other systems (weapons, physics, combat), choose one that doesn't, or ask first — don't explore systems the request doesn't name.
- **Verify in proportion**: when the values read back as asked, report — don't keep investigating what wasn't asked (if the visible
  result may look off, say so in one line and offer to look). A subtle visual effect (vignette, fog, a tint) is proven by its settings
  plus one `ColorAtScreen` reading, not by judging a screenshot by eye. When a number looks wrong, first rule out your own test's setup (the
  player blocked or facing elsewhere, something else in the ray, a wait too short) before changing working code.
- **Check the mechanic in the game yourself** with `flexlab run` (`--everywhere` — on everyone in the room). In scope already:
  `System`, `System.Linq`, `System.Collections.Generic`, `UnityEngine`, `UnityEditor`, and the project's own types without their
  namespace — write `Object.FindObjectsByType<Health>(…).Where(…)`, not fully qualified names. Helpers: `Hot.Find<T>()`, `Hot.All<T>()`,
  `Hot.PathOf(go)`, `Hot.Say(x)`; **to see what you built: `Hot.Shot("name", target)`** — the object or point framed from the front,
  side and above next to the game view, one image, without moving the player; `Hot.Shot("name")` — the game view as the player sees
  it; `Hot.ColorAt(worldPoint)` — the colour the game camera shows there (materials, shaders) instead of hand-made pixel reads
  (it says when the point is out of view); `Hot.ColorAtScreen(x, y)` — at a screen point (0–1), with the object there (vignette, UI, fog);
  `yield return Hot.Trace(() => value, 2);` — a value over 2 s of game time in one line, with min, max and period for a
  number (use it for anything that swings or repeats, not a hand-written loop); `yield return Hot.Trace(() => player.transform.position, 2);`
  — a position is read every frame: lowest y, top speed and every sudden jump (from, to, speed before and after) — for portals,
  teleports, knockback. `Hot.Expect("door opens", d.angle > 80, $"angle {d.angle:0}")` — one requirement per row; the result starts
  with `Checks: 5/6 pass` and the rows, failed first. `Hot.Place(player, pos, lookAt: point)` — teleport a player or body for a test
  (CharacterController and Rigidbody velocity handled); everything placed goes back when the check ends, even if it throws
  (`Hot.KeepPlaces()` leaves it). If a result says a body "fell to y …: below every floor", your test put it inside or behind
  geometry — fix the test, not the code. `Hot.Keep(x)` says what will be written after Play; the first result after Play starts
  with `after Play: kept …` (or what failed); `yield return Hot.Film("name", 2);` — frames of
  play as one image (only when the motion can't be read as numbers). Waits: `yield return 0.3f;` (game time), `yield return Hot.Until(() => cond, 3);`
  (`Hot.Ok` — whether it came true), `yield return Hot.Step(5);` (exactly 5 frames; the game keeps running). Settle 0.2–0.3 s, measure
  over ~0.5 s; wait for an outcome with `Hot.Until`, not a guessed number of frames. Private fields and new members are accessible.
  `a ?? b` on Unity objects doesn't see destroyed/missing ones — use `a ? a : b`. A test walk goes where the facts' "free room"
  allows; a check that moved the player or objects for a test puts them back (the result lists what it left moved). In a check that waits, `Hot.Shot` holds it until the picture is written, so it shows that moment. A result lists the
  console's errors/warnings since the previous check (fix those your code causes) and releases keys a check left held. If the result
  says the game is frozen (no frames ran), repeat the check.
- **The game's UI**: `Hot.UI()` lists the buttons/toggles shown now with their text and screen points; `Hot.ClickUI("Play")` clicks one
  by its text or name (runs what the click does). **Project tests**: if the project has them, `unity test . --affected` runs the
  tests your change can reach (`--mode EditMode|PlayMode`).
- **Input like a player** (Input System): `yield return Hot.Press("LeftShift");`, `Hot.Hold("W"); yield return 1f; Hot.Release("W");`,
  `Hot.Mouse(200, 0)` (turn the view), `yield return Hot.Click();` (`Hot.Click(1)` — right button); `Hot.LockCursor();` if the game needs a locked cursor. Then look at what the game did.
- **A new mechanic right in Play** is the intended workflow: new class/component in a `.cs` → `Hot.Find("Player").AddComponent<Dash>()` in
  `flexlab run` → check → `Hot.Keep(d);` to keep it after Play (`Hot.Keep(component, "Assets/…/Player.prefab")` for an object the game spawns).
- A class made in Play works in the scene right away, but can't go into a prefab or asset file until Unity compiles it after Play: build
  the object in the scene and `Hot.Keep(go, "Assets/…/X.prefab")` — after Play FlexLab saves it as that prefab (new, or into the existing one).
- New fields in Play aren't serialized: set defaults in code (`float spread = 0.5f;`). Balance usually lives in data (`.asset`, `.json`) —
  FlexLab reloads changed data in the game right away; change it through `flexlab run`, not as text.
- Exactly what can change in Play and what needs RESTART, network code (FishNet SyncVar/RPC/new network objects), working without the
  Unity CLI (files `run.cs` / `hot-status.txt`), Blender/ffmpeg: `AGENT-MORE.md`.

## Saving to git
- When asked ("commit", "save"): `unity command flexlab commit --project-path . --message '<short message>'` — a local commit (in a room only
  the host can). **Never `git push`.** No `Co-Authored-By` / Claude / AI lines in commit messages.
