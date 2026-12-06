<#
    LumenBox - end-to-end installation. Run as administrator.

      1. Host network: the NAT of the lightweight VMs and, with -Backend HyperV, the internal "LumenBox" switch + NAT (first time only).
      2. Base image (Zygote) from the Windows ISO (first time only).
      3. One isolated user and its first start, until its Sunshine answers and its session is signed in.

    -Backend Hcs (default): lightweight VM (RAM on demand, shared GPU). -Backend HyperV: classic VM with GPU-P.
    It can be repeated: steps already done are skipped.
    Registro: <StorageRoot>\logs\install-<fecha>.log   Estado: <StorageRoot>\logs\install.status
#>
param(
    [string]$Name = 'jugador1',
    [ValidateSet('', 'Hcs', 'HyperV')][string]$Backend = '',
    [string]$IsoPath,
    [int]$MemoryGB = 0,
    [int]$Cpu = 0,
    [int]$GpuPercent = 0,
    [switch]$SkipInstance
)
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'LumenBox.psm1') -Force

$cfg = Get-LumenBoxConfig
if (-not $Backend) { $Backend = if ($cfg.DefaultBackend -eq 'HyperV') { 'HyperV' } else { 'Hcs' } }
$logDir = Join-Path $cfg.StorageRoot 'logs'
New-Item -ItemType Directory -Force $logDir | Out-Null
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$status = Join-Path $logDir 'install.status'
Set-Content -Path $status -Value "RUNNING $stamp"
Start-Transcript -Path (Join-Path $logDir "install-$stamp.log") | Out-Null
try {
    Write-Host '== 1/3 Host network ==' -ForegroundColor Cyan
    Initialize-LumenBoxHost -HyperV:($Backend -eq 'HyperV')

    $zygoteVhd = Join-Path $cfg.StorageRoot 'zygote\zygote.vhdx'
    $zygoteInfo = Join-Path $cfg.StorageRoot 'zygote\zygote.json'
    if (Test-Path $zygoteInfo) {
        Write-Host '== 2/3 The base image already exists ==' -ForegroundColor Cyan
    } else {
        Write-Host '== 2/3 Base image (Zygote) ==' -ForegroundColor Cyan
        # A zygote.vhdx without zygote.json is an earlier half-finished attempt: it is finished (or redone if needed).
        $zygoteArgs = @{ Resume = (Test-Path $zygoteVhd) }
        if ($IsoPath) { $zygoteArgs.IsoPath = $IsoPath }
        New-LumenBoxZygote @zygoteArgs
    }

    $result = 'OK'
    if (-not $SkipInstance) {
        Write-Host "== 3/3 Isolated user '$Name' ==" -ForegroundColor Cyan
        $existing = @(Get-LumenBox | Where-Object { $_.Name -eq $Name.ToLower() })
        if ($existing.Count -eq 0) {
            New-LumenBox -Name $Name -Backend $Backend -MemoryGB $MemoryGB -Cpu $Cpu -GpuPercent $GpuPercent | Out-Null
        }
        if ((Get-LumenBox -Name $Name).State -ne 'Running') {
            Start-LumenBox -Name $Name -Wait
        } else {
            Write-Host "'$Name' was already started."
        }
        $final = Get-LumenBox -Name $Name
        $final | Format-List | Out-Host
        if ($final.Sunshine -ne 'Listening') {
            $result = 'WARN Sunshine is not responding yet'
        } else {
            $session = $false
            try {
                $session = Invoke-LumenBoxCommand -Name $Name -ErrorAction Stop -ScriptBlock {
                    [bool](Get-Process explorer -ErrorAction SilentlyContinue | Where-Object { $_.SessionId -ne 0 })
                }
            } catch { }
            if (-not $session) { $result = 'WARN Sunshine responds, but the user''s session has not started' }
        }
    }
    Set-Content -Path $status -Value "$result $(Get-Date -Format s)"
    Write-Host "Finished: $result" -ForegroundColor Green
} catch {
    Write-Host "ERROR: $($_.Exception.Message)" -ForegroundColor Red
    Write-Host $_.ScriptStackTrace
    Set-Content -Path $status -Value "ERROR $(Get-Date -Format s): $($_.Exception.Message)"
} finally {
    Stop-Transcript | Out-Null
    Write-Host 'You can close this window now.'
}
