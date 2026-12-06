using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace LanScreen
{
    static class EncoderDetector
    {
        static readonly string[] Known = { "h264_nvenc", "h264_qsv", "h264_amf", "h264_mf", "libx264" };

        public static string Detect(string ffmpeg, Config cfg)
        {
            string[] order = Array.IndexOf(Known, cfg.Encoder) >= 0 ? new[] { cfg.Encoder, "libx264" } : Known;
            foreach (string e in order)
            {
                string args = "-hide_banner -loglevel error -nostdin -f lavfi -i color=c=black:s=1280x720:r=30 -frames:v 20 -vf format=nv12 "
                              + EncoderArgs(e, cfg) + " -f null -";
                if (Run(ffmpeg, args, 20000))
                {
                    Log.Good("Video encoder / 編碼器: " + e + Describe(e));
                    return e;
                }
                Log.Info("  " + e + ": not available / 不可用");
            }
            Log.Warn("No encoder passed the self-test; trying libx264 anyway.");
            return "libx264";
        }

        static string Describe(string e)
        {
            switch (e)
            {
                case "h264_nvenc": return "  (NVIDIA GPU)";
                case "h264_qsv": return "  (Intel GPU)";
                case "h264_amf": return "  (AMD GPU)";
                case "h264_mf": return "  (GPU via Windows Media Foundation)";
                default: return "  (CPU)";
            }
        }

        public static string EncoderArgs(string enc, Config cfg)
        {
            int kb = cfg.BitrateMbps * 1000;
            string rate = "-b:v " + kb + "k -maxrate " + kb + "k -bufsize " + (kb / 4) + "k";
            string gop = " -g " + (cfg.Fps * 10) + " -bf 0";
            switch (enc)
            {
                case "h264_nvenc": return "-c:v h264_nvenc -preset p4 -tune ull -zerolatency 1 -delay 0 -rc cbr " + rate + gop + " -profile:v high";
                case "h264_qsv": return "-c:v h264_qsv -preset faster -async_depth 1 " + rate + gop + " -profile:v high";
                case "h264_amf": return "-c:v h264_amf -usage ultralowlatency -quality balanced -rc cbr " + rate + gop + " -profile:v high";
                case "h264_mf": return "-c:v h264_mf -hw_encoding 1 -scenario display_remoting -rate_control cbr -b:v " + kb + "k" + gop;
                default: return "-c:v libx264 -preset superfast -tune zerolatency " + rate + gop + " -profile:v high";
            }
        }

        static bool Run(string exe, string args, int timeoutMs)
        {
            try
            {
                var psi = new ProcessStartInfo(exe, args)
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true
                };
                using (Process p = Process.Start(psi))
                {
                    p.OutputDataReceived += delegate { };
                    p.ErrorDataReceived += delegate { };
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } return false; }
                    p.WaitForExit();
                    return p.ExitCode == 0;
                }
            }
            catch { return false; }
        }
    }

    sealed class ByteBuilder
    {
        public byte[] Data = new byte[1 << 16];
        public int Length;

        public void Reset() { Length = 0; }

        void Ensure(int extra)
        {
            if (Length + extra <= Data.Length) return;
            var nb = new byte[Math.Max(Data.Length * 2, Length + extra)];
            Buffer.BlockCopy(Data, 0, nb, 0, Length);
            Data = nb;
        }

        public void Add(byte b) { Ensure(1); Data[Length++] = b; }
        public void Add(byte[] src) { Add(src, 0, src.Length); }
        public void Add(byte[] src, int off, int n) { Ensure(n); Buffer.BlockCopy(src, off, Data, Length, n); Length += n; }
        public void AddBE32(uint v) { Ensure(4); Crypto.PutBE32(Data, Length, v); Length += 4; }
        public void AddStartCode() { Ensure(4); Data[Length] = 0; Data[Length + 1] = 0; Data[Length + 2] = 0; Data[Length + 3] = 1; Length += 4; }
    }

    sealed class VideoPipeline
    {
        static volatile bool ddaWorked;

        readonly string ffmpeg, encoder;
        readonly Config cfg;
        readonly Session session;
        readonly ByteBuilder bb = new ByteBuilder();
        volatile bool stopped, restartRequested;
        volatile Process proc;
        int lastRestartTick = Environment.TickCount - 100000;
        bool useGdi, currentIsDda;
        int framesThisRun;
        byte[] sps, pps;
        int nalLen = 4;

        public VideoPipeline(string ffmpeg, string encoder, Config cfg, Session session)
        {
            this.ffmpeg = ffmpeg;
            this.encoder = encoder;
            this.cfg = cfg;
            this.session = session;
        }

        public void Start()
        {
            var t = new Thread(Run) { IsBackground = true, Name = "video", Priority = ThreadPriority.AboveNormal };
            t.Start();
        }

        public void Stop()
        {
            stopped = true;
            KillProc();
        }

        public void RequestRestart()
        {
            int now = Environment.TickCount;
            if (unchecked(now - lastRestartTick) < 2000) return;
            lastRestartTick = now;
            Log.Info("TV asked for a fresh key frame; restarting the encoder. / 電視要求重新同步畫面");
            restartRequested = true;
            KillProc();
        }

        void KillProc()
        {
            Process p = proc;
            if (p == null) return;
            try { if (!p.HasExited) p.Kill(); } catch { }
        }

        void Run()
        {
            while (!stopped && !session.IsClosed)
            {
                bool dda = cfg.TestSource.Length == 0 && Program.IsWindows && !useGdi;
                currentIsDda = dda;
                framesThisRun = 0;
                restartRequested = false;
                sps = null;
                pps = null;
                int started = Environment.TickCount;
                string err = null;
                try { RunOnce(BuildArgs(dda)); }
                catch (Exception ex) { err = ex.Message; }
                if (stopped || session.IsClosed) break;
                if (restartRequested) continue;
                int ranMs = unchecked(Environment.TickCount - started);
                if (dda && framesThisRun == 0 && !ddaWorked && ranMs < 10000)
                {
                    useGdi = true;
                    Log.Warn("Desktop Duplication is not available; using GDI capture (slower). / 改用 GDI 擷取（較慢）");
                    continue;
                }
                Log.Warn("Encoder stopped" + (err != null ? " (" + err + ")" : "") + "; restarting... / 編碼器停止，重新啟動中");
                Thread.Sleep(1000);
            }
            KillProc();
        }

        string BuildArgs(bool dda)
        {
            var sb = new StringBuilder("-hide_banner -loglevel error -nostdin ");
            string scale = "scale=w=-2:h=trunc(min(ih\\," + cfg.MaxHeight + ")/2)*2:flags=bicubic:out_color_matrix=bt709:out_range=tv,format=nv12";
            if (cfg.TestSource.Length > 0)
            {
                sb.Append("-re -f lavfi -i " + cfg.TestSource + "=size=1920x1080:rate=" + cfg.Fps + " ");
                sb.Append("-vf \"" + scale + "\" ");
            }
            else if (dda)
            {
                sb.Append("-f lavfi -i ddagrab=output_idx=" + cfg.Monitor + ":framerate=" + cfg.Fps + ":draw_mouse=1 ");
                sb.Append("-vf \"hwdownload,format=bgra," + scale + "\" ");
            }
            else
            {
                sb.Append("-f gdigrab -framerate " + cfg.Fps + " -draw_mouse 1 -i desktop ");
                sb.Append("-vf \"" + scale + "\" ");
            }
            sb.Append(EncoderDetector.EncoderArgs(encoder, cfg));
            sb.Append(" -colorspace bt709 -color_primaries bt709 -color_trc bt709 -color_range tv");
            sb.Append(" -an -flush_packets 1 -f flv -flvflags no_duration_filesize pipe:1");
            return sb.ToString();
        }

        void RunOnce(string args)
        {
            var psi = new ProcessStartInfo(ffmpeg, args)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true
            };
            Process p = Process.Start(psi);
            proc = p;
            ProcessTracker.Add(p);
            try
            {
                try { p.PriorityClass = ProcessPriorityClass.AboveNormal; } catch { }
                p.ErrorDataReceived += delegate(object o, DataReceivedEventArgs e)
                {
                    if (!string.IsNullOrEmpty(e.Data) && !stopped && !restartRequested) Log.Warn("[ffmpeg] " + e.Data);
                };
                p.BeginErrorReadLine();
                if (stopped || session.IsClosed) return;
                ParseFlv(p.StandardOutput.BaseStream);
            }
            finally
            {
                try { if (!p.HasExited) p.Kill(); } catch { }
                try { p.WaitForExit(3000); } catch { }
                proc = null;
            }
        }

        void ParseFlv(Stream s)
        {
            byte[] h = new byte[11];
            if (!ReadExact(s, h, 9)) return;
            if (h[0] != 'F' || h[1] != 'L' || h[2] != 'V') throw new IOException("ffmpeg did not produce FLV");
            int dataOffset = (h[5] << 24) | (h[6] << 16) | (h[7] << 8) | h[8];
            if (dataOffset < 9 || !Skip(s, dataOffset - 9 + 4)) return;
            byte[] data = new byte[1 << 20];
            while (!stopped && !session.IsClosed)
            {
                if (!ReadExact(s, h, 11)) return;
                int type = h[0] & 0x1F;
                int size = (h[1] << 16) | (h[2] << 8) | h[3];
                uint ts = (uint)((h[4] << 16) | (h[5] << 8) | h[6] | (h[7] << 24));
                if (size > 64 * 1024 * 1024) throw new IOException("bad FLV tag");
                if (data.Length < size) data = new byte[Math.Max(size, data.Length * 2)];
                if (!ReadExact(s, data, size)) return;
                if (!Skip(s, 4)) return;
                if (type == 9) OnVideoTag(data, size, ts);
            }
        }

        void OnVideoTag(byte[] d, int size, uint ts)
        {
            if (size < 1) return;
            int b0 = d[0];
            if ((b0 & 0x80) == 0)
            {
                if ((b0 & 0x0F) != 7 || size < 5) return;
                bool key = ((b0 >> 4) & 0x0F) == 1;
                if (d[1] == 0) OnConfig(d, 5, size);
                else if (d[1] == 1) OnFrame(d, 5, size, key, ts);
            }
            else
            {
                if (size < 5 || d[1] != 'a' || d[2] != 'v' || d[3] != 'c' || d[4] != '1') return;
                bool key = ((b0 >> 4) & 0x07) == 1;
                int pt = b0 & 0x0F;
                if (pt == 0) OnConfig(d, 5, size);
                else if (pt == 1) OnFrame(d, 8, size, key, ts);
                else if (pt == 3) OnFrame(d, 5, size, key, ts);
            }
        }

        void OnConfig(byte[] d, int p, int end)
        {
            if (end - p < 7) return;
            nalLen = (d[p + 4] & 3) + 1;
            int numSps = d[p + 5] & 0x1F;
            p += 6;
            byte[] newSps = null, newPps = null;
            for (int i = 0; i < numSps; i++)
            {
                if (p + 2 > end) return;
                int l = (d[p] << 8) | d[p + 1];
                p += 2;
                if (p + l > end) return;
                if (newSps == null) newSps = Slice(d, p, l);
                p += l;
            }
            if (p + 1 > end) return;
            int numPps = d[p++];
            for (int i = 0; i < numPps; i++)
            {
                if (p + 2 > end) return;
                int l = (d[p] << 8) | d[p + 1];
                p += 2;
                if (p + l > end) return;
                if (newPps == null) newPps = Slice(d, p, l);
                p += l;
            }
            if (newSps == null || newPps == null) return;
            sps = newSps;
            pps = newPps;
            var body = new byte[4 + sps.Length + pps.Length];
            Crypto.PutBE16(body, 0, sps.Length);
            Buffer.BlockCopy(sps, 0, body, 2, sps.Length);
            Crypto.PutBE16(body, 2 + sps.Length, pps.Length);
            Buffer.BlockCopy(pps, 0, body, 4 + sps.Length, pps.Length);
            session.Send(Session.T_VIDEO_CONFIG, body, 0, body.Length);
        }

        void OnFrame(byte[] d, int p, int end, bool key, uint ts)
        {
            if (sps == null) return;
            bool inlineSps = false;
            for (int q = p; q + nalLen <= end; )
            {
                int n = 0;
                for (int i = 0; i < nalLen; i++) n = (n << 8) | d[q + i];
                q += nalLen;
                if (n <= 0 || q + n > end) break;
                if ((d[q] & 0x1F) == 7) inlineSps = true;
                q += n;
            }
            bb.Reset();
            bb.Add((byte)(key ? 1 : 0));
            bb.AddBE32(ts);
            if (key && !inlineSps)
            {
                bb.AddStartCode(); bb.Add(sps);
                bb.AddStartCode(); bb.Add(pps);
            }
            while (p + nalLen <= end)
            {
                int n = 0;
                for (int i = 0; i < nalLen; i++) n = (n << 8) | d[p + i];
                p += nalLen;
                if (n <= 0 || p + n > end) break;
                if ((d[p] & 0x1F) != 9) { bb.AddStartCode(); bb.Add(d, p, n); }
                p += n;
            }
            if (currentIsDda && framesThisRun == 0) ddaWorked = true;
            framesThisRun++;
            session.Send(Session.T_VIDEO_FRAME, bb.Data, 0, bb.Length);
        }

        static byte[] Slice(byte[] d, int off, int len)
        {
            var r = new byte[len];
            Buffer.BlockCopy(d, off, r, 0, len);
            return r;
        }

        static bool ReadExact(Stream s, byte[] b, int n)
        {
            int got = 0;
            while (got < n)
            {
                int r = s.Read(b, got, n - got);
                if (r <= 0) return false;
                got += r;
            }
            return true;
        }

        static bool Skip(Stream s, int n)
        {
            byte[] tmp = new byte[4096];
            while (n > 0)
            {
                int r = s.Read(tmp, 0, Math.Min(n, tmp.Length));
                if (r <= 0) return false;
                n -= r;
            }
            return true;
        }
    }
}
