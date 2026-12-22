<p align="center">
  <img src="assets/readme/banner.png" width="900" alt="LumenBox: one PC, a Windows for every player">
</p>

<p align="center">
  <a href="https://github.com/LumenBoxApp/LumenBox/releases/latest"><img src="assets/readme/download.svg" width="260" alt="Download for Windows"></a>
</p>

<p align="center">
  <a href="https://github.com/LumenBoxApp/LumenBox/releases/latest"><img src="https://img.shields.io/github/v/release/LumenBoxApp/LumenBox?style=flat-square&color=8B5CF6&label=release" alt="Latest release"></a>
  <a href="https://github.com/LumenBoxApp/LumenBox/releases"><img src="https://img.shields.io/github/downloads/LumenBoxApp/LumenBox/total?style=flat-square&color=1EE8FF" alt="Downloads"></a>
  <img src="https://img.shields.io/badge/Windows%2011-x64-0078D4?style=flat-square&logo=windows11&logoColor=white" alt="Windows 11">
  <img src="https://img.shields.io/badge/GPU-NVIDIA-76B900?style=flat-square&logo=nvidia&logoColor=white" alt="NVIDIA">
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-GPL--3.0-555?style=flat-square" alt="GPL-3.0 license"></a>
</p>

<p align="center">
  <a href="https://lumenboxapp.github.io/"><b>Website</b></a> ·
  <a href="#-new-in-13"><b>New in 1.3</b></a> ·
  <a href="#-how-it-works"><b>How it works</b></a> ·
  <a href="#-play-with-friends"><b>Play with friends</b></a> ·
  <a href="CHANGELOG.md"><b>Changelog</b></a> ·
  <a href="https://buymeacoffee.com/mau8283"><b>☕ Support</b></a>
</p>

<p align="center">
  <b>Turn one Windows 11 PC into several gaming PCs.</b><br>
  Every player gets their own Windows, as an isolated VM or as a lighter Windows user on the PC itself, sharing your NVIDIA card, and plays over <b>Moonlight</b> from the TV, a laptop, a phone or a Steam Deck.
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

## 🆕 New in 1.3

- **Windows users work again on recent Windows 11 updates.** If the session closed after about 30 seconds with “session logged off (extended=12)”, this version fixes it: install it over the one you have and start the user again.
- **System health tells the truth:** if a Windows update isn't supported yet, or an antivirus removed a file LumenBox needs, it now says so instead of showing everything as active. If RDP Wrapper or TermWrap is installed but doesn't work, it offers to replace it.
- **Clean uninstall:** every user is shut down and their ports are closed, Steam opens normally again and Remote Desktop goes back to how it was before LumenBox.
- **Sunshine apps:** the editor no longer loses apps that had an option saved as text.
- **Translated messages:** System health and everything about Windows users now show in your language.

## 🆕 New in 1.2

