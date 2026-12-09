using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace FlexLab.Live
{
    /// Dictation for FlexLab AI with the speech recognition of Chrome (or Edge), as in the browser FlexLab: free, no key, Mac
    /// and Windows. Nothing opens: a separate Chrome with its own profile runs in the background with its window off-screen
    /// (the person's own Chrome is not touched), Unity talks to its page through 127.0.0.1, the words come into the input as
    /// they are spoken. That Chrome allows the microphone itself and closes when Unity quits.
    [InitializeOnLoad]
    public static class FlexDictation
    {
        // Each project has its own port and its own hidden Chrome (two Unity editors don't step on each other).
        static readonly uint ProjectHash = Fnv(Path.GetFullPath("."));
        static int Port => 17000 + (int)(ProjectHash % 900);
        static uint Fnv(string s) { uint h = 2166136261; foreach (var c in s) { h ^= c; h *= 16777619; } return h; }
        /// A secret of this Unity session: only the page Unity opened can send text into the chat.
        static string Token { get { var t = SessionState.GetString("FlexLab.Live.DictToken", ""); if (t.Length == 0) SessionState.SetString("FlexLab.Live.DictToken", t = Guid.NewGuid().ToString("N")); return t; } }
        static string token;   // read on the main thread, used by the server thread
        public static readonly (string code, string name)[] Languages =
            { ("ru-RU", "Russian"), ("en-US", "English"), ("uk-UA", "Ukrainian"), ("de-DE", "German"), ("es-ES", "Spanish"), ("fr-FR", "French"), ("tr-TR", "Turkish"), ("az-AZ", "Azerbaijani") };
        /// Recognition language. Default: Russian if the system has it among its languages, otherwise the first system language.
        public static string Language
        {
            get => EditorPrefs.GetString("FlexLab.Live.DictationLang", defaultLang ??= DefaultLanguage());   // asked from the system once
            set => EditorPrefs.SetString("FlexLab.Live.DictationLang", value);
        }

        public static bool Active { get; private set; }          // pressed the mic, until the last words are in
        public static bool Listening => Active && Status == "listening";
        public static string Live { get; private set; } = "";    // what is heard so far (final + still being heard)
        public static string Status { get; private set; } = "";
        public static event Action Changed;
        /// Where the hidden page's window is (x,y) — for checks that it really is off-screen.
        public static string PageWindow { get; private set; } = "";
        /// The text of a finished dictation, once.
        public static string TakeFinished() { var f = finished; finished = null; return f; }

        static TcpListener server; static volatile string cmd = "", status = "", heard = "";
        static volatile bool dirty, done; static string finished;
        static readonly Stopwatch clock = Stopwatch.StartNew(); static double lastPoll = -999, startedAt, stopAt;

        static FlexDictation()
        {
            EditorApplication.quitting += KillBrowser; AppDomain.CurrentDomain.DomainUnload += (_, _) => { try { server?.Stop(); } catch { } };
            EditorApplication.update += Bridge;
        }

        // ── the same hidden page also carries the room's voice chat (FlexVoice): messages both ways ──
        static readonly System.Collections.Concurrent.ConcurrentQueue<JObject> toPage = new(), fromPage = new();
        static volatile bool hideAsked;
        /// Queue a message for the page (voice).
        public static void ToPage(JObject m) => toPage.Enqueue(m);
        /// Messages the page sent (voice), on the main thread.
        public static event Action<JObject> FromPage;
        /// Make sure the hidden Chrome and the little server are up (voice needs them all the time in a room).
        public static bool EnsureBrowser()
        {
            if (!Serve()) return false;
            if (Now - lastPoll > 2.5 && Now - launchedAt > 20 && !BrowserRunning()) { launchedAt = Now; return LaunchBrowser(); }
            return true;
        }
        static double launchedAt = -999;
        public static bool PageAlive => Now - lastPoll < 3;
        static void Bridge()
        {
            if (hideAsked) { hideAsked = false; HideBrowser(); }
            while (fromPage.TryDequeue(out var m)) try { FromPage?.Invoke(m); } catch (Exception e) { UnityEngine.Debug.LogException(e); }
        }

        public static void Toggle() { if (Active) Stop(); else Start(); }

        public static void Start()
        {
            if (Active) return;
            Note = "";
            if (UseGroq) { StartMic(); return; }
            if (!Serve()) return;
            Active = true; heard = ""; Live = ""; done = false; startedAt = Now; finished = null;
            lock (cmdLock) cmd = "start:" + Language;
            status = "starting";
            // the hidden Chrome may already be there (e.g. after a script reload) — it reconnects by itself, don't open another window
            if (Now - lastPoll > 2.5 && !BrowserRunning() && !LaunchBrowser()) { Active = false; cmd = ""; status = "dictation needs Google Chrome or Microsoft Edge"; }
            dirty = true;
            EditorApplication.update -= Tick; EditorApplication.update += Tick;
        }

        public static void Stop()
        {
            if (micMode) { StopMic(); return; }
            lock (cmdLock) if (Active && cmd != "stop") { cmd = "stop"; stopAt = Now; }
        }
        static readonly object cmdLock = new();
        public static void ClearStatus() { Status = status = ""; Changed?.Invoke(); }

        // ── Groq Whisper (Settings: "Dictation through Groq" + a key): Unity records the mic, the text comes after the mic is clicked
        // again (whisper-large-v3-turbo: punctuation, mixed languages). Off or no key — Chrome (words live). ──
        /// The Groq API key — only on this computer (EditorPrefs), never in the project or git.
        public static string GroqKey { get => EditorPrefs.GetString("FlexLab.Live.GroqKey", ""); set => EditorPrefs.SetString("FlexLab.Live.GroqKey", (value ?? "").Trim()); }
        /// Settings switch: Groq instead of Chrome (used only when a key is set).
        // on with every Unity start; turned off it stays off only until Unity restarts
        public static bool GroqOn { get => SessionState.GetBool("FlexLab.Live.DictGroq", true); set { SessionState.SetBool("FlexLab.Live.DictGroq", value); if (value) MicDenied = false; } }
        // FlexLab's shared key, so dictation through Groq works for everyone at once (stored turned around, not as plain text);
        // the person's own key (Settings) is used instead when set. When the shared one is refused or its limit is used up,
        // dictation goes on through Chrome until Unity restarts.
        const string Shared = "bXpCZlRHNXRnRUdOQkZ3UFBIdlp5ckQ0WUYzYnlkR1dyVTY2UHYzR2FuUm16OE5yUklvMF9rc2c=";
        static string SharedKey { get { try { var k = Encoding.UTF8.GetString(Convert.FromBase64String(Shared)).ToCharArray(); Array.Reverse(k); return new string(k); } catch { return ""; } } }
        static bool SharedOut { get => SessionState.GetBool("FlexLab.Live.GroqSharedOut", false); set => SessionState.SetBool("FlexLab.Live.GroqSharedOut", value); }
        static string Key => GroqKey.Length > 0 ? GroqKey : SharedOut ? "" : SharedKey;
        static bool UseGroq => GroqOn && Key.Length > 0 && !MicDenied && !chromeOnce;
        // this one dictation goes through Chrome (Unity's recording was silent); the next one tries Groq again. Twice silent in a
        // Unity session = macOS really gives Unity no sound: Chrome until Unity restarts (MicDenied)
        static bool chromeOnce; static int silentStarts;
        /// macOS gives Unity no sound (Unity isn't allowed the microphone, and often can't even be added to the list — Unity
        /// started from the Hub asks in the Hub's name): dictation goes through Chrome, which has its own permission. Remembered
        /// only until this Unity restarts (one silent recording — headphones switching, a Unity started without a mic — must not
        /// turn Groq off for good, or in every project on the computer); turning "Dictation through Groq" on again tries at once.
        public static bool MicDenied { get => Application.platform == RuntimePlatform.OSXEditor && SessionState.GetBool("FlexLab.Live.DictMicDenied", false); set => SessionState.SetBool("FlexLab.Live.DictMicDenied", value); }
        [InitializeOnLoadMethod] static void ForgetOld() { EditorPrefs.DeleteKey("FlexLab.Live.DictMicDenied"); EditorPrefs.DeleteKey("FlexLab.Live.DictGroq"); }   // kept for good by older versions
        /// A one-line note while dictation runs (why it went through Chrome).
        public static string Note { get; private set; } = "";
        /// Dictation through Groq: the text comes all at once at the end, not word by word.
        public static bool Batch => micMode || (!Active && UseGroq);
        public static bool Transcribing => micMode && transcribing != null;
        static bool micMode; static AudioClip micClip; static int micRate; static System.Threading.Tasks.Task<string> transcribing;
        const int MicMaxSeconds = 300;   // 5 min at 16 kHz mono ≈ 10 MB, Groq takes up to 25 MB
        static System.Net.Http.HttpClient http;

        static void StartMic()
        {
            if (transcribing != null) return;
            if (asking) { if (Now - askedAt < 30) return; asking = false; ToChrome("macOS didn't answer about the microphone"); return; }
            // macOS: ask for the microphone once (Unity's own prompt, as for a game's mic); not allowed → Chrome dictation
            if (Application.platform == RuntimePlatform.OSXEditor && !Application.HasUserAuthorization(UserAuthorization.Microphone))
            {
                if (!EditorPrefs.GetBool("FlexLab.Live.DictMicAsked", false))
                {
                    EditorPrefs.SetBool("FlexLab.Live.DictMicAsked", true);
                    asking = true; askedAt = Now; Status = status = "asking macOS for the microphone…"; Changed?.Invoke();
                    Application.RequestUserAuthorization(UserAuthorization.Microphone).completed += _ =>
                    {
                        if (!asking) return;
                        asking = false; Status = status = "";
                        if (Application.HasUserAuthorization(UserAuthorization.Microphone)) StartMic(); else ToChrome("macOS didn't allow Unity the microphone");
                    };
                    return;
                }
            }
            if (Microphone.devices.Length == 0) { Status = status = "no microphone (or Unity isn't allowed to use it: System Settings → Privacy → Microphone)"; Changed?.Invoke(); return; }
            Microphone.GetDeviceCaps(null, out var min, out var max);
            micRate = max == 0 ? 16000 : Mathf.Clamp(16000, min, max);
            micClip = Microphone.Start(null, false, MicMaxSeconds, micRate);
            if (micClip == null) { Status = status = "the microphone didn't start"; Changed?.Invoke(); return; }
            micMode = true; Active = true; Live = heard = ""; finished = null; startedAt = Now; muteChecked = false;
            Status = status = "listening"; Changed?.Invoke();
            EditorApplication.update -= Tick; EditorApplication.update += Tick;
        }

        static void StopMic()
        {
            if (micClip == null) return;   // already transcribing
            int n = Microphone.IsRecording(null) ? Microphone.GetPosition(null) : micClip.samples;   // not recording any more = the 5 min ran out
            Microphone.End(null);
            int ch = micClip.channels;
            var data = new float[Math.Max(0, n) * ch];
            if (n > 0) micClip.GetData(data, 0);
            UnityEngine.Object.DestroyImmediate(micClip); micClip = null;
            float loud = Loudest(data, ch, micRate);
            if (n < micRate / 3 || loud < 0.004f)
            {   // too short or only silence — nothing to send (Whisper makes up phrases on silence). Exact zeros = the system
                // gives Unity no sound at all: macOS does that when Unity isn't allowed to use the microphone — then Chrome
                // dictation from now on (asking the person to allow Unity doesn't work: Unity often isn't even in that list)
                bool mute = loud == 0 && n > 0 && Application.platform == RuntimePlatform.OSXEditor;
                if (mute && ++silentStarts >= 2) { MicDenied = true; UnityEngine.Debug.Log("[live] dictation: Unity gets no sound from the microphone — Chrome dictation from now on"); }
                else if (mute) { chromeOnce = true; mute = false; }   // once: try Chrome for the next click, Groq again after it
                var why = n < micRate / 3 ? "" : mute ? "Unity gets no sound from the microphone — dictation goes through Chrome now: click the mic again"
                    : loud == 0 ? "Unity gets no sound from the microphone — check it in the system sound settings" : "didn't hear anything — is the microphone on?";
                micMode = false; Active = false; finished = ""; Status = status = why; Changed?.Invoke(); return;
            }
            Status = status = "transcribing"; Changed?.Invoke();
            var wav = Wav(data, ch, micRate); var key = Key; var lang = Language; usedShared = GroqKey.Length == 0;
            transcribing = System.Threading.Tasks.Task.Run(() => Groq(wav, key, lang));
        }

        static bool usedShared;

        static bool asking, muteChecked; static double askedAt;

        /// Unity's recording is exact zeros (or doesn't move) a second in: macOS gives Unity no sound. Drop it and go on with
        /// Chrome dictation right away — the person keeps talking, the words come in live — and use Chrome from now on.
        static void CheckMute()
        {
            // 3 s, not 1: a microphone that is waking up (Bluetooth headphones, a device switch) gives zeros at first
            if (muteChecked || micClip == null || Application.platform != RuntimePlatform.OSXEditor || Now - startedAt < 3) return;
            muteChecked = true;
            int pos = Microphone.GetPosition(null), ch = micClip.channels;
            bool silent = pos <= 0;
            if (!silent) { var d = new float[pos * ch]; micClip.GetData(d, 0); silent = d.All(v => v == 0f); }
            if (!silent) return;
            Microphone.End(null); UnityEngine.Object.DestroyImmediate(micClip); micClip = null; micMode = false; Active = false;
            if (++silentStarts >= 2) ToChrome("Unity gets no sound from the microphone");
            else { chromeOnce = true; UnityEngine.Debug.Log("[live] dictation: Unity's recording was silent — this time through Chrome, Groq again next time"); Start(); Note = "the microphone was silent — dictating through Chrome this time"; Changed?.Invoke(); }
        }

        static void ToChrome(string why)
        {
            MicDenied = true;
            UnityEngine.Debug.Log("[live] dictation: " + why + " — Chrome dictation from now on");
            Start();
            Note = why + " — dictating through Chrome"; Changed?.Invoke();
        }

        static void MicTick()
        {
            CheckMute();
            if (!micMode) return;
            if (micClip != null && !Microphone.IsRecording(null)) StopMic();   // 5 minutes are over
            if (transcribing == null || !transcribing.IsCompleted) return;
            var r = transcribing.IsFaulted ? "!dictation failed: " + transcribing.Exception?.InnerException?.Message : transcribing.Result;
            transcribing = null; micMode = false; Active = false;
            bool bad = r.StartsWith("!");
            if (bad && usedShared && (r.Contains("key doesn't work") || r.Contains("free limit")))
            {   // the shared key is out: Chrome from now on
                SharedOut = true; r = "!Groq dictation is used up for now — switched to Chrome dictation: click the mic again";
            }
            finished = bad ? "" : r; Live = "";
            Status = status = bad ? r.Substring(1) : "";
            Changed?.Invoke();
        }

        /// The loudest 50 ms of the recording (RMS).
        static float Loudest(float[] d, int ch, int rate)
        {
            int win = Math.Max(1, rate / 20) * ch; float best = 0;
            for (int i = 0; i + win <= d.Length; i += win) { double s = 0; for (int k = i; k < i + win; k++) s += d[k] * d[k]; best = Math.Max(best, (float)Math.Sqrt(s / win)); }
            return best;
        }

        static byte[] Wav(float[] d, int ch, int rate)
        {
            using var ms = new MemoryStream(44 + d.Length * 2); using var w = new BinaryWriter(ms);
            w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(36 + d.Length * 2); w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
            w.Write(16); w.Write((short)1); w.Write((short)ch); w.Write(rate); w.Write(rate * ch * 2); w.Write((short)(ch * 2)); w.Write((short)16);
            w.Write(Encoding.ASCII.GetBytes("data")); w.Write(d.Length * 2);
            foreach (var f in d) w.Write((short)Mathf.Clamp(Mathf.RoundToInt(f * 32767f), -32768, 32767));
            w.Flush(); return ms.ToArray();
        }

        // Whisper's usual inventions on silence/noise (subtitle credits in Russian and English) — not words the person said. Data, kept as is.
        static readonly System.Text.RegularExpressions.Regex Invented = new(@"(Продолжение следует\.*|Субтитры (сделал|создавал|делал)[^.!?]*[.!?]?|Редактор субтитров[^.!?]*[.!?]?|Корректор[^.!?]*[.!?]?|Спасибо за просмотр!?|Thanks for watching!?|Thank you for watching!?)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        /// Sound → text through Groq. "!…" = a problem to show (the key never goes into it).
        static string Groq(byte[] wav, string key, string lang)
        {
            try
            {
                http ??= new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(60) };
                using var form = new System.Net.Http.MultipartFormDataContent();
                var file = new System.Net.Http.ByteArrayContent(wav); file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("audio/wav");
                form.Add(file, "file", "speech.wav");
                form.Add(new System.Net.Http.StringContent("whisper-large-v3-turbo"), "model");
                form.Add(new System.Net.Http.StringContent("verbose_json"), "response_format");   // segments: tell silence from speech
                form.Add(new System.Net.Http.StringContent("0"), "temperature");
                // the language isn't fixed (English words stay English); a short hint in the chosen language sets the style and our words
                if (lang.StartsWith("ru")) form.Add(new System.Net.Http.StringContent("Сделай префаб, добавь компонент Rigidbody, открой Inspector в Unity."), "prompt");
                using var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Post, "https://api.groq.com/openai/v1/audio/transcriptions") { Content = form };
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
                using var res = http.SendAsync(req).GetAwaiter().GetResult();
                var body = res.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                int code = (int)res.StatusCode;
                if (code == 401 || code == 403) return "!the Groq key doesn't work — check it in FlexLab → Settings";
                if (code == 429) return "!Groq's free limit is used up for now — try again in a minute";
                if (code == 413) return "!the recording is too long for Groq";
                if (code != 200) return $"!Groq couldn't turn it into text ({code}) — try again";
                var j = JObject.Parse(body);
                var segs = j["segments"] as JArray;
                // every piece is "no speech" — silence or noise, not words
                if (segs != null && segs.Count > 0 && segs.All(s => ((double?)s["no_speech_prob"] ?? 0) >= 0.6)) return "!didn't hear any words";
                var text = Invented.Replace((string)j["text"] ?? "", "").Trim();
                return text.Length == 0 ? "!didn't hear any words" : text;
            }
            catch (System.Net.Http.HttpRequestException) { return "!no internet — dictation needs it"; }
            catch (System.Threading.Tasks.TaskCanceledException) { return "!Groq didn't answer in time — try again"; }
        }

        static void Tick()
        {
            if (micMode) { MicTick(); return; }
            if (dirty) { dirty = false; Live = heard; if (status == "listening" && Status != "listening") HideBrowser(); Status = status; Changed?.Invoke(); }
            if (done) { done = false; if (Active) Finish(); return; }
            // the page didn't come (Chrome didn't start)
            if (Active && status == "starting" && Now - startedAt > 20) { status = "Chrome didn't answer — try again"; Active = false; cmd = ""; dirty = true; }
            if (Active && cmd == "stop" && Now - stopAt > 3) Finish();   // the page didn't confirm — keep what was heard
        }

        static void Finish()
        {
            Active = false; cmd = ""; Note = ""; chromeOnce = false;   // a Chrome dictation done: Groq again next time
            finished = (heard ?? "").Trim(); heard = ""; Live = "";
            if (status == "listening" || status == "starting") status = "";
            Status = status;
            Changed?.Invoke();
        }

        static double Now => clock.Elapsed.TotalSeconds;

        // ── the little server the page talks to ──
        static bool Serve()
        {
            if (server != null) return true;
            try
            {
                token = Token;
                server = new TcpListener(IPAddress.Loopback, Port);
                server.Start();
                var srv = server;
                new Thread(() => { while (true) { TcpClient c; try { c = srv.AcceptTcpClient(); } catch { return; } try { using (c) Handle(c); } catch { } } }) { IsBackground = true }.Start();
                return true;
            }
            catch (Exception e) { server = null; Status = status = $"dictation couldn't start: port {Port} is busy ({e.Message})"; Changed?.Invoke(); return false; }
        }

        static void Handle(TcpClient c)
        {
            c.ReceiveTimeout = 3000;
            var s = c.GetStream();
            var buf = new byte[65536]; int n = 0, headerEnd = -1;
            while (headerEnd < 0 && n < buf.Length) { int r = s.Read(buf, n, buf.Length - n); if (r <= 0) return; n += r; headerEnd = IndexOf(buf, n, "\r\n\r\n"); }
            var head = Encoding.UTF8.GetString(buf, 0, headerEnd);
            var first = head.Split('\n')[0].Split(' ');
            string method = first[0], path = first.Length > 1 ? first[1] : "/";
            int len = 0;
            foreach (var l in head.Split('\n')) if (l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) int.TryParse(l.Substring(15).Trim(), out len);
            var body = new byte[len]; int have = Math.Max(0, Math.Min(len, n - headerEnd - 4));
            Array.Copy(buf, headerEnd + 4, body, 0, have);
            while (have < len) { int r = s.Read(body, have, len - have); if (r <= 0) break; have += r; }

            string reply = "", type = "text/plain; charset=utf-8";
            // only our page: right host, and the session secret on every request
            bool ours = head.IndexOf("Host: 127.0.0.1:" + Port, StringComparison.OrdinalIgnoreCase) >= 0 && path.Contains("t=" + token);
            if (!ours) { var no = Encoding.ASCII.GetBytes("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"); s.Write(no, 0, no.Length); return; }
            if (method == "GET" && (path == "/" || path.StartsWith("/?"))) { reply = Page.Replace("__V__", PageVersion); type = "text/html; charset=utf-8"; }
            else if (path.StartsWith("/vcmd"))
            {   // the page asks what's new for the voice chat
                if (Now - lastPoll > 5) hideAsked = true;   // the page has (re)appeared — keep its window hidden
                lastPoll = Now;
                var list = new JArray(); while (toPage.TryDequeue(out var m)) list.Add(m);
                reply = list.ToString(Newtonsoft.Json.Formatting.None); type = "application/json";
            }
            else if (method == "POST" && path.StartsWith("/vpost"))
            {
                lastPoll = Now;
                try { fromPage.Enqueue(JObject.Parse(Encoding.UTF8.GetString(body))); } catch { }
            }
            else if (path.StartsWith("/cmd"))
            {
                if (Now - lastPoll > 5) hideAsked = true;
                lastPoll = Now;
                if (!path.Contains("v=" + PageVersion)) reply = "reload";   // an older page — FlexLab was updated
                else lock (cmdLock) { reply = cmd; if (cmd.StartsWith("start:")) cmd = "on"; }
            }
            else if (method == "POST" && path.StartsWith("/text"))
            {
                lastPoll = Now;
                var j = JObject.Parse(Encoding.UTF8.GetString(body));
                string f = (string)j["final"] ?? "", it = (string)j["interim"] ?? "";
                heard = f + (it.Length > 0 ? (f.Length > 0 ? " " : "") + it : "");
                if ((string)j["status"] is string st) status = st;
                if ((string)j["pos"] is string pos) PageWindow = pos;
                if ((bool?)j["done"] == true) done = true;
                dirty = true;
            }
            var bytes = Encoding.UTF8.GetBytes(reply);
            var hdr = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: {type}\r\nContent-Length: {bytes.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n");
            s.Write(hdr, 0, hdr.Length); s.Write(bytes, 0, bytes.Length);
        }

        static readonly string PageVersion = ((uint)Page.GetHashCode()).ToString("x");

        static int IndexOf(byte[] b, int n, string pat)
        {
            for (int i = 0; i + pat.Length <= n; i++) { int k = 0; while (k < pat.Length && b[i + k] == pat[k]) k++; if (k == pat.Length) return i; }
            return -1;
        }

        // ── the background Chrome ──
        static string ProfileDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FlexLab", "dictation-chrome-" + ProjectHash.ToString("x"));

        static string Browser()
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (Application.platform == RuntimePlatform.OSXEditor)
                return new[] { "/Applications/Google Chrome.app", Path.Combine(home, "Applications/Google Chrome.app"), "/Applications/Microsoft Edge.app" }.FirstOrDefault(Directory.Exists);
            if (Application.platform == RuntimePlatform.LinuxEditor)
                return new[] { "google-chrome", "google-chrome-stable", "chromium", "chromium-browser", "microsoft-edge" }
                    .SelectMany(n => (Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin").Split(':').Select(d => Path.Combine(d, n))).FirstOrDefault(File.Exists);
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                   local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return new[] { Path.Combine(pf, @"Google\Chrome\Application\chrome.exe"), Path.Combine(pf86, @"Google\Chrome\Application\chrome.exe"),
                           Path.Combine(local, @"Google\Chrome\Application\chrome.exe"), Path.Combine(pf86, @"Microsoft\Edge\Application\msedge.exe"),
                           Path.Combine(pf, @"Microsoft\Edge\Application\msedge.exe") }.FirstOrDefault(File.Exists);
        }

        static bool LaunchBrowser()
        {
            if (Environment.GetEnvironmentVariable("FLEXLAB_DICTATION_NO_BROWSER") == "1") return true;   // self-tests
            SessionState.SetBool("FlexLab.Live.DictLaunched", true);
            var fakeMic = Environment.GetEnvironmentVariable("FLEXLAB_FAKE_MIC");   // self-tests: a sound file instead of the microphone
            var b = Browser(); if (b == null) return false;
            Directory.CreateDirectory(ProfileDir);
            // its own profile → its own Chrome: the flags below work, the person's Chrome stays as it is; the microphone is
            // allowed without a prompt (this profile only ever opens this one page); the window sits off-screen
            var args = $"--user-data-dir=\"{ProfileDir}\" --no-first-run --no-default-browser-check --use-fake-ui-for-media-stream --autoplay-policy=no-user-gesture-required " +
                       $"--disable-features=Translate --window-position=-4000,-4000 --window-size=320,200 --app=http://127.0.0.1:{Port}/?t={Token}" +
                       (string.IsNullOrEmpty(fakeMic) ? "" : "&fake=1");   // self-tests: a tone instead of the microphone
            try
            {
                if (Application.platform == RuntimePlatform.OSXEditor)
                    Process.Start(new ProcessStartInfo("/usr/bin/open", $"-g -j -n -a \"{b}\" --args {args}") { UseShellExecute = false });   // -g: Unity keeps the focus, -j: launched hidden
                else if (Application.platform == RuntimePlatform.LinuxEditor) browser = Process.Start(new ProcessStartInfo(b, args) { UseShellExecute = false });
                else browser = Process.GetProcessById(LiveAgent.StartNoInherit(new ProcessStartInfo(b, args)));   // not holding Unity's handles (the game's ports)
                return true;
            }
            catch { return false; }
        }

        // macOS shows a small window of that Chrome no matter where it is asked to open — hide that app (like Cmd+H, only
        // the dictation copy; the person's Chrome is another process). Listening goes on while it is hidden.
        [System.Runtime.InteropServices.DllImport("/usr/lib/libobjc.A.dylib")] static extern IntPtr objc_getClass(string name);
        [System.Runtime.InteropServices.DllImport("/usr/lib/libobjc.A.dylib")] static extern IntPtr sel_registerName(string name);
        [System.Runtime.InteropServices.DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")] static extern IntPtr MsgPid(IntPtr r, IntPtr sel, int pid);
        [System.Runtime.InteropServices.DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")] static extern byte Msg(IntPtr r, IntPtr sel);
        static void HideBrowser()
        {
            if (Application.platform != RuntimePlatform.OSXEditor) return;
            try
            {
                var p = Process.Start(new ProcessStartInfo("/usr/bin/pgrep", $"-f \"MacOS/.*--user-data-dir={ProfileDir}\"") { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true });
                var pids = p.StandardOutput.ReadToEnd().Split('\n').Select(x => int.TryParse(x.Trim(), out var v) ? v : 0).Where(v => v > 0);
                p.WaitForExit(2000);
                foreach (var pid in pids)
                {
                    var app = MsgPid(objc_getClass("NSRunningApplication"), sel_registerName("runningApplicationWithProcessIdentifier:"), pid);
                    if (app != IntPtr.Zero) Msg(app, sel_registerName("hide"));
                }
            }
            catch { }
        }

        static Process browser;
        static bool BrowserRunning()
        {
            // a hidden Chrome left by a crashed/quit Unity has the old session secret (its requests get 403) — close it, open a new one
            if (!SessionState.GetBool("FlexLab.Live.DictLaunched", false)) { KillBrowser(); return false; }
            if (Now < 8) return true;   // just after a script reload: the page we opened reconnects by itself within a few seconds
            if (Application.platform != RuntimePlatform.OSXEditor) return browser != null && !browser.HasExited;
            try
            {
                var p = Process.Start(new ProcessStartInfo("/usr/bin/pgrep", $"-f \"{ProfileDir}\"") { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true });
                var o = p.StandardOutput.ReadToEnd(); p.WaitForExit(2000); return o.Trim().Length > 0;
            }
            catch { return false; }
        }

        /// Windows, once per Unity session (LiveAgent.EndLeftoversOnce): a dictation browser running from before was started holding
        /// copies of Unity's handles (the game's ports); it's ended and starts again clean when dictation or voice needs it.
        internal static void EndOldBrowser() { if (browser == null) KillBrowser(); }

        static void KillBrowser()
        {
            try
            {
                // Windows: wmic is gone on new Windows 11 — PowerShell finds the processes of this profile
                var psi = Application.platform == RuntimePlatform.WindowsEditor
                    ? new ProcessStartInfo("powershell", "-NoProfile -Command \"Get-CimInstance Win32_Process | Where-Object { $_.CommandLine -like '*" + Path.GetFileName(ProfileDir) + "*' -and $_.ProcessId -ne $PID } | Invoke-CimMethod -MethodName Terminate\"")
                    : new ProcessStartInfo("/usr/bin/pkill", $"-f \"{ProfileDir}\"");
                psi.UseShellExecute = false; psi.CreateNoWindow = true;
                Process.Start(psi)?.WaitForExit(2000);
            }
            catch { }
        }

        static string defaultLang;
        static string DefaultLanguage()
        {
            var langs = new System.Collections.Generic.List<string>();
            try
            {
                if (Application.platform == RuntimePlatform.OSXEditor)
                {
                    var p = Process.Start(new ProcessStartInfo("/usr/bin/defaults", "read -g AppleLanguages") { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true });
                    langs.AddRange(p.StandardOutput.ReadToEnd().Split('"').Where(x => x.Length >= 2 && char.IsLetter(x[0])));
                    p.WaitForExit(2000);
                }
                langs.Add(System.Globalization.CultureInfo.CurrentUICulture.Name);
            }
            catch { }
            if (langs.Any(l => l.StartsWith("ru"))) return "ru-RU";
            var first = langs.FirstOrDefault(l => Languages.Any(x => x.code.StartsWith(l.Split('-')[0])));
            return first != null ? Languages.First(x => x.code.StartsWith(first.Split('-')[0])).code : "en-US";
        }

        // The page: no buttons — it waits for "start:<lang>" / "stop" from Unity and sends back what it hears.
        // The page: no buttons — it waits for "start:<lang>" / "stop" from Unity and sends back what it hears; it also runs the room's
        // voice chat: WebRTC straight between teammates (Opus, echo cancellation), the room only introduces them.
        const string Page = @"<!doctype html><html><head><meta charset=utf-8><title>FlexLab</title></head>
<body style='background:#262624;color:#9C9890;font:12px sans-serif'>FlexLab — dictation and voice chat. This window stays hidden.
<script>
const R=window.SpeechRecognition||window.webkitSpeechRecognition;
let rec=null,on=false,fin='',lang='ru-RU',sent=true,fails=0;
const T=new URLSearchParams(location.search).get('t')||'';
const finish=()=>{if(sent)return;sent=true;send({final:fin,interim:'',done:true});};
const send=(o)=>fetch('/text?t='+T,{method:'POST',body:JSON.stringify(o)}).catch(()=>{});
function begin(){
  if(!R){send({final:'',interim:'',status:'this browser has no speech recognition',done:true});return;}
  rec=new R();rec.lang=lang;rec.continuous=true;rec.interimResults=true;
  rec.onstart=()=>send({final:fin,interim:'',status:'listening',pos:screenX+','+screenY+' '+outerWidth+'x'+outerHeight+' '+document.visibilityState});
  rec.onresult=(e)=>{let it='';for(let i=e.resultIndex;i<e.results.length;i++){const r=e.results[i];if(r.isFinal)fin+=(fin&&!fin.endsWith(' ')?' ':'')+r[0].transcript.trim();else it+=r[0].transcript;}send({final:fin,interim:it.trim()});};
  rec.onerror=(e)=>{if(e.error==='not-allowed'||e.error==='service-not-allowed'||e.error==='audio-capture'){on=false;sent=true;send({final:fin,interim:'',status:e.error==='audio-capture'?'no microphone':'the microphone is blocked for Chrome (System Settings → Privacy → Microphone)',done:true});}
    else if(e.error==='network'){on=false;sent=true;send({final:fin,interim:'',status:'no internet — dictation needs it',done:true});}};
  rec.onend=()=>{if(on)setTimeout(()=>{if(on)try{rec.start();}catch(e){}},120);else finish();};
  try{rec.start();}catch(e){}
}
async function poll(){
  try{const r=await fetch('/cmd?v=__V__&t='+T);if(!r.ok)throw 0;const c=await r.text();fails=0;
    if(c==='reload'){location.reload();return;}
    if(c.startsWith('start:')){lang=c.slice(6);fin='';on=true;sent=false;if(rec)try{rec.onend=null;rec.abort();}catch(e){}begin();}
    else if(c==='stop'&&!sent){on=false;try{rec.stop();}catch(e){}setTimeout(finish,700);}   // between restarts stop() does nothing — finish anyway
  }catch(e){if(++fails>=3&&on){on=false;try{rec.onend=null;rec.abort();}catch(x){}}}   // Unity went away — the mic goes off
  setTimeout(poll,on?150:(fails>3?1000:300));
}
poll();

// ── voice chat of the FlexLab room ──
let vs=null,ctx=null,an=null,me=-1,peers=new Map(),muted=false,deaf=false,talk=true,lastSpk='';
const ice={iceServers:[{urls:'stun:stun.l.google.com:19302'}]};
const vpost=(o)=>fetch('/vpost?t='+T,{method:'POST',body:JSON.stringify(o)}).catch(()=>{});
async function vjoin(id){
  me=id; if(vs){ vtracks(); vpost({type:'joined'}); return; }   // already in (Unity reloaded scripts, e.g. on Play): just say so again
  ctx=new AudioContext(); ctx.resume().catch(()=>{});
  if(new URLSearchParams(location.search).get('fake')){ const o=ctx.createOscillator(), g=ctx.createGain(), d=ctx.createMediaStreamDestination(); g.gain.value=0.3; o.connect(g); g.connect(d); o.start(); vs=d.stream; }   // self-tests
  else vs=await navigator.mediaDevices.getUserMedia({audio:{echoCancellation:true,noiseSuppression:true,autoGainControl:true}});
  an=ctx.createAnalyser(); an.fftSize=1024; ctx.createMediaStreamSource(vs).connect(an);
  vtracks(); vrelayStart(); vpost({type:'joined'});
}
// ── voice through the room: when the direct (WebRTC) link to someone doesn't come up in 6 s (strict NAT, no TURN),
// Opus frames go page → Unity → room → their Unity → their page. Whoever hears someone directly ignores these.
let enc=null, encQ=[], encSr=48000, encCh=1, rx=new Map();
const relayNeeded=()=>[...peers.values()].some(p=>p.pc.connectionState!=='connected'&&performance.now()-p.t0>6000);
const b64=(u8)=>{ let s=''; for(let i=0;i<u8.length;i++) s+=String.fromCharCode(u8[i]); return btoa(s); };
const unb64=(s)=>Uint8Array.from(atob(s),c=>c.charCodeAt(0));
function vrelayStart(){
  if(enc||!vs||!('AudioEncoder' in window)||!('MediaStreamTrackProcessor' in window)) return;
  const tr=vs.getAudioTracks()[0]; if(!tr) return;
  enc=new AudioEncoder({output:(ch)=>{ const u=new Uint8Array(ch.byteLength); ch.copyTo(u); encQ.push(b64(u)); },error:()=>{}});
  const reader=new MediaStreamTrackProcessor({track:tr}).readable.getReader();
  (async()=>{ for(;;){ const r=await reader.read().catch(()=>({done:true})); if(r.done) return; const a=r.value;
    try{ if(enc&&enc.state==='unconfigured'){ encSr=a.sampleRate; encCh=a.numberOfChannels; enc.configure({codec:'opus',sampleRate:encSr,numberOfChannels:encCh,bitrate:24000}); }
      if(enc&&enc.state==='configured'&&!muted&&talk&&relayNeeded()) enc.encode(a); }catch(x){}
    a.close(); } })();
}
setInterval(()=>{ if(encQ.length){ vpost({type:'vframes',d:encQ,sr:encSr,ch:encCh}); encQ=[]; } },60);
function vin(from,list,sr,ch){
  if(!ctx||!('AudioDecoder' in window)) return;
  const p=peers.get(from); if(p&&p.pc.connectionState==='connected') return;   // the direct link works: that's what we hear
  let r=rx.get(from);
  if(!r){
    const g=ctx.createGain(); g.gain.value=deaf?0:1; g.connect(ctx.destination); const a2=ctx.createAnalyser(); a2.fftSize=1024; g.connect(a2);
    r={g:g,an:a2,next:0,ts:0};
    r.dec=new AudioDecoder({output:(ad)=>{ const n=ad.numberOfFrames, f=new Float32Array(n); ad.copyTo(f,{planeIndex:0,format:'f32-planar'});
      const buf=ctx.createBuffer(1,n,ad.sampleRate); buf.copyToChannel(f,0); const rate=ad.sampleRate; ad.close();
      const t=Math.max(ctx.currentTime+0.12,r.next); if(t-ctx.currentTime>0.6){ r.next=ctx.currentTime+0.12; return; }   // too far behind: drop, catch up
      const s=ctx.createBufferSource(); s.buffer=buf; s.connect(r.g); s.start(t); r.next=t+n/rate; },error:()=>{}});
    r.dec.configure({codec:'opus',sampleRate:sr||48000,numberOfChannels:ch||1}); rx.set(from,r);
  }
  for(const d of list){ try{ r.dec.decode(new EncodedAudioChunk({type:'key',timestamp:(r.ts+=20000),data:unb64(d)})); }catch(x){} }
}
function vleave(){ for(const id of [...peers.keys()]) vdrop(id); if(enc){ try{enc.close();}catch(x){} enc=null; } for(const r of rx.values()){ try{r.dec.close();}catch(x){} r.g.disconnect(); } rx.clear(); if(vs) vs.getTracks().forEach(t=>t.stop()); vs=null; if(ctx) ctx.close().catch(()=>{}); ctx=null; an=null; }
function vtracks(){ if(vs) vs.getAudioTracks().forEach(t=>t.enabled=!muted&&talk); }
function vpeer(id){
  if(peers.has(id)) return peers.get(id);
  const pc=new RTCPeerConnection(ice), audio=new Audio(); audio.autoplay=true; audio.muted=deaf; document.body.append(audio);
  const p={pc,audio,q:[],an:null,t0:performance.now()}; peers.set(id,p);
  vs.getTracks().forEach(t=>pc.addTrack(t,vs));
  pc.onicecandidate=(e)=>{ if(e.candidate) vpost({type:'signal',to:id,data:{candidate:e.candidate.toJSON()}}); };
  pc.ontrack=(e)=>{ const st=e.streams[0]||new MediaStream([e.track]); audio.srcObject=st; audio.play().catch(()=>{});
    try{ p.an=ctx.createAnalyser(); p.an.fftSize=1024; ctx.createMediaStreamSource(st).connect(p.an); }catch(x){} };
  pc.onnegotiationneeded=async()=>{ if(me<id){ try{ await pc.setLocalDescription(); vpost({type:'signal',to:id,data:{description:pc.localDescription.toJSON()}}); }catch(x){} } };
  pc.onconnectionstatechange=()=>{ if(pc.connectionState==='failed') pc.restartIce(); vpost({type:'conn',id:id,state:pc.connectionState}); };
  return p;
}
async function vsignal(from,d){
  if(!vs) return; const p=vpeer(from), pc=p.pc;
  if(d.description){ await pc.setRemoteDescription(d.description); for(const c of p.q) await pc.addIceCandidate(c); p.q=[];
    if(d.description.type==='offer'){ await pc.setLocalDescription(); vpost({type:'signal',to:from,data:{description:pc.localDescription.toJSON()}}); } }
  if(d.candidate){ if(pc.remoteDescription) await pc.addIceCandidate(d.candidate); else p.q.push(d.candidate); }
}
function vdrop(id){ const p=peers.get(id); if(!p) return; p.pc.close(); p.audio.srcObject=null; p.audio.remove(); peers.delete(id); }
function rms(a){ if(!a) return 0; const b=new Float32Array(a.fftSize); a.getFloatTimeDomainData(b); let s=0; for(const x of b) s+=x*x; return Math.sqrt(s/b.length); }
setInterval(()=>{ if(!vs) return; const spk={}, lv={}; lv[me]=rms(an); spk[me]=!muted&&talk&&lv[me]>0.02; for(const [id,p] of peers){ lv[id]=rms(p.an); spk[id]=!deaf&&lv[id]>0.015; } for(const [id,r] of rx){ const v=rms(r.an); if(!(lv[id]>v)){ lv[id]=v; spk[id]=!deaf&&v>0.015; } }
  const k=JSON.stringify(spk); if(k!==lastSpk){ lastSpk=k; vpost({type:'speaking',who:spk}); } },150);
async function vpoll(){
  try{ const r=await fetch('/vcmd?v=__V__&t='+T); if(r.ok){ const list=await r.json();
    for(const m of list){
      if(m.type==='join') await vjoin(m.me).catch(e=>vpost({type:'error',text:String(e.message||e)}));
      else if(m.type==='leave') vleave();
      else if(m.type==='peers'){ if(vs){ for(const id of m.ids) if(id!==me) vpeer(id); for(const id of [...peers.keys()]) if(!m.ids.includes(id)) vdrop(id); } }
      else if(m.type==='signal') await vsignal(m.from,m.data).catch(()=>{});
      else if(m.type==='mute'){ muted=!!m.on; vtracks(); }
      else if(m.type==='talk'){ talk=!!m.on; vtracks(); }
      else if(m.type==='deaf'){ deaf=!!m.on; for(const p of peers.values()) p.audio.muted=deaf; for(const r of rx.values()) r.g.gain.value=deaf?0:1; }
      else if(m.type==='vin') vin(m.from,m.d,m.sr,m.ch);
    } } }catch(e){}
  setTimeout(vpoll,100);
}
vpost({type:'hello'});
vpoll();
</script></body></html>";
    }
}
