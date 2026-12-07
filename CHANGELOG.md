# LiteWall changes

Each release's notes on GitHub come from its section here.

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
