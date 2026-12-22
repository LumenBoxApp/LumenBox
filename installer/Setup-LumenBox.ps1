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
    # If TermService currently has our LumenTermWrap.dll or LumenRds.dll loaded, stop it so the installer can replace the DLLs on upgrade.
    $tsParams = 'HKLM:\SYSTEM\CurrentControlSet\Services\TermService\Parameters'
    $svcDll = (Get-ItemProperty $tsParams -Name ServiceDll -ErrorAction SilentlyContinue).ServiceDll
    $termWrapLoaded = $svcDll -and ([IO.Path]::GetFileName($svcDll) -ieq 'LumenTermWrap.dll')
    $lumenRdsKey = 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\LumenRds'
    $lumenRdsLoaded = (Test-Path $lumenRdsKey) -or (Test-Path '\\.\pipe\LumenRdsControl' -ErrorAction SilentlyContinue)
    if ($termWrapLoaded -or $lumenRdsLoaded) {
        $ts = Get-Service TermService -ErrorAction SilentlyContinue
        if ($ts -and $ts.Status -ne 'Stopped') {
            Write-Step 'Stopping TermService so LumenTermWrap.dll / LumenRds.dll can be updated...'
            Stop-Service TermService -Force -ErrorAction SilentlyContinue
            try { (Get-Service TermService).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(15)) } catch { }
        }
    }
}

