# LiteWall: a lightweight video wallpaper for Windows

LiteWall plays your own MP4s (and MOV, MKV, WMV, AVI) as a live desktop wallpaper, behind your desktop icons, the way Wallpaper Engine does.

**The video decoder is inside the program.** LiteWall uses Media Foundation, the H.264/HEVC video decoder that's already built into Windows, and draws the picture straight into a window behind your icons. There's nothing extra to download, no separate player, and no background processes — it's a single self-contained `LiteWall.exe`.

It's built to use as little memory and power as possible:

- **The video is decoded on your graphics card** (hardware DXVA decoding), so frames don't pile up in RAM.
- **It pauses automatically** when a game or app is fullscreen, when your PC is locked, and when you're on battery. A paused wallpaper uses almost no CPU or GPU — it just holds the last frame.
- **The app itself is a small tray icon.** The library window only exists while it's open.

Typical use is roughly 30–70 MB per monitor, depending on the video's resolution and your GPU driver.

## Installing

**The easy way: the installer.** Double-click `LiteWall-<version>-setup.exe` and follow it through. It installs LiteWall for your Windows account only, so there's no admin prompt. It suggests `%LOCALAPPDATA%\Programs\LiteWall`, but you can pick any folder; updates always go into the folder LiteWall is running from. It adds **LiteWall** to the Start menu and can start it when it finishes. After that, tick **Start with Windows** in the tray menu.

- Windows may show a blue "Windows protected your PC" box the first time, because the installer isn't code-signed. Click **More info → Run anyway**.
- **Uninstall** from Settings → Apps → Installed apps → LiteWall. Your settings and notes in `%APPDATA%\LiteWall` are kept.

Once LiteWall is installed from the project's GitHub releases page, it **keeps itself up to date** (see "Updates" below).

**Or build it yourself.** Double-click `build.bat`. It uses the C# compiler that's already part of Windows, so you don't need Visual Studio. Then run the `LiteWall.exe` it makes.

Either way, the first time it opens, drag your MP4s into the library window or click **Import videos…**. The first video you add goes onto your desktop straight away.

