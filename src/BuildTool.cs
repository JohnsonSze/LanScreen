using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

static class BuildTool
{
    const string JdkUrl = "https://aka.ms/download-jdk/microsoft-jdk-17-windows-x64.zip";
    const string JdkUrl2 = "https://api.adoptium.net/v3/binary/latest/17/ga/windows/x64/jdk/hotspot/normal/eclipse";
    const string BuildToolsUrl = "https://dl.google.com/android/repository/build-tools_r34-windows.zip";
    const string BuildToolsSha1 = "62cfde1b6fcc3ad12a4d2ba1b537e752768bfd47";
    const string PlatformUrl = "https://dl.google.com/android/repository/platform-34-ext7_r03.zip";
    const string PlatformSha1 = "1f2e9478d6a7601425ceaa553311dc43191f103d";
    const string FfmpegUrl = "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip";
    const string FfmpegUrl2 = "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-gpl.zip";
    const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) LanScreenBuild/1.0";
    const string StorePass = "lanscreen";

    static string Root, Tools, Work, Src;
    static string JdkDir { get { return Path.Combine(Tools, "jdk"); } }
    static string BtDir { get { return Path.Combine(Tools, "android", "build-tools"); } }
    static string AndroidJar { get { return Path.Combine(Tools, "android", "android.jar"); } }

    static int Main()
    {
        try { Console.OutputEncoding = new UTF8Encoding(false); } catch { }
        Root = Directory.GetCurrentDirectory();
        Tools = Path.Combine(Root, "tools");
        Work = Path.Combine(Root, "build");
        Src = Path.Combine(Root, "src");
        try
        {
            Directory.CreateDirectory(Work);
            ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072;
            if (!Environment.Is64BitOperatingSystem) throw new Exception("64-bit Windows is required. / 需要 64 位元 Windows");
            foreach (char ch in Root)
            {
                if (ch <= 127) continue;
                Warn("Folder path has non-English characters. If the build fails, move the folder to C:\\LanScreen");
                Warn("資料夾路徑含中文字。如編譯失敗，請把整個資料夾搬到 C:\\LanScreen");
                break;
            }

            Step(1, "Security key / 安全金鑰");
            string keyHex = EnsureKey();
            EnsureConfig();

            Step(2, "PC server / 電腦端程式");
            BuildServer();

            Step(3, "FFmpeg screen encoder / 畫面編碼器");
            EnsureFfmpeg();

            Step(4, "Java JDK 17 (portable, no install / 免安裝)");
            EnsureJdk();

            Step(5, "Android build tools / Android 編譯工具");
            EnsureAndroid();

            Step(6, "Android TV app / 電視端 App");
            BuildApk(keyHex);

            Done();
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine();
            Print(ConsoleColor.Red, "[FAILED] " + ex.Message);
            return 1;
        }
    }

    static string EnsureKey()
    {
        string path = Path.Combine(Root, "secret.key");
        if (File.Exists(path))
        {
            string s = File.ReadAllText(path).Trim().ToLowerInvariant();
            if (s.Length == 64 && Regex.IsMatch(s, "^[0-9a-f]{64}$"))
            {
                Ok("Using existing secret.key (TV app and PC server stay paired) / 沿用現有金鑰");
                return s;
            }
            Warn("secret.key is invalid; creating a new one");
        }
        byte[] k = new byte[32];
        using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(k);
        string hex = Hex(k);
        File.WriteAllText(path, hex, Encoding.ASCII);
        Ok("Generated a new random 256-bit key -> secret.key / 已產生新金鑰");
        return hex;
    }

    static void EnsureConfig()
    {
        string path = Path.Combine(Root, "config.ini");
        if (File.Exists(path)) return;
        File.WriteAllText(path, DefaultConfig.Replace("\r\n", "\n").Replace("\n", "\r\n"), new UTF8Encoding(true));
        Ok("Created config.ini");
    }

    static void BuildServer()
    {
        if (Process.GetProcessesByName("LanScreenServer").Length > 0)
            throw new Exception("LanScreenServer is running. Close its window, then run BUILD.bat again. / 請先關閉 LanScreenServer 視窗再執行 BUILD.bat");
        string csc = Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "csc.exe");
        if (!File.Exists(csc)) throw new Exception("csc.exe not found: " + csc);
        string exe = Path.Combine(Root, "LanScreenServer.exe");
        var a = new StringBuilder("/nologo /codepage:65001 /optimize+ /target:exe /platform:anycpu /out:" + Q(exe) + " /r:System.dll /r:System.Core.dll");
        foreach (string f in Directory.GetFiles(Path.Combine(Src, "pc"), "*.cs")) a.Append(' ').Append(Q(f));
        Run(csc, a.ToString(), "C# compiler");
        Ok("LanScreenServer.exe");
    }

    static void EnsureFfmpeg()
    {
        string dir = Path.Combine(Tools, "ffmpeg");
        string exe = Path.Combine(dir, "ffmpeg.exe");
        if (File.Exists(exe)) { Ok("Already downloaded / 已下載"); return; }
        string zip = Path.Combine(Tools, "ffmpeg.zip");
        try
        {
            Download(FfmpegUrl, zip, "FFmpeg");
            string sha = FirstHash(TryDownloadString(FfmpegUrl + ".sha256"), 64);
            if (sha != null) VerifyHash(zip, sha, SHA256.Create(), "FFmpeg");
            else Warn("Checksum file unavailable; skipping verification");
        }
        catch (Exception ex)
        {
            Warn("gyan.dev failed (" + ex.Message + "); trying the GitHub mirror...");
            Download(FfmpegUrl2, zip, "FFmpeg");
        }
        ExtractZip(zip, dir, delegate(string n) { return n.EndsWith("/bin/ffmpeg.exe", StringComparison.OrdinalIgnoreCase) ? "ffmpeg.exe" : null; });
        File.Delete(zip);
        if (!File.Exists(exe)) throw new Exception("ffmpeg.exe was not found in the downloaded archive");
        Ok("FFmpeg ready");
    }

    static void EnsureJdk()
    {
        string javac = Path.Combine(JdkDir, "bin", "javac.exe");
        if (File.Exists(javac)) { Ok("Already downloaded / 已下載"); return; }
        string zip = Path.Combine(Tools, "jdk.zip");
        try
        {
            Download(JdkUrl, zip, "JDK 17");
            string sha = FirstHash(TryDownloadString(JdkUrl + ".sha256sum.txt"), 64);
            if (sha != null) VerifyHash(zip, sha, SHA256.Create(), "JDK");
            else Warn("Checksum file unavailable; skipping verification");
        }
        catch (Exception ex)
        {
            Warn("Microsoft download failed (" + ex.Message + "); trying Adoptium...");
            Download(JdkUrl2, zip, "JDK 17");
        }
        DeleteDir(JdkDir);
        ExtractZip(zip, JdkDir, StripFirst);
        File.Delete(zip);
        if (!File.Exists(javac)) throw new Exception("javac.exe missing after extracting the JDK");
        Ok("JDK ready");
    }

    static void EnsureAndroid()
    {
        Info("By downloading these you accept the Android SDK License: https://developer.android.com/studio/terms");
        if (File.Exists(Path.Combine(BtDir, "aapt2.exe")) && File.Exists(Path.Combine(BtDir, "lib", "d8.jar")))
            Ok("build-tools 34 already downloaded / 已下載");
        else
        {
            string zip = Path.Combine(Tools, "build-tools.zip");
            Download(BuildToolsUrl, zip, "Android build-tools 34");
            VerifyHash(zip, BuildToolsSha1, SHA1.Create(), "build-tools");
            DeleteDir(BtDir);
            ExtractZip(zip, BtDir, StripFirst);
            File.Delete(zip);
        }
        if (File.Exists(AndroidJar))
            Ok("android.jar (API 34) already downloaded / 已下載");
        else
        {
            string zip = Path.Combine(Tools, "platform.zip");
            Download(PlatformUrl, zip, "Android platform 34");
            VerifyHash(zip, PlatformSha1, SHA1.Create(), "platform");
            ExtractZip(zip, Path.Combine(Tools, "android"), delegate(string n) { return n.EndsWith("/android.jar", StringComparison.OrdinalIgnoreCase) ? "android.jar" : null; });
            File.Delete(zip);
        }
    }

    static void BuildApk(string keyHex)
    {
        string b = Path.Combine(Work, "apk");
        DeleteDir(b);
        Directory.CreateDirectory(b);
        string bin = Path.Combine(JdkDir, "bin");
        string java = Path.Combine(bin, "java.exe"), javac = Path.Combine(bin, "javac.exe");
        string jar = Path.Combine(bin, "jar.exe"), keytool = Path.Combine(bin, "keytool.exe");
        string aapt2 = Path.Combine(BtDir, "aapt2.exe"), zipalign = Path.Combine(BtDir, "zipalign.exe");
        string d8 = Path.Combine(BtDir, "lib", "d8.jar"), apksigner = Path.Combine(BtDir, "lib", "apksigner.jar");

        Info("Icons...");
        string res = Path.Combine(b, "res", "drawable-xhdpi");
        Directory.CreateDirectory(res);
        Art.Banner(Path.Combine(res, "banner.png"));
        Art.Icon(Path.Combine(res, "icon.png"));
        string compiled = Path.Combine(b, "compiled");
        Directory.CreateDirectory(compiled);
        foreach (string png in Directory.GetFiles(res, "*.png"))
            Run(aapt2, "compile -o " + Q(compiled) + " " + Q(png), "aapt2 compile");

        Info("Compiling Java...");
        string gen = Path.Combine(b, "gen", "com", "lanscreen", "tv");
        Directory.CreateDirectory(gen);
        string secret = Path.Combine(gen, "Secret.java");
        File.WriteAllText(secret,
            "package com.lanscreen.tv;\n\n"
            + "final class Secret {\n    static final String KEY_HEX = \"" + keyHex + "\";\n    private Secret() { }\n}\n", Encoding.ASCII);
        string classes = Path.Combine(b, "classes");
        Directory.CreateDirectory(classes);
        var a = new StringBuilder("-encoding UTF-8 -source 8 -target 8 -Xlint:-options -nowarn -bootclasspath " + Q(AndroidJar) + " -d " + Q(classes));
        foreach (string f in Directory.GetFiles(Path.Combine(Src, "tv", "java"), "*.java", SearchOption.AllDirectories)) a.Append(' ').Append(Q(f));
        a.Append(' ').Append(Q(secret));
        Run(javac, a.ToString(), "javac");

        Info("Converting to Android bytecode (d8)...");
        string dex = Path.Combine(b, "dex");
        Directory.CreateDirectory(dex);
        a = new StringBuilder("-Xmx1g -cp " + Q(d8) + " com.android.tools.r8.D8 --release --min-api 21 --lib " + Q(AndroidJar) + " --output " + Q(dex));
        foreach (string c in Directory.GetFiles(classes, "*.class", SearchOption.AllDirectories)) a.Append(' ').Append(Q(c));
        Run(java, a.ToString(), "d8");

        Info("Packaging...");
        string resApk = Path.Combine(b, "app-res.apk");
        a = new StringBuilder("link -o " + Q(resApk) + " -I " + Q(AndroidJar) + " --manifest " + Q(Path.Combine(Src, "tv", "AndroidManifest.xml"))
            + " --min-sdk-version 21 --target-sdk-version 34 --version-code " + VersionCode() + " --version-name 1.0");
        foreach (string f in Directory.GetFiles(compiled, "*.flat")) a.Append(' ').Append(Q(f));
        Run(aapt2, a.ToString(), "aapt2 link");
        string unaligned = Path.Combine(b, "app-unaligned.apk");
        File.Copy(resApk, unaligned, true);
        Run(jar, "--update --file " + Q(unaligned) + " --no-manifest -C " + Q(dex) + " classes.dex", "jar");
        string aligned = Path.Combine(b, "app-aligned.apk");
        Run(zipalign, "-f -p 4 " + Q(unaligned) + " " + Q(aligned), "zipalign");

        Info("Signing...");
        string ks = Path.Combine(Root, "signing.keystore");
        if (!File.Exists(ks))
            Run(keytool, "-genkeypair -keystore " + Q(ks) + " -storetype PKCS12 -storepass " + StorePass + " -keypass " + StorePass
                + " -alias lanscreen -keyalg RSA -keysize 2048 -validity 36500 -dname CN=LanScreen", "keytool");
        string apk = Path.Combine(Root, "LanScreen-TV.apk");
        if (File.Exists(apk)) File.Delete(apk);
        Run(java, "-jar " + Q(apksigner) + " sign --ks " + Q(ks) + " --ks-pass pass:" + StorePass + " --key-pass pass:" + StorePass
            + " --ks-key-alias lanscreen --out " + Q(apk) + " " + Q(aligned), "apksigner");
        Run(java, "-jar " + Q(apksigner) + " verify " + Q(apk), "apksigner verify");
        Ok("LanScreen-TV.apk  (" + (new FileInfo(apk).Length / 1024) + " KB)");
    }

    static void Done()
    {
        Console.WriteLine();
        Print(ConsoleColor.Green, "  ==============================================================");
        Print(ConsoleColor.Green, "   BUILD SUCCEEDED / 編譯成功");
        Print(ConsoleColor.Green, "  ==============================================================");
        Console.WriteLine("   TV app / 電視端 :  LanScreen-TV.apk");
        Console.WriteLine("   PC app / 電腦端 :  LanScreenServer.exe");
        Console.WriteLine();
        Console.WriteLine("   Next / 下一步:");
        Console.WriteLine("    1. Run setup_firewall.bat (recommended)      建議執行 setup_firewall.bat");
        Console.WriteLine("    2. Install LanScreen-TV.apk on the TV         在電視安裝 APK");
        Console.WriteLine("    3. Start LanScreenServer.exe, then open 電腦畫面 on the TV");
        Console.WriteLine("   Details: README.md   詳情請看 README.md");
    }

    static void Step(int n, string title) { Console.WriteLine(); Print(ConsoleColor.Cyan, "[" + n + "/6] " + title); }
    static void Ok(string m) { Print(ConsoleColor.Green, "      OK  " + m); }
    static void Warn(string m) { Print(ConsoleColor.Yellow, "      !   " + m); }
    static void Info(string m) { Console.WriteLine("      " + m); }

    static void Print(ConsoleColor c, string m)
    {
        ConsoleColor old = Console.ForegroundColor;
        Console.ForegroundColor = c;
        Console.WriteLine(m);
        Console.ForegroundColor = old;
    }

    static string Q(string s) { return "\"" + s + "\""; }

    static string Hex(byte[] b)
    {
        var sb = new StringBuilder(b.Length * 2);
        foreach (byte x in b) sb.Append(x.ToString("x2"));
        return sb.ToString();
    }

    static string FirstHash(string text, int len)
    {
        if (text == null) return null;
        Match m = Regex.Match(text, "\\b[0-9a-fA-F]{" + len + "}\\b");
        return m.Success ? m.Value.ToLowerInvariant() : null;
    }

    static int VersionCode()
    {
        return 1 + (int)((DateTime.UtcNow - new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMinutes / 10);
    }

    static void DeleteDir(string d) { if (Directory.Exists(d)) Directory.Delete(d, true); }

    static string StripFirst(string name)
    {
        int i = name.IndexOf('/');
        return (i < 0 || i == name.Length - 1) ? null : name.Substring(i + 1);
    }

    static string Run(string exe, string args, string what)
    {
        if (!File.Exists(exe)) throw new Exception(what + ": tool not found: " + exe);
        var psi = new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = Work
        };
        if (Directory.Exists(JdkDir)) psi.EnvironmentVariables["JAVA_HOME"] = JdkDir;
        var output = new StringBuilder();
        using (var p = new Process())
        {
            p.StartInfo = psi;
            DataReceivedEventHandler h = delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
            p.OutputDataReceived += h;
            p.ErrorDataReceived += h;
            p.Start();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            p.WaitForExit();
            if (p.ExitCode != 0) throw new Exception(what + " failed (exit code " + p.ExitCode + "):" + Environment.NewLine + output);
        }
        return output.ToString();
    }

    static string TryDownloadString(string url)
    {
        try
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = UserAgent;
            req.Timeout = 20000;
            using (WebResponse resp = req.GetResponse())
            using (var r = new StreamReader(resp.GetResponseStream()))
                return r.ReadToEnd();
        }
        catch { return null; }
    }

    static void Download(string url, string dest, string label)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dest));
        string part = dest + ".part";
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.UserAgent = UserAgent;
                req.AllowAutoRedirect = true;
                req.Timeout = 30000;
                req.ReadWriteTimeout = 60000;
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (Stream input = resp.GetResponseStream())
                using (FileStream output = File.Create(part))
                {
                    long total = resp.ContentLength, done = 0;
                    byte[] buf = new byte[1 << 16];
                    int n, lastPct = -1;
                    Stopwatch sw = Stopwatch.StartNew();
                    while ((n = input.Read(buf, 0, buf.Length)) > 0)
                    {
                        output.Write(buf, 0, n);
                        done += n;
                        if (sw.ElapsedMilliseconds < 300) continue;
                        sw.Restart();
                        if (total > 0)
                        {
                            int pct = (int)(done * 100 / total);
                            if (pct == lastPct) continue;
                            lastPct = pct;
                            Console.Write("\r      " + label + ": " + pct + "%  (" + done / 1048576 + " / " + total / 1048576 + " MB)     ");
                        }
                        else Console.Write("\r      " + label + ": " + done / 1048576 + " MB     ");
                    }
                    Console.Write("\r      " + label + ": " + done / 1048576 + " MB downloaded                         ");
                    Console.WriteLine();
                    if (total > 0 && done != total) throw new IOException("incomplete download");
                }
                if (File.Exists(dest)) File.Delete(dest);
                File.Move(part, dest);
                return;
            }
            catch (Exception ex)
            {
                Console.WriteLine();
                try { if (File.Exists(part)) File.Delete(part); } catch { }
                if (attempt >= 3) throw new Exception("Download failed: " + url + " (" + ex.Message + "). Check the internet connection, proxy or antivirus. / 下載失敗，請檢查網絡");
                Warn("Download problem (" + ex.Message + "), retrying... / 下載出錯，重試中");
                Thread.Sleep(3000);
            }
        }
    }

    static void VerifyHash(string file, string expected, HashAlgorithm alg, string label)
    {
        string got;
        using (alg)
        using (FileStream fs = File.OpenRead(file))
            got = Hex(alg.ComputeHash(fs));
        if (!string.Equals(got, expected, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(file);
            throw new Exception(label + " checksum mismatch (corrupted download). Run BUILD.bat again. / 校驗碼不符，請重新執行 BUILD.bat");
        }
        Ok(label + " checksum verified / 校驗碼正確");
    }

    static void ExtractZip(string zip, string destDir, Func<string, string> map)
    {
        Info("Extracting / 解壓中...");
        string root = Path.GetFullPath(destDir);
        if (!root.EndsWith(Path.DirectorySeparatorChar.ToString())) root += Path.DirectorySeparatorChar;
        int count = 0;
        using (ZipArchive z = ZipFile.OpenRead(zip))
        {
            foreach (ZipArchiveEntry e in z.Entries)
            {
                string name = e.FullName.Replace('\\', '/');
                if (name.Length == 0 || name.EndsWith("/")) continue;
                string rel = map(name);
                if (string.IsNullOrEmpty(rel)) continue;
                string target = Path.GetFullPath(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)));
                if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                e.ExtractToFile(target, true);
                count++;
            }
        }
        if (count == 0) throw new Exception("Nothing was extracted from " + Path.GetFileName(zip));
    }

    const string DefaultConfig =
