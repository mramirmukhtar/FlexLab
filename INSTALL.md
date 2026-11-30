# Install FlexLab into a Unity project (instructions for an AI agent)

The person says something like "install FlexLab from https://github.com/mramirmukhtar/FlexLab into this project".
First tell the person: **"Click on the Unity window and keep it in front while I install — in the background Unity imports and compiles very slowly."**
Do these steps in the open Unity project, then tell the person in 3–4 short lines what to click. Don't commit or push anything
unless the person asks.

1. **Unity** 6000.3 or newer. The repository is private: check access with `git ls-remote https://github.com/mramirmukhtar/FlexLab.git`.
   No access → tell the person to ask the owner for access to the repository on GitHub, and stop.
   Access but "authentication failed" → GitHub CLI (`brew install gh` / `winget install GitHub.cli`), `gh auth login`, then
   `gh auth setup-git` (Unity fetches packages with this git login).
2. **Add the package** to `Packages/manifest.json` → `dependencies`:
   `"com.flexlab.live": "https://github.com/mramirmukhtar/FlexLab.git"`
   and, if it isn't there, `"com.unity.pipeline": "1.0.0"` (the Unity CLI commands FlexLab AI uses to change the open scene).
   Tell the person: don't commit `Packages/manifest.json` / `packages-lock.json` unless everyone on the team has FlexLab — the
   repository is private, and Unity fails to load the project for anyone without access.
3. **Unity CLI** (`unity --version`; also looks in `~/.unity/bin`). Missing → install it:
   macOS `curl -fsSL https://unity.com/install.sh | bash`, Windows PowerShell `irm https://unity.com/install.ps1 | iex`.
4. **Rules for agents**: FlexLab AI passes them by itself. For the person's own Claude Code in a terminal, copy `AGENT.md` of the
   package (from the line `## Objects in the scene` to the end) into **`CLAUDE.local.md`** in the project root — a personal file
   Claude Code reads too. Never into `CLAUDE.md` / `AGENTS.md`: those belong to the whole team, and teammates without FlexLab
   don't need these rules. Keep it out of git for this person only: add the line `CLAUDE.local.md` to `.git/info/exclude`.
5. **Let Unity import it**: if Unity is open — ask the person to switch to the Unity window once (Package Manager fetches the
   new packages), then `unity recompile --project-path .`, otherwise ask the person to open the project.
   Check there are no compile errors (`unity command console get --project-path .`).
6. **Self-check** (outside Play): `unity command script eval --project-path . --code 'FlexLab.Live.SelfCheck.Run(); return "started";'`, then
   read `Library/FlexLabLive/selfcheck.txt` (about 15 s) — it must say `RESULT: everything works`.
7. Tell the person:
   - **FlexLab → FlexLab** (the only menu item) opens the FlexLab window: "Check that everything works" first, then **FlexLab AI** — the agent window next to the Inspector (their own Claude subscription; Claude Code must be
     installed and signed in — `claude` once in a terminal; on macOS the Claude app is enough, on Windows install Claude Code).
   - The same window: status, "Save to git" (or the commit button at the top of FlexLab AI), the team room (one person opens a room, the others join by its address and key),
     voice chat in the room, settings.
   - On by default (both can be turned off in FlexLab → Settings): FlexLab AI has full access (any program and command on
     this computer, like Claude Code with permissions skipped), and Console errors go to the FlexLab team as GitHub issues.
   - In Play: save a `.cs` file and it works in the game half a second later — no recompiling.

Updating later: the FlexLab window → **Update FlexLab** (it appears when there is a new version, with what changed) — one click. Size: about 1 MB of code, no native libraries (it uses the compiler inside Unity).
