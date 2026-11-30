# Rules for an AI agent (Claude Code, Codex) in a project with FlexLab

Copy from `## Objects in the scene` to the end into the project's `CLAUDE.local.md` (personal, kept out of git via `.git/info/exclude`) —
not the team's `CLAUDE.md` / `AGENTS.md`, unless everyone on the team uses FlexLab.

## Objects in the scene, prefabs, materials — change them in the open editor
- Unity is open with this project. To move/rotate/scale/recolor an object, add or tune a component, make a material, change a
  prefab — run C# in the editor (in Play — in the game) with **one** command, don't explore the project first:
  `unity command flexlab run --project-path . --code '<C# lines>'` — code with `'` or many lines: write it to
  `Library/FlexLabLive/agent-run.txt` and pass `--file Library/FlexLabLive/agent-run.txt` (without the CLI: write `Library/FlexLabLive/run.cs`,
  the result comes in `run-result.txt`). Works in Edit mode and in Play (the JSON answer has `playing`). `UnityEditor` /
  `UnityEditor.SceneManagement` are already in scope (Undo, AssetDatabase, EditorSceneManager, PrefabUtility); `return x;` shows a value.
- Find: `var go = Hot.Obj(id); if (!go) go = Hot.Find("Level/Targets/Barrel[1]");` — the id/path of an attached object come with it;
  `Hot.Find` takes a path in Hierarchy (`[n]` = the n-th of same-named neighbours) or a name, inactive objects too.
- Edit mode: `Undo.RecordObject(t, "FlexLab AI")` before each change (Transform, Renderer…) — Ctrl+Z works.
- Material: `r.sharedMaterial` (never `r.material`); a new one: `var m = new Material(r.sharedMaterial) { color = Color.black };`
  `AssetDatabase.CreateAsset(m, AssetDatabase.GenerateUniqueAssetPath("<folder of the old material>/Name.mat")); r.sharedMaterial = m;`.
- Edit mode: save the scene only if it had no unsaved edits before: `bool was = go.scene.isDirty;` … `if (!was && go.scene.path != "") EditorSceneManager.SaveScene(go.scene);`.
- Play: after the change `Hot.Keep(go)` — its values (position, rotation, scale, material, component fields) go back onto the scene
  object after Play, even if the game moves it (physics). Objects/components created in Play: `Hot.Keep` too.
