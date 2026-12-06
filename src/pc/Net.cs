using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace LanScreen
{
    static class NetUtil
    {
        public static bool IsLan(IPAddress a)
        {
            if (a == null) return false;
            if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
            if (a.AddressFamily != AddressFamily.InterNetwork) return false;
            byte[] b = a.GetAddressBytes();
            if (b[0] == 10) return true;
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
            if (b[0] == 192 && b[1] == 168) return true;
            if (b[0] == 169 && b[1] == 254) return true;
            if (b[0] == 127) return true;
            return false;
        }
    }

    static class Crypto
    {
        static readonly RandomNumberGenerator Rng = RandomNumberGenerator.Create();

        public static byte[] Random(int n)
        {
            var b = new byte[n];
            lock (Rng) Rng.GetBytes(b);
            return b;
        }

        public static byte[] Hmac(byte[] key, string label, params byte[][] parts)
        {
            using (var h = new HMACSHA256(key))
            {
                byte[] l = Encoding.ASCII.GetBytes(label);
                h.TransformBlock(l, 0, l.Length, null, 0);
                foreach (byte[] p in parts) h.TransformBlock(p, 0, p.Length, null, 0);
                h.TransformFinalBlock(new byte[0], 0, 0);
                return h.Hash;
            }
        }

        public static bool ConstEq(byte[] a, int ao, byte[] b, int bo, int len)
        {
            if (a.Length - ao < len || b.Length - bo < len) return false;
            int r = 0;
            for (int i = 0; i < len; i++) r |= a[ao + i] ^ b[bo + i];
            return r == 0;
        }

        public static byte[] FromHex(string s)
        {
            if (s.Length % 2 != 0) throw new FormatException("hex");
            var o = new byte[s.Length / 2];
            for (int i = 0; i < o.Length; i++) o[i] = Convert.ToByte(s.Substring(2 * i, 2), 16);
            return o;
        }

        public static void PutBE16(byte[] b, int o, int v) { b[o] = (byte)(v >> 8); b[o + 1] = (byte)v; }
        public static void PutBE32(byte[] b, int o, uint v) { b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v; }
        public static void PutBE64(byte[] b, int o, ulong v) { for (int i = 7; i >= 0; i--) { b[o + i] = (byte)v; v >>= 8; } }
    }

    sealed class AesCtr
    {
        readonly ICryptoTransform enc;
        byte[] ctr = new byte[0], ks = new byte[0];

        public AesCtr(byte[] key)
        {
            var aes = new AesCryptoServiceProvider();
            aes.Mode = CipherMode.ECB;
            aes.Padding = PaddingMode.None;
            aes.Key = key;
            enc = aes.CreateEncryptor();
        }

        public void Transform(ulong seq, byte[] data, int off, int len)
        {
            int blocks = (len + 15) / 16, n = blocks * 16;
            if (ctr.Length < n) { int cap = Math.Max(n, ctr.Length * 2); ctr = new byte[cap]; ks = new byte[cap]; }
            for (int i = 0; i < blocks; i++)
            {
                Crypto.PutBE64(ctr, i * 16, seq);
                Crypto.PutBE64(ctr, i * 16 + 8, (ulong)i);
            }
            int done = 0;
            while (done < n)
            {
                int k = enc.TransformBlock(ctr, done, n - done, ks, done);
                if (k <= 0) throw new CryptographicException("AES transform failed");
                done += k;
            }
            for (int i = 0; i < len; i++) data[off + i] ^= ks[i];
        }
    }

    sealed class Session
    {
        public const byte T_VIDEO_CONFIG = 1, T_VIDEO_FRAME = 2, T_AUDIO_CONFIG = 3, T_AUDIO_DATA = 4, T_INFO = 5, T_PING = 6;

        readonly Socket sock;
        readonly NetworkStream stream;
        readonly object writeLock = new object();
        readonly AesCtr ctr;
        readonly HMACSHA256 mac;
        readonly byte[] hdr = new byte[12];
        byte[] frame = new byte[1 << 16];
        ulong seq;
        int closed;
        public readonly string Peer;
        public event Action<string> Closed;
        public event Action KeyframeRequested;

        public Session(Socket s, NetworkStream ns, byte[] encKey, byte[] macKey, string peer)
        {
            sock = s;
            stream = ns;
            Peer = peer;
            ctr = new AesCtr(encKey);
            mac = new HMACSHA256(macKey);
        }

        public bool IsClosed { get { return Thread.VolatileRead(ref closed) != 0; } }

        public bool Send(byte type, byte[] body, int off, int len)
        {
            lock (writeLock)
            {
                if (IsClosed) return false;
                int plen = 1 + len, total = 4 + plen + 16;
                if (frame.Length < total) frame = new byte[Math.Max(total, frame.Length * 2)];
                Crypto.PutBE32(frame, 0, (uint)plen);
                frame[4] = type;
                if (len > 0) Buffer.BlockCopy(body, off, frame, 5, len);
                ctr.Transform(seq, frame, 4, plen);
                Crypto.PutBE64(hdr, 0, seq);
                Crypto.PutBE32(hdr, 8, (uint)plen);
                mac.Initialize();
                mac.TransformBlock(hdr, 0, 12, null, 0);
                mac.TransformFinalBlock(frame, 4, plen);
                Buffer.BlockCopy(mac.Hash, 0, frame, 4 + plen, 16);
                seq++;
                try
                {
                    stream.Write(frame, 0, total);
                    return true;
                }
                catch (Exception ex)
                {
                    Close("connection lost: " + ex.Message);
                    return false;
                }
            }
        }

        public void StartReader()
        {
            var t = new Thread(ReadLoop) { IsBackground = true, Name = "session-reader" };
            t.Start();
        }

        void ReadLoop()
        {
            byte[] b = new byte[64];
            try
            {
                while (!IsClosed)
                {
                    int n = stream.Read(b, 0, b.Length);
                    if (n <= 0) { Close("TV closed the connection"); return; }
                    for (int i = 0; i < n; i++)
                    {
                        if (b[i] != 1) continue;
                        Action h = KeyframeRequested;
                        if (h != null) h();
                    }
                }
            }
            catch (Exception) { Close("TV stopped responding"); }
        }

        public void Close(string reason)
        {
            if (Interlocked.Exchange(ref closed, 1) != 0) return;
            try { sock.Shutdown(SocketShutdown.Both); } catch { }
            try { sock.Close(); } catch { }
            Action<string> h = Closed;
            if (h != null) ThreadPool.QueueUserWorkItem(delegate { try { h(reason); } catch { } });
        }
    }

    sealed class StreamServer
    {
        static readonly byte[] Hello = Encoding.ASCII.GetBytes("LSC1");
        readonly int port;
        readonly byte[] key;
        TcpListener listener;
        int pending;
        public event Action<Session> SessionStarted;

        public StreamServer(int port, byte[] key) { this.port = port; this.key = key; }

        public void Start()
        {
            listener = new TcpListener(IPAddress.Any, port);
            listener.Start();
            var t = new Thread(AcceptLoop) { IsBackground = true, Name = "accept" };
            t.Start();
        }

        void AcceptLoop()
        {
            while (true)
            {
                Socket s;
                try { s = listener.AcceptSocket(); }
                catch (Exception ex) { Log.Warn("accept: " + ex.Message); Thread.Sleep(500); continue; }
                var ep = s.RemoteEndPoint as IPEndPoint;
                if (ep == null || !NetUtil.IsLan(ep.Address))
                {
                    Log.Warn("Blocked a connection from outside the LAN: " + (ep == null ? "?" : ep.Address.ToString()) + " / 已封鎖非內網連線");
                    SafeClose(s);
                    continue;
                }
                if (Interlocked.Increment(ref pending) > 4) { Interlocked.Decrement(ref pending); SafeClose(s); continue; }
                Socket sock = s;
                IPEndPoint remote = ep;
                var t = new Thread(delegate()
                {
                    try { Handshake(sock, remote); }
                    finally { Interlocked.Decrement(ref pending); }
                }) { IsBackground = true, Name = "handshake" };
                t.Start();
            }
        }

        void Handshake(Socket s, IPEndPoint ep)
        {
            try
            {
                s.NoDelay = true;
                s.ReceiveTimeout = 5000;
                s.SendTimeout = 5000;
                var ns = new NetworkStream(s, true);
                byte[] h = ReadExact(ns, 20);
                if (!Crypto.ConstEq(h, 0, Hello, 0, 4)) throw new IOException("not a LanScreen client");
                byte[] nc = new byte[16];
                Buffer.BlockCopy(h, 4, nc, 0, 16);
                byte[] nsrv = Crypto.Random(16);
                byte[] reply = new byte[20];
                Buffer.BlockCopy(Hello, 0, reply, 0, 4);
                Buffer.BlockCopy(nsrv, 0, reply, 4, 16);
                ns.Write(reply, 0, 20);

                byte[] hc = ReadExact(ns, 32);
                if (!Crypto.ConstEq(hc, 0, Crypto.Hmac(key, "client-auth", nc, nsrv), 0, 32))
                {
                    Log.Warn("Rejected a device with the wrong key: " + ep.Address + " / 已拒絕金鑰不符的裝置");
                    Thread.Sleep(300);
                    SafeClose(s);
                    return;
                }
                byte[] hs = Crypto.Hmac(key, "server-auth", nc, nsrv);
                ns.Write(hs, 0, 32);
                byte[] encKey = Crypto.Hmac(key, "enc-key", nc, nsrv);
                byte[] macKey = Crypto.Hmac(key, "mac-key", nc, nsrv);

                s.ReceiveTimeout = 8000;
                s.SendTimeout = 5000;
                try { s.SendBufferSize = 256 * 1024; } catch { }
                var session = new Session(s, ns, encKey, macKey, ep.Address.ToString());
                Action<Session> handler = SessionStarted;
                if (handler != null) handler(session); else session.Close("no handler");
            }
            catch (Exception)
            {
                SafeClose(s);
            }
        }

        static byte[] ReadExact(Stream s, int n)
        {
            byte[] b = new byte[n];
            int got = 0;
            while (got < n)
            {
                int r = s.Read(b, got, n - got);
                if (r <= 0) throw new EndOfStreamException();
                got += r;
            }
            return b;
        }

        static void SafeClose(Socket s) { try { s.Close(); } catch { } }
    }

    sealed class DiscoveryServer
    {
        public const int Port = 45679;
        readonly int tcpPort;
        readonly byte[] key;
        UdpClient udp;

        public DiscoveryServer(int tcpPort, byte[] key) { this.tcpPort = tcpPort; this.key = key; }

        public void Start()
        {
            udp = new UdpClient(new IPEndPoint(IPAddress.Any, Port));
            if (Program.IsWindows)
            {
                try { udp.Client.IOControl(-1744830452, new byte[] { 0, 0, 0, 0 }, null); } catch { }
            }
            var t = new Thread(Loop) { IsBackground = true, Name = "discovery" };
            t.Start();
        }

        void Loop()
        {
            byte[] portBytes = new byte[2];
            Crypto.PutBE16(portBytes, 0, tcpPort);
            string machine = Environment.MachineName;
            if (machine.Length > 60) machine = machine.Substring(0, 60);
            byte[] name = Encoding.UTF8.GetBytes(machine);
            while (true)
            {
                try
                {
                    IPEndPoint ep = null;
                    byte[] d = udp.Receive(ref ep);
                    if (ep == null || !NetUtil.IsLan(ep.Address)) continue;
                    if (d.Length != 36 || d[0] != 'L' || d[1] != 'S' || d[2] != 'C' || d[3] != 'Q') continue;
                    byte[] nonce = new byte[16];
                    Buffer.BlockCopy(d, 4, nonce, 0, 16);
                    if (!Crypto.ConstEq(d, 20, Crypto.Hmac(key, "disc-req", nonce), 0, 16)) continue;
                    byte[] tag = Crypto.Hmac(key, "disc-resp", nonce, portBytes);
                    byte[] reply = new byte[22 + name.Length];
                    reply[0] = (byte)'L'; reply[1] = (byte)'S'; reply[2] = (byte)'C'; reply[3] = (byte)'R';
                    reply[4] = portBytes[0]; reply[5] = portBytes[1];
                    Buffer.BlockCopy(tag, 0, reply, 6, 16);
                    Buffer.BlockCopy(name, 0, reply, 22, name.Length);
                    udp.Send(reply, reply.Length, ep);
                }
                catch (SocketException) { Thread.Sleep(10); }
                catch (Exception ex) { Log.Warn("discovery: " + ex.Message); Thread.Sleep(200); }
            }
        }
    }
}
