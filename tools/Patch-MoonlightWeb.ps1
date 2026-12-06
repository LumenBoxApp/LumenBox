<#
    Patch for MoonlightWeb (linckosz): the touch controller joysticks stay fixed in place.
    Without the patch, each stick is born where the finger lands and follows it when it goes past the edge.

    With the patch, the center is always the stick's rest position (the one shown and chosen in "Customize the controller"),
    and the ball doesn't leave the ring.
    It affects everyone who connects through the browser (Android, iPhone, tablets).

    It must be run again after updating MoonlightWeb, because its installer restores the files. It can be run several times without problems.
    Needs administrator (it writes to Program Files). -Undo restores the originals.
#>
[CmdletBinding()] param([string]$Dir = 'C:\Program Files\MoonlightWeb\frontend', [switch]$Undo)
$ErrorActionPreference = 'Stop'
$mark = 'LumenBox: fixed joysticks'
$patched = [regex]::Escape($mark)
$backup = 'D:\LumenBox\moonlightweb-original'
$utf8 = New-Object Text.UTF8Encoding($false)

$files = [ordered]@{
    'js\stream\TouchPadState.js' = @(
        # Signature: the fixed center arrives as the last parameter.
        @{ Find = '(stickDown\(side, x, y, radius, now = performance\.now\(\))\) \{'
           Repl = '$1, center = null) { // ' + $mark },
        # The stick is born at its rest center, not under the finger.
        @{ Find = '(this\._sticks\.set\(side, \{\s*)x,(\s*)y,'
           Repl = '$1x: center ? center.x : x,$2y: center ? center.y : y,$2fixed: !!center,' },
        # If the finger lands far from the center, the stick is already tilted from the first moment.
        @{ Find = '(moved: false,\s*\}\);)(\s*)return true;'
           Repl = '$1$2if (center) this.stickMove(side, x, y);$2return true;' },
        # Fixed: the center doesn't follow the finger.
        @{ Find = 'stick\.x = ox;(\s*)stick\.y = oy;'
           Repl = 'if (!stick.fixed) { stick.x = ox;$1stick.y = oy; }' },
        # The ball is drawn inside the ring.
        @{ Find = '(\s*)return \{ x: stick\.x, y: stick\.y, kx: stick\.fingerX, ky: stick\.fingerY \};'
           Repl = '$1if (stick.fixed) { const dx = stick.fingerX - stick.x, dy = stick.fingerY - stick.y, d = Math.hypot(dx, dy), k = d > stick.radius ? stick.radius / d : 1; return { x: stick.x, y: stick.y, kx: stick.x + dx * k, ky: stick.y + dy * k }; }$1return { x: stick.x, y: stick.y, kx: stick.fingerX, ky: stick.fingerY };' }
    )
    'js\ui\TouchPadView.js' = @(
        @{ Find = 'this\._state\.stickDown\(zone\.side, x, y, zone\.radius\)'
           Repl = 'this._state.stickDown(zone.side, x, y, zone.radius, undefined, Number.isFinite(zone.restX) && Number.isFinite(zone.restY) ? { x: zone.restX, y: zone.restY } : null) /* ' + $mark + ' */' }
    )
}

if (-not (Test-Path $Dir)) { throw "Can't find MoonlightWeb in $Dir." }
New-Item -ItemType Directory -Force -Path $backup | Out-Null

foreach ($rel in $files.Keys) {
    $path = Join-Path $Dir $rel
    $bak = Join-Path $backup ($rel -replace '\\', '_')
    $text = [IO.File]::ReadAllText($path, $utf8)
    if ($Undo) {
        if ($text -notmatch $patched) { "${rel}: not patched, nothing to undo."; continue }
        if (-not (Test-Path $bak)) { throw "${rel}: the original copy is not there ($bak)." }
        Copy-Item $bak $path -Force
        "${rel}: original restored."
        continue
    }
    if ($text -match $patched) { "${rel}: it was already patched."; continue }
    # Every replacement must match exactly once; if MoonlightWeb changed its code, nothing is touched.
    $new = $text
    foreach ($p in $files[$rel]) {
        $n = ([regex]::Matches($new, $p.Find)).Count
        if ($n -ne 1) { throw "${rel}: the code is not the expected one ($n matches of '$($p.Find)'). This MoonlightWeb version needs the patch to be reviewed; I haven't changed anything." }
        $new = [regex]::Replace($new, $p.Find, $p.Repl)
    }
    Copy-Item $path $bak -Force
    [IO.File]::WriteAllText($path, $new, $utf8)
    "${rel}: patched (original in $bak)."
}
