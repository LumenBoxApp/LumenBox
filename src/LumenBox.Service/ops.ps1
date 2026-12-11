#Requires -Version 5.1
<#
    Actions of the LumenBox service on an isolated user, using the LumenBox module.
    The service launches it with powershell.exe (one process per action) and keeps all its output in the operation's log.
    Each line carries a time and a type; the last line is "##RESULT {json}" with ok and message.
#>
param(
    [Parameter(Mandatory)][string]$Module,
    [Parameter(Mandatory)][ValidateSet('start', 'stop', 'restart', 'pair', 'create', 'delete', 'resize', 'port', 'optimize', 'kill', 'resources', 'rescue', 'prepare', 'update', 'remote', 'remote-off',
        'snapshot', 'snapshot-restore', 'snapshot-delete', 'template', 'template-delete', 'backup', 'library', 'library-create', 'library-delete', 'library-edit', 'library-done', 'limits', 'move')][string]$Op,
    # '@setup' = prepare the PC (Op prepare), '@library' = the game library and '@templates' = templates: they belong to no user.
    [Parameter(Mandatory)][ValidatePattern('^(@setup|@library|@templates|[a-z][a-z0-9-]{1,10})$')][string]$Name,
    [string]$Label,                             # snapshot and template: name to show
    [ValidatePattern('^$|^\d{8}-\d{6}$')][string]$SnapshotId = '',   # snapshot-restore and snapshot-delete
    [switch]$SaveCurrent,                       # snapshot-restore: take a snapshot of the current state first
    [ValidatePattern('^$|^[a-z][a-z0-9-]{1,20}$')][string]$Template = '',   # create from a template; template and template-delete
    [ValidatePattern('^$|^[a-z][a-z0-9-]{1,10}$')][string]$CloneFrom = '',  # create as a copy of another user
    [string]$BackupPath,                        # create from a backup folder; backup: folder to save it in
    [switch]$Portable,                          # backup: the whole Windows, with a password (in the LB_BACKUP_PASSWORD variable)
    [ValidateSet('', 'on', 'off')][string]$Enabled = '',   # library: give it or take it away
    [ValidateRange(0, 8192)][int]$SizeGB = 0,   # library-create
    [ValidateRange(0, 100)][int]$CpuLimit = 0,  # limits
    [ValidateSet('', 'Low', 'Normal', 'High')][string]$CpuPriority = '',     # limits
    [string]$IsoPath,                           # prepare: Windows 11 ISO
    [ValidatePattern('^$|^[0-9A-Fa-f]{4}:[0-9A-Fa-f]{8}$')][string]$InputLocale = '',   # prepare: keyboard of the app's user
    [string]$Pin,                       # pair: 4-digit PIN Moonlight shows
    [string]$ClientName = 'Moonlight',  # pair: device name in Sunshine
    [ValidateRange(2, 24)][int]$MemoryGB = 8,   # create
    [ValidateRange(1, 16)][int]$Cpu = 4,        # create
    [ValidateRange(0, 4096)][int]$DiskGB = 0,   # create (0 = the Zygote's) and resize
    [ValidateRange(0, 49100)][int]$Port = 0,    # port: new base port
    [ValidatePattern('^$|^[A-Z]$')][string]$Drive = '',   # create and move: drive for the user's folder
    [string]$CacheDir,                          # create and resize: where to leave disk.json (used and free space of C:)
    [ValidateSet('', 'SyncKey', 'Sunshine', 'Logoff', 'Reboot', 'Processes', 'Kill')][string]$Action = '',   # rescue
    [int]$ProcessId = 0                         # rescue Kill
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Console]::OutputEncoding = New-Object Text.UTF8Encoding($false)

function Write-Line([string]$Tag, [string]$Text) {
    foreach ($l in ($Text -split "`r?`n")) { [Console]::Out.WriteLine(('{0:HH:mm:ss} [{1}] {2}' -f (Get-Date), $Tag, $l)) }
    [Console]::Out.Flush()
}

function Write-Record($r) {
    if ($null -eq $r) { return }
    if ($r -is [Management.Automation.WarningRecord]) { Write-Line 'WARN' $r.Message }
    elseif ($r -is [Management.Automation.ErrorRecord]) { Write-Line 'ERROR' $r.ToString() }
    elseif ($r -is [Management.Automation.InformationRecord]) { Write-Line 'INFO' ([string]$r.MessageData) }
    elseif ($r -is [Management.Automation.VerboseRecord] -or $r -is [Management.Automation.DebugRecord]) { }
    else { Write-Line 'OUTPUT' (($r | Out-String).Trim()) }
}

