# LumenBox changelog

## 1.3.0 (2026-12-22)

- **Fixed: Windows users couldn't start on recent Windows 11 updates** ([#3](https://github.com/LumenBoxApp/LumenBox/issues/3)). The session closed after about 30 seconds with “session logged off (extended=12)”, because Windows still allowed only one session: recent updates changed the code LumenBox's wrapper looks for, and it did nothing without saying so. It now recognizes the new code, and no longer depends on fixed positions, so it should also stand up better to future updates.
- **Fixed: Steam didn't open after uninstalling LumenBox** if you had Windows users and kept their data. Steam was still being started through LumenBox, which was no longer there.
- **Fixed: uninstalling and keeping the data left users running.** Their Sunshine stayed on and reachable from the network. Uninstalling now shuts every user down and closes their firewall ports (they open again if you reinstall and start the user).
- Uninstalling turns Remote Desktop off again if it was off before LumenBox (for installations from this version on). When the data is deleted, the profile folders of the Windows accounts LumenBox created go too.
- System health and the log now say when concurrent sessions can't work and why: this version of Windows isn't supported yet, or `LumenTermWrap.dll` is missing (for example, removed by an antivirus). Before, System health showed it as active.
- If another TermService wrapper is installed (TermWrap, RDP Wrapper) and Windows still allows only one session, System health offers to use LumenBox's wrapper instead, and the installer replaces it.
- System health and the messages about Windows users are now translated; they were always in English.
- Fixed: the Sunshine apps editor could leave out some apps, and lose them when saving, if one had been saved with an option as text (for example, “run as administrator”).
- Windows users start a little sooner: LumenBox no longer waits for its own session protocol when Windows hasn't loaded it.

## 1.2.0 (2026-12-18)

