# LumenBox

Fully isolated users for game streaming with Moonlight, built on Windows virtualization.

## How it works

Each isolated user has its own Windows 11, its own account and its own **Sunshine**, plus a **virtual display** (Virtual Display Driver) that Sunshine captures with NVENC. There are two kinds of user:

| | **Lightweight VM** (default, `-Backend Hcs`) | **Classic VM** (`-Backend HyperV`) |
|---|---|---|
| What it is | A Host Compute Service (HCS) VM, the same base as Windows Sandbox and WSL2 | A generation 2 Hyper-V VM |
| RAM | **On demand**: `MemoryGB` is the maximum and it only takes what its Windows has used. `Optimize-LumenBoxMemory` gives back to the host what it no longer uses | Fully reserved while it is on |
| GPU | **Shared whole** through GPU-PV, with no fixed slice | A fixed slice (GPU-P, `GpuPercent`) |
| Where it shows | Only in `Get-LumenBox` (not in Hyper-V Manager) | Also in Hyper-V Manager |
| Network | `LumenBoxLite` NAT (192.168.251.0/24) from the Host Network Service (HNS) | `LumenBox` internal switch + Windows NAT (192.168.250.0/24) |
| Management console | WinRM over HTTPS from the host (`Enter-LumenBox`) | PowerShell Direct (`Enter-LumenBox`) |
| When the PC shuts down | HCS does not keep them. `Stop-LumenBox` shuts them down cleanly in a few seconds; if the PC shuts down with them on, they are expected to be cut off like WSL (not verified). On boot, they are started with `Start-LumenBox` | They shut down cleanly and come back by themselves on boot |

Measured with an RTX 4070 and Windows 11 26H2 in the guest:
- **First start:** Sunshine answers after ~4 minutes, Windows setup included.
- **Later starts:** ready for Moonlight (Sunshine up and signed in) in 45-65 seconds.
- **Shutdown:** `Stop-LumenBox` takes about 7 seconds. If the player shuts Windows down from inside, the VM disappears by itself in about 5 seconds and is started again with `Start-LumenBox`. Restarting from inside restarts the same VM.
- **RAM** (8 GB VM):
  - During setup it reaches the maximum.
  - After a normal start it takes about **5.3 GB** of the host and stays there, even if its Windows only uses 2-3 GB: the rest is cache filled during boot.
  - `Optimize-LumenBoxMemory` trims it. Right after starting it left it at 4.3 GB, because its Windows was still using 3.1 GB. Idle, with 2.4 GB in use, shrinking it brought the host down to 3.1 GB.
  - A classic VM always has its 8 GB reserved.
- **Two users at once:** one idle and a 6 GB one on its first start took 5.5 + 6.3 GB, and the host (32 GB) went down to 5.5 GB free. Sunshine found NVENC in both.

In both kinds:
- **Disk.** Each user has a **differencing** disk on top of a common base image (the *Zygote*), so it only takes what changes from it.
- **Other drives.** A lightweight user's folder (disk, snapshots, its layer of the game library) can be on another fixed NTFS or ReFS drive: `New-LumenBox -Drive E` or `Move-LumenBox -Name player2 -Drive E`. It goes to `E:\LumenBox\instances\<user>` (with the data folder's permissions), and `<data folder>\instances\<user>` becomes a junction to it, so every path keeps going through the data folder. Moving it back to the data folder's drive makes it a normal folder again. The Zygote, templates and the game library always stay in the data folder.
- **Network.**
  - The host is .1 on its network and users start at .10.
  - The host forwards each user's Sunshine ports, always below 49152. Hyper-V reserves random blocks above that number.
- **Data.** It is persistent. `Reset-LumenBox` returns a user to its factory state.
- **Shutting the PC down (classic VMs).** When the PC shuts down or restarts, each user shuts down cleanly. When it boots, the ones that were on start by themselves: the first after 30 s and the rest every 20 s.

## Requirements