> **About WebM:** WebM files usually use the VP9 codec. Windows plays them once Microsoft's free **VP9 Video Extensions** are installed. Many PCs already have them; if not, they're in the Microsoft Store. WebM files that use AV1 need the free **AV1 Video Extension** instead. If a WebM shows black, install whichever one it needs, or convert it to MP4:
> `ffmpeg -i in.webm -c:v libx264 -crf 20 -an out.mp4`
>
> **About HEVC / H.265:** H.264 (the usual MP4 codec), WMV and most AVI files play out of the box on every Windows 10/11 machine. HEVC/H.265 videos need Microsoft's HEVC Video Extensions, which some PCs already have; if an HEVC video shows a black screen, that's the thing to install (it's in the Microsoft Store). H.264 is the safe choice.

## Using it

- **Tray icon** (near the clock; it may be under the `^` arrow):
  - Double-click it to open the library.
  - Right-click it for: Set on all monitors, Pause/Resume, Sound, Turn off wallpaper, Start with Windows, Reattach to desktop, and Exit.
- **Library window** (double-click the tray icon): a gallery of preview pictures of your videos.
  - Click a video to make it your wallpaper. The bottom bar chooses which monitor that applies to, plus fit, sound, Stop and Pause.
  - Search, sort, pick a **Random** one, or open **Options** for everything else.
  - **Right-click a video** to set it on one monitor, show it in its folder, remove it, or **Edit settings**: a name of its own, fit, crop focus, playback speed (0.25x to 2x), sound and volume. Videos with their own settings show a small ⚙ badge.
- **Library folder:** any videos you drop into `Videos\LiteWall` show up in the library automatically. Reach it from **Open library folder**.
- **Fit mode:** Fill (crops the edges so there are no black bars), Fit (black bars), or Stretch.
- **Exit** puts your normal wallpaper back.

Your settings are saved in `%APPDATA%\LiteWall\settings.ini`. If something goes wrong, there's a small `litewall.log` in the same folder.

## Desktop widgets: clock, notes and checklist

**The clock** sits in the top-left corner in a neon style that matches the wallpaper: a slanted condensed font (Bahnschrift, built into Windows) with a cyan glow on the time and a red-pink glow on the date. It uses your Windows time format and redraws once a minute. It never catches clicks, so anything under it can still be clicked. In the library window you can switch it to a plain **Clean** style or move it to another corner.

**Notes and the checklist** are panels of dark, see-through glass on the right of your main screen.

- **Notes:** one panel that holds all your notes as pages. Type anything and it saves as you go.
  - **‹** and **›** on the panel's left and right edges flip to the previous and next note. The title shows which one you're on, for example **NOTES 2 / 4**. With the cursor in a note, Ctrl+Page Up and Ctrl+Page Down flip too.
  - **+** in the title bar adds a new note and jumps to it. **New note** in the tray menu or the library window does the same.
  - **−** deletes the note you're looking at. If it has text in it, LiteWall asks first, and keeps a copy in `notes\deleted` in case you change your mind.
  - **The padlock** locks a note with a password. See "Locked notes" below.
  - It reopens on the note you last had open.
- **Checklist:** type in the top box and press Enter to add an item.
  - Click the circle to tick an item off. Ticked items are crossed out.
  - Right-click an item to edit or delete it.
  - **Clear done** removes all ticked items.
- **Move and resize:** drag a panel by its title to move it. Drag its right or bottom edge, or the bottom-right corner, to resize it. LiteWall remembers each panel's place and size. The panels can't be dragged on top of each other: they stop at a small gap and line up neatly.
- **Hover to show:** move the mouse away from that side of the screen and all the panels fade out. Move it back and they fade in. They stay visible while you're typing. You can turn this off with "Hide notes until I hover that side".
- **Glass strength** in the library window controls how see-through the panels are.
- The panels sit **just above the wallpaper and below every app**, and they stay put when you press Win+D.

Your notes are plain text files in `%APPDATA%\LiteWall\notes`, one file per page, and the checklist is in `checklist.txt`. You can back them up or edit them by hand.

To hide either widget, right-click the tray icon and untick **Show clock** or **Show notes and checklist**. The library window has the same options.

## Locked notes

Click the **padlock** in the notes panel's title bar to lock the note you're on. You'll be asked for a password, twice. The note is then encrypted, and the panel shows only a padlock and a password box until you type the password and press Enter.

- **While a note is unlocked** you can read and edit it as normal. Every save is encrypted, so the text never sits on the disk unencrypted.
- **It locks itself again** when you flip to another note, when the panel fades out, when you lock your PC (Win+L), or when you click the padlock. Right-click the padlock on an unlocked note to **change its password** or **remove the password**.
- **To delete a locked note**, unlock it first, then click **−**. The copy kept in `notes\deleted` stays encrypted.
- **If you forget a note's password, that note can't be recovered.** There's no reset or back door; that's what makes the lock worth having.

How it's protected: AES-256 encryption with a key made from your password using PBKDF2-SHA256 (200,000 rounds), plus an HMAC-SHA256 check that refuses wrong passwords and spots a damaged or altered file. A locked note is stored as `notes\note-<n>.locked`.

What it doesn't cover:

- **Anyone using your PC can see a note while you have it unlocked.**
- **When you lock an existing note, its old unencrypted file is deleted.** Deleted files can sometimes be brought back with recovery tools, especially on older hard drives. For anything really sensitive, lock a new, empty note and type it in there.

## Updates

When LiteWall is installed from the project's GitHub releases, it updates itself:

1. Every 6 hours it checks the GitHub repository for a newer version.
2. If there is one, it downloads the setup .exe and checks its SHA-256 fingerprint against the one published with the release. If they don't match, it throws the download away.
3. It installs the update the next time you've been away from the PC for 2 minutes, but not while a game or video is fullscreen. LiteWall closes, updates and reopens in a few seconds. Your wallpaper, notes and settings stay as they were.

A notification appears when an update is ready; click it to install straight away. The tray menu has **Check for updates**, and the library window lets you turn automatic installing off. If something goes wrong, `%APPDATA%\LiteWall\litewall.log` says why, and the downloaded installers are kept in `%LOCALAPPDATA%\LiteWall\updates`.

**Keep your GitHub account safe.** Turn on two-step verification. Anyone who could publish a release there could send an update to your PC.

### Publishing a new version (for whoever maintains the repository)

1. In `LiteWall.cs`, raise the three version lines near the top (for example `1.3.1` → `1.3.2`).
2. Add a `## 1.3.2` section at the top of `CHANGELOG.md`. It becomes the release notes.
3. Commit and push to `main`.

That's all. GitHub Actions (`.github/workflows/release.yml`) sees the new version number, compiles `LiteWall.exe` on Windows, builds the setup `.exe`, and publishes the release with `latest.json`. Every installed copy picks it up within a few hours. Pushes that keep the same version number don't publish anything. **Run workflow** on the Actions tab rebuilds the current version if you ever need to.

## Starting with Windows

Tick **Start with Windows** (tray menu or Options). LiteWall then starts from a **sign-in task**, which runs as soon as you sign in. The usual "start with Windows" list is something Windows deliberately delays, sometimes by a minute or more, while sign-in settles. If your PC doesn't allow LiteWall to create the task (some work PCs don't), it uses the usual list instead.