function Write-Result([bool]$Ok, [string]$Message) {
    Write-Line ($(if ($Ok) { 'OK' } else { 'FAIL' })) $Message
    [Console]::Out.WriteLine('##RESULT ' + (ConvertTo-Json -Compress -InputObject ([ordered]@{ ok = $Ok; message = $Message })))
    [Console]::Out.Flush()
}

function Get-InnerMessage($ErrorRecord) {
    $x = $ErrorRecord.Exception
    while ($x.InnerException) { $x = $x.InnerException }
    $x.Message
}

# The user's data and whether this process can read its passwords (without showing them).
function Get-Info {
    & $m {
        param($n)
        $i = Read-LbInstance $n
        $canRead = $true
        try { [void](Unprotect-LbSecret $i.UserPassword) } catch { $canRead = $false }
        $backend = Get-LbBackend $i
        $hcs = $backend -eq 'Hcs'
        $state = if ($hcs) { Get-LbLiteVmState $i.VmId }
                 elseif ($backend -eq 'Session') { (Get-LbSessionState $i.WindowsUser).State }
                 else { [string](Get-VM -Name $i.VMName).State }
        [pscustomobject]@{ Instance = $i; CanReadSecrets = $canRead; Backend = $backend; Hcs = $hcs; State = $state }
    } $Name
}

# The same that stats.ps1 writes: the service shows it as "used / free" of the user's disk.
function Save-DiskCache($d) {
    if (-not $CacheDir -or -not $d) { return }
    New-Item -ItemType Directory -Force $CacheDir | Out-Null
    $json = ConvertTo-Json -Compress -InputObject ([ordered]@{ sizeGB = [double]$d.SizeGB; freeGB = [double]$d.FreeGB; timeUtc = (Get-Date).ToUniversalTime().ToString('o') })
    [IO.File]::WriteAllText((Join-Path $CacheDir 'disk.json'), $json, (New-Object Text.UTF8Encoding($false)))
}

function Get-VmState {
    & $m {
        param($n)
        $x = Read-LbInstance $n
        $b = Get-LbBackend $x
        if ($b -eq 'Hcs') { Get-LbLiteVmState $x.VmId }
        elseif ($b -eq 'Session') { (Get-LbSessionState $x.WindowsUser).State }
        else { [string](Get-VM -Name $x.VMName).State }
    } $Name
}

# Starts it (if needed) and waits until it is ready for Moonlight. Returns @(ok, message).
# Its own wait (not Wait-LbSunshine): on each round it also checks the VM is still alive, so it doesn't wait 25 min for a dead VM.
function Invoke-StartAndWait($info, [string]$OkMessage) {
    if ($info.State -eq 'Running') { Write-Line 'INFO' 'It was already on: checking that it is ready.' }
    else { Start-LumenBox -Name $Name *>&1 | ForEach-Object { Write-Record $_ } }
    $i = $info.Instance
    $died = 'The VM closed while starting (it shut down by itself or its vmwp.exe process failed). Check the log and the Event Viewer (Hyper-V-Compute / Hyper-V-Worker).'
    $deadline = (Get-Date).AddMinutes(25)
    Write-Line 'INFO' "Waiting for Sunshine at $($i.Ip):$($i.Port) (the first start takes about 4 minutes)..."
    $phase = 'sunshine'; $lastState = 'Running'; $lastSessionMsg = ''
    while ((Get-Date) -lt $deadline) {
        $st = Get-VmState
        if ($st -ne $lastState) { Write-Line 'INFO' "VM state: $st."; $lastState = $st }
        if ($st -ne 'Running') { break }
        if ($phase -eq 'sunshine') {
            if (& $m { param($ip, $port) Test-LbTcp $ip $port 1000 } $i.Ip ([int]$i.Port)) {
                Write-Line 'INFO' 'Sunshine responds.'
                if (-not $info.CanReadSecrets) { $phase = 'done'; break }
                Write-Line 'INFO' 'Waiting for the user''s Windows session to start (max. 6 min)...'
                $phase = 'session'
                $sessionDeadline = (Get-Date).AddMinutes(6)
                if ($sessionDeadline -lt $deadline) { $deadline = $sessionDeadline }
                continue
            }
            Start-Sleep -Seconds 2
        } else {
            # Like Test-LbGuestSession, but recording the error (without passwords) to know why it can't connect.
            $r = & $m {
                param($n)
                $x = Read-LbInstance $n
                $t = Get-LbRemoteTarget $x
                try {
                    $s = Invoke-Command @t -Credential (Get-LbCredentialObject $x) -ErrorAction Stop -ScriptBlock {
                        # A copy of another user still has the original's computer name until it restarts once.
                        $cfg = Get-Content C:\LumenBox\instance.json -Raw -Encoding UTF8 -ErrorAction SilentlyContinue | ConvertFrom-Json
                        if ($cfg -and $cfg.ComputerName -and $env:COMPUTERNAME -ne $cfg.ComputerName) { return 'taking its new identity (it restarts once)' }
                        [bool](Get-Process explorer -ErrorAction SilentlyContinue | Where-Object { $_.SessionId -ne 0 })
                    }
                    $s
                } catch { 'ERR: ' + (Get-LbErrorText $_) }
            } $Name
            if ($r -eq $true) { $phase = 'done'; break }
            $msg = if ($r -is [string]) { $r } else { 'no session started yet' }
            if ($msg -ne $lastSessionMsg) { Write-Line 'INFO' "Session: $msg"; $lastSessionMsg = $msg }
            Start-Sleep -Seconds 3
        }
    }
    if ($phase -eq 'done') {
        if ($info.CanReadSecrets) { return @($true, $OkMessage) }
        Write-Line 'WARN' $noSecrets
        return @($true, 'On; Sunshine responds (Windows session not checked: I can''t read its passwords).')
    }
    if ($lastState -ne 'Running') { return @($false, "$died State: $lastState.") }
    if ($phase -eq 'session') { return @($false, 'On and Sunshine responds, but the Windows session didn''t start in time (check C:\LumenBox\setup-Boot.log inside the VM).') }
    return @($false, 'On, but Sunshine didn''t respond within 25 minutes.')
}