function Enable-LbTermSrvMultiSession([string]$Dir) {
    $wrapperPath = Join-Path $Dir 'LumenTermWrap.dll'
    if (-not (Test-Path -LiteralPath $wrapperPath)) {
        Write-Step "Warning: LumenTermWrap.dll not found at $wrapperPath; skipping TermService unlock."
        return
    }

    $tsKey = 'HKLM:\SYSTEM\CurrentControlSet\Services\TermService'
    $tsParams = "$tsKey\Parameters"
    $tsReg = [Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::LocalMachine, [Microsoft.Win32.RegistryView]::Registry64)
    try {
        $paramsKey = $tsReg.CreateSubKey('SYSTEM\CurrentControlSet\Services\TermService\Parameters', $true)
        $currentRaw = $paramsKey.GetValue('ServiceDll', $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
        $currentExpanded = if ($currentRaw) { [Environment]::ExpandEnvironmentVariables(([string]$currentRaw).Trim()) } else { '' }
        $currentFile = if ($currentExpanded) { [IO.Path]::GetFileName($currentExpanded) } else { '' }

        # Respect any existing external wrapper (e.g. TermWrap.dll, rdpwrap.dll) already installed on this PC.
        $externalActive = $currentFile -and ($currentFile -ine 'termsrv.dll') -and ($currentFile -ine 'LumenTermWrap.dll') -and (Test-Path -LiteralPath $currentExpanded)
        # Unless LumenBox saw it fail: a Windows user's session was logged off because Windows still allowed one session.
        $failedWrapper = $paramsKey.GetValue('LumenBoxFailedWrapper')
        $replaceExternal = $externalActive -and $failedWrapper -and ([string]$failedWrapper -ieq $currentFile)
        if ($replaceExternal) {
            Write-Step "External wrapper $currentFile didn't allow concurrent sessions on this Windows build; replacing it with LumenTermWrap.dll."
            $externalActive = $false
        }

        # Ensure TermService is not Disabled (4 -> 3 Manual).
        $svcKey = $tsReg.OpenSubKey('SYSTEM\CurrentControlSet\Services\TermService', $true)
        if ($svcKey) {
            if ($svcKey.GetValue('Start') -eq 4) {
                $svcKey.SetValue('Start', 3, [Microsoft.Win32.RegistryValueKind]::DWord)
                Write-Step 'Changed TermService StartType from Disabled to Manual.'
            }
            $svcKey.Dispose()
        }

        # Enable RDP and multi-session settings (including WinStations\RDP-Tcp for Windows 10/11 Home).
        $tsCtrl = $tsReg.OpenSubKey('SYSTEM\CurrentControlSet\Control\Terminal Server', $true)
        if ($tsCtrl) {
            # If Remote Desktop was off, uninstalling turns it off again.
            if ($tsCtrl.GetValue('fDenyTSConnections') -eq 1) { $paramsKey.SetValue('LumenBoxRemoteDesktopWasOff', 1, [Microsoft.Win32.RegistryValueKind]::DWord) }
            $tsCtrl.SetValue('fDenyTSConnections', 0, [Microsoft.Win32.RegistryValueKind]::DWord)
            $tsCtrl.SetValue('fSingleSessionPerUser', 0, [Microsoft.Win32.RegistryValueKind]::DWord)
            $tsCtrl.Dispose()
        }
        $rdpTcp = $tsReg.CreateSubKey('SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp', $true)
        if ($rdpTcp) {
            $rdpTcp.SetValue('fEnableWinStation', 1, [Microsoft.Win32.RegistryValueKind]::DWord)
            if ($null -eq $rdpTcp.GetValue('PortNumber')) { $rdpTcp.SetValue('PortNumber', 3389, [Microsoft.Win32.RegistryValueKind]::DWord) }
            $maxInst = $rdpTcp.GetValue('MaxInstanceCount')
            # 0xFFFFFFFF (read back as -1) means no limit; 0 or 1 would allow a single session.
            if (($null -eq $maxInst) -or (([int64]$maxInst -ge 0) -and ([int64]$maxInst -lt 2))) {
                $rdpTcp.SetValue('MaxInstanceCount', -1, [Microsoft.Win32.RegistryValueKind]::DWord)
            }
            if ($null -eq $rdpTcp.GetValue('SecurityLayer')) { $rdpTcp.SetValue('SecurityLayer', 1, [Microsoft.Win32.RegistryValueKind]::DWord) }
            if ($null -eq $rdpTcp.GetValue('UserAuthentication')) { $rdpTcp.SetValue('UserAuthentication', 0, [Microsoft.Win32.RegistryValueKind]::DWord) }
            $rdpTcp.Dispose()
        }

        if ($externalActive) {
            Write-Step "TermService already uses external wrapper ($currentFile); leaving ServiceDll untouched."
            $paramsKey.Dispose()
            return
        }

        $unloadOnStop = $paramsKey.GetValue('ServiceDllUnloadOnStop')
        $alreadySet = ($currentExpanded -ieq $wrapperPath) -and ($unloadOnStop -eq 1)
        if (-not $alreadySet) {
            if ($replaceExternal) {
                # The replaced wrapper didn't work, so uninstalling should bring back Windows' own DLL.
                $paramsKey.SetValue('LumenBoxOriginalServiceDll', '%SystemRoot%\System32\termsrv.dll', [Microsoft.Win32.RegistryValueKind]::ExpandString)
                $paramsKey.DeleteValue('LumenBoxFailedWrapper', $false)
            } elseif ($null -eq $paramsKey.GetValue('LumenBoxOriginalServiceDll')) {
                $backupVal = if ([string]::IsNullOrWhiteSpace($currentRaw) -or ($currentFile -ieq 'LumenTermWrap.dll')) {
                    '%SystemRoot%\System32\termsrv.dll'
                } else {
                    ([string]$currentRaw).Trim()
                }
                $paramsKey.SetValue('LumenBoxOriginalServiceDll', $backupVal, [Microsoft.Win32.RegistryValueKind]::ExpandString)
            }
            $paramsKey.SetValue('ServiceDll', $wrapperPath, [Microsoft.Win32.RegistryValueKind]::ExpandString)
            $paramsKey.SetValue('ServiceDllUnloadOnStop', 1, [Microsoft.Win32.RegistryValueKind]::DWord)
            Write-Step "Configured TermService ServiceDll -> $wrapperPath"

            $ts = Get-Service TermService -ErrorAction SilentlyContinue
            if ($ts -and $ts.Status -ne 'Stopped') {
                Write-Step 'Restarting TermService to load LumenTermWrap.dll...'
                Stop-Service TermService -Force -ErrorAction SilentlyContinue
                try { (Get-Service TermService).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(15)) } catch { }
                Start-Service TermService -ErrorAction SilentlyContinue
                try { (Get-Service TermService).WaitForStatus('Running', [TimeSpan]::FromSeconds(15)) } catch { }
            }
        } else {
            # If -Action Stop stopped TermService during upgrade, start it back up.
            $ts = Get-Service TermService -ErrorAction SilentlyContinue
            if ($ts -and $ts.Status -eq 'Stopped') {
                Start-Service TermService -ErrorAction SilentlyContinue
                try { (Get-Service TermService).WaitForStatus('Running', [TimeSpan]::FromSeconds(15)) } catch { }
            }
        }
        $paramsKey.Dispose()
    } finally {
        $tsReg.Dispose()
    }
}

