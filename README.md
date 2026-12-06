<p align="center"><img src="assets/logo.png" width="120" alt="LumenBox"></p>

<h1 align="center">LumenBox</h1>
<p align="center"><b>One PC. A Windows for every player.</b></p>

<p align="center">English · Español · Português · Français · Deutsch · Русский · 简体中文</p>

LumenBox turns a Windows 11 PC into several independent computers to play at the same time over **Moonlight**.

Each user is their own fully isolated Windows, in a lightweight virtual machine (HCS, the technology behind WSL2 and Windows Sandbox). They all share the NVIDIA graphics card through **GPU-PV**, and each one has its own virtual screen, audio, controllers and Sunshine server with NVENC.

## What it does

- **Isolated users:** each user has their own Windows, games and accounts. It starts, shuts down and restarts without affecting the others.
- **Shared GPU:** the graphics card has full acceleration in every user and streams in H.264, HEVC or AV1.
- **The Moonlight you know:** each user has its own address and PIN pairing. Resolution and FPS adapt to the client.
- **The app and the service:**
  - A desktop app (WPF, .NET 10) with a live thumbnail and the CPU, GPU, RAM and disk use of each user.
  - A Windows service that shuts the users down cleanly when the PC shuts down and starts the ones marked “Start with Windows”.
- **Play with friends from their home:**
  - “Play with friends” installs Cloudflare WARP inside that user (never on the PC) and creates a `.zip` for your friend, with the “LumenBox Friend” program and their invitation (`.lumenbox`).
  - That program installs WARP and Moonlight on their PC and pairs by itself, with no ports to open and no PIN to type. Inviting someone who was already paired again also works.
  - No Cloudflare account is needed: a broker (`broker\`) gives each PC its own isolated group in a shared Zero Trust network. “Remove access” takes the friend out of that network.
  - If you prefer your own Zero Trust organization, you set it up once from the same window (or with `Set-LumenBoxWarp`).
- **Snapshots, templates, copies and backups:** go back to how a user was, create ready-made users from a template, copy a user, or take it to another PC.
- **Shared game library:** install a game once and every user you choose has it on G:.
- **Who is playing:** the app, resolution and FPS of each stream, and a button to disconnect it. Usage graphs for the last hours.
- **On demand:** “Wake PC” in Moonlight starts a user that is off, and users can shut down by themselves when nobody plays. CPU limit and priority per user.
- **Web panel:** start, shut down and restart users from the phone's browser, at home or through a temporary public link.
- **Names you like:** change each user's display name with the pencil on its card, without touching its pairing.
- **Rescue mode:** mouse, keyboard and Ctrl+Alt+Del inside the user even if Moonlight won't connect.
- **One-click update:** when the PC's NVIDIA driver changes or there are new guest files.
- **7 languages:** English (default), Español, Português, Français, Deutsch, Русский and 简体中文. Change it with the language button at the top of the app. The friend program uses the language of their Windows.

## Requirements

| | |
|---|---|
| System | Windows 11 Pro, Enterprise or Education, x64. Home does not have Hyper-V. |
| Graphics | NVIDIA with GPU-PV support |
| CPU | Virtualization enabled in the BIOS |
| RAM | 16 GB minimum, 32 GB recommended |
| Windows for the users | Official Windows 11 ISO |

## Installation

1. Download `LumenBox-Setup-x.y.z.exe` from [Releases](../../releases). The installer turns on Hyper-V if needed.
2. In the app, click **Prepare this PC** and choose the Windows 11 ISO. The base image is created, only once.
3. Click **New user**. The first start takes about 5 minutes.
4. In Moonlight, add the user's address and type the PIN in **Pair**.

## Layout

| Folder | Contents |
|---|---|
| `LumenBox\` | PowerShell module, the engine: HCS VMs, NAT network, GPU-PV and disks. `guest\` holds what gets installed inside each user. See [LumenBox/README.md](LumenBox/README.md). |
| `src\LumenBox.Service` | Windows service (LocalSystem). Talks to the app over the `LumenBox` named pipe. |
| `src\LumenBox.App` | WPF app with a tray icon. |
| `src\LumenBox.Core` | Shared protocol, probes and translations. |
| `src\LumenBox.Invite` | The “LumenBox Friend” program (.NET Framework 4, compiled with the csc that ships with Windows). |
| `i18n\` | Translation catalogs: the English text is the key (`<code>.json` for the app, `friend\<code>.json` for the friend program). |
| `broker\` | Cloudflare Worker that manages the friends' groups. |
| `installer\` | Inno Setup and setup scripts. |
| `tools\` | `Build-Installer.ps1` and utilities. |
| `docs\` | Project website (GitHub Pages); its translations are in `docs\i18n\`. |

## Translations

The app, the service messages, the friend program, the installer and the website are translated. English is always the source:

- **App:** `i18n\<code>.json` maps each English text to its translation. A missing entry shows the English text. The service and the PowerShell module always answer in English, and the app translates their messages with the same catalog (including `{0}`-style patterns).
- **Friend program:** `i18n\friend\<code>.json`, embedded in the .exe.
- **Website:** `docs\i18n\<code>.json`, with keys that match the `data-i18n` attributes of `docs\index.html`.
- **Installer:** `[CustomMessages]` in `installer\LumenBox.iss`.

To add a language, copy an existing catalog (for example `i18n\de.json`, plus `i18n\friend\de.json` and `docs\i18n\de.json`), translate the values and add the code to `L.Languages` (`src\LumenBox.Core\L.cs`) and to the website's selector.

## Building

You need the .NET 10 SDK and Inno Setup 6.

```powershell
powershell -ExecutionPolicy Bypass -File tools\Build-Installer.ps1
```

The installer ends up in `out\`.

The third-party drivers and programs installed inside each user (`payload\`) are not in the repository: Sunshine, the virtual display, VB-CABLE and ViGEmBus. See [installer/THIRD-PARTY.txt](installer/THIRD-PARTY.txt) for where each one comes from and its license.

## Credits

- [Moonlight-Web](https://github.com/linckosz/moonlight-web) by linckosz: the web panel that lets friends play from a browser (phones, tablets, TVs) without installing Moonlight. LumenBox adds each user to it with one click.
- [Sunshine](https://github.com/LizardByte/Sunshine), the streaming host inside each user, and [Moonlight](https://moonlight-stream.org), the client.
- The friend program installs [a build of Moonlight](https://github.com/Mau8283/moonlight-qt) that includes linckosz's [video super resolution](https://github.com/moonlight-stream/moonlight-qt/pull/1557): a lower-resolution stream looks sharper on the friend's screen, which helps on slow connections. It is pinned by SHA-256 in `src\LumenBox.Invite\Invite.cs` (`MoonlightZipUrl`, `MoonlightZipSha256`).
- The rest of the third-party components are listed in [installer/THIRD-PARTY.txt](installer/THIRD-PARTY.txt).

## Support

LumenBox is free and open source, made in my spare time. If it's useful to you, you can [buy me a coffee ☕](https://buymeacoffee.com/mau8283): it pays for test hardware, code signing and time for new features.

[![Buy Me a Coffee](https://img.shields.io/badge/Buy%20me%20a%20coffee-FFDD00?style=for-the-badge&logo=buymeacoffee&logoColor=black)](https://buymeacoffee.com/mau8283)

## License

[MIT](LICENSE). Third-party components keep their own licenses.

LumenBox is an independent project: Moonlight, Sunshine, NVIDIA, Windows and Hyper-V are trademarks of their owners.