- Windows 11 Pro with Hyper-V and a GPU with GPU-P/GPU-PV (`Get-VMHostPartitionableGpu`).
- PowerShell **as administrator** for almost every command.
- For lightweight VMs, the `vmcompute` (HCS) and `hns` (network) services, which come with Hyper-V.
- In `D:\LumenBox` (can be changed in `config.json`):
  - `iso\`: the official Windows 11 ISO.
  - `payload\Sunshine-Windows-AMD64-installer.msi`
  - `payload\VirtualDisplayDriver\`: MttVDD.inf, MttVDD.dll, mttvdd.cat and vdd_settings.xml.
  - Optional, `payload\VirtualAudioDriver\`: the VB-CABLE driver for Windows 10/11 (`vbMmeCable64_win10.inf`, `vbaudio_cable64_win10.cat`, `vbaudio_cable64_win10.sys` and `vbaudio_cable64arm_win10.sys`, from `VBCABLE_Driver_Pack46.zip`). Without it, there is only sound if the user has Steam installed.

## First installation

This command prepares the host network and creates the base image and the first user (a lightweight VM). Then it waits for its Sunshine to answer.

```powershell
powershell -ExecutionPolicy Bypass -File .\Install-LumenBox.ps1 -Name player1
```

For a classic Hyper-V VM, add `-Backend HyperV`.

You can run it again whenever you want, because it skips what is already done. It leaves a log in `D:\LumenBox\logs`.

### What happens on each user's first start

It takes about 4 minutes on a lightweight VM and 8-10 on a classic one, and there is nothing to touch:

1. **Windows setup.** First "Getting ready" and then the out-of-box experience (OOBE), which is skipped automatically thanks to `unattend.xml`. If there is Internet, Windows installs its day-one updates and restarts.
2. **`SetupComplete`** (as SYSTEM). It sets the network, creates the account with automatic sign-in, turns on WinRM over HTTPS for the host only, installs the virtual display and Sunshine, and disables the Hyper-V display.
3. **`LumenBox Boot` task** (on every start). When it finishes, the Windows 11 OOBE deletes the automatic sign-in. If the task sees the sign-in screen with nobody signed in for 45 s, it redoes it and restarts, at most twice. That is why Sunshine stops answering for a moment shortly after it first answers.
4. **Automatic sign-in.** From here on, Sunshine captures the user's desktop. With `ForceAutoLogon`, if the session is closed, Windows signs in again by itself. The user step (`setup.ps1 -Stage Logon`) goes through `RunOnce`.

On a classic VM, once the virtual display works, the Hyper-V console stays **black**: that is normal, because its adapter is disabled so that only the monitor Sunshine captures exists. To see the desktop, use Moonlight. To get a console, use `Enter-LumenBox`.

## Commands

```powershell
Import-Module .\LumenBox.psm1

Get-LumenBox                                   # list: type, state, Moonlight address and RAM in use
New-LumenBox -Name player2 -MemoryGB 8 -Cpu 4  # lightweight VM: up to 8 GB on demand, shared GPU
New-LumenBox -Name player3 -Backend HyperV -GpuPercent 50   # classic VM with half the GPU
Start-LumenBox -Name player2 -Wait             # starts it and waits for Sunshine and the session
Stop-LumenBox -Name player2                    # clean shutdown (-TurnOff to force)
Reset-LumenBox -Name player2                   # back to factory state (deletes its data)
Remove-LumenBox -Name player2                  # deletes it completely
Get-LumenBoxCredential -Name player2           # Windows and Sunshine web UI passwords
Connect-LumenBox -Name player2 -Pin 1234       # pairs Moonlight with the PIN it shows
Enter-LumenBox -Name player2                   # PowerShell console inside the user
Invoke-LumenBoxCommand -Name player2 -ScriptBlock { hostname }
Update-LumenBoxGpuDriver -Name player2         # after updating the host's NVIDIA driver (with the user off)
Update-LumenBoxGuest -Name player2             # copies the guest scripts again (with the user off)
Optimize-LumenBoxMemory                        # gives back to the host the RAM lightweight VMs no longer use
Install-LumenBoxAudio -Name player2            # gives sound to a running user (driver in payload\VirtualAudioDriver)
Set-LumenBoxWarp -FromFile token.json          # Cloudflare Zero Trust organization and service token (once)
Enable-LumenBoxRemote -Name player2            # installs WARP inside the user to play from outside
Disable-LumenBoxRemote -Name player2           # removes it
Move-LumenBox -Name player2 -Drive E           # moves its disk to another drive (with the user off)

