# LumenBox changelog

## Unreleased

### New

- **Snapshots** (“More” → “Snapshots”): save how a user's Windows is now and go back to it later, optionally saving the current state first. Up to 20 per user; each one only takes what changed since the previous one.
- **Templates and copies:** save a user as a template (“More” → “Save as template”) and create ready-made users from it with “New user”, or make a full copy of a user (“More” → “Make a copy”). Every new user gets its own network, computer name and Sunshine.
- **Backups:** “More” → “Back up” saves a user in a folder, and “New user” → “Restore a backup” brings it back. A normal backup only takes what differs from this PC's Windows base; a “portable” one carries the whole Windows (protected with a password) to restore it on another PC.
- **Shared game library:** one disk only for games that the users you choose see as G:. Install a game once (“Install games in the library”) and every one of them has it, without taking the space again.
- **CPU limit and priority** per user. The GPU can't be limited per user: GPU-PV shares the whole GPU without quotas.
- **Who is playing:** each card shows the app, resolution, FPS and since when, and “Disconnect” ends the session (it restarts that user's Sunshine).
- **Start on demand and shut down when idle:** “Wake PC” in Moonlight starts a user that is off (Wake-on-LAN, UDP 9 and 47009), and a user can shut down by itself after some minutes without anyone playing.
- **Invitation links:** besides the .zip, an invitation is now also a link and a QR code that downloads the same .zip from the broker. “Remove access” also deletes the link.
- **Web panel:** see your users and start, shut down or restart them from the phone's browser, with a password. At home with the PC's address, and from outside with a temporary Cloudflare link (no ports to open).
- **Usage graphs:** CPU, GPU and RAM of each user for the last 6 hours, and when someone was playing.
- **Game mode:** while someone plays, Windows Update is paused inside that user and its VM gets a bit more CPU priority on the PC.

### Changed

- **New layout for the user cards:** each user is now one wide card with its screen and Moonlight address on the left and its usage, details and actions on the right, so everything fits without scrolling. Usage is shown as a 2 × 2 grid, notices take the full width at the bottom, and buttons fade in on hover.
- The website has a “What's new” section and new questions about limits, the web panel and backups.

### Fixed

- Starting two users at the same time right after Windows starts could fail on one of them ("a network with this name already exists"), because both tried to create the users' network.

## 1.0.0 (2026-12-06)

First release. Installer: `LumenBox-Setup-1.0.0.exe`.

### Isolated users

- **Each user is its own lightweight VM** (Host Compute Service, like WSL2 or Windows Sandbox), created from a Windows base image (the Zygote) that the app builds from the official Windows 11 ISO the first time.
- **Shared GPU through GPU-PV**, with NVENC for H.264, HEVC and AV1. RAM is used on demand, and “Free RAM” gives back to the PC what a user no longer uses.
- **Sunshine inside each user** with a virtual display (MttVDD) that follows the resolution and refresh rate of the Moonlight client, virtual audio (VB-CABLE) and virtual controllers (ViGEmBus).
- **One port per user** on the PC's address: add the PC in Moonlight and pair it with the PIN from the app.
- Clean shutdown of every user when Windows shuts down, and “Start with Windows” per user.
- Disk size, port, RAM and CPUs can be changed from the app. “Update” brings a user's LumenBox files and GPU driver up to date with the PC.

### The app

- Windows service with the permissions + a tray app without them, talking over a named pipe.
- Live state of each user: CPU, GPU, RAM and disk, and a live thumbnail of its screen.
- **Rescue mode:** the user's screen with mouse and keyboard (Ctrl+Alt+Del included), without Sunshine, plus fixes through WinRM (restart Sunshine, sign out, restart Windows, close processes).
- Log of every action, with search and live follow.
- **7 languages:** English (default), Español, Português, Français, Deutsch, Русский and 简体中文. The choice is saved in `%APPDATA%\LumenBox\language.txt`.

### Play with friends from their home

- **No Cloudflare account for anyone.** Cloudflare WARP runs inside the user (never on the PC), and a broker (`broker\worker.js`, a Cloudflare Worker) gives each PC its own isolated group: only that PC's users and their paired friends see each other.
- **Invitations are a .zip** with “LumenBox Friend.exe” (always the same program, so it can be signed) and the invitation in a `.lumenbox` file. On the friend's PC it installs WARP and Moonlight, joins the group and pairs by itself, and leaves a “Play on <user>” shortcut.
- **“Remove access”** unpairs the friend's Moonlight and takes their PC out of the group.
- The friend program uses the language of their Windows.
- Also: MoonlightWeb support (play from the browser) with a temporary public link through a Cloudflare quick tunnel.

### Limits

- Needs Windows 11 Pro, Education or Enterprise with Hyper-V, and an NVIDIA GPU.
- The installer has no Simplified Chinese: Inno Setup does not ship that translation. The app, the friend program and the website do have it.
- “LumenBox Friend.exe” is not signed yet, so SmartScreen warns the first time.