While it starts, your desktop already shows a **still from your video**: LiteWall sets that picture as your normal Windows wallpaper, and the video takes over on top once it's running. Your original wallpaper comes back when you turn the video wallpaper off, exit LiteWall or uninstall it. To switch this off, untick **Show a still of the video while LiteWall starts** in Options.

## Getting the lowest memory use

- **Re-encode videos to your screen's resolution.** A 4K video on a 1080p screen wastes memory and power. You can shrink one with HandBrake, or with `ffmpeg`:
  `ffmpeg -i in.mp4 -vf scale=1920:-2 -c:v libx264 -crf 22 -an out.mp4`
- **Prefer H.264 MP4s.** Every GPU decodes these in hardware, and they always play without extra codecs.
- **Keep audio off** (it's off by default). When sound is off, LiteWall mutes the stream.
- **Use "Turn off on that monitor"** for screens you don't need a video on. Each monitor runs its own decoder.

## Antivirus / "this file was flagged"

LiteWall has no malware in it — it's a few hundred lines of plain C# you can read in `LiteWall.cs`, and the decoding is done by Windows' own Media Foundation. But small, unsigned programs that do wallpaper tricks can set off a scanner's *heuristic* ("this looks generically suspicious") detection, especially as a downloaded `.exe`. This is a false positive, and there's no way to make any program *guaranteed* never to be flagged.

LiteWall doesn't launch a second program for video (there's no mpv), which removes one common trigger. The installer contains a ready-built `LiteWall.exe`, and the installer itself is a Nullsoft (NSIS) setup program, which some scanners eye more than most. Releases on GitHub are built by GitHub's own servers from the public source, so anyone can see exactly what went into them. If you still see a warning:

1. **Build it yourself** with `build.bat` if you'd rather not run a downloaded program. A file made on your own PC is less likely to be flagged.
2. **Add an exclusion:** Windows Security → Virus & threat protection → Manage settings → Exclusions → Add → Folder → pick `%LOCALAPPDATA%\Programs\LiteWall`, or your build folder.
3. **Report the false positive** so it clears for everyone. For Microsoft Defender, submit the file at <https://www.microsoft.com/en-us/wdsi/filesubmission> and choose "I believe this file is clean."

If you get a blue **SmartScreen** box ("Windows protected your PC") rather than a virus detection, that's a reputation prompt, not a malware flag — click "More info → Run anyway" once and it stops.

## Troubleshooting

**The video doesn't appear, or it covers my icons.**
Windows 11 version 24H2 changed how the desktop layers are arranged. LiteWall detects which layout you have, but you can force it:

1. Exit LiteWall.
2. Open `%APPDATA%\LiteWall\settings.ini` and set `DesktopMode=classic` or `DesktopMode=modern`.
3. Start LiteWall again.

If you're in **modern** mode and the screen stays black, try `ModernLayered=1` — but note the video renderer and layered windows sometimes don't mix, so if that makes it worse, set it back to `0`.

**A video shows a black screen but others play.** It's probably HEVC/H.265 — install "HEVC Video Extensions" from the Microsoft Store, or re-encode that file to H.264 (see the ffmpeg line above). Check `%APPDATA%\LiteWall\litewall.log` for an error line.

**There's a brief flicker each time the video loops.**
LiteWall restarts the clip at the end. For a short clip the seam can be visible. Using a longer clip, or one that's made to loop cleanly, hides it. (If the seam bothers you, tell me — there's a gapless rendering mode I can switch to, at the cost of a bit more code.)

**The video disappears after Explorer crashes or restarts.**
LiteWall reattaches by itself. If it doesn't, right-click the tray icon and choose **Reattach to desktop**.

**The wallpaper lands on the wrong part of the screen with mixed monitor scaling (125%, 150%).**
Right-click the tray icon → **Reattach to desktop**. If that doesn't fix it, tell me your monitor layout.

## How it works (short version)

1. LiteWall sends Explorer's "Progman" window message `0x052C`, which makes Explorer create a layer between the wallpaper and the desktop icons.
2. On Windows 10 and Windows 11 before 24H2 that layer is a "WorkerW" window; on 24H2 and later LiteWall instead goes inside Progman, just below the icon view.
3. It creates one borderless window per monitor inside that layer.
4. For each window it uses **MFPlay** (`MFPCreateMediaPlayer`), part of Media Foundation, which builds a hardware-accelerated decode-and-render pipeline that draws the video into that window. LiteWall talks to it over the normal COM interface to set fit mode, volume, pause/resume, and to loop the clip.

No external files, no child processes — the decoder is Windows' own, called from inside `LiteWall.exe`.

The installer is built with NSIS and installs per-user, so it never needs administrator rights. The source for it is `installer/LiteWall.nsi`.