@"fps=60
bitrate_mbps=20
max_height=1080
monitor=0
encoder=auto
audio=1
mute_pc=1
port=45678
";
}

static class Art
{
    public static void Banner(string path)
    {
        const int W = 320, H = 180;
        using (var bmp = new Bitmap(W, H, PixelFormat.Format32bppArgb))
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            using (var bg = new LinearGradientBrush(new Rectangle(0, 0, W, H), Color.FromArgb(255, 16, 32, 64), Color.FromArgb(255, 18, 108, 160), LinearGradientMode.ForwardDiagonal))
                g.FillRectangle(bg, 0, 0, W, H);
            DrawMonitor(g, 26, 50, 92, 62);
            using (var f1 = new Font("Segoe UI", 34, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var f2 = new Font("Segoe UI", 18, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var b2 = new SolidBrush(Color.FromArgb(210, 255, 255, 255)))
            {
                g.DrawString("PC Screen", f1, Brushes.White, 132, 54);
                g.DrawString("LAN stream", f2, b2, 135, 96);
            }
            bmp.Save(path, ImageFormat.Png);
        }
    }

    public static void Icon(string path)
    {
        const int S = 96;
        using (var bmp = new Bitmap(S, S, PixelFormat.Format32bppArgb))
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var bg = new LinearGradientBrush(new Rectangle(0, 0, S, S), Color.FromArgb(255, 16, 32, 64), Color.FromArgb(255, 18, 108, 160), LinearGradientMode.ForwardDiagonal))
            using (GraphicsPath shape = RoundedRect(new RectangleF(2, 2, S - 4, S - 4), 18))
                g.FillPath(bg, shape);
            DrawMonitor(g, 18, 22, 60, 42);
            bmp.Save(path, ImageFormat.Png);
        }
    }

    static void DrawMonitor(Graphics g, float x, float y, float w, float h)
    {
        using (var pen = new Pen(Color.White, Math.Max(3f, w / 16f)))
        using (GraphicsPath screen = RoundedRect(new RectangleF(x, y, w, h), w / 12f))
        using (var fill = new SolidBrush(Color.FromArgb(70, 255, 255, 255)))
        {
            g.FillPath(fill, screen);
            g.DrawPath(pen, screen);
            float cx = x + w / 2f;
            g.DrawLine(pen, cx, y + h, cx, y + h + h * 0.22f);
            g.DrawLine(pen, cx - w * 0.22f, y + h + h * 0.24f, cx + w * 0.22f, y + h + h * 0.24f);
        }
    }

    static GraphicsPath RoundedRect(RectangleF r, float rad)
    {
        var p = new GraphicsPath();
        float d = rad * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}
