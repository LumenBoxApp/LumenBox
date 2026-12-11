#Requires -Version 5.1
<#
    Compiles the friend program ("LumenBox Friend", src\LumenBox.Invite) into one .exe.

      powershell -ExecutionPolicy Bypass -File tools\Build-Friend.ps1 -OutFile out\LumenBoxInvite.exe

    C# 5 with the .NET Framework csc that ships with Windows: the .exe works on any PC without installing anything.
    Used by Build-Installer.ps1 and by the GitHub Actions workflow (.github\workflows\friend.yml), which signs it.
#>
param([Parameter(Mandatory)][string]$OutFile)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$OutFile = [IO.Path]::GetFullPath($OutFile)
New-Item -ItemType Directory -Force (Split-Path $OutFile -Parent) | Out-Null
$version = ([xml](Get-Content (Join-Path $repo 'Directory.Build.props') -Raw)).Project.PropertyGroup.Version | Select-Object -First 1
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { throw "Can't find the .NET Framework compiler: $csc" }
$inv = Join-Path $repo 'src\LumenBox.Invite'

# Full version info (company, description, version): an .exe without it scores worse with antivirus software.
$verInfo = Join-Path ([IO.Path]::GetTempPath()) ("LumenBoxInvite.Version-$([guid]::NewGuid().ToString('N')).cs")
$asmVer = if (($version -split '\.').Count -lt 4) { "$version.0" } else { $version }
@"
[assembly: System.Reflection.AssemblyVersion("$asmVer")]
[assembly: System.Reflection.AssemblyFileVersion("$asmVer")]
[assembly: System.Reflection.AssemblyInformationalVersion("$version")]
[assembly: System.Reflection.AssemblyDescription("LumenBox Friend: connects to a friend's PC to play with Moonlight")]
[assembly: System.Reflection.AssemblyCompany("LumenBox")]
[assembly: System.Reflection.AssemblyCopyright("Copyright (c) LumenBox. GPL-3.0")]
"@ | Set-Content $verInfo -Encoding UTF8

# Translations (i18n\friend\<code>.json) as "friend.<code>.json" resources, plus the logo of the window's header.
$res = @(Get-ChildItem (Join-Path $repo 'i18n\friend') -Filter *.json | ForEach-Object { "/resource:$($_.FullName),friend.$($_.Name)" })
$res += "/resource:$(Join-Path $repo 'assets\logo-128.png'),friend.logo.png"

Push-Location ([IO.Path]::GetTempPath())   # csc looks for references in the current folder first
try {
    & $csc /nologo /target:winexe /optimize+ /codepage:65001 "/out:$OutFile" `
        "/win32icon:$(Join-Path $repo 'assets\LumenBox.ico')" "/win32manifest:$(Join-Path $inv 'invite.manifest')" `
        /r:System.ServiceProcess.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll `
        /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll @res (Join-Path $inv 'Invite.cs') $verInfo
    if ($LASTEXITCODE) { throw 'Compiling the friend program failed.' }
} finally { Pop-Location; Remove-Item $verInfo -ErrorAction SilentlyContinue }
Write-Host "Friend program: $OutFile (version $version)"
