using System;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace FlexLab.Live
{
    /// A WebSocket connection as a plain Stream (binary frames), so LiveNet's length-prefixed messages run over it unchanged.
    /// Used for rooms over the internet: guest → wss://<code>.trycloudflare.com → Cloudflare quick tunnel → the host's port.
    /// Client side masks what it sends (RFC 6455); server side unmasks. Ping is answered, close ends the stream.
    public class WsStream : Stream
    {
        readonly Stream s; readonly bool client; readonly object w = new();
        long left; byte[] mask; int maskAt; bool masked;
        readonly Random rnd = new();

        WsStream(Stream inner, bool isClient) { s = inner; client = isClient; }

        /// Guest: TLS to host:443, HTTP upgrade, then frames.
        public static WsStream Connect(string host, out TcpClient tcp, int timeoutMs = 15000)
        {
            tcp = new TcpClient { NoDelay = true, ReceiveTimeout = 0, SendTimeout = timeoutMs };
            // a brand-new room link may not be in this computer's DNS yet (and "not found" gets cached): ask Cloudflare's DNS directly then
            System.Net.IPAddress ip = null;
            try { System.Net.Dns.GetHostAddresses(host); } catch { ip = Doh(host); }
            var ar = ip != null ? tcp.BeginConnect(ip, 443, null, null) : tcp.BeginConnect(host, 443, null, null);
            if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) { tcp.Close(); throw new IOException("no answer from " + host); }
            tcp.EndConnect(ar);
            var ssl = new SslStream(tcp.GetStream(), false);
            ssl.AuthenticateAsClient(host);
            var key = Convert.ToBase64String(Guid.NewGuid().ToByteArray());
            var req = $"GET /flexlab HTTP/1.1\r\nHost: {host}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: {key}\r\nSec-WebSocket-Version: 13\r\n\r\n";
            var b = Encoding.ASCII.GetBytes(req); ssl.Write(b, 0, b.Length); ssl.Flush();
            var head = ReadHead(ssl);
            if (!head.StartsWith("HTTP/1.1 101")) throw new IOException("the room link didn't answer as a FlexLab room: " + head.Split('\n')[0].Trim());
            return new WsStream(ssl, true);
        }

        /// DNS over HTTPS (1.1.1.1): the A record of host, or null.
        static System.Net.IPAddress Doh(string host)
        {
            try
            {
                using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(8) };
                var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, "https://1.1.1.1/dns-query?type=A&name=" + Uri.EscapeDataString(host));
                req.Headers.Accept.ParseAdd("application/dns-json");
                var json = Newtonsoft.Json.Linq.JObject.Parse(http.SendAsync(req).GetAwaiter().GetResult().Content.ReadAsStringAsync().GetAwaiter().GetResult());
                foreach (var a in json["Answer"] ?? new Newtonsoft.Json.Linq.JArray())
                    if ((int)a["type"] == 1 && System.Net.IPAddress.TryParse((string)a["data"], out var ip)) return ip;
            }
            catch { }
            return null;
        }

        /// Host: the HTTP upgrade request was already seen on this socket; answer it and return the framed stream.
        public static WsStream Accept(Stream raw)
        {
            var head = ReadHead(raw);
            string key = null;
            foreach (var line in head.Split('\n'))
                if (line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase)) key = line.Substring(18).Trim();
            if (key == null) throw new IOException("not a WebSocket request");
            using var sha = SHA1.Create();
            var accept = Convert.ToBase64String(sha.ComputeHash(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            var resp = Encoding.ASCII.GetBytes($"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n");
            raw.Write(resp, 0, resp.Length); raw.Flush();
            return new WsStream(raw, false);
        }

        static string ReadHead(Stream st)
        {
            var sb = new StringBuilder();
            int b;
            while ((b = st.ReadByte()) >= 0)
            {
                sb.Append((char)b);
                if (sb.Length >= 4 && sb[sb.Length - 1] == '\n' && sb[sb.Length - 2] == '\r' && sb[sb.Length - 3] == '\n' && sb[sb.Length - 4] == '\r') break;
                if (sb.Length > 16384) throw new IOException("header too long");
            }
            return sb.ToString();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            while (left == 0)
            {
                // next frame header
                int b0 = s.ReadByte(), b1 = s.ReadByte();
                if (b0 < 0 || b1 < 0) return 0;
                int op = b0 & 0x0F; masked = (b1 & 0x80) != 0;
                long len = b1 & 0x7F;
                if (len == 126) len = (ReadOne() << 8) | ReadOne();
                else if (len == 127) { len = 0; for (int i = 0; i < 8; i++) len = (len << 8) | ReadOne(); }
                mask = null; maskAt = 0;
                if (masked) { mask = new byte[4]; Exactly(mask, 4); }
                if (op == 0x8) { try { Send(0x8, Array.Empty<byte>(), 0, 0); } catch { } return 0; }   // close
                if (op == 0x9 || op == 0xA)
                {   // ping → pong (payload back); pong → ignore
                    var pl = new byte[len]; Exactly(pl, (int)len); Unmask(pl, 0, (int)len);
                    if (op == 0x9) Send(0xA, pl, 0, pl.Length);
                    continue;
                }
                left = len;
            }
            int n = s.Read(buffer, offset, (int)Math.Min(count, left));
            if (n <= 0) return 0;
            Unmask(buffer, offset, n);
            left -= n;
            return n;
        }

        long ReadOne() { int b = s.ReadByte(); if (b < 0) throw new IOException("closed"); return b; }
        void Exactly(byte[] buf, int n) { int got = 0; while (got < n) { int r = s.Read(buf, got, n - got); if (r <= 0) throw new IOException("closed"); got += r; } }
        void Unmask(byte[] buf, int off, int n) { if (mask == null) return; for (int i = 0; i < n; i++) buf[off + i] ^= mask[maskAt++ & 3]; }

        public override void Write(byte[] buffer, int offset, int count) => Send(0x2, buffer, offset, count);

        void Send(int op, byte[] data, int off, int n)
        {
            var head = new byte[14]; int h = 0;
            head[h++] = (byte)(0x80 | op);
            byte m = client ? (byte)0x80 : (byte)0;
            if (n < 126) head[h++] = (byte)(m | n);
            else if (n <= 0xFFFF) { head[h++] = (byte)(m | 126); head[h++] = (byte)(n >> 8); head[h++] = (byte)n; }
            else { head[h++] = (byte)(m | 127); for (int i = 7; i >= 0; i--) head[h++] = (byte)((long)n >> (8 * i)); }
            byte[] payload = data; int po = off;
            if (client)
            {
                var k = new byte[4]; lock (rnd) rnd.NextBytes(k);
                Array.Copy(k, 0, head, h, 4); h += 4;
                payload = new byte[n]; po = 0;
                for (int i = 0; i < n; i++) payload[i] = (byte)(data[off + i] ^ k[i & 3]);
            }
            lock (w) { s.Write(head, 0, h); s.Write(payload, po, n); s.Flush(); }
        }

        public override void Flush() { lock (w) s.Flush(); }
        protected override void Dispose(bool disposing) { if (disposing) try { s.Dispose(); } catch { } base.Dispose(disposing); }
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
