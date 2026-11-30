# What's new in FlexLab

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
