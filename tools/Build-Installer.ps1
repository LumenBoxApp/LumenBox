#Requires -Version 5.1
<#
    Builds the LumenBox installer: out\LumenBox-Setup-<version>.exe

      powershell -ExecutionPolicy Bypass -File tools\Build-Installer.ps1 [-PayloadSource D:\LumenBox\payload]

    1. Publishes the service and the app (self-contained: the target PC doesn't need to install .NET).
    2. Gathers the module, the users' payload (Sunshine, virtual display and audio, ViGEmBus) and cloudflared.
    3. Generates the wizard images from assets\logo.png.
    4. Compiles installer\LumenBox.iss with Inno Setup 6 (ISCC.exe).
    No necesita administrador.
#>
param(
    [string]$PayloadSource = 'D:\LumenBox\payload',
    [string]$Iscc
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

# Payload obligatorio
$need = @('Sunshine-Windows-AMD64-installer.msi', 'VirtualDisplayDriver\MttVDD.inf')
foreach ($n in $need) { if (-not (Test-Path (Join-Path $PayloadSource $n))) { throw "$n is missing in $PayloadSource." } }

if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force $app | Out-Null

# 1. Service and app
$dotnet = Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'; $env:DOTNET_NOLOGO = '1'
foreach ($p in 'LumenBox.Service', 'LumenBox.App') {
    Write-Step "Publishing $p..."
    & $dotnet publish (Join-Path $repo "src\$p\$p.csproj") -c Release -r win-x64 --self-contained true -o $app -nologo -v q `
        -nodeReuse:false -p:UseSharedCompilation=false -p:DebugType=none
    if ($LASTEXITCODE) { throw "Publishing $p failed." }
}

# Template of the friend invitation .exe (C# 5, with the .NET Framework csc that ships with Windows: works on any PC without installing anything).
Write-Step 'Compiling the friend invitation program...'
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$inv = Join-Path $repo 'src\LumenBox.Invite'
# Full version info (company, description, version): an .exe without it scores worse with antivirus software.
$verInfo = Join-Path ([IO.Path]::GetTempPath()) 'LumenBoxInvite.Version.cs'
@"
[assembly: System.Reflection.AssemblyVersion("$version.0")]
[assembly: System.Reflection.AssemblyFileVersion("$version.0")]
[assembly: System.Reflection.AssemblyInformationalVersion("$version")]
[assembly: System.Reflection.AssemblyDescription("LumenBox Friend: connects to a friend's PC to play with Moonlight")]
[assembly: System.Reflection.AssemblyCompany("LumenBox")]
[assembly: System.Reflection.AssemblyCopyright("Copyright (c) LumenBox. MIT")]
"@ | Set-Content $verInfo -Encoding UTF8
# Translations of the friend program (i18n\friend\<code>.json), as "friend.<code>.json" resources.
$friendRes = @(Get-ChildItem (Join-Path $repo 'i18n\friend') -Filter *.json | ForEach-Object { "/resource:$($_.FullName),friend.$($_.Name)" })
$friendRes += "/resource:$(Join-Path $repo 'assets\logo-128.png'),friend.logo.png"   # the logo in the window's header
Push-Location ([IO.Path]::GetTempPath())   # csc looks for references in the current folder first
try {
    & $csc /nologo /target:winexe /optimize+ /codepage:65001 "/out:$(Join-Path $app 'LumenBoxInvite.exe')" `
        "/win32icon:$(Join-Path $repo 'assets\LumenBox.ico')" "/win32manifest:$(Join-Path $inv 'invite.manifest')" `
        /r:System.ServiceProcess.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll @friendRes (Join-Path $inv 'Invite.cs') $verInfo
    if ($LASTEXITCODE) { throw 'Compiling the invitation program failed (LumenBoxInvite.exe).' }
} finally { Pop-Location; Remove-Item $verInfo -ErrorAction SilentlyContinue }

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

# 3. Wizard images (dark background + logo)
Write-Step 'Wizard images...'
Add-Type -AssemblyName System.Drawing
$logo = [Drawing.Image]::FromFile((Join-Path $repo 'assets\logo.png'))
function New-WizardBmp([int]$W, [int]$H, [int]$LogoSize, [string]$Path) {
    $bmp = New-Object Drawing.Bitmap $W, $H
    $g = [Drawing.Graphics]::FromImage($bmp)
    $g.InterpolationMode = 'HighQualityBicubic'; $g.SmoothingMode = 'HighQuality'
    $rect = New-Object Drawing.Rectangle 0, 0, $W, $H
    $brush = New-Object Drawing.Drawing2D.LinearGradientBrush $rect, ([Drawing.Color]::FromArgb(255, 12, 16, 30)), ([Drawing.Color]::FromArgb(255, 26, 18, 48)), 90
    $g.FillRectangle($brush, $rect)
    $x = [int](($W - $LogoSize) / 2); $y = [int](($H - $LogoSize) / 2)
    $g.DrawImage($logo, $x, $y, $LogoSize, $LogoSize)
    $g.Dispose()
    $bmp.Save($Path, [Drawing.Imaging.ImageFormat]::Bmp); $bmp.Dispose()
}
New-WizardBmp 410 797 300 (Join-Path $stage 'wizard-large.bmp')
New-WizardBmp 138 140 120 (Join-Path $stage 'wizard-small.bmp')
$logo.Dispose()

# 4. Instalador
Write-Step "Compiling the installer $version..."
$iss = Join-Path $repo 'installer\LumenBox.iss'
& $Iscc /Q "/DStage=$stage" "/DAppVersion=$version" $iss
if ($LASTEXITCODE) { throw "ISCC failed ($LASTEXITCODE)." }
$exe = Join-Path $out "LumenBox-Setup-$version.exe"
Write-Step "Done: $exe ($([math]::Round((Get-Item $exe).Length / 1MB, 1)) MB)"
