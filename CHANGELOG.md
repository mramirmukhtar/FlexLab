# What's new in FlexLab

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
