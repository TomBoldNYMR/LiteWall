# LiteWall changes

Each release's notes on GitHub come from its section here.

## 1.12.0
- Short clips: the first time a clip under 20 seconds plays, LiteWall offers to make a longer copy that plays it several times in a row (about a minute). The video and sound are copied as they are, so the quality is identical; a progress bar shows how far along it is. The copy appears in your library next to the original, so you can switch between them. Say No and LiteWall won't ask about that clip again.
- You can make a longer copy any time: right-click a video in the library, or use the tray menu, and choose "Make a longer looping copy...".
- New option for the C++ player: "Smooth looping: only load the second decoder near the restart (less memory)". It saves about 90 MB most of the time and still loops without a stutter.
- With sound off, the C++ player no longer prepares sound at all.

## 1.11.0
- C++ player: fixed it giving up straight away (it tried to draw before the first frame was ready).
- C++ player: can now draw the video the same way Windows' own video renderer does (Direct3D 9), for desktops where the newer ways show a still picture.
- New tray menu item "Find the best way to show the video...": tries each way of drawing for 8 seconds and asks whether the video moved, then remembers the one that works.

## 1.10.0
- New: a C++ video player (LiteWallPlayer.exe), the first part of rewriting LiteWall in C++. Try it under Options > General > "Use the new C++ video player". It plays your wallpaper with the shared decoder and smooth looping, using less memory and CPU than the player inside LiteWall.
- If the C++ player has a problem, LiteWall notices within seconds and plays the video itself again, so the wallpaper keeps going. Nothing to reinstall either way.
- The log shows the C++ player's memory alongside LiteWall's.

## 1.9.0
- Smooth looping: the video no longer stutters when it starts again. A second decoder waits at the start of the video and takes over on the exact frame the first one finishes, while the first rewinds out of sight. (This needs "Decode each video once for all screens", which is on by default.)
- The log records how many loops were seamless and the longest pause between frames.

## 1.8.1
- Fixes the wallpaper showing a still picture instead of playing on some Windows 11 desktops (those where LiteWall uses a "layered" window). The shared decoder now draws into those windows in a way they update properly.
- Screens of the same size now share one scaled picture, so the video is scaled once instead of once per screen.
- The log now also records how many frames the shared decoder has shown.

## 1.8.0
- Much lighter on more than one screen: LiteWall now decodes each video once and shows it on every screen that uses it, instead of decoding it once per screen. Sound plays once too.
- If your graphics driver can't do this, LiteWall goes back to one player per screen by itself. You can also turn it off under Options > General > "Decode each video once for all screens".
- "Stretch" still uses one player per screen.

## 1.7.0
- Much lighter on big videos. When a video is bigger than your screens (for example 4K on 1080p monitors), LiteWall offers once to make a lighter copy sized to your screens. It looks the same but uses far less memory, disk and CPU. Your original file is never changed.
- Right-click a video in the library to "Optimise for my screens" or go back to "Use the original file".
- While a copy is being made, the tray icon shows its progress.

## 1.6.2

- LiteWall's log now records how much memory and disk it's using every few minutes, plus each video's resolution and bitrate, to track down why it can use more resources than it should. Nothing leaves your PC; it's the same local log file as before.

## 1.6.1