# Snapshots, templates, copies and backups (lightweight VMs, with the user off)
New-LumenBoxSnapshot -Name player2 -Label 'Before the mods'
Get-LumenBoxSnapshot -Name player2
Restore-LumenBoxSnapshot -Name player2 -Id 20261206-175103 -SaveCurrent
Remove-LumenBoxSnapshot -Name player2 -Id 20261206-175103
New-LumenBoxTemplate -Name player2 -Template games -Label 'Games'
New-LumenBox -Name player4 -Template games     # also -CloneFrom player2, or -BackupPath <folder>
Backup-LumenBox -Name player2 -Path E:\Backups # -Portable -Password (Read-Host -AsSecureString) for another PC

# Shared game library (G: in the users that have it)
New-LumenBoxLibrary -SizeGB 1024
Set-LumenBoxLibrary -Name player2 -Enabled $true
Enter-LumenBoxLibraryEdit -Name player2        # starts it with the library writable; install games on G:
Exit-LumenBoxLibraryEdit                       # with that user off again

Set-LumenBoxLimits -Name player2 -CpuLimit 50 -CpuPriority Low
```

How the copies work:
- Each user's disk is a chain of differencing VHDX files on top of the Zygote. A snapshot freezes the current layer and puts a new one on top, so it is instant.
- A template, a copy and a normal backup merge the chain into one differencing disk of the Zygote (only what differs from it). Users made from a template sit on top of the template's disk, so it can't be deleted while they exist.
- A portable backup is the whole disk merged, plus its passwords encrypted with the backup password (AES-256, key from PBKDF2-SHA256). A normal one can only be restored on the PC that has the same Zygote.
- On its first start, a copy takes its own identity (computer name, network, Sunshine certificate and pairings, WARP) and restarts once.

The shared game library is one VHDX (`library\library.vhdx`). Every user that has it gets its own differencing disk on top (game updates and saves go there), so the users don't get in each other's way. “Install games” starts one user with the library itself writable, and the others can't start with it until “Finish editing”. After an edit, each user's own layer is made again from the new library.

`Enter-LumenBox` and `Invoke-LumenBoxCommand` reach a classic VM through PowerShell Direct. They reach a lightweight VM through WinRM over HTTPS (port 5986) on its internal IP: PowerShell Direct only sees Hyper-V Manager VMs. The guest only accepts WinRM from the host, and that port is not forwarded outside.

The module and the service always write in English; the app translates their messages into the chosen language.

## Display and sound

- **A single display:** the virtual one, which is the one Sunshine captures. Lightweight VMs have no Hyper-V display, and Windows' basic adapter stays off.
- **Client resolution and FPS:** when connecting, Sunshine sets the resolution and FPS Moonlight asks for on the virtual display (`dd_resolution_option` and `dd_refresh_rate_option` set to `auto`). While the connection lasts, it keeps it as the only display. On disconnect, it goes back to the previous mode.
- **1920x1080 at 60 Hz by default:** on every sign-in, the `-Stage Display` step of `setup.ps1` sets that mode again.
- **Available modes:**
  - Resolutions: 1280x720, 1280x800, 1366x768, 1600x900, 1680x1050, 1920x1080, 1920x1200, 2340x1080, 2400x1080, 2560x1080, 2560x1440, 2560x1600, 3440x1440 and 3840x2160.
  - Refresh rates: 30, 60, 90, 120, 144, 165 and 240 Hz.
  - If a client asks for a resolution not on the list, Sunshine streams the closest one and Moonlight scales it.
- **Sound:** the VM has no sound card. Two virtual speakers are used:
  - **VB-CABLE** (VB-Audio, catalog signed by Microsoft), copied into `payload\VirtualAudioDriver`. It gives Windows a sound output from the first start. New users install it by themselves; an existing one gets it with `Install-LumenBoxAudio -Name <user>`.
  - **Steam Streaming Speakers**: the speaker Sunshine captures from during the stream. In testing it showed up by itself when starting a stream with Steam installed in the user.

## Connecting with Moonlight

1. Run `Get-LumenBox`. The **Moonlight** column shows the address, for example `192.168.1.20:42989`.
2. In Moonlight, add a PC manually with that address, port included.
   - From **the host itself**, use the internal IP, for example `192.168.251.10:43089` (lightweight VM) or `192.168.250.10:42989` (classic VM). The NAT does not let the host come in through its own network IP.
3. Moonlight shows a PIN. Pass it with `Connect-LumenBox -Name player1 -Pin 1234`, or type it in Sunshine's web UI. The address and the web UI passwords come from `Get-LumenBoxCredential`.
   - `Connect-LumenBox` finds Moonlight's pending request by itself. If there are several, the error lists them and you can pick one with `-PairingId`.

## Playing with friends from outside (Cloudflare WARP)

A friend who is not on your network reaches the user through the Cloudflare Zero Trust private network (WARP-to-WARP), without opening ports on the router.

- **Once per PC:** a Cloudflare Zero Trust organization (free) with a service token allowed in *Device enrollment permissions* (“Service Auth” rule). It is saved with `Set-LumenBoxWarp -Organization <org> -ClientId <id>.access -ClientSecret <secret>` or from the app's “Play with friends” window. It ends up in `<data>\warp\warp.json`, with the secret in machine DPAPI.
- **The organization's device profile** must be in *Include* mode with only `100.96.0.0/12`: that way WARP only carries traffic between devices and does not touch the rest of the internet.
- **`Enable-LumenBoxRemote -Name <user>`** (with the user on) installs WARP **inside the user**, never on the host. It uses `payload\warp\*.msi` or downloads it and checks Cloudflare's signature. It writes `%ProgramData%\Cloudflare\mdm.xml`, waits for it to connect and saves its `100.96.x.x` IP as `WarpIp` in `instance.json`. It takes under a minute.
- **`Disable-LumenBoxRemote`** uninstalls it and deletes `WarpIp` and the invitations.
- **Invitations (service and app):** each one is a `.zip` with `LumenBox Friend.exe` (the untouched `LumenBoxInvite.exe`, so it can be signed and build up SmartScreen reputation) and a text `.lumenbox` with `#LUMENBOX-INVITE-V1#base64#END#`. The program looks for the invitation as an argument, next to itself (if there is only one) or with a dialog; older ones were at the end of the .exe and still work. It shows itself in the language of the friend's Windows (`i18n\friend\<code>.json`, embedded). On the friend's PC:
  1. it installs WARP with the same organization and token;
  2. it waits to reach `WarpIp:port`;
  3. it installs Moonlight if missing (signed by Cameron Gutman);
  4. it runs `Moonlight.exe pair <ip:port> --pin <PIN>`;
  5. it copies itself to `%LOCALAPPDATA%\LumenBox\LumenBox Friend.exe`, saves the invitation in `invitations\` and creates the “Play on <user>” shortcut (`--play "<invitation>"`).
- **Automatic pairing:** every 3 s the service checks Sunshine's pending requests. If one comes from `100.64.0.0/10` and the user has an unused invitation, it sends its PIN. There is at most one unused invitation per user, and it lasts 7 days. Invitations live in `instances\<user>\invites.json`.
- **Removing access** for a friend unpairs them in Sunshine (if the user is off, on start).
- **Limit (own organization):** all invitations carry the same service token. Whoever has the invitation can join devices to your organization until you rotate the token.

### Broker: no Cloudflare account for anyone

With the broker, neither the PC owner nor their friends need a Cloudflare account: every LumenBox uses the organization of whoever deploys it, and each PC is a **group** isolated from the others.

- **Code:** `broker\worker.js`, a Cloudflare Worker with no database. The state lives in Gateway network rules:
  - “LumenBox: isolate” (precedence 900000) blocks `net.src.internal_src_ip in {100.96.0.0/12} and net.dst.ip in {100.96.0.0/12}`;
  - each group is a “LumenBox group <id>” rule that allows traffic only between its IPs. Its description stores the hash of the group secret.
  - **Careful:** in Gateway, `net.src.ip` is the home's **public** IP. The source's WARP IP is `net.src.internal_src_ip` (in the logs, `sourceInternalIp`). With `net.src.ip` the rule blocks nothing.
  - A rule change takes from seconds to ~2 minutes to apply.
  - The description is JSON `{v, h, c, m:{ip:tag}, b:[blocked tags]}`. Tags: `vm:<user>` and `inv:<invitation id>`; at most 60 blocked.
- **API:** `GET /v1/info`; `POST /v1/group` (creates a group and returns the public enrollment token), `/v1/join` {groupId, groupSecret, ip, deviceId, tag?}, `/v1/leave` {ip} or {tag}, with optional `ban:true`, `/v1/members` (returns `ips` and `tags`).
  - `join` with a blocked tag gives **410** (“The owner of this PC has removed your access.”). With a tag already in use, that tag's old IP leaves the group (the friend's IP changed).
  - `join` checks with the Cloudflare API that the IP belongs to the device (`/devices/registrations`), so nobody can add someone else's IP.
  - Each `join` cleans up IPs of registrations that are no longer active. Empty groups are deleted after 7 days.
  - Limits: 400 groups (Gateway allows 500 network rules per account) and 24 devices per group.
  - Its messages are in English.
- **Deploying it:** `tools\Deploy-Broker.ps1` (`-ApiTokenFile`: a text file with a Cloudflare API token with Workers Scripts, Zero Trust, Access Service Tokens and Access Apps and Policies permissions). It creates the “LumenBox public” service token and the isolation rule, uploads the Worker and writes the URL to `broker\url.txt`; `Build-Installer.ps1` copies it as `broker.txt` next to the app.
  - **By hand, once:** in *Zero Trust > Team & Resources > Devices > Device enrollment permissions*, add a Service Auth policy that allows the “LumenBox public” token. Without it, WARP stays in “Registration Missing” (Access answers 403).
- **In the service:** if there is a `broker.txt` and no `warp\warp.json`, turning on “play from outside” asks for a group (`/v1/group`) and saves it in `warp.json` (group secret in machine DPAPI). It adds each user's WARP IP to the group (with its `WarpDeviceId`) and the friend's when pairing; on removing access or turning it off, it takes it out (`/v1/leave`).
- **Cleanup:** every 2 minutes (`PruneStrangersAsync`) it removes from the group what is not its own: `vm:` whose IP is no longer the user's, `inv:` of deleted invitations or ones being removed, and, untagged, IPs that belong neither to a user nor to a friend (only if there are no pending invitations).
- **Removing access** takes the IP out and blocks the invitation's tag at once, and then unpairs. Unused invitations that get replaced are blocked too.
- **In the invitation:** it carries `broker`, `gid`, `gsec` and `tag`. The `.exe` is `asInvoker` and relaunches elevated only when needed (first time). It copies itself to `%LOCALAPPDATA%\LumenBox\LumenBox Friend.exe` and the shortcut opens it with `--play` (no rights needed: connects WARP, `join`, waits for Sunshine and opens Moonlight).
- **Pairing:** a fingerprint of each paired invitation (SHA-256 of address|PIN|expiry, without the PIN) in `%LOCALAPPDATA%\LumenBox\paired.txt`. If Moonlight already had that PC's certificate, `srvcert` does not change: success shows with `Moonlight.exe list <address> --csv`, which only lists apps (`"Desktop",…` rows) when the PC is paired and does not exit by itself.
- **Sunshine trap:** a half-done pairing leaves a session per `uniqueid`; the next attempt from that Moonlight gives 409 (“A pairing session with this uniqueid already exists”) until Sunshine restarts. After connecting WARP, the friend's `.exe` does `join` with its IP and device id, and waits for **Sunshine to answer over HTTP** (`/serverinfo`).
  - With WARP, connecting over TCP proves nothing: the Cloudflare proxy accepts the connection even if Gateway cuts it afterwards.
- **Testing the isolation:** with a real HTTP request, not with `Test-NetConnection`. The Gateway logs (GraphQL `gatewayL4SessionsAdaptiveGroups`: `action`, `ruleId`, `sourceInternalIp`) tell which rule was applied.
- **Moonlight trap:** when it starts pairing, it saves an empty certificate in `srvcert` (`BEGIN`/`END` with nothing in between). The `.exe` only counts a `srvcert` longer than 300 characters as paired.
- **WARP trap:** if enrollment with the token fails once, the client stays in “Registration Missing” and does not retry. `registration new` does not help (with `mdm.xml` it opens the browser and can hang a remote session); what works is `registration delete` + restarting the CloudflareWARP service.

## Ports

For a base port **P**, Sunshine uses these ports (the first user uses base 42989, the next ones jump by 100):

| Use | Protocol | Ports |
|---|---|---|
| HTTPS, HTTP and RTSP | TCP | P-5, P, P+21 |
| Video, control, audio and mic | UDP | P+9, P+10, P+11, P+13 |
| Web UI | TCP | P+1 |

The web UI is only forwarded to the host, not to the rest of the network.

The service also listens on the PC itself:

| Use | Protocol | Ports | Firewall rule |
|---|---|---|---|
| Wake-on-LAN from Moonlight (“Wake PC”) | UDP | 9, 47009 | “LumenBox Wake-on-LAN”, local subnet only |
| Web panel (when it is on) | TCP | 47200 (it can be changed) | “LumenBox web panel”, local subnet only |

The web panel's public link is a Cloudflare quick tunnel opened by the app towards `localhost`, so it needs no open port. The panel's password is stored as PBKDF2-SHA256 in `webpanel.json`, and after 5 wrong attempts in 5 minutes it makes that address wait.

When picking ports, these are avoided:
- the host's own Sunshine (47989),
- ports already used by another program,
- the ranges reserved by Hyper-V (`netsh interface ipv4 show excludedportrange protocol=tcp`).

## config.json (optional, next to the module)

```json
{
  "StorageRoot": "D:\\LumenBox",
  "DefaultBackend": "Hcs",
  "LiteNetworkPrefix": "192.168.251",
  "NetworkPrefix": "192.168.250",
  "DefaultMemoryGB": 8,
  "DefaultCpu": 4,
  "DefaultGpuPercent": 50,
  "PortStart": 42989,
  "DnsServers": ["1.1.1.1", "8.8.8.8"]
}
```

## Known limits

- **Licenses.** Each user is an independent Windows and needs its own activation: the host's digital license does not cover the VM. It works unactivated, but with the activation watermark and without personalization.
- **Audio.** The driver in `payload\VirtualAudioDriver` has to be signed by Microsoft, because an audio driver runs in kernel mode. What was tested:
  - VB-CABLE 3.5.2.0 (`VBCABLE_Driver_Pack46.zip`, hardware ID `VBAudioVACWDM`) works: it creates "CABLE Input" and "CABLE Output", and Sunshine captures sound.
  - The virtual speaker that comes with the NVIDIA driver (nvvad) installs, but creates no sound output in these VMs.
  - Virtual Audio Driver 25.7.14 (VirtualDrivers) is only signed by SignPath. Windows does not load it: code 52, `0xC0000428`. The virtual display does not have this problem because it is a user-mode driver.
- **Controllers.** ViGEmBus is installed in every user.
- **Anti-cheat.** Many games with kernel-level anti-cheat do not start in virtual machines.
- **Saved state.** GPU-P and GPU-PV do not support saved state or checkpoints.
- **NVIDIA driver.** When you update the host's NVIDIA driver, the app offers “Update” on each user (or turn each user off and run `Update-LumenBoxGpuDriver`).
- **Lightweight VMs:**
  - **RAM.**
    - All the memory its Windows has touched since it started, cache included, keeps taking host RAM even if it frees it later. It is recovered with `Optimize-LumenBoxMemory` or by turning the VM off. While playing, it can go up to `MemoryGB`.
    - It is not reserved: it is virtual memory of the `vmmem` process. If the host runs short of RAM, Windows can page it like any program's memory.
    - `Optimize-LumenBoxMemory` empties the file cache of the Windows inside, so it is better used when nobody is playing on that user.
  - **GPU.** There is no fixed split: several users at once share the GPU like several programs on the host. That is also why the GPU can't be limited per user (only the CPU, with “CPU limit and priority”).
  - **Who is playing.** It comes from Sunshine inside the user (app, resolution, FPS and since when). Sunshine doesn't say the client's IP or its ping, so they aren't shown. “Disconnect” restarts that user's Sunshine.
  - **Shutting the PC down.** HCS only keeps the VM while it is on: when the PC boots they do not come back by themselves (the LumenBox service starts the ones marked “Start with Windows”). The service shuts them down in Preshutdown before Windows shuts down.

## If something fails

- **On the host:** `D:\LumenBox\logs\install-*.log` and the service log.
- **Inside the VM:** in `C:\LumenBox\`, the files `setupcomplete.log`, `setup-Machine.log`, `setup-Boot.log`, `setup-Logon.log` and `sunshine-msi.log`.
  - To read them: `Enter-LumenBox -Name player1`, and inside `Get-Content C:\LumenBox\setup-Machine.log`.
- **If Windows does not manage to start** (the VM turns itself off or an error shows on the Hyper-V console), the Windows setup logs are in `C:\Windows\Panther\setupact.log` and `setuperr.log` on the user's disk. They can be read by mounting its `disk.vhdx` read-only with the VM off.
- **Lightweight VM:** it has no visible console. To know whether Windows is starting, look at `RAM_used_GB` in `Get-LumenBox`: if it stays near 0, the boot is stuck. The logs are read the same way, mounting the disk with the user off.

## Technical notes (Windows 11 26H2 build 26300 and Sunshine 2026)

- **Lightweight VMs with HCS** (`computecore.dll`, schema 2.5; the host supports up to 2.11):
  - The VM is described with a JSON document and only exists while it is on. The definition lives in `instance.json`, and each start is create + start.
  - **RAM on demand:** `AllowOvercommit` + `EnableDeferredCommit` + `EnableHotHint`/`EnableColdHint`. The guest's memory lives in the `vmmemLumenBox-<name>` process (`HostingProcessNameSuffix`).
  - **GPU:** it is added with the VM already running, like WSL does: `HcsModifyComputeSystem` on `VirtualMachine/ComputeTopology/Gpu`. With `AssignmentMode = List` and the GPU path from `Get-VMHostPartitionableGpu` with value `0xffff` (GPU-PV), the VM gets only that GPU. `Mirror` mode would give it all of them (on this PC, the Intel UHD 770 too). The guest uses the same `HostDriverStore` driver as GPU-P.
  - **Disk:** `HcsGrantVmAccess` gives the VM permission on its `disk.vhdx`. The Zygote already gives read access to the group of all VMs (S-1-5-83-0).
  - **Create and start with the same handle.** With `computecore.dll`, “the VM does not exist” is `0x8037010E` (with `vmcompute.dll` it was `0xC037010E`).
  - **Network with HNS** (`computenetwork.dll`): a `NAT` network with static `Ipams`. HNS builds it on the “Default Switch” vSwitch with VLAN isolation and creates the `vEthernet (LumenBoxLite)` adapter with .1. It does not show in `Get-NetNat`.
    - Each user has an endpoint with IP, MAC and `PortMapping` policies for the Sunshine ports.
    - After the VM shuts down, HNS still considers the endpoint attached (`0x803B0014`, `HCN_E_ENDPOINT_ALREADY_ATTACHED`), so it is recreated, with the same id, before each start.
  - **PowerShell Direct does not reach it** (it only looks for Hyper-V Manager VMs): WinRM over HTTPS is used. With HTTPS there is no need to touch `TrustedHosts` on the host.
  - **A single display.** With `VideoMonitor` in the JSON, when the Hyper-V display is disabled, Windows uses the firmware framebuffer with the basic adapter and a second 1024x768 display appears. That is why lightweight VMs carry no `VideoMonitor`.
    - Even so, Windows leaves a simulated basic adapter (`ROOT\BASICDISPLAY`, 640x480). It cannot be disabled: `Disable-PnpDevice` says “Incompatible”.
    - With the virtual display working, `ChangeDisplaySettingsEx` makes it the only and primary one, and Windows remembers it. `DisplaySwitch.exe` does nothing here.
  - **Virtual display (MttVDD 25.7.23):** with 19 resolutions × 7 refresh rates (133 modes) it does not create its monitor, and with 14 it does. Its preferred mode is the first resolution in the XML.
  - **Clean shutdown.** `HcsShutDownComputeSystem` with no options uses the container agent (GCS) channel, which a normal Windows does not have, and gives `0x80070032`. With `Mechanism = IntegrationService` it gives `0x80070490`: there is no shutdown component. The module asks for `shutdown /s` over WinRM and waits for the VM to disappear from HCS. If it is still on after 2 minutes, it cuts it off. If Windows shuts down from inside, the VM disappears by itself.
  - **Giving RAM back.** The guest does not tell the host about the memory it frees: not even emptying its standby list (2.8 GB) brought `vmmem` down by more than 100 MB.
    - What works is changing `VirtualMachine/ComputeTopology/Memory/SizeInMB` live with `HcsModifyComputeSystem`, like hcsshim does. When shrunk, the Windows inside (`dmvsc` service) releases memory and the host gets it back in 1-2 s. When given its size back, it only takes what it uses again.
    - HCS memory statistics (`PropertyTypes: Memory`) do not include the guest's usage (`AvailableMemory` is 2147483647), so it is asked over WinRM.

- **Sunshine 2026 changed the pairing API.** `POST /api/pin` also wants `pairing_id`, the id of Moonlight's pending request, which comes from `GET /api/pin`. Without it, it answers 400 ("pairing_id must contain exactly 32 hexadecimal characters"). Checked with Sunshine 2026.914.

- **`bcdboot` fails with error 183** when creating the boot files of a VHDX mounted on the host. It tries to load the new store with the name `BCD00000000`, which the host's own boot already uses (c0000035). The module creates the boot files by hand:
  - with `bcdedit /createstore`;
  - with `boot` and `locate` devices instead of `partition=X:`, because those letters are the host's and inside the VM `winload.efi` is not found (0xc000000e);
  - and marking it as a system store (`Description\System` and `TreatAsSystem`). Without that mark, setup stops with "Windows could not configure itself to run on this computer's hardware" (`SYSPRP BCD: File is not system store`).
- **The system mark is written with `offreg.dll`**, Windows' offline registry library. On this host, `reg load` gives error 206 even with Windows' BCD template, and `RegLoadAppKey` denies access.
- **The OOBE deletes the automatic sign-in** when it finishes ("Clearing Auto-logon values per request" in `C:\Windows\Panther\UnattendGC\setupact.log`). It cannot be redone from `unattend.xml` either, because Windows removes the passwords from there. That is why the `LumenBox Boot` task exists.
