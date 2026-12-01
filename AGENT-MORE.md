# FlexLab — details for an AI agent (read only the part you need)

## What can change in Play right away, and what needs RESTART
- Right away: method and property bodies; new and removed fields, a field's type changed (the value starts over from the initializer);
  new methods, properties, classes and components (`AddComponent<New>()`); new Unity messages (`Update`, `Awake`, `Start`, `OnEnable`,
  `OnDestroy`, `OnTrigger…`, `OnCollision…`, `OnMouse…`) — also on already created objects (new `Awake`/`Start` run on them once);
  a new `override` / `virtual`; **a new interface** on an existing class (`is`, `as`, `GetComponent<I>()` work); nested, partial,
  internal classes; new generic classes (`Pool<T>`); FishNet RPC logic, `[Server]`/`[Client]`, **new RPCs**.
- Via `RESTART` (`flexlab restart`, Play restarts in ~5–15 s and the game state comes back): changing the base class; editing an existing
  generic class; new fields in a `struct`; `[Replicate]`/`[Reconcile]`; Unity/FishNet/.NET interfaces (`IPointerClickHandler`…) on an existing class.
- Coroutines already running finish with the old code. New fields show in the Inspector in the "New in Play" block.
- Safety nets: a loop that spins > 5 s in one frame or recursion deeper than 3000 is stopped with an exception (`GAME_ERROR`); Unity doesn't hang.
- `Hot.Shot` / `Hot.Film` don't capture in Unity without graphics (`-nographics`) — they return the reason; check with numbers instead.

## Network code (FishNet) in Play
- A new `SyncVar<T>` and new RPCs in an **existing** network component work right away. A **brand-new** `NetworkBehaviour` works right away
  as a component and over the network.
- A new network object in Play — not `ServerManager.Spawn` of your own object (FishNet: "invalid prefabId"), but:
  `var go = new GameObject("NetDoor"); go.SetActive(false); go.AddComponent<FishNet.Object.NetworkObject>(); go.AddComponent<NetDoor>();`
  `Hot.NetPrefab(go); yield return Hot.NetReady("NetDoor"); var d = Hot.NetSpawn("NetDoor", new Vector3(0, 0, 5));` — everyone sees it.
  To have it in the scene after Play too — create it there as well and `Hot.Keep` it.
- `flexlab run --everywhere` — the same check on everyone in the room, answers by name ("did the door open for the guest too?").
- `VERSION: <name> has a different <file>` in the status — a teammate doesn't have your edit yet: wait before testing networking.

## Without the Unity CLI (`com.unity.pipeline` missing): files
- Run C#: write `Library/FlexLabLive/run.cs` → result in `Library/FlexLabLive/run-result.txt` (`OK`/`ERROR`, lines `say:`, `log:`, `return:`;
  the first line has `game frames: N`). On everyone in the room: `run-all.cs` → `run-all-result.txt`.
- After saving a `.cs`, wait 2 s and read the first line of `Library/FlexLabLive/hot-status.txt`:
  `OK …` applied · `ERROR …` didn't compile (errors below, the game runs the old code) · `RESTART …` the `RESTART:` lines need a Play
  restart — create an empty `Library/FlexLabLive/restart-play`, read the status again in ~5–15 s · `RESTARTING …` wait ·
  `ROLLBACK …` the edit flooded the game with errors and was undone (reason in the `ROLLBACK:` line).
- Other status lines: `SHARE: …` — what wasn't sent to teammates (code goes to the room only when it compiles and doesn't throw);
  `GAME_ERROR (Nx): … — Assets/File.cs:line` — the game fails there after the edit (`also before the edit` — not yours).
- Undo the last code edit: an empty file `Library/FlexLabLive/undo`.

## Other programs (Blender, Maya, audio…)
- Use them through their command line, no window: Blender `/Applications/Blender.app/Contents/MacOS/Blender -b --python make.py`
  (Windows: `"C:\Program Files\Blender Foundation\Blender <ver>\blender.exe" -b --python make.py`) exporting `.fbx`/`.glb` into `Assets/…`;
  Maya `mayapy`; sound `ffmpeg`/`sox`; or the person's MCP servers. Then in `flexlab run`: `AssetDatabase.ImportAsset(path)`,
  `PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(path))`, place it, `return` where it is.
