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
[assembly: System.Reflection.AssemblyVersion("1.5.4.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.5.4.0")]
[assembly: System.Reflection.AssemblyInformationalVersion("1.5.4")]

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
                LiteLog.Write("LiteWall " + Updater.VersionText + " starting from " + Application.ExecutablePath + " (" + (IntPtr.Size * 8) + "-bit, .NET " + Environment.Version + ")");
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
                var sb = new StringBuilder(1024);
                Native.SystemParametersInfo(Native.SPI_GETDESKWALLPAPER, (uint)sb.Capacity, sb, 0);
                Native.SystemParametersInfo(Native.SPI_SETDESKWALLPAPER, 0, sb.ToString(), Native.SPIF_SENDCHANGE);
            }
            catch { }
        }
    }

    // ------------------------------------------------------------------ one video window on one monitor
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
        HostForm host;
        MfPlayer mf;

        public Player(string device, Rectangle bounds, string video)
        {
            Device = device; Bounds = bounds; VideoPath = video;
        }

        public bool Start(Settings s, DesktopInfo d)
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

            try
            {
                mf = new MfPlayer(host, VideoPath, s);
                return true;
            }
            catch (Exception ex)
            {
                LiteLog.Write("MFPlay start failed for " + VideoPath + ": " + ex.Message);
                Stop();
                return false;
            }
        }

        public bool Alive { get { return mf != null && !mf.Faulted; } }

        public void SetScale(string scale) { if (mf != null) mf.SetScale(scale); }
        public void SetPaused(bool p) { if (mf != null) mf.SetPaused(p); }
        public void SetVolume(int v) { if (mf != null) mf.SetVolume(v); }
        public void SetSound(bool on, int vol) { if (mf != null) { mf.SetMute(!on); mf.SetVolume(vol); } }

        public void Stop()
        {
            try { if (mf != null) mf.Dispose(); } catch { }
            mf = null;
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
        public volatile bool Faulted;

        readonly string url;

        public MfPlayer(Form host, string url, Settings s)
        {
            this.host = host;
            this.url = url;
            scale = s.Scale;
            vol = Math.Max(0, Math.Min(100, s.Volume)) / 100f;
            mute = !s.Sound;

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
                    LiteLog.Write("Video opened: " + Path.GetFileName(url));
                    player.SetMute(mute);
                    player.SetVolume(vol);
                    ApplyScale();
                    ready = true;
                    player.Play();
                    if (wantPause) player.Pause();
                }
                else // PLAYBACK_ENDED -> loop
                {
                    if (!loggedLoop) { loggedLoop = true; LiteLog.Write("Video reached its end, looping."); }
                    player.Play();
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
                        if (vAR > sAR) { float f = (float)(sAR / vAR); r.left = (1 - f) / 2; r.right = 1 - r.left; }
                        else if (vAR < sAR) { float f = (float)(vAR / sAR); r.top = (1 - f) / 2; r.bottom = 1 - r.top; }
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
                app.ExitApp();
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
            // If "Start with Windows" is on, point it at this copy (e.g. after moving to the installed version).
            if (StartWithWindows) StartWithWindows = true;
            ScanLibraryFolder();

            // Opening a video file with LiteWall sets it on all monitors.
            foreach (var arg in args)
                if (File.Exists(arg)) { AddToLibrary(arg); SetVideo("*", arg, false); }

            tray = new NotifyIcon();
            tray.Icon = MakeIcon();
            tray.Text = "LiteWall";
            tray.ContextMenuStrip = new ContextMenuStrip();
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
            StopAll();

            var wanted = new List<Tuple<Screen, string>>();
            foreach (var sc in Screen.AllScreens)
            {
                string v = S.VideoFor(sc.DeviceName);
                if (v != null && File.Exists(v)) wanted.Add(Tuple.Create(sc, v));
            }
            if (wanted.Count == 0) { Desktop.RefreshWallpaper(); UpdateTrayText(); return; }

            var desk = Desktop.Find(S.DesktopMode);
            if (desk == null)
            {
                // Explorer not ready yet (common right after login) - try again shortly.
                if (attachRetries++ < 20) ScheduleRebuild(3000);
                UpdateTrayText();
                return;
            }
            attachRetries = 0;

            foreach (var w in wanted)
            {
                var p = new Player(w.Item1.DeviceName, w.Item1.Bounds, w.Item2);
                if (p.Start(S, desk)) players.Add(p);
            }
            UpdateTrayText();
            Watch();
        }

        void StopAll()
        {
            foreach (var p in players) p.Stop();
            players.Clear();
        }

        // Runs every 1.5s: decides which monitors should be paused, and restarts a faulted one.
        void Watch()
        {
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

        public void ApplySound()
        {
            foreach (var p in players) p.SetSound(S.Sound, S.Volume);
            S.Save();
        }

        public void ApplyVolume()
        {
            foreach (var p in players) p.SetVolume(S.Volume);
            S.Save();
        }

        public void ApplyScale()
        {
            foreach (var p in players) p.SetScale(S.Scale);
            S.Save();
        }

        public void ApplyPauseRules() { S.Save(); Watch(); }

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
            get
            {
                try { using (var k = Registry.CurrentUser.OpenSubKey(RunKey)) return k != null && k.GetValue("LiteWall") != null; }
                catch { return false; }
            }
            set
            {
                try
                {
                    using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                    {
                        if (value) k.SetValue("LiteWall", "\"" + Application.ExecutablePath + "\"");
                        else k.DeleteValue("LiteWall", false);
                    }
                }
                catch { }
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
                var it = new ToolStripMenuItem(Path.GetFileName(v), null, delegate { SetVideo("*", path); });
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
            m.Items.Add(new ToolStripMenuItem(Updates != null && Updates.HasPending ? "Install update now" : "Check for updates", null,
                delegate { if (Updates.HasPending) Updates.Install(); else Updates.Check(true); }));
            m.Items.Add(new ToolStripMenuItem("LiteWall " + Updater.VersionText) { Enabled = false });
            m.Items.Add(new ToolStripMenuItem("Exit", null, delegate { ExitApp(); }));
        }

        void UpdateTrayText()
        {
            string t;
            if (players.Count == 0) t = "LiteWall - no video set";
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

        public void ExitApp()
        {
            watchTimer.Stop();
            rebuildTimer.Stop();
            SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
            SystemEvents.SessionSwitch -= OnSessionSwitch;
            if (Updates != null) Updates.Stop();
            if (library != null && !library.IsDisposed) library.Close();
            if (Widgets != null) Widgets.Dispose();
            StopAll();
            Mf.Shutdown();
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

    // ------------------------------------------------------------------ library / settings window
    class LibraryForm : Form
    {
        readonly TrayApp app;
        readonly ListBox list;
        readonly ComboBox target;

        class Item
        {
            public string Path; public string Label;
            public override string ToString() { return Label; }
        }

        public LibraryForm(TrayApp app)
        {
            this.app = app;
            Text = "LiteWall - Video Library";
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96f, 96f);
            ClientSize = new Size(660, 600);
            MinimumSize = new Size(560, 440);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Segoe UI", 9f);
            ShowIcon = false;
            AllowDrop = true;

            var hint = new Label
            {
                Dock = DockStyle.Top, Height = 34, Padding = new Padding(8, 8, 8, 0),
                Text = "Drag your MP4s in here, or click Import. Double-click a video to put it on every monitor."
            };

            list = new ListBox { Dock = DockStyle.Fill, IntegralHeight = false, AllowDrop = true, HorizontalScrollbar = true };
            list.DoubleClick += delegate { ApplySelected("*"); };
            list.DragEnter += OnDragEnter; list.DragDrop += OnDragDrop;
            DragEnter += OnDragEnter; DragDrop += OnDragDrop;

            var listHolder = new Panel { Dock = DockStyle.Fill, Padding = new Padding(8, 0, 4, 8) };
            listHolder.Controls.Add(list);

            var side = new FlowLayoutPanel
            {
                Dock = DockStyle.Right, Width = 230, FlowDirection = FlowDirection.TopDown,
                WrapContents = false, AutoScroll = true, Padding = new Padding(4, 0, 8, 8)
            };

            side.Controls.Add(MakeButton("Import videos...", delegate { Import(); }));
            side.Controls.Add(MakeButton("Remove from library", delegate
            {
                var it = list.SelectedItem as Item;
                if (it != null) { app.RemoveFromLibrary(it.Path); RefreshList(); }
            }));
            side.Controls.Add(MakeButton("Open library folder", delegate
            {
                try { Directory.CreateDirectory(Settings.LibraryFolder); Process.Start("explorer.exe", "\"" + Settings.LibraryFolder + "\""); } catch { }
            }));
            side.Controls.Add(MakeButton("Rescan library folder", delegate { app.ScanLibraryFolder(); RefreshList(); }));

            side.Controls.Add(Header("Show selected video on"));
            target = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 205 };
            target.Items.Add(new Item { Path = "*", Label = "All monitors" });
            var screens = Screen.AllScreens;
            for (int i = 0; i < screens.Length; i++)
            {
                var sc = screens[i];
                target.Items.Add(new Item
                {
                    Path = sc.DeviceName,
                    Label = "Monitor " + (i + 1) + "  (" + sc.Bounds.Width + "x" + sc.Bounds.Height + (sc.Primary ? ", main)" : ")")
                });
            }
            target.SelectedIndex = 0;
            side.Controls.Add(target);
            side.Controls.Add(MakeButton("Apply", delegate { ApplySelected(((Item)target.SelectedItem).Path); }));
            side.Controls.Add(MakeButton("Turn off on that monitor", delegate
            {
                app.SetVideo(((Item)target.SelectedItem).Path, null); RefreshList();
            }));

            side.Controls.Add(Header("Settings"));
            var scale = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 205 };
            scale.Items.AddRange(new object[] { "Fill screen (crop edges)", "Fit (black bars)", "Stretch" });
            scale.SelectedIndex = app.S.Scale == "fit" ? 1 : app.S.Scale == "stretch" ? 2 : 0;
            scale.SelectedIndexChanged += delegate
            {
                app.S.Scale = scale.SelectedIndex == 1 ? "fit" : scale.SelectedIndex == 2 ? "stretch" : "fill";
                app.ApplyScale();
            };
            side.Controls.Add(scale);

            side.Controls.Add(Check("Play sound", app.S.Sound, v => { app.S.Sound = v; app.ApplySound(); }));
            var vol = new TrackBar { Minimum = 0, Maximum = 100, TickFrequency = 10, Value = app.S.Volume, Width = 205, Height = 30 };
            vol.Scroll += delegate { app.S.Volume = vol.Value; app.ApplyVolume(); };
            side.Controls.Add(vol);

            side.Controls.Add(Check("Pause when an app is fullscreen", app.S.PauseFullscreen, v => { app.S.PauseFullscreen = v; app.ApplyPauseRules(); }));
            side.Controls.Add(Check("Pause when a window is maximised", app.S.PauseMaximized, v => { app.S.PauseMaximized = v; app.ApplyPauseRules(); }));
            side.Controls.Add(Check("Pause on battery", app.S.PauseBattery, v => { app.S.PauseBattery = v; app.ApplyPauseRules(); }));
            side.Controls.Add(Check("Start with Windows", TrayApp.StartWithWindows, v => { TrayApp.StartWithWindows = v; }));

            side.Controls.Add(Header("Desktop widgets"));
            side.Controls.Add(Check("Show clock", app.S.ShowClock, v => { app.S.ShowClock = v; app.WidgetsChanged(); }));
            var clockStyle = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 205 };
            clockStyle.Items.AddRange(new object[] { "Neon (matches the wallpaper)", "Clean" });
            clockStyle.SelectedIndex = app.S.ClockStyle == "clean" ? 1 : 0;
            clockStyle.SelectedIndexChanged += delegate { app.S.ClockStyle = clockStyle.SelectedIndex == 1 ? "clean" : "neon"; app.WidgetsChanged(); };
            side.Controls.Add(clockStyle);
            var corner = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 205 };
            var corners = new[] { "tl", "tr", "bl", "br" };
            corner.Items.AddRange(new object[] { "Clock top left", "Clock top right", "Clock bottom left", "Clock bottom right" });
            corner.SelectedIndex = Math.Max(0, Array.IndexOf(corners, app.S.ClockCorner));
            corner.SelectedIndexChanged += delegate { app.S.ClockCorner = corners[corner.SelectedIndex]; app.WidgetsChanged(); };
            side.Controls.Add(corner);

            side.Controls.Add(Check("Show notes and checklist", app.S.ShowNotes, v => { app.S.ShowNotes = v; app.WidgetsChanged(); }));
            side.Controls.Add(Check("Hide notes until I hover that side", app.S.NotesAutoHide, v => { app.S.NotesAutoHide = v; app.ApplyGlass(); }));
            side.Controls.Add(new Label { Text = "Glass strength", AutoSize = true, Margin = new Padding(3, 8, 3, 0) });
            var glass = new TrackBar { Minimum = 40, Maximum = 100, TickFrequency = 10, Value = app.S.NotesOpacity, Width = 205, Height = 30 };
            glass.Scroll += delegate { app.S.NotesOpacity = glass.Value; app.ApplyGlass(); };
            side.Controls.Add(glass);
            side.Controls.Add(MakeButton("New note", delegate { app.Widgets.CreateNote(); }));
            side.Controls.Add(MakeButton("Reset notes position", delegate { app.Widgets.ResetPositions(); }));

            side.Controls.Add(Header("Updates"));
            side.Controls.Add(new Label { Text = "Version " + Updater.VersionText + (app.Updates != null && app.Updates.Configured ? "  \u00B7  from " + app.Updates.Repo : ""), AutoSize = true, MaximumSize = new Size(205, 0) });
            side.Controls.Add(Check("Check for updates automatically", app.S.AutoUpdate, v => { app.S.AutoUpdate = v; app.S.Save(); }));
            side.Controls.Add(MakeButton("Check for updates", delegate { app.Updates.Check(true); }));

            Controls.Add(listHolder);
            Controls.Add(side);
            Controls.Add(hint);

            RefreshList();
        }

        static Label Header(string text)
        {
            return new Label { Text = text, AutoSize = true, Font = new Font("Segoe UI", 9f, FontStyle.Bold), Margin = new Padding(3, 14, 3, 3) };
        }

        static Button MakeButton(string text, EventHandler onClick)
        {
            var b = new Button { Text = text, Width = 205, Height = 28 };
            b.Click += onClick;
            return b;
        }

        static CheckBox Check(string text, bool value, Action<bool> changed)
        {
            var c = new CheckBox { Text = text, Checked = value, AutoSize = true };
            c.CheckedChanged += delegate { changed(c.Checked); };
            return c;
        }

        void RefreshList()
        {
            var sel = list.SelectedItem as Item;
            list.BeginUpdate();
            list.Items.Clear();
            var playing = app.Players.ToList();
            foreach (var v in app.S.Library)
            {
                int n = playing.Count(p => string.Equals(p.VideoPath, v, StringComparison.OrdinalIgnoreCase));
                string label = Path.GetFileName(v) + (n > 0 ? "    \u25B6 playing" + (n > 1 ? " on " + n + " monitors" : "") : "");
                list.Items.Add(new Item { Path = v, Label = label });
            }
            list.EndUpdate();
            if (sel != null)
                for (int i = 0; i < list.Items.Count; i++)
                    if (((Item)list.Items[i]).Path == sel.Path) { list.SelectedIndex = i; break; }
            if (list.SelectedIndex < 0 && list.Items.Count > 0) list.SelectedIndex = 0;
        }

        void ApplySelected(string device)
        {
            var it = list.SelectedItem as Item;
            if (it == null) { MessageBox.Show(this, "Import a video first, then select it in the list.", "LiteWall"); return; }
            if (!File.Exists(it.Path)) { MessageBox.Show(this, "That file has been moved or deleted:\n" + it.Path, "LiteWall"); return; }
            app.SetVideo(device, it.Path);
            RefreshList();
        }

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
            foreach (var f in files) if (File.Exists(f) && TrayApp.IsVideo(f)) { app.AddToLibrary(f); last = f; }
            RefreshList();
            if (last != null)
                for (int i = 0; i < list.Items.Count; i++)
                    if (string.Equals(((Item)list.Items[i]).Path, Path.GetFullPath(last), StringComparison.OrdinalIgnoreCase)) { list.SelectedIndex = i; break; }
            if (last != null && !app.Players.Any()) app.SetVideo("*", Path.GetFullPath(last));
            RefreshList();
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
            [PreserveSig] int _SetRate();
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

        [DllImport("kernel32.dll")] static extern bool SetProcessWorkingSetSize(IntPtr proc, IntPtr min, IntPtr max);
        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
        public static void TrimMemory()
        {
            try { GC.Collect(); GC.WaitForPendingFinalizers(); SetProcessWorkingSetSize(GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1)); } catch { }
        }
    }
}
