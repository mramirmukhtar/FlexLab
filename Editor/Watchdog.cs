using System;
using System.Diagnostics;
using System.IO;
using UnityEditor;

namespace FlexLab.Live
{
    /// Unity can hang for good while it reloads scripts (a thread that won't stop): the editor stays open, does nothing and
    /// answers nothing. A small script outside Unity watches for that and opens the project again, so work goes on by itself:
    /// - before a script reload FlexLab marks "reloading"; after it, the mark goes;
    /// - the mark staying 3 min while Unity uses almost no processor for 1.5 min = hung (a long reload or import keeps it busy);
    /// - then it asks (a dialog: Wait / Restart); with nobody at the computer for a minute it goes on:
    /// - then it closes that Unity, puts Unity's scene backups aside in Library/FlexLabLive/scene-backups (no recovery question
    ///   on the next start; nothing is lost) and opens the project again. The chats go on there (LiveAgent keeps its runs on disk).
    /// macOS for now.
    [InitializeOnLoad]
    static class Watchdog
    {
        static string Dir => Path.GetFullPath(Path.Combine("Library", "FlexLabLive"));
        static string Mark => Path.Combine(Dir, "reloading");

        static Watchdog()
        {
            if (UnityEngine.Application.isBatchMode || UnityEngine.Application.platform != UnityEngine.RuntimePlatform.OSXEditor) return;
            try { File.Delete(Mark); } catch { }   // this reload is done
            AssemblyReloadEvents.beforeAssemblyReload += () => { try { Directory.CreateDirectory(Dir); File.WriteAllText(Mark, DateTime.Now.ToString("s")); } catch { } };
            EditorApplication.quitting += () => { try { File.Delete(Mark); } catch { } };
            EditorApplication.delayCall += Start;
        }

        static void Start()
        {
            try
            {
                Directory.CreateDirectory(Dir);
                var pidFile = Path.Combine(Dir, "watchdog.pid");
                if (File.Exists(pidFile) && int.TryParse(File.ReadAllText(pidFile).Trim(), out var old))
                    try { using var p = Process.GetProcessById(old); if (!p.HasExited && p.ProcessName.Contains("bash")) return; } catch { }
                var script = Path.Combine(Dir, "watchdog.sh");
                File.WriteAllText(script, Script.Replace("\r", ""));
                var app = EditorApplication.applicationPath;   // …/Unity.app
                var proj = Path.GetFullPath(".");
                var psi = new ProcessStartInfo("/bin/bash", $"\"{script}\" {Process.GetCurrentProcess().Id} \"{proj}\" \"{app}\"")
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = false, RedirectStandardError = false };
                Process.Start(psi);
            }
            catch (Exception e) { FlexLog.LogWarning("[live] FlexLab watchdog didn't start: " + e.Message); }
        }

        const string Script = @"#!/bin/bash
# FlexLab watchdog: opens the project again when this Unity hangs in a script reload (see Watchdog.cs)
PID=$1; PROJ=$2; APP=$3; D=""$PROJ/Library/FlexLabLive""; MARK=""$D/reloading""; LOG=""$D/watchdog.log""
echo $$ > ""$D/watchdog.pid""
idle=0
while kill -0 $PID 2>/dev/null; do
  sleep 10
  if [ ! -f ""$MARK"" ]; then idle=0; continue; fi
  age=$(( $(date +%s) - $(stat -f %m ""$MARK"") ))
  [ $age -lt 180 ] && continue
  cpu=$(ps -o %cpu= -p $PID | tr -d ' '); cpu=${cpu%.*}
  if [ ""${cpu:-0}"" -lt 5 ]; then idle=$((idle+1)); else idle=0; fi
  [ $idle -lt 9 ] && continue
  # someone at the computer decides (a dialog in Unity can look like a hang); nobody there for a minute: restart
  ans=$(osascript -e 'display dialog ""Unity looks stuck in a script reload for '$((age/60))' min. Restart it? (Your scenes are kept.)"" with title ""FlexLab"" buttons {""Wait"", ""Restart""} default button ""Restart"" giving up after 60' 2>/dev/null)
  case ""$ans"" in *Wait*) idle=0; touch ""$MARK""; echo ""$(date '+%F %T') the person chose to wait"" >> ""$LOG""; continue;; esac
  [ -f ""$MARK"" ] || { idle=0; continue; }   # the reload finished meanwhile
  # FlexLab's tools front restarts this frozen Unity itself (McpRelay~: Reopen), or it already ended: never a second Unity
  [ -f ""$D/restarting"" ] && exit 0
  kill -0 $PID 2>/dev/null || exit 0
  echo ""$(date '+%F %T') Unity $PID hung in a script reload for ${age} s (processor ${cpu}%): opening the project again"" >> ""$LOG""
  kill -9 $PID; sleep 2
  if [ -d ""$PROJ/Temp/__Backupscenes"" ]; then mkdir -p ""$D/scene-backups""; mv ""$PROJ/Temp/__Backupscenes"" ""$D/scene-backups/$(date +%Y%m%d-%H%M%S)""; fi
  rm -f ""$PROJ/Temp/UnityLockfile"" ""$MARK""
  open -na ""$APP"" --args -projectPath ""$PROJ""
  exit 0
done
rm -f ""$D/watchdog.pid""
";
    }
}
