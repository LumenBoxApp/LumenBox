# LumenBox changelog

## Unreleased

- LumenBox is now licensed under the GPL-3.0 (before, MIT).

### Play with friends from their home

- **Local cursor:** the friend's Moonlight draws the host's cursor itself, so the mouse moves instantly even with 60–70 ms of internet lag. It switches to game mode (relative mouse) by itself while a game captures the cursor, and back on the desktop. Ctrl+Alt+Shift+A keeps the current mode and Ctrl+Alt+Shift+M switches to the other one. Ported from the work of [jtsorlinis](https://github.com/jtsorlinis) to LumenBox's Sunshine and Moonlight builds.
- **Adaptive bitrate:** while the friend's connection loses packets or its latency grows, their Moonlight asks the user's Sunshine for less bitrate (NVENC changes it on the fly, without a keyframe), and climbs back to the chosen bitrate (10 Mbps by default) when the network recovers. The change of a running encoder's bitrate comes from [NahuelMosse](https://github.com/NahuelMosse)'s work.
- Official Moonlight clients keep working as before: the host draws the cursor into the video unless every connected client draws it itself, and keeps the bitrate the client chose. LumenBox's Moonlight also works with any other Sunshine, without these two features.
- “Update” on an existing user installs the new Sunshine at its next start (guest revision 5); configuration, credentials and paired clients stay.

### Fixes

- Web panel: the limit of wrong passwords can no longer be bypassed by sending many sign-ins at once, and a sign-in request can't make the service read an unlimited amount of data.
- Invitation links: a broker can now be limited to handing out the published friend program (`FRIEND_EXE_SHA256`), so nobody can use its invitation page to share another program.
- Uninstalling with “delete the data” only removes what LumenBox created, even if the data folder also holds other things (or is a drive's root). A data folder with accents or an apostrophe in its path is found correctly.
- Web panel: wrong passwords from the public link can no longer lock the owner out at home, and no request body is read beyond 2 KB.
- Friend program: it checks and installs WARP and Moonlight from a folder only administrators can write; it stops with a clear message when the UAC prompt was approved with another account's password (everything would have been set up in that account); and it rejects invitations with malformed tokens.
- Updating Sunshine in a user no longer repeats at every start after a forced reinstall.

## 1.0.0 (2026-12-06)

First release. Installer: `LumenBox-Setup-1.0.0.exe`.

### Isolated users

- **Each user is its own lightweight VM** (Host Compute Service, like WSL2 or Windows Sandbox), created from a Windows base image (the Zygote) that the app builds from the official Windows 11 ISO the first time.
- **Shared GPU through GPU-PV**, with NVENC for H.264, HEVC and AV1. RAM is used on demand, and “Free RAM” gives back to the PC what a user no longer uses.
- **Sunshine inside each user** with a virtual display (MttVDD) that follows the resolution and refresh rate of the Moonlight client, virtual audio (VB-CABLE) and virtual controllers (ViGEmBus).
- **One port per user** on the PC's address: add the PC in Moonlight and pair it with the PIN from the app.
- Clean shutdown of every user when Windows shuts down, and “Start with Windows” per user.
- Disk size, port, RAM and CPUs can be changed from the app. “Update” brings a user's LumenBox files and GPU driver up to date with the PC.

### Managing users

- **Snapshots** (“More” → “Snapshots”): save how a user's Windows is now and go back to it later, optionally saving the current state first. Up to 20 per user; each one only takes what changed since the previous one.
- **Templates and copies:** save a user as a template (“More” → “Save as template”) and create ready-made users from it with “New user”, or make a full copy of a user (“More” → “Make a copy”). Every new user gets its own network, computer name and Sunshine.
- **Backups:** “More” → “Back up” saves a user in a folder, and “New user” → “Restore a backup” brings it back. A normal backup only takes what differs from this PC's Windows base; a “portable” one carries the whole Windows (protected with a password) to restore it on another PC.
- **Shared game library:** one disk only for games that the users you choose see as G:. Install a game once (“Install games in the library”) and every one of them has it, without taking the space again.
- **CPU limit and priority** per user.
- **Start on demand and shut down when idle:** “Wake PC” in Moonlight starts a user that is off (Wake-on-LAN, UDP 9 and 47009), and a user can shut down by itself after some minutes without anyone playing.
- **Game mode:** while someone plays, Windows Update is paused inside that user and its VM gets a bit more CPU priority on the PC.

### The app

- Windows service with the permissions + a tray app without them, talking over a named pipe.
- One wide card per user: its live screen and Moonlight address, CPU, GPU, RAM and disk, and its actions.
- **Who is playing:** each card shows the app, resolution, FPS and since when, and “Disconnect” ends the session (it restarts that user's Sunshine).
- **Usage graphs:** CPU, GPU and RAM of each user for the last 6 hours, and when someone was playing.
- **Web panel:** see your users and start, shut down or restart them from the phone's browser, with a password. At home with the PC's address, and from outside with a temporary Cloudflare link (no ports to open).
- **Rescue mode:** the user's screen with mouse and keyboard (Ctrl+Alt+Del included), without Sunshine, plus fixes through WinRM (restart Sunshine, sign out, restart Windows, close processes).
- Log of every action, with search and live follow.
- **7 languages:** English (default), Español, Português, Français, Deutsch, Русский and 简体中文. The choice is saved in `%APPDATA%\LumenBox\language.txt`.

### Play with friends from their home

- **No Cloudflare account for anyone.** Cloudflare WARP runs inside the user (never on the PC), and a broker (`broker\worker.js`, a Cloudflare Worker) gives each PC its own isolated group: only that PC's users and their paired friends see each other.
- **Invitations are a .zip** with “LumenBox Friend.exe” (always the same program, so it can be signed) and the invitation in a `.lumenbox` file. On the friend's PC it installs WARP and Moonlight, joins the group and pairs by itself, and leaves a “Play on <user>” shortcut.
- **Moonlight tuned for playing over the internet:** the friend program installs a Moonlight build with video super resolution (checked by its SHA-256) and sets 10 Mbps, V-Sync off and system shortcuts captured in full screen. When it finishes, it deletes the downloaded installer and leaves only the shortcut, with Moonlight's icon. On the PC running LumenBox it doesn't touch WARP.
- **Invitation links:** an invitation can also be a link and a QR code that downloads the same .zip from the broker (when the broker offers links; if not, you send the .zip).
- **“Remove access”** unpairs the friend's Moonlight, takes their PC out of the group and deletes the link.
- The friend program uses the language of their Windows.
- Also: MoonlightWeb support (play from the browser) with a temporary public link through a Cloudflare quick tunnel.

### Limits

- Needs Windows 11 Pro, Education or Enterprise with Hyper-V, and an NVIDIA GPU.
- The GPU can't be limited per user: GPU-PV shares the whole GPU without quotas. “Who is playing” can't show the client's IP or ping: Sunshine doesn't give them.
- The installer has no Simplified Chinese: Inno Setup does not ship that translation. The app, the friend program and the website do have it.
- “LumenBox Friend.exe” is not signed yet, so SmartScreen warns the first time.