- **Windows users work out of the box:** the installer now enables concurrent Windows sessions itself, so you no longer need to install RDP Wrapper or TermWrap by hand. Uninstalling LumenBox puts Windows' own setting back.
- **Voice chat in VM users:** the microphone of your Moonlight client reaches the VM as **Steam Streaming Microphone**, at its real pitch and without echo, ready for Discord or in-game chat. It needs Steam installed on the PC (LumenBox uses Valve's virtual audio drivers from it) and a Moonlight client with microphone support. Existing users get it with **Update**.
- **System health:** one window checks everything Windows users need and repairs it in one click.
- **Sunshine apps and web UI:** pick the apps Moonlight shows for each Windows user, and see the Sunshine web password or open its web UI from the PC.
- **Faster controller isolation:** a controller is assigned to its session the moment it appears, and leftover virtual controllers are cleaned up.
- **Installer logs:** if the installer can't finish, it now always leaves a log that explains why.

## 🆕 New in 1.1

### Two kinds of users

When you click **New user** you now choose what that user is:

| | 🖥️ Virtual machine | 👤 Windows user |
|---|---|---|
| What it is | Its own complete Windows in a lightweight VM | A Windows session on the PC itself |
| Isolation | Full: separate system, drivers and files | Separate desktop, sound, controllers and Steam; same Windows underneath |
| Resources | More RAM and disk per user | Lighter: no VM, games installed once |
| Needs | Hyper-V (Pro, Enterprise or Education) and the Windows 11 ISO | No Hyper-V and no ISO; also on Windows 11 Home |
| Anti-cheat that blocks VMs | Won't run | Not affected |
| Snapshots, templates, backups | Yes | No |

You can mix both on the same PC and pick per user. A Windows user uses a local account that LumenBox creates, or one you already have (**Test credentials** checks it first).

> **Note:** Windows Pro and Home only allow one interactive session at a time. Since 1.2 the installer lifts that limit for you; **Health** checks it and repairs it if a Windows update undoes it.

### What a Windows user gets

- **Its own stream:** its own Sunshine and Moonlight port, paired like any other user.
- **A sharp picture:** the resolution follows Moonlight live, with native Windows scaling (100% at 1080p, 125% at 1440p, 150% at 4K by default) and up to 240 Hz with low-latency NVENC. Change the resolution, scale and **graphics card** it renders on in **More › Display settings**.
- **Its own sound:** what plays in that session goes to its stream, not to the PC's speakers.
- **Its own controllers:** the controllers of each Moonlight stay in that session, and the ones plugged into the PC stay on the PC. **Controllers** shows which is which.
- **Its own Steam:** each user signs in to their own Steam account while the games stay installed once on the PC.
- **Looked after:** a readiness check before creating it, automatic recovery if the session gets stuck, the Sunshine log one click away, and a list of the Moonlight devices paired with it.

### Also new

- **Users on other drives:** pick the drive for a user's disk when you create it (also from a template, a copy or a backup), or move it later with **More › Move to another drive**. The DISK summary shows the free space of every drive with users.
- **New version notice:** the app checks GitHub when it starts and once a day, and shows a link under the title and a tray notice when there's a new version. It only opens the download page. Turn it off in the tray menu.
- **GPU driver fix:** on some PCs **Update** copied a leftover NVIDIA driver package instead of the one the PC loads, and the GPU failed inside the user with Code 43. It now copies the right one. If it happened to you, install 1.1, shut the user down and click **Update**.

See the [changelog](CHANGELOG.md) for the full list.

## 🚀 How it works

<p align="center">
  <img src="assets/readme/how.png" width="880" alt="Prepare the PC, create a user, connect with Moonlight">
</p>

1. **Download** the installer from [Releases](https://github.com/LumenBoxApp/LumenBox/releases/latest). It turns on Hyper-V if needed (not on Windows Home, which only gets Windows users).
2. For VM users, click **Set up this PC** and pick the official Windows 11 ISO. Only once. Windows users don't need this step.
3. Click **New user**, choose **Virtual machine** or **Windows user**, then add its address in Moonlight and type the PIN in **Pair**.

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
| 🪟 System | Windows 11 x64. VM users need Pro, Enterprise or Education (Home has no Hyper-V) |
| 🎮 Graphics | NVIDIA (VM users need GPU-PV support) |
| ⚙️ CPU | Virtualization enabled in the BIOS (VM users) |
| 🧠 RAM | 16 GB minimum, 32 GB recommended |
| 💿 Users' Windows | Official Windows 11 ISO (VM users) |

🌐 **7 languages:** English, Español, Português, Français, Deutsch, Русский, 简体中文.

## 🧪 Help test it

LumenBox is new, so every report helps. Things worth knowing first:

- **Windows SmartScreen warns** the first time you run the installer and the friend program, because they aren't code-signed yet (signing is [on its way](#-code-signing-policy)). Click **More info → Run anyway**.
- **The first VM user takes about 5 minutes** to be ready, and restarts twice by itself during the next few minutes. After that a user starts in under a minute.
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