- **Voice chat from Moonlight in VM users:** the client's microphone now reaches the VM as “Steam Streaming Microphone”, at the right pitch (stereo 48 kHz), at 0 dB and without echo. Desktop sound goes through “Steam Streaming Speakers” while streaming, because the VB-CABLE loopback was silent in these VMs. Both drivers are Valve's and are not bundled: LumenBox takes them from Steam on your PC, so install Steam on the PC for these to work. Existing users get it with “Update”. Needs a Moonlight build that can send the microphone, such as LumenBox's own ([Mau8283/moonlight-qt](https://github.com/Mau8283/moonlight-qt/releases/tag/lumenbox-050bc1c)), which the friend program now installs; the microphone stays off until it is turned on in Moonlight's settings.
- **Windows users without installing anything by hand:** the installer now enables concurrent Windows sessions itself (LumenBox's own TermService wrapper and RDP protocol listener), so you no longer need RDP Wrapper or TermWrap. Uninstalling LumenBox restores Windows' own setting.
- **System health:** a new window checks what Windows users need (concurrent sessions, Sunshine, virtual audio and microphone) and repairs it in one click.
- **Sunshine apps and web UI:** manage the apps Moonlight shows for each Windows user, see each user's Sunshine web password and open its web UI from this PC.
- **Controllers in Windows users:** controllers are isolated the moment they appear, instead of every few seconds, and leftover virtual controllers are cleaned up when the service starts.
- Sunshine runs at high priority in game mode, the Sunshine used by Windows users is kept up to date, and Steam isolation sets its folder permissions correctly.
- Fixed: when the installer couldn't finish its setup, the log it pointed to was sometimes missing (for example when PowerShell stopped before the setup script could write anything). The log now always exists and records the exit code, PowerShell's own output (such as an execution policy or parse error) and where the Inno Setup log is. If Hyper-V can't be enabled, its log is kept in `%TEMP%\LumenBox-setup.log` instead of a folder that is deleted when the installer closes.

## 1.1.0 (2026-12-13)

- **Windows user sessions (no VM required):** when creating a new user you can now choose between a **Windows user** (concurrent Windows session on the host PC with isolated Sunshine, Moonlight port, and no Hyper-V or Windows 11 ISO required) or a **Virtual machine (VM)**.
- **Per-session isolation & controls:** automatic host audio isolation, per-session controller isolation (`DEVPKEY_Device_SessionId`, physical controllers pinned to the PC and ViGEmBus controllers isolated per stream, plus a **Controllers** manager), transparent per-user Steam isolation (`IFEO` + NTFS junctions with 0 GB duplicated games), dynamic native RDP resolution and Per-Monitor V2 DPI scaling matching Moonlight live (`MS-RDPEDISP`, defaulting to 100% 1080p / 125% 2K / 150% 4K with configurable **Display settings**), per-user DXGI **Render Adapter (GPU)** selection, 240+ Hz WDDM display and low-latency NVENC defaults, **Test credentials** for existing accounts, host readiness preflight, session watchdog recovery, Sunshine log viewer, paired Moonlight devices manager, and Windows 11 Home installer support.
- The app tells you when a new version of LumenBox is out: a link under the title and a notice in the tray, checked on GitHub when the app starts and once a day. It only opens the download page; nothing is downloaded or installed on its own. Turn it off in the tray menu (“Check for new versions”).
- Users can live on other drives. When you create a user (also from a template, a copy or a backup), pick the drive for its disk; “More › Move to another drive” moves an existing one (if it is on, it shuts down, moves and starts again). Its disk, snapshots and its part of the game library go to `<drive>:\LumenBox\instances`; the Windows base image, templates and the game library stay in the data folder. The DISK summary shows the free space of every drive with users.
- Fixed: on some PCs “Update” copied a GPU driver package that wasn't the one the PC loads (Windows can report a leftover package), so the GPU kept failing in the user with Code 43 and the “different GPU driver” notice didn't go away. It now also copies the package of the driver the GPU actually uses.

## 1.0.0 (2026-12-07)

First release. Installer: `LumenBox-Setup-1.0.0.exe`. LumenBox is free software under the GPL-3.0.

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
- **Local cursor:** the friend's Moonlight draws the host's cursor itself, so the mouse moves instantly even with 60–70 ms of internet lag. It switches to game mode (relative mouse) by itself while a game captures the cursor, and back on the desktop. Ctrl+Alt+Shift+A keeps the current mode and Ctrl+Alt+Shift+M switches to the other one. Ported from the work of [jtsorlinis](https://github.com/jtsorlinis) to LumenBox's Sunshine and Moonlight builds.
- **Adaptive bitrate:** while the friend's connection loses packets or its latency grows, their Moonlight asks the user's Sunshine for less bitrate (NVENC changes it on the fly, without a keyframe), and climbs back to the chosen bitrate (10 Mbps by default) when the network recovers. The change of a running encoder's bitrate comes from [NahuelMosse](https://github.com/NahuelMosse)'s work.
- Official Moonlight clients keep working as before: the host draws the cursor into the video unless every connected client draws it itself, and keeps the bitrate the client chose. LumenBox's Moonlight also works with any other Sunshine, without these two features.
- The friend program uses the language of their Windows.
- Also: MoonlightWeb support (play from the browser) with a temporary public link through a Cloudflare quick tunnel.

### Limits

- Needs Windows 11 Pro, Education or Enterprise with Hyper-V, and an NVIDIA GPU.
- The local cursor and adaptive bitrate need LumenBox's Moonlight (the one the friend program installs). Adaptive bitrate needs NVENC, which every LumenBox user has.
- The GPU can't be limited per user: GPU-PV shares the whole GPU without quotas. “Who is playing” can't show the client's IP or ping: Sunshine doesn't give them.
- The installer has no Simplified Chinese: Inno Setup does not ship that translation. The app, the friend program and the website do have it.
- “LumenBox Friend.exe” is not signed yet, so SmartScreen warns the first time.
