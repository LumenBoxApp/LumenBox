#Requires -Version 5.1
<#
    Builds the LumenBox installer: out\LumenBox-Setup-<version>.exe

      powershell -ExecutionPolicy Bypass -File tools\Build-Installer.ps1 [-PayloadSource D:\LumenBox\payload]

    1. Publishes the service and the app (self-contained: the target PC doesn't need to install .NET).
    2. Gathers the module, the users' payload (Sunshine, virtual display and audio, ViGEmBus) and cloudflared.
    3. Generates the wizard images from assets\logo.png.
       -FriendExe uses an already signed friend program instead of compiling it.
    4. Compiles installer\LumenBox.iss with Inno Setup 6 (ISCC.exe).
    Does not need administrator rights.
#>
param(
    [string]$PayloadSource = 'D:\LumenBox\payload',
    [string]$Iscc,
    [string]$FriendExe
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$out = Join-Path $repo 'out'
$stage = Join-Path $out 'stage'
$app = Join-Path $stage 'app'
function Write-Step([string]$Text) { Write-Host "[$(Get-Date -f HH:mm:ss)] $Text" }

if (-not $Iscc) {
    $Iscc = @("$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe") |
        Where-Object { Test-Path $_ } | Select-Object -First 1
}
if (-not $Iscc) { throw 'Can''t find Inno Setup 6 (ISCC.exe).' }
$version = ([xml](Get-Content (Join-Path $repo 'Directory.Build.props') -Raw)).Project.PropertyGroup.Version | Select-Object -First 1

# Required payload
$need = @('Sunshine-Windows-AMD64-installer.msi', 'VirtualDisplayDriver\MttVDD.inf')
foreach ($n in $need) { if (-not (Test-Path (Join-Path $PayloadSource $n))) { throw "$n is missing in $PayloadSource." } }

if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force $app | Out-Null

# 1. Service and app
$dotnet = Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'
if (-not (Test-Path $dotnet)) {
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($cmd) { $dotnet = $cmd.Source } else { throw 'Can''t find dotnet.exe.' }
}
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'; $env:DOTNET_NOLOGO = '1'
# Remove stale Release build outputs (keeping obj\project.assets.json so NuGet restore stays cached)
# so WPF StartupObject (LumenBox.App.Program) and embedded manifests are always freshly generated.
foreach ($p in 'LumenBox.Core', 'LumenBox.Service', 'LumenBox.App') {
    foreach ($sub in 'bin\Release', 'obj\Release') {
        $dir = Join-Path $repo "src\$p\$sub"
        if (Test-Path $dir) { Remove-Item $dir -Recurse -Force }
    }
}
foreach ($p in 'LumenBox.Service', 'LumenBox.App') {
    Write-Step "Publishing $p..."
    & $dotnet publish (Join-Path $repo "src\$p\$p.csproj") -c Release -r win-x64 --self-contained true -o $app -nologo -v q `
        -nodeReuse:false -p:UseSharedCompilation=false -p:DebugType=none
    if ($LASTEXITCODE) { throw "Publishing $p failed." }
}
foreach ($bin in 'LumenBox.exe', 'LumenBox.Service.exe', 'ops.ps1', 'stats.ps1') {
    if (-not (Test-Path (Join-Path $app $bin))) { throw "Expected build output '$bin' is missing in $app." }
}

# The friend program. -FriendExe takes an already built (and signed) one, for example the artifact of the "Friend program" workflow.
if ($FriendExe) {
    if (-not (Test-Path -LiteralPath $FriendExe)) { throw "Can't find -FriendExe: $FriendExe" }
    Write-Step "Using the friend program $FriendExe..."
    $sig = Get-AuthenticodeSignature -LiteralPath $FriendExe
    if ($sig.Status -ne 'Valid') { Write-Warning "The friend program is not signed ($($sig.Status))." }
    Copy-Item -LiteralPath $FriendExe (Join-Path $app 'LumenBoxInvite.exe')
} else {
    Write-Step 'Compiling the friend program...'
    & (Join-Path $PSScriptRoot 'Build-Friend.ps1') -OutFile (Join-Path $app 'LumenBoxInvite.exe')
}

Write-Step 'Compiling LumenTermWrap.dll...'
& (Join-Path $PSScriptRoot 'Build-TermWrap.ps1') -OutFile (Join-Path $app 'LumenTermWrap.dll')
if (-not (Test-Path (Join-Path $app 'LumenTermWrap.dll'))) { throw 'Expected build output ''LumenTermWrap.dll'' is missing in stage.' }

# Optional native RDS protocol listener (falls back to RDP loopback if not present)
$msbuild = $null
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (Test-Path $vswhere) {
    $msbuild = & $vswhere -latest -products * -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\MSBuild.exe' 2>$null | Select-Object -First 1
}
if (-not $msbuild) {
    $cmd = Get-Command msbuild.exe -ErrorAction SilentlyContinue
    if ($cmd) { $msbuild = $cmd.Source }
}
if ($msbuild -and (Test-Path -LiteralPath $msbuild)) {
    Write-Step 'Compiling LumenRds.dll (Release|x64)...'
    $rdsProj = Join-Path $repo 'src\LumenRds\LumenRds.vcxproj'
    & $msbuild $rdsProj /p:Configuration=Release /p:Platform=x64 /m /nologo /v:minimal
    if ($LASTEXITCODE) { throw "Compiling LumenRds.dll failed (exit $LASTEXITCODE)." }
    $rdsDll = Join-Path $repo 'src\LumenRds\bin\x64\Release\LumenRds.dll'
    if (-not (Test-Path -LiteralPath $rdsDll)) { throw "Expected build output 'LumenRds.dll' is missing at $rdsDll." }
    Copy-Item -LiteralPath $rdsDll (Join-Path $app 'LumenRds.dll')
} else {
    Write-Warning 'MSBuild.exe not found; skipping LumenRds.dll (sessions will use RDP loopback fallback).'
}

# WARP broker (deployed by tools\Deploy-Broker.ps1): with it, nobody needs a Cloudflare account.
$brokerUrl = Join-Path $repo 'broker\url.txt'
if (Test-Path $brokerUrl) { Copy-Item $brokerUrl (Join-Path $app 'broker.txt'); Write-Step "WARP broker: $((Get-Content $brokerUrl -Raw).Trim())" }
else { Write-Step 'No WARP broker (broker\url.txt): each PC will have to set up its own organization.' }

# 2. Module, payload and cloudflared
Write-Step 'Copying the module and the payload...'
Copy-Item (Join-Path $repo 'LumenBox') (Join-Path $app 'LumenBox') -Recurse
Remove-Item (Join-Path $app 'LumenBox\config.json') -ErrorAction SilentlyContinue   # written by the installer
$pl = Join-Path $app 'payload'
New-Item -ItemType Directory -Force $pl | Out-Null
# VirtualMicDriver (Valve's Steam Streaming Microphone and Speakers drivers) is not redistributed: the module takes them
# from Steam's drivers folder on the PC (Get-LbHostMicDriverDir, Get-LbHostSpeakersDriverDir).
foreach ($i in 'Sunshine-Windows-AMD64-installer.msi', 'VirtualDisplayDriver', 'VirtualAudioDriver', 'ViGEmBus') {
    $src = Join-Path $PayloadSource $i
    if (Test-Path $src) { Copy-Item $src $pl -Recurse } else { Write-Warning "There is no $i in the payload: it won't go in the installer." }
}
$cf = Get-ChildItem $PayloadSource -Directory -Filter 'cloudflared-*' -ErrorAction SilentlyContinue | Sort-Object Name | Select-Object -Last 1 |
    ForEach-Object { Get-ChildItem $_.FullName -Filter cloudflared.exe } | Select-Object -First 1
if ($cf -and (Get-AuthenticodeSignature $cf.FullName).Status -eq 'Valid') { Copy-Item $cf.FullName $app }
else { Write-Warning 'No signed cloudflared.exe: the ''Share'' button won''t work.' }

# The .ps1 files have non-ASCII text: PowerShell 5.1 only reads them right as UTF-8 with BOM.
$bomUtf8 = New-Object Text.UTF8Encoding($true)
foreach ($f in @(Get-ChildItem $app -Recurse -Include *.ps1, *.psm1) + @(Get-Item (Join-Path $repo 'installer\Setup-LumenBox.ps1'))) {
    $dst = if ($f.DirectoryName -eq (Join-Path $repo 'installer')) { Join-Path $stage $f.Name } else { $f.FullName }
    $text = [IO.File]::ReadAllText($f.FullName, [Text.Encoding]::UTF8)
    [IO.File]::WriteAllText($dst, $text, $bomUtf8)
}
Copy-Item (Join-Path $repo 'installer\THIRD-PARTY.txt') $stage
Copy-Item (Join-Path $repo 'LICENSE') (Join-Path $stage 'LICENSE.txt')

# 3. Wizard images (dark background + logo)
Write-Step 'Wizard images...'
Add-Type -AssemblyName System.Drawing
$logo = [Drawing.Image]::FromFile((Join-Path $repo 'assets\logo.png'))
try {
    function New-WizardBmp([int]$W, [int]$H, [int]$LogoSize, [string]$Path) {
        $bmp = New-Object Drawing.Bitmap $W, $H
        $g = [Drawing.Graphics]::FromImage($bmp)
        $brush = $null
        try {
            $g.InterpolationMode = 'HighQualityBicubic'; $g.SmoothingMode = 'HighQuality'
            $rect = New-Object Drawing.Rectangle 0, 0, $W, $H
            $brush = New-Object Drawing.Drawing2D.LinearGradientBrush $rect, ([Drawing.Color]::FromArgb(255, 12, 16, 30)), ([Drawing.Color]::FromArgb(255, 26, 18, 48)), 90
            $g.FillRectangle($brush, $rect)
            $x = [int](($W - $LogoSize) / 2); $y = [int](($H - $LogoSize) / 2)
            $g.DrawImage($logo, $x, $y, $LogoSize, $LogoSize)
            $bmp.Save($Path, [Drawing.Imaging.ImageFormat]::Bmp)
        } finally {
            if ($brush) { $brush.Dispose() }
            $g.Dispose()
            $bmp.Dispose()
        }
    }
    New-WizardBmp 410 797 300 (Join-Path $stage 'wizard-large.bmp')
    New-WizardBmp 138 140 120 (Join-Path $stage 'wizard-small.bmp')
} finally { $logo.Dispose() }

# 4. Installer
Write-Step "Compiling the installer $version..."
$iss = Join-Path $repo 'installer\LumenBox.iss'
& $Iscc /Q "/DStage=$stage" "/DAppVersion=$version" $iss
if ($LASTEXITCODE) { throw "ISCC failed ($LASTEXITCODE)." }
$exe = Join-Path $out "LumenBox-Setup-$version.exe"
Write-Step "Done: $exe ($([math]::Round((Get-Item $exe).Length / 1MB, 1)) MB)"