function Register-LbLumenRds([string]$Dir) {
    $rdsDll = Join-Path $Dir 'LumenRds.dll'
    if (-not (Test-Path -LiteralPath $rdsDll)) {
        Write-Step "LumenRds.dll not found at $rdsDll; skipping LumenRds registration."
        return
    }
    $regsvr = Join-Path $env:SystemRoot 'System32\regsvr32.exe'
    & $regsvr /s $rdsDll
    if ($LASTEXITCODE) {
        Write-Step "Warning: regsvr32 LumenRds.dll returned exit code $LASTEXITCODE."
        return
    }
    $tsReg = [Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::LocalMachine, [Microsoft.Win32.RegistryView]::Registry64)
    try {
        $wsKey = $tsReg.CreateSubKey('SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\LumenRds', $true)
        if ($wsKey) {
            $wsKey.SetValue('LoadableProtocol_Object', '{7E4A8C31-9B2D-4F1E-8A5C-3D6E7F8A9B01}', [Microsoft.Win32.RegistryValueKind]::String)
            $wsKey.Dispose()
        }
        Write-Step "Registered LumenRds.dll ($rdsDll)."
    } finally {
        $tsReg.Dispose()
    }
}

function Unregister-LbLumenRds([string]$Dir) {
    if ($Dir) {
        $rdsDll = Join-Path $Dir 'LumenRds.dll'
        if (Test-Path -LiteralPath $rdsDll) {
            $regsvr = Join-Path $env:SystemRoot 'System32\regsvr32.exe'
            & $regsvr /u /s $rdsDll
            if ($LASTEXITCODE) { Write-Step "Warning: regsvr32 /u LumenRds.dll returned exit code $LASTEXITCODE." }
            else { Write-Step "Unregistered LumenRds.dll ($rdsDll)." }
        }
    }
    $tsReg = [Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::LocalMachine, [Microsoft.Win32.RegistryView]::Registry64)
    try {
        $tsReg.DeleteSubKeyTree('SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\LumenRds', $false)
        $tsReg.DeleteSubKeyTree('SOFTWARE\Classes\CLSID\{7E4A8C31-9B2D-4F1E-8A5C-3D6E7F8A9B01}', $false)
        Write-Step 'Removed WinStations\LumenRds registration.'
    } finally {
        $tsReg.Dispose()
    }
}

function Stop-LbUsers {
    <# Turns off every isolated user (light VMs and Windows user sessions). Without the service nobody could do it later:
       their Sunshine would stay on, reachable from the network. #>
    if (-not $InstallDir) { return }
    $module = Join-Path $InstallDir 'LumenBox\LumenBox.psm1'
    if (-not (Test-Path -LiteralPath $module)) { Write-Step "Can't find the module: users that are on stay on."; return }
    # Stop-LbService may have stopped it, and the sessions are signed out through it.
    Start-Service TermService -ErrorAction SilentlyContinue
    Import-Module $module -Force -DisableNameChecking
    & (Get-Module LumenBox) {
        foreach ($i in @(Get-LbAllInstances)) {
            try {
                $backend = Get-LbBackend $i
                $on = switch ($backend) {
                    'Session' { $true }   # also clears a Sunshine or a disconnected session left behind
                    'Hcs' { $i.VmId -and (Get-LbLiteVmState $i.VmId) -eq 'Running' }
                    default { $false }
                }
                if ($on) { Stop-LumenBox -Name $i.Name *>&1 }
                # The service puts them back when the user starts again.
                if ($backend -eq 'Session') { Remove-LbInstancePorts -Instance $i }
            } catch { "Warning: I couldn't shut down '$($i.Name)': $($_.Exception.Message)" }
        }
    } | ForEach-Object { Write-Step ([string]$_) }
}

function Remove-LbSteamProxy {
    <# Steam is started through LumenBox.exe while there are Windows users: without the program, Steam wouldn't open for anyone. #>
    $ifeo = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\steam.exe'
    $dbg = (Get-ItemProperty -LiteralPath $ifeo -Name Debugger -ErrorAction SilentlyContinue).Debugger
    if ($dbg -and $dbg -like '*LumenBox.exe*') {
        Remove-ItemProperty -LiteralPath $ifeo -Name Debugger
        Write-Step 'Steam starts directly again.'
    }
}

