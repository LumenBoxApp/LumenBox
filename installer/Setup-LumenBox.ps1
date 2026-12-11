#Requires -Version 5.1
#Requires -RunAsAdministrator
<#
    Run by the LumenBox installer (Inno Setup), as administrator. No need to launch it by hand.

      -Action Features   Checks Hyper-V and turns it on if missing. Exits with 3010 if the PC must restart, 0 if not, 1 if it fails.
      -Action Stop       Stops the service and closes the app (before copying the new files).
      -Action Install    Configures what was copied to -InstallDir: the module's config.json, service.json, the Windows service and its permissions.
      -Action Uninstall  Removes the service. With -RemoveData it also deletes the isolated users, their network and the data folder.

    Everything goes to -Log.
#>
param(
    [Parameter(Mandatory)][ValidateSet('Features', 'Stop', 'Install', 'Uninstall')][string]$Action,
    [string]$InstallDir,
    [string]$StorageRoot,
    [switch]$RemoveData,
    [string]$Log = (Join-Path $env:TEMP 'LumenBox-setup.log')
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$serviceName = 'LumenBox'
$dataDir = Join-Path $env:ProgramData 'LumenBox'

function Write-Step([string]$Text) {
    $line = "[$(Get-Date -f 'yyyy-MM-dd HH:mm:ss')] [$Action] $Text"
    Add-Content -Path $Log -Value $line -Encoding UTF8
    Write-Host $line
}

function Stop-LbService {
    $svc = Get-Service $serviceName -ErrorAction SilentlyContinue
    if ($svc -and $svc.Status -ne 'Stopped') {
        Write-Step 'Stopping the service...'
        Stop-Service $serviceName -Force -ErrorAction SilentlyContinue
        try { (Get-Service $serviceName).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30)) } catch { }
    }
    # The app and the service processes (in case one was left over): otherwise their files stay in use.
    $procs = @(Get-Process LumenBox, LumenBox.Service -ErrorAction SilentlyContinue)
    if ($InstallDir) {
        $procs += @(Get-Process cloudflared -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$InstallDir\*" })
    }
    $procs | Stop-Process -Force -ErrorAction SilentlyContinue
    foreach ($p in $procs) { try { $p.WaitForExit(15000) | Out-Null } catch { } }
}

# The user signed in on the PC (who installs), even if the installer runs elevated with another account.
function Get-ConsoleUserSid {
    try {
        $name = (Get-CimInstance Win32_ComputerSystem).UserName
        if ($name) { return (New-Object Security.Principal.NTAccount $name).Translate([Security.Principal.SecurityIdentifier]).Value }
    } catch { }
    ([Security.Principal.WindowsIdentity]::GetCurrent()).User.Value
}

# When the PC shuts down, Windows first tells the service (Preshutdown) so it shuts the users down cleanly.
function Set-LbPreshutdown([int]$TimeoutMs) {
    if (-not ('LbScm' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class LbScm {
    [StructLayout(LayoutKind.Sequential)] struct PRESHUTDOWN_INFO { public uint Timeout; }
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr OpenSCManager(string m, string d, uint a);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr OpenService(IntPtr h, string n, uint a);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "ChangeServiceConfig2W")] static extern bool ChangeServiceConfig2(IntPtr h, uint level, ref PRESHUTDOWN_INFO info);
    [DllImport("advapi32.dll")] static extern bool CloseServiceHandle(IntPtr h);
    public static int SetPreshutdownTimeout(string name, uint ms) {
        IntPtr scm = OpenSCManager(null, null, 0x1);
        if (scm == IntPtr.Zero) return Marshal.GetLastWin32Error();
        try {
            IntPtr svc = OpenService(scm, name, 0x2);
            if (svc == IntPtr.Zero) return Marshal.GetLastWin32Error();
            try { var i = new PRESHUTDOWN_INFO { Timeout = ms }; return ChangeServiceConfig2(svc, 7, ref i) ? 0 : Marshal.GetLastWin32Error(); }
            finally { CloseServiceHandle(svc); }
        } finally { CloseServiceHandle(scm); }
    }
}
'@
    }
    $rc = [LbScm]::SetPreshutdownTimeout($serviceName, [uint32]$TimeoutMs)
    if ($rc) { Write-Step "Warning: I couldn't set the service shutdown time (error $rc)." }
    $key = 'HKLM:\SYSTEM\CurrentControlSet\Control'
    $order = @((Get-ItemProperty $key -Name PreshutdownOrder -ErrorAction SilentlyContinue).PreshutdownOrder)
    $new = @($serviceName) + @($order | Where-Object { $_ -and $_ -ne $serviceName })
    if (($order -join '|') -ne ($new -join '|')) { Set-ItemProperty $key -Name PreshutdownOrder -Value ([string[]]$new) -Type MultiString }
}

