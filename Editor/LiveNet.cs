using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace FlexLab.Live
{
    /// Connection between Unity editors (in Edit Mode; FishNet doesn't fit here, it lives in Play). The host listens on TCP,
    /// members connect; a message is length-prefixed JSON. The host forwards a member's messages to the others.
    /// Joining uses the room key (challenge-response: the key never goes over the network).
    public class LiveNet
    {
        public const int DefaultPort = 7810;
        const int Keep = 5000;   // journal length: enough for a reload or a short drop; further behind → a catch-up
        class Peer
        {
            public int id; public TcpClient tcp; public Stream stream; public string name; public bool ok; public string nonce; public readonly object w = new();
            public bool parts;                                            // it understands "_part" (big messages in pieces)
            public readonly Dictionary<int, byte[][]> partsIn = new();   // reader thread only
        }
        // a big message (a scene, a file) goes in pieces, so small ones — game traffic in Play, edits — get through in between
        const int Chunk = 128 * 1024;
        static int partId;

        public bool IsHost { get; private set; }
        public bool Connected => IsHost || (self != null && self.ok);
        public int MyId { get; private set; }
        public string Status { get; private set; } = "";

        readonly ConcurrentQueue<(int from, JObject msg)> inbox = new();
        readonly List<Peer> peers = new();
        TcpListener listener;
        Peer self; // for a member: the connection to the host
        string key, myName;
        int nextId = 1;
        volatile bool running;

        public event Action<int, JObject> Message;   // main thread: (from whom, what)

        // ── journal (host) and queue (member): Unity reloads scripts after every code edit; while someone is away
        // edits are not lost: the host numbers and keeps them, a returning member gets what it missed; what a member sent
        // without a connection, it sends later. The journal is in Library/FlexLabLive (survives a reload on the host too).
        static string Dir => Path.Combine("Library", "FlexLabLive");
        static string LogPath => Path.Combine(Dir, "host-log.jsonl");
        static string PendingPath => Path.Combine(Dir, "pending.jsonl");
        readonly List<(int seq, string json)> log = new();
        readonly List<string> pending = new();
        int seq;
        string sessionId;
        static bool Ephemeral(string op) => op == null || op.StartsWith("_") || op == "sel" || op == "info" || op == "file.need" || op == "file.part"
            || op == "run.req" || op == "run.res" || op == "code.ver" || op == "voice.state" || op == "voice.sig" || op == "voice.a";   // one-off: not journaled, not resent later   // big file chunks are not kept in the journal; the receiver re-requests missing ones
        /// Member: last applied number from the host journal (LiveSession keeps it across reloads).
        public Func<int> LastSeq = () => 0;
        public Action<int> SetLastSeq = _ => { };
        public Func<string> KnownSession = () => "";
        /// This member's git commit (the host sends the files that differ from it).
        public Func<string> MyCommit = () => "";
        /// The host's journal position now.
        public int Seq => seq;
        public Action<string> SetKnownSession = _ => { };
        public event Action<int, string> Joined, Left;
        /// The game's own network traffic riding the room connection (GameRelay): handled right on the reader thread, never logged.
        public static Action<int, JObject> Udp;
        public void SendUdp(int peer, byte[] data)
        {
            var msg = new JObject { ["op"] = "udp", ["d"] = Convert.ToBase64String(data) };
            if (IsHost) SendTo(peer, msg);
            else if (self != null && self.ok) Write(self, msg);
        }

        public void Host(int port, string roomKey, string name, string session, bool resumed)
        {
            key = roomKey ?? ""; myName = name; IsHost = true; MyId = 0; running = true;
            sessionId = session;
            Directory.CreateDirectory(Dir);
            if (!resumed && File.Exists(LogPath)) File.Delete(LogPath);
            if (File.Exists(LogPath))
            {   // only the tail: a member further behind gets the current state instead (a catch-up)
                var lines = File.ReadAllLines(LogPath);
                foreach (var line in lines.Skip(Math.Max(0, lines.Length - Keep)))
                    try { var j = JObject.Parse(line); log.Add(((int)j["_seq"], line)); seq = Math.Max(seq, (int)j["_seq"]); } catch { }
                if (lines.Length > Keep) try { File.WriteAllLines(LogPath, log.Select(x => x.json)); } catch { }
            }
            listener = new TcpListener(IPAddress.Any, port);
            // After a host crash old connections hold the port; without this the room can't be reopened for another minute.
            // Not on Windows: there it lets a second program take the same port silently (and TIME_WAIT doesn't block a listener).
            if (Application.platform != RuntimePlatform.WindowsEditor)
                listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            listener.Start();
            new Thread(AcceptLoop) { IsBackground = true, Name = "FlexLab.Live accept" }.Start();
            Status = $"host · port {port}";
        }

        /// Big text/bytes travel gzipped (a scene file shrinks ~10×): base64 of the gzip.
        public static string Pack(byte[] data)
        {
            using var ms = new MemoryStream();
            using (var gz = new System.IO.Compression.GZipStream(ms, System.IO.Compression.CompressionLevel.Fastest, true)) gz.Write(data, 0, data.Length);
            return Convert.ToBase64String(ms.ToArray());
        }
        public static byte[] Unpack(string b64)
        {
            using var inp = new MemoryStream(Convert.FromBase64String(b64)); using var gz = new System.IO.Compression.GZipStream(inp, System.IO.Compression.CompressionMode.Decompress);
            using var outp = new MemoryStream(); gz.CopyTo(outp); return outp.ToArray();
        }

        /// While a big message is arriving: bytes so far and its size (0, 0 when nothing big is coming).
        public static long Got, Expect;

        /// "abc-def.trycloudflare.com" (or a full https/wss link to it) → the host name to reach over the internet; null = a plain address.
        public static string RoomCode(string address)
        {
            var a = (address ?? "").Trim();
            if (a.Length == 0) return null;
            bool link = a.StartsWith("https://") || a.StartsWith("wss://") || a.StartsWith("http://");
            if (!link && !a.EndsWith(".trycloudflare.com") && !a.Contains(".trycloudflare.com/")) return null;
            a = a.Substring(a.IndexOf("://") >= 0 ? a.IndexOf("://") + 3 : 0);
            var slash = a.IndexOf('/'); if (slash >= 0) a = a.Substring(0, slash);
            return a;
        }

        public void Join(string address, int port, string roomKey, string name)
        {
            key = roomKey ?? ""; myName = name; IsHost = false; running = true;
            Directory.CreateDirectory(Dir);
            if (File.Exists(PendingPath)) pending.AddRange(File.ReadAllLines(PendingPath).Where(l => l.Length > 0));
            Status = "connecting…";
            new Thread(() =>
            {
                // The host may be reloading scripts, may have crashed, or the internet dropped: keep retrying (edits meanwhile
                // pile up in pending.jsonl on disk and go out as soon as the connection is back). The pause grows up to 10 s.
                var lostAt = DateTime.Now;
                for (int attempt = 0; running; attempt++)
                {
                    try
                    {
                        var code = RoomCode(address);
                        if (code != null)
                        {   // a room code: over the internet, through the host's tunnel (wss on 443)
                            var ws = WsStream.Connect(code, out var wtcp);
                            self = new Peer { tcp = wtcp, stream = ws };
                        }
                        else
                        {
                            var tcp = new TcpClient { NoDelay = true, SendTimeout = SendLimitMs };
                            tcp.Connect(address, port);
                            self = new Peer { tcp = tcp, stream = tcp.GetStream() };
                        }
                        ReadLoop(self);
                        if (!running || Status.StartsWith("not let in")) return;
                        attempt = 0; lostAt = DateTime.Now; // was connected and lost it: try again
                    }
                    catch (Exception e)
                    {
                        var min = (DateTime.Now - lostAt).TotalMinutes;
                        Status = min < 1 ? $"waiting for the host ({e.Message})" : $"not connected to the host for {min:F0} min. Your edits are kept and will go out when the connection is back";
                    }
                    Thread.Sleep(Math.Min(10000, 2000 + attempt * 1000));
                }
            }) { IsBackground = true, Name = "FlexLab.Live client" }.Start();
        }

        public void Stop()
        {
            running = false;
            try { listener?.Stop(); } catch { }
            lock (peers) { foreach (var p in peers) try { p.tcp.Close(); } catch { } peers.Clear(); }
            try { self?.tcp.Close(); } catch { }
            self = null; IsHost = false; Status = "";
        }

        void AcceptLoop()
        {
            while (running)
            {
                TcpClient tcp;
                try { tcp = listener.AcceptTcpClient(); } catch { return; }
                tcp.NoDelay = true; tcp.SendTimeout = SendLimitMs;
                new Thread(() =>
                {
                    Stream st = tcp.GetStream();
                    try
                    {
                        // through the tunnel a guest starts with an HTTP upgrade ("GET …"); on the LAN it waits for our challenge
                        if (tcp.Client.Poll(400000, SelectMode.SelectRead))
                        {
                            var first = new byte[1];
                            if (tcp.Client.Receive(first, SocketFlags.Peek) == 1 && first[0] == (byte)'G') st = WsStream.Accept(st);
                        }
                    }
                    catch { try { tcp.Close(); } catch { } return; }
                    var p = new Peer { tcp = tcp, stream = st, nonce = Guid.NewGuid().ToString("N") };
                    lock (peers) { p.id = nextId++; peers.Add(p); }
                    Write(p, new JObject { ["op"] = "_challenge", ["nonce"] = p.nonce });
                    ReadLoop(p);
                }) { IsBackground = true, Name = "FlexLab.Live peer" }.Start();
            }
        }

        static string Proof(string key, string nonce) { using var h = new HMACSHA256(Encoding.UTF8.GetBytes(key)); return Convert.ToBase64String(h.ComputeHash(Encoding.UTF8.GetBytes(nonce))); }

        void ReadLoop(Peer p)
        {
            var len = new byte[4];
            try
            {
                while (running)
                {
                    if (!ReadExact(p.stream, len, 4)) break;
                    int n = BitConverter.ToInt32(len, 0);
                    if (n <= 0 || n > 64 * 1024 * 1024) break;
                    var buf = new byte[n];
                    if (n > 512 * 1024)
                    {   // a big one (a scene, a file): read in pieces, so the window can show how much has come
                        Expect = n; Got = 0; int at = 0; bool ok = true;
                        while (at < n) { int r = p.stream.Read(buf, at, Math.Min(64 * 1024, n - at)); if (r <= 0) { ok = false; break; } at += r; Got = at; }
                        Expect = Got = 0;
                        if (!ok) break;
                    }
                    else if (!ReadExact(p.stream, buf, n)) break;
                    var msg = JObject.Parse(Encoding.UTF8.GetString(buf));
                    var op = (string)msg["op"];
                    if (op == "_part")
                    {
                        var whole = Assemble(p, msg);
                        if (whole == null) continue;
                        msg = JObject.Parse(Encoding.UTF8.GetString(whole)); op = (string)msg["op"];
                    }
                    if (op == "udp" && p.ok) { try { Udp?.Invoke(IsHost ? p.id : 0, msg); } catch { } continue; }
                    if (IsHost)
                    {
                        if (!p.ok)
                        {
                            // First comes the challenge answer: right key → let in.
                            if (op != "_hello" || (string)msg["proof"] != Proof(key, p.nonce)) { Write(p, new JObject { ["op"] = "_denied", ["reason"] = "wrong room key" }); break; }
                            p.ok = true; p.name = (string)msg["name"] ?? "p" + p.id; p.parts = (bool?)msg["parts"] == true;
                            Write(p, new JObject { ["op"] = "_welcome", ["id"] = p.id, ["session"] = sessionId, ["parts"] = true });
                            inbox.Enqueue((p.id, new JObject { ["op"] = "_joined", ["name"] = p.name }));
                            continue;
                        }
                        if (op == "_resume" && (bool?)msg["fresh"] == true)
                        {   // a new member: the host sends the current state (files that differ + open scenes), not the whole journal
                            inbox.Enqueue((p.id, new JObject { ["op"] = "_catchup", ["commit"] = msg["commit"] }));
                            continue;
                        }
                        if (op == "_resume")
                        {
                            // Came back: send what was missed, in order.
                            int from = (int)msg["seq"];
                            int oldest; lock (log) oldest = log.Count > 0 ? log[0].seq : seq + 1;
                            if (from < oldest - 1)
                            {   // missed more than the journal keeps: the current state instead, like a new member
                                inbox.Enqueue((p.id, new JObject { ["op"] = "_catchup", ["commit"] = msg["commit"] }));
                                continue;
                            }
                            List<(int seq, string json)> missed; lock (log) missed = log.Where(x => x.seq > from).ToList();
                            foreach (var (_, json) in missed) WriteRaw(p, json);
                            continue;
                        }
                        inbox.Enqueue((p.id, msg));
                    }
                    else
                    {
                        if (op == "_challenge") { Write(p, new JObject { ["op"] = "_hello", ["name"] = myName, ["proof"] = Proof(key, (string)msg["nonce"]), ["parts"] = true }); continue; }
                        if (op == "_welcome")
                        {
                            p.ok = true; p.parts = (bool?)msg["parts"] == true; MyId = (int)msg["id"]; Status = "in the room";
                            inbox.Enqueue((0, new JObject { ["op"] = "_welcome", ["session"] = msg["session"] }));
                            inbox.Enqueue((0, new JObject { ["op"] = "_joined", ["name"] = myName, ["self"] = true }));
                            continue;
                        }
                        if (op == "_denied") { Status = "not let in: " + msg["reason"]; break; }
                        inbox.Enqueue(((int?)msg["_from"] ?? 0, msg));
                    }
                }
            }
            catch { }
            if (IsHost) { lock (peers) peers.Remove(p); if (p.ok) inbox.Enqueue((p.id, new JObject { ["op"] = "_left", ["name"] = p.name })); }
            else if (running) { Status = Status.StartsWith("not let in") ? Status : "lost connection to the host, reconnecting"; if (p.ok) inbox.Enqueue((-1, new JObject { ["op"] = "_lost" })); p.ok = false; }
            try { p.tcp.Close(); } catch { }
        }

        static bool ReadExact(Stream s, byte[] buf, int n)
        {
            int got = 0;
            while (got < n) { int r = s.Read(buf, got, n - got); if (r <= 0) return false; got += r; }
            return true;
        }

        static void Write(Peer p, JObject msg) => WriteRaw(p, msg.ToString(Newtonsoft.Json.Formatting.None));

        static void WriteRaw(Peer p, string json)
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            if (p.parts && bytes.Length > 2 * Chunk)
            {   // in pieces, each written on its own: other messages (game traffic) slip in between
                int id = Interlocked.Increment(ref partId), n = (bytes.Length + Chunk - 1) / Chunk;
                for (int i = 0; i < n; i++)
                {
                    var piece = new JObject { ["op"] = "_part", ["id"] = id, ["i"] = i, ["n"] = n,
                        ["d"] = Convert.ToBase64String(bytes, i * Chunk, Math.Min(Chunk, bytes.Length - i * Chunk)) };
                    Frame(p, Encoding.UTF8.GetBytes(piece.ToString(Newtonsoft.Json.Formatting.None)));
                }
                return;
            }
            Frame(p, bytes);
        }
        // a member that takes nothing for this long (asleep, Wi-Fi gone) is let go — sends run on the main thread and would freeze it;
        // it reconnects and catches up from the journal
        const int SendLimitMs = 10000;
        static void Frame(Peer p, byte[] bytes)
        {
            lock (p.w)
            {
                try { p.stream.Write(BitConverter.GetBytes(bytes.Length), 0, 4); p.stream.Write(bytes, 0, bytes.Length); p.stream.Flush(); }
                catch { try { p.tcp.Close(); } catch { } }   // half a frame may be out: this connection can't go on
            }
        }

        /// A piece of a big message; the whole message once all pieces are here (null until then).
        static byte[] Assemble(Peer p, JObject m)
        {
            int id = (int)m["id"], i = (int)m["i"], n = (int)m["n"];
            if (n <= 0 || n > 1024 || i < 0 || i >= n) return null;
            if (!p.partsIn.TryGetValue(id, out var got)) p.partsIn[id] = got = new byte[n][];
            got[i] = Convert.FromBase64String((string)m["d"]);
            int have = got.Count(x => x != null);
            Expect = (long)n * Chunk; Got = (long)have * Chunk;   // the window shows how much has come
            if (have < n) return null;
            p.partsIn.Remove(id); Expect = Got = 0;
            var whole = new byte[got.Sum(x => x.Length)]; int at = 0;
            foreach (var x in got) { Buffer.BlockCopy(x, 0, whole, at, x.Length); at += x.Length; }
            return whole;
        }

        /// To everyone (host) or to the host (member; the host forwards to the others). except: skip this member.
        public void Send(JObject msg, int except = -1)
        {
            if (IsHost)
            {
                msg["_from"] ??= 0;
                if (!Ephemeral((string)msg["op"]))
                {
                    msg["_seq"] = ++seq;
                    var line = msg.ToString(Newtonsoft.Json.Formatting.None);
                    bool trim;
                    lock (log) { log.Add((seq, line)); trim = log.Count > Keep + Keep / 5; if (trim) log.RemoveRange(0, log.Count - Keep); }
                    // the journal keeps the last Keep edits (it used to grow without end — 50 MB in a day, re-read on every Play)
                    try { if (trim) { List<string> keep; lock (log) keep = log.Select(x => x.json).ToList(); File.WriteAllLines(LogPath, keep); } else File.AppendAllText(LogPath, line + "\n"); } catch { }
                }
                List<Peer> list; lock (peers) list = new List<Peer>(peers);
                foreach (var p in list) if (p.ok && p.id != except) Write(p, msg);
            }
            else if (self != null && self.ok) Write(self, msg);
            else if (!Ephemeral((string)msg["op"]))
            {
                // The host is away right now (reloading scripts): send when it's back.
                var line = msg.ToString(Newtonsoft.Json.Formatting.None);
                pending.Add(line);
                try { File.AppendAllText(PendingPath, line + "\n"); } catch { }
            }
        }

        /// To one member (host).
        public void SendTo(int peer, JObject msg)
        {
            msg["_from"] ??= 0;
            Peer p; lock (peers) p = peers.Find(x => x.id == peer);
            if (p != null) Write(p, msg);
        }

        public IReadOnlyList<(int id, string name)> Peers { get { var l = new List<(int, string)>(); lock (peers) foreach (var p in peers) if (p.ok) l.Add((p.id, p.name)); return l; } }

        /// Main thread (EditorApplication.update): handle incoming messages.
        public void Pump()
        {
            int n = 0;
            while (n++ < 500 && inbox.TryDequeue(out var item))
            {
                var op = (string)item.msg["op"];
                if (op == "_joined") { Joined?.Invoke(item.from, (string)item.msg["name"]); continue; }
                if (op == "_left") { Left?.Invoke(item.from, (string)item.msg["name"]); continue; }
                if (op == "_welcome")
                {
                    // A different host session (it restarted the room): journal from scratch.
                    var s = (string)item.msg["session"];
                    if (s != KnownSession()) { SetKnownSession(s); SetLastSeq(0); }
                    Write(self, new JObject { ["op"] = "_resume", ["seq"] = LastSeq(), ["fresh"] = LastSeq() == 0, ["commit"] = MyCommit() });
                    foreach (var line in pending) WriteRaw(self, line);
                    if (pending.Count > 0) { pending.Clear(); try { File.Delete(PendingPath); } catch { } }
                    continue;
                }
                if (op == "_closed") { Left?.Invoke(-1, null); continue; }
                if (op == "_lost") { Left?.Invoke(-2, null); continue; }
                // The host forwards a member's message to the others (tagged with who sent it).
                if (IsHost && item.from > 0 && !(bool)(item.msg["_private"] ?? false)) { item.msg["_from"] = item.from; Send(item.msg, item.from); }
                try { Message?.Invoke(item.from, item.msg); } catch (Exception e) { FlexLog.LogException(e); }
                if (!IsHost && item.msg["_seq"] != null) SetLastSeq(Math.Max(LastSeq(), (int)item.msg["_seq"]));
            }
        }
    }
}
