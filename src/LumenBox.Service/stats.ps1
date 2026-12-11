#Requires -Version 5.1
<#
    Launched by the LumenBox service every few minutes: asks each running user how much disk (C:) it has and how much is free,
    and leaves it in <LogsRoot>\<user>\disk.json. That way the app shows it even when the user is off ("X min ago").
    It only reads: it changes nothing inside the VMs.
#>
param(
    [Parameter(Mandatory)][string]$Module,
    [Parameter(Mandatory)][string[]]$Names,
    [Parameter(Mandatory)][string]$LogsRoot
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$Names = @($Names | ForEach-Object { $_ -split ',' } | Where-Object { $_ })   # with -File they arrive as "a,b"
$m = Import-Module $Module -Force -DisableNameChecking -PassThru
foreach ($raw in $Names) {
    $n = $raw.Trim().ToLowerInvariant()
    if ($n -notmatch '^[a-z][a-z0-9-]{1,10}$') { continue }
    try {
        $d = & $m {
            param($name)
            $i = Read-LbInstance $name
            if ((Get-LbBackend $i) -eq 'Session') { return $null }
            $t = Get-LbRemoteTarget $i
            Invoke-Command @t -Credential (Get-LbCredentialObject $i) -ErrorAction Stop -ScriptBlock {
                $v = Get-Volume -DriveLetter C
                [pscustomobject]@{ SizeGB = [math]::Round($v.Size / 1GB, 1); FreeGB = [math]::Round($v.SizeRemaining / 1GB, 1) }
            }
        } $n
        if (-not $d) { "$n skipped"; continue }
        $dir = Join-Path $LogsRoot $n
        New-Item -ItemType Directory -Force $dir | Out-Null
        $json = ConvertTo-Json -Compress -InputObject ([ordered]@{ sizeGB = [double]$d.SizeGB; freeGB = [double]$d.FreeGB; timeUtc = (Get-Date).ToUniversalTime().ToString('o') })
        [IO.File]::WriteAllText((Join-Path $dir 'disk.json'), $json, (New-Object Text.UTF8Encoding($false)))
        "$n ok $($d.SizeGB) $($d.FreeGB)"
    } catch {
        "$n error $($_.Exception.Message)"
    }
}
