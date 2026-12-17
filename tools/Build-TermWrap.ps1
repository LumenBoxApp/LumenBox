#Requires -Version 5.1
<#
    Compiles LumenTermWrap.dll (src\LumenTermWrap) into an x64 native DLL.

      powershell -ExecutionPolicy Bypass -File tools\Build-TermWrap.ps1 -OutFile out\LumenTermWrap.dll

    Static CRT (/MT) so svchost.exe needs no external VC++ redistributable.
    Used by tools\Build-Installer.ps1.
#>
param([Parameter(Mandatory)][string]$OutFile)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$OutFile = [IO.Path]::GetFullPath($OutFile)
New-Item -ItemType Directory -Force (Split-Path $OutFile -Parent) | Out-Null

function Find-VsDevCmd {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (Test-Path $vswhere) {
        $install = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath 2>$null | Select-Object -First 1
        if ($install) {
            $vcvars = Join-Path $install 'VC\Auxiliary\Build\vcvars64.bat'
            if (Test-Path $vcvars) { return $vcvars }
        }
    }
    foreach ($edition in 'BuildTools', 'Community', 'Professional', 'Enterprise') {
        foreach ($ver in '2022', '2019') {
            $vcvars = Join-Path ${env:ProgramFiles(x86)} "Microsoft Visual Studio\$ver\$edition\VC\Auxiliary\Build\vcvars64.bat"
            if (Test-Path $vcvars) { return $vcvars }
        }
    }
    return $null
}

$vcvars = Find-VsDevCmd
if (-not $vcvars) { throw 'Can''t find Visual Studio C++ x64 build tools (vcvars64.bat).' }

$srcDir = Join-Path $repo 'src\LumenTermWrap'
$cpp = Join-Path $srcDir 'LumenTermWrap.cpp'
$def = Join-Path $srcDir 'LumenTermWrap.def'
$rc = Join-Path $srcDir 'LumenTermWrap.rc'

$tmp = Join-Path ([IO.Path]::GetTempPath()) ("LumenTermWrap-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force $tmp | Out-Null
try {
    $res = Join-Path $tmp 'LumenTermWrap.res'
    $pdb = Join-Path $tmp 'LumenTermWrap.pdb'
    $obj = Join-Path $tmp 'LumenTermWrap.obj'
    $lib = Join-Path $tmp 'LumenTermWrap.lib'
    $cmd = "`"$vcvars`" >nul && rc /nologo /fo `"$res`" `"$rc`" && cl /nologo /O2 /MT /EHsc /W4 /WX /LD /Fo`"$obj`" `"$cpp`" `"$res`" /link /DEF:`"$def`" /OUT:`"$OutFile`" /IMPLIB:`"$lib`" /PDB:`"$pdb`" /OPT:REF /OPT:ICF"
    # vcvars64.bat calls vswhere.exe from PATH; the Visual Studio Installer folder usually isn't on it.
    $installer = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer'
    if ((Test-Path $installer) -and ($env:Path -notlike "*$installer*")) { $env:Path = "$installer;$env:Path" }
    # PowerShell 5.1 turns any stderr line of a native command into an error under 'Stop': judge by the exit code instead.
    $ErrorActionPreference = 'Continue'
    & cmd.exe /c "$cmd 2>&1"
    $code = $LASTEXITCODE
    $ErrorActionPreference = 'Stop'
    if ($code) { throw "Compiling LumenTermWrap.dll failed (exit $code)." }
} finally {
    Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
}
Write-Host "TermWrap DLL: $OutFile"