- **Starts much sooner after you sign in.** Windows deliberately holds back "start with Windows" apps until sign-in settles, which can take a minute or more. LiteWall now starts from a sign-in task instead, which runs straight away. (On PCs where that isn't allowed, it falls back to the old way.)
- **Your desktop looks right from the moment you sign in.** LiteWall sets a still from your video as your normal Windows wallpaper, so there's no plain wallpaper while it starts; the video then takes over on top. Turning the wallpaper off, exiting LiteWall or uninstalling puts your original wallpaper back. You can switch this off in Options.
- Refreshing the wallpaper no longer overwrites different wallpapers on different monitors.

## 1.6.0

- **A new library window.** Your videos now show as a dark gallery of preview pictures; click one to make it your wallpaper. The one playing is outlined in cyan, and hovering shows its name.
- **Top bar:** Import, Folder, Search, Sort (name or date added), Refresh, Random and Options.
- **Bottom bar:** choose the monitor, the fit (Fill / Fit / Stretch), sound on or off, Stop and Pause.
- **Right-click a video** to set it on a particular monitor, show it in its folder, remove it, or **Edit settings**: give it a name, and set its own fit, crop focus (which part stays in view when Fill crops), playback speed (0.25x to 2x), sound and volume.
- All other settings moved into the **Options** window.

## 1.5.4

- **Updates now ask first with a Yes/No box** showing what's new, instead of a notification you had to click. Yes installs straight away; No asks again next time LiteWall starts.
- The question waits while a game or fullscreen video is in front.
- After an update, a notification confirms it installed successfully.

## 1.5.3

- **Updates work even if LiteWall was installed in a protected folder** such as C:\Program Files. Those folders need administrator rights to change, so a silent update can't replace LiteWall there. LiteWall now moves itself to your personal programs folder (`%LOCALAPPDATA%\Programs\LiteWall`) instead.
- The installer won't let you pick a folder it couldn't update later.
- If an update ever fails, LiteWall tells you and offers the download, instead of trying again every few minutes.
- After an update you get a notification; click it to see what's new.

## 1.5.2

- **The notes and checklist panels no longer overlap.** Dragging one into the other stops it at a small, even gap, and you can keep sliding it along the edge. Resizing stops at the other panel too.
- A gentle snap lines the panels' edges up and evens out the gap when you bring them close.
- If a saved layout had them overlapping, the checklist is moved under the notes.

## 1.5.1

- **Fixed: "Windows cannot find ...LiteWall.exe" after an update** when LiteWall is installed somewhere other than the default folder. Updates now install into the folder LiteWall is running from, and the installer restarts it from there.
- Notes (including unlocked locked notes) are saved before an update starts.

## 1.5.0

- **Locked notes.** The padlock in the notes panel locks the current note with a password (AES-256). A locked note shows only a password box until you unlock it, and it locks itself again when you flip notes, when the panel fades, or when you lock your PC. Right-click the padlock to change or remove the password. If you forget the password, the note can't be recovered.
- **− deletes the note you're on** (it replaces the × button). Locked notes need unlocking before they can be deleted.

## 1.4.1

- **Fixed: automatic updates didn't turn on.** 1.3.1 and 1.4.0 were built without the GitHub address they check for updates, so they said "Updates aren't set up yet". Install this version once by hand; it updates itself from then on.
- Releases are now checked before publishing and are refused if that address is missing, and the installer also records it as a backup.

## 1.4.0

- **All your notes in one panel.** Instead of a separate panel per note, there's now one notes panel with ‹ and › arrows on its sides to flip between notes. The title shows which note you're on (for example NOTES 2 / 4).
- **+** adds a new note and jumps to it; **×** deletes the note you're looking at (with a copy kept in `notes\deleted`).
- Ctrl+Page Up / Ctrl+Page Down also flip between notes while you're typing.
- The panel reopens on the note you last had open. Your existing notes all carry over as pages.

## 1.3.1

- Releases are now compiled on Windows with the same Microsoft compiler that `build.bat` uses, to fix 1.3.0 closing a few seconds after it started.
- If anything ever goes wrong, LiteWall now writes the full details to `%APPDATA%\LiteWall\litewall.log` instead of closing silently.
- The × on sticky notes now shows correctly on every PC.

## 1.3.0

- **Multiple sticky notes.** Every note has **+** (new note) and **×** (delete) in its title bar. Drag a note by its title; drag its right or bottom edge to resize. Deleted notes are kept in `notes\deleted`.
- **Installer (setup .exe).** Installs for your Windows account only (no admin prompt) into `%LOCALAPPDATA%\Programs\LiteWall`, with a Start menu shortcut. Uninstall from Settings → Apps.
- **Automatic updates.** LiteWall checks this GitHub repository every 6 hours. When there's a newer version, it downloads the installer, checks its fingerprint (SHA-256), and installs it the next time you step away from the PC for 2 minutes. You can also install it straight away from the tray menu.
- WebM files can be imported again.
- The app now has its own icon.
