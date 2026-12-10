using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace FlexLab.Live
{
    /// A shared project, live: save a file in Assets (script, prefab, including from Prefab Mode, material, particles,
    /// ScriptableObject, shader, texture…) and everyone in the room has it at once, no commit or pull. Together with .meta (same GUID).
    /// Deletes and moves too. Scenes (.unity) go through live editing (SceneSync), not here.
    /// Someone else's version over your own edit not yet sent to the room: your copy goes to Library/FlexLabLive/Backups.
    public class AssetSync : AssetPostprocessor
    {
        const long MaxFile = 2048L * 1024 * 1024;   // big models/animations: in 1 MB chunks
        const int Big = 4 * 1024 * 1024, Part = 1024 * 1024;
        const int MaxBatch = 150; // more files at once means git pull/checkout, which is the same for everyone anyway
        static readonly Dictionary<string, string> echo = new();    // path → hash we wrote ourselves (our own: don't send)
        static readonly Dictionary<string, string> synced = new();  // path → last shared hash
        public static int Sent, Received;

        static bool Eligible(string path) =>
            path.StartsWith("Assets/") && !path.EndsWith(".unity") && !path.StartsWith("Assets/FlexLabRoom") && File.Exists(path)
            && new FileInfo(path).Length <= MaxFile;

        static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] movedTo, string[] movedFrom)
        {
            // Room is open but there is no connection right now (dropped, host crashed): queue it anyway, it goes out when the connection is back.
            if (LiveSession.Net == null) return;
            var files = imported.Where(Eligible).ToList();
            if (files.Count + deleted.Length + movedTo.Length > MaxBatch)
            {
                LiveSession.Note($"{files.Count + deleted.Length} files at once (git pull/checkout?): not sending. On the same commit they are the same for everyone anyway");
                return;
            }
            foreach (var path in files)
            {
                var hash = HashFile(path);   // streamed: a big model or video isn't read into memory whole
                if (echo.TryGetValue(path, out var e) && e == hash) { echo.Remove(path); continue; }
                if (synced.TryGetValue(path, out var s) && s == hash) continue;
                // Code goes to teammates only when it compiles (and, in "local first" mode, after a check or the button).
                if (path.EndsWith(".cs")) { CodeGate.Hold(path); continue; }
                SendNow(path);
            }
            for (int i = 0; i < movedTo.Length; i++)
            {
                if (echo.Remove("move:" + movedTo[i])) continue;
                LiveSession.Net.Send(new JObject { ["op"] = "file.move", ["from"] = movedFrom[i], ["to"] = movedTo[i] });
                Sent++;
            }
            foreach (var path in deleted)
            {
                if (echo.Remove("del:" + path) || !path.StartsWith("Assets/") || path.EndsWith(".unity")) continue;
                LiveSession.Net.Send(new JObject { ["op"] = "file.delete", ["path"] = path });
                RoomHistory.Mine("deleted " + Path.GetFileName(path), "file:" + path);
                Sent++;
            }
        }

        /// A history line for a file I send: scripts, prefabs, materials, data (not every texture tweak is news, but they count too).
        static void History(string path)
        {
            var name = Path.GetFileName(path);
            // a teammate changed this file in the last 10 min: mine replaces theirs (their version goes to their Backups) — say so
            var other = RoomHistory.Lines.FindLast(l => l.key == "file:" + path && l.who != LiveSession.Name && (DateTime.Now - l.at).TotalMinutes < 10);
            if (other != null)
            {
                LiveSession.Note($"⚠ {other.who} also edited {name} {(int)(DateTime.Now - other.at).TotalMinutes} min ago — your version replaced theirs (theirs is in their Library/FlexLabLive/Backups). Talk to each other.");
                RoomHistory.Mine($"edited {name} over {other.who}'s edit", "file:" + path + ":over");
            }
            var what = path.EndsWith(".cs") ? "script " : path.EndsWith(".prefab") ? "prefab " : path.EndsWith(".mat") ? "material " : "";
            RoomHistory.Mine((LiveAgent.Busy ? "FlexLab AI edited " : "edited ") + what + name, "file:" + path);
        }

        /// One file to one member (catch-up for a new member); not journaled, not in history.
        internal static bool SendTo(int peer, string path)
        {
            if (LiveSession.Net == null || !File.Exists(path)) return false;
            var bytes = File.ReadAllBytes(path); var meta = path + ".meta";
            LiveSession.Net.SendTo(peer, new JObject { ["op"] = "file", ["path"] = path, ["hash"] = Hash(bytes), ["gz"] = LiveNet.Pack(bytes), ["meta"] = File.Exists(meta) ? File.ReadAllText(meta) : null });
            return true;
        }

        /// Send a file to the room (with .meta). The same content again is skipped.
        internal static bool SendNow(string path)
        {
            if (LiveSession.Net == null) return false; // connection is still coming up (after a script reload): later
            if (!File.Exists(path)) return true;
            if (new FileInfo(path).Length > Big) return SendBig(path);
            var bytes = File.ReadAllBytes(path);
            var hash = Hash(bytes);
            if (synced.TryGetValue(path, out var s) && s == hash) return true;
            synced[path] = hash;
            History(path);
            var meta = path + ".meta";
            LiveSession.Net.Send(new JObject
            {
                ["op"] = "file", ["path"] = path, ["hash"] = hash, ["data"] = Convert.ToBase64String(bytes),
                ["meta"] = File.Exists(meta) ? File.ReadAllText(meta) : null,
            });
            Sent++;
            LiveSession.Note($"→ {path}");
            return true;
        }

        // ── big files: in chunks, a few per frame; the receiver writes straight to disk, checks the hash, then moves it into place ──
        static readonly Queue<(string path, string hash, long size, int parts, int next)> outbox = new();
        static bool SendBig(string path)
        {
            var hash = HashFile(path);
            if (synced.TryGetValue(path, out var s0) && s0 == hash) return true;
            synced[path] = hash; History(path);
            var size = new FileInfo(path).Length; int parts = (int)((size + Part - 1) / Part);
            var meta = path + ".meta";
            LiveSession.Net.Send(new JObject { ["op"] = "file.begin", ["path"] = path, ["hash"] = hash, ["size"] = size, ["parts"] = parts, ["meta"] = File.Exists(meta) ? File.ReadAllText(meta) : null });
            outbox.Enqueue((path, hash, size, parts, 0));
            if (!pumping) { pumping = true; EditorApplication.update += PumpBig; }
            Sent++;
            LiveSession.Note($"→ {path} ({size / (1024 * 1024)} MB, in chunks)");
            return true;
        }
        static bool pumping; static double lastBigTick;
        static void PumpBig()
        {
            if (outbox.Count == 0) { EditorApplication.update -= PumpBig; pumping = false; return; }
            if (LiveSession.Net == null) return;
            // Hidden settings (for tests): how many chunks at a time and how often.
            var gap = EditorPrefs.GetFloat("FlexLab.Live.BigTickSeconds", 0);
            if (gap > 0 && EditorApplication.timeSinceStartup - lastBigTick < gap) return;
            lastBigTick = EditorApplication.timeSinceStartup;
            var (path, hash, size, parts, next) = outbox.Dequeue();
            try
            {
                using var fs = File.OpenRead(path);
                if (fs.Length != size) { if (File.Exists(path)) SendBig(path); return; }  // file changed on the way: start over
                var buf = new byte[Part];
                for (int k = 0, per = EditorPrefs.GetInt("FlexLab.Live.BigPartsPerTick", 8); k < per && next < parts; k++, next++)   // up to 8 MB per frame
                {
                    fs.Position = (long)next * Part;
                    int n = fs.Read(buf, 0, Part);
                    LiveSession.Net.Send(new JObject { ["op"] = "file.part", ["path"] = path, ["hash"] = hash, ["i"] = next, ["data"] = Convert.ToBase64String(buf, 0, n) });
                }
            }
            catch { return; }
            if (next < parts) outbox.Enqueue((path, hash, size, parts, next));
        }

        // by content and path: two same big files at different paths in one batch each get their own
        static string Incoming(string hash, string path) => Path.Combine("Library", "FlexLabLive", "incoming", hash.Replace('/', '_').Replace('+', '-') + "." + Hash(System.Text.Encoding.UTF8.GetBytes(path)).Substring(0, 8).Replace('/', '_').Replace('+', '-') + ".part");

        // Receive state is on disk next to the chunk (.info: which file, .got: which chunks arrived): survives script reloads.
        // Watchdog: a big file receive stalled for more than 5 s (dropped, joined later, chunk lost): ask for what is missing.
        static double lastPartAt, lastAskAt;
        [InitializeOnLoadMethod] static void Watch() => EditorApplication.update += () =>
        {
            var now = EditorApplication.timeSinceStartup;
            if (now - lastAskAt < 5 || now - lastPartAt < 5 || LiveSession.Net == null || !LiveSession.Active) return;
            lastAskAt = now;
            var dir = Path.Combine("Library", "FlexLabLive", "incoming");
            if (Directory.Exists(dir) && Directory.GetFiles(dir, "*.part.info").Length > 0) AskMissing();
        };

        static void OnBig(JObject m)
        {
            lastPartAt = EditorApplication.timeSinceStartup;
            var path = (string)m["path"]; var hash = (string)m["hash"];
            if (!Safe(path)) return;
            var tmp = Incoming(hash, path);
            if ((string)m["op"] == "file.begin")
            {
                if (File.Exists(path) && new FileInfo(path).Length == (long)m["size"] && HashFile(path) == hash) { synced[path] = hash; return; }   // already the same
                Directory.CreateDirectory(Path.GetDirectoryName(tmp));
                using (var fs = new FileStream(tmp, FileMode.OpenOrCreate)) fs.SetLength((long)m["size"]);
                File.WriteAllText(tmp + ".info", new JObject { ["path"] = path, ["hash"] = hash, ["size"] = m["size"], ["parts"] = m["parts"], ["meta"] = m["meta"] }.ToString());
                File.WriteAllText(tmp + ".got", "");
                LiveSession.Note($"← {path} ({(long)m["size"] / (1024 * 1024)} MB) receiving…");
                return;
            }
            if (!File.Exists(tmp + ".info")) return;
            var info = JObject.Parse(File.ReadAllText(tmp + ".info"));
            int i = (int)m["i"]; var data = Convert.FromBase64String((string)m["data"]);
            using (var fs = new FileStream(tmp, FileMode.Open)) { fs.Position = (long)i * Part; fs.Write(data, 0, data.Length); }
            File.AppendAllText(tmp + ".got", i + "\n");
            int parts = (int)info["parts"];
            var got = new HashSet<string>(File.ReadAllLines(tmp + ".got").Where(l => l.Length > 0));
            if (got.Count < parts) return;
            var size = (long)info["size"];
            File.Delete(tmp + ".info"); File.Delete(tmp + ".got");
            if (HashFile(tmp) != hash) { File.Delete(tmp); LiveSession.Note($"⚠ {path}: file arrived broken. Ask the author to save it again"); return; }
            if (File.Exists(path))
            {
                var lh = HashFile(path);
                if ((!synced.TryGetValue(path, out var s) || s != lh) && File.GetLastWriteTimeUtc(path) > LiveSession.Since) Backup(path, File.ReadAllBytes(path));
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            if ((string)info["meta"] is string meta && meta.Length > 0) File.WriteAllText(path + ".meta", meta);
            File.Copy(tmp, path, true); File.Delete(tmp);
            echo[path] = hash; synced[path] = hash;
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
            LiveSession.Note($"← {path} ({size / (1024 * 1024)} MB)");
            Received++;
        }

        /// After a drop: for big files not fully received, ask for the missing chunks (whoever has the same file sends them).
        internal static void AskMissing()
        {
            var dir = Path.Combine("Library", "FlexLabLive", "incoming");
            if (!Directory.Exists(dir) || LiveSession.Net == null) return;
            foreach (var info in Directory.GetFiles(dir, "*.part.info"))
            {
                try
                {
                    var j = JObject.Parse(File.ReadAllText(info)); var tmp = info.Substring(0, info.Length - 5);
                    var got = new HashSet<int>(File.ReadAllLines(tmp + ".got").Where(l => l.Length > 0).Select(int.Parse));
                    var missing = Enumerable.Range(0, (int)j["parts"]).Where(x => !got.Contains(x)).ToArray();
                    var hash = (string)j["hash"] ?? Path.GetFileNameWithoutExtension(tmp).Split('.')[0].Replace('_', '/').Replace('-', '+');
                    if (missing.Length > 0) LiveSession.Net.Send(new JObject { ["op"] = "file.need", ["path"] = j["path"], ["hash"] = hash, ["parts"] = new JArray(missing) });
                }
                catch { }
            }
        }

        static void OnNeed(JObject m)
        {
            var path = (string)m["path"]; var hash = (string)m["hash"];
            if (!Safe(path) || !File.Exists(path) || HashFile(path) != hash) return;
            var size = new FileInfo(path).Length; int parts = (int)((size + Part - 1) / Part);
            foreach (var i in ((JArray)m["parts"]).Select(x => (int)x).Where(x => x < parts)) needed.Enqueue((path, hash, i));
            if (!pumpingNeed) { pumpingNeed = true; EditorApplication.update += PumpNeed; }
        }
        static readonly Queue<(string path, string hash, int i)> needed = new();
        static bool pumpingNeed;
        static void PumpNeed()
        {
            if (needed.Count == 0 || LiveSession.Net == null) { if (needed.Count == 0) { EditorApplication.update -= PumpNeed; pumpingNeed = false; } return; }
            var buf = new byte[Part];
            for (int k = 0; k < 8 && needed.Count > 0; k++)
            {
                var (path, hash, i) = needed.Dequeue();
                try { using var fs = File.OpenRead(path); fs.Position = (long)i * Part; int n = fs.Read(buf, 0, Part);
                    LiveSession.Net.Send(new JObject { ["op"] = "file.part", ["path"] = path, ["hash"] = hash, ["i"] = i, ["data"] = Convert.ToBase64String(buf, 0, n) }); }
                catch { }
            }
        }

        static string HashFile(string p) { using var sha = SHA256.Create(); using var fs = File.OpenRead(p); return Convert.ToBase64String(sha.ComputeHash(fs)).Substring(0, 22); }

        public static void OnMessage(JObject m)
        {
            var op = (string)m["op"];
            if (op == "file.begin" || op == "file.part") { OnBig(m); return; }
            if (op == "file.need") { OnNeed(m); return; }
            if (op == "file")
            {
                var path = (string)m["path"];
                if (!Safe(path)) return;
                var bytes = m["gz"] != null ? LiveNet.Unpack((string)m["gz"]) : Convert.FromBase64String((string)m["data"]);
                var hash = (string)m["hash"];
                if (File.Exists(path))
                {
                    var local = File.ReadAllBytes(path);
                    var lh = Hash(local);
                    if (lh == hash) { synced[path] = hash; return; }
                    // Our own edit not yet sent to the room: don't lose it.
                    if ((!synced.TryGetValue(path, out var s) || s != lh) && File.GetLastWriteTimeUtc(path) > LiveSession.Since) Backup(path, local);
                }
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                if ((string)m["meta"] is string meta && meta.Length > 0) File.WriteAllText(path + ".meta", meta);
                File.WriteAllBytes(path, bytes);
                echo[path] = hash; synced[path] = hash;
                // Code in Play: just write it; hot edit (Hot/HotReload) swaps it right in the game, without recompiling;
                // Unity compiles it for real after leaving Play. Outside Play: as usual.
                if (path.EndsWith(".cs") && EditorApplication.isPlaying)
                {
                    Hot.HotReload.Touch(path);
                    LiveSession.Note($"← {path} (in Play: swapping in the game)");
                }
                else { AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate); LiveSession.Note($"← {path}"); }
                Received++;
            }
            else if (op == "file.delete")
            {
                var path = (string)m["path"];
                if (!Safe(path) || !File.Exists(path) && !Directory.Exists(path)) return;
                echo["del:" + path] = "1";
                // our own edits not yet sent to the room (a script the code gate holds, say) are kept, as when a teammate's version comes
                var files = Directory.Exists(path) ? Directory.GetFiles(path, "*", SearchOption.AllDirectories).Where(f => !f.EndsWith(".meta")) : new[] { path };
                foreach (var f in files.Select(f => f.Replace('\\', '/')))
                    try { var local = File.ReadAllBytes(f); if ((!synced.TryGetValue(f, out var s) || s != Hash(local)) && File.GetLastWriteTimeUtc(f) > LiveSession.Since) Backup(f, local); }
                    catch { }
                // to the system trash (it can be taken back from there); deleted where there is no trash
                if (!AssetDatabase.MoveAssetToTrash(path)) AssetDatabase.DeleteAsset(path);
                Received++;
            }
            else if (op == "file.move")
            {
                string from = (string)m["from"], to = (string)m["to"];
                if (!Safe(from) || !Safe(to)) return;
                echo["move:" + to] = "1";
                Directory.CreateDirectory(Path.GetDirectoryName(to));
                var err = AssetDatabase.MoveAsset(from, to);
                if (!string.IsNullOrEmpty(err)) FlexLog.LogWarning("[live] could not move " + from + ": " + err);
                Received++;
            }
        }

        static bool Safe(string path) => !string.IsNullOrEmpty(path) && path.StartsWith("Assets/") && !path.Contains("..");

        static void Backup(string path, byte[] local)
        {
            var dst = Path.Combine("Library", "FlexLabLive", "Backups", DateTime.Now.ToString("yyyyMMdd-HHmmss"), path);
            Directory.CreateDirectory(Path.GetDirectoryName(dst));
            File.WriteAllBytes(dst, local);
            LiveSession.Note($"⚠ {path}: a teammate's version came over yours. Yours is saved in {dst}");
        }

        static string Hash(byte[] b) { using var sha = SHA256.Create(); return Convert.ToBase64String(sha.ComputeHash(b)).Substring(0, 22); }
    }

    /// Protects the team from broken code: a saved .cs goes to teammates only when it compiles; outside Play after Unity's
    /// compile, in Play after the hot edit. With an error it stays with the author ("not sent: …"). "Local first" mode:
    /// working code waits for the "Send" button or a passed agent check in the game (run.cs).
    [InitializeOnLoad]
    public static class CodeGate
    {
        public static bool LocalFirst { get => EditorPrefs.GetBool("FlexLab.Live.LocalFirst", false); set => EditorPrefs.SetBool("FlexLab.Live.LocalFirst", value); }
        const string HeldKey = "FlexLab.Live.HeldCs", BlockedKey = "FlexLab.Live.BlockedCs", ReadyKey = "FlexLab.Live.ReadyCs", FailKey = "FlexLab.Live.CompileFail";

        static HashSet<string> Load(string k) => new(SessionState.GetString(k, "").Split('\n').Where(x => x.Length > 0));
        static void Save(string k, IEnumerable<string> v) => SessionState.SetString(k, string.Join("\n", v));
        static Dictionary<string, string> LoadMap(string k) => Load(k).Select(x => x.Split('\t')).Where(x => x.Length == 2).GroupBy(x => x[0]).ToDictionary(g => g.Key, g => g.First()[1]);
        static void SaveMap(string k, Dictionary<string, string> m) => Save(k, m.Select(kv => kv.Key + "\t" + kv.Value.Replace("\t", " ").Replace("\n", " ")));

        public static IReadOnlyDictionary<string, string> Blocked => LoadMap(BlockedKey);
        public static IReadOnlyCollection<string> Ready => Load(ReadyKey);
        public static event Action Changed;

        static CodeGate()
        {
            UnityEditor.Compilation.CompilationPipeline.assemblyCompilationFinished += (asm, msgs) =>
            {
                var fail = LoadMap(FailKey);
                foreach (var m in msgs.Where(m => m.type == UnityEditor.Compilation.CompilerMessageType.Error))
                {
                    var f = Rel(m.file);
                    if (f != null && !fail.ContainsKey(f)) fail[f] = m.message;
                }
                SaveMap(FailKey, fail);
            };
            UnityEditor.Compilation.CompilationPipeline.compilationStarted += _ => SessionState.EraseString(FailKey);
            // A failed compile does not reload the domain: handle it now; a good one after the reload (below).
            UnityEditor.Compilation.CompilationPipeline.compilationFinished += _ => { if (LoadMap(FailKey).Count > 0) Later.Run(EvaluateCompile); };
            Hot.HotReload.FilesChecked += OnHotChecked;
            Hot.HotReload.RunPassed += () => { if (LocalFirst) SendReady("agent check in the game passed"); };
            Hot.HotReload.ExtraStatus.Add(StatusLines);
            Later.Run(EvaluateCompile);
            EditorApplication.update += SendSoon;
        }

        static string Rel(string f)
        {
            if (string.IsNullOrEmpty(f)) return null;
            f = f.Replace('\\', '/');
            var root = Path.GetFullPath(".").Replace('\\', '/').TrimEnd('/') + "/";
            return f.StartsWith(root) ? f.Substring(root.Length) : f;
        }

        public static void Hold(string path)
        {
            var held = Load(HeldKey); held.Add(path); Save(HeldKey, held);
            // In Play with hot edit off there is nothing to check with: as before.
            if (EditorApplication.isPlaying && !Hot.HotReload.Active) Release(new[] { path }, new Dictionary<string, string>());
        }

        static void EvaluateCompile()
        {
            if (EditorApplication.isCompiling || EditorApplication.isPlaying) return;
            var held = Load(HeldKey);
            if (held.Count == 0) return;
            Release(held, LoadMap(FailKey));
        }

        static void OnHotChecked(string[] ok, Dictionary<string, string> failed)
        {
            var held = Load(HeldKey);
            Release(ok.Where(held.Contains), failed.Where(kv => held.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value));
        }

        static void Release(IEnumerable<string> files, Dictionary<string, string> errors)
        {
            var held = Load(HeldKey); var blocked = LoadMap(BlockedKey); var ready = Load(ReadyKey);
            foreach (var f in files.ToList().Concat(errors.Keys).Distinct())
            {
                held.Remove(f);
                if (errors.TryGetValue(f, out var err))
                {
                    blocked[f] = err;
                    LiveSession.Note($"⚠ {f}: not sent to teammates. It doesn't compile ({err})");
                    continue;
                }
                blocked.Remove(f);
                if (LocalFirst) { ready.Add(f); LiveSession.Note($"{f}: compiles, waiting to be sent (\"local first\" mode)"); }
                else if (EditorApplication.isPlaying) { soon[f] = EditorApplication.timeSinceStartup; } // in 3.5 s, unless auto-rollback happened
                else if (!AssetSync.SendNow(f)) soon[f] = EditorApplication.timeSinceStartup - 3.5; // as soon as the connection is up
            }
            Save(HeldKey, held); SaveMap(BlockedKey, blocked); Save(ReadyKey, ready);
            Changed?.Invoke();
        }

        // In Play, compiled code goes out after 3.5 s: if the game threw errors meanwhile and the edit was rolled back, it does not go.
        static readonly Dictionary<string, double> soon = new();
        static void SendSoon()
        {
            if (soon.Count == 0) return;
            var now = EditorApplication.timeSinceStartup;
            foreach (var kv in soon.ToList())
            {
                if (Hot.HotReload.LastRollbackAt >= kv.Value) { soon.Remove(kv.Key); LiveSession.Note($"{kv.Key}: edit rolled back (the game threw errors). Not sent to teammates"); continue; }
                if (now - kv.Value < 3.5) continue;
                if (now - kv.Value > 120) { soon.Remove(kv.Key); continue; }
                if (AssetSync.SendNow(kv.Key)) soon.Remove(kv.Key);
            }
        }

        /// Send teammates everything that is waiting (window button or a passed agent check).
        public static void SendReady(string why = "by button")
        {
            var ready = Load(ReadyKey);
            if (ready.Count == 0) return;
            foreach (var f in ready) if (!AssetSync.SendNow(f)) soon[f] = EditorApplication.timeSinceStartup - 3.5;
            LiveSession.Note($"sent {ready.Count} file(s) to teammates ({why})");
            Save(ReadyKey, new string[0]);
            Changed?.Invoke();
        }

        static IEnumerable<string> StatusLines()
        {
            if (!LiveSession.Active) yield break;
            foreach (var kv in LoadMap(BlockedKey)) yield return $"SHARE: {kv.Key}: NOT sent to teammates while it doesn't compile";
            var ready = Load(ReadyKey);
            if (ready.Count > 0) yield return $"SHARE: waiting to be sent to teammates ({ready.Count}): after a passed check in the game (run.cs) or the button";
        }
    }
}