function Remove-LbPreshutdownOrder {
    $key = 'HKLM:\SYSTEM\CurrentControlSet\Control'
    $order = @((Get-ItemProperty $key -Name PreshutdownOrder -ErrorAction SilentlyContinue).PreshutdownOrder)
    if ($order -contains $serviceName) { Set-ItemProperty $key -Name PreshutdownOrder -Value ([string[]]@($order | Where-Object { $_ -ne $serviceName })) -Type MultiString }
}

try {
    switch ($Action) {
        'Features' {
            # Whole Hyper-V: the hypervisor, the VM service (vmcompute/HCS), the host network (HNS) and its PowerShell commands.
            $f = Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction SilentlyContinue
            if (-not $f) { Write-Step 'This Windows doesn''t have the Hyper-V feature (Windows Home?).'; exit 1 }
            if ($f.State -eq 'Enabled') { Write-Step 'Hyper-V was already on.'; exit 0 }
            Write-Step 'Turning on Hyper-V...'
            $r = Enable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -All -NoRestart
            Write-Step "Hyper-V turned on. Restart needed: $($r.RestartNeeded)."
            if ($r.RestartNeeded) { exit 3010 }
            exit 0
        }
        'Stop' {
            Stop-LbService
            exit 0
        }
        'Install' {
            if (-not $InstallDir -or -not $StorageRoot) { throw 'Missing -InstallDir or -StorageRoot.' }
            $module = Join-Path $InstallDir 'LumenBox\LumenBox.psm1'
            if (-not (Test-Path $module)) { throw "Can't find $module." }
            New-Item -ItemType Directory -Force $StorageRoot | Out-Null
            foreach ($d in 'iso', 'logs') { New-Item -ItemType Directory -Force (Join-Path $StorageRoot $d) | Out-Null }
            $utf8 = New-Object Text.UTF8Encoding($false)

            # The module's config.json: where the data and the payload are (Sunshine, virtual display and audio, controllers).
            # Preserve any user-customized keys from an earlier installation when upgrading.
            $cfgFile = Join-Path $InstallDir 'LumenBox\config.json'
            $cfg = [ordered]@{}
            if (Test-Path $cfgFile) {
                try {
                    $prev = Get-Content $cfgFile -Raw -Encoding UTF8 | ConvertFrom-Json
                    foreach ($prop in $prev.PSObject.Properties) { $cfg[$prop.Name] = $prop.Value }
                } catch { }
            }
            $cfg['StorageRoot'] = $StorageRoot
            $cfg['PayloadDir'] = (Join-Path $InstallDir 'payload')
            [IO.File]::WriteAllText($cfgFile, ($cfg | ConvertTo-Json -Depth 5), $utf8)
            Write-Step "Data in $StorageRoot."

            # service.json: module, data and the Windows user who can use the app (administrators and SYSTEM write; the rest read).
            $userSid = Get-ConsoleUserSid
            New-Item -ItemType Directory -Force $dataDir | Out-Null
            $acl = New-Object Security.AccessControl.DirectorySecurity
            $acl.SetAccessRuleProtection($true, $false)
            foreach ($sid in 'S-1-5-18', 'S-1-5-32-544') {
                $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule (New-Object Security.Principal.SecurityIdentifier $sid), 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow'))
            }
            $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule (New-Object Security.Principal.SecurityIdentifier 'S-1-5-32-545'), 'ReadAndExecute', 'ContainerInherit,ObjectInherit', 'None', 'Allow'))
            Set-Acl $dataDir $acl
            $sids = @($userSid)
            $old = Join-Path $dataDir 'service.json'
            if (Test-Path $old) { try { $sids = @(@((Get-Content $old -Raw -Encoding UTF8 | ConvertFrom-Json).AllowedSids) + $userSid | Where-Object { $_ } | Select-Object -Unique) } catch { } }
            $svcCfg = [ordered]@{ ModulePath = $module; StorageRoot = $StorageRoot; AllowedSids = @($sids) }
            [IO.File]::WriteAllText($old, ($svcCfg | ConvertTo-Json), $utf8)
            Write-Step "Windows users with access to the app: $($sids -join ', ')."

            # Service
            $exe = Join-Path $InstallDir 'LumenBox.Service.exe'
            if (-not (Get-Service $serviceName -ErrorAction SilentlyContinue)) {
                Write-Step 'Registering the service...'
                New-Service -Name $serviceName -BinaryPathName "`"$exe`"" -DisplayName 'LumenBox' -StartupType Automatic `
                    -Description 'Controls the LumenBox isolated users (light VMs and Windows user sessions with Sunshine for Moonlight).' | Out-Null
            } else {
                & sc.exe config $serviceName binPath= "`"$exe`"" start= auto | Out-Null
            }
            & sc.exe failure $serviceName reset= 86400 actions= restart/5000/restart/5000/restart/60000 | Out-Null
            Set-LbPreshutdown -TimeoutMs 390000
            # Whoever uses the app can start, stop and restart the service without being an administrator (and without depending on UAC).
            $sddl = ((& sc.exe sdshow $serviceName) -join '').Trim()
            if ($sddl -match '^D:') {
                foreach ($sid in $sids) {
                    $ace = "(A;;CCLCSWRPWPLORC;;;$sid)"
                    $sddl = $sddl.Replace($ace, '')
                    $sddl = if ($sddl -match 'S:') { $sddl -replace 'S:', "${ace}S:" } else { $sddl + $ace }
                }
                & sc.exe sdset $serviceName $sddl | Out-Null
                if ($LASTEXITCODE) { Write-Step "Warning: I couldn't give permission on the service (sc sdset: $LASTEXITCODE)." }
            }
            # Without a hypervisor (Hyper-V just turned on, restart pending) the service starts anyway: the app will say what is missing.
            Write-Step 'Starting the service...'
            Start-Service $serviceName
            (Get-Service $serviceName).WaitForStatus('Running', [TimeSpan]::FromSeconds(30))
            Write-Step 'Installed.'
            exit 0
        }
        'Uninstall' {
            Stop-LbService
            if ($RemoveData) {
                $module = if ($InstallDir) { Join-Path $InstallDir 'LumenBox\LumenBox.psm1' }
                if ($module -and (Test-Path $module)) {
                    Write-Step 'Deleting the isolated users and their data...'
                    Import-Module $module -Force -DisableNameChecking
                    Uninstall-LumenBoxHost *>&1 | ForEach-Object { Write-Step ([string]$_) }
                } else { Write-Step "Can't find the module: the data stays." }
            }
            if (Get-Service $serviceName -ErrorAction SilentlyContinue) { Write-Step 'Removing the service...'; & sc.exe delete $serviceName | Out-Null }
            Remove-LbPreshutdownOrder
            # Firewall rules the service creates (Wake-on-LAN listener and web panel).
            foreach ($rule in 'LumenBox Wake-on-LAN', 'LumenBox web panel') { & netsh.exe advfirewall firewall delete rule name="$rule" | Out-Null }
            if (Test-Path $dataDir) { Remove-Item $dataDir -Recurse -Force -ErrorAction SilentlyContinue }
            Write-Step 'Uninstalled.'
            exit 0
        }
    }
} catch {
    Write-Step "ERROR: $($_.Exception.Message)"
    exit 1
}
