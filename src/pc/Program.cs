using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace LanScreen
{
    static class Log
    {
        static readonly object Gate = new object();
        public static void Info(string m) { Write(m, ConsoleColor.Gray); }
        public static void Good(string m) { Write(m, ConsoleColor.Green); }
        public static void Warn(string m) { Write(m, ConsoleColor.Yellow); }
        public static void Error(string m) { Write(m, ConsoleColor.Red); }

        static void Write(string m, ConsoleColor c)
        {
            lock (Gate)
            {
                try
                {
                    ConsoleColor old = Console.ForegroundColor;
                    Console.ForegroundColor = c;
                    Console.WriteLine(DateTime.Now.ToString("HH:mm:ss") + "  " + m);
                    Console.ForegroundColor = old;
                }
                catch { }
            }
        }
    }

    sealed class Config
    {
        public int Port = 45678;
        public int Fps = 60;
        public int BitrateMbps = 20;
        public int MaxHeight = 1080;
        public int Monitor = 0;
        public string Encoder = "auto";
        public bool Audio = true;
        public bool MutePc = true;
        public string Ffmpeg = "";
        public string TestSource = "";

        public static Config Load(string path)
        {
            var c = new Config();
            if (!File.Exists(path)) return c;
            foreach (string raw in File.ReadAllLines(path, Encoding.UTF8))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == '#' || line[0] == ';' || line[0] == '[') continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string k = line.Substring(0, eq).Trim().ToLowerInvariant();
                string v = line.Substring(eq + 1).Trim();
                switch (k)
                {
                    case "port": c.Port = Int(v, c.Port, 1024, 65535); break;
                    case "fps": c.Fps = Int(v, c.Fps, 10, 240); break;
                    case "bitrate_mbps": c.BitrateMbps = Int(v, c.BitrateMbps, 2, 200); break;
                    case "max_height": c.MaxHeight = Int(v, c.MaxHeight, 360, 4320); break;
                    case "monitor": c.Monitor = Int(v, c.Monitor, 0, 15); break;
                    case "encoder": c.Encoder = v.ToLowerInvariant(); break;
                    case "audio": c.Audio = Bool(v, c.Audio); break;
                    case "mute_pc": c.MutePc = Bool(v, c.MutePc); break;
                    case "ffmpeg": c.Ffmpeg = v.Trim('"'); break;
                }
            }
            return c;
        }

        static int Int(string s, int def, int min, int max)
        {
            int v;
            if (!int.TryParse(s, out v)) return def;
            return Math.Max(min, Math.Min(max, v));
        }

        static bool Bool(string s, bool def)
        {
            s = s.ToLowerInvariant();
            if (s == "1" || s == "true" || s == "yes" || s == "on") return true;
            if (s == "0" || s == "false" || s == "no" || s == "off") return false;
            return def;
        }
    }

    static class Program
    {
        public static Config Cfg;
        public static byte[] Key;
        public static string FfmpegPath;
        public static string EncoderName;
        public static readonly bool IsWindows = Environment.OSVersion.Platform == PlatformID.Win32NT;

        static readonly object SessionGate = new object();
        static Session current;

        static int Main(string[] args)
        {
            try { Console.OutputEncoding = new UTF8Encoding(false); } catch { }
            try { Console.Title = "LanScreen Server"; } catch { }
            if (IsWindows) WinTweaks.Apply();
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            Console.WriteLine();
            Console.WriteLine("  LanScreen Server  |  電腦畫面串流（電腦端）");
            Console.WriteLine("  Close this window to stop.  關閉此視窗即停止。");
            Console.WriteLine();

            Cfg = Config.Load(Path.Combine(baseDir, "config.ini"));
            foreach (string a in args)
            {
                if (a == "--test") Cfg.TestSource = "testsrc2";
                else if (a == "--no-audio") Cfg.Audio = false;
            }

            Key = LoadKey(Path.Combine(baseDir, "secret.key"));
            if (Key == null) return Fatal("secret.key not found or invalid. Run BUILD.bat first. / 找不到 secret.key，請先執行 BUILD.bat");

            FfmpegPath = FindFfmpeg(baseDir);
            if (FfmpegPath == null) return Fatal("ffmpeg not found (tools\\ffmpeg\\ffmpeg.exe). Run BUILD.bat first. / 找不到 ffmpeg，請先執行 BUILD.bat");

            Cleanup.Install();
            try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.AboveNormal; } catch { }

            Log.Info("Detecting video encoder... / 偵測編碼器中...");
            EncoderName = EncoderDetector.Detect(FfmpegPath, Cfg);

            var server = new StreamServer(Cfg.Port, Key);
            server.SessionStarted += OnSession;
            try { server.Start(); }
            catch (SocketException ex)
            {
                return Fatal("Cannot listen on TCP port " + Cfg.Port + " (" + ex.Message + "). Is LanScreenServer already running? / 連接埠被佔用，可能已開了另一個 LanScreenServer");
            }
            var discovery = new DiscoveryServer(Cfg.Port, Key);
            try { discovery.Start(); }
            catch (SocketException ex)
            {
                Log.Warn("Auto-discovery disabled (UDP " + DiscoveryServer.Port + ": " + ex.Message + "). Type the PC IP on the TV instead. / 自動搜尋無法啟用，請在電視手動輸入 IP");
            }

            PrintAddresses();
            Log.Info("Settings / 設定: " + Cfg.Fps + " fps, " + Cfg.BitrateMbps + " Mbps, max " + Cfg.MaxHeight + "p, audio=" + (Cfg.Audio ? "on" : "off") + ", mute_pc=" + (Cfg.MutePc ? "on" : "off"));
            Log.Good("Ready. Open \"電腦畫面\" on your Android TV. / 準備就緒，請在電視開啟「電腦畫面」");
            Thread.Sleep(Timeout.Infinite);
            return 0;
        }

        static int Fatal(string msg)
        {
            Log.Error(msg);
            Console.WriteLine("Press Enter to exit. / 按 Enter 結束");
            try { Console.ReadLine(); } catch { }
            return 1;
        }

        static byte[] LoadKey(string path)
        {
            try
            {
                string hex = File.ReadAllText(path).Trim();
                if (hex.Length != 64) return null;
                return Crypto.FromHex(hex);
            }
            catch { return null; }
        }

        static string FindFfmpeg(string baseDir)
        {
            var candidates = new List<string>();
            if (Cfg.Ffmpeg.Length > 0) candidates.Add(Path.IsPathRooted(Cfg.Ffmpeg) ? Cfg.Ffmpeg : Path.Combine(baseDir, Cfg.Ffmpeg));
            candidates.Add(Path.Combine(baseDir, "tools", "ffmpeg", "ffmpeg.exe"));
            candidates.Add(Path.Combine(baseDir, "ffmpeg.exe"));
            foreach (string c in candidates) if (File.Exists(c)) return c;
            string path = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (string dir in path.Split(Path.PathSeparator))
            {
                try
                {
                    string d = dir.Trim().Trim('"');
                    if (d.Length == 0) continue;
                    foreach (string name in new[] { "ffmpeg.exe", "ffmpeg" })
                    {
                        string f = Path.Combine(d, name);
                        if (File.Exists(f)) return f;
                    }
                }
                catch { }
            }
            return null;
        }

        static void OnSession(Session s)
        {
            Session old;
            lock (SessionGate) { old = current; current = s; }
            if (old != null) old.Close("replaced by a new connection");
            Log.Good("TV connected: " + s.Peer + " / 電視已連線");

            var video = new VideoPipeline(FfmpegPath, EncoderName, Cfg, s);
            LoopbackAudio audio = null;
            TestTone tone = null;
            if (Cfg.Audio)
            {
                if (Cfg.TestSource.Length > 0) tone = new TestTone(s);
                else if (IsWindows) audio = new LoopbackAudio(s, Cfg.MutePc);
            }
            s.Closed += delegate(string reason)
            {
                video.Stop();
                if (audio != null) audio.Stop();
                if (tone != null) tone.Stop();
                Log.Info("TV disconnected (" + reason + ") / 電視已中斷");
                lock (SessionGate) { if (current == s) current = null; }
            };
            s.KeyframeRequested += video.RequestRestart;
            byte[] info = Encoding.UTF8.GetBytes(EncoderName + " · " + Cfg.Fps + " fps · " + Cfg.BitrateMbps + " Mbps");
            s.Send(Session.T_INFO, info, 0, info.Length);
            s.StartReader();
            video.Start();
            if (audio != null) audio.Start();
            if (tone != null) tone.Start();
        }

        static void PrintAddresses()
        {
            var list = new List<string>();
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    foreach (UnicastIPAddressInformation ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        IPAddress a = ua.Address;
                        if (a.AddressFamily == AddressFamily.InterNetwork && NetUtil.IsLan(a) && !IPAddress.IsLoopback(a))
                            list.Add(a + "   (" + ni.Name + ")");
                    }
                }
            }
            catch { }
            if (list.Count == 0) Log.Warn("No LAN IPv4 address found. / 找不到內網 IP");
            foreach (string a in list) Log.Info("This PC's LAN IP / 本機內網 IP: " + a);
        }
    }

    static class WinTweaks
    {
        [DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int which);
        [DllImport("kernel32.dll")] static extern bool GetConsoleMode(IntPtr h, out uint mode);
        [DllImport("kernel32.dll")] static extern bool SetConsoleMode(IntPtr h, uint mode);
        [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);

        public static void Apply()
        {
            try
            {
                IntPtr h = GetStdHandle(-10);
                uint mode;
                if (GetConsoleMode(h, out mode)) SetConsoleMode(h, (mode & ~0x0040u) | 0x0080u);
            }
            catch { }
            try { timeBeginPeriod(1); } catch { }
        }
    }

    static class Cleanup
    {
        delegate bool CtrlHandler(int ctrlType);
        [DllImport("kernel32.dll")] static extern bool SetConsoleCtrlHandler(CtrlHandler handler, bool add);
        static CtrlHandler handler;
        static int done;

        public static void Install()
        {
            AppDomain.CurrentDomain.ProcessExit += delegate { Run(); };
            if (!Program.IsWindows) return;
            handler = delegate(int type) { Run(); return false; };
            try { SetConsoleCtrlHandler(handler, true); } catch { }
        }

        public static void Run()
        {
            if (Interlocked.Exchange(ref done, 1) != 0) return;
            try { MuteHelper.RestoreAll(); } catch { }
            try { ProcessTracker.KillAll(); } catch { }
        }
    }

    static class ProcessTracker
    {
        static readonly object Gate = new object();
        static readonly List<Process> procs = new List<Process>();

        public static void Add(Process p)
        {
            lock (Gate)
            {
                procs.RemoveAll(delegate(Process x) { try { return x.HasExited; } catch { return true; } });
                procs.Add(p);
            }
            if (Program.IsWindows) Job.Assign(p);
        }

        public static void KillAll()
        {
            lock (Gate)
            {
                foreach (Process p in procs) { try { if (!p.HasExited) p.Kill(); } catch { } }
                procs.Clear();
            }
        }
    }

    static class Job
    {
        [StructLayout(LayoutKind.Sequential)]
        struct BasicLimit
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct IoCounters { public ulong R1, R2, R3, R4, R5, R6; }

        [StructLayout(LayoutKind.Sequential)]
        struct ExtendedLimit
        {
            public BasicLimit Basic;
            public IoCounters Io;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateJobObject(IntPtr attrs, string name);
        [DllImport("kernel32.dll")] static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref ExtendedLimit info, int size);
        [DllImport("kernel32.dll")] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        static readonly object Gate = new object();
        static IntPtr handle = IntPtr.Zero;

        public static void Assign(Process p)
        {
            try
            {
                lock (Gate)
                {
                    if (handle == IntPtr.Zero)
                    {
                        IntPtr h = CreateJobObject(IntPtr.Zero, null);
                        if (h == IntPtr.Zero) return;
                        var info = new ExtendedLimit();
                        info.Basic.LimitFlags = 0x2000;
                        if (!SetInformationJobObject(h, 9, ref info, Marshal.SizeOf(typeof(ExtendedLimit)))) return;
                        handle = h;
                    }
                }
                AssignProcessToJobObject(handle, p.Handle);
            }
            catch { }
        }
    }
}
