<p align="center">
  <img src="assets/readme/banner.png" width="900" alt="LumenBox: one PC, a Windows for every player">
</p>

<p align="center">
  <a href="https://github.com/LumenBoxApp/LumenBox/releases/latest"><img src="assets/readme/download.svg" width="260" alt="Download for Windows"></a>
</p>

<p align="center">
  <a href="https://github.com/LumenBoxApp/LumenBox/releases/latest"><img src="https://img.shields.io/github/v/release/LumenBoxApp/LumenBox?style=flat-square&color=8B5CF6&label=release" alt="Latest release"></a>
  <a href="https://github.com/LumenBoxApp/LumenBox/releases"><img src="https://img.shields.io/github/downloads/LumenBoxApp/LumenBox/total?style=flat-square&color=1EE8FF" alt="Downloads"></a>
  <img src="https://img.shields.io/badge/Windows%2011-Pro%20%C2%B7%20Enterprise%20%C2%B7%20Education-0078D4?style=flat-square&logo=windows11&logoColor=white" alt="Windows 11">
  <img src="https://img.shields.io/badge/GPU-NVIDIA-76B900?style=flat-square&logo=nvidia&logoColor=white" alt="NVIDIA">
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-GPL--3.0-555?style=flat-square" alt="GPL-3.0 license"></a>
</p>

<p align="center">
  <a href="https://lumenboxapp.github.io/"><b>Website</b></a> ·
  <a href="#-how-it-works"><b>How it works</b></a> ·
  <a href="#-play-with-friends"><b>Play with friends</b></a> ·
  <a href="CHANGELOG.md"><b>Changelog</b></a> ·
  <a href="https://buymeacoffee.com/mau8283"><b>☕ Support</b></a>
</p>

<p align="center">
  <b>Turn one Windows 11 PC into several gaming PCs.</b><br>
  Every player gets their own isolated Windows, sharing your NVIDIA card, and plays over <b>Moonlight</b> from the TV, a laptop, a phone or a Steam Deck.
</p>

<p align="center">
  <img src="assets/readme/app-hero.png" width="760" alt="The LumenBox app with three users">
  <br><sub>One card per user: live screen, CPU, GPU and RAM, and who is playing.</sub>
</p>

## ✨ What you get

<table>
  <tr>
    <td width="33%" valign="top">
      <h4>🛡️ Real isolation</h4>
      Each user is its own lightweight VM (the technology behind WSL2 and Windows Sandbox). Separate games, accounts and files.
    </td>
    <td width="33%" valign="top">
      <h4>🎮 One GPU for everyone</h4>
      GPU-PV shares the whole NVIDIA card, with NVENC streaming in H.264, HEVC or AV1.
    </td>
    <td width="33%" valign="top">
      <h4>🌙 The Moonlight you know</h4>
      Each user has its own address and PIN. Resolution and FPS follow each screen, even 1440p at 240 Hz.
    </td>
  </tr>
  <tr>
    <td width="33%" valign="top">
      <h4>🌍 Play with friends</h4>
      Send a .zip, a link or a QR. Your friend's PC sets itself up: no ports, no accounts.
    </td>
    <td width="33%" valign="top">
      <h4>📸 Snapshots & backups</h4>
      Go back in time, clone users from templates, or carry one to another PC.
    </td>
    <td width="33%" valign="top">
      <h4>📚 Shared game library</h4>
      Install a game once and every user you pick sees it on G:.
    </td>
  </tr>
</table>

<p align="center">
  <img src="assets/readme/app-section.png" width="560" alt="A user card in LumenBox">
</p>

## 🚀 How it works

<p align="center">
  <img src="assets/readme/how.png" width="880" alt="Prepare the PC, create a user, connect with Moonlight">
</p>