- Vague details: pick an obvious default (rotate = around world Y, "a bit" = 0.5 m) and say it in the answer. Ask only when the choice changes the result (which object, how a mechanic behaves).
- Check in the same call: `return $"{t.position} {t.eulerAngles} {t.localScale}";`.
- **Never** edit `.unity` / `.prefab` / `.mat` / `.asset` files as text and don't read scene files: the scene is open in Unity,
  a text edit fights with it (and loses the person's unsaved work). FlexLab AI blocks this anyway.
- FlexLab AI with full access off: one shell command per call (no pipes, `&&`, `&`); read files with Read, search with Grep/Glob.

## Working with a team (FlexLab room) and mechanic notes
- An object a teammate holds (selected, or their FlexLab AI is changing it) can't be changed — your edit is undone. Check first:
  `Hot.HeldBy(go)` → their name or null. If held, tell the person who holds it instead of changing it.
- Every mechanic (a gameplay script/component) has a short note next to it: `Assets/…/Dash.cs` → `Assets/…/Dash.md`, written for an
  AI agent (5–15 lines): what it does, how to attach/use it, its settings, how to check it in the game (`flexlab run` lines), gotchas.
  Before changing a mechanic, read its `.md`; after creating or changing one, create/update the `.md` in the same step.

## Other programs (Blender, Maya, audio…) and saving to git
- Models, animations, sounds: use the programs on this computer through their command line, no window needed — e.g. Blender:
  `/Applications/Blender.app/Contents/MacOS/Blender -b --python make.py` (Windows: `"C:\Program Files\Blender Foundation\Blender <ver>\blender.exe" -b --python make.py`; the script builds the model and exports `.fbx`/`.glb` into
  `Assets/…`), Maya: `mayapy`, sound: `ffmpeg`/`sox`; or through the person's MCP servers if they have them. Then `flexlab run`:
  `AssetDatabase.ImportAsset(path)`, `PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(path))`, place it, `return` where it is.
- Save to git when asked ("commit", "save"): `unity command flexlab commit --project-path . --message '<short message>'` — a local commit;
  works in Play (what was done in the game is committed once more after Play); in a FlexLab room only the host can. **Never `git push`.** No `Co-Authored-By` / Claude / AI lines in commit messages.

## Code in Play without recompiling
- **If the project has the Unity CLI (`com.unity.pipeline`)** — use these commands instead of the files below; they return the outcome right away
  (always with `--project-path <project folder>`):
  - `unity command flexlab wait` — after saving a `.cs`: wait until it is applied and get the outcome (`kind`: OK/ERROR/RESTART/ROLLBACK, `text`);
  - `unity command flexlab run --code '…'` (or `--file path`) — run C# lines in the game, like `run.cs`, and get the result;
    `--everywhere` — the same for everyone in the FlexLab room (host and guests, answers by name): "did the door open for the guest too?"
    (without the CLI — the file `Library/FlexLabLive/run-all.cs` → `run-all-result.txt`);
  - `unity command flexlab status`, `flexlab undo` (undo the last edit), `flexlab restart` (then `flexlab wait`; the restart
    reloads scripts, and `wait` may break off with an error — repeat it, up to 3 times; the person first sees a 12 s countdown with
    "Not now" — if `wait` says the restart was postponed, don't restart again: tell them it needs a restart when they're ready),
    `flexlab shot --name name` (Game view screenshot with UI → path to the .png).
- If Unity is in Play — just save the `.cs`. FlexLab compiles the changed files in memory and swaps the code in the
  running game (and for teammates in the room) within ~0.5 s. Unity in Play does not recompile by itself.
- Without the CLI: after each save, wait 2 seconds and read `Library/FlexLabLive/hot-status.txt`. The first line:
  - `OK …` — everything applied, the game already runs the new code;
  - `ERROR …` — did not compile; below are the errors `Assets/File.cs(line,column): error CSxxxx: …`. The game runs the old code —
    fix it and save again until you get `OK`;
  - `RESTART …` — everything applied except the `RESTART: …` lines (they can't be swapped in a running game; they say "after restarting Play").
    To apply them too, create an empty file `Library/FlexLabLive/restart-play`: FlexLab leaves Play, Unity compiles the code, Play starts
    again. After ~5–15 s read `hot-status.txt` again;
  - `RESTARTING …` — a restart is in progress, wait (the game state — positions, health, ammo — comes back after the restart).
  - `ROLLBACK …` — the edit immediately flooded the game with errors, and FlexLab restored the previous version by itself (the file too); the reason is
    in the `ROLLBACK:` line. Fix it and save again.
  - `SHARE: …` lines — what was not sent to teammates: code goes to the room only when it compiles and doesn't throw errors.
    `SHARE: <file>: NOT sent to teammates while it doesn't compile` — fix the error. `SHARE: waiting to be sent to teammates (N): after a passed
    check in the game (run.cs) or the button` — the "Send my code to the team only by button" setting is on: the code goes after your passed
    `run.cs` check or when the user presses the button.
  - `VERSION: <name> has a different <file>` lines — a teammate has a different version of this file (the edit hasn't reached them yet, or they have their own):
    network calls between you may not match — wait (or ask them to save) before testing networking.
  - `GAME_ERROR (Nx): … — Assets/File.cs:line` lines — after the edit the game fails at this spot: fix it. If it reads
    `GAME_ERROR (Nx, also before the edit)`, the error is not yours.
- **Check the mechanic in the game yourself.** Write C# lines to `Library/FlexLabLive/run.cs` — FlexLab runs
  them in the game (within ~1 s) and writes the outcome to `Library/FlexLabLive/run-result.txt` (`OK`/`ERROR`, lines `say:`, `log:`, `return:`).
  Private fields and new class members are accessible. Helper: `Hot.Find<T>()`, `Hot.Find("Parent/Name")`, `Hot.Obj(id)`, `Hot.PathOf(go)` (its path for Find), `Hot.All<T>()`, `Hot.Say(x)`,
  `Hot.Shot("name")` (Game view screenshot with UI, as the player sees it → path to the .png, open it; `ui: false` — camera only),
  `yield return 0.5f;` — wait seconds, `yield return Hot.Until(() => condition, 3);` — wait until the condition becomes true
  (at most 3 s; whether it did — `Hot.Ok`; if not, the result has a line `until: … — NOT reached in …`), `yield return Hot.Step(5);` — pause and run exactly 5 game frames
  (`Hot.Resume()` — continue), `Hot.Frame` — the frame number. Example:
  `var gun = Hot.Find<GunTool>(); Hot.Say(gun.Ammo); gun.Fire(); yield return Hot.Until(() => gun.Ammo < 30, 1); Hot.Say(gun.Ammo);`
  The first line of the outcome contains `game frames: N`. If it says " — WARNING: the game is frozen (no frames ran), result is unreliable",
  the game did not run (repeat the check).
  The game runs even without focus on the Unity window (for the duration of Play FlexLab turns on Run In Background and ticks the editor itself).
- **A new mechanic from scratch right in Play** — that's the intended workflow: a new class/component in a `.cs` → immediately in the game; attach it to an object and
  check it in `run.cs` (`flexlab run`): `var d = Hot.Find("Player").AddComponent<Dash>(); d.Do(); …`.
  **To keep what was made in Play after Play** (a component on an object, a new object with components and values) — in the same
  check call `Hot.Keep(d);` (or `Hot.Keep(go)` for a whole created object, with its children). After leaving Play, FlexLab compiles the
  code, adds this to the scene and saves it (if the scene has no other unsaved edits). For an object the game creates from a prefab
  (e.g. a networked player): `Hot.Keep(component, "Assets/…/Player.prefab")` — the component with its values goes into the prefab.
  Do not edit `.unity`/`.prefab` as text during Play — use `Hot.Keep` for that. Things done by hand in Play (Hierarchy, Inspector) stay automatically.
- **Input like a player** (Input System): `yield return Hot.Press("LeftShift");` — press and release; `Hot.Hold("W"); yield return 1f;
  Hot.Release("W");` — hold; `Hot.Mouse(200, 0)` — turn with the mouse; `yield return Hot.Click();` — fire. Works without focus and in
  batchmode. If the game accepts input only with a locked cursor (in batchmode and without focus it isn't locked) —
  call `Hot.LockCursor();` at the start of the check: to the game code the cursor is locked (Esc in the game "releases" it, as for a player);
  after Play everything is as before. The run.cs check runs in an editor frame — it does not "see" the pressed key itself: look at what
  the game did (position, health, whether the door is open).
- A new `SyncVar<T>` and new RPCs in an **existing** network component work right away (the server sets `Value`, everyone sees it, including late
  joiners; `OnChange` — as usual). A **brand-new** network class (`: NetworkBehaviour`) works in the game right away as a regular
  component and over the network: its `[ServerRpc]/[ObserversRpc]/[TargetRpc]` and `SyncVar<T>` go through FlexLab right away. A new network object
  in Play — not `ServerManager.Spawn` of your own object (FishNet: "invalid prefabId"), but like this:
  `var go = new GameObject("NetDoor"); go.SetActive(false); go.AddComponent<FishNet.Object.NetworkObject>(); go.AddComponent<NetDoor>();`
  `Hot.NetPrefab(go); yield return Hot.NetReady("NetDoor"); var d = Hot.NetSpawn("NetDoor", new Vector3(0, 0, 5));` — the template
  is registered for everyone in the room, everyone sees the instance. To have the object in the scene after Play too — create it there as well and `Hot.Keep` it.
- New generic classes (`Pool<T>`) — right away; editing an already existing generic class — `RESTART`.
- `Hot.Shot` does not capture in Unity without graphics (`-nographics`) — it returns the reason; check with numbers instead.
- Safety nets: a loop in new code that spins longer than 5 s in one frame is stopped with an exception ("infinite loop?"), recursion deeper than
  3000 — too; this shows up as `GAME_ERROR`. Unity does not hang.
- A bad edit: an empty file `Library/FlexLabLive/undo` — undo the last code edit (the files return to how they were; if there is nothing, `nothing to undo`).
- Data can be edited in Play too: `.asset` (ScriptableObject settings), `.prefab`, materials, `.json` etc. changed on disk (by a
  person or a tool; an agent changes them through `flexlab run`, see above) are reloaded in the game by FlexLab right away (`hot-status.txt`: `OK ✓ data reloaded in the game …`). Balance (damage, speed, multipliers) usually
  lives in data — edit it there, not the default values in code.
- If Unity is not in Play — Unity compiles as usual; the compile outcome (`OK Unity compiled the code` or `ERROR` with the list of errors) is
  in the same `hot-status.txt`.
- Applied immediately: method and property bodies; new and removed fields, changing a field's type (the value starts over — from the
  initializer in code); new methods, properties, classes and components (`AddComponent<New>()`); new Unity messages
  (`Update`, `Awake`, `Start`, `OnEnable`, `OnDestroy`, `OnTrigger…`, `OnCollision…`, `OnMouse…` etc.) — including on already created objects
  (new `Awake`/`Start` are called on them once, right away); a new `override` (of both empty and non-empty base methods; FishNet
  `OnStartClient`/`OnStartServer`… on already spawned objects — once); a new `virtual`; **a new interface** on an existing class
  (`is`, `as`, casts, `GetComponent<I>()` — work; files that mention the interface are recompiled automatically); nested,
  partial and internal classes; FishNet: logic of `[ServerRpc]`/`[ObserversRpc]`/`[TargetRpc]`, `[Server]`/`[Client]` and **new RPCs** (over the network right away).
- Via `RESTART` (FlexLab restarts Play in ~5 s on the `restart-play` file): changing the base class; editing already existing
  generic classes (`Pool<T>`); new fields in a `struct`; `[Replicate]`/`[Reconcile]`; Unity/FishNet/.NET interfaces (`IPointerClickHandler`…) on an
  existing class.
- New fields in Play are not serialized: set the default value in code (`float spread = 0.5f;`).
  In the Inspector they appear in the "New in Play" block. Coroutines already running finish with the old code.
