// LiteWall - a tiny, low-memory video wallpaper player for Windows 10/11.
//
// The video decoder is INSIDE this program: LiteWall uses Media Foundation
// (MFPlay), the H.264/HEVC decoder already built into Windows, and renders
// straight into a window placed behind the desktop icons. There is no separate
// player to install and no child process - it's a single self-contained .exe.
//
// How it works:
//   * Puts a borderless window per monitor behind the desktop icons (the "WorkerW"
//     trick, with the Windows 11 24H2+ layout handled too).
//   * Hands each window to MFPlay, which hardware-decodes the video and draws it
//     there using the Enhanced Video Renderer.
//   * Pauses automatically when a fullscreen app/game is in front, when the PC is
//     locked, and (optionally) on battery, so it uses ~0% CPU/GPU when hidden.
//
// Build: run build.bat (uses the C# compiler that ships with Windows, no installs).
// Written for C# 5 so the built-in .NET Framework compiler can build it.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: System.Reflection.AssemblyTitle("LiteWall")]
[assembly: System.Reflection.AssemblyProduct("LiteWall")]
[assembly: System.Reflection.AssemblyVersion("1.11.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.11.0.0")]
[assembly: System.Reflection.AssemblyInformationalVersion("1.11.0")]

namespace LiteWall
{
    // ------------------------------------------------------------------ entry point
    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            // Anything that goes wrong gets written to %APPDATA%\LiteWall\litewall.log with the full details.
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e) { LiteLog.Crash("UI thread", e.Exception); };
            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
            {
                LiteLog.Crash(e.IsTerminating ? "background thread (LiteWall had to close)" : "background thread", e.ExceptionObject as Exception);
            };

            Native.MakeDpiAware();

            // Diagnostics: check the shared decoder on this PC.  LiteWall.exe --engine-test video.mp4 result.txt
            if (args.Length >= 3 && string.Equals(args[0], "--engine-test", StringComparison.OrdinalIgnoreCase))
            {
                SharedVideo.SelfTest(args[1], args[2]);
                return;
            }
            if (args.Length >= 3 && string.Equals(args[0], "--desktop-test", StringComparison.OrdinalIgnoreCase))
            {
                SharedVideo.DesktopTest(args[1], args[2]);
                return;
            }

            // Used by the uninstaller: put the original wallpaper back and quit.
            if (args.Any(a => string.Equals(a, "--restore-wallpaper", StringComparison.OrdinalIgnoreCase)))
            {
                var settings = Settings.Load();
                new StartupStills(settings, a => a()).RestoreAll();
                return;
            }

            bool created;
            using (var mutex = new Mutex(true, "LiteWall_SingleInstance_v1", out created))
            {
                if (!created)
                {
                    MessageBox.Show("LiteWall is already running.\nLook for its icon in the system tray (near the clock).",
                        "LiteWall", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                LiteLog.Write("LiteWall " + Updater.VersionText + " starting from " + Application.ExecutablePath + ", " + Autostart.SinceSignIn() + " (" + (IntPtr.Size * 8) + "-bit, .NET " + Environment.Version + ")");
                Application.Run(new TrayApp(args));
                LiteLog.Write("LiteWall closed normally.");
            }
        }
    }

    // ------------------------------------------------------------------ settings
    class Settings
    {
        // Per-monitor video. Key = monitor device name (e.g. \\.\DISPLAY1), or "*" = default for all.
        // Value "off" = nothing on that monitor.
        public Dictionary<string, string> Video = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public List<string> Library = new List<string>();
        public string Scale = "fill";          // fill | fit | stretch
        public bool Sound = false;
        public int Volume = 40;
        public bool PauseFullscreen = true;
        public bool PauseMaximized = false;
        public bool PauseBattery = true;
        public string DesktopMode = "auto";    // auto | classic | modern  (modern = Win11 24H2+ layout)
        public bool SharedDecoder = true;      // decode each video once for all the screens showing it
        public bool NativePlayer = false;      // play the video with LiteWallPlayer.exe (C++) instead of inside LiteWall
        public bool SpareOnDemand = false;     // C++ player: load the smooth-loop decoder only near the restart
        public bool ModernLayered = false;     // 24H2: layered host. Off by default - the video renderer and
                                               // layered windows don't mix well. Only try 1 if nothing shows.
        // Desktop widgets
        public bool ShowClock = true;
        public string ClockStyle = "neon";     // neon | clean
        public string ClockCorner = "tl";      // tl | tr | bl | br
        public bool ShowNotes = true;
        public bool NotesAutoHide = true;      // fade out until the mouse comes to that side of the screen
        public int NotesOpacity = 82;          // glass strength, 40-100
        // Where each panel sits: key "note:<id>" or "list", value "x,y,width,height".
        public Dictionary<string, string> Layout = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // Updates
        public int NotePage = 0;               // id of the note page last shown
        public string LibrarySort = "name";    // name | name-desc | newest | oldest
        public bool StartupStill = true;       // set a still of the video as the Windows wallpaper
        public Dictionary<string, string> OriginalWallpapers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);   // monitor id -> wallpaper to put back
        public int OriginalWallpaperPosition = -1;
        public bool AutoUpdate = true;
        public string UpdateRepo = "";         // "owner/LiteWall"; empty = the repository this build came from
        public string UpdateAttempt = "";      // version we last tried to install (checked on the next start)
        public string UpdateFailed = "";       // "version|yyyy-MM-ddTHH:mm:ss": don't retry that one automatically for a day

        public static string Dir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LiteWall"); }
        }
        static string FilePath { get { return Path.Combine(Dir, "settings.ini"); } }

        public static string LibraryFolder
        {
            get
            {
                string videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
                if (string.IsNullOrEmpty(videos))
                    videos = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Videos");
                return Path.Combine(videos, "LiteWall");
            }
        }

        public string VideoFor(string device)
        {
            string v;
            if (Video.TryGetValue(device, out v)) return v == "off" ? null : v;
            if (Video.TryGetValue("*", out v)) return v == "off" ? null : v;
            return null;
        }

        public static Settings Load()
        {
            var s = new Settings();
            try
            {
                if (!File.Exists(FilePath)) return s;
                foreach (var raw in File.ReadAllLines(FilePath, Encoding.UTF8))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = line.Substring(0, eq).Trim();
                    string v = line.Substring(eq + 1).Trim();
                    if (k.StartsWith("Video:", StringComparison.OrdinalIgnoreCase)) { s.Video[k.Substring(6)] = v; continue; }
                    if (k.StartsWith("Layout:", StringComparison.OrdinalIgnoreCase)) { s.Layout[k.Substring(7)] = v; continue; }
                    if (k.StartsWith("OrigWall:", StringComparison.OrdinalIgnoreCase)) { s.OriginalWallpapers[k.Substring(9)] = v; continue; }
                    switch (k.ToLowerInvariant())
                    {
                        case "library":
                            s.Library = v.Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries).ToList(); break;
                        case "scale": s.Scale = v.ToLowerInvariant(); break;
                        case "sound": s.Sound = v == "1"; break;
                        case "volume": int.TryParse(v, out s.Volume); break;
                        case "pausefullscreen": s.PauseFullscreen = v == "1"; break;
                        case "pausemaximized": s.PauseMaximized = v == "1"; break;
                        case "pausebattery": s.PauseBattery = v == "1"; break;
                        case "desktopmode": s.DesktopMode = v.ToLowerInvariant(); break;
                        case "modernlayered": s.ModernLayered = v == "1"; break;
                        case "shareddecoder": s.SharedDecoder = v == "1"; break;
                        case "nativeplayer": s.NativePlayer = v == "1"; break;
                        case "spareondemand": s.SpareOnDemand = v == "1"; break;
                        case "showclock": s.ShowClock = v == "1"; break;
                        case "clockstyle": s.ClockStyle = v.ToLowerInvariant(); break;
                        case "clockcorner": s.ClockCorner = v.ToLowerInvariant(); break;
                        case "shownotes": s.ShowNotes = v == "1"; break;
                        case "notesautohide": s.NotesAutoHide = v == "1"; break;
                        case "notesopacity": int.TryParse(v, out s.NotesOpacity); break;
                        // v1.2 positions, carried over to the new layout keys
                        case "notespos": if (v.Length > 0 && !s.Layout.ContainsKey("note:1")) s.Layout["note:1"] = v; break;
                        case "listpos": if (v.Length > 0 && !s.Layout.ContainsKey("list")) s.Layout["list"] = v; break;
                        case "autoupdate": s.AutoUpdate = v == "1"; break;
                        case "notepage": int.TryParse(v, out s.NotePage); break;
                        case "librarysort": s.LibrarySort = v; break;
                        case "startupstill": s.StartupStill = v == "1"; break;
                        case "originalwallpaperposition": int.TryParse(v, out s.OriginalWallpaperPosition); break;
                        case "updaterepo": s.UpdateRepo = v; break;
                        case "updateattempt": s.UpdateAttempt = v; break;
                        case "updatefailed": s.UpdateFailed = v; break;
                    }
                }
            }
            catch { }
            s.Volume = Math.Max(0, Math.Min(100, s.Volume));
            s.NotesOpacity = Math.Max(40, Math.Min(100, s.NotesOpacity));
            return s;
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Dir);
                var sb = new StringBuilder();
                sb.AppendLine("# LiteWall settings - safe to edit while LiteWall is closed.");
                sb.AppendLine("Scale=" + Scale);
                sb.AppendLine("Sound=" + (Sound ? "1" : "0"));
                sb.AppendLine("Volume=" + Volume);
                sb.AppendLine("PauseFullscreen=" + (PauseFullscreen ? "1" : "0"));
                sb.AppendLine("PauseMaximized=" + (PauseMaximized ? "1" : "0"));
                sb.AppendLine("PauseBattery=" + (PauseBattery ? "1" : "0"));
                sb.AppendLine("# SharedDecoder: 1 = decode each video once for all screens (lighter), 0 = once per screen");
                sb.AppendLine("SharedDecoder=" + (SharedDecoder ? "1" : "0"));
                sb.AppendLine("# NativePlayer: 1 = play the video with the C++ player (LiteWallPlayer.exe), test");
                sb.AppendLine("NativePlayer=" + (NativePlayer ? "1" : "0"));
                sb.AppendLine("# SpareOnDemand: 1 = the C++ player loads its smooth-loop decoder only near the restart (less memory)");
                sb.AppendLine("SpareOnDemand=" + (SpareOnDemand ? "1" : "0"));
                sb.AppendLine("# DesktopMode: auto | classic | modern (try changing this if the video doesn't show)");
                sb.AppendLine("DesktopMode=" + DesktopMode);
                sb.AppendLine("# ModernLayered: only set to 1 if, in modern mode, nothing appears at all.");
                sb.AppendLine("ModernLayered=" + (ModernLayered ? "1" : "0"));
                sb.AppendLine("ShowClock=" + (ShowClock ? "1" : "0"));
                sb.AppendLine("# ClockStyle: neon | clean    ClockCorner: tl | tr | bl | br");
                sb.AppendLine("ClockStyle=" + ClockStyle);
                sb.AppendLine("ClockCorner=" + ClockCorner);
                sb.AppendLine("ShowNotes=" + (ShowNotes ? "1" : "0"));
                sb.AppendLine("NotesAutoHide=" + (NotesAutoHide ? "1" : "0"));
                sb.AppendLine("NotesOpacity=" + NotesOpacity);
                sb.AppendLine("NotePage=" + NotePage);
                sb.AppendLine("LibrarySort=" + LibrarySort);
                sb.AppendLine("StartupStill=" + (StartupStill ? "1" : "0"));
                sb.AppendLine("OriginalWallpaperPosition=" + OriginalWallpaperPosition);
                foreach (var kv in OriginalWallpapers) sb.AppendLine("OrigWall:" + kv.Key + "=" + kv.Value);
                sb.AppendLine("AutoUpdate=" + (AutoUpdate ? "1" : "0"));
                sb.AppendLine("# UpdateRepo: leave empty to use the GitHub repository this version was built from.");
                sb.AppendLine("UpdateRepo=" + UpdateRepo);
                sb.AppendLine("UpdateAttempt=" + UpdateAttempt);
                sb.AppendLine("UpdateFailed=" + UpdateFailed);
                foreach (var kv in Layout) sb.AppendLine("Layout:" + kv.Key + "=" + kv.Value);
                sb.AppendLine("Library=" + string.Join("|", Library));
                foreach (var kv in Video) sb.AppendLine("Video:" + kv.Key + "=" + kv.Value);
                File.WriteAllText(FilePath, sb.ToString(), Encoding.UTF8);
            }
            catch { }
        }
    }

    // ------------------------------------------------------------------ finding the desktop layer
    class DesktopInfo
    {
        public IntPtr Parent;   // window we put our video windows into
        public IntPtr DefView;  // the desktop icons layer (we go just below it in 24H2 mode)
        public bool Modern;     // Windows 11 24H2+ layout
    }

    static class Desktop
    {
        public static DesktopInfo Find(string mode)
        {
            IntPtr progman = Native.FindWindow("Progman", null);
            if (progman == IntPtr.Zero) return null;

            // Ask Explorer to create the WorkerW layer that sits between the wallpaper and the icons.
            IntPtr res;
            Native.SendMessageTimeout(progman, 0x052C, new IntPtr(0xD), new IntPtr(1), Native.SMTO_NORMAL, 1000, out res);
            Native.SendMessageTimeout(progman, 0x052C, IntPtr.Zero, IntPtr.Zero, Native.SMTO_NORMAL, 1000, out res);

            IntPtr defInProgman = Native.FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
            IntPtr workerInProgman = Native.FindWindowEx(progman, IntPtr.Zero, "WorkerW", null);

            bool modern = defInProgman != IntPtr.Zero && workerInProgman != IntPtr.Zero;
            if (mode == "modern") modern = true;
            else if (mode == "classic") modern = false;

            if (!modern)
            {
                // Classic (Win10 / Win11 before 24H2): find the top-level window holding the icons,
                // the WorkerW right after it is where wallpapers go.
                IntPtr worker = IntPtr.Zero;
                Native.EnumWindowsProc cb = delegate(IntPtr h, IntPtr l)
                {
                    if (Native.FindWindowEx(h, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero)
                        worker = Native.FindWindowEx(IntPtr.Zero, h, "WorkerW", null);
                    return true;
                };
                Native.EnumWindows(cb, IntPtr.Zero);
                GC.KeepAlive(cb);
                if (worker != IntPtr.Zero)
                {
                    Native.ShowWindow(worker, Native.SW_SHOWNA);
                    return new DesktopInfo { Parent = worker, DefView = IntPtr.Zero, Modern = false };
                }
                if (mode == "classic") return null;
                if (defInProgman == IntPtr.Zero) return null;
            }

            if (defInProgman == IntPtr.Zero) return null;
            return new DesktopInfo { Parent = progman, DefView = defInProgman, Modern = true };
        }

        // The window that holds the desktop icons. Widgets are "owned" by it, which keeps them
        // just above the desktop and below every app, and keeps them visible after Win+D.
        public static IntPtr IconHost()
        {
            IntPtr progman = Native.FindWindow("Progman", null);
            if (progman != IntPtr.Zero && Native.FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero)
                return progman;
            IntPtr host = IntPtr.Zero;
            Native.EnumWindowsProc cb = delegate(IntPtr h, IntPtr l)
            {
                if (Native.FindWindowEx(h, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero) { host = h; return false; }
                return true;
            };
            Native.EnumWindows(cb, IntPtr.Zero);
            GC.KeepAlive(cb);
            return host != IntPtr.Zero ? host : progman;
        }

        // Restores the normal wallpaper (clears the last video frame) on exit.
        public static void RefreshWallpaper()
        {
            try
            {
                // Re-apply each monitor's own wallpaper, so different pictures per monitor are kept.
                var dw = WinWallpaper.Open();
                foreach (var m in WinWallpaper.Monitors(dw))
                {
                    string w = dw.GetWallpaper(m.Item1);
                    if (!string.IsNullOrEmpty(w) && File.Exists(w)) dw.SetWallpaper(m.Item1, w);
                }
                return;
            }
            catch { }
            try
            {
                var sb = new StringBuilder(1024);
                Native.SystemParametersInfo(Native.SPI_GETDESKWALLPAPER, (uint)sb.Capacity, sb, 0);
                Native.SystemParametersInfo(Native.SPI_SETDESKWALLPAPER, 0, sb.ToString(), Native.SPIF_SENDCHANGE);
            }
            catch { }
        }
    }

    // ------------------------------------------------------------------ start with Windows
    //
    // Windows holds back programs in the Run key until it thinks sign-in has settled, which can be
    // a minute or more. A scheduled task with a logon trigger starts straight away instead, so we
    // use one when Windows allows it (some work PCs don't) and fall back to the Run key otherwise.
    static class Autostart
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        public static string TaskName { get { return "LiteWall - " + Environment.UserName; } }
        static bool? cached;
        public static string Method = "none";   // task | run | none (for the log)

        public static bool IsEnabled
        {
            get
            {
                if (cached == null) cached = RunKeyExists() || TaskExists();
                return cached.Value;
            }
        }

        public static void Enable(string exe)
        {
            if (TryCreateTask(exe))
            {
                DeleteRunKey();
                Method = "task";
            }
            else
            {
                WriteRunKey(exe);
                Method = "run";
            }
            cached = true;
        }

        public static void Disable()
        {
            if (TaskExists()) Schtasks("/delete /tn \"" + TaskName + "\" /f");
            DeleteRunKey();
            Method = "none";
            cached = false;
        }

        static bool RunKeyExists()
        {
            try { using (var k = Registry.CurrentUser.OpenSubKey(RunKey)) return k != null && k.GetValue("LiteWall") != null; }
            catch { return false; }
        }

        static void WriteRunKey(string exe)
        {
            try { using (var k = Registry.CurrentUser.CreateSubKey(RunKey)) k.SetValue("LiteWall", "\"" + exe + "\""); } catch { }
        }

        static void DeleteRunKey()
        {
            try { using (var k = Registry.CurrentUser.CreateSubKey(RunKey)) k.DeleteValue("LiteWall", false); } catch { }
        }

        static bool TaskExists() { return Schtasks("/query /tn \"" + TaskName + "\"") == 0; }

        static bool TryCreateTask(string exe)
        {
            string user = System.Security.Principal.WindowsIdentity.GetCurrent().Name;
            string xml =
                "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
                "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
                "  <RegistrationInfo><Description>Starts LiteWall as soon as you sign in.</Description></RegistrationInfo>\r\n" +
                "  <Triggers>\r\n" +
                "    <LogonTrigger><Enabled>true</Enabled><UserId>" + Esc(user) + "</UserId></LogonTrigger>\r\n" +
                "  </Triggers>\r\n" +
                "  <Principals>\r\n" +
                "    <Principal id=\"Author\"><UserId>" + Esc(user) + "</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal>\r\n" +
                "  </Principals>\r\n" +
                "  <Settings>\r\n" +
                "    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\r\n" +
                "    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\r\n" +
                "    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\r\n" +
                "    <AllowHardTerminate>true</AllowHardTerminate>\r\n" +
                "    <StartWhenAvailable>false</StartWhenAvailable>\r\n" +
                "    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>\r\n" +
                "    <AllowStartOnDemand>true</AllowStartOnDemand>\r\n" +
                "    <Enabled>true</Enabled>\r\n" +
                "    <Hidden>false</Hidden>\r\n" +
                "    <RunOnlyIfIdle>false</RunOnlyIfIdle>\r\n" +
                "    <WakeToRun>false</WakeToRun>\r\n" +
                "    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>\r\n" +
                "    <Priority>5</Priority>\r\n" +   // normal priority (tasks default to below normal)
                "  </Settings>\r\n" +
                "  <Actions Context=\"Author\"><Exec><Command>\"" + Esc(exe) + "\"</Command></Exec></Actions>\r\n" +
                "</Task>\r\n";
            string file = Path.Combine(Path.GetTempPath(), "litewall-task.xml");
            try
            {
                File.WriteAllText(file, xml, Encoding.Unicode);
                int code = Schtasks("/create /tn \"" + TaskName + "\" /xml \"" + file + "\" /f");
                if (code != 0) LiteLog.Write("Couldn't create the sign-in task (schtasks exit " + code + "); using the Run key instead.");
                return code == 0;
            }
            catch (Exception ex) { LiteLog.Write("Couldn't create the sign-in task: " + ex.Message); return false; }
            finally { try { File.Delete(file); } catch { } }
        }

        static string Esc(string s) { return System.Security.SecurityElement.Escape(s); }

        static int Schtasks(string args)
        {
            try
            {
                var psi = new ProcessStartInfo("schtasks.exe", args)
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true
                };
                using (var p = Process.Start(psi))
                {
                    p.StandardOutput.ReadToEnd();
                    p.StandardError.ReadToEnd();
                    if (!p.WaitForExit(15000)) { try { p.Kill(); } catch { } return -1; }
                    return p.ExitCode;
                }
            }
            catch { return -1; }
        }

        // How long after sign-in LiteWall started (time since Explorer started), for the log.
        public static string SinceSignIn()
        {
            try
            {
                int session = Process.GetCurrentProcess().SessionId;
                var starts = Process.GetProcessesByName("explorer").Where(p => p.SessionId == session)
                    .Select(p => { try { return p.StartTime; } catch { return DateTime.MaxValue; } })
                    .Where(t => t != DateTime.MaxValue).ToList();
                if (starts.Count == 0) return "unknown";
                return Math.Round((DateTime.Now - starts.Min()).TotalSeconds) + " s after sign-in";
            }
            catch { return "unknown"; }
        }
    }

    // ------------------------------------------------------------------ Windows' own wallpaper (per monitor)
    static class WinWallpaper
    {
        [ComImport, Guid("B92B56A9-8B55-4E14-9A89-0199BBB6F93B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IDesktopWallpaper
        {
            void SetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string monitorID, [MarshalAs(UnmanagedType.LPWStr)] string wallpaper);
            [return: MarshalAs(UnmanagedType.LPWStr)] string GetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string monitorID);
            [return: MarshalAs(UnmanagedType.LPWStr)] string GetMonitorDevicePathAt(uint monitorIndex);
            uint GetMonitorDevicePathCount();
            Native.RECT GetMonitorRECT([MarshalAs(UnmanagedType.LPWStr)] string monitorID);
            void SetBackgroundColor(uint color);
            uint GetBackgroundColor();
            void SetPosition(int position);
            int GetPosition();
        }

        [ComImport, Guid("C2CF3110-460E-4fc1-B9D0-8A1C0C9CC4BD")]
        class DesktopWallpaperClass { }

        public const int PositionFill = 4;

        public static IDesktopWallpaper Open() { return (IDesktopWallpaper)new DesktopWallpaperClass(); }

        // Every monitor Windows knows about: (id, rectangle).
        public static List<Tuple<string, Rectangle>> Monitors(IDesktopWallpaper dw)
        {
            var list = new List<Tuple<string, Rectangle>>();
            uint n = dw.GetMonitorDevicePathCount();
            for (uint i = 0; i < n; i++)
            {
                try
                {
                    string id = dw.GetMonitorDevicePathAt(i);
                    var r = dw.GetMonitorRECT(id);
                    list.Add(Tuple.Create(id, Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom)));
                }
                catch { }   // e.g. a monitor that's attached but switched off
            }
            return list;
        }
    }

    // A still picture of each video, set as the normal Windows wallpaper, so the desktop already looks
    // right from the moment you sign in - before LiteWall has even started. The original wallpaper is
    // remembered per monitor and put back when the video is turned off or LiteWall is exited.
    class StartupStills
    {
        readonly Settings S;
        readonly Action<Action> runOnUi;
        int generation;

        public StartupStills(Settings s, Action<Action> runOnUi) { S = s; this.runOnUi = runOnUi; }

        static string Dir { get { return Path.Combine(Settings.Dir, "stills"); } }
        static bool IsOurs(string path) { return !string.IsNullOrEmpty(path) && path.StartsWith(Dir, StringComparison.OrdinalIgnoreCase); }

        // shown: (screen bounds, video) for every monitor that has a video playing.
        public void Update(List<Tuple<Rectangle, string>> shown)
        {
            if (!S.StartupStill) { RestoreAll(); return; }
            int gen = ++generation;
            var wanted = shown.ToList();
            var t = new Thread(delegate()
            {
                var made = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var w in wanted)
                    if (!made.ContainsKey(w.Item2))
                    {
                        string still = Make(w.Item2, w.Item1.Size);
                        if (still != null) made[w.Item2] = still;
                    }
                runOnUi(delegate { if (gen == generation) Apply(wanted, made); });
            }) { IsBackground = true, Name = "LiteWall stills" };
            t.SetApartmentState(ApartmentState.STA);   // the Windows shell needs this
            t.Start();
        }

        static string Make(string video, Size screen)
        {
            try
            {
                Directory.CreateDirectory(Dir);
                string key;
                using (var sha = SHA1.Create())
                    key = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(video.ToLowerInvariant() + "|" + File.GetLastWriteTimeUtc(video).Ticks)))
                        .Replace("-", "").Substring(0, 16);
                string file = Path.Combine(Dir, key + ".jpg");
                if (File.Exists(file)) return file;
                int w = Math.Min(2560, Math.Max(1280, screen.Width)), h = w * 9 / 16;
                using (var b = ShellThumbs.Get(video, w, h))
                {
                    if (b == null) return null;
                    var enc = System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == System.Drawing.Imaging.ImageFormat.Jpeg.Guid);
                    using (var p = new System.Drawing.Imaging.EncoderParameters(1))
                    {
                        p.Param[0] = new System.Drawing.Imaging.EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 92L);
                        b.Save(file + ".tmp", enc, p);
                    }
                }
                File.Move(file + ".tmp", file);
                return file;
            }
            catch (Exception ex) { LiteLog.Write("Couldn't make a still for " + Path.GetFileName(video) + ": " + ex.Message); return null; }
        }

        void Apply(List<Tuple<Rectangle, string>> shown, Dictionary<string, string> made)
        {
            try
            {
                var dw = WinWallpaper.Open();
                bool changed = false;
                foreach (var m in WinWallpaper.Monitors(dw))
                {
                    var match = shown.FirstOrDefault(s => s.Item1 == m.Item2);
                    string current = "";
                    try { current = dw.GetWallpaper(m.Item1) ?? ""; } catch { }
                    if (match == null || !made.ContainsKey(match.Item2))
                    {
                        Restore(dw, m.Item1, current);   // no video on this monitor (any more)
                        continue;
                    }
                    // Remember what was there before, unless it's one of our stills.
                    if (!IsOurs(current)) S.OriginalWallpapers[m.Item1] = current;
                    string still = made[match.Item2];
                    if (!string.Equals(current, still, StringComparison.OrdinalIgnoreCase)) { dw.SetWallpaper(m.Item1, still); changed = true; }
                }
                if (S.OriginalWallpapers.Count > 0)
                {
                    if (S.OriginalWallpaperPosition < 0) S.OriginalWallpaperPosition = dw.GetPosition();
                    if (dw.GetPosition() != WinWallpaper.PositionFill) dw.SetPosition(WinWallpaper.PositionFill);
                }
                S.Save();
                if (changed) LiteLog.Write("Start-up still set as the Windows wallpaper.");
            }
            catch (Exception ex) { LiteLog.Write("Couldn't set the start-up still: " + ex.Message); }
        }

        void Restore(WinWallpaper.IDesktopWallpaper dw, string monitor, string current)
        {
            string original;
            if (!S.OriginalWallpapers.TryGetValue(monitor, out original)) return;
            try
            {
                if (IsOurs(current) && !string.IsNullOrEmpty(original) && File.Exists(original)) dw.SetWallpaper(monitor, original);
            }
            catch { }
            S.OriginalWallpapers.Remove(monitor);
            if (S.OriginalWallpapers.Count == 0 && S.OriginalWallpaperPosition >= 0)
            {
                try { dw.SetPosition(S.OriginalWallpaperPosition); } catch { }
                S.OriginalWallpaperPosition = -1;
            }
        }

        // Puts every monitor's own wallpaper back (turning the feature off, or exiting LiteWall).
        public void RestoreAll()
        {
            generation++;
            if (S.OriginalWallpapers.Count == 0) return;
            try
            {
                var dw = WinWallpaper.Open();
                foreach (var m in WinWallpaper.Monitors(dw))
                {
                    string current = "";
                    try { current = dw.GetWallpaper(m.Item1) ?? ""; } catch { }
                    Restore(dw, m.Item1, current);
                }
                // Monitors that aren't connected right now keep their record for next time.
                S.Save();
                LiteLog.Write("Original wallpaper put back.");
            }
            catch (Exception ex) { LiteLog.Write("Couldn't put the original wallpaper back: " + ex.Message); }
        }
    }

    // ------------------------------------------------------------------ lighter copies of videos bigger than the screens
    //
    // A 4K video on 1080p screens makes the decoder do four times the work (and memory) for nothing.
    // The converter built into Windows (Windows.Media.Transcoding) makes a copy sized to the screens,
    // using the graphics card's encoder where it can. The original file is never changed; copies live in
    // %LOCALAPPDATA%\LiteWall\optimised. Builds made without the Windows SDK leave this feature out.
#if WINRT
    static class Optimiser
    {
        public static bool Available { get { return true; } }

        // Waits for Windows' own async operations without needing the .NET bridge for them.
        static System.Threading.Tasks.Task<T> Wait<T>(global::Windows.Foundation.IAsyncOperation<T> op)
        {
            var tcs = new System.Threading.Tasks.TaskCompletionSource<T>();
            op.Completed = delegate(global::Windows.Foundation.IAsyncOperation<T> o, global::Windows.Foundation.AsyncStatus st)
            {
                if (st == global::Windows.Foundation.AsyncStatus.Completed) tcs.TrySetResult(o.GetResults());
                else if (st == global::Windows.Foundation.AsyncStatus.Error) tcs.TrySetException(o.ErrorCode ?? new Exception("Windows reported an error."));
                else tcs.TrySetCanceled();
            };
            return tcs.Task;
        }

        static System.Threading.Tasks.Task Wait(global::Windows.Foundation.IAsyncActionWithProgress<double> op)
        {
            var tcs = new System.Threading.Tasks.TaskCompletionSource<bool>();
            op.Completed = delegate(global::Windows.Foundation.IAsyncActionWithProgress<double> o, global::Windows.Foundation.AsyncStatus st)
            {
                if (st == global::Windows.Foundation.AsyncStatus.Completed) tcs.TrySetResult(true);
                else if (st == global::Windows.Foundation.AsyncStatus.Error) tcs.TrySetException(o.ErrorCode ?? new Exception("Windows reported an error."));
                else tcs.TrySetCanceled();
            };
            return tcs.Task;
        }

        public static async System.Threading.Tasks.Task Run(string source, string dest, Size size, Action<int> progress)
        {
            var src = await Wait(global::Windows.Storage.StorageFile.GetFileFromPathAsync(source));
            var srcProfile = await Wait(global::Windows.Media.MediaProperties.MediaEncodingProfile.CreateFromFileAsync(src));

            Directory.CreateDirectory(Path.GetDirectoryName(dest));
            var folder = await Wait(global::Windows.Storage.StorageFolder.GetFolderFromPathAsync(Path.GetDirectoryName(dest)));
            var part = await Wait(folder.CreateFileAsync(Path.GetFileName(dest) + ".part",
                global::Windows.Storage.CreationCollisionOption.ReplaceExisting));

            var profile = global::Windows.Media.MediaProperties.MediaEncodingProfile.CreateMp4(
                global::Windows.Media.MediaProperties.VideoEncodingQuality.HD1080p);
            profile.Video.Width = (uint)size.Width;
            profile.Video.Height = (uint)size.Height;
            uint num = 30, den = 1;
            if (srcProfile.Video != null && srcProfile.Video.FrameRate.Numerator > 0 && srcProfile.Video.FrameRate.Denominator > 0)
            {
                num = srcProfile.Video.FrameRate.Numerator;
                den = srcProfile.Video.FrameRate.Denominator;
            }
            profile.Video.FrameRate.Numerator = num;
            profile.Video.FrameRate.Denominator = den;
            profile.Video.PixelAspectRatio.Numerator = 1;
            profile.Video.PixelAspectRatio.Denominator = 1;
            double fps = (double)num / den;
            // About 0.08 bits per pixel: plenty for a wallpaper (around 10 Mbit/s for 1080p at 60 fps).
            profile.Video.Bitrate = (uint)Math.Max(3000000, Math.Min(16000000, size.Width * (double)size.Height * fps * 0.08));
            profile.Audio = srcProfile.Audio != null
                ? global::Windows.Media.MediaProperties.AudioEncodingProperties.CreateAac(48000, 2, 160000)
                : null;

            var transcoder = new global::Windows.Media.Transcoding.MediaTranscoder { HardwareAccelerationEnabled = true };
            var prepared = await Wait(transcoder.PrepareFileTranscodeAsync(src, part, profile));
            if (!prepared.CanTranscode)
                throw new Exception("Windows can't convert this video (" + prepared.FailureReason + ").");
            var op = prepared.TranscodeAsync();
            op.Progress = delegate(global::Windows.Foundation.IAsyncActionWithProgress<double> info, double p) { progress((int)p); };
            await Wait(op);

            if (File.Exists(dest)) File.Delete(dest);
            File.Move(part.Path, dest);
        }
    }
