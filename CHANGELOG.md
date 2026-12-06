# LumenBox changelog

## Unreleased

- Fixed: starting two users at the same time right after Windows starts could fail on one of them ("a network with this name already exists"), because both tried to create the users' network.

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