function Restore-LbRemoteDesktop {
    <# Turns Remote Desktop off again if it was off before LumenBox. #>
    $params = 'HKLM:\SYSTEM\CurrentControlSet\Services\TermService\Parameters'
    $wasOff = (Get-ItemProperty -LiteralPath $params -Name LumenBoxRemoteDesktopWasOff -ErrorAction SilentlyContinue).LumenBoxRemoteDesktopWasOff
    if ($wasOff -eq 1) {
        Set-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server' -Name fDenyTSConnections -Value 1 -Type DWord
        Write-Step 'Remote Desktop is off again, as it was before LumenBox.'
    }
    foreach ($n in 'LumenBoxRemoteDesktopWasOff', 'LumenBoxFailedWrapper') { Remove-ItemProperty -LiteralPath $params -Name $n -ErrorAction SilentlyContinue }
}

function Restore-LbTermSrvServiceDll {
    $tsReg = [Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::LocalMachine, [Microsoft.Win32.RegistryView]::Registry64)
    try {
        $paramsKey = $tsReg.OpenSubKey('SYSTEM\CurrentControlSet\Services\TermService\Parameters', $true)
        if (-not $paramsKey) { return }
        try {
            $currentRaw = $paramsKey.GetValue('ServiceDll', $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
            $currentFile = if ($currentRaw) { [IO.Path]::GetFileName([Environment]::ExpandEnvironmentVariables(([string]$currentRaw).Trim())) } else { '' }
            if ($currentFile -ine 'LumenTermWrap.dll') { return }

            $backup = $paramsKey.GetValue('LumenBoxOriginalServiceDll', $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
            $target = if ([string]::IsNullOrWhiteSpace($backup)) { '%SystemRoot%\System32\termsrv.dll' } else { ([string]$backup).Trim() }
            $paramsKey.SetValue('ServiceDll', $target, [Microsoft.Win32.RegistryValueKind]::ExpandString)
            $paramsKey.DeleteValue('LumenBoxOriginalServiceDll', $false)
            Write-Step "Restored TermService ServiceDll -> $target"

            $ts = Get-Service TermService -ErrorAction SilentlyContinue
            if ($ts -and $ts.Status -ne 'Stopped') {
                Stop-Service TermService -Force -ErrorAction SilentlyContinue
                try { (Get-Service TermService).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(15)) } catch { }
                Start-Service TermService -ErrorAction SilentlyContinue
                try { (Get-Service TermService).WaitForStatus('Running', [TimeSpan]::FromSeconds(15)) } catch { }
            }
        } finally { $paramsKey.Dispose() }
    } finally {
        $tsReg.Dispose()
    }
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
            # Register LumenRds protocol listener and enable concurrent Windows sessions (Windows 10/11 Home & Pro) without Defender exclusions.
            try { Register-LbLumenRds -Dir $InstallDir }
            catch { Write-Step "Warning: could not register LumenRds.dll: $($_.Exception.Message)" }
            try { Enable-LbTermSrvMultiSession -Dir $InstallDir }
            catch { Write-Step "Warning: could not configure TermService multi-session: $($_.Exception.Message)" }
            # -Action Stop may have stopped TermService to replace the DLLs: whatever happened above, start it again.
            $ts = Get-Service TermService -ErrorAction SilentlyContinue
            if ($ts -and $ts.Status -eq 'Stopped') {
                Start-Service TermService -ErrorAction SilentlyContinue
                try { (Get-Service TermService).WaitForStatus('Running', [TimeSpan]::FromSeconds(15)) } catch { }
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
            try { Stop-LbUsers }
            catch { Write-Step "Warning: could not shut down the isolated users: $($_.Exception.Message)" }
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
            try { Unregister-LbLumenRds -Dir $InstallDir }
            catch { Write-Step "Warning: could not unregister LumenRds.dll: $($_.Exception.Message)" }
            try { Restore-LbTermSrvServiceDll }
            catch { Write-Step "Warning: could not restore TermService ServiceDll: $($_.Exception.Message)" }
            try { Restore-LbRemoteDesktop }
            catch { Write-Step "Warning: could not restore the Remote Desktop setting: $($_.Exception.Message)" }
            try { Remove-LbSteamProxy }
            catch { Write-Step "Warning: could not remove the Steam redirection: $($_.Exception.Message)" }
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