#else
    static class Optimiser
    {
        public static bool Available { get { return false; } }

        public static System.Threading.Tasks.Task Run(string source, string dest, Size size, Action<int> progress)
        {
            throw new NotSupportedException("This copy of LiteWall was built without the video optimiser.");
        }
    }
#endif

    static class OptimisedCopies
    {
        public static string Dir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LiteWall", "optimised"); }
        }

        // The copy's file name changes if the original file is replaced, so a stale copy is never played.
        public static string PathFor(string video)
        {
            try
            {
                var fi = new FileInfo(video);
                string key;
                using (var sha = SHA1.Create())
                    key = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(
                        video.ToLowerInvariant() + "|" + fi.Length + "|" + fi.LastWriteTimeUtc.Ticks))).Replace("-", "").Substring(0, 16);
                return Path.Combine(Dir, key + ".mp4");
            }
            catch { return null; }
        }

        public static string ExistingFor(string video)
        {
            string p = PathFor(video);
            return p != null && File.Exists(p) ? p : null;
        }

        public static void Delete(string video)
        {
            try { string p = PathFor(video); if (p != null && File.Exists(p)) File.Delete(p); } catch { }
        }

        // The size a copy should be: big enough to fill the largest screen, never bigger than the original.
        // Returns null when the video isn't noticeably bigger than that already.
        public static Size? TargetFor(Size source)
        {
            var screen = Screen.AllScreens.OrderByDescending(s => (long)s.Bounds.Width * s.Bounds.Height).First().Bounds.Size;
            double scale = Math.Max((double)screen.Width / source.Width, (double)screen.Height / source.Height);
            if (scale >= 1) return null;
            int w = (int)Math.Round(source.Width * scale / 2) * 2, h = (int)Math.Round(source.Height * scale / 2) * 2;
            if ((double)source.Width * source.Height < 1.5 * w * h) return null;
            return new Size(w, h);
        }
    }

    // ------------------------------------------------------------------ one video window on one monitor
    // ------------------------------------------------------------------ one decoder shared by every screen
    //
    // Windows' Media Engine decodes the video once, straight into graphics-card memory. A small render thread
    // then copies (and scales) each new frame into one swap chain per screen, so three screens showing the
    // same video cost one decoder instead of three. Sound plays once too.
    //
    // Threads: the UI thread creates everything and calls Play/Pause/volume under `gate`. The render thread
    // owns the per-frame work and releases everything when it stops. Media Foundation calls OnEvent on its
    // own worker threads; that never takes `gate` (Shutdown waits for it while we hold the lock).
    class SharedVideo
    {
        class Target
        {
            public object Owner;
            public IntPtr Hwnd, Swap, Tex, Rtv, Surface;   // Surface set = draw with GDI (layered windows)
            public int W, H;
            public volatile bool Paused;
            public bool Drawn;
        }

        readonly object gate = new object();
        readonly List<Target> targets = new List<Target>();
        readonly string url, anchor;
        readonly Action<Size> reportSize;
        volatile string scale;
        IntPtr device, context, factory, manager, engine, notifyPtr;
        // Seamless looping: a second engine waits at the start of the video. Just before the playing one reaches
        // the end, the spare starts, and its first frame follows the last frame of the other. The old engine then
        // rewinds while nobody is watching it, ready for the next loop. (One engine looping on its own has to
        // stop and seek, which shows as a stutter.)
        IntPtr spare, spareNotifyPtr;
        D3.EngineNotify notify, spareNotify;
        volatile bool handoff;
        DateTime handoffSince;
        bool mute;
        double volume, rate = 1;
        public volatile int Seamless, Stalls;
        public volatile int LongestGapMs, LastCutMs;
        static readonly double lead = ReadLead();
        static double ReadLead()
        {
            double v;
            return double.TryParse(Environment.GetEnvironmentVariable("LITEWALL_LEAD"), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out v) ? v : 0.03;
        }
        bool mfStarted;
        Thread thread;
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        volatile bool stop, enginePaused = true, started;
        volatile int videoW, videoH, aspX, aspY, screenCount;
        public volatile bool Faulted;
        public volatile int Frames, Loops, PresentOk, PresentOccluded, PresentOther, LastPresentHr;

        public string Stats()
        {
            return Frames + " frames, " + Seamless + " seamless loops, " + Stalls + " stalls (longest gap " + LongestGapMs + " ms, end cut " + LastCutMs + " ms); presents ok " + PresentOk + ", occluded " + PresentOccluded + ", other " + PresentOther
                + (PresentOther > 0 ? " (last 0x" + LastPresentHr.ToString("X8") + ")" : "");
        }
        DateTime openedAt;
        long fileBytes;
        bool loggedLoop;
        double lastTime;

        // Hot calls, looked up once.
        D3.Tick tick;
        D3.Transfer transfer;
        D3.UintUint present;
        D3.DblRet currentTime, duration;
        D3.ClearRtv clearRtv;

        public SharedVideo(string url, PlaybackOptions o)
        {
            this.url = url;
            scale = o.Scale ?? "fill";
            anchor = o.Anchor ?? "center";
            reportSize = o.ReportSize;
            try
            {
                D3.Check(D3.MFStartup(0x20070, 0), "MFStartup");
                mfStarted = true;
                CreateDevice();

                uint token;
                D3.Check(D3.MFCreateDXGIDeviceManager(out token, out manager), "MFCreateDXGIDeviceManager");
                D3.Check(D3.Fn<D3.PtrUint>(manager, 7)(manager, device, token), "ResetDevice");

                notify = new D3.EngineNotify(OnEvent);
                notifyPtr = Marshal.GetComInterfaceForObject(notify, typeof(D3.IMFMediaEngineNotify));
                engine = MakeEngine(notifyPtr);
                if (Environment.GetEnvironmentVariable("LITEWALL_SINGLE") != "1")
                {
                    try
                    {
                        spareNotify = new D3.EngineNotify(OnSpareEvent);
                        spareNotifyPtr = Marshal.GetComInterfaceForObject(spareNotify, typeof(D3.IMFMediaEngineNotify));
                        spare = MakeEngine(spareNotifyPtr);
                    }
                    catch (Exception ex) { spare = IntPtr.Zero; LiteLog.Write("Seamless looping unavailable: " + ex.Message); }
                }

                tick = D3.Fn<D3.Tick>(engine, 44);
                transfer = D3.Fn<D3.Transfer>(engine, 43);
                currentTime = D3.Fn<D3.DblRet>(engine, 16);
                duration = D3.Fn<D3.DblRet>(engine, 19);
                clearRtv = D3.Fn<D3.ClearRtv>(context, 50);

                mute = o.Mute;
                volume = Math.Max(0, Math.Min(100, o.Volume)) / 100.0;
                rate = o.Rate <= 0 ? 1 : o.Rate;
                Setup(engine, spare == IntPtr.Zero, mute);
                if (spare != IntPtr.Zero) Setup(spare, false, true);
            }
            catch { Release(); throw; }
        }

        void Setup(IntPtr e, bool loop, bool muted)
        {
            D3.Fn<D3.IntArg>(e, 31)(e, loop ? 1 : 0);                  // SetLoop
            D3.Fn<D3.IntArg>(e, 10)(e, 4);                             // SetPreload(automatic)
            D3.Fn<D3.IntArg>(e, 35)(e, muted ? 1 : 0);                 // SetMuted
            D3.Fn<D3.DblArg>(e, 37)(e, volume);
            D3.Fn<D3.DblArg>(e, 22)(e, rate);                          // SetDefaultPlaybackRate
            D3.Fn<D3.DblArg>(e, 24)(e, rate);                          // SetPlaybackRate
        }

        IntPtr MakeEngine(IntPtr callback)
        {
            IntPtr e = IntPtr.Zero;
            {
                IntPtr attrs;
                D3.Check(D3.MFCreateAttributes(out attrs, 3), "MFCreateAttributes");
                try
                {
                    var key = D3.MF_MEDIA_ENGINE_CALLBACK;
                    D3.Check(D3.Fn<D3.SetUnknown>(attrs, 27)(attrs, ref key, callback), "set callback");
                    key = D3.MF_MEDIA_ENGINE_DXGI_MANAGER;
                    D3.Check(D3.Fn<D3.SetUnknown>(attrs, 27)(attrs, ref key, manager), "set DXGI manager");
                    key = D3.MF_MEDIA_ENGINE_VIDEO_OUTPUT_FORMAT;
                    D3.Check(D3.Fn<D3.SetUInt32>(attrs, 21)(attrs, ref key, D3.BGRA), "set output format");

                    var clsid = D3.CLSID_MFMediaEngineClassFactory;
                    var iid = D3.IID_IMFMediaEngineClassFactory;
                    IntPtr cf;
                    D3.Check(D3.CoCreateInstance(ref clsid, IntPtr.Zero, 1, ref iid, out cf), "Media Engine factory");
                    try { D3.Check(D3.Fn<D3.CreateEngine>(cf, 3)(cf, 0, attrs, out e), "create Media Engine"); }
                    finally { Marshal.Release(cf); }
                }
                finally { Marshal.Release(attrs); }
            }
            return e;
        }

        void CreateDevice()
        {
            int level;
            // The graphics card with video decoding first; then without; then Windows' software renderer.
            int hr = D3.D3D11CreateDevice(IntPtr.Zero, 1, IntPtr.Zero, 0x20 | 0x800, null, 0, 7, out device, out level, out context);
            if (hr < 0) hr = D3.D3D11CreateDevice(IntPtr.Zero, 1, IntPtr.Zero, 0x20, null, 0, 7, out device, out level, out context);
            if (hr < 0) hr = D3.D3D11CreateDevice(IntPtr.Zero, 5, IntPtr.Zero, 0x20, null, 0, 7, out device, out level, out context);
            D3.Check(hr, "D3D11CreateDevice");

            // Media Foundation and our render thread share the device, so turn its lock on.
            var iid = D3.IID_ID3D10Multithread;
            IntPtr mt;
            if (Marshal.QueryInterface(device, ref iid, out mt) == 0) { D3.Fn<D3.IntArg>(mt, 5)(mt, 1); Marshal.Release(mt); }

            iid = D3.IID_IDXGIDevice;
            IntPtr dxgiDevice, adapter;
            D3.Check(Marshal.QueryInterface(device, ref iid, out dxgiDevice), "IDXGIDevice");
            try { D3.Check(D3.Fn<D3.PtrOut>(dxgiDevice, 7)(dxgiDevice, out adapter), "GetAdapter"); }
            finally { Marshal.Release(dxgiDevice); }
            try
            {
                iid = D3.IID_IDXGIFactory;
                D3.Check(D3.Fn<D3.GuidOut>(adapter, 6)(adapter, ref iid, out factory), "IDXGIFactory");
            }
            finally { Marshal.Release(adapter); }
        }

        public int ScreenCount { get { return screenCount; } }

        // One screen's window. Call on the UI thread, before Begin.
        public void AddTarget(object owner, IntPtr hwnd) { AddTarget(owner, hwnd, null); }

        // gdi: null = decide from the window (layered windows only update through GDI).
        public void AddTarget(object owner, IntPtr hwnd, bool? gdi)
        {
            D3.RECT rc;
            D3.GetClientRect(hwnd, out rc);
            int w = Math.Max(1, rc.Right - rc.Left), h = Math.Max(1, rc.Bottom - rc.Top);
            bool useGdi = gdi ?? (Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE).ToInt64() & Native.WS_EX_LAYERED) != 0;
            if (useGdi)
            {
                // A texture Windows can hand to GDI; each frame is copied into the window with BitBlt.
                var td = new D3.Texture2DDesc { Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1, Format = D3.BGRA,
                    SampleCount = 1, Usage = 0, BindFlags = 0x20, MiscFlags = 0x200 };
                IntPtr gtex, surf;
                lock (gate)
                {
                    // Screens of the same size show the same picture, so they share one texture: decoded and scaled once.
                    var twin = targets.FirstOrDefault(x => x.Surface != IntPtr.Zero && x.W == w && x.H == h);
                    if (twin != null)
                    {
                        Marshal.AddRef(twin.Tex); Marshal.AddRef(twin.Surface);
                        targets.Add(new Target { Owner = owner, Hwnd = hwnd, Tex = twin.Tex, Surface = twin.Surface, W = w, H = h });
                        screenCount = targets.Count;
                        return;
                    }
                }
                D3.Check(D3.Fn<D3.CreateTexture>(device, 5)(device, ref td, IntPtr.Zero, out gtex), "CreateTexture2D (GDI)");
                var sid = D3.IID_IDXGISurface1;
                int qhr = Marshal.QueryInterface(gtex, ref sid, out surf);
                if (qhr < 0) { Marshal.Release(gtex); D3.Check(qhr, "IDXGISurface1"); }
                lock (gate)
                {
                    targets.Add(new Target { Owner = owner, Hwnd = hwnd, Tex = gtex, Surface = surf, W = w, H = h });
                    screenCount = targets.Count;
                }
                return;
            }
            var desc = new D3.SwapChainDesc
            {
                Width = (uint)w, Height = (uint)h, Format = D3.BGRA, SampleCount = 1,
                BufferUsage = 0x20, BufferCount = 1, OutputWindow = hwnd, Windowed = 1, SwapEffect = 0
            };
            IntPtr swap, tex;
            D3.Check(D3.Fn<D3.CreateSwapChain>(factory, 10)(factory, device, ref desc, out swap), "CreateSwapChain");
            D3.Fn<D3.HwndUint>(factory, 8)(factory, hwnd, 3);   // DXGI leaves the window alone (no Alt+Enter)
            var iid = D3.IID_ID3D11Texture2D;
            int hr = D3.Fn<D3.GetBuffer>(swap, 9)(swap, 0, ref iid, out tex);
            if (hr < 0) { Marshal.Release(swap); D3.Check(hr, "GetBuffer"); }
            if (present == null) present = D3.Fn<D3.UintUint>(swap, 8);
            lock (gate)
            {
                targets.Add(new Target { Owner = owner, Hwnd = hwnd, Swap = swap, Tex = tex, W = w, H = h });
                screenCount = targets.Count;
            }
        }

        public void Begin()
        {
            if (started) return;
            started = true;
            try { fileBytes = new FileInfo(url).Length; } catch { }
            openedAt = DateTime.Now;
            IntPtr b = Marshal.StringToBSTR(url);
            try
            {
                D3.Check(D3.Fn<D3.PtrArg>(engine, 6)(engine, b), "SetSource");
                if (spare != IntPtr.Zero && D3.Fn<D3.PtrArg>(spare, 6)(spare, b) < 0) DropSpare("it couldn't open the video");
            }
            finally { Marshal.FreeBSTR(b); }
            thread = new Thread(Loop) { IsBackground = true, Name = "LiteWall video", Priority = ThreadPriority.AboveNormal };
            thread.Start();
            ApplyPause();
        }

        // ---------- called on the UI thread
        public void SetPaused(object owner, bool p)
        {
            lock (gate) { foreach (var t in targets) if (t.Owner == owner) t.Paused = p; }
            ApplyPause();
        }

        void ApplyPause()
        {
            lock (gate)
            {
                if (stop || engine == IntPtr.Zero || !started) return;
                bool all = targets.Count == 0 || targets.All(t => t.Paused);
                if (all && !enginePaused)
                {
                    enginePaused = true;
                    D3.Fn<D3.NoArg>(engine, 33)(engine);
                    if (handoff) D3.Fn<D3.NoArg>(spare, 33)(spare);
                }
                else if (!all && enginePaused)
                {
                    enginePaused = false;
                    D3.Fn<D3.NoArg>(engine, 32)(engine);
                    if (handoff) D3.Fn<D3.NoArg>(spare, 32)(spare);
                    wake.Set();
                }
            }
        }

        public void SetScale(string s) { scale = s ?? "fill"; lock (gate) foreach (var t in targets) t.Drawn = false; }

        public void SetSound(bool on, int volume)
        {
            lock (gate)
            {
                if (stop || engine == IntPtr.Zero) return;
                mute = !on;
                this.volume = Math.Max(0, Math.Min(100, volume)) / 100.0;
                D3.Fn<D3.IntArg>(engine, 35)(engine, mute ? 1 : 0);
                D3.Fn<D3.DblArg>(engine, 37)(engine, this.volume);
                if (spare != IntPtr.Zero) D3.Fn<D3.DblArg>(spare, 37)(spare, this.volume);
            }
        }

        public void SetVolume(int volume)
        {
            lock (gate)
            {
                if (stop || engine == IntPtr.Zero) return;
                this.volume = Math.Max(0, Math.Min(100, volume)) / 100.0;
                D3.Fn<D3.DblArg>(engine, 37)(engine, this.volume);
                if (spare != IntPtr.Zero) D3.Fn<D3.DblArg>(spare, 37)(spare, this.volume);
            }
        }

        public void Dispose()
        {
            lock (gate) stop = true;   // from here on the UI thread never touches the engine
            wake.Set();
            if (thread == null) Release();
            else if (!thread.Join(3000)) LiteLog.Write("The video thread was slow to stop.");
        }

        // ---------- Media Foundation worker thread
        void OnEvent(uint ev, IntPtr p1, uint p2)
        {
            if (stop) return;
            if (ev == 10)   // LOADEDMETADATA
            {
                uint w = 0, h = 0, ax = 0, ay = 0;
                D3.Fn<D3.TwoUints>(engine, 40)(engine, out w, out h);
                if (D3.Fn<D3.TwoUints>(engine, 41)(engine, out ax, out ay) == 0 && ax > 0 && ay > 0) { aspX = (int)ax; aspY = (int)ay; }
                videoW = (int)w; videoH = (int)h;
                openedAt = DateTime.Now;
                int n = screenCount;
                LiteLog.Write("Video opened: " + Path.GetFileName(url) + " (" + w + "x" + h + ", " + (fileBytes / 1048576) + " MB), decoded once for "
                    + n + (n == 1 ? " screen" : " screens"));
                if (reportSize != null && w > 0 && h > 0) { try { reportSize(new Size((int)w, (int)h)); } catch { } }
            }
            else if (ev == 5) Fault("Media Engine error " + (long)p1 + ", 0x" + p2.ToString("X8"));
            else if (ev == 1012) Fault("the graphics device was lost");
            else if (ev == 1014) Fault("a video rendering error, 0x" + p2.ToString("X8"));
        }

        void OnSpareEvent(uint ev, IntPtr p1, uint p2)
        {
            if (stop) return;
            if (ev == 5 || ev == 1014) spareFailed = true;
        }
        volatile bool spareFailed;

        // Called with `gate` held or before the render thread runs.
        void DropSpare(string why)
        {
            if (spare == IntPtr.Zero) return;
            LiteLog.Write("Seamless looping turned off: " + why + ".");
            try { D3.Fn<D3.NoArg>(spare, 42)(spare); } catch { }
            Marshal.Release(spare);
            spare = IntPtr.Zero;
            handoff = false;
            if (engine != IntPtr.Zero)
            {
                D3.Fn<D3.IntArg>(engine, 31)(engine, 1);   // let the engine loop by itself
                if (D3.Fn<D3.NoArg>(engine, 27)(engine) != 0) { D3.Fn<D3.DblArg>(engine, 17)(engine, 0); if (!enginePaused) D3.Fn<D3.NoArg>(engine, 32)(engine); }
            }
        }

        void Fault(string why)
        {
            if (Faulted) return;
            Faulted = true;
            LiteLog.Write("Shared video stopped: " + why);
        }

        // ---------- render thread
        void Loop()
        {
            // Look for a new frame about every millisecond while a video plays (each look is very cheap).
            // Tested on Windows: waiting for each screen refresh, or napping between frames, drops frames.
            D3.timeBeginPeriod(1);
            var done = new HashSet<IntPtr>();
            var src = new D3.NRect();
            var dst = new D3.RECT();
            var border = new D3.MFARGB { A = 255 };
            try
            {
                while (!stop && !Faulted)
                {
                    if (enginePaused) { wake.WaitOne(500); continue; }
                    Loops++;
                    long pts;
                    if (spareFailed) { spareFailed = false; lock (gate) DropSpare("the second decoder reported an error"); }
                    if (spare != IntPtr.Zero && !handoff)
                    {
                        // Start the spare a few frames before the end, so its first frame is ready in time.
                        double d = duration(engine), now0 = currentTime(engine);
                        if (d > 0.5 && !double.IsNaN(d) && !double.IsInfinity(d) && now0 >= d - lead * rate)
                            lock (gate)
                                if (!stop && !enginePaused && spare != IntPtr.Zero)
                                {
                                    D3.Fn<D3.NoArg>(spare, 32)(spare);
                                    handoff = true;
                                    handoffSince = DateTime.Now;
                                }
                    }
                    bool fresh;
                    if (handoff && tick(spare, out pts) == 0)
                    {
                        // The spare has its first frame: it takes over, and the old engine rewinds out of sight.
                        lock (gate)
                        {
                            var old = engine;
                            LastCutMs = (int)Math.Round((duration(old) - currentTime(old)) * 1000);
                            engine = spare; spare = old; handoff = false;
                            D3.Fn<D3.IntArg>(engine, 35)(engine, mute ? 1 : 0);
                            D3.Fn<D3.IntArg>(spare, 35)(spare, 1);
                            D3.Fn<D3.NoArg>(spare, 33)(spare);
                            D3.Fn<D3.DblArg>(spare, 17)(spare, 0);
                        }
                        Seamless++;
                        LoggedLoop();
                        fresh = true;
                    }
                    else
                    {
                        fresh = tick(engine, out pts) == 0;
                        if (handoff && (DateTime.Now - handoffSince).TotalSeconds > 2)
                            lock (gate) DropSpare("the second decoder didn't start in time");
                    }
                    if (!fresh) { Thread.Sleep(1); continue; }   // no new frame yet

                    Target[] list;
                    lock (gate) list = targets.ToArray();
                    done.Clear();
                    foreach (var t in list)
                    {
                        if (t.Paused && t.Drawn) continue;
                        if (!done.Contains(t.Tex))
                        {
                            bool bars = Rects(t, ref src, ref dst);
                            if (bars) Clear(t);
                            int thr = transfer(engine, t.Tex, ref src, ref dst, ref border);
                            if (thr < 0) { Fault("TransferVideoFrame 0x" + thr.ToString("X8")); break; }
                            done.Add(t.Tex);
                        }
                        int hr;
                        if (t.Surface != IntPtr.Zero) { hr = Blit(t); if (hr < 0) { PresentOther++; LastPresentHr = hr; } else PresentOk++; t.Drawn = true; continue; }
                        hr = present(t.Swap, 0, 0);
                        if (hr == 0) PresentOk++;
                        else if (hr == 0x087A0001) PresentOccluded++;
                        else { PresentOther++; LastPresentHr = hr; }
                        if (hr == unchecked((int)0x887A0005) || hr == unchecked((int)0x887A0007)) { Fault("the graphics device was reset"); break; }
                        t.Drawn = true;
                    }
                    Frames++;
                    var nowT = DateTime.Now;
                    if (Frames > 30)
                    {
                        int gap = (int)(nowT - lastFrameAt).TotalMilliseconds;
                        if (gap > LongestGapMs) LongestGapMs = gap;
                        if (gap > 150) Stalls++;
                    }
                    lastFrameAt = nowT;
                    Thread.Sleep(1);

                    if (spare == IntPtr.Zero)
                    {
                        double now = currentTime(engine);
                        if (now + 0.5 < lastTime) LoggedLoop();
                        lastTime = now;
                    }
                }
            }
            catch (Exception ex) { Fault(ex.Message); LiteLog.Crash("video thread", ex); }
            finally { D3.timeEndPeriod(1); Release(); }
        }

        DateTime lastFrameAt;

        void LoggedLoop()
        {
            if (loggedLoop) return;
            loggedLoop = true;
            double secs = (DateTime.Now - openedAt).TotalSeconds;
            string bitrate = secs > 1 && fileBytes > 0 ? ", about " + Math.Round(fileBytes * 8 / secs / 1e6) + " Mbit/s" : "";
            LiteLog.Write("Video reached its end after about " + Math.Round(secs) + " s" + bitrate + "; looping" + (spare != IntPtr.Zero || Seamless > 0 ? " seamlessly." : "."));
        }

        // Source and destination rectangles for one screen. Returns true when there are black bars to paint.
        bool Rects(Target t, ref D3.NRect s, ref D3.RECT d)
        {
            s.left = 0; s.top = 0; s.right = 1; s.bottom = 1;
            d.Left = 0; d.Top = 0; d.Right = t.W; d.Bottom = t.H;
            int vw = videoW, vh = videoH;
            if (vw <= 0 || vh <= 0) return false;
            double vAR = aspX > 0 && aspY > 0 ? (double)aspX / aspY : (double)vw / vh;
            double sAR = (double)t.W / t.H;
            string sc = scale;
            if (sc == "stretch") return false;
            if (sc == "fit")
            {
                if (vAR > sAR) { int h = (int)Math.Round(t.W / vAR); d.Top = (t.H - h) / 2; d.Bottom = d.Top + h; }
                else if (vAR < sAR) { int w = (int)Math.Round(t.H * vAR); d.Left = (t.W - w) / 2; d.Right = d.Left + w; }
                return d.Top > 0 || d.Left > 0;
            }
            // fill: crop to the screen's shape, keeping the chosen side in view
            if (vAR > sAR)
            {
                float f = (float)(sAR / vAR);
                s.left = anchor == "left" ? 0 : anchor == "right" ? 1 - f : (1 - f) / 2;
                s.right = s.left + f;
            }
            else if (vAR < sAR)
            {
                float f = (float)(vAR / sAR);
                s.top = anchor == "top" ? 0 : anchor == "bottom" ? 1 - f : (1 - f) / 2;
                s.bottom = s.top + f;
            }
            return false;
        }

        D3.GetDcFn surfGetDc;
        D3.PtrArg surfReleaseDc;

        int Blit(Target t)
        {
            if (surfGetDc == null) { surfGetDc = D3.Fn<D3.GetDcFn>(t.Surface, 11); surfReleaseDc = D3.Fn<D3.PtrArg>(t.Surface, 12); }
            IntPtr src;
            int hr = surfGetDc(t.Surface, 0, out src);
            if (hr < 0) return hr;
            try
            {
                IntPtr dst = D3.GetDC(t.Hwnd);
                if (dst == IntPtr.Zero) return 0;
                try { D3.BitBlt(dst, 0, 0, t.W, t.H, src, 0, 0, 0x00CC0020); }
                finally { D3.ReleaseDC(t.Hwnd, dst); }
            }
            finally { surfReleaseDc(t.Surface, IntPtr.Zero); }
            return 0;
        }

        void Clear(Target t)
        {
            if (t.Rtv == IntPtr.Zero)
            {
                IntPtr rtv;
                if (D3.Fn<D3.CreateRtv>(device, 9)(device, t.Tex, IntPtr.Zero, out rtv) < 0) return;
                t.Rtv = rtv;
            }
            clearRtv(context, t.Rtv, new float[] { 0, 0, 0, 1 });
        }

        void Release()
        {
            lock (gate)
            {
                stop = true;
                if (engine != IntPtr.Zero)
                {
                    try { D3.Fn<D3.NoArg>(engine, 42)(engine); } catch { }   // Shutdown
                    Marshal.Release(engine);
                    engine = IntPtr.Zero;
                }
                if (spare != IntPtr.Zero)
                {
                    try { D3.Fn<D3.NoArg>(spare, 42)(spare); } catch { }
                    Marshal.Release(spare);
                    spare = IntPtr.Zero;
                }
                if (spareNotifyPtr != IntPtr.Zero) { Marshal.Release(spareNotifyPtr); spareNotifyPtr = IntPtr.Zero; }
                foreach (var t in targets)
                {
                    if (t.Rtv != IntPtr.Zero) Marshal.Release(t.Rtv);
                    if (t.Surface != IntPtr.Zero) Marshal.Release(t.Surface);
                    if (t.Tex != IntPtr.Zero) Marshal.Release(t.Tex);
                    if (t.Swap != IntPtr.Zero) Marshal.Release(t.Swap);
                }
                targets.Clear();
                if (notifyPtr != IntPtr.Zero) { Marshal.Release(notifyPtr); notifyPtr = IntPtr.Zero; }
                if (manager != IntPtr.Zero) { Marshal.Release(manager); manager = IntPtr.Zero; }
                if (factory != IntPtr.Zero) { Marshal.Release(factory); factory = IntPtr.Zero; }
                if (context != IntPtr.Zero) { Marshal.Release(context); context = IntPtr.Zero; }
                if (device != IntPtr.Zero) { Marshal.Release(device); device = IntPtr.Zero; }
                if (mfStarted) { mfStarted = false; D3.MFShutdown(); }
            }
        }

        // ---------- self-test (LiteWall.exe --engine-test video.mp4 result.txt): checks the shared decoder on this PC
        public static void SelfTest(string video, string resultPath)
        {
            var log = new StringBuilder();
            Action<string> say = delegate(string s) { log.AppendLine(s); };
            SharedVideo sv = null;
            var forms = new List<Form>();
            try
            {
                sv = new SharedVideo(video, new PlaybackOptions { Scale = "fill", Mute = true });
                say("engine: created");
                for (int i = 0; i < 3; i++)
                {
                    var f = new Form { FormBorderStyle = FormBorderStyle.None, StartPosition = FormStartPosition.Manual,
                        Location = new Point(20 + i * 340, 20), ClientSize = new Size(320, 180), TopMost = true, BackColor = Color.Green };
                    f.Show();
                    if (i >= 1)
                    {
                        // Like the 24H2 "ModernLayered" host.
                        long ex = Native.GetWindowLong(f.Handle, Native.GWL_EXSTYLE).ToInt64();
                        Native.SetWindowLong(f.Handle, Native.GWL_EXSTYLE, new IntPtr(ex | Native.WS_EX_LAYERED));
                        Native.SetLayeredWindowAttributes(f.Handle, 0, 255, Native.LWA_ALPHA);
                    }
                    forms.Add(f);
                    sv.AddTarget(f, f.Handle, i == 2 ? (bool?)false : null);
                }
                say("windows: plain (DXGI), layered (GDI), layered (DXGI)");
                sv.Begin();
                var until = DateTime.Now.AddSeconds(2);
                while (DateTime.Now < until && !sv.Faulted) { Application.DoEvents(); Thread.Sleep(15); }
                int f0 = sv.Frames, l0 = sv.Loops;
                var cpu0 = Process.GetCurrentProcess().TotalProcessorTime;
                until = DateTime.Now.AddSeconds(11);
                while (DateTime.Now < until && !sv.Faulted) { Application.DoEvents(); Thread.Sleep(15); }
                say("steady rate: " + (sv.Frames - f0) / 11.0 + " frames/s, " + (sv.Loops - l0) / 11.0 + " checks/s, CPU "
                    + Math.Round((Process.GetCurrentProcess().TotalProcessorTime - cpu0).TotalMilliseconds / 11000.0 / Environment.ProcessorCount * 100, 1) + "% of the PC");
                string[] first = forms.Select(f => Patch(f)).ToArray();
                Thread.Sleep(400);
                string[] second = forms.Select(f => Patch(f)).ToArray();
                for (int i = 0; i < forms.Count; i++) say("window " + i + " moving: " + (first[i] != second[i]) + " (" + first[i] + ")");
                say("memory: " + (Process.GetCurrentProcess().PrivateMemorySize64 / 1048576) + " MB private");
                string w0 = ScreenPixel(forms[0]), w1 = ScreenPixel(forms[1]);
                foreach (var f in forms) sv.SetPaused(f, true);
                Thread.Sleep(300);
                say("stats: " + sv.Stats());
                say("faulted: " + sv.Faulted + "; frames: " + sv.Frames + "; video " + sv.videoW + "x" + sv.videoH + " aspect " + sv.aspX + ":" + sv.aspY);
                foreach (var mode in new[] { "stretch", "fit", "fill" }) say("pixels " + mode + ": " + sv.Probe(mode));
                say("window pixels while playing: normal " + w0 + ", layered " + w1);
            }
            catch (Exception ex) { say("FAILED: " + ex.Message); }
            finally
            {
                if (sv != null) sv.Dispose();
                foreach (var f in forms) f.Close();
                File.WriteAllText(resultPath, log.ToString());
            }
        }

        // LiteWall.exe --desktop-test video.mp4 result.txt: plays on the real desktop layer and checks the picture moves.
        public static void DesktopTest(string video, string resultPath)
        {
            var log = new StringBuilder();
            Action<string> say = delegate(string s) { log.AppendLine(s); };
            Action<double> pump = delegate(double secs)
            {
                var until = DateTime.Now.AddSeconds(secs);
                while (DateTime.Now < until) { Application.DoEvents(); Thread.Sleep(10); }
            };
            try
            {
                var desk = Desktop.Find("auto");
                if (desk == null) { say("no desktop found"); return; }
                say("desktop: modern=" + desk.Modern + " os=" + Environment.OSVersion.Version);
                var scr = Screen.PrimaryScreen;
                foreach (bool layered in new[] { false, true })
                foreach (bool shared in new[] { true, false })
                {
                    var st = new Settings();
                    st.ModernLayered = layered;
                    var o = new PlaybackOptions { Scale = "fill", Mute = true, File = video };
                    SharedVideo sv = null;
                    var p = new Player(scr.DeviceName, scr.Bounds, video);
                    try
                    {
                        if (shared) sv = new SharedVideo(video, o);
                        p.Start(st, desk, o, sv);
                        if (sv != null) sv.Begin();
                        pump(3);
                        try
                        {
                            using (var shot = new Bitmap(scr.Bounds.Width, scr.Bounds.Height))
                            {
                                using (var g = Graphics.FromImage(shot)) g.CopyFromScreen(scr.Bounds.Location, Point.Empty, shot.Size);
                                shot.Save(Path.Combine(Path.GetDirectoryName(resultPath), (layered ? "layered" : "plain") + "-" + (shared ? "shared" : "classic") + ".png"));
                            }
                        }
                        catch { }
                        string a = Grab(scr.Bounds); pump(0.4);
                        string b = Grab(scr.Bounds); pump(0.4);
                        string c = Grab(scr.Bounds);
                        say((layered ? "layered" : "plain") + " + " + (shared ? "shared" : "classic") + ": moving=" + (a != b || b != c)
                            + " sample " + a.Substring(0, Math.Min(24, a.Length)) + (sv != null ? "; " + sv.Stats() : ""));
                    }
                    catch (Exception ex) { say((layered ? "layered" : "plain") + " + " + (shared ? "shared" : "classic") + ": FAILED " + ex.Message); }
                    finally
                    {
                        if (sv != null) sv.Dispose();
                        p.Stop();
                        pump(0.5);
                    }
                }
            }
            catch (Exception ex) { say("FAILED: " + ex); }
            finally { File.WriteAllText(resultPath, log.ToString()); }
        }

        static string Grab(Rectangle screen)
        {
            using (var bmp = new Bitmap(320, 180))
            {
                using (var g = Graphics.FromImage(bmp))
                    g.CopyFromScreen(screen.X + screen.Width / 2 - 160, screen.Y + screen.Height / 2 - 90, 0, 0, bmp.Size);
                var sb = new StringBuilder();
                var c0 = bmp.GetPixel(160, 90);
                sb.Append(c0.R + "," + c0.G + "," + c0.B + " #");
                long h = 17;
                for (int y = 0; y < 180; y += 6) for (int x = 0; x < 320; x += 6) h = h * 31 + bmp.GetPixel(x, y).ToArgb();
                sb.Append(h.ToString("X"));
                return sb.ToString();
            }
        }

        static string Patch(Form f)
        {
            try
            {
                using (var bmp = new Bitmap(f.ClientSize.Width, f.ClientSize.Height))
                {
                    using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(f.PointToScreen(Point.Empty), Point.Empty, bmp.Size);
                    long h = 17;
                    for (int y = 0; y < bmp.Height; y += 5) for (int x = 0; x < bmp.Width; x += 5) h = h * 31 + bmp.GetPixel(x, y).ToArgb();
                    var c = bmp.GetPixel(bmp.Width / 2, bmp.Height / 2);
                    return c.R + "," + c.G + "," + c.B + " #" + h.ToString("X");
                }
            }
            catch (Exception ex) { return "n/a " + ex.Message; }
        }

        static string ScreenPixel(Form f)
        {
            try
            {
                using (var bmp = new Bitmap(1, 1))
                using (var g = Graphics.FromImage(bmp))
                {
                    var p = f.PointToScreen(new Point(f.ClientSize.Width / 2, f.ClientSize.Height / 2));
                    g.CopyFromScreen(p, Point.Empty, new Size(1, 1));
                    var c = bmp.GetPixel(0, 0);
                    return c.R + "," + c.G + "," + c.B;
                }
            }
            catch (Exception ex) { return "n/a (" + ex.Message + ")"; }
        }

        // Draws the current frame into a 320x100 test texture painted green, and reads back the left edge and the centre.
        string Probe(string mode)
        {
            const int W = 320, H = 100;
            IntPtr tex = IntPtr.Zero, stage = IntPtr.Zero, rtv = IntPtr.Zero;
            try
            {
                var td = new D3.Texture2DDesc { Width = W, Height = H, MipLevels = 1, ArraySize = 1, Format = D3.BGRA, SampleCount = 1, Usage = 0, BindFlags = 0x20 };
                D3.Check(D3.Fn<D3.CreateTexture>(device, 5)(device, ref td, IntPtr.Zero, out tex), "CreateTexture2D");
                td.Usage = 3; td.BindFlags = 0; td.CPUAccessFlags = 0x20000;
                D3.Check(D3.Fn<D3.CreateTexture>(device, 5)(device, ref td, IntPtr.Zero, out stage), "CreateTexture2D staging");
                D3.Check(D3.Fn<D3.CreateRtv>(device, 9)(device, tex, IntPtr.Zero, out rtv), "CreateRenderTargetView");
                clearRtv(context, rtv, new float[] { 0, 1, 0, 1 });
                var t = new Target { W = W, H = H };
                string old = scale; scale = mode;
                var s = new D3.NRect(); var d = new D3.RECT(); var border = new D3.MFARGB { A = 255 };
                Rects(t, ref s, ref d);
                scale = old;
                int hr = transfer(engine, tex, ref s, ref d, ref border);
                if (hr < 0) return "transfer failed 0x" + hr.ToString("X8");
                D3.Fn<D3.TwoPtrs>(context, 47)(context, stage, tex);   // CopyResource
                D3.Mapped m;
                D3.Check(D3.Fn<D3.Map>(context, 14)(context, stage, 0, 1, 0, out m), "Map");
                try
                {
                    Func<int, int, string> px = delegate(int x, int y)
                    {
                        int v = Marshal.ReadInt32(m.Data, y * (int)m.RowPitch + x * 4);
                        return ((v >> 16) & 255) + "," + ((v >> 8) & 255) + "," + (v & 255);
                    };
                    return "edge " + px(4, 50) + " centre " + px(160, 50);
                }
                finally { D3.Fn<D3.PtrUint>(context, 15)(context, stage, 0); }   // Unmap
            }
            catch (Exception ex) { return "failed: " + ex.Message; }
            finally
            {
                if (rtv != IntPtr.Zero) Marshal.Release(rtv);
                if (stage != IntPtr.Zero) Marshal.Release(stage);
                if (tex != IntPtr.Zero) Marshal.Release(tex);
            }
        }
    }

    // ------------------------------------------------------------------ Direct3D 11, DXGI and Media Engine plumbing (raw COM calls)
    static class D3
    {
        public const int BGRA = 87;   // DXGI_FORMAT_B8G8R8A8_UNORM

        public static readonly Guid CLSID_MFMediaEngineClassFactory = new Guid("B44392DA-499B-446b-A4CB-005FEAD0E6D5");
        public static readonly Guid IID_IMFMediaEngineClassFactory = new Guid("4D645ACE-26AA-4688-9BE1-DF3516990B93");
        public static readonly Guid MF_MEDIA_ENGINE_CALLBACK = new Guid("c60381b8-83a4-41f8-a3d0-de05076849a9");
        public static readonly Guid MF_MEDIA_ENGINE_DXGI_MANAGER = new Guid("065702da-1094-486d-8617-ee7cc4ee4648");
        public static readonly Guid MF_MEDIA_ENGINE_VIDEO_OUTPUT_FORMAT = new Guid("5066893c-8cf9-42bc-8b8a-472212e52726");
        public static readonly Guid IID_ID3D10Multithread = new Guid("9B7E4E00-342C-4106-A19F-4F2704F689F0");
        public static readonly Guid IID_IDXGIDevice = new Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
        public static readonly Guid IID_IDXGIFactory = new Guid("7b7166ec-21c7-44ae-b21a-c9ae321ae369");
        public static readonly Guid IID_IDXGISurface1 = new Guid("4AE63092-6327-4c1b-80AE-BFE12EA32B86");
        public static readonly Guid IID_ID3D11Texture2D = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

        public static void Check(int hr, string what)
        {
            if (hr < 0) throw new Exception(what + " failed (0x" + hr.ToString("X8") + ")");
        }

        // The function in slot `slot` of a COM object's table.
        public static T Fn<T>(IntPtr obj, int slot) where T : class
        {
            IntPtr fn = Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj), slot * IntPtr.Size);
            return (T)(object)Marshal.GetDelegateForFunctionPointer(fn, typeof(T));
        }

        public delegate int NoArg(IntPtr self);
        public delegate int IntArg(IntPtr self, int v);
        public delegate int DblArg(IntPtr self, double v);
        public delegate double DblRet(IntPtr self);
        public delegate int PtrArg(IntPtr self, IntPtr p);
        public delegate int PtrUint(IntPtr self, IntPtr p, uint v);
        public delegate int PtrOut(IntPtr self, out IntPtr o);
        public delegate int GuidOut(IntPtr self, ref Guid iid, out IntPtr o);
        public delegate int HwndUint(IntPtr self, IntPtr hwnd, uint flags);
        public delegate int UintUint(IntPtr self, uint a, uint b);
        public delegate int TwoUints(IntPtr self, out uint a, out uint b);
        public delegate int GetBuffer(IntPtr self, uint index, ref Guid iid, out IntPtr o);
        public delegate int CreateSwapChain(IntPtr self, IntPtr device, ref SwapChainDesc desc, out IntPtr swap);
        public delegate int SetUnknown(IntPtr self, ref Guid key, IntPtr value);
        public delegate int SetUInt32(IntPtr self, ref Guid key, int value);
        public delegate int CreateEngine(IntPtr self, uint flags, IntPtr attrs, out IntPtr engine);
        public delegate int Tick(IntPtr self, out long pts);
        public delegate int GetDcFn(IntPtr self, int discard, out IntPtr hdc);
        public delegate int Transfer(IntPtr self, IntPtr dst, ref NRect src, ref RECT dstRect, ref MFARGB border);
        public delegate int CreateRtv(IntPtr self, IntPtr resource, IntPtr desc, out IntPtr rtv);
        public delegate void ClearRtv(IntPtr self, IntPtr rtv, float[] rgba);
        public delegate int CreateTexture(IntPtr self, ref Texture2DDesc desc, IntPtr init, out IntPtr tex);
        public delegate void TwoPtrs(IntPtr self, IntPtr a, IntPtr b);
        public delegate int Map(IntPtr self, IntPtr resource, uint sub, int type, uint flags, out Mapped m);

        [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] public struct NRect { public float left, top, right, bottom; }
        [StructLayout(LayoutKind.Sequential)] public struct MFARGB { public byte B, G, R, A; }
        [StructLayout(LayoutKind.Sequential)] public struct Mapped { public IntPtr Data; public uint RowPitch, DepthPitch; }

        [StructLayout(LayoutKind.Sequential)]
        public struct SwapChainDesc
        {
            public uint Width, Height, RefreshNum, RefreshDen;
            public int Format, ScanlineOrdering, Scaling;
            public uint SampleCount, SampleQuality, BufferUsage, BufferCount;
            public IntPtr OutputWindow;
            public int Windowed, SwapEffect;
            public uint Flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct Texture2DDesc
        {
            public uint Width, Height, MipLevels, ArraySize;
            public int Format;
            public uint SampleCount, SampleQuality;
            public int Usage;
            public uint BindFlags, CPUAccessFlags, MiscFlags;
        }

        [ComImport, Guid("fee7c112-e776-42b5-9bbf-0048524e2bd5"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IMFMediaEngineNotify
        {
            [PreserveSig] int EventNotify(uint ev, IntPtr param1, uint param2);
        }

        [ClassInterface(ClassInterfaceType.None)]
        public class EngineNotify : IMFMediaEngineNotify
        {
            readonly Action<uint, IntPtr, uint> onEvent;
            public EngineNotify(Action<uint, IntPtr, uint> onEvent) { this.onEvent = onEvent; }
            public int EventNotify(uint ev, IntPtr param1, uint param2)
            {
                try { onEvent(ev, param1, param2); } catch { }
                return 0;
            }
        }

        [DllImport("d3d11.dll")]
        public static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software, uint flags,
            int[] levels, uint levelCount, uint sdkVersion, out IntPtr device, out int level, out IntPtr context);
        [DllImport("mfplat.dll")] public static extern int MFStartup(int version, int flags);
        [DllImport("mfplat.dll")] public static extern int MFShutdown();
        [DllImport("mfplat.dll")] public static extern int MFCreateDXGIDeviceManager(out uint token, out IntPtr manager);
        [DllImport("mfplat.dll")] public static extern int MFCreateAttributes(out IntPtr attrs, uint size);
        [DllImport("ole32.dll")] public static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, uint ctx, ref Guid iid, out IntPtr obj);
        [DllImport("dwmapi.dll")] public static extern int DwmFlush();
        [DllImport("winmm.dll")] public static extern int timeBeginPeriod(uint ms);
        [DllImport("winmm.dll")] public static extern int timeEndPeriod(uint ms);
        [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr hwnd, out RECT r);
        [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
        [DllImport("gdi32.dll")] public static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
    }

    class HostForm : Form
    {
        public HostForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            BackColor = Color.Black;
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-32000, -32000);
            Size = new Size(1, 1);
            Text = "LiteWall video";
        }
        protected override bool ShowWithoutActivation { get { return true; } }
        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE;
                return cp;
            }
        }
    }

    class Player
    {
        public readonly string Device;
        public readonly Rectangle Bounds;
        public readonly string VideoPath;
        public bool? PausedState;   // what we last told the player (null = unknown)
        public readonly DateTime StartedAt = DateTime.Now;
        HostForm host;
        MfPlayer mf;
        SharedVideo shared;   // when set, one decoder feeds this screen and the others showing the same video

        public Player(string device, Rectangle bounds, string video)
        {
            Device = device; Bounds = bounds; VideoPath = video;
        }

        public bool Start(Settings s, DesktopInfo d, PlaybackOptions o, SharedVideo sv)
        {
            host = new HostForm();
            host.Show();
            IntPtr h = host.Handle;

            // Turn our window into a child of the desktop layer.
            long style = Native.GetWindowLong(h, Native.GWL_STYLE).ToInt64();
            style &= ~(long)(Native.WS_POPUP | Native.WS_CAPTION | Native.WS_THICKFRAME);
            style |= Native.WS_CHILD | Native.WS_CLIPCHILDREN | Native.WS_CLIPSIBLINGS | Native.WS_VISIBLE;
            Native.SetWindowLong(h, Native.GWL_STYLE, new IntPtr(style));
            Native.SetParent(h, d.Parent);

            if (d.Modern && s.ModernLayered)
            {
                long ex = Native.GetWindowLong(h, Native.GWL_EXSTYLE).ToInt64();
                Native.SetWindowLong(h, Native.GWL_EXSTYLE, new IntPtr(ex | Native.WS_EX_LAYERED));
                Native.SetLayeredWindowAttributes(h, 0, 255, Native.LWA_ALPHA);
            }

            Native.RECT pr;
            Native.GetWindowRect(d.Parent, out pr);
            int x = Bounds.X - pr.Left, y = Bounds.Y - pr.Top;
            IntPtr after = d.Modern ? d.DefView : Native.HWND_TOP;   // just below the icons in 24H2 mode
            Native.SetWindowPos(h, after, x, y, Bounds.Width, Bounds.Height,
                Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW | Native.SWP_FRAMECHANGED);

            if (sv != null)
            {
                try { sv.AddTarget(this, h); shared = sv; return true; }
                catch (Exception ex) { LiteLog.Write("Shared video couldn't use this screen (" + ex.Message + "); playing it separately."); }
            }
            try
            {
                mf = new MfPlayer(host, o.File ?? VideoPath, o);
                return true;
            }
            catch (Exception ex)
            {
                LiteLog.Write("MFPlay start failed for " + VideoPath + ": " + ex.Message);
                Stop();
                return false;
            }
        }

        public bool Alive { get { return shared != null ? !shared.Faulted : mf != null && !mf.Faulted; } }
        public bool IsShared { get { return shared != null; } }

        public void SetScale(string scale) { if (shared != null) shared.SetScale(scale); else if (mf != null) mf.SetScale(scale); }
        public void SetPaused(bool p) { if (shared != null) shared.SetPaused(this, p); else if (mf != null) mf.SetPaused(p); }
        public void SetVolume(int v) { if (shared != null) shared.SetVolume(v); else if (mf != null) mf.SetVolume(v); }
        public void SetSound(bool on, int vol) { if (shared != null) shared.SetSound(on, vol); else if (mf != null) { mf.SetMute(!on); mf.SetVolume(vol); } }

        public void Stop()
        {
            try { if (mf != null) mf.Dispose(); } catch { }
            mf = null;
            shared = null;   // the tray app disposes shared decoders before stopping players
            try { if (host != null) { host.Close(); host.Dispose(); } } catch { }
            host = null;
        }
    }

    // ------------------------------------------------------------------ Media Foundation (MFPlay) wrapper
    //
    // One MfPlayer drives one video in one window, using the decoder built into Windows.
    // All calls into the COM player happen on the UI thread: the constructor runs there,
    // and MFPlay's events are marshalled back there with BeginInvoke before we touch it.
    class MfPlayer
    {
        Mf.IMFPMediaPlayer player;
        readonly Form host;
        readonly Mf.Callback cb;     // kept alive so its COM wrapper isn't collected
        volatile bool disposed;
        string scale;
        float vol;
        bool mute;
        bool wantPause;
        bool ready;
        bool loggedLoop;
        DateTime openedAt = DateTime.Now;
        long fileBytes;
        public volatile bool Faulted;

        readonly string url;
        readonly string anchor;   // which part of the video stays in view when Fill crops
        readonly Action<Size> reportSize;
        readonly float rate;      // playback speed

        public MfPlayer(Form host, string url, PlaybackOptions o)
        {
            this.host = host;
            this.url = url;
            scale = o.Scale;
            anchor = o.Anchor ?? "center";
            reportSize = o.ReportSize;
            rate = o.Rate <= 0 ? 1f : o.Rate;
            vol = Math.Max(0, Math.Min(100, o.Volume)) / 100f;
            mute = o.Mute;

            cb = new Mf.Callback(OnEvent);
            Mf.Check(Mf.MFPCreateMediaPlayer(null, false, 0, cb, host.Handle, out player), "MFPCreateMediaPlayer");

            IntPtr item;
            Mf.Check(player.CreateMediaItemFromURL(url, true, UIntPtr.Zero, out item), "CreateMediaItemFromURL");
            try { Mf.Check(player.SetMediaItem(item), "SetMediaItem"); }
            finally { if (item != IntPtr.Zero) Marshal.Release(item); }
            // Playback starts, scale/volume are applied, and looping is armed when the
            // MEDIAITEM_SET event arrives (see OnEvent / HandleUi).
        }

        // Called on a Media Foundation worker thread.
        void OnEvent(int type, int hr)
        {
            if (disposed) return;
            if (type == Mf.EVENT_ERROR) { Faulted = true; LiteLog.Write("MFPlay error 0x" + hr.ToString("X8")); return; }
            if (type != Mf.EVENT_MEDIAITEM_SET && type != Mf.EVENT_PLAYBACK_ENDED) return;
            try { if (host != null && host.IsHandleCreated) host.BeginInvoke((Action)delegate { HandleUi(type); }); }
            catch { }
        }

        void HandleUi(int type)
        {
            if (disposed || player == null) return;
            try
            {
                if (type == Mf.EVENT_MEDIAITEM_SET)
                {
                    openedAt = DateTime.Now;
                    string size = "";
                    try
                    {
                        Mf.SIZE v, ar;
                        if (player.GetNativeVideoSize(out v, out ar) == 0)
                        {
                            size = v.cx + "x" + v.cy + ", ";
                            if (reportSize != null && v.cx > 0 && v.cy > 0) reportSize(new Size(v.cx, v.cy));
                        }
                    }
                    catch { }
                    long bytes = 0;
                    try { bytes = new FileInfo(url).Length; } catch { }
                    fileBytes = bytes;
                    LiteLog.Write("Video opened: " + Path.GetFileName(url) + " (" + size + (bytes / 1048576) + " MB)");
                    player.SetMute(mute);
                    player.SetVolume(vol);
                    ApplyScale();
                    ready = true;
                    player.Play();
                    if (Math.Abs(rate - 1f) > 0.001f) player.SetRate(rate);
                    if (wantPause) player.Pause();
                }
                else // PLAYBACK_ENDED -> loop
                {
                    if (!loggedLoop)
                    {
                        loggedLoop = true;
                        double secs = (DateTime.Now - openedAt).TotalSeconds;
                        string bitrate = secs > 1 && fileBytes > 0 ? ", about " + Math.Round(fileBytes * 8 / secs / 1e6) + " Mbit/s" : "";
                        LiteLog.Write("Video reached its end after about " + Math.Round(secs) + " s" + bitrate + "; looping.");
                    }
                    player.Play();
                    if (Math.Abs(rate - 1f) > 0.001f) player.SetRate(rate);
                    if (wantPause) player.Pause();
                }
            }
            catch (Exception ex) { LiteLog.Crash("video event", ex); }
        }

        void ApplyScale()
        {
            if (player == null) return;
            var full = new Mf.MFVideoNormalizedRect { left = 0, top = 0, right = 1, bottom = 1 };
            try
            {
                if (scale == "fit") { player.SetVideoSourceRect(ref full); player.SetAspectRatioMode(Mf.AR_PRESERVE); }
                else if (scale == "stretch") { player.SetVideoSourceRect(ref full); player.SetAspectRatioMode(Mf.AR_NONE); }
                else // fill: crop to the screen's shape, no bars, no distortion
                {
                    Mf.SIZE v, ar;
                    if (player.GetNativeVideoSize(out v, out ar) == 0 && v.cx > 0 && v.cy > 0)
                    {
                        double vAR = (ar.cx > 0 && ar.cy > 0) ? (double)ar.cx / ar.cy : (double)v.cx / v.cy;
                        var b = host.ClientSize;
                        double sAR = b.Height > 0 ? (double)b.Width / b.Height : vAR;
                        var r = full;
                        if (vAR > sAR)
                        {
                            // Wider than the screen: crop the sides, keeping the chosen side in view.
                            float f = (float)(sAR / vAR);
                            r.left = anchor == "left" ? 0 : anchor == "right" ? 1 - f : (1 - f) / 2;
                            r.right = r.left + f;
                        }
                        else if (vAR < sAR)
                        {
                            // Taller than the screen: crop top and bottom.
                            float f = (float)(vAR / sAR);
                            r.top = anchor == "top" ? 0 : anchor == "bottom" ? 1 - f : (1 - f) / 2;
                            r.bottom = r.top + f;
                        }
                        player.SetVideoSourceRect(ref r);
                        player.SetAspectRatioMode(Mf.AR_NONE);
                    }
                    else { player.SetVideoSourceRect(ref full); player.SetAspectRatioMode(Mf.AR_PRESERVE); }
                }
                player.UpdateVideo();
            }
            catch { }
        }

        public void SetScale(string s) { scale = s; if (ready) ApplyScale(); }
        public void SetVolume(int v) { vol = Math.Max(0, Math.Min(100, v)) / 100f; try { if (player != null) player.SetVolume(vol); } catch { } }
        public void SetMute(bool m) { mute = m; try { if (player != null) player.SetMute(m); } catch { } }

        public void SetPaused(bool p)
        {
            wantPause = p;
            if (player == null || !ready) return;
            try { if (p) player.Pause(); else player.Play(); } catch { }
        }

        public void Dispose()
        {
            disposed = true;
            try { if (player != null) player.Shutdown(); } catch { }
            try { if (player != null) Marshal.ReleaseComObject(player); } catch { }
            player = null;
        }
    }

    static class LiteLog
    {
        static readonly object gate = new object();
        static string LogPath { get { return Path.Combine(Settings.Dir, "litewall.log"); } }

        public static void Write(string msg)
        {
            try
            {
                lock (gate)
                {
                    Directory.CreateDirectory(Settings.Dir);
                    // Keep the log small: start a fresh one once it passes 512 KB.
                    var fi = new FileInfo(LogPath);
                    if (fi.Exists && fi.Length > 512 * 1024) File.Delete(LogPath);
                    File.AppendAllText(LogPath, DateTime.Now.ToString("s") + "  " + msg + Environment.NewLine);
                }
            }
            catch { }
        }

        public static void Crash(string where, Exception ex)
        {
            Write("ERROR on " + where + ": " + (ex != null ? ex.ToString() : "(no details)"));
        }
    }

    // ------------------------------------------------------------------ hidden window that hears Explorer restarts
    class ShellWatcher : NativeWindow
    {
        readonly uint taskbarCreated = Native.RegisterWindowMessage("TaskbarCreated");
        public event EventHandler ExplorerRestarted;
        public ShellWatcher() { CreateHandle(new CreateParams()); }
        protected override void WndProc(ref Message m)
        {
            if ((uint)m.Msg == taskbarCreated && ExplorerRestarted != null) ExplorerRestarted(this, EventArgs.Empty);
            base.WndProc(ref m);
        }
    }

    // ------------------------------------------------------------------ desktop widgets: fonts and storage
    static class Fonts
    {
        static FontFamily display;
        // Bahnschrift ships with Windows 10 (1709+) and 11: a condensed, motorsport-style face.
        public static FontFamily DisplayFamily()
        {
            if (display == null) display = Family("Bahnschrift SemiCondensed", "Bahnschrift", "Segoe UI");
            return display;
        }
        public static FontFamily Family(params string[] names)
        {
            foreach (var n in names) { try { return new FontFamily(n); } catch { } }
            return FontFamily.GenericSansSerif;
        }
        public static Font Display(float size) { return new Font(DisplayFamily(), size, FontStyle.Regular); }
    }

    static class NotesStore
    {
        public static string NotesDir { get { return Path.Combine(Settings.Dir, "notes"); } }
        public static string DeletedDir { get { return Path.Combine(NotesDir, "deleted"); } }
        static string OldNotesPath { get { return Path.Combine(Settings.Dir, "notes.txt"); } }   // v1.2 single note
        static string ListPath { get { return Path.Combine(Settings.Dir, "checklist.txt"); } }

        public class Item { public string Text; public bool Done; public override string ToString() { return Text; } }

        public static string NotePath(int id) { return Path.Combine(NotesDir, "note-" + id + ".txt"); }
        public static string LockedPath(int id) { return Path.Combine(NotesDir, "note-" + id + ".locked"); }
        public static bool IsLocked(int id) { return File.Exists(LockedPath(id)); }
        public static byte[] LoadLocked(int id) { return File.ReadAllBytes(LockedPath(id)); }

        // Writes the encrypted note safely (new file, then swap) and removes any plain-text copy.
        public static void SaveLocked(int id, byte[] blob)
        {
            Directory.CreateDirectory(NotesDir);
            string target = LockedPath(id), tmp = target + ".tmp";
            File.WriteAllBytes(tmp, blob);
            if (File.Exists(target)) File.Replace(tmp, target, null);
            else File.Move(tmp, target);
            if (File.Exists(NotePath(id))) File.Delete(NotePath(id));
        }

        // Turns a locked note back into plain text.
        public static void Unlock(int id, string text)
        {
            SaveNote(id, text);
            try { if (File.Exists(LockedPath(id))) File.Delete(LockedPath(id)); } catch { }
        }

        // Ids of the sticky notes, oldest first. Moves a v1.2 notes.txt in as note 1.
        public static List<int> NoteIds()
        {
            var ids = new List<int>();
            try
            {
                Directory.CreateDirectory(NotesDir);
                if (File.Exists(OldNotesPath) && !File.Exists(NotePath(1))) File.Move(OldNotesPath, NotePath(1));
                foreach (var f in Directory.GetFiles(NotesDir, "note-*"))
                {
                    string ext = Path.GetExtension(f).ToLowerInvariant();
                    if (ext != ".txt" && ext != ".locked") continue;
                    int id;
                    string name = Path.GetFileNameWithoutExtension(f);
                    if (name.Length > 5 && int.TryParse(name.Substring(5), out id) && !ids.Contains(id)) ids.Add(id);
                }
            }
            catch { }
            ids.Sort();
            return ids;
        }

        public static int NewNote()
        {
            var ids = NoteIds();
            int id = ids.Count == 0 ? 1 : ids.Max() + 1;
            SaveNote(id, "");
            return id;
        }

        public static string LoadNote(int id)
        {
            try { return File.Exists(NotePath(id)) ? File.ReadAllText(NotePath(id), Encoding.UTF8) : ""; } catch { return ""; }
        }

        public static void SaveNote(int id, string text)
        {
            try { Directory.CreateDirectory(NotesDir); File.WriteAllText(NotePath(id), text ?? "", Encoding.UTF8); } catch { }
        }

        // Deleted notes aren't destroyed: they go to notes\deleted with a timestamp.
        public static void TrashNote(int id)
        {
            try
            {
                Directory.CreateDirectory(DeletedDir);
                string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
                // A locked note goes to the bin still encrypted.
                if (File.Exists(LockedPath(id))) File.Move(LockedPath(id), Path.Combine(DeletedDir, "note-" + id + "-" + stamp + ".locked"));
                string src = NotePath(id);
                if (!File.Exists(src)) return;
                if (File.ReadAllText(src, Encoding.UTF8).Trim().Length == 0) { File.Delete(src); return; }
                File.Move(src, Path.Combine(DeletedDir, "note-" + id + "-" + stamp + ".txt"));
            }
            catch { }
        }

        public static List<Item> LoadList()
        {
            var items = new List<Item>();
            try
            {
                if (!File.Exists(ListPath)) return items;
                foreach (var line in File.ReadAllLines(ListPath, Encoding.UTF8))
                {
                    if (line.StartsWith("[x] ")) items.Add(new Item { Text = line.Substring(4), Done = true });
                    else if (line.StartsWith("[ ] ")) items.Add(new Item { Text = line.Substring(4), Done = false });
                    else if (line.Trim().Length > 0) items.Add(new Item { Text = line.Trim() });
                }
            }
            catch { }
            return items;
        }

        public static void SaveList(IEnumerable<Item> items)
        {
            try
            {
                Directory.CreateDirectory(Settings.Dir);
                File.WriteAllLines(ListPath, items.Select(i => (i.Done ? "[x] " : "[ ] ") + i.Text).ToArray(), Encoding.UTF8);
            }
            catch { }
        }
    }

    // ------------------------------------------------------------------ password-locked notes
    //
    // A locked note is stored as notes\note-<id>.locked instead of note-<id>.txt:
    //   "LWLOCK1" | iterations (int32) | salt (16) | IV (16) | AES-256-CBC ciphertext | HMAC-SHA256 (32)
    // Keys come from the password with PBKDF2-SHA256 (200,000 rounds): 32 bytes to encrypt,
    // 32 bytes to authenticate. The HMAC covers everything before it, so a wrong password or a
    // tampered file is detected before anything is decrypted. There is no way to recover a
    // note without its password.
    static class NoteCrypto
    {
        const int Rounds = 200000;
        static readonly byte[] Magic = Encoding.ASCII.GetBytes("LWLOCK1");

        public sealed class Keys
        {
            public byte[] Salt, Enc, Mac;
            public int Rounds;
            public void Clear()
            {
                if (Enc != null) Array.Clear(Enc, 0, Enc.Length);
                if (Mac != null) Array.Clear(Mac, 0, Mac.Length);
            }
        }

        public static Keys NewKeys(string password)
        {
            var salt = new byte[16];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(salt);
            return Derive(password, salt, Rounds);
        }

        static Keys Derive(string password, byte[] salt, int rounds)
        {
            using (var kdf = new Rfc2898DeriveBytes(password, salt, rounds, HashAlgorithmName.SHA256))
            {
                byte[] both = kdf.GetBytes(64);
                var k = new Keys { Salt = salt, Rounds = rounds, Enc = new byte[32], Mac = new byte[32] };
                Buffer.BlockCopy(both, 0, k.Enc, 0, 32);
                Buffer.BlockCopy(both, 32, k.Mac, 0, 32);
                Array.Clear(both, 0, both.Length);
                return k;
            }
        }

        public static byte[] Encrypt(string text, Keys k)
        {
            byte[] plain = Encoding.UTF8.GetBytes(text ?? "");
            using (var aes = Aes.Create())
            {
                aes.KeySize = 256;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                aes.Key = k.Enc;
                aes.GenerateIV();
                byte[] cipher;
                using (var enc = aes.CreateEncryptor()) cipher = enc.TransformFinalBlock(plain, 0, plain.Length);
                Array.Clear(plain, 0, plain.Length);

                using (var ms = new MemoryStream())
                {
                    ms.Write(Magic, 0, Magic.Length);
                    ms.Write(BitConverter.GetBytes(k.Rounds), 0, 4);
                    ms.Write(k.Salt, 0, 16);
                    ms.Write(aes.IV, 0, 16);
                    ms.Write(cipher, 0, cipher.Length);
                    byte[] body = ms.ToArray();
                    byte[] tag;
                    using (var h = new HMACSHA256(k.Mac)) tag = h.ComputeHash(body);
                    ms.Write(tag, 0, tag.Length);
                    return ms.ToArray();
                }
            }
        }

        // Returns the keys (and the text) if the password is right, or null if it isn't.
        public static Keys Unlock(byte[] blob, string password, out string text)
        {
            text = null;
            int head = Magic.Length + 4 + 16 + 16;
            if (blob == null || blob.Length < head + 16 + 32) throw new InvalidDataException("This locked note is damaged.");
            for (int i = 0; i < Magic.Length; i++)
                if (blob[i] != Magic[i]) throw new InvalidDataException("This isn't a LiteWall locked note.");

            int rounds = BitConverter.ToInt32(blob, Magic.Length);
            if (rounds < 10000 || rounds > 10000000) throw new InvalidDataException("This locked note is damaged.");
            var salt = new byte[16];
            var iv = new byte[16];
            Buffer.BlockCopy(blob, Magic.Length + 4, salt, 0, 16);
            Buffer.BlockCopy(blob, Magic.Length + 20, iv, 0, 16);

            var k = Derive(password, salt, rounds);
            int bodyLen = blob.Length - 32;
            byte[] expected;
            using (var h = new HMACSHA256(k.Mac)) expected = h.ComputeHash(blob, 0, bodyLen);
            int diff = 0;
            for (int i = 0; i < 32; i++) diff |= expected[i] ^ blob[bodyLen + i];
            if (diff != 0) { k.Clear(); return null; }   // wrong password (or the file was changed)

            using (var aes = Aes.Create())
            {
                aes.KeySize = 256;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                aes.Key = k.Enc;
                aes.IV = iv;
                using (var dec = aes.CreateDecryptor())
                {
                    byte[] plain = dec.TransformFinalBlock(blob, head, bodyLen - head);
                    text = Encoding.UTF8.GetString(plain);
                    Array.Clear(plain, 0, plain.Length);
                }
            }
            return k;
        }
    }

    // Small dark dialog for choosing (or changing) a note's password.
    class PasswordDialog : Form
    {
        readonly TextBox first, second;
        readonly Label error;
        public string Password { get; private set; }

        public PasswordDialog(string title, string action)
        {
            Text = title;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false; ShowIcon = false;
            StartPosition = FormStartPosition.CenterParent;
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96f, 96f);
            BackColor = GlassPanel.Glass;
            ForeColor = GlassPanel.Ink;
            Font = new Font("Segoe UI", 10f);
            ClientSize = new Size(340, 236);
            Padding = new Padding(16);

            var stack = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, BackColor = GlassPanel.Glass };
            stack.Controls.Add(new Label { Text = "New password", AutoSize = true, ForeColor = GlassPanel.Dim });
            first = Field();
            stack.Controls.Add(first);
            stack.Controls.Add(new Label { Text = "Type it again", AutoSize = true, ForeColor = GlassPanel.Dim, Margin = new Padding(3, 8, 3, 3) });
            second = Field();
            stack.Controls.Add(second);
            stack.Controls.Add(new Label
            {
                Text = "If you forget this password, the note can't be recovered. There's no way to reset it.",
                AutoSize = true, MaximumSize = new Size(300, 0), ForeColor = Color.FromArgb(240, 190, 110), Margin = new Padding(3, 10, 3, 3)
            });
            error = new Label { Text = "", AutoSize = true, ForeColor = Color.FromArgb(255, 120, 130) };
            stack.Controls.Add(error);

            var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 36, BackColor = GlassPanel.Glass };
            var ok = new Button { Text = action, Width = 96, Height = 30, FlatStyle = FlatStyle.Flat, BackColor = GlassPanel.Field, ForeColor = GlassPanel.Ink };
            var cancel = new Button { Text = "Cancel", Width = 96, Height = 30, FlatStyle = FlatStyle.Flat, BackColor = GlassPanel.Glass, ForeColor = GlassPanel.Ink, DialogResult = DialogResult.Cancel };
            ok.Click += delegate { Accept(); };
            buttons.Controls.Add(ok);
            buttons.Controls.Add(cancel);
            AcceptButton = ok;
            CancelButton = cancel;

            Controls.Add(stack);
            Controls.Add(buttons);
            first.TextChanged += delegate { error.Text = ""; };
            second.TextChanged += delegate { error.Text = ""; };
        }

        static TextBox Field()
        {
            return new TextBox { UseSystemPasswordChar = true, Width = 300, BorderStyle = BorderStyle.FixedSingle, BackColor = GlassPanel.Field, ForeColor = GlassPanel.Ink };
        }

        void Accept()
        {
            if (first.Text.Length < 4) { error.Text = "Use at least 4 characters."; first.Focus(); return; }
            if (first.Text != second.Text) { error.Text = "The two passwords don't match."; second.Focus(); second.SelectAll(); return; }
            Password = first.Text;
            DialogResult = DialogResult.OK;
            Close();
        }

        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Native.StyleGlassWindow(Handle); }
    }

    // ------------------------------------------------------------------ smoky glass panel base
    class GlassPanel : Form
    {
        public static readonly Color Glass = Color.FromArgb(14, 16, 22);
        public static readonly Color Field = Color.FromArgb(28, 31, 41);
        public static readonly Color Ink = Color.FromArgb(228, 231, 240);
        public static readonly Color Dim = Color.FromArgb(128, 134, 155);
        public static readonly Color Accent = Color.FromArgb(80, 200, 255);   // neon cyan from the wallpaper

        protected readonly Panel header;
        readonly Label title;
        readonly FlowLayoutPanel buttons;
        readonly ToolTip tips = new ToolTip();
        public DateTime LastTyping = DateTime.MinValue;
        public bool Busy;                 // a menu or dialog is open, so don't fade away
        public event EventHandler Moved;  // after a drag or resize
        // The other panels this one mustn't overlap while it's dragged or resized (set by the widget manager).
        public Func<IEnumerable<Rectangle>> Obstacles;
        Rectangle lastRect;      // where the panel was a moment ago during a drag
        int dragGap, dragSnap;   // spacing kept from other panels, and how close counts as "snap"

        public GlassPanel(string titleText, Size size)
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96f, 96f);
            BackColor = Glass;
            ForeColor = Ink;
            Font = new Font("Segoe UI", 10.5f);
            Padding = new Padding(14, 6, 12, 12);
            ClientSize = size;
            Opacity = 0;
            Text = "LiteWall " + titleText.ToLowerInvariant();

            header = new Panel { Dock = DockStyle.Top, Height = 30, BackColor = Glass, Cursor = Cursors.SizeAll };
            title = new Label
            {
                Text = titleText, Dock = DockStyle.Fill, ForeColor = Dim, Font = Fonts.Display(10f),
                TextAlign = ContentAlignment.MiddleLeft, Cursor = Cursors.SizeAll
            };
            buttons = new FlowLayoutPanel
            {
                Dock = DockStyle.Right, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                WrapContents = false, BackColor = Glass, Margin = new Padding(0), Padding = new Padding(0)
            };
            header.Controls.Add(title);
            header.Controls.Add(buttons);
            header.MouseDown += StartDrag;
            title.MouseDown += StartDrag;
            Controls.Add(header);
        }

        void StartDrag(object s, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            Native.ReleaseCapture();
            Native.SendMessage(Handle, Native.WM_NCLBUTTONDOWN, new IntPtr(Native.HTCAPTION), IntPtr.Zero);
        }

        protected void SetTitle(string text) { title.Text = text; }
        protected void SetTip(Control c, string text) { tips.SetToolTip(c, text); }

        public virtual void OnFadedOut() { }

        protected Label AddHeaderButton(string glyph, string tip, EventHandler click)
        {
            var b = new Label
            {
                Text = glyph, AutoSize = false, Size = new Size(24, 28), TextAlign = ContentAlignment.MiddleCenter,
                ForeColor = Dim, Font = new Font("Segoe UI", 12f), Cursor = Cursors.Hand, Margin = new Padding(0)
            };
            b.MouseEnter += delegate { b.ForeColor = Accent; };
            b.MouseLeave += delegate { b.ForeColor = Dim; };
            b.Click += click;
            tips.SetToolTip(b, tip);
            buttons.Controls.Add(b);
            return b;
        }

        // Fixes the docking order: 'stack' top-to-bottom under the header, then 'fill' takes the rest.
        protected void Arrange(Control fill, params Control[] stack)
        {
            for (int i = stack.Length - 1; i >= 0; i--) stack[i].SendToBack();
            header.SendToBack();
            fill.BringToFront();
        }

        protected int Scaled(int px) { return (int)Math.Round(px * DeviceDpi / 96f); }
        protected int DeviceDpi { get { try { using (var g = CreateGraphics()) return (int)g.DpiX; } catch { return 96; } } }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            MinimumSize = new Size(Scaled(190), Scaled(120));
        }

        // Drag the bottom or right edge (or the corner) to resize.
        protected override void WndProc(ref Message m)
        {
            const int WM_ENTERSIZEMOVE = 0x0231, WM_MOVING = 0x0216, WM_SIZING = 0x0214;
            if (m.Msg == WM_ENTERSIZEMOVE)
            {
                lastRect = Bounds;
                dragGap = Scaled(10);
                dragSnap = Scaled(14);
            }
            else if ((m.Msg == WM_MOVING || m.Msg == WM_SIZING) && Obstacles != null && m.LParam != IntPtr.Zero)
            {
                // Windows asks before every step of a drag; nudging its proposed rectangle here keeps the
                // movement smooth while stopping the panel at a neat gap from the others.
                var r = (Native.RECT)Marshal.PtrToStructure(m.LParam, typeof(Native.RECT));
                var rect = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
                try
                {
                    var others = Obstacles().ToList();
                    rect = m.Msg == WM_MOVING ? KeepApartMoving(rect, others) : KeepApartSizing(rect, others, m.WParam.ToInt32());
                }
                catch { }
                r.Left = rect.Left; r.Top = rect.Top; r.Right = rect.Right; r.Bottom = rect.Bottom;
                Marshal.StructureToPtr(r, m.LParam, false);
                lastRect = rect;
                base.WndProc(ref m);
                m.Result = new IntPtr(1);
                return;
            }
            base.WndProc(ref m);
            if (m.Msg == 0x84 && m.Result.ToInt64() == 1)   // WM_NCHITTEST -> HTCLIENT
            {
                long lp = m.LParam.ToInt64();
                var p = PointToClient(new Point((short)(lp & 0xFFFF), (short)((lp >> 16) & 0xFFFF)));
                int grip = Scaled(10);
                bool right = p.X >= ClientSize.Width - grip, bottom = p.Y >= ClientSize.Height - grip;
                if (right && bottom) m.Result = new IntPtr(17);      // HTBOTTOMRIGHT
                else if (right) m.Result = new IntPtr(11);           // HTRIGHT
                else if (bottom) m.Result = new IntPtr(15);          // HTBOTTOM
            }
        }

        // Moving: stop at the edge of any other panel (plus a gap) on the side we came from,
        // so the panel slides along it instead of jumping over; then snap edges into line.
        Rectangle KeepApartMoving(Rectangle rect, List<Rectangle> others)
        {
            for (int pass = 0; pass < 3; pass++)
            {
                bool changed = false;
                foreach (var other in others)
                {
                    var o = Rectangle.Inflate(other, dragGap, dragGap);
                    if (!rect.IntersectsWith(o)) continue;
                    int? dy = null, dx = null;
                    if (lastRect.Bottom <= o.Top) dy = o.Top - rect.Bottom;          // came from above
                    else if (lastRect.Top >= o.Bottom) dy = o.Bottom - rect.Top;     // came from below
                    if (lastRect.Right <= o.Left) dx = o.Left - rect.Right;          // came from the left
                    else if (lastRect.Left >= o.Right) dx = o.Right - rect.Left;     // came from the right
                    if (dx == null && dy == null)
                    {
                        // Already overlapping (shouldn't happen): push out the shortest way.
                        int up = rect.Bottom - o.Top, down = o.Bottom - rect.Top, left = rect.Right - o.Left, right = o.Right - rect.Left;
                        int min = Math.Min(Math.Min(up, down), Math.Min(left, right));
                        if (min == up) dy = -up; else if (min == down) dy = down; else if (min == left) dx = -left; else dx = right;
                    }
                    if (dx != null && dy != null) { if (Math.Abs(dx.Value) < Math.Abs(dy.Value)) dy = null; else dx = null; }
                    rect.Offset(dx ?? 0, dy ?? 0);
                    changed = true;
                }
                if (!changed) break;
            }
            return Snap(rect, others);
        }

        // Gentle magnet: line edges up with a nearby panel and settle at exactly the standard gap.
        Rectangle Snap(Rectangle rect, List<Rectangle> others)
        {
            foreach (var o in others)
            {
                bool stackedVertically = rect.Right > o.Left - dragSnap && rect.Left < o.Right + dragSnap;
                bool sideBySide = rect.Bottom > o.Top - dragSnap && rect.Top < o.Bottom + dragSnap;
                if (stackedVertically)
                {
                    if (Math.Abs(rect.Left - o.Left) <= dragSnap) rect.X = o.Left;
                    else if (Math.Abs(rect.Right - o.Right) <= dragSnap) rect.X = o.Right - rect.Width;
                    int above = o.Top - rect.Bottom, below = rect.Top - o.Bottom;
                    if (above >= dragGap && above <= dragGap + dragSnap) rect.Y = o.Top - dragGap - rect.Height;
                    else if (below >= dragGap && below <= dragGap + dragSnap) rect.Y = o.Bottom + dragGap;
                }
                if (sideBySide)
                {
                    if (Math.Abs(rect.Top - o.Top) <= dragSnap) rect.Y = o.Top;
                    int left = o.Left - rect.Right, right = rect.Left - o.Right;
                    if (left >= dragGap && left <= dragGap + dragSnap) rect.X = o.Left - dragGap - rect.Width;
                    else if (right >= dragGap && right <= dragGap + dragSnap) rect.X = o.Right + dragGap;
                }
            }
            return rect;
        }

        // Resizing (right edge, bottom edge or corner): stop the moving edge at the gap.
        Rectangle KeepApartSizing(Rectangle rect, List<Rectangle> others, int edge)
        {
            bool bottom = edge == 6 || edge == 7 || edge == 8;   // WMSZ_BOTTOM, BOTTOMLEFT, BOTTOMRIGHT
            bool right = edge == 2 || edge == 5 || edge == 8;    // WMSZ_RIGHT, TOPRIGHT, BOTTOMRIGHT
            int minW = Math.Max(MinimumSize.Width, 1), minH = Math.Max(MinimumSize.Height, 1);
            foreach (var other in others)
            {
                var o = Rectangle.Inflate(other, dragGap, dragGap);
                if (!rect.IntersectsWith(o)) continue;
                if (bottom && lastRect.Bottom <= o.Top) rect.Height = Math.Max(minH, o.Top - rect.Top);
                else if (right && lastRect.Right <= o.Left) rect.Width = Math.Max(minW, o.Left - rect.Left);
            }
            return rect;
        }

        protected override void OnResizeEnd(EventArgs e)
        {
            base.OnResizeEnd(e);
            if (Moved != null) Moved(this, EventArgs.Empty);
        }

        protected override bool ShowWithoutActivation { get { return true; } }
        protected override CreateParams CreateParams
        {
            get { var cp = base.CreateParams; cp.ExStyle |= Native.WS_EX_TOOLWINDOW; return cp; }
        }
        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Native.StyleGlassWindow(Handle);
        }
        public virtual void Flush() { }
    }

    // One notes panel holding all your notes as pages: < > on the sides flip between them.
    // + adds a note, - deletes the one you're on, and the padlock locks it with a password.
    class NotesForm : GlassPanel
    {
        readonly List<int> ids;
        int index;
        readonly TextBox box;
        readonly Label prev, next, lockButton;
        readonly Panel lockedView;
        readonly TextBox password;
        readonly Label unlockError;
        readonly ContextMenuStrip lockMenu;
        readonly System.Windows.Forms.Timer saveTimer;
        NoteCrypto.Keys openKeys;   // set while a locked note is unlocked
        bool loading;
        public event EventHandler PageChanged;

        static readonly Color ArrowIdle = Color.FromArgb(150, 156, 178);
        static readonly Color ArrowOff = Color.FromArgb(52, 57, 72);
        const string GlyphLock = "\uE72E", GlyphUnlock = "\uE785";   // Segoe MDL2 Assets

        public NotesForm(List<int> noteIds, int startId) : base("NOTES", new Size(300, 200))
        {
            ids = noteIds != null && noteIds.Count > 0 ? new List<int>(noteIds) : new List<int> { NotesStore.NewNote() };
            index = Math.Max(0, ids.IndexOf(startId));

            lockButton = AddHeaderButton(GlyphLock, "Lock this note with a password", delegate { LockButtonClicked(); });
            lockButton.Font = new Font(Fonts.Family("Segoe MDL2 Assets", "Segoe Fluent Icons", "Segoe UI Symbol"), 10.5f);
            lockButton.MouseUp += delegate(object s, MouseEventArgs e) { if (e.Button == MouseButtons.Right) ShowLockMenu(); };
            AddHeaderButton("+", "New note", delegate { AddPage(); });
            AddHeaderButton("\u2212", "Delete this note", delegate { DeleteCurrent(); });

            lockMenu = new ContextMenuStrip();
            lockMenu.Opened += delegate { Busy = true; };
            lockMenu.Closed += delegate { Busy = false; };

            // Arrows sit in the side margins, so the text keeps nearly all the width.
            Padding = new Padding(2, 6, 6, 12);
            header.Padding = new Padding(12, 0, 0, 0);

            prev = Arrow("\u2039", "Previous note (Ctrl+Page Up)", -1);
            prev.Dock = DockStyle.Left;
            next = Arrow("\u203A", "Next note (Ctrl+Page Down)", +1);
            next.Dock = DockStyle.Right;

            box = new TextBox
            {
                Multiline = true, AcceptsReturn = true, WordWrap = true, ScrollBars = ScrollBars.None,
                BorderStyle = BorderStyle.None, Dock = DockStyle.Fill, BackColor = Glass, ForeColor = Ink
            };
            saveTimer = new System.Windows.Forms.Timer { Interval = 700 };
            saveTimer.Tick += delegate { saveTimer.Stop(); Persist(); };
            box.TextChanged += delegate { if (loading) return; saveTimer.Stop(); saveTimer.Start(); };
            box.KeyDown += delegate(object s, KeyEventArgs e)
            {
                LastTyping = DateTime.Now;
                if (e.Control && e.KeyCode == Keys.A) { box.SelectAll(); e.SuppressKeyPress = true; }
                else if (e.Control && e.KeyCode == Keys.PageUp) { Flip(-1); e.SuppressKeyPress = true; }
                else if (e.Control && e.KeyCode == Keys.PageDown) { Flip(+1); e.SuppressKeyPress = true; }
            };

            // ---- what a locked note shows: a padlock and a password box
            lockedView = new Panel { Dock = DockStyle.Fill, BackColor = Glass, Visible = false };
            var spacer = new Panel { Dock = DockStyle.Top, Height = 10, BackColor = Glass };
            var icon = new Label
            {
                Text = GlyphLock, Dock = DockStyle.Top, Height = 40, TextAlign = ContentAlignment.MiddleCenter, ForeColor = Dim,
                Font = new Font(Fonts.Family("Segoe MDL2 Assets", "Segoe Fluent Icons", "Segoe UI Symbol"), 20f)
            };
            var caption = new Label { Text = "This note is locked", Dock = DockStyle.Top, Height = 26, TextAlign = ContentAlignment.MiddleCenter, ForeColor = Dim };
            var row = new Panel { Dock = DockStyle.Top, Height = 30, BackColor = Field, Padding = new Padding(8, 6, 4, 2) };
            password = new TextBox { Dock = DockStyle.Fill, BorderStyle = BorderStyle.None, BackColor = Field, ForeColor = Ink, UseSystemPasswordChar = true };
            password.HandleCreated += delegate { Native.SendMessage(password.Handle, Native.EM_SETCUEBANNER, new IntPtr(1), "Password"); };
            password.KeyDown += delegate(object s, KeyEventArgs e)
            {
                LastTyping = DateTime.Now;
                if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; TryUnlock(); }
                else if (e.KeyCode == Keys.Escape) { password.Clear(); e.SuppressKeyPress = true; }
            };
            password.TextChanged += delegate { unlockError.Text = ""; };
            var unlock = new Label { Text = "Unlock", Dock = DockStyle.Right, Width = 64, TextAlign = ContentAlignment.MiddleCenter, ForeColor = Accent, Cursor = Cursors.Hand };
            unlock.Click += delegate { TryUnlock(); };
            row.Controls.Add(password);
            row.Controls.Add(unlock);
            unlockError = new Label { Text = "", Dock = DockStyle.Top, Height = 24, TextAlign = ContentAlignment.MiddleCenter, ForeColor = Color.FromArgb(255, 120, 130) };
            // Dock order: the last one added sits at the top.
            lockedView.Controls.Add(unlockError);
            lockedView.Controls.Add(row);
            lockedView.Controls.Add(caption);
            lockedView.Controls.Add(icon);
            lockedView.Controls.Add(spacer);
            lockedView.Resize += delegate
            {
                int content = icon.Height + caption.Height + row.Height + unlockError.Height;
                spacer.Height = Math.Max(0, (lockedView.ClientSize.Height - content) / 2 - 6);
            };

            Controls.Add(prev);
            Controls.Add(next);
            Controls.Add(box);
            Controls.Add(lockedView);
            Arrange(box, prev, next);
            lockedView.BringToFront();
            box.BringToFront();

            ShowPage(false);
        }

        public int CurrentId { get { return ids[index]; } }
        bool CurrentIsLocked { get { return NotesStore.IsLocked(CurrentId); } }
        bool ShowingLocked { get { return CurrentIsLocked && openKeys == null; } }
        public bool IsEmpty { get { return box.Text.Trim().Length == 0; } }

        Label Arrow(string glyph, string tip, int dir)
        {
            var a = new Label
            {
                Text = glyph, AutoSize = false, Width = 20, TextAlign = ContentAlignment.MiddleCenter,
                ForeColor = ArrowIdle, BackColor = Glass, Font = new Font("Segoe UI", 18f), Cursor = Cursors.Hand
            };
            a.MouseEnter += delegate { if (ids.Count > 1) a.ForeColor = Accent; };
            a.MouseLeave += delegate { UpdateArrows(); };
            // MouseDown (not Click) so quick repeated clicks flip quickly instead of counting as a double-click.
            a.MouseDown += delegate(object s, MouseEventArgs e) { if (e.Button == MouseButtons.Left) Flip(dir); };
            SetTip(a, tip);
            return a;
        }

        // ---------- pages
        public void Flip(int dir)
        {
            if (ids.Count < 2) return;
            Flush();
            Relock();
            index = (index + dir + ids.Count) % ids.Count;
            ShowPage(true);
        }

        void ShowPage(bool raise)
        {
            bool locked = ShowingLocked;
            loading = true;
            box.Text = locked ? "" : (CurrentIsLocked ? box.Text : NotesStore.LoadNote(CurrentId));
            loading = false;
            box.Visible = !locked;
            lockedView.Visible = locked;
            password.Clear();
            unlockError.Text = "";
            if (!locked) box.Select(box.TextLength, 0);

            SetTitle(ids.Count > 1 ? "NOTES   " + (index + 1) + " / " + ids.Count : "NOTES");
            lockButton.Text = CurrentIsLocked && !locked ? GlyphUnlock : GlyphLock;
            lockButton.ForeColor = CurrentIsLocked ? Accent : Dim;
            SetTip(lockButton, !CurrentIsLocked ? "Lock this note with a password"
                : locked ? "Locked - type the password below" : "Lock it again (right-click for more)");
            UpdateArrows();
            if (raise && PageChanged != null) PageChanged(this, EventArgs.Empty);
        }

        void UpdateArrows()
        {
            var c = ids.Count > 1 ? ArrowIdle : ArrowOff;
            prev.ForeColor = c;
            next.ForeColor = c;
        }

        public void AddPage()
        {
            Flush();
            Relock();
            ids.Add(NotesStore.NewNote());
            index = ids.Count - 1;
            ShowPage(true);
            FocusText();
        }

        void DeleteCurrent()
        {
            if (ShowingLocked)
            {
                Busy = true;
                MessageBox.Show(this, "Unlock this note first, then you can delete it.", "LiteWall", MessageBoxButtons.OK, MessageBoxIcon.Information);
                Busy = false;
                return;
            }
            if (!IsEmpty)
            {
                Busy = true;
                var answer = MessageBox.Show(this, "Delete this note?\n\nIt's kept in the notes\\deleted folder in case you change your mind" +
                    (CurrentIsLocked ? " (still locked with its password)." : "."),
                    "LiteWall", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                Busy = false;
                if (answer != DialogResult.Yes) return;
            }
            Flush();
            ForgetKeys();
            NotesStore.TrashNote(CurrentId);
            ids.RemoveAt(index);
            if (ids.Count == 0) ids.Add(NotesStore.NewNote());   // always keep one page to write on
            if (index >= ids.Count) index = ids.Count - 1;
            ShowPage(true);
        }

        // ---------- locking
        void LockButtonClicked()
        {
            if (!CurrentIsLocked) { SetPassword(); return; }
            if (openKeys != null) { Flush(); Relock(); return; }   // lock it again
            password.Focus();
        }

        void ShowLockMenu()
        {
            if (!CurrentIsLocked || openKeys == null) return;
            lockMenu.Items.Clear();
            lockMenu.Items.Add("Lock now", null, delegate { Flush(); Relock(); });
            lockMenu.Items.Add("Change password...", null, delegate { ChangePassword(); });
            lockMenu.Items.Add("Remove password", null, delegate { RemovePassword(); });
            lockMenu.Show(lockButton, new Point(0, lockButton.Height));
        }

        void SetPassword()
        {
            string pw = AskForNewPassword("Lock this note", "Lock");
            if (pw == null) return;
            saveTimer.Stop();
            UseWaitCursor = true;
            try
            {
                var keys = NoteCrypto.NewKeys(pw);
                NotesStore.SaveLocked(CurrentId, NoteCrypto.Encrypt(box.Text, keys));   // also removes the plain copy
                keys.Clear();
                LiteLog.Write("Note " + CurrentId + " locked.");
            }
            catch (Exception ex) { LiteLog.Crash("locking a note", ex); Busy = true; MessageBox.Show(this, "Couldn't lock this note: " + ex.Message, "LiteWall"); Busy = false; }
            finally { UseWaitCursor = false; }
            loading = true;
            box.Text = "";
            loading = false;
            ShowPage(false);
        }

        void ChangePassword()
        {
            string pw = AskForNewPassword("Change password", "Change");
            if (pw == null || openKeys == null) return;
            saveTimer.Stop();
            UseWaitCursor = true;
            try
            {
                var keys = NoteCrypto.NewKeys(pw);
                NotesStore.SaveLocked(CurrentId, NoteCrypto.Encrypt(box.Text, keys));
                openKeys.Clear();
                openKeys = keys;
            }
            catch (Exception ex) { LiteLog.Crash("changing a note password", ex); }
            finally { UseWaitCursor = false; }
        }

        void RemovePassword()
        {
            if (openKeys == null) return;
            Busy = true;
            var answer = MessageBox.Show(this, "Remove the password from this note?\n\nIt will be saved as ordinary text again.",
                "LiteWall", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            Busy = false;
            if (answer != DialogResult.Yes) return;
            saveTimer.Stop();
            NotesStore.Unlock(CurrentId, box.Text);
            ForgetKeys();
            ShowPage(false);
        }

        string AskForNewPassword(string title, string action)
        {
            Busy = true;
            try
            {
                using (var d = new PasswordDialog(title, action))
                    return d.ShowDialog(this) == DialogResult.OK ? d.Password : null;
            }
            finally { Busy = false; }
        }

        void TryUnlock()
        {
            if (!ShowingLocked || password.Text.Length == 0) return;
            string text;
            NoteCrypto.Keys keys = null;
            UseWaitCursor = true;
            Application.DoEvents();
            try { keys = NoteCrypto.Unlock(NotesStore.LoadLocked(CurrentId), password.Text, out text); }
            catch (Exception ex) { text = null; unlockError.Text = ex.Message; LiteLog.Crash("unlocking a note", ex); }
            finally { UseWaitCursor = false; }
            password.Clear();
            if (keys == null)
            {
                if (unlockError.Text.Length == 0) unlockError.Text = "Wrong password";
                password.Focus();
                return;
            }
            openKeys = keys;
            loading = true;
            box.Text = text;
            loading = false;
            ShowPage(false);
            FocusText();
        }

        // Hides an unlocked note again and forgets its keys.
        public void Relock()
        {
            if (openKeys == null) return;
            saveTimer.Stop();
            Persist();
            ForgetKeys();
            loading = true;
            box.Text = "";
            loading = false;
            ShowPage(false);
        }

        void ForgetKeys()
        {
            if (openKeys != null) { openKeys.Clear(); openKeys = null; }
        }

        public override void OnFadedOut() { Relock(); }

        // Saves the current page: encrypted if it's a locked note, as plain text otherwise.
        void Persist()
        {
            if (CurrentIsLocked)
            {
                if (openKeys == null) return;   // still locked: nothing to save
                try { NotesStore.SaveLocked(CurrentId, NoteCrypto.Encrypt(box.Text, openKeys)); }
                catch (Exception ex) { LiteLog.Crash("saving a locked note", ex); }
            }
            else NotesStore.SaveNote(CurrentId, box.Text);
        }

        public void FocusText() { try { Activate(); if (ShowingLocked) password.Focus(); else { box.Focus(); box.Select(box.TextLength, 0); } } catch { } }
        public override void Flush() { saveTimer.Stop(); Persist(); }
        protected override void OnFormClosing(FormClosingEventArgs e) { Flush(); ForgetKeys(); base.OnFormClosing(e); }
    }

    class ChecklistForm : GlassPanel
    {
        readonly TextBox add;
        readonly ListBox list;
        readonly ContextMenuStrip menu;
        readonly List<NotesStore.Item> items;
        Font strike;

        public ChecklistForm() : base("CHECKLIST", new Size(280, 230))
        {
            items = NotesStore.LoadList();

            var addHolder = new Panel { Dock = DockStyle.Top, Height = 30, BackColor = Field, Padding = new Padding(8, 6, 8, 2) };
            add = new TextBox { Dock = DockStyle.Fill, BorderStyle = BorderStyle.None, BackColor = Field, ForeColor = Ink };
            add.HandleCreated += delegate { Native.SendMessage(add.Handle, Native.EM_SETCUEBANNER, new IntPtr(1), "Add an item, press Enter"); };
            add.KeyDown += delegate(object s, KeyEventArgs e)
            {
                LastTyping = DateTime.Now;
                if (e.KeyCode != Keys.Enter) return;
                e.SuppressKeyPress = true;
                string t = add.Text.Trim();
                if (t.Length == 0) return;
                items.Add(new NotesStore.Item { Text = t });
                add.Clear();
                Reload(); Save();
            };
            addHolder.Controls.Add(add);

            var spacer = new Panel { Dock = DockStyle.Top, Height = 6, BackColor = Glass };

            list = new ListBox
            {
                Dock = DockStyle.Fill, BorderStyle = BorderStyle.None, BackColor = Glass, ForeColor = Ink,
                DrawMode = DrawMode.OwnerDrawFixed, IntegralHeight = false
            };
            list.DrawItem += DrawItem;
            list.MouseDown += OnListMouseDown;
            list.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Delete && list.SelectedIndex >= 0) { items.RemoveAt(list.SelectedIndex); Reload(); Save(); }
                if (e.KeyCode == Keys.Space && list.SelectedIndex >= 0) { Toggle(list.SelectedIndex); e.SuppressKeyPress = true; }
            };

            var clear = new Label
            {
                Text = "Clear done", Dock = DockStyle.Bottom, Height = 22, ForeColor = Dim,
                TextAlign = ContentAlignment.MiddleRight, Cursor = Cursors.Hand, Font = new Font("Segoe UI", 9f)
            };
            clear.Click += delegate { items.RemoveAll(i => i.Done); Reload(); Save(); };
            clear.MouseEnter += delegate { clear.ForeColor = Accent; };
            clear.MouseLeave += delegate { clear.ForeColor = Dim; };

            menu = new ContextMenuStrip();
            menu.Items.Add("Edit", null, delegate
            {
                int i = list.SelectedIndex;
                if (i < 0) return;
                add.Text = items[i].Text; items.RemoveAt(i); Reload(); Save(); add.Focus(); add.SelectAll();
            });
            menu.Items.Add("Delete", null, delegate
            {
                if (list.SelectedIndex >= 0) { items.RemoveAt(list.SelectedIndex); Reload(); Save(); }
            });
            menu.Opened += delegate { Busy = true; };
            menu.Closed += delegate { Busy = false; };

            Controls.Add(addHolder);
            Controls.Add(spacer);
            Controls.Add(clear);
            Controls.Add(list);
            Arrange(list, addHolder, spacer, clear);

            Reload();
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            list.ItemHeight = list.Font.Height + Scaled(10);
            strike = new Font(list.Font, FontStyle.Strikeout);
            list.Invalidate();
        }

        void Reload()
        {
            list.BeginUpdate();
            list.Items.Clear();
            foreach (var it in items) list.Items.Add(it);
            list.EndUpdate();
        }

        void Save() { NotesStore.SaveList(items); }

        void Toggle(int i)
        {
            if (i < 0 || i >= items.Count) return;
            items[i].Done = !items[i].Done;
            list.Invalidate();
            Save();
        }

        void OnListMouseDown(object s, MouseEventArgs e)
        {
            int i = list.IndexFromPoint(e.Location);
            if (i < 0 || i >= items.Count) return;
            list.SelectedIndex = i;
            if (e.Button == MouseButtons.Right) { menu.Show(list, e.Location); return; }
            if (e.Button == MouseButtons.Left && e.X <= list.ItemHeight + 4) Toggle(i);   // clicked the circle
        }

        void DrawItem(object s, DrawItemEventArgs e)
        {
            if (e.Index < 0 || e.Index >= items.Count) return;
            var it = items[e.Index];
            var g = e.Graphics;
            bool sel = (e.State & DrawItemState.Selected) != 0 && list.Focused;
            using (var bg = new SolidBrush(sel ? Field : Glass)) g.FillRectangle(bg, e.Bounds);

            g.SmoothingMode = SmoothingMode.AntiAlias;
            int d = Math.Max(10, e.Bounds.Height - 14);
            var circle = new Rectangle(e.Bounds.X + 2, e.Bounds.Y + (e.Bounds.Height - d) / 2, d, d);
            using (var pen = new Pen(it.Done ? Accent : Dim, 1.6f)) g.DrawEllipse(pen, circle);
            if (it.Done)
            {
                using (var br = new SolidBrush(Accent)) g.FillEllipse(br, Rectangle.Inflate(circle, -3, -3));
            }
            g.SmoothingMode = SmoothingMode.None;

            var textRect = new Rectangle(circle.Right + 9, e.Bounds.Y, e.Bounds.Width - circle.Right - 11, e.Bounds.Height);
            TextRenderer.DrawText(g, it.Text, it.Done && strike != null ? strike : list.Font, textRect,
                it.Done ? Dim : Ink, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }

        public override void Flush() { Save(); }
    }

    // ------------------------------------------------------------------ clock (click-through, true transparency)
    class ClockForm : Form
    {
        readonly Settings S;

        public ClockForm(Settings s)
        {
            S = s;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-32000, -32000);
            Size = new Size(1, 1);
            Text = "LiteWall clock";
        }

        protected override bool ShowWithoutActivation { get { return true; } }
        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= Native.WS_EX_LAYERED | Native.WS_EX_TRANSPARENT | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE;
                return cp;
            }
        }

        static float SystemScale()
        {
            try { using (var g = Graphics.FromHwnd(IntPtr.Zero)) return g.DpiX / 96f; } catch { return 1f; }
        }

        // Draws the time and date with a soft neon glow into a per-pixel-alpha bitmap.
        public void Render()
        {
            float k = SystemScale();
            var now = DateTime.Now;
            bool neon = S.ClockStyle != "clean";

            string time = now.ToString("t");
            string date = neon ? now.ToString("ddd d MMM").ToUpperInvariant() : now.ToString("dddd d MMMM");
            FontFamily fam = neon ? Fonts.DisplayFamily() : Fonts.Family("Segoe UI Light", "Segoe UI");
            float timeEm = (neon ? 30f : 28f) * k;
            float dateEm = (neon ? 12.5f : 13f) * k;

            using (var tp = new GraphicsPath())
            using (var dp = new GraphicsPath())
            {
                tp.AddString(time, fam, (int)FontStyle.Regular, timeEm, PointF.Empty, StringFormat.GenericTypographic);
                dp.AddString(date, fam, (int)FontStyle.Regular, dateEm, PointF.Empty, StringFormat.GenericTypographic);
                var tb = tp.GetBounds();
                var db = dp.GetBounds();

                using (var m = new Matrix()) { m.Translate(-tb.X, -tb.Y); tp.Transform(m); }
                using (var m = new Matrix()) { m.Translate(-db.X + 2 * k, -db.Y + tb.Height + 7 * k); dp.Transform(m); }
                if (neon)
                {
                    // Lean it forward like the wallpaper's motion.
                    using (var shear = new Matrix(1, 0, -0.16f, 1, 0, 0)) { tp.Transform(shear); dp.Transform(shear); }
                }

                var all = RectangleF.Union(tp.GetBounds(), dp.GetBounds());
                int pad = (int)Math.Ceiling(14 * k);
                int w = (int)Math.Ceiling(all.Width) + pad * 2;
                int h = (int)Math.Ceiling(all.Height) + pad * 2;
                using (var m = new Matrix()) { m.Translate(pad - all.X, pad - all.Y); tp.Transform(m); dp.Transform(m); }

                using (var bmp = new Bitmap(w, h))
                {
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.Clear(Color.Transparent);
                        if (neon)
                        {
                            Glow(g, tp, Color.FromArgb(0, 165, 255), k, 1f);
                            Glow(g, dp, Color.FromArgb(255, 40, 90), k, 0.9f);
                            using (var b = new SolidBrush(Color.FromArgb(236, 246, 255))) g.FillPath(b, tp);
                            using (var b = new SolidBrush(Color.FromArgb(255, 205, 215))) g.FillPath(b, dp);
                        }
                        else
                        {
                            Glow(g, tp, Color.Black, k, 0.8f);
                            Glow(g, dp, Color.Black, k, 0.8f);
                            using (var b = new SolidBrush(Color.FromArgb(240, 240, 240))) g.FillPath(b, tp);
                            using (var b = new SolidBrush(Color.FromArgb(205, 210, 220))) g.FillPath(b, dp);
                        }
                    }

                    var wa = Screen.PrimaryScreen.WorkingArea;
                    int margin = (int)(24 * k) - pad;
                    string c = S.ClockCorner ?? "tl";
                    int x = c.EndsWith("r") ? wa.Right - w - margin : wa.Left + margin;
                    int y = c.StartsWith("b") ? wa.Bottom - h - margin : wa.Top + margin;
                    Native.PushLayeredBitmap(Handle, bmp, x, y);
                }
            }
        }

        // Soft glow: a few wide, faint strokes under the text.
        static void Glow(Graphics g, GraphicsPath p, Color c, float k, float strength)
        {
            float[] widths = { 11f, 7f, 4.5f, 2.2f };
            int[] alphas = { 14, 26, 48, 95 };
            for (int i = 0; i < widths.Length; i++)
                using (var pen = new Pen(Color.FromArgb((int)(alphas[i] * strength), c), widths[i] * k) { LineJoin = LineJoin.Round })
                    g.DrawPath(pen, p);
        }
    }

    // ------------------------------------------------------------------ widget manager (placement + hover fade)
    class Widgets
    {
        readonly TrayApp app;
        ClockForm clock;
        NotesForm notes;
        ChecklistForm checklist;
        readonly System.Windows.Forms.Timer fadeTimer;
        readonly System.Windows.Forms.Timer clockTimer;
        IntPtr owner;
        double level;              // 0 = hidden, 1 = fully shown
        DateTime lastInside;
        string lastClockText;

        public Widgets(TrayApp app)
        {
            this.app = app;
            fadeTimer = new System.Windows.Forms.Timer { Interval = 150 };
            fadeTimer.Tick += delegate { FadeTick(); };
            clockTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            clockTimer.Tick += delegate { ClockTick(); };
        }

        Settings S { get { return app.S; } }

        public void Rebuild()
        {
            DisposeForms();
            owner = Desktop.IconHost();

            if (S.ShowClock)
            {
                clock = new ClockForm(S);
                Native.SetOwner(clock.Handle, owner);
                clock.Show();
                lastClockText = null;
                ClockTick();
                clockTimer.Start();
            }
            else clockTimer.Stop();

            if (S.ShowNotes)
            {
                MigrateLayout();
                notes = new NotesForm(NotesStore.NoteIds(), S.NotePage);
                notes.Moved += delegate { SaveLayout(); };
                notes.PageChanged += delegate { S.NotePage = notes.CurrentId; S.Save(); };
                PlaceFromLayout(notes, "notes", DefaultNotesSpot());
                ShowPanel(notes);

                checklist = new ChecklistForm();
                checklist.Moved += delegate { SaveLayout(); };
                PlaceFromLayout(checklist, "list", DefaultChecklistSpot());
                ShowPanel(checklist);

                notes.Obstacles = delegate { return Others(notes); };
                checklist.Obstacles = delegate { return Others(checklist); };
                // An older layout may have them on top of each other: put the checklist under the notes.
                if (Rectangle.Inflate(notes.Bounds, Gap, Gap).IntersectsWith(checklist.Bounds))
                {
                    checklist.Location = DefaultChecklistSpot();
                    SaveLayout();
                }

                // Show everything briefly at start so you know where it is, then it fades.
                RevealFor(2);
                fadeTimer.Start();
            }
            else fadeTimer.Stop();
        }

        // v1.3 kept one position per note ("note:<id>"); the single panel takes the first one's.
        void MigrateLayout()
        {
            var old = S.Layout.Keys.Where(k => k.StartsWith("note:", StringComparison.OrdinalIgnoreCase)).ToList();
            if (old.Count == 0) return;
            if (!S.Layout.ContainsKey("notes"))
            {
                var first = old.OrderBy(k => { int n; return int.TryParse(k.Substring(5), out n) ? n : int.MaxValue; }).First();
                S.Layout["notes"] = S.Layout[first];
            }
            foreach (var k in old) S.Layout.Remove(k);
            S.Save();
        }

        IEnumerable<GlassPanel> Panels()
        {
            if (notes != null) yield return notes;
            if (checklist != null) yield return checklist;
        }

        IEnumerable<Rectangle> Others(GlassPanel me)
        {
            return Panels().Where(p => p != me && !p.IsDisposed).Select(p => p.Bounds).ToList();
        }

        void ShowPanel(GlassPanel p)
        {
            Native.SetOwner(p.Handle, owner);
            p.Opacity = Math.Max(0.01, Math.Min(0.99, level * S.NotesOpacity / 100.0));
            if (level > 0) p.Show();
        }

        // From the tray menu or library window: add a note page and show it.
        public void CreateNote()
        {
            if (!S.ShowNotes || notes == null) { S.ShowNotes = true; S.Save(); Rebuild(); }
            if (notes == null) return;
            RevealFor(3);
            notes.AddPage();
        }

        // ---------- placement
        Rectangle WorkArea { get { return Screen.PrimaryScreen.WorkingArea; } }
        int Gap { get { return Math.Max(10, WorkArea.Width / 140); } }

        Point DefaultNotesSpot()
        {
            var wa = WorkArea;
            int m = Gap * 3;
            return new Point(wa.Right - notes.Width - m, wa.Top + m);
        }

        Point DefaultChecklistSpot()
        {
            if (notes == null)
            {
                var wa = WorkArea;
                return new Point(wa.Right - checklist.Width - Gap * 3, wa.Top + Gap * 3);
            }
            return new Point(notes.Left, notes.Bottom + Gap);
        }

        void PlaceFromLayout(GlassPanel p, string key, Point fallback)
        {
            string v;
            if (S.Layout.TryGetValue(key, out v))
            {
                var n = (v ?? "").Split(',');
                int x, y, w, h;
                if (n.Length >= 2 && int.TryParse(n[0], out x) && int.TryParse(n[1], out y))
                {
                    var size = p.Size;
                    if (n.Length >= 4 && int.TryParse(n[2], out w) && int.TryParse(n[3], out h) && w >= 120 && h >= 80)
                        size = new Size(w, h);
                    var r = new Rectangle(new Point(x, y), size);
                    if (Screen.AllScreens.Any(sc => sc.WorkingArea.IntersectsWith(r)))
                    {
                        p.Size = size;
                        p.Location = r.Location;
                        return;
                    }
                }
            }
            p.Location = fallback;
        }

        void SaveLayout()
        {
            if (notes != null) S.Layout["notes"] = Pack(notes);
            if (checklist != null) S.Layout["list"] = Pack(checklist);
            S.Save();
        }

        static string Pack(Form f) { return f.Left + "," + f.Top + "," + f.Width + "," + f.Height; }

        public void ResetPositions()
        {
            S.Layout.Clear();
            S.Save();
            if (notes != null) notes.Location = DefaultNotesSpot();
            if (checklist != null) checklist.Location = DefaultChecklistSpot();
            RevealFor(3);
        }

        // ---------- hover fade
        void RevealFor(int seconds)
        {
            level = 1;
            lastInside = DateTime.Now.AddSeconds(seconds);
            ApplyLevel();
        }

        // A panel counts as "hovered" when the mouse is anywhere in the strip from the panel to its side of the screen.
        bool MouseNearPanels()
        {
            var c = Cursor.Position;
            foreach (var p in Panels())
            {
                var b = p.Bounds;
                var scr = Screen.FromRectangle(b).Bounds;
                int pad = b.Width / 4;
                Rectangle strip = b.Left + b.Width / 2 >= scr.Left + scr.Width / 2
                    ? Rectangle.FromLTRB(b.Left - pad, scr.Top, scr.Right, scr.Bottom)
                    : Rectangle.FromLTRB(scr.Left, scr.Top, b.Right + pad, scr.Bottom);
                if (strip.Contains(c)) return true;
            }
            return false;
        }

        void FadeTick()
        {
            if (!Panels().Any()) return;
            var now = DateTime.Now;
            bool want = true;
            if (S.NotesAutoHide)
            {
                bool typing = Panels().Any(p => (now - p.LastTyping).TotalSeconds < 2.5);
                bool busy = Panels().Any(p => p.Busy);
                if (MouseNearPanels() || typing || busy) { if (lastInside < now) lastInside = now; }
                want = now <= lastInside || (now - lastInside).TotalMilliseconds < 1000;
            }

            double target = want ? 1 : 0;
            if (Math.Abs(target - level) < 0.001) { fadeTimer.Interval = 150; return; }
            fadeTimer.Interval = 30;
            level = target > level ? Math.Min(1, level + 0.15) : Math.Max(0, level - 0.07);
            ApplyLevel();
        }

        public void ApplyLevel()
        {
            double op = Math.Min(0.99, level * S.NotesOpacity / 100.0);
            foreach (var p in Panels().ToList())
            {
                try
                {
                    if (level <= 0) { if (p.Visible) { p.Hide(); p.OnFadedOut(); } }
                    else { p.Opacity = Math.Max(0.01, op); if (!p.Visible) p.Show(); }
                }
                catch { }
            }
        }

        // ---------- clock
        void ClockTick()
        {
            if (clock == null) return;
            string t = DateTime.Now.ToString("t") + DateTime.Today.ToShortDateString();
            if (t == lastClockText) return;
            lastClockText = t;
            try { clock.Render(); } catch (Exception ex) { LiteLog.Write("Clock render failed: " + ex.Message); }
        }

        // ---------- teardown
        public void FlushAll() { foreach (var p in Panels()) { try { p.Flush(); } catch { } } }

        // Locks any unlocked note again (used when the PC is locked).
        public void RelockNotes() { try { if (notes != null) notes.Relock(); } catch { } }

        void DisposeForms()
        {
            foreach (var p in Panels().ToList()) { try { p.Flush(); p.Close(); p.Dispose(); } catch { } }
            notes = null;
            checklist = null;
            try { if (clock != null) { clock.Close(); clock.Dispose(); } } catch { }
            clock = null;
        }

        public void Dispose()
        {
            fadeTimer.Stop();
            clockTimer.Stop();
            DisposeForms();
        }
    }

    // ------------------------------------------------------------------ auto-updater (GitHub Releases)
    //
    // Every release on GitHub carries the MSI and a small latest.json, for example:
    //   {"version":"1.3.1","installer":"https://github.com/<you>/LiteWall/releases/download/v1.3.1/LiteWall-1.3.1-setup.exe","sha256":"..."}
    // LiteWall reads https://github.com/<you>/LiteWall/releases/latest/download/latest.json every few hours,
    // downloads a newer MSI, checks its SHA-256, and installs it the next time you're away from the PC.
    class Updater
    {
        // Filled in by scripts/build-release.sh from the GitHub repository the release is built in.
        // A settings.ini line "UpdateRepo=owner/LiteWall" overrides it.
        public const string BakedRepo = "__GITHUB_REPO__";

        readonly TrayApp app;
        readonly System.Windows.Forms.Timer timer;
        DateTime nextCheck;
        string pendingInstaller;   // the downloaded setup .exe
        string pendingNotes;       // "what's new" for it, from latest.json
        bool askWhenFree;          // show the update question once no game/video is fullscreen
        bool asking;               // the question is on screen
        Version pendingVersion;
        volatile bool checking;

        public Updater(TrayApp app)
        {
            this.app = app;
            timer = new System.Windows.Forms.Timer { Interval = 60 * 1000 };
            timer.Tick += delegate { Tick(); };
            nextCheck = DateTime.Now.AddSeconds(45);
        }

        public static Version Current { get { return Assembly.GetExecutingAssembly().GetName().Version; } }
        public static string VersionText { get { var v = Current; return v.Major + "." + v.Minor + "." + Math.Max(0, v.Build); } }
        static Version Norm(Version v) { return new Version(v.Major, v.Minor, Math.Max(0, v.Build)); }

        public string Repo
        {
            get
            {
                string r = (app.S.UpdateRepo ?? "").Trim().Trim('/');
                if (r.Length > 0) return r;
                if (!BakedRepo.StartsWith("__")) return BakedRepo;
                // Backup: the installer records the repository in the registry.
                try
                {
                    using (var k = Registry.CurrentUser.OpenSubKey(@"Software\LiteWall"))
                    {
                        string fromInstaller = k == null ? null : k.GetValue("UpdateRepo") as string;
                        if (!string.IsNullOrEmpty(fromInstaller) && fromInstaller.Contains("/")) return fromInstaller.Trim().Trim('/');
                    }
                }
                catch { }
                return null;
            }
        }
        public bool Configured { get { return Repo != null; } }
        public bool HasPending { get { return pendingInstaller != null; } }

        static string UpdatesDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LiteWall", "updates"); }
        }

        public void Start()
        {
            CleanOld();
            ReportLastAttempt();
            timer.Start();
        }

        // After an update, the new copy confirms it worked (or notices that it didn't).
        void ReportLastAttempt()
        {
            string tried = (app.S.UpdateAttempt ?? "").Trim();
            if (tried.Length == 0) return;
            app.S.UpdateAttempt = "";
            Version v;
            if (!Version.TryParse(tried, out v)) { app.S.Save(); return; }
            if (Norm(Current) >= Norm(v))
            {
                LiteLog.Write("Updated to " + VersionText + ".");
                app.S.UpdateFailed = "";
                app.S.Save();
                string repo = Repo;
                app.Notify("LiteWall " + VersionText + " installed successfully", "Click to see what's new.",
                    repo == null ? (Action)null : delegate { OpenPage("https://github.com/" + repo + "/releases/tag/v" + VersionText); });
            }
            else
            {
                LiteLog.Write("Update to " + tried + " didn't install; still on " + VersionText + ".");
                app.S.UpdateFailed = tried + "|" + DateTime.Now.ToString("s");
                app.S.Save();
                string repo = Repo;
                app.Notify("LiteWall couldn't update itself", "Version " + tried + " didn't install. Click to download it and install it yourself.",
                    repo == null ? (Action)null : delegate { OpenPage("https://github.com/" + repo + "/releases/latest"); });
            }
        }

        // True if the same version failed to install less than a day ago (so don't keep retrying it).
        bool RecentlyFailed(Version v)
        {
            var parts = (app.S.UpdateFailed ?? "").Split('|');
            Version failed; DateTime when;
            return parts.Length == 2 && Version.TryParse(parts[0], out failed) && Norm(failed) == Norm(v)
                && DateTime.TryParse(parts[1], out when) && (DateTime.Now - when).TotalHours < 24;
        }

        static void OpenPage(string url) { try { Process.Start(url); } catch { } }

        // Can this process write into the folder? (Program Files can't be written without admin rights.)
        static bool CanWrite(string dir)
        {
            try
            {
                string probe = Path.Combine(dir, ".litewall-write-test");
                File.WriteAllText(probe, "x");
                File.Delete(probe);
                return true;
            }
            catch { return false; }
        }

        static string PersonalProgramsDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "LiteWall"); }
        }

        public void Stop() { timer.Stop(); }

        void Tick()
        {
            // An update is ready but a game or fullscreen video was in front: ask once it isn't.
            if (askWhenFree && pendingInstaller != null && !asking && !app.ForegroundIsFullscreen())
            {
                AskToInstall(false);
                return;
            }
            if (DateTime.Now >= nextCheck)
            {
                nextCheck = DateTime.Now.AddHours(6);
                if (app.S.AutoUpdate) Check(false);
            }
        }

        public void Check(bool userAsked)
        {
            if (checking) return;
            if (pendingInstaller != null && File.Exists(pendingInstaller))
            {
                if (userAsked) AskToInstall(true);
                return;
            }
            string repo = Repo;
            if (repo == null)
            {
                if (userAsked) app.Notify("Updates aren't set up yet",
                    "Install LiteWall from its GitHub release page once, and it'll update itself from then on.", null);
                return;
            }

            checking = true;
            ThreadPool.QueueUserWorkItem(delegate
            {
                string error = null, installer = null, notes = null;
                Version ver = null;
                try
                {
                    ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;   // TLS 1.2
                    using (var wc = new WebClient())
                    {
                        wc.Headers[HttpRequestHeader.UserAgent] = "LiteWall/" + VersionText;
                        string json = wc.DownloadString("https://github.com/" + repo + "/releases/latest/download/latest.json");
                        string vs = Field(json, "version"), url = Field(json, "installer"), sha = Field(json, "sha256");
                        notes = JsonText(json, "notes");
                        if (vs == null || url == null || sha == null) throw new Exception("latest.json is missing a field");
                        ver = Norm(new Version(vs.TrimStart('v', 'V')));
                        if (ver > Norm(Current))
                        {
                            // Only ever download installers from this repository's own releases, over HTTPS.
                            if (!url.StartsWith("https://github.com/" + repo + "/releases/download/", StringComparison.OrdinalIgnoreCase))
                                throw new Exception("the installer link doesn't point at this repository's releases");
                            Directory.CreateDirectory(UpdatesDir);
                            string path = Path.Combine(UpdatesDir, "LiteWall-" + ver + "-setup.exe");
                            string part = path + ".part";
                            wc.DownloadFile(url, part);
                            if (!string.Equals(Sha256(part), sha.Trim(), StringComparison.OrdinalIgnoreCase))
                            {
                                File.Delete(part);
                                throw new Exception("the download didn't match its checksum");
                            }
                            if (File.Exists(path)) File.Delete(path);
                            File.Move(part, path);
                            installer = path;
                        }
                    }
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    LiteLog.Write("Update check failed: " + ex.Message);
                }
                app.RunOnUi(delegate
                {
                    checking = false;
                    if (installer != null)
                    {
                        pendingInstaller = installer;
                        pendingVersion = ver;
                        pendingNotes = notes;
                        LiteLog.Write("Update " + ver + " downloaded and verified.");
                        // An automatic check doesn't re-ask about a version that failed to install today.
                        if (userAsked || !RecentlyFailed(ver)) AskToInstall(userAsked);
                    }
                    else if (userAsked && error != null) app.Notify("Couldn't check for updates", error, null);
                    else if (userAsked) app.Notify("LiteWall is up to date", "You have version " + VersionText + ".", null);
                });
            });
        }

        // "LiteWall x.y.z is available - install it now?" Yes installs straight away; No waits until
        // LiteWall next starts (or you check for updates yourself).
        void AskToInstall(bool userAsked)
        {
            if (pendingInstaller == null || asking) return;
            if (!userAsked && app.ForegroundIsFullscreen()) { askWhenFree = true; return; }   // don't pop up over a game
            askWhenFree = false;
            asking = true;
            try
            {
                var msg = new StringBuilder();
                msg.Append("LiteWall " + pendingVersion + " is available. You have " + VersionText + ".");
                string notes = TidyNotes(pendingNotes);
                if (notes.Length > 0) msg.Append("\n\nWhat's new:\n" + notes);
                msg.Append("\n\nInstall it now? LiteWall closes for a few seconds and reopens. Your notes and settings are kept.");
                var answer = app.AskOnTop(msg.ToString(), "LiteWall update", MessageBoxButtons.YesNo, MessageBoxIcon.Information);
                if (answer == DialogResult.Yes) Install();
                else LiteLog.Write("Update " + pendingVersion + " postponed.");
            }
            finally { asking = false; }
        }

        // Turns the release notes into plain text for the question box.
        static string TidyNotes(string notes)
        {
            if (string.IsNullOrEmpty(notes)) return "";
            var lines = notes.Replace("\r", "").Split('\n')
                .Select(l => l.Trim())
                .Where(l => l.Length > 0)
                .Select(l => (l.StartsWith("- ") ? "\u2022 " + l.Substring(2) : l).Replace("**", "").Replace("`", ""))
                .ToList();
            string text = string.Join("\n", lines);
            return text.Length > 700 ? text.Substring(0, 700).TrimEnd() + "\u2026" : text;
        }

        // A JSON string value, with its escapes (\n, \", \uXXXX) turned back into text.
        static string JsonText(string json, string name)
        {
            var m = Regex.Match(json, "\"" + Regex.Escape(name) + @"""\s*:\s*""((?:\\.|[^""\\])*)""");
            if (!m.Success) return null;
            try { return Regex.Unescape(m.Groups[1].Value); } catch { return null; }
        }

        public void Install()
        {
            if (pendingInstaller == null || !File.Exists(pendingInstaller)) return;
            try
            {
                // Update the copy that's running, wherever it lives. /D= must come last and unquoted.
                // The installer starts LiteWall again from that folder when it's done.
                string dir = Path.GetDirectoryName(Application.ExecutablePath);
                if (!CanWrite(dir))
                {
                    // e.g. C:\Program Files: an update without admin rights can't change it, so move to the personal folder.
                    LiteLog.Write("Can't write to " + dir + "; installing into " + PersonalProgramsDir + " instead.");
                    dir = PersonalProgramsDir;
                }
                LiteLog.Write("Installing update " + pendingVersion + " into " + dir);
                app.S.UpdateAttempt = pendingVersion.ToString();
                app.SaveEverything();   // notes saved (and locked ones encrypted) before anything is replaced
                var psi = new ProcessStartInfo(pendingInstaller, "/S /D=" + dir) { UseShellExecute = false };
                Process.Start(psi);
                app.ExitApp(true);   // keep the start-up still while the update installs
            }
            catch (Exception ex) { LiteLog.Write("Update install failed to start: " + ex.Message); }
        }

        // Deletes installers for versions we already have.
        void CleanOld()
        {
            try
            {
                if (!Directory.Exists(UpdatesDir)) return;
                foreach (var f in Directory.GetFiles(UpdatesDir, "LiteWall-*-setup.exe*"))
                {
                    var m = Regex.Match(Path.GetFileName(f), @"LiteWall-(\d+\.\d+\.\d+)");
                    if (!m.Success || f.EndsWith(".part") || Norm(new Version(m.Groups[1].Value)) <= Norm(Current)) File.Delete(f);
                }
            }
            catch { }
        }

        static string Field(string json, string name)
        {
            var m = Regex.Match(json, "\"" + Regex.Escape(name) + "\"\\s*:\\s*\"([^\"]*)\"");
            return m.Success ? m.Groups[1].Value : null;
        }

        static string Sha256(string path)
        {
            using (var sha = SHA256.Create())
            using (var fs = File.OpenRead(path))
                return BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
        }
    }

    // ------------------------------------------------------------------ the tray app
    class TrayApp : ApplicationContext
    {
        public Settings S;
        readonly NotifyIcon tray;
        readonly List<Player> players = new List<Player>();
        readonly System.Windows.Forms.Timer watchTimer;
        readonly System.Windows.Forms.Timer rebuildTimer;
        readonly ShellWatcher shell;
        bool manualPause, locked;
        int attachRetries;
        bool widgetsDirty;
        LibraryForm library;
        public Widgets Widgets;
        public Updater Updates;
        public StartupStills Stills;
        System.Windows.Forms.Timer resourceTimer;
        ulong lastReadBytes;
        DateTime lastReadAt = DateTime.MinValue;
        readonly Control invoker;          // lets background work hop back onto the UI thread
        Action balloonAction;

        public TrayApp(string[] args)
        {
            S = Settings.Load();
            Directory.CreateDirectory(Settings.Dir);
            invoker = new Control();
            invoker.CreateControl();
            var h = invoker.Handle;
            Mf.Startup();
            Stills = new StartupStills(S, RunOnUi);
            ScanLibraryFolder();

            // Opening a video file with LiteWall sets it on all monitors.
            foreach (var arg in args)
                if (File.Exists(arg)) { AddToLibrary(arg); SetVideo("*", arg, false); }

            tray = new NotifyIcon();
            tray.Icon = MakeIcon();
            tray.Text = "LiteWall";
            tray.ContextMenuStrip = Dark.Menu();
            tray.ContextMenuStrip.ShowImageMargin = true;
            tray.ContextMenuStrip.Opening += delegate { BuildMenu(); };
            tray.DoubleClick += delegate { ShowLibrary(); };
            tray.BalloonTipClicked += delegate { var a = balloonAction; balloonAction = null; if (a != null) a(); };
            BuildMenu();
            tray.Visible = true;

            watchTimer = new System.Windows.Forms.Timer();
            watchTimer.Interval = 1500;
            watchTimer.Tick += delegate { Watch(); };

            rebuildTimer = new System.Windows.Forms.Timer();
            rebuildTimer.Tick += delegate
            {
                rebuildTimer.Stop();
                Rebuild();
                if (widgetsDirty) { widgetsDirty = false; Widgets.Rebuild(); }
            };

            shell = new ShellWatcher();
            shell.ExplorerRestarted += delegate { attachRetries = 0; widgetsDirty = true; ScheduleRebuild(2500); };
            SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
            SystemEvents.SessionSwitch += OnSessionSwitch;

            Rebuild();
            Widgets = new Widgets(this);
            Widgets.Rebuild();
            watchTimer.Start();

            Updates = new Updater(this);
            Updates.Start();

            LiteLog.Write("Monitors: " + string.Join(", ", Screen.AllScreens.Select(sc => sc.Bounds.Width + "x" + sc.Bounds.Height + (sc.Primary ? " (main)" : ""))));
            resourceTimer = new System.Windows.Forms.Timer { Interval = 60 * 1000 };
            resourceTimer.Tick += delegate { resourceTimer.Interval = 5 * 60 * 1000; LogResources(); };
            resourceTimer.Start();

            // A little after start: if "Start with Windows" is on, (re)point it at this copy and move it from
            // the slow Run key to the faster sign-in task where Windows allows that.
            string exe = Application.ExecutablePath;
            ThreadPool.QueueUserWorkItem(delegate
            {
                Thread.Sleep(20000);
                try
                {
                    if (!Autostart.IsEnabled) return;
                    Autostart.Enable(exe);
                    LiteLog.Write("Start with Windows: " + (Autostart.Method == "task" ? "sign-in task (starts straight away)" : "Run key (Windows may delay it)"));
                }
                catch { }
            });

            bool anyVideo = S.Video.Values.Any(v => v != "off");
            if (!anyVideo) ShowLibrary();
            Native.TrimMemory();
        }

        // ---------- library
        public void ScanLibraryFolder()
        {
            try
            {
                Directory.CreateDirectory(Settings.LibraryFolder);
                foreach (var f in Directory.GetFiles(Settings.LibraryFolder))
                    if (IsVideo(f)) AddToLibrary(f, false);
            }
            catch { }
            S.Library = S.Library.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            S.Save();
        }

        public static bool IsVideo(string path)
        {
            string e = Path.GetExtension(path).ToLowerInvariant();
            return e == ".mp4" || e == ".m4v" || e == ".webm" || e == ".mkv" || e == ".mov" || e == ".wmv" || e == ".avi" || e == ".asf";
        }

        public void AddToLibrary(string path, bool save = true)
        {
            path = Path.GetFullPath(path);
            if (!S.Library.Contains(path, StringComparer.OrdinalIgnoreCase)) S.Library.Add(path);
            if (save) S.Save();
        }

        public void RemoveFromLibrary(string path)
        {
            OptimisedCopies.Delete(path);
            VideoSettingsStore.Remove(path);
            S.Library.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
            foreach (var k in S.Video.Keys.ToList())
                if (string.Equals(S.Video[k], path, StringComparison.OrdinalIgnoreCase)) S.Video.Remove(k);
            S.Save();
            Rebuild();
        }

        // device "*" = every monitor. path null = turn off.
        public void SetVideo(string device, string path, bool rebuild = true)
        {
            if (device == "*")
            {
                S.Video.Clear();
                S.Video["*"] = path ?? "off";
            }
            else S.Video[device] = path ?? "off";
            S.Save();
            if (rebuild) Rebuild();
        }

        public IEnumerable<Player> Players { get { return players; } }

        // ---------- playback
        void ScheduleRebuild(int ms) { rebuildTimer.Stop(); rebuildTimer.Interval = ms; rebuildTimer.Start(); }

        public void Rebuild()
        {
            if (nativeTesting) return;   // the output test has the screens
            StopAll();

            if (UseNative)
            {
                // The C++ player does the video; it reads the same settings, so save them first.
                S.Save();
                Stills.Update(Wanted());
                EnsureNative();
                UpdateTrayText();
                return;
            }
            StopNative();

            var wanted = new List<Tuple<Screen, string>>();
            foreach (var sc in Screen.AllScreens)
            {
                string v = S.VideoFor(sc.DeviceName);
                if (v != null && File.Exists(v)) wanted.Add(Tuple.Create(sc, v));
            }
            if (wanted.Count == 0) { Stills.Update(new List<Tuple<Rectangle, string>>()); Desktop.RefreshWallpaper(); UpdateTrayText(); return; }

            var desk = Desktop.Find(S.DesktopMode);
            if (desk == null)
            {
                // Explorer not ready yet (common right after login) - try again shortly.
                if (attachRetries++ < 20) ScheduleRebuild(3000);
                UpdateTrayText();
                return;
            }
            attachRetries = 0;

            var decoders = new Dictionary<string, SharedVideo>(StringComparer.OrdinalIgnoreCase);
            foreach (var w in wanted)
            {
                var o = PlaybackFor(w.Item2);
                SharedVideo sv = null;
                if (WantsShared(o))
                {
                    string file = o.File ?? w.Item2;
                    if (!decoders.TryGetValue(file, out sv))
                    {
                        try { sv = new SharedVideo(file, o); decoders[file] = sv; }
                        catch (Exception ex)
                        {
                            sv = null;
                            sharedFailed = true;
                            LiteLog.Write("Shared decoder unavailable (" + ex.Message + "); playing the video separately on each screen.");
                        }
                    }
                }
                var p = new Player(w.Item1.DeviceName, w.Item1.Bounds, w.Item2);
                if (p.Start(S, desk, o, sv)) players.Add(p);
            }
            foreach (var sv in decoders.Values)
            {
                if (sv.ScreenCount == 0) { sv.Dispose(); continue; }
                try { sv.Begin(); sharedVideos.Add(sv); }
                catch (Exception ex)
                {
                    sv.Dispose();
                    sharedFailed = true;
                    LiteLog.Write("Shared decoder couldn't start (" + ex.Message + "); playing the video separately on each screen.");
                    ScheduleRebuild(500);
                }
            }
            RefreshStills();
            UpdateTrayText();
            Watch();
        }

        // ---------- the C++ player (LiteWallPlayer.exe)
        // LiteWall starts it, tells it to re-read the settings or pause, and closes it. If it stops with an error,
        // LiteWall plays the video itself again for the rest of the session.
        Process native;
        bool nativeFailed, nativeStopping, nativePauseSent;
        const int WM_PLAYER_RELOAD = 0x8001, WM_PLAYER_PAUSE = 0x8002, WM_PLAYER_CLOSE = 0x8003;

        public static string NativePath { get { return Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "LiteWallPlayer.exe"); } }
        public static bool NativePlayerInstalled { get { return File.Exists(NativePath); } }
        bool UseNative { get { return S.NativePlayer && !nativeFailed && NativePlayerInstalled; } }
        bool NativeRunning { get { try { return native != null && !native.HasExited; } catch { return false; } } }

        List<Tuple<Rectangle, string>> Wanted()
        {
            var list = new List<Tuple<Rectangle, string>>();
            foreach (var sc in Screen.AllScreens)
            {
                string v = S.VideoFor(sc.DeviceName);
                if (v != null && File.Exists(v)) list.Add(Tuple.Create(sc.Bounds, v));
            }
            return list;
        }

        static IntPtr NativeWindow() { return Native.FindWindow("LiteWallPlayerControl", null); }

        void EnsureNative()
        {
            if (NativeRunning)
            {
                Native.PostMessage(NativeWindow(), WM_PLAYER_RELOAD, IntPtr.Zero, IntPtr.Zero);
                return;
            }
            // A player left over from before an update closes itself when it notices; ask it to go now.
            foreach (var old in Process.GetProcessesByName("LiteWallPlayer"))
            {
                try
                {
                    Native.PostMessage(NativeWindow(), WM_PLAYER_CLOSE, IntPtr.Zero, IntPtr.Zero);
                    if (!old.WaitForExit(3000)) old.Kill();
                }
                catch { }
            }
            try
            {
                native = Process.Start(new ProcessStartInfo(NativePath, "--parent " + Process.GetCurrentProcess().Id) { UseShellExecute = false });
                nativeStopping = false;
                nativePauseSent = false;
                LiteLog.Write("Started the C++ video player.");
            }
            catch (Exception ex)
            {
                LiteLog.Write("The C++ video player couldn't start (" + ex.Message + "); LiteWall is playing the video itself.");
                nativeFailed = true;
                native = null;
                ScheduleRebuild(500);
            }
        }

        string NativeMemory()
        {
            try
            {
                if (!NativeRunning) return "";
                native.Refresh();
                return "; C++ player: " + (native.PrivateMemorySize64 / 1048576) + " MB private, " + (native.WorkingSet64 / 1048576) + " MB in RAM";
            }
            catch { return ""; }
        }

        void StopNative()
        {
            if (native == null) return;
            nativeStopping = true;
            try
            {
                if (!native.HasExited)
                {
                    Native.PostMessage(NativeWindow(), WM_PLAYER_CLOSE, IntPtr.Zero, IntPtr.Zero);
                    if (!native.WaitForExit(3000)) native.Kill();
                }
            }
            catch { }
            try { native.Dispose(); } catch { }
            native = null;
        }

        // Called every 1.5 s while the C++ player is in charge.
        void WatchNative()
        {
            if (native == null) return;
            bool exited;
            try { exited = native.HasExited; } catch { exited = true; }
            if (exited)
            {
                int code = -1;
                try { code = native.ExitCode; } catch { }
                try { native.Dispose(); } catch { }
                native = null;
                if (nativeTesting) { OutputTestDone(code); return; }
                if (nativeStopping) return;
                nativeFailed = true;
                LiteLog.Write("The C++ video player stopped" + (code == 3 ? " after the video kept failing" : code == 2 ? " because it couldn't find the desktop" : " unexpectedly (code " + code + ")")
                    + "; LiteWall is playing the video itself for the rest of this session.");
                Rebuild();
                return;
            }
            if (manualPause != nativePauseSent)
            {
                if (Native.PostMessage(NativeWindow(), WM_PLAYER_PAUSE, new IntPtr(manualPause ? 1 : 0), IntPtr.Zero)) nativePauseSent = manualPause;
            }
        }

        // The C++ player tries each way of drawing the video and asks which one moves (see LiteWallPlayer.cpp).
        bool nativeTesting;

        public void StartOutputTest()
        {
            if (nativeTesting) return;
            StopAll();
            StopNative();
            try
            {
                native = Process.Start(new ProcessStartInfo(NativePath, "--parent " + Process.GetCurrentProcess().Id + " --output-test") { UseShellExecute = false });
                nativeTesting = true;
                nativeStopping = false;
                LiteLog.Write("Started the video output test.");
            }
            catch (Exception ex) { LiteLog.Write("The output test couldn't start: " + ex.Message); Rebuild(); }
        }

        void OutputTestDone(int code)
        {
            nativeTesting = false;
            if (code == 10) { S.NativePlayer = true; nativeFailed = false; S.Save(); }
            LiteLog.Write("Output test finished: " + (code == 10 ? "found a way that works; using the C++ player." : code == 11 ? "found a way that works." : "nothing chosen."));
            Rebuild();
        }

        public void NativeSwitched()
        {
            nativeFailed = false;
            Rebuild();
        }

        // Decoders shared between screens. sharedFailed switches back to one player per screen for this session.
        readonly List<SharedVideo> sharedVideos = new List<SharedVideo>();
        bool sharedFailed;

        void StopAll()
        {
            foreach (var sv in sharedVideos)
            {
                if (sv.Faulted && !sharedFailed)
                {
                    sharedFailed = true;
                    LiteLog.Write("Playing the video separately on each screen for the rest of this session.");
                }
                sv.Dispose();
            }
            sharedVideos.Clear();
            foreach (var p in players) p.Stop();
            players.Clear();
        }

        // Runs every 1.5s: decides which monitors should be paused, and restarts a faulted one.
        void Watch()
        {
            if (native != null) { WatchNative(); CheckLonger(); return; }
            if (players.Count == 0) return;

            if (players.Any(p => !p.Alive)) { ScheduleRebuild(2000); return; }

            bool onBattery = S.PauseBattery && SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Offline;
            var covered = CoveredScreens();

            foreach (var p in players)
            {
                bool pause = manualPause || locked || onBattery || covered.Contains(p.Device);
                if (p.PausedState != pause)
                {
                    p.SetPaused(pause);
                    p.PausedState = pause;
                }
            }
            CheckOptimise();
            CheckLonger();
        }

        HashSet<string> CoveredScreens()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!S.PauseFullscreen && !S.PauseMaximized) return set;

            IntPtr fg = Native.GetForegroundWindow();
            if (fg == IntPtr.Zero) return set;

            var cls = new StringBuilder(256);
            Native.GetClassName(fg, cls, cls.Capacity);
            string c = cls.ToString();
            if (c == "Progman" || c == "WorkerW" || c == "Shell_TrayWnd" || c == "Shell_SecondaryTrayWnd") return set;

            uint pid;
            Native.GetWindowThreadProcessId(fg, out pid);
            if (pid == (uint)Process.GetCurrentProcess().Id) return set;

            var screen = Screen.FromHandle(fg);
            Native.RECT r;
            if (!Native.GetWindowRect(fg, out r)) return set;
            var b = screen.Bounds;
            bool fullscreen = r.Left <= b.Left && r.Top <= b.Top && r.Right >= b.Right && r.Bottom >= b.Bottom;
            bool maximized = Native.IsZoomed(fg);

            if ((S.PauseFullscreen && fullscreen) || (S.PauseMaximized && (maximized || fullscreen)))
                set.Add(screen.DeviceName);
            return set;
        }

        public void TogglePause() { manualPause = !manualPause; Watch(); UpdateTrayText(); }

        // A video's own settings win over the global ones.
        public PlaybackOptions PlaybackFor(string path)
        {
            var v = VideoSettingsStore.Get(path);
            bool sound = v.Sound ?? S.Sound;
            var o = new PlaybackOptions
            {
                Scale = v.Scale ?? S.Scale,
                Anchor = v.Anchor ?? "center",
                Mute = !sound,
                Volume = v.Sound == true ? v.Volume : S.Volume,
                Rate = (float)v.Speed,
                File = v.Optimise == true ? (OptimisedCopies.ExistingFor(path) ?? path) : path
            };
            if (string.Equals(o.File, path, StringComparison.OrdinalIgnoreCase))
                o.ReportSize = delegate(Size sz) { videoSizes[path] = sz; };
            return o;
        }

        public string DisplayName(string path)
        {
            var v = VideoSettingsStore.Get(path);
            return !string.IsNullOrEmpty(v.Name) ? v.Name : Path.GetFileNameWithoutExtension(path);
        }

        public bool IsPaused { get { return manualPause; } }

        // ---------- longer looping copies of short clips
        // A short clip restarts often, and each restart needs the second decoder. LiteWall can join the clip end to end
        // into a ~1 minute copy (no re-encoding, so the same quality); the copy is a separate video in the library.
        readonly HashSet<string> askedLonger = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool probingLonger;
        LongerCopyForm longerForm;
        const double ShortClip = 20;   // seconds

        // Asked once per clip, the first time it plays; "No" is remembered.
        void CheckLonger()
        {
            if (probingLonger || longerForm != null || !NativePlayerInstalled || nativeTesting) return;
            foreach (var w in Wanted())
            {
                string path = w.Item2;
                if (askedLonger.Contains(path)) continue;
                askedLonger.Add(path);
                if (VideoSettingsStore.Get(path).Longer != null) continue;
                if (ForegroundIsFullscreen()) { askedLonger.Remove(path); continue; }   // ask later, not over a game
                OfferLonger(path, false);
                return;
            }
        }

        // fromMenu: the person chose it, so always ask (and explain if the clip isn't short).
        public void OfferLonger(string path, bool fromMenu)
        {
            if (probingLonger || longerForm != null) { if (longerForm != null) longerForm.Activate(); return; }
            probingLonger = true;
            ProbeDuration(path, delegate(double secs)
            {
                probingLonger = false;
                if (secs <= 0) { if (fromMenu) AskOnTop("LiteWall couldn't read how long this video is.", "LiteWall", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
                if (secs >= ShortClip)
                {
                    if (fromMenu) AskOnTop("\u201C" + DisplayName(path) + "\u201D is already " + Math.Round(secs) + " seconds long, so it doesn't need a longer copy.", "LiteWall", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                int times = Math.Max(2, Math.Min(50, (int)Math.Ceiling(60 / secs)));
                long size = 0;
                try { size = new FileInfo(path).Length; } catch { }
                string msg = "\u201C" + DisplayName(path) + "\u201D is a short clip (" + Math.Round(secs, 1) + " seconds), so it restarts every few seconds.\n\n"
                    + "Make a longer copy that plays it " + times + " times in a row (about " + Math.Round(secs * times) + " seconds)? It's the same picture and quality, "
                    + "restarts far less often, and uses less memory between restarts. It takes about " + Math.Max(1, size * times / 1048576) + " MB of disk space.\n\n"
                    + "The copy is added to your library next to the original, which stays as it is.";
                var answer = AskOnTop(msg, "Make a longer looping copy?", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                var v = VideoSettingsStore.Get(path);
                if (answer == DialogResult.Yes) StartLonger(path, secs, times);
                else
                {
                    v.Longer = false;
                    VideoSettingsStore.Set(path, v);
                    LiteLog.Write("Longer copy of " + Path.GetFileName(path) + " declined.");
                }
            });
        }

        // Runs "LiteWallPlayer.exe --probe" off the UI thread.
        void ProbeDuration(string path, Action<double> done)
        {
            var t = new Thread(delegate()
            {
                double secs = 0;
                try
                {
                    var psi = new ProcessStartInfo(NativePath, "--probe \"" + path + "\"") { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
                    using (var p = Process.Start(psi))
                    {
                        string line;
                        while ((line = p.StandardOutput.ReadLine()) != null)
                        {
                            var f = line.Split(' ');
                            if (f.Length >= 2 && f[0] == "duration")
                                double.TryParse(f[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out secs);
                        }
                        p.WaitForExit(10000);
                    }
                }
                catch (Exception ex) { LiteLog.Write("Couldn't read the length of " + Path.GetFileName(path) + ": " + ex.Message); }
                RunOnUi(delegate { done(secs); });
            }) { IsBackground = true };
            t.Start();
        }

        void StartLonger(string path, double secs, int times)
        {
            string dir = Settings.LibraryFolder;
            try { Directory.CreateDirectory(dir); } catch { }
            string baseName = DisplayName(path) + " (" + Math.Round(secs * times) + " s loop)";
            foreach (char c in Path.GetInvalidFileNameChars()) baseName = baseName.Replace(c, ' ');
            string dest = Path.Combine(dir, baseName + ".mp4");
            for (int i = 2; File.Exists(dest); i++) dest = Path.Combine(dir, baseName + " " + i + ".mp4");
            LiteLog.Write("Making a longer copy of " + Path.GetFileName(path) + " (" + times + " times) as " + dest);
            longerForm = new LongerCopyForm(this, path, dest, times);
            longerForm.FormClosed += delegate { longerForm = null; };
            longerForm.Show();
        }

        // Called by LongerCopyForm when the copy is finished.
        public void LongerDone(string original, string copy)
        {
            var v = VideoSettingsStore.Get(original);
            v.Longer = true;
            VideoSettingsStore.Set(original, v);
            // The copy keeps the original's settings, with its own name.
            var c = v.Copy();
            c.Longer = null;
            c.Optimise = null;
            c.Name = Path.GetFileNameWithoutExtension(copy);
            VideoSettingsStore.Set(copy, c);
            AddToLibrary(copy);
            if (library != null && !library.IsDisposed) library.RefreshTiles();
            long size = 0;
            try { size = new FileInfo(copy).Length; } catch { }
            LiteLog.Write("Longer copy ready: " + copy + " (" + (size / 1048576) + " MB).");
        }

        // "Use it now": every screen showing the original switches to the copy.
        public void UseLonger(string original, string copy)
        {
            bool any = false;
            foreach (var k in S.Video.Keys.ToList())
                if (string.Equals(S.Video[k], original, StringComparison.OrdinalIgnoreCase)) { S.Video[k] = copy; any = true; }
            if (!any) S.Video["*"] = copy;
            S.Save();
            Rebuild();
        }

        // ---------- optimised copies
        readonly Dictionary<string, Size> videoSizes = new Dictionary<string, Size>(StringComparer.OrdinalIgnoreCase);
        readonly HashSet<string> askedOptimise = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string optimising;
        int optimiseProgress;
        bool askingOptimise;

        // Once a video has played for a minute: if it's much bigger than the screens, offer a lighter copy.
        void CheckOptimise()
        {
            if (!Optimiser.Available || optimising != null || askingOptimise || players.Count == 0) return;
            foreach (var p in players.ToList())
            {
                if (p.PausedState != false || (DateTime.Now - p.StartedAt).TotalSeconds < 60) continue;
                string path = p.VideoPath;
                if (askedOptimise.Contains(path)) continue;
                var v = VideoSettingsStore.Get(path);
                Size src;
                bool known = videoSizes.TryGetValue(path, out src);
                if (v.Optimise == false) { askedOptimise.Add(path); continue; }
                if (v.Optimise == true)
                {
                    // Chosen before, but the copy is missing (e.g. the original was replaced): make a new one quietly.
                    askedOptimise.Add(path);
                    if (OptimisedCopies.ExistingFor(path) == null && known)
                    {
                        var t = OptimisedCopies.TargetFor(src);
                        if (t != null) StartOptimise(path, t.Value, false);
                    }
                    return;
                }
                if (!known) continue;
                var target = OptimisedCopies.TargetFor(src);
                if (target == null) { askedOptimise.Add(path); continue; }
                if (ForegroundIsFullscreen()) continue;   // ask later, not over a game
                askedOptimise.Add(path);
                AskOptimise(path, src, target.Value);
                return;
            }
        }

        void AskOptimise(string path, Size src, Size target)
        {
            askingOptimise = true;
            try
            {
                int screens = players.Count(p => string.Equals(p.VideoPath, path, StringComparison.OrdinalIgnoreCase));
                string label = src.Width >= 3800 ? "4K" : src.Width + "\u00D7" + src.Height;
                double factor = (double)src.Width * src.Height / ((double)target.Width * target.Height);
                string msg = "\u201C" + DisplayName(path) + "\u201D is a " + label + " video (" + src.Width + "\u00D7" + src.Height + "), but your screens are "
                    + target.Width + "\u00D7" + target.Height + ". LiteWall is decoding about " + Math.Round(factor) + " times more picture than they can show"
                    + (screens > 1 ? ", on each of your " + screens + " screens." : ".")
                    + "\n\nMake a lighter " + target.Width + "\u00D7" + target.Height + " copy for LiteWall to play? It looks the same on your screens, "
                    + "takes about a minute, and uses much less memory and disk. Your original file isn't changed.";
                var answer = AskOnTop(msg, "Optimise this video?", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (answer == DialogResult.Yes) StartOptimise(path, target, true);
                else
                {
                    var v = VideoSettingsStore.Get(path);
                    v.Optimise = false;
                    VideoSettingsStore.Set(path, v);
                    LiteLog.Write("Optimising " + Path.GetFileName(path) + " declined.");
                }
            }
            finally { askingOptimise = false; }
        }

        public void StartOptimise(string path, Size target, bool tell)
        {
            if (!Optimiser.Available || optimising != null) return;
            string dest = OptimisedCopies.PathFor(path);
            if (dest == null) return;
            optimising = path;
            optimiseProgress = 0;
            UpdateTrayText();
            LiteLog.Write("Optimising " + Path.GetFileName(path) + " to " + target.Width + "x" + target.Height + "...");
            var started = DateTime.Now;
            System.Threading.Tasks.Task task;
            try
            {
                task = Optimiser.Run(path, dest, target, delegate(int pct) { RunOnUi(delegate { optimiseProgress = pct; UpdateTrayText(); }); });
            }
            catch (Exception ex) { OptimiseDone(path, dest, target, ex, started, tell); return; }
            task.ContinueWith(delegate(System.Threading.Tasks.Task t) { RunOnUi(delegate { OptimiseDone(path, dest, target, t.Exception, started, tell); }); });
        }

        void OptimiseDone(string path, string dest, Size target, Exception error, DateTime started, bool tell)
        {
            optimising = null;
            UpdateTrayText();
            if (error != null)
            {
                var inner = error is AggregateException ? ((AggregateException)error).Flatten().InnerException ?? error : error;
                LiteLog.Write("Optimising " + Path.GetFileName(path) + " failed: " + inner.Message);
                try { if (File.Exists(dest + ".part")) File.Delete(dest + ".part"); } catch { }
                if (tell) Notify("Couldn't optimise " + DisplayName(path), inner.Message, null);
                return;
            }
            long before = 0, after = 0;
            try { before = new FileInfo(path).Length; after = new FileInfo(dest).Length; } catch { }
            LiteLog.Write("Optimised copy ready in " + Math.Round((DateTime.Now - started).TotalSeconds) + " s: "
                + (before / 1048576) + " MB -> " + (after / 1048576) + " MB (" + target.Width + "x" + target.Height + ").");
            var v = VideoSettingsStore.Get(path);
            v.Optimise = true;
            VideoSettingsStore.Set(path, v);
            Rebuild();
            if (tell) Notify(DisplayName(path) + " optimised", "LiteWall now plays a " + target.Width + "\u00D7" + target.Height + " copy. Your original file is unchanged.", null);
            var once = new System.Windows.Forms.Timer { Interval = 60 * 1000 };   // a reading a minute later shows the difference
            once.Tick += delegate { once.Stop(); once.Dispose(); LogResources(); };
            once.Start();
        }

        public bool IsOptimised(string path) { return VideoSettingsStore.Get(path).Optimise == true && OptimisedCopies.ExistingFor(path) != null; }

        public bool CanOptimise(string path)
        {
            Size s;
            return Optimiser.Available && optimising == null && videoSizes.TryGetValue(path, out s)
                && OptimisedCopies.TargetFor(s) != null && OptimisedCopies.ExistingFor(path) == null;
        }

        public void OptimiseNow(string path)
        {
            Size s;
            if (!videoSizes.TryGetValue(path, out s)) return;
            var t = OptimisedCopies.TargetFor(s);
            if (t != null) StartOptimise(path, t.Value, true);
        }

        public void UseOriginal(string path)
        {
            var v = VideoSettingsStore.Get(path);
            v.Optimise = false;
            VideoSettingsStore.Set(path, v);
            OptimisedCopies.Delete(path);
            askedOptimise.Add(path);
            Rebuild();
        }

        // One line in the log: memory and disk use, so we can see where resources go (and whether they grow).
        void LogResources()
        {
            try
            {
                var me = Process.GetCurrentProcess();
                me.Refresh();
                string disk = "";
                ulong read;
                if (Native.ReadBytes(out read))
                {
                    var now = DateTime.Now;
                    if (lastReadAt != DateTime.MinValue && read >= lastReadBytes)
                        disk = ", reading " + ((read - lastReadBytes) / 1048576.0 / Math.Max(1, (now - lastReadAt).TotalSeconds)).ToString("0.0") + " MB/s";
                    lastReadBytes = read;
                    lastReadAt = now;
                }
                bool anyPaused = players.Any(p => p.PausedState == true);
                LiteLog.Write("Resources: " + (me.PrivateMemorySize64 / 1048576) + " MB private, " + (me.WorkingSet64 / 1048576) + " MB in RAM" + disk
                    + ", " + players.Count + " video(s)" + (manualPause || anyPaused ? " (paused)" : "") + ", running " + Math.Round((DateTime.Now - me.StartTime).TotalMinutes) + " min"
                    + string.Concat(sharedVideos.Select(v => "; shared video: " + v.Stats())) + NativeMemory());
            }
            catch (Exception ex) { LiteLog.Write("Resource check failed: " + ex.Message); }
        }

        public void RefreshStills()
        {
            if (Stills == null) return;
            Stills.Update(native != null ? Wanted() : players.Select(p => Tuple.Create(p.Bounds, p.VideoPath)).ToList());
        }

        public void SetVideoSettings(string path, VideoSettings v)
        {
            VideoSettingsStore.Set(path, v);
            if (native != null) { ScheduleRebuild(300); return; }
            // Restart anything showing this video so speed/crop/sound take effect.
            if (players.Any(p => string.Equals(p.VideoPath, path, StringComparison.OrdinalIgnoreCase))) Rebuild();
        }

        public void ApplySound()
        {
            if (native != null) { S.Save(); ScheduleRebuild(400); return; }
            foreach (var p in players) { var o = PlaybackFor(p.VideoPath); p.SetSound(!o.Mute, o.Volume); }
            S.Save();
        }

        public void ApplyVolume()
        {
            if (native != null) { S.Save(); ScheduleRebuild(400); return; }
            foreach (var p in players) p.SetVolume(PlaybackFor(p.VideoPath).Volume);
            S.Save();
        }

        public void ApplyScale()
        {
            S.Save();
            if (native != null) { ScheduleRebuild(300); return; }
            // Switching to or from Stretch changes which player a screen needs.
            if (players.Any(p => p.IsShared != WantsShared(PlaybackFor(p.VideoPath)))) { Rebuild(); return; }
            foreach (var p in players) p.SetScale(PlaybackFor(p.VideoPath).Scale);
        }

        // The shared decoder always keeps the picture's shape, so Stretch uses one player per screen.
        bool WantsShared(PlaybackOptions o) { return S.SharedDecoder && !sharedFailed && o.Scale != "stretch"; }

        public void ApplyPauseRules() { S.Save(); if (native != null) ScheduleRebuild(300); else Watch(); }

        void OnDisplayChanged(object sender, EventArgs e) { widgetsDirty = true; ScheduleRebuild(1500); }

        public void WidgetsChanged() { S.Save(); Widgets.Rebuild(); }

        public void RunOnUi(Action a)
        {
            try { if (invoker.IsHandleCreated) invoker.BeginInvoke(a); } catch { }
        }

        // A Yes/No (or OK) box that appears in front of whatever you're doing.
        public DialogResult AskOnTop(string text, string title, MessageBoxButtons buttons, MessageBoxIcon icon)
        {
            using (var owner = new Form
            {
                TopMost = true, ShowInTaskbar = false, FormBorderStyle = FormBorderStyle.None,
                StartPosition = FormStartPosition.Manual, Location = new Point(-32000, -32000), Size = new Size(1, 1)
            })
            {
                owner.Show();
                owner.Activate();
                return MessageBox.Show(owner, text, title, buttons, icon);
            }
        }

        // Tray balloon. 'onClick' runs if the person clicks it.
        public void Notify(string title, string text, Action onClick)
        {
            balloonAction = onClick;
            try { tray.ShowBalloonTip(8000, title, text, ToolTipIcon.Info); } catch { }
        }

        // True when the app in front covers its whole monitor (a game, a fullscreen video...).
        public bool ForegroundIsFullscreen()
        {
            IntPtr fg = Native.GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;
            var cls = new StringBuilder(256);
            Native.GetClassName(fg, cls, cls.Capacity);
            string c = cls.ToString();
            if (c == "Progman" || c == "WorkerW" || c == "Shell_TrayWnd") return false;
            Native.RECT r;
            if (!Native.GetWindowRect(fg, out r)) return false;
            var b = Screen.FromHandle(fg).Bounds;
            return r.Left <= b.Left && r.Top <= b.Top && r.Right >= b.Right && r.Bottom >= b.Bottom;
        }
        public void ApplyGlass() { S.Save(); Widgets.ApplyLevel(); }

        void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            if (e.Reason == SessionSwitchReason.SessionLock || e.Reason == SessionSwitchReason.ConsoleDisconnect)
            {
                locked = true;
                if (Widgets != null) Widgets.RelockNotes();
            }
            if (e.Reason == SessionSwitchReason.SessionUnlock || e.Reason == SessionSwitchReason.ConsoleConnect) locked = false;
            Watch();
        }

        // ---------- startup with Windows
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        public static bool StartWithWindows
        {
            get { return Autostart.IsEnabled; }
            set
            {
                if (value) Autostart.Enable(Application.ExecutablePath); else Autostart.Disable();
                LiteLog.Write("Start with Windows: " + (value ? (Autostart.Method == "task" ? "on (sign-in task)" : "on (Run key)") : "off"));
            }
        }

        // ---------- tray UI
        void BuildMenu()
        {
            var m = tray.ContextMenuStrip;
            m.Items.Clear();

            var open = new ToolStripMenuItem("Open library...", null, delegate { ShowLibrary(); });
            open.Font = new Font(open.Font, FontStyle.Bold);
            m.Items.Add(open);

            var quick = new ToolStripMenuItem("Set on all monitors");
            if (S.Library.Count == 0) quick.DropDownItems.Add(new ToolStripMenuItem("(library is empty)") { Enabled = false });
            foreach (var v in S.Library)
            {
                string path = v;
                var it = new ToolStripMenuItem(DisplayName(v), null, delegate { SetVideo("*", path); });
                it.Checked = players.Any(p => string.Equals(p.VideoPath, path, StringComparison.OrdinalIgnoreCase));
                quick.DropDownItems.Add(it);
            }
            m.Items.Add(quick);
            m.Items.Add(new ToolStripSeparator());

            m.Items.Add(new ToolStripMenuItem(manualPause ? "Resume" : "Pause", null, delegate { TogglePause(); }));
            m.Items.Add(new ToolStripMenuItem("Sound", null, delegate { S.Sound = !S.Sound; ApplySound(); }) { Checked = S.Sound });
            m.Items.Add(new ToolStripMenuItem("Turn off wallpaper", null, delegate { SetVideo("*", null); }));
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(new ToolStripMenuItem("Show clock", null, delegate { S.ShowClock = !S.ShowClock; WidgetsChanged(); }) { Checked = S.ShowClock });
            m.Items.Add(new ToolStripMenuItem("New note", null, delegate { Widgets.CreateNote(); }));
            m.Items.Add(new ToolStripMenuItem("Show notes and checklist", null, delegate { S.ShowNotes = !S.ShowNotes; WidgetsChanged(); }) { Checked = S.ShowNotes });
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(new ToolStripMenuItem("Start with Windows", null, delegate { StartWithWindows = !StartWithWindows; }) { Checked = StartWithWindows });
            m.Items.Add(new ToolStripMenuItem("Reattach to desktop", null, delegate { attachRetries = 0; Rebuild(); }));
            if (NativePlayerInstalled)
            {
                m.Items.Add(new ToolStripMenuItem("Find the best way to show the video\u2026", null, delegate { StartOutputTest(); }));
                m.Items.Add(new ToolStripMenuItem("Make a longer looping copy of this wallpaper\u2026", null, delegate
                {
                    var w = Wanted();
                    if (w.Count > 0) OfferLonger(w[0].Item2, true);
                }));
            }
            m.Items.Add(new ToolStripMenuItem(Updates != null && Updates.HasPending ? "Install update now" : "Check for updates", null,
                delegate { if (Updates.HasPending) Updates.Install(); else Updates.Check(true); }));
            m.Items.Add(new ToolStripMenuItem("LiteWall " + Updater.VersionText) { Enabled = false });
            m.Items.Add(new ToolStripMenuItem("Exit", null, delegate { ExitApp(); }));
        }

        void UpdateTrayText()
        {
            string t;
            if (optimising != null) t = "LiteWall - optimising " + DisplayName(optimising) + " " + optimiseProgress + "%";
            else if (native != null) t = manualPause ? "LiteWall - paused" : "LiteWall - playing (C++ player)";
            else if (players.Count == 0) t = "LiteWall - no video set";
            else if (manualPause) t = "LiteWall - paused";
            else t = "LiteWall - playing on " + players.Count + " monitor" + (players.Count == 1 ? "" : "s");
            tray.Text = t.Length > 63 ? t.Substring(0, 63) : t;
        }

        public void ShowLibrary()
        {
            if (library == null || library.IsDisposed)
            {
                library = new LibraryForm(this);
                library.FormClosed += delegate { library = null; Native.TrimMemory(); };
                library.Show();
            }
            library.WindowState = FormWindowState.Normal;
            library.Activate();
        }

        // Writes notes and settings to disk right now.
        public void SaveEverything()
        {
            try { if (Widgets != null) Widgets.FlushAll(); } catch { }
            try { S.Save(); } catch { }
        }

        public void ExitApp() { ExitApp(false); }

        public void ExitApp(bool forUpdate)
        {
            watchTimer.Stop();
            rebuildTimer.Stop();
            if (resourceTimer != null) resourceTimer.Stop();
            SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
            SystemEvents.SessionSwitch -= OnSessionSwitch;
            if (Updates != null) Updates.Stop();
            if (library != null && !library.IsDisposed) library.Close();
            if (Widgets != null) Widgets.Dispose();
            StopAll();
            StopNative();
            Mf.Shutdown();
            if (!forUpdate && Stills != null) Stills.RestoreAll();
            Desktop.RefreshWallpaper();
            tray.Visible = false;
            tray.Dispose();
            shell.DestroyHandle();
            ExitThread();
        }

        static Icon MakeIcon()
        {
            using (var bmp = new Bitmap(32, 32))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    using (var path = RoundedRect(new Rectangle(1, 4, 30, 24), 6))
                    using (var bg = new LinearGradientBrush(new Rectangle(0, 0, 32, 32), Color.FromArgb(40, 44, 70), Color.FromArgb(18, 20, 32), 90f))
                        g.FillPath(bg, path);
                    using (var fg = new SolidBrush(Color.FromArgb(90, 220, 200)))
                        g.FillPolygon(fg, new[] { new Point(12, 10), new Point(23, 16), new Point(12, 22) });
                }
                IntPtr hIcon = bmp.GetHicon();
                return Icon.FromHandle(hIcon);
            }
        }

        public static GraphicsPath RoundedRect(Rectangle r, int radius)
        {
            var p = new GraphicsPath();
            int d = radius * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    // ------------------------------------------------------------------ dark theme pieces for the library
    static class Dark
    {
        public static readonly Color Bg = Color.FromArgb(22, 25, 34);         // window
        public static readonly Color Panel = Color.FromArgb(29, 33, 44);      // menus, bars
        public static readonly Color Button = Color.FromArgb(38, 43, 56);
        public static readonly Color Hover = Color.FromArgb(52, 58, 75);
        public static readonly Color Pressed = Color.FromArgb(64, 72, 92);
        public static readonly Color Tile = Color.FromArgb(32, 36, 48);
        public static readonly Color Border = Color.FromArgb(56, 62, 80);
        public static readonly Color Ink = Color.FromArgb(226, 230, 240);
        public static readonly Color Dim = Color.FromArgb(140, 147, 168);
        public static readonly Color Accent = Color.FromArgb(80, 200, 255);

        public static GraphicsPath Rounded(Rectangle r, int radius)
        {
            var p = new GraphicsPath();
            int d = Math.Max(1, Math.Min(radius * 2, Math.Min(r.Width, r.Height)));
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        // Dark title bar + dark scrollbars where Windows supports them.
        public static void StyleWindow(Form f)
        {
            f.BackColor = Bg;
            f.ForeColor = Ink;
            f.HandleCreated += delegate { Native.StyleDarkTitle(f.Handle); };
        }

        public static void DarkScrollbars(Control c)
        {
            c.HandleCreated += delegate { Native.UseDarkScrollbars(c.Handle); };
        }

        public static ContextMenuStrip Menu()
        {
            var m = new ContextMenuStrip { Renderer = new DarkRenderer(), ShowImageMargin = false, BackColor = Panel, ForeColor = Ink };
            m.Font = new Font("Segoe UI", 9.5f);
            return m;
        }

        public static ToolStripMenuItem Item(string text, EventHandler click)
        {
            return new ToolStripMenuItem(text, null, click) { ForeColor = Ink };
        }

        class DarkColors : ProfessionalColorTable
        {
            public override Color MenuItemSelected { get { return Hover; } }
            public override Color MenuItemSelectedGradientBegin { get { return Hover; } }
            public override Color MenuItemSelectedGradientEnd { get { return Hover; } }
            public override Color MenuItemPressedGradientBegin { get { return Pressed; } }
            public override Color MenuItemPressedGradientEnd { get { return Pressed; } }
            public override Color MenuItemBorder { get { return Hover; } }
            public override Color MenuBorder { get { return Border; } }
            public override Color ToolStripDropDownBackground { get { return Panel; } }
            public override Color ImageMarginGradientBegin { get { return Panel; } }
            public override Color ImageMarginGradientMiddle { get { return Panel; } }
            public override Color ImageMarginGradientEnd { get { return Panel; } }
            public override Color SeparatorDark { get { return Border; } }
            public override Color SeparatorLight { get { return Panel; } }
            public override Color CheckBackground { get { return Pressed; } }
            public override Color CheckSelectedBackground { get { return Pressed; } }
            public override Color CheckPressedBackground { get { return Pressed; } }
        }

        public class DarkRenderer : ToolStripProfessionalRenderer
        {
            public DarkRenderer() : base(new DarkColors()) { RoundedEdges = false; }
            protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
            {
                e.TextColor = e.Item.Enabled ? Ink : Dim;
                base.OnRenderItemText(e);
            }
            protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
            {
                e.ArrowColor = Ink;
                base.OnRenderArrow(e);
            }
            protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
            {
                var r = e.ImageRectangle;
                using (var b = new SolidBrush(Accent))
                    e.Graphics.FillEllipse(b, r.X + r.Width / 2 - 3, r.Y + r.Height / 2 - 3, 7, 7);
            }
        }
    }

    // Flat rounded button that matches the dark library. Dropdown = shows a small arrow.
    class DarkButton : Control
    {
        bool hover, down;
        public bool Dropdown;
        public bool Toggled;

        public DarkButton(string text, bool dropdown = false)
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            Dropdown = dropdown;
            Text = text;
            Font = new Font("Segoe UI", 9.75f);
            ForeColor = Dark.Ink;
            Cursor = Cursors.Hand;
            Height = 32;
            Margin = new Padding(4, 0, 4, 0);
            FitWidth();
        }

        string Shown { get { return Text + (Dropdown ? "  \u25BE" : ""); } }

        public void FitWidth()
        {
            Width = TextRenderer.MeasureText(Shown, Font).Width + 26;
        }

        protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); FitWidth(); Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Parent != null ? Parent.BackColor : Dark.Bg);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new Rectangle(0, 0, Width - 1, Height - 1);
            Color fill = down ? Dark.Pressed : hover ? Dark.Hover : Toggled ? Dark.Pressed : Dark.Button;
            using (var path = Dark.Rounded(r, 6))
            using (var b = new SolidBrush(fill))
                g.FillPath(b, path);
            TextRenderer.DrawText(g, Shown, Font, r, Enabled ? ForeColor : Dark.Dim,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { down = true; Invalidate(); } base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { down = false; Invalidate(); base.OnMouseUp(e); }

        // Opens a dark menu under the button.
        public void ShowMenu(ContextMenuStrip m) { m.Show(this, new Point(0, Height + 2)); }
    }

    // Search field styled like the buttons.
    class DarkSearch : Panel
    {
        public readonly TextBox Box;
        public DarkSearch(string cue, int width)
        {
            Size = new Size(width, 32);
            Margin = new Padding(4, 0, 4, 0);
            Padding = new Padding(10, 8, 8, 4);
            BackColor = Dark.Button;
            Box = new TextBox { BorderStyle = BorderStyle.None, Dock = DockStyle.Fill, BackColor = Dark.Button, ForeColor = Dark.Ink, Font = new Font("Segoe UI", 9.75f) };
            Box.HandleCreated += delegate { Native.SendMessage(Box.Handle, Native.EM_SETCUEBANNER, new IntPtr(1), cue); };
            Controls.Add(Box);
            Resize += delegate { Region = new Region(Dark.Rounded(new Rectangle(0, 0, Width, Height), 6)); };
        }
    }

    // A row of controls kept centred in a full-width bar.
    class CenterBar : Panel
    {
        public readonly FlowLayoutPanel Row;
        public CenterBar(int height)
        {
            Height = height;
            BackColor = Dark.Bg;
            Row = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, BackColor = Dark.Bg, Margin = new Padding(0), Padding = new Padding(0) };
            Controls.Add(Row);
            Resize += delegate { Center(); };
            Row.SizeChanged += delegate { Center(); };
        }
        void Center()
        {
            Row.Left = Math.Max(6, (ClientSize.Width - Row.Width) / 2);
            Row.Top = Math.Max(0, (ClientSize.Height - Row.Height) / 2);
        }
    }

    // ------------------------------------------------------------------ video preview images
    // Windows already makes preview pictures of videos for Explorer; LiteWall asks for those.
    static class ShellThumbs
    {
        [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItemImageFactory { [PreserveSig] int GetImage(SIZE size, int flags, out IntPtr phbm); }

        [StructLayout(LayoutKind.Sequential)]
        struct SIZE { public int cx, cy; }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
        static extern void SHCreateItemFromParsingName(string path, IntPtr pbc, [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
            [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory item);

        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr h);

        const int SIIGBF_BIGGERSIZEOK = 0x1, SIIGBF_THUMBNAILONLY = 0x8;

        // Returns a picture from the video, or null if Windows can't make one (e.g. a codec is missing).
        public static Bitmap Get(string path, int width, int height)
        {
            IShellItemImageFactory f = null;
            try
            {
                SHCreateItemFromParsingName(path, IntPtr.Zero, typeof(IShellItemImageFactory).GUID, out f);
                IntPtr hbm;
                int hr = f.GetImage(new SIZE { cx = width, cy = height }, SIIGBF_THUMBNAILONLY | SIIGBF_BIGGERSIZEOK, out hbm);
                if (hr < 0 || hbm == IntPtr.Zero) return null;
                try { using (var img = Image.FromHbitmap(hbm)) return new Bitmap(img); }
                finally { DeleteObject(hbm); }
            }
            catch { return null; }
            finally { if (f != null) { try { Marshal.ReleaseComObject(f); } catch { } } }
        }
    }

    // Fetches previews one by one on a background thread, only for tiles that are on screen.
    class ThumbnailLoader : IDisposable
    {
        readonly Queue<TileGrid.Tile> queue = new Queue<TileGrid.Tile>();
        readonly object gate = new object();
        readonly AutoResetEvent signal = new AutoResetEvent(false);
        readonly Control ui;
        volatile bool stop;
        public event Action<TileGrid.Tile> Loaded;

        public ThumbnailLoader(Control ui)
        {
            this.ui = ui;
            var t = new Thread(Run) { IsBackground = true, Name = "LiteWall previews" };
            t.SetApartmentState(ApartmentState.STA);   // the Windows shell needs this
            t.Start();
        }

        public void Request(TileGrid.Tile tile) { lock (gate) queue.Enqueue(tile); signal.Set(); }

        void Run()
        {
            while (!stop)
            {
                TileGrid.Tile t = null;
                lock (gate) if (queue.Count > 0) t = queue.Dequeue();
                if (t == null) { signal.WaitOne(500); continue; }
                Bitmap b = File.Exists(t.Path) ? ShellThumbs.Get(t.Path, 480, 270) : null;
                if (stop) { if (b != null) b.Dispose(); break; }
                try
                {
                    ui.BeginInvoke((Action)delegate
                    {
                        if (ui.IsDisposed || stop) { if (b != null) b.Dispose(); return; }
                        t.Thumb = b;
                        t.Failed = b == null;
                        if (Loaded != null) Loaded(t);
                    });
                }
                catch { if (b != null) b.Dispose(); }
            }
        }

        public void Dispose() { stop = true; signal.Set(); }
    }

    // The scrolling gallery of video tiles.
    class TileGrid : ScrollableControl
    {
        public class Tile
        {
            public string Path, Name;
            public Bitmap Thumb;
            public bool Requested, Failed, Playing, Missing, Custom;
        }

        public readonly List<Tile> Tiles = new List<Tile>();
        public string EmptyText = "Drag your videos in here, or click Import.";
        public event Action<Tile> TileClicked;
        public event Action<Tile, Point> TileRightClicked;
        public event Action<Tile> ThumbNeeded;

        int hover = -1, cols = 3, tileW = 240, tileH = 135, gap = 14, pad = 14;
        float k = 1f;
        Font nameFont, badgeFont, glyphFont;

        public TileGrid()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            AutoScroll = true;
            BackColor = Dark.Bg;
            nameFont = new Font("Segoe UI", 9.5f);
            badgeFont = new Font("Segoe UI", 8.25f, FontStyle.Bold);
            glyphFont = new Font(Fonts.Family("Segoe MDL2 Assets", "Segoe Fluent Icons", "Segoe UI Symbol"), 22f);
            Dark.DarkScrollbars(this);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try { using (var g = CreateGraphics()) k = g.DpiX / 96f; } catch { }
            gap = (int)(14 * k); pad = (int)(14 * k);
            Relayout();
        }

        public void SetTiles(IEnumerable<Tile> tiles)
        {
            Tiles.Clear();
            Tiles.AddRange(tiles);
            hover = -1;
            Relayout();
            Invalidate();
        }

        void Relayout()
        {
            // Always leave room for the scrollbar, so tiles don't jump in size or touch it when it appears.
            int w = Math.Max(1, ClientSize.Width - pad * 2 - (VerticalScroll.Visible ? 0 : SystemInformation.VerticalScrollBarWidth));
            int minTile = (int)(220 * k);
            cols = Math.Max(1, Math.Min(6, (w + gap) / (minTile + gap)));
            tileW = Math.Max(40, (w - gap * (cols - 1)) / cols);
            tileH = tileW * 9 / 16;
            int rows = (Tiles.Count + cols - 1) / cols;
            AutoScrollMinSize = new Size(0, rows == 0 ? 0 : pad * 2 + rows * tileH + (rows - 1) * gap);
        }

        Rectangle TileRect(int i)
        {
            int r = i / cols, c = i % cols;
            return new Rectangle(pad + c * (tileW + gap), pad + r * (tileH + gap) + AutoScrollPosition.Y, tileW, tileH);
        }

        int HitTest(Point p)
        {
            for (int i = 0; i < Tiles.Count; i++) if (TileRect(i).Contains(p)) return i;
            return -1;
        }

        protected override void OnResize(EventArgs e) { base.OnResize(e); Relayout(); Invalidate(); }
        protected override void OnScroll(ScrollEventArgs se) { base.OnScroll(se); Invalidate(); }
        protected override void OnMouseWheel(MouseEventArgs e) { base.OnMouseWheel(e); Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            if (Tiles.Count == 0)
            {
                TextRenderer.DrawText(g, EmptyText, nameFont, ClientRectangle, Dark.Dim,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak);
                return;
            }

            int radius = (int)(8 * k);
            for (int i = 0; i < Tiles.Count; i++)
            {
                var r = TileRect(i);
                if (!r.IntersectsWith(e.ClipRectangle)) continue;
                var t = Tiles[i];
                if (!t.Requested && !t.Missing) { t.Requested = true; if (ThumbNeeded != null) ThumbNeeded(t); }

                using (var path = Dark.Rounded(r, radius))
                {
                    var state = g.Save();
                    g.SetClip(path);
                    using (var b = new SolidBrush(Dark.Tile)) g.FillRectangle(b, r);
                    if (t.Thumb != null) DrawCover(g, t.Thumb, r);
                    else
                    {
                        // No picture (yet): a film glyph and the name.
                        var top = new Rectangle(r.X, r.Y, r.Width, r.Height * 3 / 5);
                        TextRenderer.DrawText(g, t.Missing ? "\uE783" : "\uE714", glyphFont, top, Dark.Dim,
                            TextFormatFlags.HorizontalCenter | TextFormatFlags.Bottom);
                        var bottom = new Rectangle(r.X + 8, r.Y + r.Height * 3 / 5 + 4, r.Width - 16, r.Height * 2 / 5 - 8);
                        TextRenderer.DrawText(g, t.Missing ? "File missing - right-click to remove" : t.Name, nameFont, bottom, Dark.Dim,
                            TextFormatFlags.HorizontalCenter | TextFormatFlags.Top | TextFormatFlags.EndEllipsis | TextFormatFlags.WordBreak);
                    }
                    if (i == hover && t.Thumb != null)
                    {
                        // Name strip along the bottom while hovering.
                        int h = nameFont.Height + (int)(12 * k);
                        var strip = new Rectangle(r.X, r.Bottom - h, r.Width, h);
                        using (var b = new SolidBrush(Color.FromArgb(190, 12, 14, 20))) g.FillRectangle(b, strip);
                        TextRenderer.DrawText(g, t.Name, nameFont, Rectangle.Inflate(strip, -(int)(10 * k), 0), Dark.Ink,
                            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
                    }
                    g.Restore(state);

                    if (t.Playing)
                        using (var pen = new Pen(Dark.Accent, 2.5f * k)) g.DrawPath(pen, path);
                    else if (i == hover)
                        using (var pen = new Pen(Color.FromArgb(150, 255, 255, 255), 1.5f * k)) g.DrawPath(pen, path);
                }

                if (t.Playing) Badge(g, r, "Playing", Dark.Accent, Color.FromArgb(10, 30, 45), true);
                if (t.Custom) Badge(g, r, "\u2699", Color.FromArgb(200, 22, 25, 34), Dark.Ink, false);
            }
        }

        // Small pill in the top-left (left = true) or top-right corner of a tile.
        void Badge(Graphics g, Rectangle r, string text, Color back, Color fore, bool left)
        {
            var size = TextRenderer.MeasureText(text, badgeFont);
            int w = size.Width + (int)(8 * k), h = size.Height + (int)(4 * k), m = (int)(8 * k);
            var b = new Rectangle(left ? r.X + m : r.Right - m - w, r.Y + m, w, h);
            using (var path = Dark.Rounded(b, h / 2))
            using (var br = new SolidBrush(back))
                g.FillPath(br, path);
            TextRenderer.DrawText(g, text, badgeFont, b, fore, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }

        static void DrawCover(Graphics g, Image img, Rectangle r)
        {
            float s = Math.Max((float)r.Width / img.Width, (float)r.Height / img.Height);
            int w = (int)Math.Ceiling(img.Width * s), h = (int)Math.Ceiling(img.Height * s);
            g.DrawImage(img, new Rectangle(r.X + (r.Width - w) / 2, r.Y + (r.Height - h) / 2, w, h));
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int h = HitTest(e.Location);
            Cursor = h >= 0 ? Cursors.Hand : Cursors.Default;
            if (h != hover) { hover = h; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); if (hover != -1) { hover = -1; Invalidate(); } }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            int i = HitTest(e.Location);
            if (i < 0) return;
            if (e.Button == MouseButtons.Left && TileClicked != null) TileClicked(Tiles[i]);
            else if (e.Button == MouseButtons.Right && TileRightClicked != null) TileRightClicked(Tiles[i], e.Location);
        }

    }

    // ------------------------------------------------------------------ per-video settings
    class VideoSettings
    {
        public string Name;              // shown in the library instead of the file name (null = file name)
        public string Scale;             // fill | fit | stretch, or null = use the default
        public string Anchor = "center"; // which part stays in view when Fill crops: center | top | bottom | left | right
        public double Speed = 1.0;       // 0.25 - 2.0
        public bool? Sound;              // null = use the default
        public bool? Optimise;           // play a lighter copy sized to the screens (null = not asked yet)
        public bool? Longer;             // short clip: made a longer looping copy (true), said no (false), not asked (null)
        public int Volume = 40;          // used when Sound is on

        public bool IsDefault
        {
            get { return string.IsNullOrEmpty(Name) && Scale == null && Anchor == "center" && Math.Abs(Speed - 1.0) < 0.001 && Sound == null && Optimise == null && Longer == null; }
        }

        public VideoSettings Copy() { return (VideoSettings)MemberwiseClone(); }
    }

    // Stored in %APPDATA%\LiteWall\videos.tsv, one line per video (tabs can't appear in Windows paths).
    static class VideoSettingsStore
    {
        static Dictionary<string, VideoSettings> map;
        static string FilePath { get { return Path.Combine(Settings.Dir, "videos.tsv"); } }

        static void EnsureLoaded()
        {
            if (map != null) return;
            map = new Dictionary<string, VideoSettings>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (!File.Exists(FilePath)) return;
                foreach (var line in File.ReadAllLines(FilePath, Encoding.UTF8))
                {
                    var f = line.Split('\t');
                    if (f.Length < 7 || f[0].Length == 0) continue;
                    var v = new VideoSettings
                    {
                        Name = f[1].Length > 0 ? f[1] : null,
                        Scale = f[2].Length > 0 ? f[2] : null,
                        Anchor = f[3].Length > 0 ? f[3] : "center",
                        Sound = f[5] == "1" ? true : f[5] == "0" ? (bool?)false : null
                    };
                    double sp; int vol;
                    if (double.TryParse(f[4], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out sp))
                        v.Speed = Math.Max(0.25, Math.Min(2.0, sp));
                    if (int.TryParse(f[6], out vol)) v.Volume = Math.Max(0, Math.Min(100, vol));
                    if (f.Length >= 8) v.Optimise = f[7] == "1" ? true : f[7] == "0" ? (bool?)false : null;
                    if (f.Length >= 9) v.Longer = f[8] == "1" ? true : f[8] == "0" ? (bool?)false : null;
                    map[f[0]] = v;
                }
            }
            catch { }
        }

        public static VideoSettings Get(string path)
        {
            EnsureLoaded();
            VideoSettings v;
            return path != null && map.TryGetValue(path, out v) ? v.Copy() : new VideoSettings();
        }

        public static bool HasCustom(string path) { EnsureLoaded(); return path != null && map.ContainsKey(path); }

        public static void Set(string path, VideoSettings v)
        {
            EnsureLoaded();
            if (v == null || v.IsDefault) map.Remove(path); else map[path] = v.Copy();
            Save();
        }

        public static void Remove(string path) { EnsureLoaded(); if (map.Remove(path)) Save(); }

        static void Save()
        {
            try
            {
                Directory.CreateDirectory(Settings.Dir);
                var lines = map.Select(kv => string.Join("\t", new[]
                {
                    kv.Key,
                    (kv.Value.Name ?? "").Replace("\t", " ").Replace("\r", " ").Replace("\n", " "),
                    kv.Value.Scale ?? "",
                    kv.Value.Anchor ?? "center",
                    kv.Value.Speed.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture),
                    kv.Value.Sound == null ? "" : kv.Value.Sound.Value ? "1" : "0",
                    kv.Value.Volume.ToString(),
                    kv.Value.Optimise == null ? "" : kv.Value.Optimise.Value ? "1" : "0",
                    kv.Value.Longer == null ? "" : kv.Value.Longer.Value ? "1" : "0"
                })).ToArray();
                File.WriteAllLines(FilePath, lines, Encoding.UTF8);
            }
            catch { }
        }
    }

    // What one player should do with one video (the global settings plus that video's own).
    class PlaybackOptions
    {
        public string Scale = "fill", Anchor = "center";
        public bool Mute = true;
        public int Volume = 40;
        public float Rate = 1f;
        public string File;               // what to open: the video, or its optimised copy
        public Action<Size> ReportSize;   // told the original video's size once it opens
    }

    // ------------------------------------------------------------------ "Edit settings" for one video (right-click a tile)
    class VideoSettingsForm : Form
    {
        readonly TextBox name;
        readonly ComboBox fit, anchor, sound;
        readonly TrackBar speed, volume;
        readonly Label speedText, volumeText;
        readonly Settings global;
        public VideoSettings Result;

        static readonly string[] FitKeys = { null, "fill", "fit", "stretch" };
        static readonly string[] AnchorKeys = { "center", "top", "bottom", "left", "right" };

        public VideoSettingsForm(string path, VideoSettings current, Settings global)
        {
            this.global = global;
            Text = "Video settings";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false; ShowIcon = false;
            StartPosition = FormStartPosition.CenterParent;
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96f, 96f);
            Font = new Font("Segoe UI", 9.75f);
            Dark.StyleWindow(this);
            ClientSize = new Size(460, 392);
            Padding = new Padding(18, 14, 18, 14);

            var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, BackColor = Dark.Bg };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 120));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

            var file = new Label { Text = Path.GetFileName(path), AutoSize = true, ForeColor = Dark.Dim, MaximumSize = new Size(400, 0), Margin = new Padding(3, 0, 3, 12) };
            grid.RowCount = 1;
            grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            grid.Controls.Add(file, 0, 0);
            grid.SetColumnSpan(file, 2);

            name = new TextBox { Text = current.Name ?? "", Dock = DockStyle.Fill, BorderStyle = BorderStyle.FixedSingle, BackColor = Dark.Button, ForeColor = Dark.Ink };
            name.HandleCreated += delegate { Native.SendMessage(name.Handle, Native.EM_SETCUEBANNER, new IntPtr(1), Path.GetFileNameWithoutExtension(path)); };
            Row(grid, "Name", name);

            fit = Combo(new[] { "Use default (" + ScaleLabel(global.Scale) + ")", "Fill screen (crop edges)", "Fit (black bars)", "Stretch" });
            fit.SelectedIndex = Math.Max(0, Array.IndexOf(FitKeys, current.Scale));
            Row(grid, "Fit", fit);

            anchor = Combo(new[] { "Centre", "Top", "Bottom", "Left", "Right" });
            anchor.SelectedIndex = Math.Max(0, Array.IndexOf(AnchorKeys, current.Anchor ?? "center"));
            Row(grid, "Crop focus", anchor);
            fit.SelectedIndexChanged += delegate { UpdateEnabled(); };

            var speedRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BackColor = Dark.Bg, Margin = new Padding(0) };
            speed = new TrackBar { Minimum = 5, Maximum = 40, TickFrequency = 5, SmallChange = 1, LargeChange = 5, Width = 220, BackColor = Dark.Bg };
            speed.Value = Math.Max(5, Math.Min(40, (int)Math.Round(current.Speed * 20)));   // steps of 0.05x
            speedText = new Label { AutoSize = true, ForeColor = Dark.Ink, Margin = new Padding(6, 8, 3, 0) };
            speed.ValueChanged += delegate { speedText.Text = (speed.Value / 20.0).ToString("0.00") + "\u00D7"; };
            speedText.Text = (speed.Value / 20.0).ToString("0.00") + "\u00D7";
            speedRow.Controls.Add(speed);
            speedRow.Controls.Add(speedText);
            Row(grid, "Speed", speedRow);

            sound = Combo(new[] { "Use default (" + (global.Sound ? "on" : "off") + ")", "On", "Off" });
            sound.SelectedIndex = current.Sound == null ? 0 : current.Sound.Value ? 1 : 2;
            Row(grid, "Sound", sound);
            sound.SelectedIndexChanged += delegate { UpdateEnabled(); };

            var volRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BackColor = Dark.Bg, Margin = new Padding(0) };
            volume = new TrackBar { Minimum = 0, Maximum = 100, TickFrequency = 10, Width = 220, Value = current.Volume, BackColor = Dark.Bg };
            volumeText = new Label { AutoSize = true, ForeColor = Dark.Ink, Margin = new Padding(6, 8, 3, 0), Text = current.Volume + "%" };
            volume.ValueChanged += delegate { volumeText.Text = volume.Value + "%"; };
            volRow.Controls.Add(volume);
            volRow.Controls.Add(volumeText);
            Row(grid, "Volume", volRow);

            var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 40, FlowDirection = FlowDirection.RightToLeft, BackColor = Dark.Bg };
            var save = new DarkButton("Save");
            var cancel = new DarkButton("Cancel");
            var reset = new DarkButton("Reset to defaults");
            save.Click += delegate { Save(); };
            cancel.Click += delegate { DialogResult = DialogResult.Cancel; Close(); };
            reset.Click += delegate
            {
                name.Text = ""; fit.SelectedIndex = 0; anchor.SelectedIndex = 0; speed.Value = 20; sound.SelectedIndex = 0; volume.Value = global.Volume;
            };
            buttons.Controls.Add(save);
            buttons.Controls.Add(cancel);
            buttons.Controls.Add(reset);

            Controls.Add(grid);
            Controls.Add(buttons);
            CancelButton = null;
            KeyPreview = true;
            KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Escape) { DialogResult = DialogResult.Cancel; Close(); }
                else if (e.KeyCode == Keys.Enter && !(ActiveControl is TrackBar)) { e.SuppressKeyPress = true; Save(); }
            };
            UpdateEnabled();
        }

        static string ScaleLabel(string s) { return s == "fit" ? "Fit" : s == "stretch" ? "Stretch" : "Fill"; }

        static ComboBox Combo(string[] items)
        {
            var c = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat, BackColor = Dark.Button, ForeColor = Dark.Ink, Dock = DockStyle.Fill };
            c.Items.AddRange(items);
            return c;
        }

        static void Row(TableLayoutPanel grid, string label, Control control)
        {
            int row = grid.RowCount++;
            grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            grid.Controls.Add(new Label { Text = label, AutoSize = true, ForeColor = Dark.Dim, Margin = new Padding(3, 9, 3, 3) }, 0, row);
            control.Margin = new Padding(3, 4, 3, 4);
            grid.Controls.Add(control, 1, row);
        }

        void UpdateEnabled()
        {
            string effectiveFit = FitKeys[fit.SelectedIndex] ?? global.Scale;
            anchor.Enabled = effectiveFit == "fill" || effectiveFit == null;
            bool soundOn = sound.SelectedIndex == 1 || (sound.SelectedIndex == 0 && global.Sound);
            volume.Enabled = sound.SelectedIndex == 1;
            volumeText.ForeColor = volume.Enabled ? Dark.Ink : Dark.Dim;
            if (sound.SelectedIndex == 0) volumeText.Text = soundOn ? "default" : "off";
            else if (sound.SelectedIndex == 2) volumeText.Text = "off";
            else volumeText.Text = volume.Value + "%";
        }

        void Save()
        {
            Result = new VideoSettings
            {
                Name = name.Text.Trim().Length > 0 ? name.Text.Trim() : null,
                Scale = FitKeys[fit.SelectedIndex],
                Anchor = AnchorKeys[anchor.SelectedIndex],
                Speed = speed.Value / 20.0,
                Sound = sound.SelectedIndex == 0 ? (bool?)null : sound.SelectedIndex == 1,
                Volume = volume.Value
            };
            DialogResult = DialogResult.OK;
            Close();
        }
    }

    // ------------------------------------------------------------------ Options window (everything that isn't per video)
    // ------------------------------------------------------------------ progress window for a longer looping copy
    class LongerCopyForm : Form
    {
        readonly TrayApp app;
        readonly string source, dest;
        readonly Label title, status;
        readonly Panel bar;
        readonly DarkButton primary, secondary;
        Process proc;
        int percent;
        bool finished, failed;

        public LongerCopyForm(TrayApp app, string source, string dest, int times)
        {
            this.app = app; this.source = source; this.dest = dest;
            Text = "LiteWall - longer looping copy";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = true; ShowIcon = false;
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96f, 96f);
            Font = new Font("Segoe UI", 9.75f);
            Dark.StyleWindow(this);
            BackColor = Dark.Bg;
            ClientSize = new Size(440, 168);

            title = new Label { Text = "Making a longer copy of \u201C" + app.DisplayName(source) + "\u201D (" + times + " times in a row)", ForeColor = Dark.Ink,
                Location = new Point(20, 18), Size = new Size(400, 40), Font = new Font("Segoe UI Semibold", 10f) };
            bar = new Panel { Location = new Point(20, 66), Size = new Size(400, 14), BackColor = Dark.Button };
            bar.Paint += delegate(object s, PaintEventArgs e)
            {
                int w = (int)Math.Round(bar.Width * Math.Max(0, Math.Min(100, percent)) / 100.0);
                using (var b = new SolidBrush(failed ? Color.FromArgb(220, 90, 90) : Dark.Accent)) e.Graphics.FillRectangle(b, 0, 0, w, bar.Height);
            };
            status = new Label { Text = "Starting\u2026", ForeColor = Dark.Dim, Location = new Point(20, 88), Size = new Size(400, 22) };
            primary = new DarkButton("Cancel") { Location = new Point(320, 120), Size = new Size(100, 30) };
            secondary = new DarkButton("Close") { Location = new Point(210, 120), Size = new Size(100, 30), Visible = false };
            primary.Click += delegate { OnPrimary(); };
            secondary.Click += delegate { Close(); };
            Controls.AddRange(new Control[] { title, bar, status, primary, secondary });

            Start(times);
        }

        void Start(int times)
        {
            try
            {
                var psi = new ProcessStartInfo(TrayApp.NativePath, "--repeat \"" + source + "\" \"" + dest + "\" " + times)
                    { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
                proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
                string error = null;
                proc.OutputDataReceived += delegate(object s, DataReceivedEventArgs e)
                {
                    if (e.Data == null) return;
                    string line = e.Data.Trim();
                    if (line.StartsWith("progress "))
                    {
                        int pct;
                        if (int.TryParse(line.Substring(9), out pct)) Ui(delegate { percent = pct; status.Text = pct + "%"; bar.Invalidate(); });
                    }
                    else if (line.StartsWith("error ")) error = line.Substring(6);
                };
                proc.Exited += delegate
                {
                    int code = -1;
                    try { proc.WaitForExit(); code = proc.ExitCode; } catch { }
                    Ui(delegate { Done(code == 0 && File.Exists(dest), error); });
                };
                proc.Start();
                proc.BeginOutputReadLine();
            }
            catch (Exception ex) { Done(false, ex.Message); }
        }

        void Ui(Action a) { try { if (IsHandleCreated && !IsDisposed) BeginInvoke(a); } catch { } }

        void Done(bool ok, string error)
        {
            if (finished) return;
            finished = true;
            if (ok)
            {
                percent = 100;
                app.LongerDone(source, dest);
                status.Text = "Done. \u201C" + Path.GetFileNameWithoutExtension(dest) + "\u201D is in your library.";
                status.ForeColor = Dark.Ink;
                primary.Text = "Use it now";
                secondary.Visible = true;
            }
            else
            {
                failed = true;
                LiteLog.Write("Longer copy failed: " + (error ?? "unknown error"));
                status.Text = "Couldn't make the copy: " + (error ?? "unknown error");
                status.ForeColor = Color.FromArgb(240, 150, 150);
                primary.Text = "Close";
            }
            bar.Invalidate();
        }

        void OnPrimary()
        {
            if (!finished) { Close(); return; }   // Cancel
            if (!failed) app.UseLonger(source, dest);
            Close();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!finished && proc != null)
            {
                // Cancelled: stop and tidy up the half-made file.
                try { if (!proc.HasExited) proc.Kill(); proc.WaitForExit(3000); } catch { }
                try { File.Delete(dest + ".part.mp4"); } catch { }
                LiteLog.Write("Longer copy cancelled.");
            }
            base.OnFormClosing(e);
        }
    }

    class OptionsForm : Form
    {
        readonly TrayApp app;
        readonly FlowLayoutPanel stack;

        public OptionsForm(TrayApp app)
        {
            this.app = app;
            Text = "LiteWall options";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false; ShowIcon = false;
            StartPosition = FormStartPosition.CenterParent;
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96f, 96f);
            Font = new Font("Segoe UI", 9.75f);
            Dark.StyleWindow(this);
            ClientSize = new Size(420, 600);

            stack = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true,
                Padding = new Padding(18, 10, 18, 18), BackColor = Dark.Bg
            };
            Dark.DarkScrollbars(stack);
            Controls.Add(stack);

            Header("Wallpaper");
            Pick("Default fit", new[] { "Fill screen (crop edges)", "Fit (black bars)", "Stretch" },
                app.S.Scale == "fit" ? 1 : app.S.Scale == "stretch" ? 2 : 0,
                i => { app.S.Scale = i == 1 ? "fit" : i == 2 ? "stretch" : "fill"; app.ApplyScale(); });
            Check("Play sound", app.S.Sound, v => { app.S.Sound = v; app.ApplySound(); });
            Slider("Volume", 0, 100, app.S.Volume, v => { app.S.Volume = v; app.ApplyVolume(); });

            Header("Pause the wallpaper");
            Check("When an app is fullscreen", app.S.PauseFullscreen, v => { app.S.PauseFullscreen = v; app.ApplyPauseRules(); });
            Check("When a window is maximised", app.S.PauseMaximized, v => { app.S.PauseMaximized = v; app.ApplyPauseRules(); });
            Check("On battery", app.S.PauseBattery, v => { app.S.PauseBattery = v; app.ApplyPauseRules(); });

            Header("Desktop widgets");
            Check("Show clock", app.S.ShowClock, v => { app.S.ShowClock = v; app.WidgetsChanged(); });
            Pick("Clock style", new[] { "Neon (matches the wallpaper)", "Clean" }, app.S.ClockStyle == "clean" ? 1 : 0,
                i => { app.S.ClockStyle = i == 1 ? "clean" : "neon"; app.WidgetsChanged(); });
            var corners = new[] { "tl", "tr", "bl", "br" };
            Pick("Clock corner", new[] { "Top left", "Top right", "Bottom left", "Bottom right" }, Math.Max(0, Array.IndexOf(corners, app.S.ClockCorner)),
                i => { app.S.ClockCorner = corners[i]; app.WidgetsChanged(); });
            Check("Show notes and checklist", app.S.ShowNotes, v => { app.S.ShowNotes = v; app.WidgetsChanged(); });
            Check("Hide notes until I hover that side", app.S.NotesAutoHide, v => { app.S.NotesAutoHide = v; app.ApplyGlass(); });
            Slider("Glass strength", 40, 100, app.S.NotesOpacity, v => { app.S.NotesOpacity = v; app.ApplyGlass(); });
            ButtonRow(new DarkButton("New note"), delegate { app.Widgets.CreateNote(); },
                      new DarkButton("Reset positions"), delegate { app.Widgets.ResetPositions(); });

            Header("General");
            Check("Start with Windows", TrayApp.StartWithWindows, v => { TrayApp.StartWithWindows = v; });
            Check("Show a still of the video while LiteWall starts", app.S.StartupStill, v =>
            {
                app.S.StartupStill = v;
                app.S.Save();
                if (v) app.RefreshStills(); else app.Stills.RestoreAll();
            });
            Check("Decode each video once for all screens (lighter)", app.S.SharedDecoder, v => { app.S.SharedDecoder = v; app.S.Save(); app.Rebuild(); });
            if (TrayApp.NativePlayerInstalled)
            {
                Check("Use the new C++ video player (test, lightest)", app.S.NativePlayer, v => { app.S.NativePlayer = v; app.S.Save(); app.NativeSwitched(); });
                Check("Smooth looping: only load the second decoder near the restart (less memory)", app.S.SpareOnDemand, v => { app.S.SpareOnDemand = v; app.S.Save(); app.Rebuild(); });
            }
            Check("Check for updates automatically", app.S.AutoUpdate, v => { app.S.AutoUpdate = v; app.S.Save(); });
            Info("LiteWall " + Updater.VersionText + (app.Updates != null && app.Updates.Configured ? "  \u00B7  updates from " + app.Updates.Repo : ""));
            ButtonRow(new DarkButton("Check for updates"), delegate { app.Updates.Check(true); }, null, null);
        }

        int ContentWidth { get { return ClientSize.Width - 50; } }

        void Header(string text)
        {
            stack.Controls.Add(new Label { Text = text.ToUpperInvariant(), AutoSize = true, ForeColor = Dark.Accent, Font = Fonts.Display(10.5f), Margin = new Padding(0, 14, 0, 6) });
        }

        void Info(string text)
        {
            stack.Controls.Add(new Label { Text = text, AutoSize = true, ForeColor = Dark.Dim, MaximumSize = new Size(360, 0), Margin = new Padding(0, 6, 0, 6) });
        }

        void Check(string text, bool value, Action<bool> changed)
        {
            var c = new CheckBox { Text = text, Checked = value, AutoSize = true, ForeColor = Dark.Ink, Margin = new Padding(0, 3, 0, 3) };
            c.CheckedChanged += delegate { changed(c.Checked); };
            stack.Controls.Add(c);
        }

        void Pick(string label, string[] items, int selected, Action<int> changed)
        {
            stack.Controls.Add(new Label { Text = label, AutoSize = true, ForeColor = Dark.Dim, Margin = new Padding(0, 6, 0, 2) });
            var c = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat, BackColor = Dark.Button, ForeColor = Dark.Ink, Width = 260 };
            c.Items.AddRange(items);
            c.SelectedIndex = Math.Max(0, Math.Min(items.Length - 1, selected));
            c.SelectedIndexChanged += delegate { changed(c.SelectedIndex); };
            stack.Controls.Add(c);
        }

        void Slider(string label, int min, int max, int value, Action<int> changed)
        {
            stack.Controls.Add(new Label { Text = label, AutoSize = true, ForeColor = Dark.Dim, Margin = new Padding(0, 6, 0, 0) });
            var t = new TrackBar { Minimum = min, Maximum = max, TickFrequency = 10, Value = Math.Max(min, Math.Min(max, value)), Width = 260, BackColor = Dark.Bg };
            t.Scroll += delegate { changed(t.Value); };
            stack.Controls.Add(t);
        }

        void ButtonRow(DarkButton a, EventHandler aClick, DarkButton b, EventHandler bClick)
        {
            var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BackColor = Dark.Bg, Margin = new Padding(0, 6, 0, 4) };
            a.Margin = new Padding(0, 0, 8, 0);
            a.Click += aClick;
            row.Controls.Add(a);
            if (b != null) { b.Click += bClick; b.Margin = new Padding(0); row.Controls.Add(b); }
            stack.Controls.Add(row);
        }
    }

    // ------------------------------------------------------------------ the library (gallery) window
    class LibraryForm : Form
    {
        readonly TrayApp app;
        readonly TileGrid grid;
        readonly DarkSearch search;
        readonly DarkButton sortButton, targetButton, fitButton, soundButton, pauseButton;
        readonly ThumbnailLoader loader;
        readonly Dictionary<string, TileGrid.Tile> tiles = new Dictionary<string, TileGrid.Tile>(StringComparer.OrdinalIgnoreCase);
        string target = "*";   // which monitor a click applies to ("*" = all)

        static readonly string[] SortKeys = { "name", "name-desc", "newest", "oldest" };
        static readonly string[] SortNames = { "Name A\u2013Z", "Name Z\u2013A", "Newest first", "Oldest first" };

        public LibraryForm(TrayApp app)
        {
            this.app = app;
            Text = "LiteWall";
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96f, 96f);
            Font = new Font("Segoe UI", 9.75f);
            Dark.StyleWindow(this);
            ClientSize = new Size(900, 640);
            MinimumSize = new Size(820, 420);
            StartPosition = FormStartPosition.CenterScreen;
            ShowIcon = false;
            AllowDrop = true;

            // ---- top bar
            var top = new CenterBar(58) { Dock = DockStyle.Top };
            var import = new DarkButton("Import");
            import.Click += delegate { Import(); };
            var folder = new DarkButton("Folder");
            folder.Click += delegate
            {
                try { Directory.CreateDirectory(Settings.LibraryFolder); Process.Start("explorer.exe", "\"" + Settings.LibraryFolder + "\""); } catch { }
            };
            search = new DarkSearch("Search", 170);
            search.Box.TextChanged += delegate { RefreshTiles(); };
            var clear = new DarkButton("Clear");
            clear.Click += delegate { search.Box.Clear(); };
            sortButton = new DarkButton(SortNames[Math.Max(0, Array.IndexOf(SortKeys, app.S.LibrarySort))], true);
            sortButton.Click += delegate { ShowSortMenu(); };
            var refresh = new DarkButton("Refresh");
            refresh.Click += delegate { app.ScanLibraryFolder(); RefreshTiles(); };
            var random = new DarkButton("Random");
            random.Click += delegate { PlayRandom(); };
            var options = new DarkButton("Options");
            options.Click += delegate { using (var f = new OptionsForm(app)) f.ShowDialog(this); RefreshBottom(); RefreshTiles(); };
            top.Row.Controls.AddRange(new Control[] { import, folder, search, clear, sortButton, refresh, random, options });

            // ---- gallery
            grid = new TileGrid { Dock = DockStyle.Fill };
            grid.TileClicked += delegate(TileGrid.Tile t) { if (!t.Missing) SetWallpaper(t.Path, target); };
            grid.TileRightClicked += delegate(TileGrid.Tile t, Point p) { ShowTileMenu(t, p); };
            grid.AllowDrop = true;
            grid.DragEnter += OnDragEnter; grid.DragDrop += OnDragDrop;
            DragEnter += OnDragEnter; DragDrop += OnDragDrop;

            loader = new ThumbnailLoader(this);
            grid.ThumbNeeded += delegate(TileGrid.Tile t) { loader.Request(t); };
            loader.Loaded += delegate { grid.Invalidate(); };

            // ---- bottom bar
            var bottom = new CenterBar(58) { Dock = DockStyle.Bottom };
            targetButton = new DarkButton("All monitors", true);
            targetButton.Click += delegate { ShowTargetMenu(); };
            fitButton = new DarkButton("Fill", true);
            fitButton.Click += delegate { ShowFitMenu(); };
            soundButton = new DarkButton("Sound off");
            soundButton.Click += delegate { app.S.Sound = !app.S.Sound; app.ApplySound(); RefreshBottom(); };
            var stop = new DarkButton("Stop");
            stop.Click += delegate { app.SetVideo(target, null); RefreshTiles(); };
            pauseButton = new DarkButton("Pause");
            pauseButton.Click += delegate { app.TogglePause(); RefreshBottom(); };
            bottom.Row.Controls.AddRange(new Control[] { targetButton, fitButton, soundButton, stop, pauseButton });

            Controls.Add(grid);
            Controls.Add(top);
            Controls.Add(bottom);

            RefreshBottom();
            RefreshTiles();
        }

        // ---------- tiles
        public void RefreshTiles()
        {
            string q = search.Box.Text.Trim();
            var playing = new HashSet<string>(app.Players.Select(p => p.VideoPath), StringComparer.OrdinalIgnoreCase);
            var list = new List<TileGrid.Tile>();
            var order = app.S.Library.ToList();   // in the order they were added
            for (int i = 0; i < order.Count; i++)
            {
                string path = order[i];
                TileGrid.Tile t;
                if (!tiles.TryGetValue(path, out t)) { t = new TileGrid.Tile { Path = path }; tiles[path] = t; }
                t.Name = app.DisplayName(path);
                t.Missing = !File.Exists(path);
                t.Playing = playing.Contains(path);
                t.Custom = VideoSettingsStore.HasCustom(path);
                if (q.Length > 0 && t.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0
                    && Path.GetFileName(path).IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0) continue;
                list.Add(t);
            }
            switch (app.S.LibrarySort)
            {
                case "name-desc": list = list.OrderByDescending(t => t.Name, StringComparer.CurrentCultureIgnoreCase).ToList(); break;
                case "newest": list.Reverse(); break;
                case "oldest": break;
                default: list = list.OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase).ToList(); break;
            }
            grid.EmptyText = q.Length > 0 ? "No videos match \u201C" + q + "\u201D." : "Drag your videos in here, or click Import.";
            grid.SetTiles(list);
        }

        void SetWallpaper(string path, string device)
        {
            if (!File.Exists(path)) { MessageBox.Show(this, "That file has been moved or deleted:\n" + path, "LiteWall"); return; }
            app.SetVideo(device, path);
            RefreshTiles();
        }

        void PlayRandom()
        {
            var playing = new HashSet<string>(app.Players.Select(p => p.VideoPath), StringComparer.OrdinalIgnoreCase);
            var pool = grid.Tiles.Where(t => !t.Missing && !playing.Contains(t.Path)).ToList();
            if (pool.Count == 0) pool = grid.Tiles.Where(t => !t.Missing).ToList();
            if (pool.Count == 0) return;
            SetWallpaper(pool[new Random().Next(pool.Count)].Path, target);
        }

        // ---------- right-click a tile
        void ShowTileMenu(TileGrid.Tile t, Point at)
        {
            var m = Dark.Menu();
            if (!t.Missing)
            {
                var set = Dark.Item("Set as wallpaper", delegate { SetWallpaper(t.Path, target); });
                set.Font = new Font(m.Font, FontStyle.Bold);
                m.Items.Add(set);
                var on = Dark.Item("Set on", null);
                on.DropDown = Dark.Menu();
                on.DropDownItems.Add(Dark.Item("All monitors", delegate { SetWallpaper(t.Path, "*"); }));
                foreach (var s in Monitors())
                {
                    string dev = s.Item1;
                    on.DropDownItems.Add(Dark.Item(s.Item2, delegate { SetWallpaper(t.Path, dev); }));
                }
                m.Items.Add(on);
                m.Items.Add(new ToolStripSeparator());
                if (Optimiser.Available)
                {
                    if (app.IsOptimised(t.Path))
                        m.Items.Add(Dark.Item("Use the original file", delegate { app.UseOriginal(t.Path); RefreshTiles(); }));
                    else if (app.CanOptimise(t.Path))
                        m.Items.Add(Dark.Item("Optimise for my screens", delegate { app.OptimiseNow(t.Path); }));
                }
                if (TrayApp.NativePlayerInstalled)
                    m.Items.Add(Dark.Item("Make a longer looping copy\u2026", delegate { app.OfferLonger(t.Path, true); }));
                m.Items.Add(Dark.Item("Edit settings\u2026", delegate { EditSettings(t); }));
                m.Items.Add(Dark.Item("Show in folder", delegate
                {
                    try { Process.Start("explorer.exe", "/select,\"" + t.Path + "\""); } catch { }
                }));
                m.Items.Add(new ToolStripSeparator());
            }
            m.Items.Add(Dark.Item("Remove from library", delegate
            {
                app.RemoveFromLibrary(t.Path);
                TileGrid.Tile old;
                if (tiles.TryGetValue(t.Path, out old)) { if (old.Thumb != null) old.Thumb.Dispose(); tiles.Remove(t.Path); }
                RefreshTiles();
            }));
            m.Show(grid, at);
        }

        void EditSettings(TileGrid.Tile t)
        {
            using (var f = new VideoSettingsForm(t.Path, VideoSettingsStore.Get(t.Path), app.S))
            {
                if (f.ShowDialog(this) != DialogResult.OK || f.Result == null) return;
                app.SetVideoSettings(t.Path, f.Result);
            }
            RefreshTiles();
        }

        // ---------- dropdowns
        void ShowSortMenu()
        {
            var m = Dark.Menu();
            for (int i = 0; i < SortKeys.Length; i++)
            {
                int idx = i;
                var item = Dark.Item(SortNames[i], delegate
                {
                    app.S.LibrarySort = SortKeys[idx];
                    app.S.Save();
                    sortButton.Text = SortNames[idx];
                    RefreshTiles();
                });
                item.Checked = app.S.LibrarySort == SortKeys[i] || (i == 0 && Array.IndexOf(SortKeys, app.S.LibrarySort) < 0);
                m.Items.Add(item);
            }
            sortButton.ShowMenu(m);
        }

        IEnumerable<Tuple<string, string>> Monitors()
        {
            var screens = Screen.AllScreens;
            for (int i = 0; i < screens.Length; i++)
                yield return Tuple.Create(screens[i].DeviceName,
                    "Monitor " + (i + 1) + "  (" + screens[i].Bounds.Width + "\u00D7" + screens[i].Bounds.Height + (screens[i].Primary ? ", main)" : ")"));
        }

        void ShowTargetMenu()
        {
            var m = Dark.Menu();
            var all = Dark.Item("All monitors", delegate { target = "*"; RefreshBottom(); });
            all.Checked = target == "*";
            m.Items.Add(all);
            foreach (var s in Monitors())
            {
                string dev = s.Item1, label = s.Item2;
                var it = Dark.Item(label, delegate { target = dev; RefreshBottom(); });
                it.Checked = target == dev;
                m.Items.Add(it);
            }
            targetButton.ShowMenu(m);
        }

        void ShowFitMenu()
        {
            var m = Dark.Menu();
            var keys = new[] { "fill", "fit", "stretch" };
            var names = new[] { "Fill screen (crop edges)", "Fit (black bars)", "Stretch" };
            for (int i = 0; i < keys.Length; i++)
            {
                string key = keys[i];
                var it = Dark.Item(names[i], delegate { app.S.Scale = key; app.ApplyScale(); RefreshBottom(); });
                it.Checked = app.S.Scale == key;
                m.Items.Add(it);
            }
            fitButton.ShowMenu(m);
        }

        void RefreshBottom()
        {
            if (target == "*") targetButton.Text = "All monitors";
            else
            {
                var mon = Monitors().FirstOrDefault(x => x.Item1 == target);
                targetButton.Text = mon != null ? mon.Item2.Split(' ')[0] + " " + mon.Item2.Split(' ')[1] : "All monitors";
            }
            fitButton.Text = app.S.Scale == "fit" ? "Fit" : app.S.Scale == "stretch" ? "Stretch" : "Fill";
            soundButton.Text = app.S.Sound ? "Sound on" : "Sound off";
            soundButton.Toggled = app.S.Sound;
            soundButton.Invalidate();
            pauseButton.Text = app.IsPaused ? "Resume" : "Pause";
        }

        // ---------- adding videos
        void Import()
        {
            using (var ofd = new OpenFileDialog())
            {
                ofd.Title = "Import videos";
                ofd.Multiselect = true;
                ofd.Filter = "Videos|*.mp4;*.m4v;*.webm;*.mkv;*.mov;*.wmv;*.avi;*.asf|All files|*.*";
                if (ofd.ShowDialog(this) != DialogResult.OK) return;
                AddFiles(ofd.FileNames);
            }
        }

        void AddFiles(IEnumerable<string> files)
        {
            string last = null;
            foreach (var f in files) if (File.Exists(f) && TrayApp.IsVideo(f)) { app.AddToLibrary(f); last = Path.GetFullPath(f); }
            if (last != null && !app.Players.Any()) app.SetVideo("*", last);   // first video ever: straight onto the desktop
            RefreshTiles();
        }

        void OnDragEnter(object sender, DragEventArgs e)
        {
            e.Effect = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        }

        void OnDragDrop(object sender, DragEventArgs e)
        {
            var files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files != null) AddFiles(files);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            loader.Dispose();
            foreach (var t in tiles.Values) if (t.Thumb != null) { t.Thumb.Dispose(); t.Thumb = null; }
            tiles.Clear();
            base.OnFormClosed(e);
        }
    }

    // ------------------------------------------------------------------ Media Foundation interop (MFPlay)
    static class Mf
    {
        // MFP_EVENT_TYPE values we care about.
        public const int EVENT_MEDIAITEM_SET = 6;
        public const int EVENT_ERROR = 10;
        public const int EVENT_PLAYBACK_ENDED = 11;

        // MFVideoAspectRatioMode
        public const uint AR_NONE = 0;
        public const uint AR_PRESERVE = 1;

        [StructLayout(LayoutKind.Sequential)]
        public struct SIZE { public int cx, cy; }

        [StructLayout(LayoutKind.Sequential)]
        public struct MFVideoNormalizedRect { public float left, top, right, bottom; }

        static bool started;
        public static void Startup()
        {
            try { if (!started) { MFStartup(0x00020070, 0); started = true; } } catch { }
        }
        public static void Shutdown()
        {
            try { if (started) { MFShutdown(); started = false; } } catch { }
        }

        public static void Check(int hr, string what)
        {
            if (hr < 0) throw new COMException(what + " failed (0x" + hr.ToString("X8") + ")", hr);
        }

        [DllImport("mfplat.dll")] static extern int MFStartup(uint version, uint flags);
        [DllImport("mfplat.dll")] static extern int MFShutdown();

        [DllImport("mfplay.dll")]
        public static extern int MFPCreateMediaPlayer(
            [MarshalAs(UnmanagedType.LPWStr)] string pwszURL,
            [MarshalAs(UnmanagedType.Bool)] bool fStartPlayback,
            uint creationOptions,
            IMFPMediaPlayerCallback pCallback,
            IntPtr hWnd,
            out IMFPMediaPlayer ppMediaPlayer);

        // Managed implementation of IMFPMediaPlayerCallback. Windows calls OnMediaPlayerEvent
        // on an MF worker thread; we just pull the event type/hr out of the header and hand off.
        [ClassInterface(ClassInterfaceType.None)]
        public class Callback : IMFPMediaPlayerCallback
        {
            readonly Action<int, int> onEvent;
            public Callback(Action<int, int> onEvent) { this.onEvent = onEvent; }
            public void OnMediaPlayerEvent(IntPtr pEventHeader)
            {
                try
                {
                    int type = Marshal.ReadInt32(pEventHeader, 0);  // MFP_EVENT_HEADER.eEventType
                    int hr = Marshal.ReadInt32(pEventHeader, 4);    // MFP_EVENT_HEADER.hrEvent
                    onEvent(type, hr);
                }
                catch { }
            }
        }

        [ComImport, Guid("766C8FFB-5FDB-4fea-A28D-B912996F51BD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IMFPMediaPlayerCallback
        {
            void OnMediaPlayerEvent(IntPtr pEventHeader);
        }

        // IMFPMediaPlayer. Every method must stay in exact vtable order, so the ones we don't
        // use are declared as placeholders that simply occupy their slot.
        [ComImport, Guid("A714590A-58AF-430a-85BF-44F5EC838D85"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IMFPMediaPlayer
        {
            [PreserveSig] int Play();
            [PreserveSig] int Pause();
            [PreserveSig] int Stop();
            [PreserveSig] int _FrameStep();
            [PreserveSig] int _SetPosition();
            [PreserveSig] int _GetPosition();
            [PreserveSig] int _GetDuration();
            [PreserveSig] int SetRate(float flRate);
            [PreserveSig] int _GetRate();
            [PreserveSig] int _GetSupportedRates();
            [PreserveSig] int _GetState();
            [PreserveSig] int CreateMediaItemFromURL([MarshalAs(UnmanagedType.LPWStr)] string pwszURL,
                [MarshalAs(UnmanagedType.Bool)] bool fSync, UIntPtr dwUserData, out IntPtr ppMediaItem);
            [PreserveSig] int _CreateMediaItemFromObject();
            [PreserveSig] int SetMediaItem(IntPtr pIMFPMediaItem);
            [PreserveSig] int _ClearMediaItem();
            [PreserveSig] int _GetMediaItem();
            [PreserveSig] int _GetVolume();
            [PreserveSig] int SetVolume(float flVolume);
            [PreserveSig] int _GetBalance();
            [PreserveSig] int _SetBalance();
            [PreserveSig] int _GetMute();
            [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool fMute);
            [PreserveSig] int GetNativeVideoSize(out SIZE pszVideo, out SIZE pszARVideo);
            [PreserveSig] int _GetIdealVideoSize();
            [PreserveSig] int SetVideoSourceRect([In] ref MFVideoNormalizedRect pnrcSource);
            [PreserveSig] int _GetVideoSourceRect();
            [PreserveSig] int SetAspectRatioMode(uint dwAspectRatioMode);
            [PreserveSig] int _GetAspectRatioMode();
            [PreserveSig] int _GetVideoWindow();
            [PreserveSig] int UpdateVideo();
            [PreserveSig] int _SetBorderColor();
            [PreserveSig] int _GetBorderColor();
            [PreserveSig] int _InsertEffect();
            [PreserveSig] int _RemoveEffect();
            [PreserveSig] int _RemoveAllEffects();
            [PreserveSig] int Shutdown();
        }
    }

    // ------------------------------------------------------------------ Win32
    static class Native
    {
        public const int GWL_STYLE = -16, GWL_EXSTYLE = -20;
        public const long WS_CHILD = 0x40000000L, WS_POPUP = 0x80000000L, WS_VISIBLE = 0x10000000L;
        public const long WS_CAPTION = 0x00C00000L, WS_THICKFRAME = 0x00040000L;
        public const long WS_CLIPCHILDREN = 0x02000000L, WS_CLIPSIBLINGS = 0x04000000L;
        public const int WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000, WS_EX_LAYERED = 0x80000, WS_EX_TRANSPARENT = 0x20;
        public const uint LWA_ALPHA = 0x2;
        public const uint SWP_NOACTIVATE = 0x10, SWP_SHOWWINDOW = 0x40, SWP_FRAMECHANGED = 0x20;
        public const int SW_SHOWNA = 8;
        public const uint SMTO_NORMAL = 0;
        public const uint SPI_GETDESKWALLPAPER = 0x73, SPI_SETDESKWALLPAPER = 0x14, SPIF_SENDCHANGE = 0x2;
        public static readonly IntPtr HWND_TOP = IntPtr.Zero;

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }

        public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string cls, string name);
        [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr hwnd, int msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string name);
        [DllImport("user32.dll")] public static extern IntPtr SendMessageTimeout(IntPtr h, uint msg, IntPtr w, IntPtr l, uint flags, uint timeout, out IntPtr result);
        [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc cb, IntPtr l);
        [DllImport("user32.dll")] public static extern IntPtr SetParent(IntPtr child, IntPtr parent);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] public static extern bool SetLayeredWindowAttributes(IntPtr h, uint key, byte alpha, uint flags);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] public static extern bool IsZoomed(IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder sb, int max);
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern uint RegisterWindowMessage(string name);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool SystemParametersInfo(uint a, uint p, StringBuilder s, uint f);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool SystemParametersInfo(uint a, uint p, string s, uint f);

        [DllImport("user32.dll", EntryPoint = "GetWindowLong")] static extern IntPtr GetWindowLong32(IntPtr h, int i);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")] static extern IntPtr GetWindowLongPtr64(IntPtr h, int i);
        [DllImport("user32.dll", EntryPoint = "SetWindowLong")] static extern IntPtr SetWindowLong32(IntPtr h, int i, IntPtr v);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")] static extern IntPtr SetWindowLongPtr64(IntPtr h, int i, IntPtr v);
        public static IntPtr GetWindowLong(IntPtr h, int i) { return IntPtr.Size == 8 ? GetWindowLongPtr64(h, i) : GetWindowLong32(h, i); }
        public static IntPtr SetWindowLong(IntPtr h, int i, IntPtr v) { return IntPtr.Size == 8 ? SetWindowLongPtr64(h, i, v) : SetWindowLong32(h, i, v); }

        [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr ctx);
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
        public static void MakeDpiAware()
        {
            try { if (SetProcessDpiAwarenessContext(new IntPtr(-4))) return; } catch { }  // per-monitor v2
            try { SetProcessDPIAware(); } catch { }
        }

        // ---- widgets
        public const int WM_NCLBUTTONDOWN = 0xA1, HTCAPTION = 2, GWLP_HWNDPARENT = -8;
        public const uint EM_SETCUEBANNER = 0x1501;
        [DllImport("user32.dll")] public static extern bool ReleaseCapture();
        [DllImport("user32.dll")] public static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr SendMessage(IntPtr h, uint msg, IntPtr w, string l);

        // Makes 'owner' the owner window: keeps the widget just above the desktop and below apps.
        public static void SetOwner(IntPtr h, IntPtr owner)
        {
            if (owner != IntPtr.Zero) SetWindowLong(h, GWLP_HWNDPARENT, owner);
        }

        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);
        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)] static extern int SetWindowTheme(IntPtr h, string app, string idList);

        public static void StyleDarkTitle(IntPtr h)
        {
            try { int on = 1; DwmSetWindowAttribute(h, 20, ref on, 4); } catch { }   // DWMWA_USE_IMMERSIVE_DARK_MODE
        }

        public static void UseDarkScrollbars(IntPtr h)
        {
            try { SetWindowTheme(h, "DarkMode_Explorer", null); } catch { }
        }
        // Windows 11: rounded corners and a faint border on the glass panels (ignored on Windows 10).
        public static void StyleGlassWindow(IntPtr h)
        {
            try
            {
                int round = 2;                       // DWMWCP_ROUND
                DwmSetWindowAttribute(h, 33, ref round, 4);
                int border = 0x00463A30;             // COLORREF (BGR) - subtle blue-grey edge
                DwmSetWindowAttribute(h, 34, ref border, 4);
                int dark = 1;                        // DWMWA_USE_IMMERSIVE_DARK_MODE
                DwmSetWindowAttribute(h, 20, ref dark, 4);
            }
            catch { }
        }

        [StructLayout(LayoutKind.Sequential)] struct POINT { public int x, y; }
        [StructLayout(LayoutKind.Sequential)] struct SIZEL { public int cx, cy; }
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }

        [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr h, IntPtr hdcDst, ref POINT pptDst, ref SIZEL psize,
            IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);
        [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);

        // Shows a 32-bit bitmap with real per-pixel transparency (used for the clock's glow).
        public static void PushLayeredBitmap(IntPtr h, Bitmap bmp, int x, int y)
        {
            IntPtr screenDc = GetDC(IntPtr.Zero);
            IntPtr memDc = CreateCompatibleDC(screenDc);
            IntPtr hBmp = IntPtr.Zero, old = IntPtr.Zero;
            try
            {
                hBmp = bmp.GetHbitmap(Color.FromArgb(0));
                old = SelectObject(memDc, hBmp);
                var size = new SIZEL { cx = bmp.Width, cy = bmp.Height };
                var src = new POINT { x = 0, y = 0 };
                var dst = new POINT { x = x, y = y };
                var blend = new BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
                UpdateLayeredWindow(h, screenDc, ref dst, ref size, memDc, ref src, 0, ref blend, 2 /* ULW_ALPHA */);
            }
            finally
            {
                if (old != IntPtr.Zero) SelectObject(memDc, old);
                if (hBmp != IntPtr.Zero) DeleteObject(hBmp);
                DeleteDC(memDc);
                ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        [StructLayout(LayoutKind.Sequential)] struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }
        [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LASTINPUTINFO info);
        // Seconds since the last keyboard or mouse input anywhere.
        public static double IdleSeconds()
        {
            var li = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf(typeof(LASTINPUTINFO)) };
            if (!GetLastInputInfo(ref li)) return 0;
            return unchecked((uint)Environment.TickCount - li.dwTime) / 1000.0;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct IO_COUNTERS_INFO { public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes; }
        [DllImport("kernel32.dll")] static extern bool GetProcessIoCounters(IntPtr proc, out IO_COUNTERS_INFO counters);
        public static bool ReadBytes(out ulong bytes)
        {
            IO_COUNTERS_INFO c;
            bool ok = false;
            try { ok = GetProcessIoCounters(GetCurrentProcess(), out c); bytes = ok ? c.ReadBytes : 0; }
            catch { bytes = 0; }
            return ok;
        }

        [DllImport("kernel32.dll")] static extern bool SetProcessWorkingSetSize(IntPtr proc, IntPtr min, IntPtr max);
        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
        public static void TrimMemory()
        {
            try { GC.Collect(); GC.WaitForPendingFinalizers(); SetProcessWorkingSetSize(GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1)); } catch { }
        }
    }
}
