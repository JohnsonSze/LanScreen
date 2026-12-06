using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace LanScreen
{
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    class MMDeviceEnumeratorCom { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr client);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        [PreserveSig] int OpenPropertyStore(int access, out IntPtr store);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out int state);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr sessionGuid);
        [PreserveSig] int GetBufferSize(out uint frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint padding);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr handle);
        [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
        [PreserveSig] int ReleaseBuffer(uint frames);
        [PreserveSig] int GetNextPacketSize(out uint frames);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int GetChannelCount(out uint count);
        [PreserveSig] int SetMasterVolumeLevel(float levelDb, ref Guid context);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid context);
        [PreserveSig] int GetMasterVolumeLevel(out float levelDb);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(uint channel, float levelDb, ref Guid context);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float level, ref Guid context);
        [PreserveSig] int GetChannelVolumeLevel(uint channel, out float levelDb);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid context);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
        [PreserveSig] int GetVolumeStepInfo(out uint step, out uint stepCount);
        [PreserveSig] int VolumeStepUp(ref Guid context);
        [PreserveSig] int VolumeStepDown(ref Guid context);
        [PreserveSig] int QueryHardwareSupport(out uint mask);
        [PreserveSig] int GetVolumeRange(out float min, out float max, out float increment);
    }

    static class Wasapi
    {
        public const int CLSCTX_ALL = 23;
        public const int AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
        public const uint AUDCLNT_BUFFERFLAGS_SILENT = 2;
        public static readonly Guid IID_IAudioClient = new Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
        public static readonly Guid IID_IAudioCaptureClient = new Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317");
        public static readonly Guid IID_IAudioEndpointVolume = new Guid("5CDF2C82-841E-4546-9722-0CF74078229A");

        public static void Check(int hr, string what)
        {
            if (hr < 0) throw new COMException(what + " failed (0x" + hr.ToString("X8") + ")", hr);
        }

        public static void Release(object o)
        {
            if (o == null) return;
            try { Marshal.ReleaseComObject(o); } catch { }
        }

        public static string DefaultRenderId(IMMDeviceEnumerator en)
        {
            IMMDevice d;
            if (en.GetDefaultAudioEndpoint(0, 1, out d) < 0 || d == null) return null;
            try
            {
                string id;
                return d.GetId(out id) < 0 ? null : id;
            }
            finally { Release(d); }
        }
    }

    sealed class WaveFmt
    {
        static readonly Guid SubFloat = new Guid("00000003-0000-0010-8000-00aa00389b71");
        static readonly Guid SubPcm = new Guid("00000001-0000-0010-8000-00aa00389b71");
        public int Channels, SampleRate, BlockAlign, Bits;
        public bool IsFloat;

        public static WaveFmt Parse(IntPtr p)
        {
            var f = new WaveFmt();
            int tag = (ushort)Marshal.ReadInt16(p, 0);
            f.Channels = (ushort)Marshal.ReadInt16(p, 2);
            f.SampleRate = Marshal.ReadInt32(p, 4);
            f.BlockAlign = (ushort)Marshal.ReadInt16(p, 12);
            f.Bits = (ushort)Marshal.ReadInt16(p, 14);
            int cb = (ushort)Marshal.ReadInt16(p, 16);
            if (tag == 3) f.IsFloat = true;
            else if (tag == 0xFFFE && cb >= 22)
            {
                byte[] g = new byte[16];
                Marshal.Copy(new IntPtr(p.ToInt64() + 24), g, 0, 16);
                var sub = new Guid(g);
                if (sub == SubFloat) f.IsFloat = true;
                else if (sub != SubPcm) throw new NotSupportedException("unsupported audio format");
            }
            else if (tag != 1) throw new NotSupportedException("unsupported audio format tag " + tag);
            if (f.Channels < 1 || f.BlockAlign < f.Channels || f.Bits < 8) throw new NotSupportedException("unsupported audio layout");
            return f;
        }

        public override string ToString()
        {
            return SampleRate + " Hz, " + Channels + " ch, " + Bits + "-bit " + (IsFloat ? "float" : "PCM");
        }

        float Sample(byte[] b, int off)
        {
            int bps = Bits / 8;
            if (IsFloat) return bps == 8 ? (float)BitConverter.ToDouble(b, off) : BitConverter.ToSingle(b, off);
            switch (bps)
            {
                case 1: return (b[off] - 128) / 128f;
                case 2: return BitConverter.ToInt16(b, off) / 32768f;
                case 3: return ((b[off] << 8 | b[off + 1] << 16 | b[off + 2] << 24) >> 8) / 8388608f;
                default: return BitConverter.ToInt32(b, off) / 2147483648f;
            }
        }

        public void ToS16Stereo(byte[] src, int frames, byte[] dst)
        {
            int bps = Bits / 8, o = 0;
            for (int i = 0; i < frames; i++)
            {
                int bo = i * BlockAlign;
                float l, r;
                if (Channels == 1) { l = r = Sample(src, bo); }
                else
                {
                    l = Sample(src, bo);
                    r = Sample(src, bo + bps);
                    if (Channels >= 6)
                    {
                        float c = Sample(src, bo + 2 * bps) * 0.7071f;
                        l += c + Sample(src, bo + 4 * bps) * 0.7071f;
                        r += c + Sample(src, bo + 5 * bps) * 0.7071f;
                        if (Channels >= 8)
                        {
                            l += Sample(src, bo + 6 * bps) * 0.7071f;
                            r += Sample(src, bo + 7 * bps) * 0.7071f;
                        }
                        l *= 0.6f;
                        r *= 0.6f;
                    }
                }
                Put(dst, o, l);
                Put(dst, o + 2, r);
                o += 4;
            }
        }

        static void Put(byte[] d, int o, float v)
        {
            int s = (int)Math.Round(v * 32767f);
            if (s > 32767) s = 32767; else if (s < -32768) s = -32768;
            d[o] = (byte)s;
            d[o + 1] = (byte)(s >> 8);
        }
    }

    static class MuteHelper
    {
        static readonly object Gate = new object();
        static readonly Dictionary<string, IAudioEndpointVolume> mutedByUs = new Dictionary<string, IAudioEndpointVolume>();
        static int users;

        public static void Begin() { lock (Gate) users++; }

        public static void End()
        {
            lock (Gate)
            {
                users--;
                if (users <= 0) { users = 0; RestoreLocked(); }
            }
        }

        public static void MuteDevice(IMMDevice dev, string id)
        {
            lock (Gate)
            {
                if (users <= 0 || mutedByUs.ContainsKey(id)) return;
                object o;
                Guid iid = Wasapi.IID_IAudioEndpointVolume;
                if (dev.Activate(ref iid, Wasapi.CLSCTX_ALL, IntPtr.Zero, out o) < 0 || o == null) return;
                var vol = (IAudioEndpointVolume)o;
                bool muted;
                if (vol.GetMute(out muted) < 0 || muted) { Wasapi.Release(vol); return; }
                Guid ctx = Guid.Empty;
                if (vol.SetMute(true, ref ctx) >= 0)
                {
                    mutedByUs[id] = vol;
                    Log.Info("PC speakers muted while streaming (restored when the TV disconnects). / 串流期間電腦喇叭已靜音");
                    Log.Info("  If the TV has no sound, set mute_pc=0 in config.ini. / 如電視沒有聲音，請在 config.ini 設 mute_pc=0");
                }
                else Wasapi.Release(vol);
            }
        }

        public static void RestoreAll() { lock (Gate) RestoreLocked(); }

        static void RestoreLocked()
        {
            if (mutedByUs.Count == 0) return;
            foreach (KeyValuePair<string, IAudioEndpointVolume> kv in mutedByUs)
            {
                try { Guid ctx = Guid.Empty; kv.Value.SetMute(false, ref ctx); } catch { }
                Wasapi.Release(kv.Value);
            }
            mutedByUs.Clear();
            Log.Info("PC speakers restored. / 已還原電腦喇叭");
        }
    }

    sealed class LoopbackAudio
    {
        readonly Session session;
        readonly bool mute;
        volatile bool stop;

        public LoopbackAudio(Session s, bool mute) { session = s; this.mute = mute; }

        public void Start()
        {
            var t = new Thread(Run) { IsBackground = true, Name = "audio", Priority = ThreadPriority.Highest };
            t.Start();
        }

        public void Stop() { stop = true; }

        void Run()
        {
            if (mute) MuteHelper.Begin();
            try
            {
                while (!stop && !session.IsClosed)
                {
                    try { CaptureOnce(); }
                    catch (Exception ex)
                    {
                        if (stop || session.IsClosed) break;
                        Log.Warn("Audio capture: " + ex.Message + " (retrying) / 聲音擷取錯誤，重試中");
                        Thread.Sleep(1500);
                    }
                }
            }
            finally
            {
                if (mute) MuteHelper.End();
            }
        }

        void CaptureOnce()
        {
            IMMDeviceEnumerator en = null;
            IMMDevice dev = null;
            IAudioClient client = null;
            IAudioCaptureClient cap = null;
            IntPtr pfmt = IntPtr.Zero;
            try
            {
                en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
                Wasapi.Check(en.GetDefaultAudioEndpoint(0, 1, out dev), "GetDefaultAudioEndpoint");
                string id;
                Wasapi.Check(dev.GetId(out id), "GetId");
                object o;
                Guid iid = Wasapi.IID_IAudioClient;
                Wasapi.Check(dev.Activate(ref iid, Wasapi.CLSCTX_ALL, IntPtr.Zero, out o), "Activate");
                client = (IAudioClient)o;
                Wasapi.Check(client.GetMixFormat(out pfmt), "GetMixFormat");
                WaveFmt fmt = WaveFmt.Parse(pfmt);
                Wasapi.Check(client.Initialize(0, Wasapi.AUDCLNT_STREAMFLAGS_LOOPBACK, 1000000, 0, pfmt, IntPtr.Zero), "Initialize");
                Guid iidCap = Wasapi.IID_IAudioCaptureClient;
                object co;
                Wasapi.Check(client.GetService(ref iidCap, out co), "GetService");
                cap = (IAudioCaptureClient)co;

                if (mute) MuteHelper.MuteDevice(dev, id);
                byte[] cfg = new byte[5];
                Crypto.PutBE32(cfg, 0, (uint)fmt.SampleRate);
                cfg[4] = 2;
                session.Send(Session.T_AUDIO_CONFIG, cfg, 0, 5);
                Wasapi.Check(client.Start(), "Start");
                Log.Info("Audio: capturing " + fmt + " from the default playback device / 正在擷取電腦聲音");

                byte[] raw = new byte[0], pcm = new byte[0];
                int lastCheck = Environment.TickCount;
                while (!stop && !session.IsClosed)
                {
                    Thread.Sleep(5);
                    uint packet;
                    Wasapi.Check(cap.GetNextPacketSize(out packet), "GetNextPacketSize");
                    while (packet > 0)
                    {
                        IntPtr data;
                        uint frames, flags;
                        ulong pos, qpc;
                        Wasapi.Check(cap.GetBuffer(out data, out frames, out flags, out pos, out qpc), "GetBuffer");
                        int bytes = (int)frames * fmt.BlockAlign;
                        bool silent = (flags & Wasapi.AUDCLNT_BUFFERFLAGS_SILENT) != 0;
                        if (raw.Length < bytes) raw = new byte[bytes];
                        if (!silent && bytes > 0) Marshal.Copy(data, raw, 0, bytes);
                        cap.ReleaseBuffer(frames);
                        int outBytes = (int)frames * 4;
                        if (pcm.Length < outBytes) pcm = new byte[outBytes];
                        if (silent) Array.Clear(pcm, 0, outBytes); else fmt.ToS16Stereo(raw, (int)frames, pcm);
                        if (outBytes > 0) session.Send(Session.T_AUDIO_DATA, pcm, 0, outBytes);
                        Wasapi.Check(cap.GetNextPacketSize(out packet), "GetNextPacketSize");
                    }
                    if (unchecked(Environment.TickCount - lastCheck) > 2000)
                    {
                        lastCheck = Environment.TickCount;
                        if (Wasapi.DefaultRenderId(en) != id)
                        {
                            Log.Info("Default playback device changed; switching audio capture. / 預設播放裝置已改變");
                            break;
                        }
                    }
                }
                client.Stop();
            }
            finally
            {
                if (pfmt != IntPtr.Zero) Marshal.FreeCoTaskMem(pfmt);
                Wasapi.Release(cap);
                Wasapi.Release(client);
                Wasapi.Release(dev);
                Wasapi.Release(en);
            }
        }
    }

    sealed class TestTone
    {
        readonly Session s;
        volatile bool stop;
        public TestTone(Session s) { this.s = s; }
        public void Start() { new Thread(Run) { IsBackground = true, Name = "tone" }.Start(); }
        public void Stop() { stop = true; }

        void Run()
        {
            byte[] cfg = new byte[5];
            Crypto.PutBE32(cfg, 0, 48000);
            cfg[4] = 2;
            s.Send(Session.T_AUDIO_CONFIG, cfg, 0, 5);
            byte[] pcm = new byte[480 * 4];
            long n = 0, sentMs = 0;
            Stopwatch sw = Stopwatch.StartNew();
            while (!stop && !s.IsClosed)
            {
                for (int i = 0; i < 480; i++, n++)
                {
                    short v = (short)(Math.Sin(2 * Math.PI * 440 * n / 48000.0) * 8000);
                    pcm[i * 4] = (byte)v; pcm[i * 4 + 1] = (byte)(v >> 8);
                    pcm[i * 4 + 2] = (byte)v; pcm[i * 4 + 3] = (byte)(v >> 8);
                }
                s.Send(Session.T_AUDIO_DATA, pcm, 0, pcm.Length);
                sentMs += 10;
                long wait = sentMs - sw.ElapsedMilliseconds;
                if (wait > 0) Thread.Sleep((int)wait);
            }
        }
    }
}