1. **Download** the installer from [Releases](https://github.com/LumenBoxApp/LumenBox/releases/latest). It turns on Hyper-V if needed.
2. Click **Set up this PC** and pick the official Windows 11 ISO. Only once.
3. Click **New user**, then add its address in Moonlight and type the PIN in **Pair**.

## 🌍 Play with friends

<p align="center">
  <img src="assets/readme/friends-net.png" width="880" alt="Your PC and your friend's PC meet in a private Cloudflare group">
</p>
<p align="center">
  <img src="assets/readme/friends-steps.png" width="880" alt="Turn on from outside, invite your friend, your friend opens it">
</p>

The friend program installs WARP and a Moonlight build with **video super resolution** (sharper image on slow connections) and a **local cursor** (the mouse moves instantly even with internet lag, and switches to game mode by itself when a game captures it) and **adaptive bitrate** (it lowers the quality for a moment instead of freezing when the connection struggles), pairs by itself and leaves a “Play on …” shortcut. Nothing runs on your own PC: WARP lives inside that user.

## 🧰 And much more

<p align="center">
  <img src="assets/readme/new.png" width="880" alt="Web panel, templates, game library, snapshots, backups, CPU limits, who is playing, start on demand, usage graphs, game mode, invitation links">
</p>

<p align="center">
  <img src="assets/readme/uses.png" width="880" alt="Family and shared flats, game nights, homelab and testing">
</p>

## 📋 Requirements

| | |
|---|---|
| 🪟 System | Windows 11 Pro, Enterprise or Education, x64 (Home has no Hyper-V) |
| 🎮 Graphics | NVIDIA with GPU-PV support |
| ⚙️ CPU | Virtualization enabled in the BIOS |
| 🧠 RAM | 16 GB minimum, 32 GB recommended |
| 💿 Users' Windows | Official Windows 11 ISO |

🌐 **7 languages:** English, Español, Português, Français, Deutsch, Русский, 简体中文.

## 🧪 First release: help test it

LumenBox 1.0 is new, so every report helps. Things worth knowing first:

- **Windows SmartScreen warns** the first time you run the installer and the friend program, because they aren't code-signed yet (signing is [on its way](#-code-signing-policy)). Click **More info → Run anyway**.
- **The first user takes about 5 minutes** to be ready, and restarts twice by itself during the next few minutes. After that a user starts in under a minute.
- **Found a bug?** [Open an issue](https://github.com/LumenBoxApp/LumenBox/issues/new/choose) with your Windows build, GPU and driver, and the log of the action that failed (in the data folder, `logs\<user>\`).
- **Questions, setups and results** go to [Discussions](https://github.com/LumenBoxApp/LumenBox/discussions).

<details>
<summary><b>📁 Project layout</b></summary>

| Folder | Contents |
|---|---|
| `LumenBox\` | PowerShell module, the engine: HCS VMs, NAT network, GPU-PV and disks. `guest\` holds what gets installed inside each user. See [LumenBox/README.md](LumenBox/README.md). |
| `src\LumenBox.Service` | Windows service (LocalSystem). Talks to the app over the `LumenBox` named pipe. |
| `src\LumenBox.App` | WPF app (.NET 10) with a tray icon. |
| `src\LumenBox.Core` | Shared protocol, probes and translations. |
| `src\LumenBox.Invite` | The “LumenBox Friend” program (.NET Framework 4, compiled with the csc that ships with Windows). |
| `i18n\` | Translation catalogs: the English text is the key (`<code>.json` for the app, `friend\<code>.json` for the friend program). |
| `broker\` | Cloudflare Worker that gives each PC its own isolated group, so nobody needs a Cloudflare account. |
| `installer\` | Inno Setup and setup scripts. |
| `tools\` | `Build-Installer.ps1` and utilities. |
| `docs\` | Project website (GitHub Pages); its translations are in `docs\i18n\`. |

</details>

<details>
<summary><b>🌐 Translations</b></summary>

English is always the source:

- **App:** `i18n\<code>.json` maps each English text to its translation. A missing entry shows the English text. The service and the PowerShell module answer in English, and the app translates their messages with the same catalog (including `{0}`-style patterns).
- **Friend program:** `i18n\friend\<code>.json`, embedded in the .exe. It uses the language of the friend's Windows.
- **Website:** `docs\i18n\<code>.json`, with keys that match the `data-i18n` attributes of `docs\index.html`.
- **Installer:** `[CustomMessages]` in `installer\LumenBox.iss`.

To add a language, copy an existing catalog (for example `i18n\de.json`, plus `i18n\friend\de.json` and `docs\i18n\de.json`), translate the values and add the code to `L.Languages` (`src\LumenBox.Core\L.cs`) and to the website's selector.

</details>

<details>
<summary><b>🔨 Building</b></summary>

You need the .NET 10 SDK and Inno Setup 6.

```powershell
powershell -ExecutionPolicy Bypass -File tools\Build-Installer.ps1
```

The installer ends up in `out\`.

The third-party drivers and programs installed inside each user (`payload\`) are not in the repository: Sunshine, the virtual display, VB-CABLE and ViGEmBus. See [installer/THIRD-PARTY.txt](installer/THIRD-PARTY.txt) for where each one comes from and its license.

</details>

## 🔏 Code signing policy

The friend program (“LumenBox Friend.exe”) is built by [GitHub Actions](.github/workflows/friend.yml) straight from this repository's source, so anyone can check where it comes from. We have applied for free code signing from [SignPath Foundation](https://signpath.org); until it is approved, the .exe is not signed and SmartScreen warns the first time.

- **Committers and reviewers:** [Mau8283](https://github.com/Mau8283)
- **Approvers:** [Mau8283](https://github.com/Mau8283)

**Privacy:** the friend program only connects to other systems to do what the person running it asked for: it joins the inviting PC's group through the LumenBox broker (a Cloudflare Worker), downloads and installs Cloudflare WARP (from Cloudflare) and Moonlight (the build linked under Credits, checked by its SHA-256), and pairs with the inviting PC. It sends no telemetry. The LumenBox app and service send no telemetry either: they only go online when you turn on “Play with friends” or the web panel's public link.

## 💜 Credits

- [Moonlight-Web](https://github.com/linckosz/moonlight-web) by linckosz: the web panel that lets friends play from a browser without installing Moonlight.
- [Sunshine](https://github.com/LizardByte/Sunshine), the streaming host inside each user, and [Moonlight](https://moonlight-stream.org), the client.
- [A build of Moonlight](https://github.com/Mau8283/moonlight-qt) with linckosz's [video super resolution](https://github.com/moonlight-stream/moonlight-qt/pull/1557), pinned by SHA-256 in `src\LumenBox.Invite\Invite.cs`.
- The **local cursor** by [jtsorlinis](https://github.com/jtsorlinis): the host sends its cursor and the friend's Moonlight draws it itself, so the mouse feels instant even over the internet. And the change of a running encoder's bitrate by [NahuelMosse](https://github.com/NahuelMosse) ([NahuelMosse/Sunshine#10](https://github.com/NahuelMosse/Sunshine/pull/10)), which adaptive bitrate builds on. Both ported to [our Sunshine build](https://github.com/Mau8283/Sunshine/tree/lumenbox-cursor), [moonlight-common-c](https://github.com/Mau8283/moonlight-common-c/tree/lumenbox-cursor) and the Moonlight build above.
- Everything else is listed in [installer/THIRD-PARTY.txt](installer/THIRD-PARTY.txt).

## ☕ Support

LumenBox is free and open source, made in my spare time. If it's useful to you, a coffee pays for test hardware, code signing and time for new features.

<a href="https://buymeacoffee.com/mau8283"><img src="https://img.shields.io/badge/Buy%20me%20a%20coffee-FFDD00?style=for-the-badge&logo=buymeacoffee&logoColor=black" alt="Buy Me a Coffee"></a>

## 📄 License

[GPL-3.0](LICENSE). Third-party components keep their own licenses. LumenBox is an independent project: Moonlight, Sunshine, NVIDIA, Windows and Hyper-V are trademarks of their owners.