# For changes that need the VM off: if it is running, it shuts it down cleanly.
# Returns $null if it can go on, or the reason why not. $What says what for ("grow the disk"...).
function Stop-ForChange($info, [string]$What) {
    if ($info.State -eq 'Off') { return $null }
    if (-not $info.CanReadSecrets) { return "It is not shut down so it isn't cut off. $noSecrets" }
    Write-Line 'INFO' "It is on: shutting it down cleanly to $What..."
    $clean = $false
    Stop-LumenBox -Name $Name *>&1 | ForEach-Object {
        if ($_ -is [Management.Automation.InformationRecord] -and ([string]$_.MessageData) -like '*shut down cleanly*') { $clean = $true }
        Write-Record $_
    }
    if ((Get-VmState) -ne 'Off') { return "It could not be shut down to $What." }
    if (-not $clean) { Write-Line 'WARN' 'It didn''t respond to the shutdown in time and was cut off.' }
    $null
}

# After a change with the VM off: if it was running, it starts it again and writes the result.
function Complete-Change([bool]$WasOn, [string]$Failed, [string]$Msg) {
    if (-not $WasOn) { Write-Result (-not $Failed) $Msg; return }
    Write-Line 'INFO' 'Starting it again as it was...'
    $r = Invoke-StartAndWait (Get-Info) "$Msg On and ready."
    if ($Failed) { Write-Result $false "$Msg $(if ($r[0]) { 'It is on again.' } else { "And when starting it again: $($r[1])" })" }
    elseif (-not $r[0]) { Write-Result $false "$Msg But when starting it again: $($r[1])" }
    else { Write-Result $true $r[1] }
}

