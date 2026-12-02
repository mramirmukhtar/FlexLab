# Install FlexLab into a Unity project (instructions for an AI agent)

The person says something like "install FlexLab from https://github.com/mramirmukhtar/FlexLab into this project and connect yourself to it".
First tell the person: **"Click on the Unity window and keep it in front while I install — in the background Unity imports and compiles very slowly."**
Do these steps in the open Unity project, then tell the person in 3–4 short lines what to click. Don't commit or push anything
unless the person asks.

1. **Unity** 6000.3 or newer, and **git** (`git --version`; Unity downloads the package with it — the person has it already;
   if it really is missing, tell them, don't install it yourself). The repository is public: no GitHub login needed.
   Claude Code is not installed from here: it is you, the one the person already uses (VS Code, Cursor, Antigravity, the Claude app, a terminal…).
2. **Connect yourself to FlexLab AI** (it runs the person's own Claude Code inside Unity): find the full path of the Claude Code
   program you are running in right now — the environment variable `CLAUDE_CODE_EXECPATH` if set; otherwise the executable of your own
   running process (walk up your parent processes to the one named `claude` / `claude.exe`: `ps -o pid=,ppid=,comm=` on macOS,
   `Get-CimInstance Win32_Process` … `ExecutablePath` on Windows); last, `which claude` / `where claude`. Check it with `--version`
   (must print "(Claude Code)"), then write `{"path": "<that full path>"}` into `~/.flexlab/claude-code.json`
   (Windows: `%USERPROFILE%\.flexlab\claude-code.json`; create the folder; valid JSON). FlexLab picks it up by itself.
3. **Add the package** to `Packages/manifest.json` → `dependencies`:
   `"com.flexlab.live": "https://github.com/mramirmukhtar/FlexLab.git"`
   and, if it isn't there, `"com.unity.pipeline": "1.0.0"` (the Unity CLI commands FlexLab AI uses to change the open scene).
   Tell the person: don't commit `Packages/manifest.json` / `packages-lock.json` unless everyone on the team has FlexLab.
4. **Unity CLI** (`unity --version`; also looks in `~/.unity/bin`). Missing → install it:
   macOS `curl -fsSL https://unity.com/install.sh | bash`, Windows PowerShell `irm https://unity.com/install.ps1 | iex`.
5. **Rules and tools for the person's own Claude Code**: FlexLab AI passes the rules by itself. For the person's Claude Code in
   a terminal, VS Code or the Claude app: FlexLab → Setup → *Optional* → **Connect** (after step 6). It registers FlexLab's tools
   (`claude mcp add --transport http --scope local flexlab http://127.0.0.1:<port>/mcp/<token>`, a stable address per project) and
   writes `AGENT.md` (from `## Objects in the scene` on) into **`CLAUDE.local.md`**, kept out of git via `.git/info/exclude`.
   Never into `CLAUDE.md` / `AGENTS.md` or a committed `.mcp.json`: the address carries a secret token.
6. **Let Unity import it**: if Unity is open — ask the person to switch to the Unity window once (Package Manager fetches the
   new packages), then `unity recompile --project-path .`, otherwise ask the person to open the project.
   Check there are no compile errors (`unity command console get --project-path .`).
7. **Self-check** (outside Play): `unity command script eval --project-path . --code 'FlexLab.Live.SelfCheck.Run(); return "started";'`, then
   read `Library/FlexLabLive/selfcheck.txt` (about 15 s) — it must say `RESULT: everything works`.
7. Tell the person:
   - **FlexLab → FlexLab** opens the FlexLab window: if something is missing on this computer it shows a short checklist with a
     button per item (also in **FlexLab → Setup**). Then "Check that everything works", then **FlexLab AI** — the agent window
     next to the Inspector (the Claude Code they already have, signed in to their own Claude subscription).
   - The same window: status, "Save to git" (or the commit button at the top of FlexLab AI), the team room (one person opens a room, the others join by its address and key),
     voice chat in the room, settings.
   - On by default (both can be turned off in FlexLab → Settings): FlexLab AI has full access (any program and command on
     this computer, like Claude Code with permissions skipped), and Console errors go to the FlexLab team as GitHub issues.
   - In Play: save a `.cs` file and it works in the game half a second later — no recompiling.

Updating later: the FlexLab window → **Update FlexLab** (it appears when there is a new version, with what changed) — one click. Size: about 1 MB of code, no native libraries (it uses the compiler inside Unity).