try {
    Write-Line 'INFO' "Action '$Op' on '$Name' (PowerShell $($PSVersionTable.PSVersion), user $([Security.Principal.WindowsIdentity]::GetCurrent().Name))."
    $m = Import-Module $Module -Force -DisableNameChecking -PassThru
    $noSecrets = "This process ($([Security.Principal.WindowsIdentity]::GetCurrent().Name)) can't read the passwords of '$Name': they are encrypted only for the Windows user that created it. They have to be migrated to the machine format."

    if ($Op -notin 'create', 'prepare' -and $Name -notlike '@*') {
        $info = Get-Info
        Write-Line 'INFO' "State before: $($info.State)."
        if ($info.Backend -eq 'Session' -and $Op -notin 'stop', 'kill', 'delete', 'pair') {
            Write-Result $false "'$Name' is a Windows user session: '$Op' is only available for virtual machines."
            exit 0
        }
    }
    $backupPassword = $null
    if ($env:LB_BACKUP_PASSWORD) {
        $backupPassword = ConvertTo-SecureString $env:LB_BACKUP_PASSWORD -AsPlainText -Force
        $env:LB_BACKUP_PASSWORD = $null
    }

    # Runs a module command that changes the disk with the user off: if it is on, it shuts down cleanly, does it and starts again.
    # $Do returns the success message; if it throws, the error goes to the result.
    function Invoke-OffChange([string]$What, [scriptblock]$Do, [string]$FailPrefix) {
        $wasOn = $info.State -ne 'Off'
        if ($stop = Stop-ForChange $info $What) { Write-Result $false $stop; return }
        $failed = $null; $msg = $null
        try { $msg = & $Do } catch { $failed = Get-InnerMessage $_; Write-Line 'ERROR' $failed }
        if ($failed) { $msg = "${FailPrefix}: $failed" }
        Complete-Change $wasOn $failed $msg
    }

    switch ($Op) {
        'prepare' {
            # First time on this PC: check the requirements, create the VM network and the base image (Zygote) from the ISO.
            $issues = @(Test-LumenBoxHost)
            if ($issues.Count) {
                foreach ($x in $issues) { Write-Line 'ERROR' $x }
                Write-Result $false ($issues -join ' ')
                break
            }
            if (-not $IsoPath -or -not (Test-Path -LiteralPath $IsoPath)) { Write-Result $false "Can't find the ISO: $IsoPath"; break }
            Write-Line 'INFO' "ISO: $IsoPath"
            Initialize-LumenBoxHost *>&1 | ForEach-Object { Write-Record $_ }
            $p = & $m { Get-LbPaths }
            if (Test-Path $p.ZygoteInfo) { Write-Result $true 'The base image was already ready.'; break }
            Write-Line 'INFO' 'Creating the Windows base image (Zygote). It takes 10 to 30 minutes depending on the disk.'
            $z = @{ IsoPath = $IsoPath; Resume = (Test-Path $p.ZygoteVhd) }
            if ($InputLocale) { $z.InputLocale = $InputLocale }
            New-LumenBoxZygote @z *>&1 | ForEach-Object { Write-Record $_ }
            if (Test-Path $p.ZygoteInfo) { Write-Result $true 'PC set up: you can create users now.' }
            else { Write-Result $false 'The base image was not finished. Check the log.' }
        }
        'create' {
            $diskTxt = if ($DiskGB) { "$DiskGB GB of disk" } else { 'the Zygote disk' }
            $from = @{}
            if ($Template) { $from.Template = $Template; Write-Line 'INFO' "Creating '$Name' from the template '$Template'..." }
            elseif ($CloneFrom) { $from.CloneFrom = $CloneFrom; Write-Line 'INFO' "Creating '$Name' as a copy of '$CloneFrom'..." }
            elseif ($BackupPath) { $from.BackupPath = $BackupPath; $from.BackupPassword = $backupPassword; Write-Line 'INFO' "Restoring the backup $BackupPath as '$Name'..." }
            else { Write-Line 'INFO' "Creating '$Name' with $MemoryGB GB of RAM, $Cpu CPUs and $diskTxt..." }
            if ($Drive) { $from.Drive = $Drive }
            if ($from.Count -and -not ($from.Count -eq 1 -and $Drive)) {
                # A copy keeps the RAM, CPUs and disk of what it comes from.
                New-LumenBox -Name $Name @from *>&1 | ForEach-Object { Write-Record $_ }
                Write-Line 'INFO' 'First start: it takes its own identity (network, name, Sunshine) and restarts once (2-3 minutes).'
                $r = Invoke-StartAndWait (Get-Info) "Created and ready for Moonlight. Pair your Moonlight with the 'Pair Moonlight' button."
                if (-not $r[0]) { $r[1] = "Created, but the first start didn't finish well: $($r[1])" }
                Write-Result $r[0] $r[1]
                break
            }
            New-LumenBox -Name $Name -MemoryGB $MemoryGB -Cpu $Cpu -DiskGB $DiskGB @from *>&1 | ForEach-Object { Write-Record $_ }
            Write-Line 'INFO' 'First start: installs Sunshine, the virtual display and audio (about 4-5 minutes).'
            $r = Invoke-StartAndWait (Get-Info) "Created and ready for Moonlight. Pair your Moonlight with the 'Pair Moonlight' button."
            if (-not $r[0]) { $r[1] = "Created, but the first start didn't finish well: $($r[1])" }
            Write-Result $r[0] $r[1]
        }
        'start' {
            $r = Invoke-StartAndWait $info 'On and ready for Moonlight.'
            Write-Result $r[0] $r[1]
        }
        'stop' {
            if ($info.State -eq 'Off') { Write-Result $true 'It was already off.'; break }
            # A clean shutdown goes through WinRM with the user's account. Without its passwords, Stop-LumenBox would cut it off: it isn't done.
            if (-not $info.CanReadSecrets) { Write-Result $false "It is not shut down so it isn't cut off. $noSecrets"; break }
            $clean = $false
            Stop-LumenBox -Name $Name *>&1 | ForEach-Object {
                if ($_ -is [Management.Automation.InformationRecord] -and ([string]$_.MessageData) -like '*shut down cleanly*') { $clean = $true }
                Write-Record $_
            }
            $after = Get-VmState
            if ($after -ne 'Off') { Write-Result $false "It still hasn't shut down (state: $after)." }
            elseif ($clean) { Write-Result $true 'Shut down cleanly.' }
            else { Write-Result $false 'Off, but not cleanly: it didn''t respond in time and was cut off.' }
        }
        'kill' {
            # Force shutdown: like unplugging it. It needs neither the passwords nor the Windows inside to answer.
            if ($info.State -eq 'Off') { Write-Result $true 'It was already off.'; break }
            Stop-LumenBox -Name $Name -TurnOff *>&1 | ForEach-Object { Write-Record $_ }
            $after = Get-VmState
            if ($after -eq 'Off') { Write-Result $true 'Forced shutdown (cut off without waiting for Windows).' }
            else { Write-Result $false "It could not be cut off (state: $after)." }
        }
        'restart' {
            # Clean shutdown (same as 'stop') and start waiting until it is ready (same as 'start').
            if ($info.State -ne 'Off') {
                if (-not $info.CanReadSecrets) { Write-Result $false "It is not restarted so it isn't cut off. $noSecrets"; break }
                $clean = $false
                Stop-LumenBox -Name $Name *>&1 | ForEach-Object {
                    if ($_ -is [Management.Automation.InformationRecord] -and ([string]$_.MessageData) -like '*shut down cleanly*') { $clean = $true }
                    Write-Record $_
                }
                if ((Get-VmState) -ne 'Off') { Write-Result $false 'It could not be shut down to restart it.'; break }
                if (-not $clean) { Write-Line 'WARN' 'It didn''t respond to the shutdown in time and was cut off.' }
                Write-Line 'INFO' 'Shut down. Starting it again...'
            }
            $r = Invoke-StartAndWait (Get-Info) $(if ($info.State -eq 'Off' -or $clean) { 'Restarted and ready for Moonlight.' } else { 'Restarted and ready (the shutdown was not clean: it was cut off).' })
            Write-Result $r[0] $r[1]
        }
        'resize' {
            # Grow C:. It needs the VM off: if it is running it is shut down cleanly, grown and started again.
            $wasOn = $info.State -ne 'Off'
            if ($stop = Stop-ForChange $info 'enlarge the disk') { Write-Result $false $stop; break }
            $d = $null; $failed = $null
            try {
                Resize-LumenBoxDisk -Name $Name -SizeGB $DiskGB *>&1 | ForEach-Object {
                    if ($_ -isnot [Management.Automation.InformationRecord] -and $_ -isnot [Management.Automation.WarningRecord] -and
                        $_ -isnot [Management.Automation.ErrorRecord] -and $_.PSObject.Properties.Name -contains 'FreeGB') { $d = $_ } else { Write-Record $_ }
                }
            } catch { $failed = Get-InnerMessage $_; Write-Line 'ERROR' $failed }
            if ($d) { Save-DiskCache $d; $msg = "Disk enlarged: C: has $($d.SizeGB) GB ($($d.FreeGB) GB free)." }
            else { $msg = "The disk was not enlarged: $(if ($failed) { $failed } else { 'no result (check the log)' })" }
            if (-not $d -and -not $wasOn) { Write-Result $false $msg; break }
            if (-not $d) {
                Write-Line 'INFO' 'Starting it again as it was...'
                $r = Invoke-StartAndWait (Get-Info) 'On.'
                Write-Result $false "$msg $(if ($r[0]) { 'It is on again.' } else { "And when starting it again: $($r[1])" })"
                break
            }
            if ($wasOn) {
                Write-Line 'INFO' 'Starting it again...'
                $r = Invoke-StartAndWait (Get-Info) "$msg On and ready for Moonlight."
                if (-not $r[0]) { $r[1] = "$msg But when starting it again: $($r[1])" }
                Write-Result $r[0] $r[1]
            } else { Write-Result $true $msg }
        }
        'port' {
            # Change the base port: with the VM off. If it is running it is shut down cleanly, changed and started again.
            if ($Port -lt 1030) { Write-Result $false 'The new port is missing.'; break }
            $oldPort = [int]$info.Instance.Port
            if ($Port -eq $oldPort) { Write-Result $true "It already uses port $Port."; break }
            $wasOn = $info.State -ne 'Off'
            if ($stop = Stop-ForChange $info 'change the port') { Write-Result $false $stop; break }
            $failed = $null
            try { Set-LumenBoxPort -Name $Name -Port $Port *>&1 | ForEach-Object { Write-Record $_ } }
            catch { $failed = Get-InnerMessage $_; Write-Line 'ERROR' $failed }
            $msg = if ($failed) { "The port was not changed: $failed" } else { "Port changed: $oldPort → $Port. In Moonlight, add the PC with the new port (the pairing is kept)." }
            Complete-Change $wasOn $failed $msg
        }
        'resources' {
            # RAM and CPU: read when the VM starts. If it is running it is shut down cleanly, changed and started again.
            $wasOn = $info.State -ne 'Off'
            if ($stop = Stop-ForChange $info 'change the RAM and CPUs') { Write-Result $false $stop; break }
            $failed = $null
            try { Set-LumenBoxResources -Name $Name -MemoryGB $MemoryGB -Cpu $Cpu *>&1 | ForEach-Object { Write-Record $_ } }
            catch { $failed = Get-InnerMessage $_; Write-Line 'ERROR' $failed }
            $msg = if ($failed) { "The RAM and CPUs were not changed: $failed" } else { "It now has up to $MemoryGB GB of RAM and $Cpu CPUs." }
            Complete-Change $wasOn $failed $msg
        }
        'update' {
            # Brings its guest files (setup.ps1, LumenShot...) and the GPU driver up to date with the PC's.
            # Done with the VM off: if it is running it is shut down cleanly and then started again.
            if (-not $info.Hcs) { Write-Result $false 'Update is only available for light VMs.'; break }
            $wasOn = $info.State -ne 'Off'
            if ($stop = Stop-ForChange $info 'update it') { Write-Result $false $stop; break }
            $failed = $null; $done = @()
            try {
                Update-LumenBoxGuest -Name $Name *>&1 | ForEach-Object { Write-Record $_ }
                $done += 'its LumenBox files'
                Update-LumenBoxGpuDriver -Name $Name *>&1 | ForEach-Object { Write-Record $_ }
                $done += 'the GPU driver'
            } catch { $failed = Get-InnerMessage $_; Write-Line 'ERROR' $failed }
            $msg = if ($failed) { "The update didn't finish$(if ($done) { " (already done: $($done -join ' and '))" }): $failed" } else { 'Updated (LumenBox files and GPU driver).' }
            Complete-Change $wasOn $failed $msg
        }
        'remote' {
            # Playing from outside: Cloudflare WARP inside its VM, joined to the Zero Trust organization.
            if ($info.State -ne 'Running') { Write-Result $false "'$Name' is off: start it first."; break }
            if (-not $info.CanReadSecrets) { Write-Result $false "I can't get into it. $noSecrets"; break }
            $ip = $null; $failed = $null
            try {
                Enable-LumenBoxRemote -Name $Name *>&1 | ForEach-Object {
                    if ($_ -is [string] -and $_ -like '100.*') { $ip = $_ } else { Write-Record $_ }
                }
            } catch { $failed = Get-InnerMessage $_; Write-Line 'ERROR' $failed }
            if ($ip) { Write-Result $true "Ready to play from outside: WARP connected inside '$Name' ($ip). You can invite your friends now." }
            else { Write-Result $false "Access from outside could not be turned on: $(if ($failed) { $failed } else { 'no result (check the log)' })" }
        }
        'remote-off' {
            if ($info.State -ne 'Running') { Write-Result $false "'$Name' is off: start it first."; break }
            if (-not $info.CanReadSecrets) { Write-Result $false "I can't get into it. $noSecrets"; break }
            try {
                Disable-LumenBoxRemote -Name $Name *>&1 | ForEach-Object { Write-Record $_ }
                Write-Result $true "Cloudflare WARP removed from '$Name': it can no longer be reached from outside."
            } catch { Write-Result $false "WARP could not be removed: $(Get-InnerMessage $_)" }
        }
        'optimize' {
            if ($info.State -ne 'Running') { Write-Result $false "'$Name' is off: it uses no RAM."; break }
            if (-not $info.CanReadSecrets) { Write-Result $false "I can't ask it how much RAM it uses. $noSecrets"; break }
            $o = $null
            Optimize-LumenBoxMemory -Name $Name *>&1 | ForEach-Object {
                if ($_.PSObject.Properties.Name -contains 'After_GB') { $o = $_ } else { Write-Record $_ }
            }
            if (-not $o) { Write-Result $false 'RAM could not be freed (check the log).'; break }
            $freed = [math]::Round($o.Before_GB - $o.After_GB, 1)
            $fmt = { param($x) ([double]$x).ToString('0.0', [Globalization.CultureInfo]::InvariantCulture) }
            if ($freed -ge 0.1) { Write-Result $true "RAM freed: $(& $fmt $freed) GB (it took $(& $fmt $o.Before_GB) GB, now $(& $fmt $o.After_GB) GB; its Windows uses $(& $fmt $o.Used_GB) GB)." }
            else { Write-Result $true "There was no RAM to free: it takes $(& $fmt $o.After_GB) GB and its Windows uses $(& $fmt $o.Used_GB) GB." }
        }
        'delete' {
            # Everything of its own is deleted: the VM (cut off if running), the disk, the network connection and the firewall rules.
            Remove-LumenBox -Name $Name -Force *>&1 | ForEach-Object { Write-Record $_ }
            $dir = & $m { param($n) Get-LbInstanceDir $n } $Name
            if (Test-Path $dir) { Write-Result $false "It could not be fully deleted: the folder $dir is left." }
            else { Write-Result $true "'$Name' deleted with all its data." }
        }
        'move' {
            Invoke-OffChange 'move it to another drive' {
                Move-LumenBox -Name $Name -Drive $Drive *>&1 | ForEach-Object { Write-Record $_ }
                "Moved to ${Drive}:."
            } 'It was not moved'
        }
        'snapshot' {
            Invoke-OffChange 'take a snapshot' {
                New-LumenBoxSnapshot -Name $Name -Label $Label *>&1 | ForEach-Object { if ($_ -is [string]) { } else { Write-Record $_ } }
                "Snapshot '$(if ($Label) { $Label } else { 'no name' })' saved."
            } 'The snapshot was not taken'
        }
        'snapshot-restore' {
            Invoke-OffChange 'go back to the snapshot' {
                Restore-LumenBoxSnapshot -Name $Name -Id $SnapshotId -SaveCurrent:$SaveCurrent *>&1 | ForEach-Object { if ($_ -is [string]) { } else { Write-Record $_ } }
                'Back to the snapshot.'
            } 'It could not go back to the snapshot'
        }
        'snapshot-delete' {
            Invoke-OffChange 'delete the snapshot' {
                Remove-LumenBoxSnapshot -Name $Name -Id $SnapshotId *>&1 | ForEach-Object { Write-Record $_ }
                'Snapshot deleted.'
            } 'The snapshot was not deleted'
        }
        'template' {
            Invoke-OffChange 'save it as a template' {
                New-LumenBoxTemplate -Name $Name -Template $Template -Label $Label *>&1 | ForEach-Object { Write-Record $_ }
                "Template '$(if ($Label) { $Label } else { $Template })' saved: you can create new users from it."
            } 'The template was not saved'
        }
        'template-delete' {
            try {
                Remove-LumenBoxTemplate -Template $Template *>&1 | ForEach-Object { Write-Record $_ }
                Write-Result $true "Template '$Template' deleted."
            } catch { Write-Result $false "The template was not deleted: $(Get-InnerMessage $_)" }
        }
        'backup' {
            Invoke-OffChange 'back it up' {
                $dest = $null
                $b = @{ Name = $Name; Path = $BackupPath }
                if ($Portable) { $b.Portable = $true; $b.Password = $backupPassword }
                Backup-LumenBox @b *>&1 | ForEach-Object { if ($_ -is [string]) { $dest = $_ } else { Write-Record $_ } }
                "Backup saved in $dest."
            } 'The backup was not made'
        }
        'limits' {
            try {
                $now = $null
                Set-LumenBoxLimits -Name $Name -CpuLimit $(if ($CpuLimit) { $CpuLimit } else { 100 }) -CpuPriority $(if ($CpuPriority) { $CpuPriority } else { 'Normal' }) *>&1 |
                    ForEach-Object { if ($_ -is [bool]) { $now = $_ } else { Write-Record $_ } }
                $when = if ($info.State -ne 'Running' -or $now) { '' } else { ' They apply at its next start.' }
                Write-Result $true "Limits saved: $(if ($CpuLimit) { $CpuLimit } else { 100 }) % of CPU, priority $(if ($CpuPriority) { $CpuPriority } else { 'Normal' }).$when"
            } catch { Write-Result $false "The limits were not saved: $(Get-InnerMessage $_)" }
        }
        'library' {
            try {
                Set-LumenBoxLibrary -Name $Name -Enabled ($Enabled -eq 'on') *>&1 | ForEach-Object { Write-Record $_ }
                $when = if ($info.State -eq 'Running') { ' It applies at its next start.' } else { '' }
                Write-Result $true "$(if ($Enabled -eq 'on') { 'It has the game library (G:).' } else { 'It no longer has the game library.' })$when"
            } catch { Write-Result $false (Get-InnerMessage $_) }
        }
        'library-edit' {
            try {
                if ($info.State -ne 'Off') { Write-Result $false "Shut '$Name' down first."; break }
                Enter-LumenBoxLibraryEdit -Name $Name *>&1 | ForEach-Object { Write-Record $_ }
                $r = Invoke-StartAndWait (Get-Info) 'Editing the game library: install or update the games on G: and then use “Finish editing the library”.'
                Write-Result $r[0] $r[1]
            } catch { Write-Result $false (Get-InnerMessage $_) }
        }
        'library-done' {
            # Name is the editing user: it shuts down cleanly and the new library goes to everyone.
            if ($info.State -ne 'Off') {
                if ($stop = Stop-ForChange $info 'finish editing the library') { Write-Result $false $stop; break }
            }
            try {
                Exit-LumenBoxLibraryEdit *>&1 | ForEach-Object { Write-Record $_ }
                Write-Result $true 'Library edit finished: every user with the library gets the new games at its next start.'
            } catch { Write-Result $false (Get-InnerMessage $_) }
        }
        'library-create' {
            try {
                New-LumenBoxLibrary -SizeGB $(if ($SizeGB) { $SizeGB } else { 1024 }) *>&1 | ForEach-Object { Write-Record $_ }
                Write-Result $true 'Game library created. Give it to the users and add games with “Install games in the library”.'
            } catch { Write-Result $false "The library was not created: $(Get-InnerMessage $_)" }
        }
        'library-delete' {
            try {
                Remove-LumenBoxLibrary *>&1 | ForEach-Object { Write-Record $_ }
                Write-Result $true 'Game library deleted.'
            } catch { Write-Result $false "The library was not deleted: $(Get-InnerMessage $_)" }
        }
        'rescue' {
            # Rescue mode through WinRM (doesn't need Sunshine). What it returns goes in the result message.
            if ($info.State -ne 'Running') { Write-Result $false "'$Name' is off."; break }
            if (-not $info.CanReadSecrets) { Write-Result $false "I can't get into it. $noSecrets"; break }
            Write-Line 'INFO' "Rescue: $Action$(if ($Action -eq 'Kill') { " (process $ProcessId)" })."
            $failed = $null; $procs = @(); $msg = $null
            try {
                Invoke-LumenBoxRescue -Name $Name -Action $Action -ProcessId $ProcessId *>&1 | ForEach-Object {
                    if ($_ -is [Management.Automation.InformationRecord]) { $msg = ([string]$_.MessageData) -replace '^\[\d{2}:\d{2}:\d{2}\]\s*', ''; Write-Record $_ }
                    elseif ($_ -is [Management.Automation.WarningRecord] -or $_ -is [Management.Automation.ErrorRecord]) { Write-Record $_ }
                    else { $procs += $_ }
                }
            } catch { $failed = Get-InnerMessage $_; Write-Line 'ERROR' $failed }
            if ($failed) { Write-Result $false "It didn't work: $failed (does its Windows respond? If not, use 'Force shutdown')."; break }
            if ($Action -eq 'Processes') { Write-Result $true (ConvertTo-Json -Compress -InputObject @($procs)) }
            else { Write-Result $true $msg }
        }
        'pair' {
            if ($info.State -ne 'Running') { Write-Result $false "'$Name' is off: start it before pairing."; break }
            if (-not $info.CanReadSecrets) { Write-Result $false "I can't pair. $noSecrets"; break }
            if ($Pin -notmatch '^\d{4}$') { Write-Result $false 'The PIN has to be 4 digits.'; break }
            Write-Line 'INFO' "Pairing '$ClientName' with the Sunshine of '$Name'..."
            $paired = $false; $warn = $null
            Connect-LumenBox -Name $Name -Pin $Pin -ClientName $ClientName *>&1 | ForEach-Object {
                if ($_ -is [Management.Automation.InformationRecord] -and ([string]$_.MessageData) -like '*Moonlight paired with*') { $paired = $true }
                if ($_ -is [Management.Automation.WarningRecord]) { $warn = $_.Message }
                Write-Record $_
            }
            if ($paired) { Write-Result $true "Moonlight paired ('$ClientName'). You can get in from Moonlight now." }
            elseif ($warn) { Write-Result $false 'Sunshine didn''t accept the PIN. Check that it is the one Moonlight shows right now (if you cancel in Moonlight, the PIN changes).' }
            else { Write-Result $false 'Sunshine didn''t confirm the pairing.' }
        }
    }
} catch {
    Write-Line 'ERROR' ($_ | Out-String).Trim()
    Write-Result $false (Get-InnerMessage $_)
}
exit 0
