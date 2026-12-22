#Requires -Version 5.1
<#
    LumenBox - fully isolated users for game streaming.

    Each isolated user is a lightweight Hyper-V VM with GPU-P:
      - its disk is a differencing disk on top of a Windows base image (the "Zygote"),
      - it has its own Windows, its own account and its own Sunshine,
      - a virtual display (Virtual Display Driver) to capture with NVENC,
      - and it reaches the network through a NAT on the host with its ports forwarded.

    Almost every command needs PowerShell as administrator.
#>

$ErrorActionPreference = 'Stop'

$script:ModuleRoot = $PSScriptRoot
$script:ConfigFile = Join-Path $PSScriptRoot 'config.json'
$script:GuestDir   = Join-Path $PSScriptRoot 'guest'
$script:Templates  = Join-Path $PSScriptRoot 'templates'

# Revision of the guest files (guest\VERSION). Bump it every time setup.ps1, LumenShot.cs, etc. change.
# Each user keeps in its instance.json the one it got (GuestVersion): if it is lower, the app offers "Update".
function Get-LbGuestRevision {
    try { [int]((Get-Content (Join-Path $script:GuestDir 'VERSION') -TotalCount 1).Trim()) } catch { 0 }
}

$script:GptBasic = '{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}'
$script:GptMsr   = '{e3c9e316-0b5c-4db8-817d-f92df00215ae}'
$script:GptEsp   = '{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}'

# =====================================================================
#  Utilities
# =====================================================================

function Write-LbInfo {
    param([string]$Message)
    Write-Host ('[{0:HH:mm:ss}] {1}' -f (Get-Date), $Message)
}

function Assert-LbAdmin {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal $id
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'This command needs PowerShell opened as administrator.'
    }
}

function Get-LumenBoxConfig {
    <# Configuration: defaults + whatever is in config.json next to the module. #>
    $cfg = [ordered]@{
        StorageRoot       = (Join-Path $env:SystemDrive 'LumenBox')
        PayloadDir        = ''              # empty = <StorageRoot>\payload (the installer puts it in the program folder)
        SwitchName        = 'LumenBox'
        NatName           = 'LumenBoxNAT'
        NetworkPrefix     = '192.168.250'   # internal /24 network; .1 is the host
        FirstHostOctet    = 10              # first user IP: .10
        DnsServers        = @()             # empty = the same DNS servers the host uses
        DefaultMemoryGB   = 8
        DefaultCpu        = 4
        DefaultGpuPercent = 50
        ZygoteDiskGB      = 256             # virtual (dynamic) size of each user's disk
        PortStart         = 42989           # always below 49152 (Hyper-V reserves ports there)
        PortStep          = 100
        DefaultBackend    = 'Hcs'           # Hcs = lightweight VM; HyperV = classic VM with GPU-P
        # Lightweight VMs (HCS): their own NAT network managed by the Host Network Service (HNS)
        LiteNetworkName   = 'LumenBoxLite'
        LiteNetworkPrefix = '192.168.251'   # /24 network; .1 is the host
    }
    if (Test-Path $script:ConfigFile) {
        $user = Get-Content $script:ConfigFile -Raw -Encoding UTF8 | ConvertFrom-Json
        foreach ($p in $user.PSObject.Properties) { $cfg[$p.Name] = $p.Value }
    }
    [pscustomobject]$cfg
}

function Get-LbPaths {
    $c = Get-LumenBoxConfig
    $root = $c.StorageRoot
    [pscustomobject]@{
        Root       = $root
        Iso        = Join-Path $root 'iso'
        Payload    = $(if ($c.PayloadDir) { [string]$c.PayloadDir } else { Join-Path $root 'payload' })
        Zygote     = Join-Path $root 'zygote'
        ZygoteVhd  = Join-Path $root 'zygote\zygote.vhdx'
        ZygoteInfo = Join-Path $root 'zygote\zygote.json'
        Instances  = Join-Path $root 'instances'
        Logs       = Join-Path $root 'logs'
    }
}

# Passwords of the isolated users.
#   New format "m:<base64>": machine DPAPI (LocalMachine), so the service (SYSTEM) can read them too.
#   They are protected by the permissions of instance.json (only SYSTEM and Administrators, see Save-LbInstance).
#   Old format (no prefix): DPAPI of the user that created it; still readable.
$script:SecretEntropy = [Text.Encoding]::UTF8.GetBytes('LumenBox/instance-secret/v1')

function Protect-LbSecret {
    param([string]$PlainText)
    Add-Type -AssemblyName System.Security
    $bytes = [Security.Cryptography.ProtectedData]::Protect([Text.Encoding]::UTF8.GetBytes($PlainText), $script:SecretEntropy,
        [Security.Cryptography.DataProtectionScope]::LocalMachine)
    'm:' + [Convert]::ToBase64String($bytes)
}

function Unprotect-LbSecret {
    param([string]$Protected)
    if ($Protected -like 'm:*') {
        Add-Type -AssemblyName System.Security
        $bytes = [Security.Cryptography.ProtectedData]::Unprotect([Convert]::FromBase64String($Protected.Substring(2)), $script:SecretEntropy,
            [Security.Cryptography.DataProtectionScope]::LocalMachine)
        return [Text.Encoding]::UTF8.GetString($bytes)
    }
    $ss = ConvertTo-SecureString $Protected
    $bstr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($ss)
    try { [Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr) }
    finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr) }
}

function New-LbPassword {
    param([ValidateRange(8, 128)][int]$Length = 16)
    $lower = 'abcdefghijkmnopqrstuvwxyz'; $upper = 'ABCDEFGHJKLMNPQRSTUVWXYZ'; $digits = '23456789'
    $all = $lower + $upper + $digits
    $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
    try {
        $bytes = New-Object byte[] $Length
        $rng.GetBytes($bytes)
    } finally { $rng.Dispose() }
    $chars = for ($i = 0; $i -lt $Length; $i++) { $all[$bytes[$i] % $all.Length] }
    # guarantees a lowercase letter, an uppercase letter and a digit
    $chars[0] = $lower[$bytes[0] % $lower.Length]
    $chars[1] = $upper[$bytes[1] % $upper.Length]
    $chars[2] = $digits[$bytes[2] % $digits.Length]
    -join $chars
}

function Test-LbTcp {
    param([string]$Address, [int]$Port, [int]$TimeoutMs = 1000)
    $client = New-Object Net.Sockets.TcpClient
    try {
        $ar = $client.BeginConnect($Address, $Port, $null, $null)
        if (-not $ar.AsyncWaitHandle.WaitOne($TimeoutMs)) { return $false }
        $client.EndConnect($ar)
        return $true
    } catch { return $false }
    finally { $client.Close() }
}

function Get-LbHostLanIPs {
    Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue |
        Where-Object { $_.IPAddress -notlike '127.*' -and $_.IPAddress -notlike '169.254.*' -and $_.InterfaceAlias -notlike 'vEthernet*' } |
        Select-Object -ExpandProperty IPAddress
}

function Get-LbHostDns {
    $c = Get-LumenBoxConfig
    if ($c.DnsServers -and @($c.DnsServers).Count -gt 0) { return @($c.DnsServers) }
    $dns = @()
    $route = Get-NetRoute -DestinationPrefix '0.0.0.0/0' -ErrorAction SilentlyContinue | Sort-Object RouteMetric | Select-Object -First 1
    if ($route) {
        $dns = @((Get-DnsClientServerAddress -InterfaceIndex $route.ifIndex -AddressFamily IPv4 -ErrorAction SilentlyContinue).ServerAddresses)
    }
    if (-not $dns -or $dns.Count -eq 0) { $dns = @('1.1.1.1', '8.8.8.8') }
    $dns
}

# =====================================================================
#  Ports (Sunshine uses several ports around the base port)
# =====================================================================

function Get-LbSunshinePorts {
    param([int]$BasePort)
    [pscustomobject]@{
        Tcp   = @(($BasePort - 5), $BasePort, ($BasePort + 21))                          # HTTPS, HTTP, RTSP
        Udp   = @(($BasePort + 9), ($BasePort + 10), ($BasePort + 11), ($BasePort + 13))  # video, control, audio, mic
        WebUi = $BasePort + 1                                                            # host only
    }
}

function Get-LbExcludedPortRanges {
    param([ValidateSet('tcp', 'udp')][string]$Protocol)
    foreach ($line in (netsh interface ipv4 show excludedportrange protocol=$Protocol)) {
        if ($line -match '^\s*(\d+)\s+(\d+)') { [pscustomobject]@{ Start = [int]$Matches[1]; End = [int]$Matches[2] } }
    }
}

function Get-LbForeignBasePorts {
    <# Base ports already used by others: the default Sunshine/GameStream port on the host.
       Those of other listening programs are ruled out by Test-LbPortFree. #>
    @(47989)
}

function Test-LbPortFree {
    param([int]$BasePort, [int[]]$ReservedBases = @())
    $p = Get-LbSunshinePorts $BasePort
    $all = @($p.Tcp) + @($p.Udp) + @($p.WebUi)
    # Hyper-V/WinNAT reserve random blocks in the dynamic range (49152-65535)
    if (($all | Measure-Object -Maximum).Maximum -ge 49152) { return $false }
    if (($all | Measure-Object -Minimum).Minimum -le 1024) { return $false }
    foreach ($b in $ReservedBases) { if ([math]::Abs($b - $BasePort) -lt 30) { return $false } }
    $exTcp = @(Get-LbExcludedPortRanges tcp); $exUdp = @(Get-LbExcludedPortRanges udp)
    foreach ($port in (@($p.Tcp) + @($p.WebUi))) { if ($exTcp | Where-Object { $port -ge $_.Start -and $port -le $_.End }) { return $false } }
    foreach ($port in $p.Udp) { if ($exUdp | Where-Object { $port -ge $_.Start -and $port -le $_.End }) { return $false } }
    $listening = @(Get-NetTCPConnection -State Listen -ErrorAction SilentlyContinue | Select-Object -ExpandProperty LocalPort) +
                 @(Get-NetUDPEndpoint -ErrorAction SilentlyContinue | Select-Object -ExpandProperty LocalPort)
    foreach ($port in $all) { if ($listening -contains $port) { return $false } }
    return $true
}

# =====================================================================
#  GPU-P: partitionable GPU and host driver
# =====================================================================

function Get-LbPartitionableGpu {
    $cmd = Get-Command Get-VMHostPartitionableGpu -ErrorAction SilentlyContinue
    if (-not $cmd) { $cmd = Get-Command Get-VMPartitionableGpu -ErrorAction SilentlyContinue }
    if (-not $cmd) { throw 'This version of Hyper-V doesn''t have the GPU-P commands.' }
    $gpus = @(& $cmd)
    if ($gpus.Count -eq 0) { throw 'Hyper-V doesn''t see any partitionable GPU (GPU-P).' }
    $nvidia = @($gpus | Where-Object { $_.Name -match 'VEN_10DE' })
    if ($nvidia.Count -gt 0) { return $nvidia[0] }
    $gpus[0]
}

function Get-LbGpuServiceStoreDir {
    <# DriverStore folder of the kernel service the GPU uses (nvlddmkm on NVIDIA), from its ImagePath. Null if unknown. #>
    param([Parameter(Mandatory)][string]$PnpId)
    try {
        $svc = (Get-ItemProperty -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Enum\$PnpId" -Name Service -ErrorAction Stop).Service
        if (-not $svc) { return $null }
        $image = (Get-ItemProperty -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Services\$svc" -Name ImagePath -ErrorAction Stop).ImagePath
        $m = [regex]::Match([string]$image, 'DriverStore\\FileRepository\\(?<dir>[^\\]+)\\', 'IgnoreCase')
        if (-not $m.Success) { return $null }
        $dir = Join-Path $env:SystemRoot "System32\DriverStore\FileRepository\$($m.Groups['dir'].Value)"
        if (-not (Test-Path -LiteralPath $dir)) { return $null }
        return $dir.ToLower()
    } catch { return $null }
}

function Get-LbGpuDriverFiles {
    <# Files of the host GPU driver, the way Easy-GPU-PV does it. #>
    param([Parameter(Mandatory)][string]$GpuInstancePath)
    $m = [regex]::Match($GpuInstancePath, 'PCI#(?<hw>[^#]+)#(?<inst>[^#]+)#', 'IgnoreCase')
    if (-not $m.Success) { throw "I don't understand the GPU path: $GpuInstancePath" }
    $pnpId = ('PCI\{0}\{1}' -f $m.Groups['hw'].Value, $m.Groups['inst'].Value).ToUpper()
    Write-LbInfo "Looking for the driver files of $pnpId (takes about a minute)..."
    $needle = $pnpId.Replace('\', '\\')
    $paths = @(Get-WmiObject Win32_PNPSignedDriverCIMDataFile |
        Where-Object { $_.Antecedent -like "*$needle*" } |
        ForEach-Object { (($_.Dependent -split '=', 2)[1]).Trim('"') -replace '\\\\', '\' })
    if ($paths.Count -eq 0) { throw "Can't find the driver files of $pnpId." }
    $stores = @($paths | Where-Object { $_ -like '*\driverstore\filerepository\*' } |
        ForEach-Object { ($_ -split '\\')[0..5] -join '\' } | Sort-Object -Unique)
    # WMI can report a different driver package than the one the GPU's kernel service loads (leftover packages,
    # an update waiting for a restart). The guest needs the loaded one, so also copy the service's folder.
    $loaded = Get-LbGpuServiceStoreDir -PnpId $pnpId
    if ($loaded -and -not ($stores | Where-Object { $_ -eq $loaded })) {
        $wmiNames = if ($stores.Count) { ($stores | ForEach-Object { Split-Path $_ -Leaf }) -join ', ' } else { 'none' }
        Write-LbInfo "Windows reports the driver $wmiNames, but the GPU service loads $(Split-Path $loaded -Leaf): copying that one too."
        $stores = @($stores) + $loaded
    }
    $files = @($paths | Where-Object { $_ -notlike '*\driverstore\*' -and $_ -notlike '*\inf\*' -and $_ -notlike '*\lxss\*' } | Sort-Object -Unique)
    [pscustomobject]@{ PnpId = $pnpId; StoreDirs = $stores; Files = $files }
}

function Copy-LbGpuDriver {
    param([Parameter(Mandatory)][string]$WindowsDrive, [Parameter(Mandatory)]$DriverFiles, [switch]$RemoveOld)
    $repo = Join-Path $WindowsDrive 'Windows\System32\HostDriverStore\FileRepository'
    New-Item -ItemType Directory -Force $repo | Out-Null
    $keep = @($DriverFiles.StoreDirs | ForEach-Object { Split-Path $_ -Leaf })
    if ($RemoveOld) {
        Get-ChildItem $repo -Directory | Where-Object { $keep -notcontains $_.Name } | ForEach-Object {
            Write-LbInfo "Removing the old driver $($_.Name)..."
            Remove-Item $_.FullName -Recurse -Force
        }
    }
    foreach ($dir in $DriverFiles.StoreDirs) {
        $leaf = Split-Path $dir -Leaf
        $dest = Join-Path $repo $leaf
        Write-LbInfo "Copying $leaf..."
        & robocopy.exe $dir $dest /E /R:1 /W:1 /NFL /NDL /NJH /NJS /NP | Out-Null
        if ($LASTEXITCODE -ge 8) { throw "robocopy failed copying $leaf ($LASTEXITCODE)." }
    }
    foreach ($f in $DriverFiles.Files) {
        if (-not (Test-Path $f)) { continue }
        $dest = Join-Path $WindowsDrive $f.Substring(3)   # without 'c:\'
        New-Item -ItemType Directory -Force (Split-Path $dest) | Out-Null
        Copy-Item -Path $f -Destination $dest -Force
    }
}

# =====================================================================
#  Lightweight VMs: Host Compute Service (HCS) and Host Compute Network (HCN)
#  This is what Windows Sandbox and WSL2 use. The guest RAM comes from the host's
#  virtual memory on demand (it is not reserved up front), the GPU is shared through
#  GPU-PV without a fixed slice, and the VM does not show up in Hyper-V Manager.
# =====================================================================

function Add-LbHcsType {
    if ('LbHcs' -as [type]) { return }
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public class LbHcsException : Exception {
    public LbHcsException(int hr, string detail)
        : base(string.Format("0x{0:X8}{1}", hr, string.IsNullOrEmpty(detail) ? "" : " " + detail)) { HResult = hr; }
}

// computecore.dll: each call uses its own operation and waits for it to finish.
public static class LbHcs {
    [DllImport("computecore.dll", ExactSpelling = true)] static extern IntPtr HcsCreateOperation(IntPtr context, IntPtr callback);
    [DllImport("computecore.dll", ExactSpelling = true)] static extern void HcsCloseOperation(IntPtr operation);
    [DllImport("computecore.dll", ExactSpelling = true)] static extern int HcsWaitForOperationResult(IntPtr operation, uint timeoutMs, out IntPtr resultDocument);
    [DllImport("computecore.dll", ExactSpelling = true, CharSet = CharSet.Unicode)] static extern int HcsCreateComputeSystem(string id, string configuration, IntPtr operation, IntPtr securityDescriptor, out IntPtr computeSystem);
    [DllImport("computecore.dll", ExactSpelling = true, CharSet = CharSet.Unicode)] static extern int HcsOpenComputeSystem(string id, uint requestedAccess, out IntPtr computeSystem);
    [DllImport("computecore.dll", ExactSpelling = true)] static extern void HcsCloseComputeSystem(IntPtr computeSystem);
    [DllImport("computecore.dll", ExactSpelling = true, CharSet = CharSet.Unicode)] static extern int HcsStartComputeSystem(IntPtr computeSystem, IntPtr operation, string options);
    [DllImport("computecore.dll", ExactSpelling = true, CharSet = CharSet.Unicode)] static extern int HcsShutDownComputeSystem(IntPtr computeSystem, IntPtr operation, string options);
    [DllImport("computecore.dll", ExactSpelling = true, CharSet = CharSet.Unicode)] static extern int HcsTerminateComputeSystem(IntPtr computeSystem, IntPtr operation, string options);
    [DllImport("computecore.dll", ExactSpelling = true, CharSet = CharSet.Unicode)] static extern int HcsModifyComputeSystem(IntPtr computeSystem, IntPtr operation, string configuration, IntPtr identity);
    [DllImport("computecore.dll", ExactSpelling = true, CharSet = CharSet.Unicode)] static extern int HcsGetComputeSystemProperties(IntPtr computeSystem, IntPtr operation, string propertyQuery);
    [DllImport("computecore.dll", ExactSpelling = true, CharSet = CharSet.Unicode)] static extern int HcsEnumerateComputeSystems(string query, IntPtr operation);
    [DllImport("computecore.dll", ExactSpelling = true, CharSet = CharSet.Unicode)] static extern int HcsGrantVmAccess(string vmId, string filePath);
    [DllImport("computecore.dll", ExactSpelling = true, CharSet = CharSet.Unicode)] static extern int HcsRevokeVmAccess(string vmId, string filePath);
    [DllImport("computecore.dll", ExactSpelling = true, CharSet = CharSet.Unicode)] static extern int HcsGetServiceProperties(string propertyQuery, out IntPtr result);

    const uint GenericAll = 0x10000000;
    delegate int Call(IntPtr operation);

    // The result document isn't freed: it is small, and the documentation (LocalFree) and WSL (CoTaskMem) disagree.
    static string Run(Call call, uint timeoutMs) {
        IntPtr op = HcsCreateOperation(IntPtr.Zero, IntPtr.Zero);
        if (op == IntPtr.Zero) throw new OutOfMemoryException("HcsCreateOperation");
        try {
            int hr = call(op);
            if (hr < 0) throw new LbHcsException(hr, null);
            IntPtr doc;
            hr = HcsWaitForOperationResult(op, timeoutMs, out doc);
            string text = doc == IntPtr.Zero ? null : Marshal.PtrToStringUni(doc);
            if (hr < 0) throw new LbHcsException(hr, text);
            return text;
        } finally { HcsCloseOperation(op); }
    }

    static IntPtr Open(string id) {
        IntPtr cs;
        int hr = HcsOpenComputeSystem(id, GenericAll, out cs);
        if (hr < 0) throw new LbHcsException(hr, "HcsOpenComputeSystem " + id);
        return cs;
    }

    // Creates and starts with the same handle (a VM created and not started could vanish when its last handle closes).
    // If it doesn't start, it is destroyed.
    public static void CreateStart(string id, string configuration, uint timeoutMs) {
        IntPtr cs = IntPtr.Zero;
        try {
            Run(delegate(IntPtr op) { return HcsCreateComputeSystem(id, configuration, op, IntPtr.Zero, out cs); }, timeoutMs);
            try { Run(delegate(IntPtr op) { return HcsStartComputeSystem(cs, op, null); }, timeoutMs); }
            catch {
                try { Run(delegate(IntPtr op) { return HcsTerminateComputeSystem(cs, op, null); }, 60000); } catch { }
                throw;
            }
        } finally { if (cs != IntPtr.Zero) HcsCloseComputeSystem(cs); }
    }
    public static string Start(string id, uint timeoutMs) {
        IntPtr cs = Open(id);
        try { return Run(delegate(IntPtr op) { return HcsStartComputeSystem(cs, op, null); }, timeoutMs); }
        finally { HcsCloseComputeSystem(cs); }
    }
    public static string ShutDown(string id, string options, uint timeoutMs) {
        IntPtr cs = Open(id);
        try { return Run(delegate(IntPtr op) { return HcsShutDownComputeSystem(cs, op, options); }, timeoutMs); }
        finally { HcsCloseComputeSystem(cs); }
    }
    public static string Terminate(string id, uint timeoutMs) {
        IntPtr cs = Open(id);
        try { return Run(delegate(IntPtr op) { return HcsTerminateComputeSystem(cs, op, null); }, timeoutMs); }
        finally { HcsCloseComputeSystem(cs); }
    }
    public static string Modify(string id, string request, uint timeoutMs) {
        IntPtr cs = Open(id);
        try { return Run(delegate(IntPtr op) { return HcsModifyComputeSystem(cs, op, request, IntPtr.Zero); }, timeoutMs); }
        finally { HcsCloseComputeSystem(cs); }
    }
    public static string Properties(string id, string query, uint timeoutMs) {
        IntPtr cs = Open(id);
        try { return Run(delegate(IntPtr op) { return HcsGetComputeSystemProperties(cs, op, query); }, timeoutMs); }
        finally { HcsCloseComputeSystem(cs); }
    }
    public static string Enumerate(string query, uint timeoutMs) {
        return Run(delegate(IntPtr op) { return HcsEnumerateComputeSystems(query, op); }, timeoutMs);
    }
    public static void GrantVmAccess(string vmId, string path) {
        int hr = HcsGrantVmAccess(vmId, path);
        if (hr < 0) throw new LbHcsException(hr, "HcsGrantVmAccess " + path);
    }
    public static void RevokeVmAccess(string vmId, string path) {
        int hr = HcsRevokeVmAccess(vmId, path);
        if (hr < 0) throw new LbHcsException(hr, "HcsRevokeVmAccess " + path);
    }
    public static string ServiceProperties(string query) {
        IntPtr p;
        int hr = HcsGetServiceProperties(query, out p);
        string text = p == IntPtr.Zero ? null : Marshal.PtrToStringUni(p);
        if (hr < 0) throw new LbHcsException(hr, text);
        return text;
    }
}

// computenetwork.dll: networks and endpoints of the Host Network Service (HNS).
public static class LbHcn {
    [DllImport("computenetwork.dll", ExactSpelling = true, CharSet = CharSet.Unicode)] static extern int HcnCreateNetwork(ref Guid id, string settings, out IntPtr network, out IntPtr errorRecord);
    [DllImport("computenetwork.dll", ExactSpelling = true, CharSet = CharSet.Unicode)] static extern int HcnOpenNetwork(ref Guid id, out IntPtr network, out IntPtr errorRecord);
    [DllImport("computenetwork.dll", ExactSpelling = true)] static extern int HcnCloseNetwork(IntPtr network);
    [DllImport("computenetwork.dll", ExactSpelling = true, CharSet = CharSet.Unicode)] static extern int HcnDeleteNetwork(ref Guid id, out IntPtr errorRecord);
    [DllImport("computenetwork.dll", ExactSpelling = true, CharSet = CharSet.Unicode)] static extern int HcnEnumerateNetworks(string query, out IntPtr networks, out IntPtr errorRecord);
    [DllImport("computenetwork.dll", ExactSpelling = true, CharSet = CharSet.Unicode)] static extern int HcnQueryNetworkProperties(IntPtr network, string query, out IntPtr properties, out IntPtr errorRecord);
    [DllImport("computenetwork.dll", ExactSpelling = true, CharSet = CharSet.Unicode)] static extern int HcnCreateEndpoint(IntPtr network, ref Guid id, string settings, out IntPtr endpoint, out IntPtr errorRecord);
    [DllImport("computenetwork.dll", ExactSpelling = true, CharSet = CharSet.Unicode)] static extern int HcnOpenEndpoint(ref Guid id, out IntPtr endpoint, out IntPtr errorRecord);
    [DllImport("computenetwork.dll", ExactSpelling = true)] static extern int HcnCloseEndpoint(IntPtr endpoint);
    [DllImport("computenetwork.dll", ExactSpelling = true, CharSet = CharSet.Unicode)] static extern int HcnDeleteEndpoint(ref Guid id, out IntPtr errorRecord);
    [DllImport("computenetwork.dll", ExactSpelling = true, CharSet = CharSet.Unicode)] static extern int HcnEnumerateEndpoints(string query, out IntPtr endpoints, out IntPtr errorRecord);
    [DllImport("computenetwork.dll", ExactSpelling = true, CharSet = CharSet.Unicode)] static extern int HcnQueryEndpointProperties(IntPtr endpoint, string query, out IntPtr properties, out IntPtr errorRecord);

    public const string DefaultQuery = "{\"SchemaVersion\":{\"Major\":2,\"Minor\":0},\"Flags\":0}";

    static string Take(IntPtr p) {
        if (p == IntPtr.Zero) return null;
        string s = Marshal.PtrToStringUni(p);
        Marshal.FreeCoTaskMem(p);
        return s;
    }
    static void Check(int hr, IntPtr error, string what) {
        string e = Take(error);
        if (hr < 0) throw new LbHcsException(hr, what + (e == null ? "" : " " + e));
    }

    public static string ListNetworks(string query) {
        IntPtr list, e;
        Check(HcnEnumerateNetworks(query ?? DefaultQuery, out list, out e), e, "HcnEnumerateNetworks");
        return Take(list);
    }
    public static string GetNetwork(Guid id) {
        IntPtr n, e, p, e2;
        Check(HcnOpenNetwork(ref id, out n, out e), e, "HcnOpenNetwork");
        try { Check(HcnQueryNetworkProperties(n, DefaultQuery, out p, out e2), e2, "HcnQueryNetworkProperties"); return Take(p); }
        finally { HcnCloseNetwork(n); }
    }
    public static string CreateNetwork(Guid id, string settings) {
        IntPtr n, e, p, e2;
        Check(HcnCreateNetwork(ref id, settings, out n, out e), e, "HcnCreateNetwork");
        try { Check(HcnQueryNetworkProperties(n, DefaultQuery, out p, out e2), e2, "HcnQueryNetworkProperties"); return Take(p); }
        finally { HcnCloseNetwork(n); }
    }
    public static void DeleteNetwork(Guid id) {
        IntPtr e;
        Check(HcnDeleteNetwork(ref id, out e), e, "HcnDeleteNetwork");
    }
    public static string ListEndpoints(string query) {
        IntPtr list, e;
        Check(HcnEnumerateEndpoints(query ?? DefaultQuery, out list, out e), e, "HcnEnumerateEndpoints");
        return Take(list);
    }
    public static string GetEndpoint(Guid id) {
        IntPtr ep, e, p, e2;
        Check(HcnOpenEndpoint(ref id, out ep, out e), e, "HcnOpenEndpoint");
        try { Check(HcnQueryEndpointProperties(ep, DefaultQuery, out p, out e2), e2, "HcnQueryEndpointProperties"); return Take(p); }
        finally { HcnCloseEndpoint(ep); }
    }
    public static string CreateEndpoint(Guid networkId, Guid id, string settings) {
        IntPtr n, e, ep, e2, p, e3;
        Check(HcnOpenNetwork(ref networkId, out n, out e), e, "HcnOpenNetwork");
        try {
            Check(HcnCreateEndpoint(n, ref id, settings, out ep, out e2), e2, "HcnCreateEndpoint");
            try { Check(HcnQueryEndpointProperties(ep, DefaultQuery, out p, out e3), e3, "HcnQueryEndpointProperties"); return Take(p); }
            finally { HcnCloseEndpoint(ep); }
        } finally { HcnCloseNetwork(n); }
    }
    public static void DeleteEndpoint(Guid id) {
        IntPtr e;
        Check(HcnDeleteEndpoint(ref id, out e), e, "HcnDeleteEndpoint");
    }
}
'@
}

function ConvertTo-LbJson { param($InputObject) ConvertTo-Json -InputObject $InputObject -Depth 12 -Compress }

function Format-LbMac {
    <# 00155DAABBCC -> 00-15-5D-AA-BB-CC (HCS and HNS format) #>
    param([string]$Mac)
    (($Mac -replace '[-:]', '').ToUpper() -split '(..)' | Where-Object { $_ }) -join '-'
}

function Get-LbHcsErrorCode {
    <# HRESULT (signed) of a LbHcs/LbHcn exception; .NET calls arrive wrapped in MethodInvocationException. #>
    param($ErrorRecord)
    $ex = $ErrorRecord.Exception
    while ($ex -and -not ($ex -is [LbHcsException])) { $ex = $ex.InnerException }
    if ($ex) { [int]$ex.HResult } else { $null }
}

function Test-LbHcsNotFound {
    <# Is the error HCS_E_SYSTEM_NOT_FOUND? computecore.dll reports it as 0x8037010E and vmcompute.dll as 0xC037010E. #>
    param($ErrorRecord)
    $code = Get-LbHcsErrorCode $ErrorRecord
    ($null -ne $code) -and (($code -band 0x3FFFFFFF) -eq 0x0037010E)
}

function Get-LbLiteNetwork {
    <# NAT network of the lightweight VMs (HNS properties), or $null if it doesn't exist. #>
    Add-LbHcsType
    $name = (Get-LumenBoxConfig).LiteNetworkName
    $query = ConvertTo-LbJson ([ordered]@{ SchemaVersion = [ordered]@{ Major = 2; Minor = 0 }; Flags = 0; Filter = (ConvertTo-LbJson @{ Name = $name }) })
    $raw = [LbHcn]::ListNetworks($query)
    if (-not $raw) { return $null }
    $ids = ConvertFrom-Json $raw
    foreach ($id in @($ids)) {
        if (-not $id) { continue }
        $net = [LbHcn]::GetNetwork([guid]"$id") | ConvertFrom-Json
        if ($net.Name -eq $name) { return $net }
    }
    $null
}

function Initialize-LbLiteNetwork {
    <# Creates (if missing) the HNS NAT network for the lightweight VMs. The host gets .1. #>
    $net = Get-LbLiteNetwork
    if ($net) { return $net }
    $c = Get-LumenBoxConfig
    $prefix = $c.LiteNetworkPrefix
    Write-LbInfo "Creating the NAT network '$($c.LiteNetworkName)' ($prefix.0/24) with the Host Network Service..."
    $settings = [ordered]@{
        SchemaVersion = [ordered]@{ Major = 2; Minor = 0 }
        Name          = $c.LiteNetworkName
        Type          = 'NAT'
        Ipams         = @([ordered]@{
            Type    = 'Static'
            Subnets = @([ordered]@{
                IpAddressPrefix = "$prefix.0/24"
                Routes          = @([ordered]@{ NextHop = "$prefix.1"; DestinationPrefix = '0.0.0.0/0' })
            })
        })
    }
    try {
        [LbHcn]::CreateNetwork([guid]::NewGuid(), (ConvertTo-LbJson $settings)) | ConvertFrom-Json
    } catch {
        # Two users starting at the same time race to create it: if the other one won, use its network.
        for ($i = 0; $i -lt 10; $i++) {
            $net = Get-LbLiteNetwork
            if ($net) { return $net }
            Start-Sleep -Milliseconds 500
        }
        throw
    }
}

function Get-LbLiteEndpoint {
    param([string]$EndpointId)
    if (-not $EndpointId) { return $null }
    Add-LbHcsType
    try { [LbHcn]::GetEndpoint([guid]$EndpointId) | ConvertFrom-Json } catch { $null }
}

function New-LbLiteEndpoint {
    <#
        The user's endpoint on the NAT network: its IP, its MAC and the Sunshine ports forwarded from the host.
        Uses the id saved in the user, so it can be recreated identically if HNS loses it (for example, after a host restart).
        Without a MAC in the user, HNS assigns one from its range.
    #>
    param($Instance)
    $net = Initialize-LbLiteNetwork
    $ports = Get-LbSunshinePorts $Instance.Port
    $policies = New-Object System.Collections.ArrayList
    foreach ($pt in $ports.Tcp) { [void]$policies.Add([ordered]@{ Type = 'PortMapping'; Settings = [ordered]@{ Protocol = 6; InternalPort = $pt; ExternalPort = $pt } }) }
    foreach ($pt in $ports.Udp) { [void]$policies.Add([ordered]@{ Type = 'PortMapping'; Settings = [ordered]@{ Protocol = 17; InternalPort = $pt; ExternalPort = $pt } }) }
    $settings = [ordered]@{
        SchemaVersion      = [ordered]@{ Major = 2; Minor = 0 }
        HostComputeNetwork = [string]$net.ID
        IpConfigurations   = @([ordered]@{ IpAddress = $Instance.Ip; PrefixLength = [int]$Instance.PrefixLength })
        Routes             = @([ordered]@{ NextHop = $Instance.Gateway; DestinationPrefix = '0.0.0.0/0' })
        Dns                = [ordered]@{ ServerList = @($Instance.Dns) }
        Policies           = @($policies)
    }
    if ($Instance.Mac) { $settings.MacAddress = Format-LbMac $Instance.Mac }
    $id = if ($Instance.EndpointId) { [guid]$Instance.EndpointId } else { [guid]::NewGuid() }
    [LbHcn]::CreateEndpoint([guid]$net.ID, $id, (ConvertTo-LbJson $settings)) | ConvertFrom-Json
}

function Remove-LbLiteEndpoint {
    param([string]$EndpointId)
    if (-not $EndpointId) { return }
    Add-LbHcsType
    try { [LbHcn]::DeleteEndpoint([guid]$EndpointId) } catch { Write-Verbose "Endpoint ${EndpointId}: $($_.Exception.Message)" }
}

function Get-LbBackend {
    <# 'Hcs' (lightweight VM), 'Session' (concurrent Windows user session), or 'HyperV' (classic VM). Legacy users without Backend default to HyperV. #>
    param($Instance)
    if ($Instance -and ($Instance.PSObject.Properties.Name -contains 'Backend') -and $Instance.Backend) { [string]$Instance.Backend } else { 'HyperV' }
}

function Add-LbSessionType {
    if ('LbSession' -as [type]) { return }
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class LbSession {
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WTS_SESSION_INFOW {
        public int SessionId;
        public IntPtr pWinStationName;
        public int State;
    }

    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool WTSEnumerateSessionsW(IntPtr hServer, int reserved, int version, out IntPtr ppSessionInfo, out int pCount);

    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool WTSQuerySessionInformationW(IntPtr hServer, int sessionId, int infoClass, out IntPtr ppBuffer, out int pBytesReturned);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    static extern bool WTSLogoffSession(IntPtr hServer, int sessionId, bool bWait);

    [DllImport("wtsapi32.dll")]
    static extern void WTSFreeMemory(IntPtr pMemory);

    [DllImport("kernel32.dll")]
    public static extern uint WTSGetActiveConsoleSessionId();

    static string GetUserName(int sessionId) {
        IntPtr buf;
        int bytes;
        if (!WTSQuerySessionInformationW(IntPtr.Zero, sessionId, 5, out buf, out bytes)) return null;
        try { return Marshal.PtrToStringUni(buf); }
        finally { WTSFreeMemory(buf); }
    }

    public static int FindSessionId(string windowsUser) {
        if (string.IsNullOrEmpty(windowsUser)) return 0;
        IntPtr ptr;
        int count;
        if (!WTSEnumerateSessionsW(IntPtr.Zero, 0, 1, out ptr, out count)) return -1;
        try {
            int size = Marshal.SizeOf(typeof(WTS_SESSION_INFOW));
            int disconnected = 0;
            for (int i = 0; i < count; i++) {
                IntPtr itemPtr = new IntPtr(ptr.ToInt64() + (long)i * size);
                WTS_SESSION_INFOW info = (WTS_SESSION_INFOW)Marshal.PtrToStructure(itemPtr, typeof(WTS_SESSION_INFOW));
                if (info.SessionId <= 0) continue;
                string user = GetUserName(info.SessionId);
                if (!string.Equals(user, windowsUser, StringComparison.OrdinalIgnoreCase)) continue;
                if (info.State == 0 || info.State == 1) return info.SessionId;
                if (info.State == 4) disconnected = info.SessionId;
            }
            return disconnected;
        } finally { WTSFreeMemory(ptr); }
    }

    public static int LogoffNonConsole(int sessionId) {
        if (sessionId <= 0) return 0;
        uint console = WTSGetActiveConsoleSessionId();
        if (console != 0xFFFFFFFF && (uint)sessionId == console) return -2;
        if (WTSLogoffSession(IntPtr.Zero, sessionId, false)) return 0;
        int err = Marshal.GetLastWin32Error();
        return (err == 7022 || err == 2) ? 0 : err;
    }
}
'@
}

function Get-LbSessionState {
    <# State of a concurrent Windows user session (Backend = 'Session'): 'Running', 'Off', or 'Unknown', plus SessionId. #>
    param([string]$WindowsUser)
    if (-not $WindowsUser) { return [pscustomobject]@{ State = 'Unknown'; SessionId = $null } }
    Add-LbSessionType
    $sid = [LbSession]::FindSessionId($WindowsUser)
    if ($sid -lt 0) { return [pscustomobject]@{ State = 'Unknown'; SessionId = $null } }
    if ($sid -gt 0) { return [pscustomobject]@{ State = 'Running'; SessionId = $sid } }
    [pscustomobject]@{ State = 'Off'; SessionId = $null }
}

function Stop-LbSession {
    <# Stops a Session instance: kills its isolated Sunshine and RDP helper (verifying process names), logs off its non-console session, and clears runtime.json. #>
    param($Instance)
    Add-LbSessionType
    $dir = Get-LbInstanceDir $Instance.Name
    $rtFile = Join-Path $dir 'runtime.json'
    $rt = $null
    if (Test-Path -LiteralPath $rtFile) {
        try { $rt = Get-Content -LiteralPath $rtFile -Raw -Encoding UTF8 | ConvertFrom-Json } catch { }
    }
    $st = Get-LbSessionState $Instance.WindowsUser
    $sid = if ($st.SessionId) { [int]$st.SessionId } elseif ($rt -and $rt.PSObject.Properties.Name -contains 'SessionId' -and $rt.SessionId) { [int]$rt.SessionId } else { 0 }

    if ($rt -and $rt.PSObject.Properties.Name -contains 'SunshinePid' -and $rt.SunshinePid) {
        $p = Get-Process -Id ([int]$rt.SunshinePid) -ErrorAction SilentlyContinue
        if ($p -and $p.ProcessName -eq 'sunshine') { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
    }
    if ($sid -gt 0) {
        Get-Process -Name 'sunshine' -ErrorAction SilentlyContinue | Where-Object { $_.SessionId -eq $sid } |
            Stop-Process -Force -ErrorAction SilentlyContinue
    }
    if ($rt -and $rt.PSObject.Properties.Name -contains 'RdpPid' -and $rt.RdpPid) {
        $p = Get-Process -Id ([int]$rt.RdpPid) -ErrorAction SilentlyContinue
        if ($p -and $p.ProcessName -in 'LumenBox', 'LumenBox.Service') { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
    }

    $latest = Get-LbSessionState $Instance.WindowsUser
    $logoffSid = if ($latest.SessionId) { [int]$latest.SessionId } else { $sid }
    if ($logoffSid -gt 0) {
        $rc = [LbSession]::LogoffNonConsole($logoffSid)
        if ($rc -eq -2) {
            Write-Warning "Refusing to log off session $logoffSid for '$($Instance.Name)' because it is the active console session."
        } elseif ($rc -ne 0) {
            Write-Warning "WTSLogoffSession($logoffSid) returned Win32 error $rc."
        } else {
            for ($t = 0; $t -lt 15; $t++) {
                if ((Get-LbSessionState $Instance.WindowsUser).State -eq 'Off') { break }
                Start-Sleep -Milliseconds 300
            }
        }
    }
    Remove-Item -LiteralPath $rtFile -Force -ErrorAction SilentlyContinue
}

function Get-LbLiteProcessSuffix { param($Instance) "LumenBox-$($Instance.Name)" }

function Get-LbLiteProcess {
    <# vmmem process that holds the memory of the lightweight VM (its real RAM use). #>
    param($Instance)
    Get-Process -Name ('vmmem' + (Get-LbLiteProcessSuffix $Instance)) -ErrorAction SilentlyContinue | Select-Object -First 1
}

function Reset-LbLiteEndpoint {
    <#
        Recreates the user's endpoint (same id, IP, MAC and ports) right before starting its VM.
        HNS leaves it "attached" to the previous VM even when that VM no longer exists, and then HCS can't create the new one
        (0x803B0014, HCN_E_ENDPOINT_ALREADY_ATTACHED). It also covers HNS losing it when the host restarts.
    #>
    param($Instance)
    Add-LbHcsType
    if (Get-LbLiteEndpoint $Instance.EndpointId) {
        for ($t = 0; $t -lt 10; $t++) {
            try { [LbHcn]::DeleteEndpoint([guid]$Instance.EndpointId); break }
            catch { if ($t -eq 9) { throw }; Start-Sleep -Seconds 2 }
        }
    }
    New-LbLiteEndpoint -Instance $Instance
}

function Get-LbLiteVmState {
    <# 'Running', 'Off' or another HCS state. #>
    param([string]$VmId)
    Add-LbHcsType
    try {
        $p = [LbHcs]::Properties($VmId, $null, 30000) | ConvertFrom-Json
        if ($p.State) { [string]$p.State } else { 'Running' }
    } catch {
        if (Test-LbHcsNotFound $_) { return 'Off' }
        throw
    }
}

function Get-LbLiteVmConfig {
    <# HCS JSON document of a user's lightweight VM. $Library: second disk (the game library), if it has it. #>
    param($Instance, [string]$Library)
    $vhd = Join-Path (Get-LbInstanceDir $Instance.Name) 'disk.vhdx'
    $doc = [ordered]@{
        Owner                             = 'LumenBox'
        SchemaVersion                     = [ordered]@{ Major = 2; Minor = 5 }
        ShouldTerminateOnLastHandleClosed = $false
        VirtualMachine                    = [ordered]@{
            StopOnReset     = $false   # Windows restarts stay inside the same VM
            Chipset         = [ordered]@{ Uefi = [ordered]@{ BootThis = [ordered]@{ DeviceType = 'ScsiDrive'; DevicePath = '0'; DiskNumber = 0 } } }
            ComputeTopology = [ordered]@{
                Memory    = [ordered]@{
                    SizeInMB                 = [int64]$Instance.MemoryGB * 1024
                    AllowOvercommit          = $true    # host virtual memory, not reserved RAM
                    EnableDeferredCommit     = $true    # committed as the guest uses it
                    EnableHotHint            = $true
                    EnableColdHint           = $true    # hints for the host; what the guest frees does not come back by itself (Optimize-LumenBoxMemory)
                    EnableColdDiscardHint    = $true
                    LowMmioGapInMB           = 1024     # room for the GPU, as with GPU-P
                    HighMmioGapInMB          = 32768
                    HostingProcessNameSuffix = Get-LbLiteProcessSuffix $Instance   # the process of its memory: vmmemLumenBox-<name>
                }
                # CPU limits (Set-LumenBoxLimits): Limit in thousandths of a percent of each CPU, Weight against the other VMs (100 = normal).
                Processor = [ordered]@{ Count = [int]$Instance.Cpu; Limit = [uint64](Get-LbCpuLimit $Instance) * 1000; Weight = [uint64](Get-LbCpuWeight $Instance) }
            }
            Devices         = [ordered]@{
                Scsi            = [ordered]@{ '0' = [ordered]@{ Attachments = [ordered]@{ '0' = [ordered]@{ Type = 'VirtualDisk'; Path = $vhd } } } }
                NetworkAdapters = [ordered]@{ ([string]$Instance.EndpointId) = [ordered]@{ EndpointId = [string]$Instance.EndpointId; MacAddress = (Format-LbMac $Instance.Mac) } }
                # No VideoMonitor: nobody looks at its console and, with it, Windows adds a second 1024x768 display
                # (the basic adapter on top of the firmware framebuffer). The only display is the virtual one Sunshine captures.
                # No Keyboard or Mouse either (like WSL2): without VideoMonitor, vmwp.exe crashes in vmuidevices.dll
                # (+0x49CBE, build 26100.9949) when the Windows inside restarts by itself (seen on 2026-12-03 on the
                # first boot of a test VM, twice). Sunshine injects Moonlight's input in software (SendInput).
                # To put them back: "LiteUiDevices": true in config.json.
                HvSocket        = [ordered]@{ HvSocketConfig = [ordered]@{
                    DefaultBindSecurityDescriptor    = 'D:P(A;;FA;;;SY)(A;;FA;;;BA)'
                    DefaultConnectSecurityDescriptor = 'D:P(A;;FA;;;SY)(A;;FA;;;BA)'
                } }
            }
        }
    }
    if ($Library) {
        $doc.VirtualMachine.Devices.Scsi['0'].Attachments['1'] = [ordered]@{ Type = 'VirtualDisk'; Path = $Library }
    }
    if ((Get-LumenBoxConfig).LiteUiDevices -eq $true) {
        $doc.VirtualMachine.Devices.Keyboard = @{}
        $doc.VirtualMachine.Devices.Mouse = @{}
    }
    $doc
}

function Get-LbLiteGpuRequest {
    <# HCS request to give GPU-PV to the VM: only the chosen GPU if possible (List), or all of them (Mirror, like WSL). #>
    param([ValidateSet('List', 'Mirror')][string]$Mode = 'List')
    $settings = [ordered]@{ AssignmentMode = $Mode; AllowVendorExtension = $true }
    if ($Mode -eq 'List') {
        $settings.AssignmentRequest = [ordered]@{ ([string](Get-LbPartitionableGpu).Name) = 65535 }   # 0xffff = GPU-PV
    }
    ConvertTo-LbJson ([ordered]@{ ResourcePath = 'VirtualMachine/ComputeTopology/Gpu'; RequestType = 'Update'; Settings = $settings })
}

function Get-LbErrorText {
    <# Innermost message of an error (.NET calls arrive wrapped). #>
    param($ErrorRecord)
    $x = $ErrorRecord.Exception
    while ($x.InnerException) { $x = $x.InnerException }
    $x.Message
}

function Start-LbLiteVm {
    <#
        Creates and starts a user's lightweight VM and gives it the GPU. Returns the GPU mode that worked.
        The definition lives in instance.json: HCS only keeps the VM while it is on.
        GpuMode Auto: first only the chosen GPU (List) and, if HCS doesn't accept it, all of them (Mirror, like WSL).
    #>
    param($Instance, [ValidateSet('Auto', 'List', 'Mirror')][string]$GpuMode = 'Auto')
    Add-LbHcsType
    $id = [string]$Instance.VmId
    $state = Get-LbLiteVmState $id
    if ($state -eq 'Running') { Write-LbInfo "'$($Instance.Name)' was already on."; return }
    if ($state -ne 'Off') { Clear-LbLiteVm $id }   # e.g. 'Stopped': the Windows inside shut down by itself
    [void](Reset-LbLiteEndpoint $Instance)
    $vhd = Join-Path (Get-LbInstanceDir $Instance.Name) 'disk.vhdx'
    [LbHcs]::GrantVmAccess($id, $vhd)
    $library = Get-LbLibraryAttachment $Instance
    if ($library) { [LbHcs]::GrantVmAccess($id, $library) }
    [LbHcs]::CreateStart($id, (ConvertTo-LbJson (Get-LbLiteVmConfig $Instance -Library $library)), 300000)
    # Same as WSL: the GPU is added once the VM is running.
    $modes = if ($GpuMode -eq 'Auto') { @('List', 'Mirror') } else { @($GpuMode) }
    $failures = @()
    foreach ($mode in $modes) {
        try { [void][LbHcs]::Modify($id, (Get-LbLiteGpuRequest -Mode $mode), 120000); return $mode }
        catch { $failures += "${mode}: $(Get-LbErrorText $_)" }
    }
    try { [void][LbHcs]::Terminate($id, 60000) } catch { }
    throw "HCS didn't accept the GPU for '$($Instance.Name)' ($($failures -join ' | '))."
}

function Clear-LbLiteVm {
    <# Removes from HCS a VM that is no longer running (for example, if the Windows inside shut down by itself) so it can be created again. #>
    param([string]$VmId)
    for ($t = 0; $t -lt 15 -and (Get-LbLiteVmState $VmId) -ne 'Off'; $t++) {
        try { [void][LbHcs]::Terminate($VmId, 60000) } catch { Write-Verbose (Get-LbErrorText $_) }
        Start-Sleep -Seconds 1
    }
    if ((Get-LbLiteVmState $VmId) -ne 'Off') { throw "HCS won't release the VM $VmId (state $(Get-LbLiteVmState $VmId))." }
}

function Stop-LbLiteVm {
    <#
        Clean shutdown of a lightweight VM. Without options, HcsShutDownComputeSystem uses the container agent channel (GCS),
        which a normal Windows doesn't have (0x80070032). It is asked first through the shutdown integration component and,
        failing that, to Windows itself through WinRM. With -TurnOff, or if it doesn't shut down in time, it is cut off.
    #>
    # 300 s: if Windows is installing updates while shutting down, cutting it off halfway is worse than waiting
    # (test VM, 2026-12-04: cut off at 120 s, Windows restarted 3 times on the next start). To not wait: -TurnOff.
    param($Instance, [switch]$TurnOff, [int]$TimeoutSec = 300)
    Add-LbHcsType
    $id = [string]$Instance.VmId
    $state = Get-LbLiteVmState $id
    if ($state -eq 'Off') { return }
    if ($state -eq 'Running' -and -not $TurnOff) {
        $asked = $null
        try {
            [void][LbHcs]::ShutDown($id, '{"Mechanism":"IntegrationService","Type":"Shutdown"}', [uint32]($TimeoutSec * 1000))
            $asked = 'integration component'
        } catch { Write-Verbose "Shutdown through the integration component: $(Get-LbErrorText $_)" }
        if (-not $asked) {
            try {
                $target = Get-LbRemoteTarget $Instance
                # With a 2 s margin, the WinRM reply arrives before Windows starts closing.
                Invoke-Command @target -Credential (Get-LbCredentialObject $Instance) -ErrorAction Stop -ScriptBlock {
                    & shutdown.exe /s /t 2 /f /c 'LumenBox: shutdown from the host' | Out-Null
                }
                $asked = 'Windows, through WinRM'
            } catch { Write-Warning "I couldn't ask '$($Instance.Name)' to shut down: $(Get-LbErrorText $_)" }
        }
        if ($asked) {
            $deadline = (Get-Date).AddSeconds($TimeoutSec)
            while ((Get-Date) -lt $deadline -and (Get-LbLiteVmState $id) -eq 'Running') { Start-Sleep -Seconds 2 }
            if ((Get-LbLiteVmState $id) -ne 'Running') { Write-LbInfo "'$($Instance.Name)' shut down cleanly ($asked)." }
            else { Write-Warning "'$($Instance.Name)' didn't shut down in $TimeoutSec s: cutting it off." }
        }
    }
    Clear-LbLiteVm $id
}

# =====================================================================
#  Host: internal switch + NAT
# =====================================================================

function Test-LumenBoxHost {
    <#
        Checks whether this PC can use LumenBox. Returns a list of problems as text (empty = all good).
        Changes nothing.
    #>
    [CmdletBinding()] param()
    $issues = New-Object Collections.Generic.List[string]
    $os = Get-CimInstance Win32_OperatingSystem
    if ([int]$os.BuildNumber -lt 22000) { $issues.Add("Windows 11 is required (this PC has build $($os.BuildNumber)).") }
    $sku = [int]$os.OperatingSystemSKU
    # 98-101 = Home (Core, CoreN, CoreSingleLanguage, CoreCountrySpecific): don't have Hyper-V.
    if ($sku -in 98, 99, 100, 101) { $issues.Add('Windows Home doesn''t have Hyper-V. Windows 11 Pro, Education or Enterprise is required.') }
    foreach ($s in 'vmcompute', 'hns', 'vmms') {
        $svc = Get-Service $s -ErrorAction SilentlyContinue
        if (-not $svc) { $issues.Add("The Hyper-V service '$s' is missing: turn on the Hyper-V Windows feature and restart the PC."); break }
    }
    $hv = Get-CimInstance Win32_ComputerSystem
    if (-not $hv.HypervisorPresent) {
        $issues.Add('The Windows hypervisor is not running. If you just turned on Hyper-V, restart the PC. If not, turn on virtualization (Intel VT-x / AMD SVM) in the BIOS.')
    }
    if ($issues.Count -eq 0) {
        try { [void](Get-LbPartitionableGpu) }
        catch { $issues.Add("The GPU can't be shared with the VMs (GPU-P): $($_.Exception.Message) An NVIDIA, AMD or Intel GPU with a WDDM 2.5 or later driver is required.") }
    }
    # One line per problem (nothing if all is good): the caller collects it with @(Test-LumenBoxHost).
    foreach ($x in $issues) { $x }
}

function Uninstall-LumenBoxHost {
    <#
        For uninstalling with "also delete the data": deletes all isolated users, the VM network,
        the base image (Zygote) and the data folder (except the iso folder, in case the ISO is used again).
    #>
    [CmdletBinding()] param()
    Assert-LbAdmin
    $c = Get-LumenBoxConfig; $p = Get-LbPaths
    # The other drives with users (<X>:\LumenBox\instances): emptied below, removed at the end if nothing else is left.
    $otherDirs = @(Get-ChildItem -LiteralPath $p.Instances -Force -Directory -ErrorAction SilentlyContinue |
        Where-Object LinkType -eq 'Junction' | ForEach-Object { Split-Path ([string]@($_.Target)[0]) -Parent } | Select-Object -Unique)
    foreach ($i in @(Get-LbAllInstances)) {
        Write-LbInfo "Deleting the user '$($i.Name)'..."
        try { Remove-LumenBox -Name $i.Name -Force } catch { Write-Warning "I couldn't delete '$($i.Name)': $(Get-LbErrorText $_)" }
    }
    foreach ($o in $otherDirs) {
        foreach ($d in $o, (Split-Path $o -Parent)) {
            if ((Test-Path -LiteralPath $d) -and -not (Get-ChildItem -LiteralPath $d -Force -ErrorAction SilentlyContinue)) { Remove-Item -LiteralPath $d -Force -ErrorAction SilentlyContinue }
        }
    }
    try {
        $net = Get-LbLiteNetwork
        if ($net) { Write-LbInfo "Deleting the network '$($c.LiteNetworkName)'..."; [LbHcn]::DeleteNetwork([guid]$net.ID) }
    } catch { Write-Warning "I couldn't delete the VM network: $(Get-LbErrorText $_)" }
    if (Get-Command Get-VMSwitch -ErrorAction SilentlyContinue) {
        Get-VMSwitch -Name $c.SwitchName -ErrorAction SilentlyContinue | Remove-VMSwitch -Force -ErrorAction SilentlyContinue
    }
    if (Get-Command Get-NetNat -ErrorAction SilentlyContinue) {
        Get-NetNat -Name $c.NatName -ErrorAction SilentlyContinue | Remove-NetNat -Confirm:$false -ErrorAction SilentlyContinue
    }
    Get-NetFirewallRule -ErrorAction SilentlyContinue | Where-Object { $_.DisplayName -like 'LumenBox*' -or $_.Group -like 'LumenBox*' } |
        Remove-NetFirewallRule -ErrorAction SilentlyContinue
    if (Test-Path $p.ZygoteVhd) {
        if ((Get-Command Get-VHD -ErrorAction SilentlyContinue) -and (Get-VHD -Path $p.ZygoteVhd -ErrorAction SilentlyContinue).Attached) {
            Dismount-VHD -Path $p.ZygoteVhd -ErrorAction SilentlyContinue
        }
        Set-ItemProperty $p.ZygoteVhd -Name IsReadOnly -Value $false
    }
    foreach ($d in $p.Zygote, $p.Instances, $p.Logs) { if (Test-Path $d) { Remove-Item $d -Recurse -Force -ErrorAction SilentlyContinue } }
    # Only what LumenBox creates: the data folder may be one the user also keeps other things in (even a drive's root).
    foreach ($n in 'templates', 'library', 'warp', 'tmp', 'session-sunshine', 'app-settings.json', 'webpanel.json', 'gamepads.json', 'steam-sessions.json') {
        $f = Join-Path $p.Root $n
        if (Test-Path -LiteralPath $f) { Remove-Item -LiteralPath $f -Recurse -Force -ErrorAction SilentlyContinue }
    }
    $ifeo = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\steam.exe'
    $dbg = (Get-ItemProperty -Path $ifeo -Name Debugger -ErrorAction SilentlyContinue).Debugger
    if ($dbg -and $dbg -like '*LumenBox.exe*') {
        Remove-ItemProperty -Path $ifeo -Name Debugger -ErrorAction SilentlyContinue
    }
    # The folder itself only if nothing else is left in it (the ISO folder counts only when it is empty).
    if (-not (Get-ChildItem $p.Iso -Force -ErrorAction SilentlyContinue)) { Remove-Item -LiteralPath $p.Iso -Force -ErrorAction SilentlyContinue }
    if ((Test-Path -LiteralPath $p.Root) -and -not (Get-ChildItem -LiteralPath $p.Root -Force -ErrorAction SilentlyContinue)) {
        Remove-Item -LiteralPath $p.Root -Force -ErrorAction SilentlyContinue
    }
    Write-LbInfo 'LumenBox data deleted.'
}

function Initialize-LumenBoxHost {
    <#
        Prepares the host. Safe to run again.
          - Always: the folders and the NAT network of the lightweight VMs (managed by the Host Network Service, HNS).
          - With -HyperV: also the internal switch, the host IP on it and the NAT for classic Hyper-V VMs.
    #>
    [CmdletBinding()] param([switch]$HyperV)
    Assert-LbAdmin
    $c = Get-LumenBoxConfig; $p = Get-LbPaths
    foreach ($d in $p.Root, $p.Iso, $p.Payload, $p.Zygote, $p.Instances, $p.Logs) { New-Item -ItemType Directory -Force $d | Out-Null }

    $lite = "$($c.LiteNetworkPrefix).0/24"
    if (-not (Get-LbLiteNetwork)) {
        $liteAlias = "vEthernet ($($c.LiteNetworkName))"
        $clash = @(Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue |
            Where-Object { $_.IPAddress -like "$($c.LiteNetworkPrefix).*" -and $_.InterfaceAlias -ne $liteAlias })
        if ($clash.Count -gt 0) { throw "The network $lite is already used by '$($clash[0].InterfaceAlias)'. Change LiteNetworkPrefix in config.json." }
    }
    [void](Initialize-LbLiteNetwork)
    Write-LbInfo "Light VM network: $lite (the host is $($c.LiteNetworkPrefix).1)."
    if ($HyperV) { Initialize-LbHyperVNetwork }
    $gpu = Get-LbPartitionableGpu
    Write-LbInfo "GPU: $($gpu.Name)"
    Write-LbInfo 'Host ready.'
}

function Initialize-LbHyperVNetwork {
    <# Internal switch, host IP on it and NAT for classic Hyper-V VMs. #>
    $c = Get-LumenBoxConfig
    $hostIp = "$($c.NetworkPrefix).1"
    $prefix = "$($c.NetworkPrefix).0/24"
    $alias = "vEthernet ($($c.SwitchName))"
    $clash = @(Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue |
        Where-Object { $_.IPAddress -like "$($c.NetworkPrefix).*" -and $_.InterfaceAlias -ne $alias })
    if ($clash.Count -gt 0) { throw "The network $prefix is already used by '$($clash[0].InterfaceAlias)'. Change NetworkPrefix in config.json." }

    if (-not (Get-VMSwitch -Name $c.SwitchName -ErrorAction SilentlyContinue)) {
        Write-LbInfo "Creating the internal switch '$($c.SwitchName)'..."
        New-VMSwitch -Name $c.SwitchName -SwitchType Internal | Out-Null
    }
    $adapter = $null
    for ($t = 0; $t -lt 10 -and -not $adapter; $t++) {
        $adapter = Get-NetAdapter -Name $alias -ErrorAction SilentlyContinue
        if (-not $adapter) { Start-Sleep -Seconds 1 }
    }
    if (-not $adapter) { throw "Can't find the adapter '$alias'." }
    $ips = @(Get-NetIPAddress -InterfaceIndex $adapter.ifIndex -AddressFamily IPv4 -ErrorAction SilentlyContinue)
    if (-not ($ips | Where-Object { $_.IPAddress -eq $hostIp })) {
        $ips | Remove-NetIPAddress -Confirm:$false -ErrorAction SilentlyContinue
        New-NetIPAddress -InterfaceIndex $adapter.ifIndex -IPAddress $hostIp -PrefixLength 24 | Out-Null
    }
    Write-LbInfo "Host IP on the isolated users network: $hostIp"

    $allNats = @(Get-NetNat -ErrorAction SilentlyContinue)
    $nat = $allNats | Where-Object { $_.Name -eq $c.NatName }
    if (-not $nat) {
        Write-LbInfo "Creating the NAT '$($c.NatName)' for $prefix..."
        try { New-NetNat -Name $c.NatName -InternalIPInterfaceAddressPrefix $prefix | Out-Null }
        catch {
            if ($allNats.Count -gt 0) {
                $list = ($allNats | ForEach-Object { "'$($_.Name)' ($($_.InternalIPInterfaceAddressPrefix))" }) -join ', '
                throw "The NAT could not be created because there is already another one on this PC: $list. Windows only supports one and I won't touch it. Details: $($_.Exception.Message)"
            }
            throw
        }
    }
}

# =====================================================================
#  Disks
# =====================================================================

function Get-LbDriveLetter {
    param([int]$DiskNumber, [int]$PartitionNumber)
    for ($t = 0; $t -lt 20; $t++) {
        $l = (Get-Partition -DiskNumber $DiskNumber -PartitionNumber $PartitionNumber).DriveLetter
        if ($l -and $l -ne [char]0) { return "$($l):" }
        Start-Sleep -Milliseconds 500
    }
    throw "Partition $PartitionNumber of disk $DiskNumber has no letter."
}

function Initialize-LbWindowsDisk {
    param([int]$DiskNumber, [Parameter(Mandatory)][string]$VhdPath)
    $disk = Get-Disk -Number $DiskNumber
    # Safety: only an empty, freshly mounted VHDX is touched, never a physical disk.
    $location = [IO.Path]::GetFullPath([string]$disk.Location)
    if ($disk.BusType -ne 'File Backed Virtual' -or $location -ne [IO.Path]::GetFullPath($VhdPath) -or $disk.PartitionStyle -ne 'RAW') {
        throw "Disk $DiskNumber is not the empty VHDX $VhdPath (bus $($disk.BusType), style $($disk.PartitionStyle)): I won't touch it."
    }
    if ($disk.IsOffline) { Set-Disk -Number $DiskNumber -IsOffline $false }
    if ($disk.IsReadOnly) { Set-Disk -Number $DiskNumber -IsReadOnly $false }
    Initialize-Disk -Number $DiskNumber -PartitionStyle GPT
    # The ESP is created as a normal partition so it can be formatted; it is marked as ESP at the end.
    $sys = New-Partition -DiskNumber $DiskNumber -Size 260MB -GptType $script:GptBasic
    Format-Volume -Partition $sys -FileSystem FAT32 -NewFileSystemLabel 'System' -Force -Confirm:$false | Out-Null
    if (-not (Get-Partition -DiskNumber $DiskNumber | Where-Object { $_.GptType -eq $script:GptMsr })) {
        New-Partition -DiskNumber $DiskNumber -Size 16MB -GptType $script:GptMsr | Out-Null
    }
    $win = New-Partition -DiskNumber $DiskNumber -UseMaximumSize -GptType $script:GptBasic
    Format-Volume -Partition $win -FileSystem NTFS -NewFileSystemLabel 'Windows' -Force -Confirm:$false | Out-Null
    foreach ($n in $sys.PartitionNumber, $win.PartitionNumber) {
        $part = Get-Partition -DiskNumber $DiskNumber -PartitionNumber $n
        if (-not $part.DriveLetter -or $part.DriveLetter -eq [char]0) { $part | Add-PartitionAccessPath -AssignDriveLetter }
    }
    [pscustomobject]@{
        DiskNumber      = $DiskNumber
        SystemPartition = $sys.PartitionNumber
        System          = Get-LbDriveLetter $DiskNumber $sys.PartitionNumber
        Windows         = Get-LbDriveLetter $DiskNumber $win.PartitionNumber
    }
}

function Complete-LbWindowsDisk {
    param($Layout)
    $part = Get-Partition -DiskNumber $Layout.DiskNumber -PartitionNumber $Layout.SystemPartition
    $part | Remove-PartitionAccessPath -AccessPath "$($Layout.System)\" -ErrorAction SilentlyContinue
    $part | Set-Partition -GptType $script:GptEsp
}

function Mount-LbWindowsVhd {
    <# Mounts a VHDX and returns the letter of its Windows partition. #>
    param([string]$VhdPath)
    $disk = Mount-VHD -Path $VhdPath -Passthru | Get-Disk
    $win = Get-Partition -DiskNumber $disk.Number | Where-Object { $_.GptType -eq $script:GptBasic } | Sort-Object Size -Descending | Select-Object -First 1
    if (-not $win) { Dismount-VHD -Path $VhdPath; throw "Disk $VhdPath has no Windows partition." }
    if (-not $win.DriveLetter -or $win.DriveLetter -eq [char]0) { $win | Add-PartitionAccessPath -AssignDriveLetter }
    $letter = Get-LbDriveLetter $disk.Number $win.PartitionNumber
    # A copied disk (clone, template, backup) can come back with the letter it had before, before its volume is ready, and
    # this PowerShell session may not know that drive yet ("there is no drive named 'G'"): wait for it and register it.
    for ($t = 0; $t -lt 40 -and -not [IO.Directory]::Exists("$letter\Windows"); $t++) { Start-Sleep -Milliseconds 250 }
    $drive = $letter.TrimEnd(':')
    if (-not (Get-PSDrive -Name $drive -PSProvider FileSystem -ErrorAction SilentlyContinue)) {
        New-PSDrive -Name $drive -PSProvider FileSystem -Root "$letter\" -Scope Global | Out-Null
    }
    $letter
}

function Copy-LbGuestFiles {
    <# Guest scripts: copied to the Zygote and again to each user (so they can be updated). #>
    param([string]$WindowsDrive)
    $dest = Join-Path $WindowsDrive 'LumenBox'
    $scripts = Join-Path $WindowsDrive 'Windows\Setup\Scripts'
    New-Item -ItemType Directory -Force $dest, $scripts | Out-Null
    Copy-Item (Join-Path $script:GuestDir 'setup.ps1') $dest -Force
    Copy-Item (Join-Path $script:GuestDir 'SetupComplete.cmd') $scripts -Force
    # Sunshine: if the payload has a different MSI, the guest installs it at its next start (Update-LbSunshine).
    $msi = Join-Path (Get-LbPaths).Payload 'Sunshine-Windows-AMD64-installer.msi'
    $msiDest = Join-Path $dest 'Sunshine-Windows-AMD64-installer.msi'
    if ((Test-Path $msi) -and (-not (Test-Path $msiDest) -or (Get-FileHash $msi).Hash -ne (Get-FileHash $msiDest).Hash)) {
        Copy-Item $msi $msiDest -Force
    }
    # Audio: the virtual speaker driver in payload\VirtualAudioDriver. Without it, the VM has no sound output at all.
    $audio = Get-LbHostAudioDriverDir
    if ($audio) {
        $audioDest = Join-Path $dest 'VirtualAudio'
        New-Item -ItemType Directory -Force $audioDest | Out-Null
        Copy-Item (Join-Path $audio '*') $audioDest -Recurse -Force
    } else {
        Write-Warning "There is no virtual audio driver in $(Join-Path (Get-LbPaths).Payload 'VirtualAudioDriver'): the user will have no sound."
    }
    # Virtual microphone for client-to-host voice chat (SteamStreamingMicrophone): separate from the virtual speaker to avoid echo.
    $mic = Get-LbHostMicDriverDir
    if ($mic) {
        $micDest = Join-Path $dest 'VirtualMic'
        New-Item -ItemType Directory -Force $micDest | Out-Null
        foreach ($f in 'SteamStreamingMicrophone.inf','steamstreamingmicrophone.cat','SteamStreamingMicrophone.sys','WdfCoinstaller01009.dll') {
            $fp = Join-Path $mic $f
            if (Test-Path $fp) { Copy-Item $fp $micDest -Force }
        }
    } else {
        Write-Warning "Steam isn't installed on this PC, so there is no Steam Streaming Microphone driver to copy: the Moonlight microphone won't work in this user."
    }
    # Stream speaker (Steam Streaming Speakers): Sunshine switches to it while streaming. Loopback of VB-CABLE is silent in these VMs.
    $spk = Get-LbHostSpeakersDriverDir
    if ($spk) {
        $spkDest = Join-Path $dest 'VirtualSpeakers'
        New-Item -ItemType Directory -Force $spkDest | Out-Null
        foreach ($f in $script:LbSpeakersDriverFiles) { Copy-Item (Join-Path $spk $f) $spkDest -Force }
    } else {
        Write-Warning "Steam isn't installed on this PC, so there is no Steam Streaming Speakers driver to copy: streams may have no desktop sound. Install Steam on this PC and click Update on the user."
    }
    # Controllers: ViGEmBus (payload\ViGEmBus\ViGEmBus_*.exe). Sunshine uses it to create a virtual Xbox/DualShock controller.
    $vigem = Get-ChildItem (Join-Path (Get-LbPaths).Payload 'ViGEmBus') -Filter 'ViGEmBus_*.exe' -ErrorAction SilentlyContinue |
        Sort-Object Name -Descending | Select-Object -First 1
    if ($vigem) {
        $vDest = Join-Path $dest 'ViGEmBus'
        New-Item -ItemType Directory -Force $vDest | Out-Null
        Get-ChildItem $vDest -Filter 'ViGEmBus_*.exe' -ErrorAction SilentlyContinue | Where-Object Name -ne $vigem.Name | Remove-Item -Force
        Copy-Item $vigem.FullName $vDest -Force
    } else {
        Write-Warning "There is no ViGEmBus in $(Join-Path (Get-LbPaths).Payload 'ViGEmBus'): the user will have no controllers."
    }
    # Thumbnail of its screen for the app (guest\LumenShot.cs), compiled with the .NET Framework csc.exe that ships with Windows.
    $shot = New-LbLumenShotExe
    if ($shot) { Copy-Item $shot (Join-Path $dest 'LumenShot.exe') -Force; Remove-Item $shot -Force -ErrorAction SilentlyContinue }
    else { Write-Warning 'I couldn''t compile LumenShot.exe: the app won''t show the thumbnail of its screen.' }
}

function New-LbLumenShotExe {
    <# Compiles guest\LumenShot.cs to a temporary .exe and returns its path (or $null). #>
    $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    $src = Join-Path $script:GuestDir 'LumenShot.cs'
    if (-not (Test-Path $csc) -or -not (Test-Path $src)) { return $null }
    $out = Join-Path ([IO.Path]::GetTempPath()) "LumenShot-$([guid]::NewGuid().ToString('N')).exe"
    # csc looks for references in the current folder first: if it is the app's folder (with the .NET 10 System.dll) it fails with CS1070.
    Push-Location ([IO.Path]::GetTempPath())
    try { $msg = & $csc /nologo /target:winexe /optimize+ "/out:$out" /r:System.Drawing.dll $src 2>&1 } finally { Pop-Location }
    if ($LASTEXITCODE -or -not (Test-Path $out)) { Write-Warning "csc: $($msg -join ' ')"; return $null }
    $out
}

function Get-LbHostAudioDriverDir {
    <# payload\VirtualAudioDriver, if it has an .inf: VB-CABLE (vbMmeCable64_win10.inf + .cat + .sys), whose catalog is signed
       by Microsoft. A kernel driver without that signature doesn't load (code 52), and NVIDIA's virtual speaker (nvvad) doesn't create
       any sound output in these VMs. #>
    $dir = Join-Path (Get-LbPaths).Payload 'VirtualAudioDriver'
    if (Get-ChildItem $dir -Filter *.inf -Recurse -ErrorAction SilentlyContinue) { $dir }
}

function Get-LbHostMicDriverDir {
    <# payload\VirtualMicDriver (or Steam's Common Files drivers folder if Steam is installed on the host):
       SteamStreamingMicrophone.inf + .cat + .sys, signed by Microsoft WHQL, providing a dedicated virtual microphone
       inside VMs separate from the VB-CABLE speaker. #>
    $dir = Join-Path (Get-LbPaths).Payload 'VirtualMicDriver'
    if (Test-Path (Join-Path $dir 'SteamStreamingMicrophone.inf')) { return $dir }
    $steamDrv = Join-Path (${env:CommonProgramFiles(x86)}) 'Steam\drivers\Windows10\x64'
    if ($steamDrv -and (Test-Path (Join-Path $steamDrv 'SteamStreamingMicrophone.inf'))) { return $steamDrv }
}

$script:LbSpeakersDriverFiles = 'SteamStreamingSpeakers.inf', 'steamstreamingspeakers.cat', 'SteamStreamingSpeakers.sys'

function Get-LbHostSpeakersDriverDir {
    <# payload\VirtualMicDriver (or Steam's Common Files drivers folder): SteamStreamingSpeakers.inf + .cat + .sys, signed by
       Microsoft WHQL. Sunshine makes it the default speaker while a stream runs and captures it; WASAPI loopback of VB-CABLE
       only returns silence in these VMs. #>
    $steamDrv = Join-Path (${env:CommonProgramFiles(x86)}) 'Steam\drivers\Windows10\x64'
    foreach ($dir in (Join-Path (Get-LbPaths).Payload 'VirtualMicDriver'), $steamDrv) {
        if (-not $dir) { continue }
        $missing = @($script:LbSpeakersDriverFiles | Where-Object { -not (Test-Path (Join-Path $dir $_)) })
        if (-not $missing) { return $dir }
    }
}

function Install-LumenBoxAudio {
    <#
        Gives sound (and virtual microphone) to a running user without restarting it: copies the drivers from
        payload\VirtualAudioDriver and payload\VirtualMicDriver plus setup.ps1 to it and runs its Audio step.
        New users have it built in. With the user off, Update-LumenBoxGuest and starting it also works.
    #>
    [CmdletBinding()] param([Parameter(Mandatory)][string]$Name)
    Assert-LbAdmin
    $Instance = Read-LbInstance $Name
    $audio = Get-LbHostAudioDriverDir
    if (-not $audio) { throw "There is no virtual audio driver in $(Join-Path (Get-LbPaths).Payload 'VirtualAudioDriver')." }
    $mic = Get-LbHostMicDriverDir
    $target = Get-LbRemoteTarget $Instance
    $s = New-PSSession @target -Credential (Get-LbCredentialObject $Instance) -ErrorAction Stop
    try {
        Invoke-Command -Session $s { New-Item -ItemType Directory -Force 'C:\LumenBox\VirtualAudio' | Out-Null }
        Copy-Item (Join-Path $audio '*') 'C:\LumenBox\VirtualAudio' -ToSession $s -Recurse -Force
        if ($mic) {
            Invoke-Command -Session $s { New-Item -ItemType Directory -Force 'C:\LumenBox\VirtualMic' | Out-Null }
            foreach ($f in 'SteamStreamingMicrophone.inf','steamstreamingmicrophone.cat','SteamStreamingMicrophone.sys','WdfCoinstaller01009.dll') {
                $fp = Join-Path $mic $f
                if (Test-Path $fp) { Copy-Item $fp 'C:\LumenBox\VirtualMic' -ToSession $s -Force }
            }
        }
        $spk = Get-LbHostSpeakersDriverDir
        if ($spk) {
            Invoke-Command -Session $s { New-Item -ItemType Directory -Force 'C:\LumenBox\VirtualSpeakers' | Out-Null }
            foreach ($f in $script:LbSpeakersDriverFiles) { Copy-Item (Join-Path $spk $f) 'C:\LumenBox\VirtualSpeakers' -ToSession $s -Force }
        }
        Copy-Item (Join-Path $script:GuestDir 'setup.ps1') 'C:\LumenBox\setup.ps1' -ToSession $s -Force
        Invoke-Command -Session $s { & powershell.exe -NoProfile -ExecutionPolicy Bypass -File 'C:\LumenBox\setup.ps1' -Stage Audio | Out-Null; Get-Content 'C:\LumenBox\setup-Audio.log' -Tail 12 }
    } finally { Remove-PSSession $s }
}

# =====================================================================
#  Zygote (base image)
# =====================================================================

function Invoke-LbNative {
    <# Runs a console program and returns its exit code and its output, without stderr output stopping the script. #>
    param([Parameter(Mandatory)][string]$FilePath, [string[]]$Arguments = @())
    $ErrorActionPreference = 'Continue'
    $out = @(& $FilePath @Arguments 2>&1 | ForEach-Object { "$_" })
    [pscustomobject]@{ ExitCode = $LASTEXITCODE; Output = $out }
}

function Invoke-LbBcdEdit {
    param([Parameter(Mandatory)][string]$Store, [Parameter(Mandatory)][string[]]$Arguments)
    $r = Invoke-LbNative -FilePath 'bcdedit.exe' -Arguments (@('/store', $Store) + $Arguments)
    if ($r.ExitCode -ne 0) { throw "bcdedit $($Arguments -join ' ') failed: $($r.Output -join ' ')" }
    $r.Output -join ' '
}

function Set-LbBcdSystemStore {
    <#
        Marks a store created with "bcdedit /createstore" as a system store (Description\System and
        TreatAsSystem = 1), as bcdboot does. Without this, the specialize phase of Windows doesn't open it
        ("SYSPRP BCD: File is not system store", 0xC0000098) and setup stops with
        "Windows could not configure itself to run on this computer's hardware".
        It goes last: the host must not open a store marked as system with bcdedit again.
        On 26H2 neither "reg load" works (error 206, "filename too long", even with the Windows BCD template)
        nor RegLoadAppKey (access denied), so the file is edited with the Windows offline registry
        library (offreg.dll), without loading it into the host registry.
    #>
    param([Parameter(Mandatory)][string]$Store)
    Add-LbOffRegType
    $work = Join-Path (Get-LbPaths).Root 'tmp'
    New-Item -ItemType Directory -Force $work | Out-Null
    $new = Join-Path $work ('bcd-' + [guid]::NewGuid().ToString('N'))
    try {
        $hive = [IntPtr]::Zero
        $rc = [LbOffReg]::OROpenHive($Store, [ref]$hive)
        if ($rc -ne 0) { throw "offreg can't open the BCD: $(Get-LbWin32Message $rc)" }
        try {
            $desc = [IntPtr]::Zero
            $rc = [LbOffReg]::OROpenKey($hive, 'Description', [ref]$desc)
            if ($rc -ne 0) { throw "The BCD has no Description key: $(Get-LbWin32Message $rc)" }
            try {
                foreach ($v in 'System', 'TreatAsSystem') {
                    $rc = [LbOffReg]::ORSetValue($desc, $v, 4, [BitConverter]::GetBytes([int]1), 4)
                    if ($rc -ne 0) { throw "I can't write Description\$v in the BCD: $(Get-LbWin32Message $rc)" }
                }
            }
            finally { [void][LbOffReg]::ORCloseKey($desc) }
            foreach ($ver in @(10, 0), @(6, 3)) {
                Remove-Item -LiteralPath $new -Force -ErrorAction SilentlyContinue
                $rc = [LbOffReg]::ORSaveHive($hive, $new, $ver[0], $ver[1])
                if ($rc -eq 0) { break }
            }
            if ($rc -ne 0) { throw "offreg can't save the BCD: $(Get-LbWin32Message $rc)" }
        }
        finally { [void][LbOffReg]::ORCloseHive($hive) }
        $check = Get-LbBcdSummary -Path $new
        Write-LbInfo "  BCD: System=$($check.System) TreatAsSystem=$($check.TreatAsSystem), devices (5 boot, 6 partition, 8 locate): bootmgr=$($check.BootMgrDevice) loader=$($check.LoaderDevice)/$($check.LoaderOsDevice)"
        if ($check.System -ne 1 -or $check.TreatAsSystem -ne 1) { throw 'The saved BCD was not marked as a system store.' }
        Copy-Item -LiteralPath $new -Destination $Store -Force
        # The new file is clean: the old transaction logs of the ESP are not needed.
        Get-ChildItem -LiteralPath (Split-Path $Store) -Force | Where-Object { $_.Name -like "$(Split-Path $Store -Leaf).LOG*" } | Remove-Item -Force
    }
    finally { Get-ChildItem -LiteralPath $work -Force | Where-Object { $_.FullName -like "$new*" } | Remove-Item -Force -ErrorAction SilentlyContinue }
}

function Add-LbOffRegType {
    if ('LbOffReg' -as [type]) { return }
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class LbOffReg {
    [DllImport("offreg.dll", CharSet = CharSet.Unicode)] public static extern int OROpenHive(string path, out IntPtr hive);
    [DllImport("offreg.dll", CharSet = CharSet.Unicode)] public static extern int OROpenKey(IntPtr key, string subKey, out IntPtr result);
    [DllImport("offreg.dll", CharSet = CharSet.Unicode)] public static extern int ORSetValue(IntPtr key, string name, int type, byte[] data, int size);
    [DllImport("offreg.dll", CharSet = CharSet.Unicode)] public static extern int ORGetValue(IntPtr key, string subKey, string name, out int type, byte[] data, ref int size);
    [DllImport("offreg.dll")] public static extern int ORCloseKey(IntPtr key);
    [DllImport("offreg.dll", CharSet = CharSet.Unicode)] public static extern int ORSaveHive(IntPtr hive, string path, int major, int minor);
    [DllImport("offreg.dll")] public static extern int ORCloseHive(IntPtr hive);
}
'@
}

function Get-LbWin32Message {
    param([int]$Code)
    "$((New-Object ComponentModel.Win32Exception $Code).Message) ($Code)"
}

function Get-LbOffRegValue {
    <# Data of a value in a hive opened with offreg (byte[]), or $null if it doesn't exist. #>
    param([IntPtr]$Hive, [string]$SubKey, [string]$Name)
    $type = 0; $size = 0
    $rc = [LbOffReg]::ORGetValue($Hive, $SubKey, $Name, [ref]$type, $null, [ref]$size)
    if (($rc -ne 0 -and $rc -ne 234) -or $size -le 0) { return $null }
    $buf = New-Object byte[] $size
    $rc = [LbOffReg]::ORGetValue($Hive, $SubKey, $Name, [ref]$type, $buf, [ref]$size)
    if ($rc -ne 0) { return $null }
    , $buf
}

function Get-LbBcdSummary {
    <# Reads, from a BCD file and without loading it into the registry, its system flags and the type of its boot devices. #>
    param([Parameter(Mandatory)][string]$Path)
    Add-LbOffRegType
    $hive = [IntPtr]::Zero
    $rc = [LbOffReg]::OROpenHive($Path, [ref]$hive)
    if ($rc -ne 0) { throw "offreg can't open the BCD ${Path}: $(Get-LbWin32Message $rc)" }
    try {
        $dword = { param($b) if ($b -and $b.Length -ge 4) { [BitConverter]::ToInt32($b, 0) } }
        # Device element: GUID (16 bytes) and then the type: 5 = boot, 6 = partition, 8 = locate.
        $devType = { param($b) if ($b -and $b.Length -ge 20) { [BitConverter]::ToInt32($b, 16) } }
        $bm = '{9dea862c-5cdd-4e70-acc1-f32b344d4795}'
        $def = Get-LbOffRegValue $hive "Objects\$bm\Elements\23000003" 'Element'
        $loader = if ($def) { [Text.Encoding]::Unicode.GetString($def).TrimEnd([char]0) } else { '' }
        [pscustomobject]@{
            System         = & $dword (Get-LbOffRegValue $hive 'Description' 'System')
            TreatAsSystem  = & $dword (Get-LbOffRegValue $hive 'Description' 'TreatAsSystem')
            Loader         = $loader
            BootMgrDevice  = & $devType (Get-LbOffRegValue $hive "Objects\$bm\Elements\11000001" 'Element')
            LoaderDevice   = $(if ($loader) { & $devType (Get-LbOffRegValue $hive "Objects\$loader\Elements\11000001" 'Element') })
            LoaderOsDevice = $(if ($loader) { & $devType (Get-LbOffRegValue $hive "Objects\$loader\Elements\21000001" 'Element') })
        }
    }
    finally { [void][LbOffReg]::ORCloseHive($hive) }
}

function Install-LbBootFiles {
    <#
        UEFI boot of the Zygote. First offline bcdboot without syncing the host firmware.
        On 26H2, bcdboot fails with error 183: it tries to load the new store into the registry key
        BCD00000000, already taken by the host's own boot (c0000035). In that case it is created by hand with bcdedit.
    #>
    param([Parameter(Mandatory)][string]$WindowsDrive, [Parameter(Mandatory)][string]$SystemDrive, [string]$Language)
    if (-not $Language) { $Language = 'en-US' }
    Write-LbInfo 'Creating the UEFI boot...'
    $r = Invoke-LbNative -FilePath 'bcdboot.exe' -Arguments @("$WindowsDrive\Windows", '/s', $SystemDrive, '/f', 'UEFI', '/l', $Language, '/c', '/nofirmwaresync', '/offline', '/v')
    foreach ($line in $r.Output) { if ($line.Trim()) { Write-LbInfo "  bcdboot: $line" } }
    if ($r.ExitCode -eq 0 -and (Test-Path "$SystemDrive\EFI\Microsoft\Boot\BCD") -and (Test-Path "$SystemDrive\EFI\Boot\bootx64.efi")) {
        Write-LbInfo 'UEFI boot created with bcdboot.'
        return
    }
    Write-LbInfo "bcdboot failed ($($r.ExitCode)): creating the boot by hand with bcdedit."
    Remove-Item "$SystemDrive\EFI" -Recurse -Force -ErrorAction SilentlyContinue
    $src = "$WindowsDrive\Windows\Boot"
    $ms = "$SystemDrive\EFI\Microsoft\Boot"
    New-Item -ItemType Directory -Force $ms, "$SystemDrive\EFI\Boot" | Out-Null
    & robocopy.exe "$src\EFI" $ms /E /R:1 /W:1 /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "robocopy failed copying the boot files ($LASTEXITCODE)." }
    if (Test-Path "$src\Fonts") {
        & robocopy.exe "$src\Fonts" "$ms\Fonts" /E /R:1 /W:1 /NFL /NDL /NJH /NJS /NP | Out-Null
        if ($LASTEXITCODE -ge 8) { throw "robocopy failed copying the boot fonts ($LASTEXITCODE)." }
    }
    Copy-Item "$src\EFI\bootmgfw.efi" "$SystemDrive\EFI\Boot\bootx64.efi" -Force
    $bcd = "$ms\BCD"
    $r = Invoke-LbNative -FilePath 'bcdedit.exe' -Arguments @('/createstore', $bcd)
    if ($r.ExitCode -ne 0) { throw "bcdedit /createstore failed: $($r.Output -join ' ')" }
    # No "partition=X:": on a VHDX mounted on the host, bcdedit saves a reference to the host disk
    # and inside the VM winload.efi doesn't find it (0xc000000e). "boot" and "locate" are resolved at boot time.
    Invoke-LbBcdEdit -Store $bcd -Arguments @('/create', '{bootmgr}', '/d', 'Windows Boot Manager') | Out-Null
    Invoke-LbBcdEdit -Store $bcd -Arguments @('/set', '{bootmgr}', 'device', 'boot') | Out-Null
    Invoke-LbBcdEdit -Store $bcd -Arguments @('/set', '{bootmgr}', 'path', '\EFI\Microsoft\Boot\bootmgfw.efi') | Out-Null
    Invoke-LbBcdEdit -Store $bcd -Arguments @('/set', '{bootmgr}', 'locale', $Language) | Out-Null
    Invoke-LbBcdEdit -Store $bcd -Arguments @('/set', '{bootmgr}', 'timeout', '0') | Out-Null
    $created = Invoke-LbBcdEdit -Store $bcd -Arguments @('/create', '/d', 'Windows 11', '/application', 'osloader')
    $id = [regex]::Match($created, '\{[0-9a-fA-F-]{36}\}').Value
    if (-not $id) { throw "bcdedit didn't return the loader identifier: $created" }
    $settings = [ordered]@{
        device         = 'locate'
        osdevice       = 'locate'
        path           = '\Windows\system32\winload.efi'
        systemroot     = '\Windows'
        locale         = $Language
        nx             = 'OptIn'
        bootmenupolicy = 'Standard'
    }
    foreach ($k in $settings.Keys) { Invoke-LbBcdEdit -Store $bcd -Arguments @('/set', $id, $k, $settings[$k]) | Out-Null }
    Invoke-LbBcdEdit -Store $bcd -Arguments @('/set', '{bootmgr}', 'default', $id) | Out-Null
    Invoke-LbBcdEdit -Store $bcd -Arguments @('/set', '{bootmgr}', 'displayorder', $id) | Out-Null
    Set-LbBcdSystemStore -Store $bcd
    Write-LbInfo 'UEFI boot created by hand.'
}

function Mount-LbVhdDisk {
    <# Mounts a VHDX (if it wasn't already) and returns its disk. #>
    param([Parameter(Mandatory)][string]$VhdPath)
    if (-not (Get-VHD -Path $VhdPath).Attached) { Mount-VHD -Path $VhdPath | Out-Null }
    Get-Disk -Number (Get-VHD -Path $VhdPath).DiskNumber
}

function Get-LbZygoteLayout {
    <# Partitions of an already mounted Zygote (to resume a half-finished one). #>
    param([int]$DiskNumber)
    $sys = $null; $win = $null
    foreach ($part in @(Get-Partition -DiskNumber $DiskNumber)) {
        if ($part.GptType -eq $script:GptEsp) { $sys = $part; continue }
        if ($part.GptType -ne $script:GptBasic) { continue }
        $vol = $part | Get-Volume -ErrorAction SilentlyContinue
        if ($vol.FileSystem -eq 'FAT32') { $sys = $part }
        elseif ($vol.FileSystem -eq 'NTFS' -and (-not $win -or $part.Size -gt $win.Size)) { $win = $part }
    }
    if (-not $sys -or -not $win) { throw 'I don''t recognize the Zygote partitions.' }
    # An ESP doesn't take a letter: it goes back to normal and Complete-LbWindowsDisk marks it as ESP at the end.
    if ($sys.GptType -eq $script:GptEsp) { $sys | Set-Partition -GptType $script:GptBasic }
    foreach ($n in $sys.PartitionNumber, $win.PartitionNumber) {
        $part = Get-Partition -DiskNumber $DiskNumber -PartitionNumber $n
        if (-not $part.DriveLetter -or $part.DriveLetter -eq [char]0) { $part | Add-PartitionAccessPath -AssignDriveLetter }
    }
    [pscustomobject]@{
        DiskNumber      = $DiskNumber
        SystemPartition = $sys.PartitionNumber
        System          = Get-LbDriveLetter $DiskNumber $sys.PartitionNumber
        Windows         = Get-LbDriveLetter $DiskNumber $win.PartitionNumber
    }
}

function New-LbZygoteImage {
    <# Creates the Zygote VHDX and applies Windows from the ISO. Leaves it mounted and returns its partitions and the image data. #>
    param([string]$IsoPath, [int]$ImageIndex, [string]$EditionPattern, [int]$DiskGB)
    $p = Get-LbPaths
    if (-not $IsoPath) {
        $IsoPath = Get-ChildItem $p.Iso -Filter *.iso -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1 -ExpandProperty FullName
    }
    if (-not $IsoPath -or -not (Test-Path $IsoPath)) { throw "Can't find the Windows ISO. Put it in $($p.Iso) or use -IsoPath." }
    $isoMounted = $false; $img = $null; $language = $null
    try {
        Write-LbInfo "Mounting the ISO $IsoPath..."
        $isoImg = Mount-DiskImage -ImagePath $IsoPath -StorageType ISO -PassThru
        $isoMounted = $true
        $isoLetter = $null
        for ($t = 0; $t -lt 20 -and -not $isoLetter; $t++) {
            $isoLetter = ($isoImg | Get-Volume -ErrorAction SilentlyContinue).DriveLetter
            if (-not $isoLetter) { Start-Sleep -Milliseconds 500 }
        }
        if (-not $isoLetter) { throw 'The ISO was mounted but has no drive letter.' }
        $wim = "$($isoLetter):\sources\install.wim"
        if (-not (Test-Path $wim)) { $wim = "$($isoLetter):\sources\install.esd" }
        $images = @(Get-WindowsImage -ImagePath $wim)
        if ($ImageIndex -gt 0) { $img = $images | Where-Object { $_.ImageIndex -eq $ImageIndex } | Select-Object -First 1 }
        else { $img = $images | Where-Object { $_.ImageName -match $EditionPattern } | Select-Object -First 1 }
        if (-not $img) {
            $list = ($images | ForEach-Object { "  $($_.ImageIndex): $($_.ImageName)" }) -join "`n"
            throw "Can't find the edition '$EditionPattern'. Editions in the ISO:`n$list`nUse -ImageIndex."
        }
        $details = Get-WindowsImage -ImagePath $wim -Index $img.ImageIndex
        $language = [string](@($details.Languages)[[int]$details.DefaultLanguageIndex])
        $language = ($language -split '\s')[0]   # in case it comes as "es-ES (Default)"
        Write-LbInfo "Edition: $($img.ImageName) (index $($img.ImageIndex)), language $language, version $($details.Version)"

        Write-LbInfo "Creating $($p.ZygoteVhd) ($DiskGB GB, dynamic)..."
        New-VHD -Path $p.ZygoteVhd -SizeBytes ([uint64]$DiskGB * 1GB) -Dynamic | Out-Null
        $disk = Mount-VHD -Path $p.ZygoteVhd -Passthru | Get-Disk
        $layout = Initialize-LbWindowsDisk -DiskNumber $disk.Number -VhdPath $p.ZygoteVhd

        Write-LbInfo 'Applying the Windows image (takes several minutes)...'
        Expand-WindowsImage -ImagePath $wim -Index $img.ImageIndex -ApplyPath "$($layout.Windows)\" | Out-Null

        # "Image fully applied" marker: allows resuming with -Resume if a later step fails.
        $image = [pscustomobject][ordered]@{
            Iso        = Split-Path $IsoPath -Leaf
            ImageIndex = $img.ImageIndex
            ImageName  = $img.ImageName
            Language   = $language
            Version    = [string]$details.Version
        }
        New-Item -ItemType Directory -Force (Join-Path $layout.Windows 'LumenBox') | Out-Null
        [IO.File]::WriteAllText((Join-Path $layout.Windows 'LumenBox\image.json'), ($image | ConvertTo-Json), (New-Object Text.UTF8Encoding($false)))
        [pscustomobject]@{ Layout = $layout; Image = $image }
    }
    finally {
        if ($isoMounted) { Dismount-DiskImage -ImagePath $IsoPath -ErrorAction SilentlyContinue | Out-Null }
    }
}

function New-LumenBoxZygote {
    <#
        Creates the base image the isolated users are cloned from:
        Windows applied from the ISO, UEFI boot, the host GPU driver,
        Sunshine, the Virtual Display Driver and the guest scripts.
        -Resume finishes a half-built Zygote if its image was fully applied; otherwise it starts over.
    #>
    [CmdletBinding()]
    param(
        [string]$IsoPath,
        [int]$ImageIndex = 0,
        [string]$EditionPattern = '^Windows 11 Pro$',
        [int]$DiskGB = 0,
        [ValidatePattern('^$|^[0-9A-Fa-f]{4}:[0-9A-Fa-f]{8}$')][string]$InputLocale = '',   # users' keyboard (e.g. 0409:00000409)
        [switch]$Force,
        [switch]$Resume
    )
    Assert-LbAdmin
    $c = Get-LumenBoxConfig; $p = Get-LbPaths
    if (-not $DiskGB) { $DiskGB = $c.ZygoteDiskGB }
    $msi = Join-Path $p.Payload 'Sunshine-Windows-AMD64-installer.msi'
    $vdd = Join-Path $p.Payload 'VirtualDisplayDriver'
    if (-not (Test-Path $msi)) { throw "$msi is missing." }
    if (-not (Test-Path (Join-Path $vdd 'MttVDD.inf'))) { throw "The Virtual Display Driver is missing in $vdd." }

    if (Test-Path $p.ZygoteVhd) {
        if (@(Get-LbAllInstances | Where-Object { (Get-LbBackend $_) -ne 'Session' }).Count -gt 0) { throw 'The Zygote can''t be touched while VM users exist: their disks depend on it.' }
        if ((Test-Path $p.ZygoteInfo) -and -not $Force) { throw 'A Zygote already exists. Use -Force to redo it.' }
        if (-not (Test-Path $p.ZygoteInfo) -and -not ($Force -or $Resume)) { throw 'There is a half-made Zygote. Use -Resume to finish it or -Force to redo it.' }
    }
    New-Item -ItemType Directory -Force $p.Zygote | Out-Null
    Remove-Item $p.ZygoteInfo -Force -ErrorAction SilentlyContinue

    $gpu = Get-LbPartitionableGpu
    $driver = Get-LbGpuDriverFiles -GpuInstancePath $gpu.Name

    $layout = $null; $image = $null
    try {
        if ($Resume -and -not $Force -and (Test-Path $p.ZygoteVhd)) {
            Write-LbInfo "Resuming the half-made Zygote $($p.ZygoteVhd)..."
            $disk = Mount-LbVhdDisk -VhdPath $p.ZygoteVhd
            $layout = Get-LbZygoteLayout -DiskNumber $disk.Number
            $marker = Join-Path $layout.Windows 'LumenBox\image.json'
            if (Test-Path $marker) {
                $image = Get-Content $marker -Raw -Encoding UTF8 | ConvertFrom-Json
                Write-LbInfo "The image was already applied: $($image.ImageName), $($image.Language)."
            } else {
                Write-LbInfo 'The image was not fully applied: redoing the Zygote.'
                Dismount-VHD -Path $p.ZygoteVhd
                $layout = $null
            }
        }
        if (-not $image) {
            if (Test-Path $p.ZygoteVhd) {
                Set-ItemProperty $p.ZygoteVhd -Name IsReadOnly -Value $false
                Remove-Item $p.ZygoteVhd -Force
            }
            $built = New-LbZygoteImage -IsoPath $IsoPath -ImageIndex $ImageIndex -EditionPattern $EditionPattern -DiskGB $DiskGB
            $layout = $built.Layout; $image = $built.Image
        }

        Install-LbBootFiles -WindowsDrive $layout.Windows -SystemDrive $layout.System -Language $image.Language

        Write-LbInfo 'Copying the host GPU driver (GPU-P)...'
        Copy-LbGpuDriver -WindowsDrive $layout.Windows -DriverFiles $driver

        Write-LbInfo 'Copying Sunshine, the virtual display and the guest scripts...'
        $dest = Join-Path $layout.Windows 'LumenBox'
        $vddDest = Join-Path $dest 'VirtualDisplayDriver'
        New-Item -ItemType Directory -Force $dest, $vddDest | Out-Null
        Copy-Item $msi $dest -Force
        Copy-Item (Join-Path $vdd '*') $vddDest -Recurse -Force
        Copy-LbGuestFiles -WindowsDrive $layout.Windows

        Complete-LbWindowsDisk -Layout $layout
    }
    finally {
        if ((Test-Path $p.ZygoteVhd) -and (Get-VHD -Path $p.ZygoteVhd -ErrorAction SilentlyContinue).Attached) {
            Dismount-VHD -Path $p.ZygoteVhd -ErrorAction SilentlyContinue
        }
    }

    # Read-only: modifying it would break the users' differencing disks.
    Set-ItemProperty $p.ZygoteVhd -Name IsReadOnly -Value $true
    & icacls.exe $p.ZygoteVhd /grant '*S-1-5-83-0:(R)' | Out-Null   # NT VIRTUAL MACHINE\Virtual Machines
    $info = [ordered]@{
        Created       = (Get-Date).ToString('s')
        Iso           = $image.Iso
        ImageIndex    = $image.ImageIndex
        ImageName     = $image.ImageName
        Language      = $image.Language
        Version       = $image.Version
        GpuDriverDirs = @($driver.StoreDirs | ForEach-Object { Split-Path $_ -Leaf })
    }
    if ($InputLocale) { $info.InputLocale = $InputLocale.ToUpper() }
    [IO.File]::WriteAllText($p.ZygoteInfo, ($info | ConvertTo-Json), (New-Object Text.UTF8Encoding($false)))
    Write-LbInfo 'Zygote ready.'
}

# =====================================================================
#  Isolated users
# =====================================================================

function Get-LbInstanceDir { param([string]$Name) Join-Path (Get-LbPaths).Instances $Name.ToLower() }

# A user's folder (its disk, snapshots and its layer of the game library) can be on another drive: then
# <StorageRoot>\instances\<n> is a junction to <X>:\LumenBox\instances\<n>, so every path keeps going through the data folder.

function Get-LbInstanceTarget {
    <# Where the junction of a user on another drive points to; $null if its folder is a normal one (or doesn't exist). #>
    param([string]$Name)
    $item = Get-Item -LiteralPath (Get-LbInstanceDir $Name) -Force -ErrorAction SilentlyContinue
    if ($item -and $item.LinkType -eq 'Junction') { return [string]@($item.Target)[0] }
    $null
}

function Get-LbRootDrive { (Get-LbPaths).Root.Substring(0, 1).ToUpper() }

function Get-LbInstanceDrive {
    param([string]$Name)
    $t = Get-LbInstanceTarget $Name
    if ($t) { $t.Substring(0, 1).ToUpper() } else { Get-LbRootDrive }
}

function Assert-LbUserDrive {
    <# A drive that can hold users: a fixed disk with NTFS or ReFS. Returns its volume. #>
    param([string]$Drive)
    $vol = Get-Volume -DriveLetter $Drive -ErrorAction SilentlyContinue
    if (-not $vol) { throw "The drive ${Drive}: doesn't exist." }
    if ($vol.DriveType -ne 'Fixed') { throw "The drive ${Drive}: is not a fixed disk." }
    if ($vol.FileSystemType -notin 'NTFS', 'ReFS') { throw "The drive ${Drive}: has to be NTFS or ReFS (it is $($vol.FileSystemType))." }
    $vol
}

function New-LbDriveInstancesDir {
    <# <X>:\LumenBox\instances: administrators and SYSTEM write; the rest only read (nothing inherited from the drive). #>
    param([string]$Drive)
    $dir = "${Drive}:\LumenBox\instances"
    New-Item -ItemType Directory -Force $dir | Out-Null
    $acl = New-Object Security.AccessControl.DirectorySecurity
    $acl.SetAccessRuleProtection($true, $false)
    foreach ($sid in 'S-1-5-18', 'S-1-5-32-544') {
        $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule (New-Object Security.Principal.SecurityIdentifier $sid), 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow'))
    }
    $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule (New-Object Security.Principal.SecurityIdentifier 'S-1-5-32-545'), 'ReadAndExecute', 'ContainerInherit,ObjectInherit', 'None', 'Allow'))
    $acl.SetOwner((New-Object Security.Principal.SecurityIdentifier 'S-1-5-32-544'))
    Set-Acl -LiteralPath $dir -AclObject $acl
    $dir
}

function Get-LbFolderBytes { param([string]$Path) [long](Get-ChildItem -LiteralPath $Path -Recurse -Force -File | Measure-Object Length -Sum).Sum }

function Remove-LbEmptyDriveDirs {
    <# After a user left another drive: <X>:\LumenBox\instances and <X>:\LumenBox, if nothing else is left in them. #>
    param([string]$Target)
    foreach ($d in (Split-Path $Target -Parent), (Split-Path (Split-Path $Target -Parent) -Parent)) {
        if ((Test-Path -LiteralPath $d) -and -not (Get-ChildItem -LiteralPath $d -Force -ErrorAction SilentlyContinue)) { Remove-Item -LiteralPath $d -Force -ErrorAction SilentlyContinue }
    }
}
function Remove-LbJunction {
    <# Deletes only the junction, never what it points to. #>
    param([string]$Path)
    [IO.Directory]::Delete($Path, $false)
}

function Read-LbInstance {
    param([string]$Name)
    $f = Join-Path (Get-LbInstanceDir $Name) 'instance.json'
    if (-not (Test-Path $f)) { throw "The isolated user '$Name' doesn't exist." }
    Get-Content $f -Raw -Encoding UTF8 | ConvertFrom-Json
}

function Save-LbInstance {
    param($Instance)
    $dir = Get-LbInstanceDir $Instance.Name
    New-Item -ItemType Directory -Force $dir | Out-Null
    $file = Join-Path $dir 'instance.json'
    $isNew = -not (Test-Path $file)
    [IO.File]::WriteAllText($file, ($Instance | ConvertTo-Json -Depth 5), (New-Object Text.UTF8Encoding($false)))
    if ($isNew) { Protect-LbInstanceFile $file }
}

function Protect-LbInstanceFile {
    <# instance.json holds the passwords (encrypted with machine DPAPI): only SYSTEM and Administrators can read it. Only the file; the folder and the disk are left alone. #>
    param([string]$Path)
    $acl = New-Object Security.AccessControl.FileSecurity
    $acl.SetAccessRuleProtection($true, $false)
    foreach ($sid in 'S-1-5-18', 'S-1-5-32-544') {
        $id = New-Object Security.Principal.SecurityIdentifier $sid
        $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule $id, 'FullControl', 'Allow'))
    }
    $acl.SetOwner((New-Object Security.Principal.SecurityIdentifier 'S-1-5-32-544'))
    Set-Acl -LiteralPath $Path -AclObject $acl
}

function Get-LbAllInstances {
    $root = (Get-LbPaths).Instances
    if (-not (Test-Path $root)) { return }
    foreach ($d in Get-ChildItem $root -Directory) {
        $f = Join-Path $d.FullName 'instance.json'
        if (Test-Path $f) {
            try { Get-Content $f -Raw -Encoding UTF8 | ConvertFrom-Json }
            catch { Write-Warning "Could not read ${f}: $($_.Exception.Message)" }
        }
    }
}

function Get-LbAdminGroupName {
    param([string]$Language)
    switch -Regex ($Language) {
        '^(es|pt)' { return 'Administradores' }
        '^fr'      { return 'Administrateurs' }
        '^de'      { return 'Administratoren' }
        default    { return 'Administrators' }
    }
}

function Get-LbUnattend {
    param($Instance, [string]$Password, [string]$Language)
    if (-not $Language) { $Language = (Get-Culture).Name }
    # Keyboard: the one in config.json or zygote.json (InputLocale). Otherwise, the one of the user running this, which as SYSTEM
    # (the app's service) would not be the PC owner's.
    $keyboard = (Get-LumenBoxConfig).InputLocale
    if (-not $keyboard -and (Test-Path (Get-LbPaths).ZygoteInfo)) {
        $z = Get-Content (Get-LbPaths).ZygoteInfo -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($z.PSObject.Properties.Name -contains 'InputLocale') { $keyboard = $z.InputLocale }
    }
    if (-not $keyboard) { try { $keyboard = @((Get-WinUserLanguageList)[0].InputMethodTips)[0] } catch { } }
    if (-not $keyboard) { $keyboard = $Language }
    $computer = Get-LbGuestComputerName $Instance
    $xml = [IO.File]::ReadAllText((Join-Path $script:Templates 'unattend.xml'), [Text.Encoding]::UTF8)
    $values = @{
        '{{COMPUTERNAME}}' = [Security.SecurityElement]::Escape($computer)
        '{{TIMEZONE}}'     = [Security.SecurityElement]::Escape((Get-TimeZone).Id)
        '{{LANGUAGE}}'     = [Security.SecurityElement]::Escape($Language)
        '{{INPUTLOCALE}}'  = [Security.SecurityElement]::Escape($keyboard)
        '{{USERNAME}}'     = [Security.SecurityElement]::Escape($Instance.UserName)
        '{{PASSWORD}}'     = [Security.SecurityElement]::Escape($Password)
        '{{ADMINGROUP}}'   = [Security.SecurityElement]::Escape((Get-LbAdminGroupName $Language))
    }
    foreach ($k in $values.Keys) { $xml = $xml.Replace($k, $values[$k]) }
    $xml
}

function Write-LbInstanceIdentity {
    <#
        Writes the user's unattend.xml and its data (IP, port, accounts) to its disk.
        With -CloneId the disk already has an installed Windows (a clone, a template or a backup): there is no unattend.xml,
        and on its next start the guest takes the new identity (network, computer name, Sunshine, WARP) once.
    #>
    param($Instance, [string]$VhdPath, [string]$CloneId)
    $W = Mount-LbWindowsVhd -VhdPath $VhdPath
    try {
        $userPassword = Unprotect-LbSecret $Instance.UserPassword
        $utf8 = New-Object Text.UTF8Encoding($false)
        New-Item -ItemType Directory -Force "$W\LumenBox" | Out-Null
        if (-not $CloneId) {
            $zygote = Get-Content (Get-LbPaths).ZygoteInfo -Raw -Encoding UTF8 | ConvertFrom-Json
            New-Item -ItemType Directory -Force "$W\Windows\Panther" | Out-Null
            [IO.File]::WriteAllText("$W\Windows\Panther\unattend.xml", (Get-LbUnattend -Instance $Instance -Password $userPassword -Language $zygote.Language), $utf8)
        }
        $guest = [ordered]@{
            Name             = $Instance.Name
            Ip               = $Instance.Ip
            PrefixLength     = $Instance.PrefixLength
            Gateway          = $Instance.Gateway
            Dns              = @($Instance.Dns)
            Mac              = $Instance.Mac
            Port             = $Instance.Port
            UserName         = $Instance.UserName
            UserPassword     = $userPassword
            SunshineUser     = $Instance.SunshineUser
            SunshinePassword = Unprotect-LbSecret $Instance.SunshinePassword
            ComputerName     = Get-LbGuestComputerName $Instance
        }
        if ($CloneId) { $guest.CloneId = $CloneId }
        [IO.File]::WriteAllText("$W\LumenBox\instance.json", ($guest | ConvertTo-Json), $utf8)
        Copy-LbGuestFiles -WindowsDrive $W
        Write-LbGuestRescueKey -Instance $Instance -WindowsDrive $W
    }
    finally { Dismount-VHD -Path $VhdPath }
}

function New-LbInstanceDisk {
    param($Instance)
    $vhd = Join-Path (Get-LbInstanceDir $Instance.Name) 'disk.vhdx'
    # Right after the VM shuts down, its process can take a moment to release the disk.
    for ($t = 0; (Test-Path $vhd) -and $t -lt 15; $t++) {
        try { Remove-Item $vhd -Force -ErrorAction Stop } catch { if ($t -eq 14) { throw } ; Start-Sleep -Seconds 2 }
    }
    New-VHD -Path $vhd -ParentPath (Get-LbPaths).ZygoteVhd -Differencing | Out-Null
    Write-LbInstanceIdentity -Instance $Instance -VhdPath $vhd
    $vhd
}

function Set-LbWindowsDiskSize {
    <#
        Makes the Windows partition (C:) of a VHDX SizeGB. Works with a user's differencing disk:
        if the virtual disk is too small it grows it first (Resize-VHD), and if less than it has is requested, it shrinks C:
        (the virtual disk stays the same, but the user only sees SizeGB). With the VM off. Returns the size and free space of C:.
    #>
    param([Parameter(Mandatory)][string]$VhdPath, [Parameter(Mandatory)][ValidateRange(32, 4096)][int]$SizeGB, [switch]$GrowOnly)
    $target = [uint64]$SizeGB * 1GB
    if ($GrowOnly) {
        # Check before touching anything: with GrowOnly, C: is never shrunk.
        $d0 = Mount-VHD -Path $VhdPath -Passthru -ReadOnly | Get-Disk
        try {
            $p0 = Get-Partition -DiskNumber $d0.Number | Where-Object { $_.GptType -eq $script:GptBasic } | Sort-Object Size -Descending | Select-Object -First 1
            if ($p0 -and $target -le [uint64]$p0.Size + 1MB) { throw "It can only be enlarged: C: already has $([math]::Round($p0.Size / 1GB, 1)) GB." }
        }
        finally { Dismount-VHD -Path $VhdPath -ErrorAction SilentlyContinue }
    }
    $open = {
        $d = Mount-VHD -Path $VhdPath -Passthru | Get-Disk
        $p = Get-Partition -DiskNumber $d.Number | Where-Object { $_.GptType -eq $script:GptBasic } | Sort-Object Size -Descending | Select-Object -First 1
        if (-not $p) { Dismount-VHD -Path $VhdPath; throw "Disk $VhdPath has no Windows partition." }
        $p
    }
    $part = & $open
    try {
        # The Windows partition is the last one: it needs its start + the requested size + 1 MB for the backup GPT.
        $needed = [uint64]$part.Offset + $target + 1MB
        $virtual = (Get-VHD -Path $VhdPath).Size
        if ($needed -gt $virtual) {
            Dismount-VHD -Path $VhdPath
            $newSize = [uint64]([math]::Ceiling($needed / 1MB) * 1MB)
            Write-LbInfo "Enlarging the virtual disk from $([math]::Round($virtual / 1GB)) to $([math]::Round($newSize / 1GB)) GB..."
            Resize-VHD -Path $VhdPath -SizeBytes $newSize
            $part = & $open
            # Windows sometimes doesn't see the new space until the disk is read again.
            Update-Disk -Number $part.DiskNumber -ErrorAction SilentlyContinue
            $part = Get-Partition -DiskNumber $part.DiskNumber -PartitionNumber $part.PartitionNumber
        }
        $range = Get-PartitionSupportedSize -DiskNumber $part.DiskNumber -PartitionNumber $part.PartitionNumber
        $size = [uint64][math]::Min($target, $range.SizeMax)
        if ($size -lt $range.SizeMin) {
            throw "C: can't stay at $SizeGB GB: it already has $([math]::Ceiling($range.SizeMin / 1GB)) GB used or unmovable."
        }
        if ([math]::Abs([double]$size - [double]$part.Size) -gt 1MB) {
            Write-LbInfo "Changing C: from $([math]::Round($part.Size / 1GB, 1)) to $([math]::Round($size / 1GB, 1)) GB..."
            Resize-Partition -DiskNumber $part.DiskNumber -PartitionNumber $part.PartitionNumber -Size $size
        }
        $vol = Get-Partition -DiskNumber $part.DiskNumber -PartitionNumber $part.PartitionNumber | Get-Volume
        [pscustomobject]@{ SizeGB = [math]::Round($vol.Size / 1GB, 1); FreeGB = [math]::Round($vol.SizeRemaining / 1GB, 1) }
    }
    finally { Dismount-VHD -Path $VhdPath -ErrorAction SilentlyContinue }
}

function Resize-LumenBoxDisk {
    <# Grows an isolated user's disk (C:) to SizeGB. With the user off. It can't shrink. #>
    [CmdletBinding()] param([Parameter(Mandatory)][string]$Name, [Parameter(Mandatory)][ValidateRange(32, 4096)][int]$SizeGB)
    Assert-LbAdmin
    $i = Read-LbInstance $Name
    if ((Get-LbBackend $i) -eq 'Session') { throw "'$Name' is a Windows user session: disk resize is only available for virtual machines." }
    Assert-LbInstanceOff $i
    $vhd = Join-Path (Get-LbInstanceDir $Name) 'disk.vhdx'
    $info = Set-LbWindowsDiskSize -VhdPath $vhd -SizeGB $SizeGB -GrowOnly
    $i | Add-Member -NotePropertyName DiskGB -NotePropertyValue $SizeGB -Force
    Save-LbInstance $i
    Write-LbInfo "Disk of '$Name': C: now has $($info.SizeGB) GB ($($info.FreeGB) GB free)."
    $info
}

function Set-LumenBoxPort {
    <#
        Changes an isolated user's Moonlight base port (with the user off): saves it in its instance.json, in the
        instance.json inside its Windows (Sunshine applies it on the next start) and rebuilds its firewall rules.
        The network (HNS) picks it up at start. Moonlight will need to add the PC with the new port; pairing is kept.
    #>
    [CmdletBinding()] param([Parameter(Mandatory)][string]$Name, [Parameter(Mandatory)][ValidateRange(1030, 49100)][int]$Port)
    Assert-LbAdmin
    $i = Read-LbInstance $Name
    $backend = Get-LbBackend $i
    if ($backend -eq 'Session') { throw "'$Name' is a Windows user session: change its port from the LumenBox app or service." }
    if ($backend -ne 'Hcs') { throw "'$Name' is a classic VM: changing the port is only available for light VMs." }
    Assert-LbInstanceOff $i
    $old = [int]$i.Port
    if ($Port -eq $old) { Write-LbInfo "'$Name' already uses port $Port."; return }
    $others = @(Get-LbAllInstances | Where-Object { $_.Name -ne $Name })
    $reserved = @($others | Where-Object { $_.Port } | ForEach-Object { [int]$_.Port }) + @(Get-LbForeignBasePorts)
    if (-not (Test-LbPortFree -BasePort $Port -ReservedBases $reserved)) {
        throw "Port $Port is not free: one of its ports ($($Port - 5) to $($Port + 21)) is used by another program or user, or falls in a range reserved by Windows."
    }
    # Inside its Windows: only the Port field of the guest's instance.json is touched.
    $vhd = Join-Path (Get-LbInstanceDir $Name) 'disk.vhdx'
    $W = Mount-LbWindowsVhd -VhdPath $vhd
    try {
        $f = "$W\LumenBox\instance.json"
        if (-not (Test-Path $f)) { throw "Can't find $f inside its disk." }
        $g = Get-Content $f -Raw -Encoding UTF8 | ConvertFrom-Json
        $g.Port = $Port
        [IO.File]::WriteAllText($f, ($g | ConvertTo-Json), (New-Object Text.UTF8Encoding($false)))
    }
    finally { Dismount-VHD -Path $vhd }
    Remove-LbInstancePorts -Instance $i
    $i.Port = $Port
    Save-LbInstance $i
    Add-LbFirewallRules -Instance $i
    Write-LbInfo "Port of '$Name': $old -> $Port. In Moonlight, add the PC with the new port."
}

function Set-LumenBoxResources {
    <#
        Changes the maximum RAM and the CPUs of an isolated user (with the user off). For lightweight VMs HCS reads both values from
        instance.json on every start, so saving them is enough; for Hyper-V VMs they are also applied to the VM.
    #>
    [CmdletBinding()] param(
        [Parameter(Mandatory)][string]$Name,
        [ValidateRange(0, 24)][int]$MemoryGB = 0,
        [ValidateRange(0, 16)][int]$Cpu = 0
    )
    Assert-LbAdmin
    $i = Read-LbInstance $Name
    if ((Get-LbBackend $i) -eq 'Session') { throw "'$Name' is a Windows user session: RAM and CPU limits only apply to virtual machines." }
    Assert-LbInstanceOff $i
    $hostCpus = [Environment]::ProcessorCount
    if ($Cpu -gt $hostCpus) { throw "The PC has $hostCpus CPUs: it can't be given $Cpu." }
    if ($MemoryGB -and $MemoryGB -lt 2) { throw 'Windows 11 needs at least 2 GB of RAM.' }
    $old = "$($i.MemoryGB) GB and $($i.Cpu) CPUs"
    if ($MemoryGB) { $i.MemoryGB = $MemoryGB }
    if ($Cpu) { $i.Cpu = $Cpu }
    if ((Get-LbBackend $i) -ne 'Hcs') {
        Set-VM -Name $i.VMName -ProcessorCount $i.Cpu -MemoryStartupBytes ([int64]$i.MemoryGB * 1GB)
    }
    Save-LbInstance $i
    Write-LbInfo "Resources of '$Name': $old -> $($i.MemoryGB) GB and $($i.Cpu) CPUs."
}

function Set-LbGpuPartition {
    param([string]$VMName, [int]$Percent)
    $div = 100 / [decimal]$Percent
    $small = [uint64]([decimal]1000000000 / $div)
    $big = [uint64]([decimal][uint64]::MaxValue / $div)
    Set-VMGpuPartitionAdapter -VMName $VMName `
        -MinPartitionVRAM $small -MaxPartitionVRAM $small -OptimalPartitionVRAM $small `
        -MinPartitionEncode $big -MaxPartitionEncode $big -OptimalPartitionEncode $big `
        -MinPartitionDecode $small -MaxPartitionDecode $small -OptimalPartitionDecode $small `
        -MinPartitionCompute $small -MaxPartitionCompute $small -OptimalPartitionCompute $small
}

function New-LbInstanceVM {
    param($Instance, [string]$VhdPath)
    $c = Get-LumenBoxConfig
    $dir = Get-LbInstanceDir $Instance.Name
    $gpu = Get-LbPartitionableGpu
    New-VM -Name $Instance.VMName -Generation 2 -MemoryStartupBytes ([int64]$Instance.MemoryGB * 1GB) -VHDPath $VhdPath -Path $dir -SwitchName $c.SwitchName | Out-Null
    # GPU-P requires static memory and doesn't support saved state or checkpoints.
    # When the PC shuts down, each user shuts down cleanly; when it starts, the ones that were running come back by themselves
    # (staggered, starting at 30 s so the GPU driver is already loaded).
    $delay = 30 + 20 * [Math]::Max(0, [int]($Instance.Ip -split '\.')[-1] - [int]$c.FirstHostOctet)
    Set-VM -Name $Instance.VMName -ProcessorCount $Instance.Cpu -StaticMemory -CheckpointType Disabled `
        -AutomaticCheckpointsEnabled $false -AutomaticStartAction StartIfRunning -AutomaticStartDelay $delay -AutomaticStopAction ShutDown `
        -GuestControlledCacheTypes $true -LowMemoryMappedIoSpace 1GB -HighMemoryMappedIoSpace 32GB
    Set-VMFirmware -VMName $Instance.VMName -EnableSecureBoot On -SecureBootTemplate 'MicrosoftWindows'
    try {
        Set-VMKeyProtector -VMName $Instance.VMName -NewLocalKeyProtector
        Enable-VMTPM -VMName $Instance.VMName
    } catch { Write-Warning "No virtual TPM: $($_.Exception.Message)" }
    Set-VMNetworkAdapter -VMName $Instance.VMName -StaticMacAddress $Instance.Mac
    # "Guest Service Interface" (for Copy-VMFile)
    Get-VMIntegrationService -VMName $Instance.VMName | Where-Object { $_.Id -match '6C09BB55-D683-4DA0-8931-C9BF705F6480' } | Enable-VMIntegrationService
    Add-VMGpuPartitionAdapter -VMName $Instance.VMName -InstancePath $gpu.Name
    Set-LbGpuPartition -VMName $Instance.VMName -Percent $Instance.GpuPercent
}

function Add-LbFirewallRules {
    <# Opens the user's Sunshine ports in the host firewall. #>
    param($Instance)
    $ports = Get-LbSunshinePorts $Instance.Port
    New-NetFirewallRule -DisplayName "LumenBox $($Instance.Name) TCP" -Group 'LumenBox' -Direction Inbound -Protocol TCP -LocalPort $ports.Tcp -Action Allow -Profile Any | Out-Null
    New-NetFirewallRule -DisplayName "LumenBox $($Instance.Name) UDP" -Group 'LumenBox' -Direction Inbound -Protocol UDP -LocalPort $ports.Udp -Action Allow -Profile Any | Out-Null
}

function Add-LbInstancePorts {
    <# Classic VMs: forwards the ports with Windows NAT and opens the firewall. For lightweight VMs HNS forwards them (New-LbLiteEndpoint). #>
    param($Instance)
    $c = Get-LumenBoxConfig
    $ports = Get-LbSunshinePorts $Instance.Port
    foreach ($pt in $ports.Tcp) {
        Add-NetNatStaticMapping -NatName $c.NatName -Protocol TCP -ExternalIPAddress '0.0.0.0/24' -ExternalPort $pt -InternalIPAddress $Instance.Ip -InternalPort $pt | Out-Null
    }
    foreach ($pt in $ports.Udp) {
        Add-NetNatStaticMapping -NatName $c.NatName -Protocol UDP -ExternalIPAddress '0.0.0.0/24' -ExternalPort $pt -InternalIPAddress $Instance.Ip -InternalPort $pt | Out-Null
    }
    Add-LbFirewallRules $Instance
}

function Remove-LbInstancePorts {
    param($Instance)
    if ((Get-LbBackend $Instance) -eq 'Session') {
        foreach ($proto in 'TCP', 'UDP') {
            Get-NetFirewallRule -DisplayName "LumenBox Session $($Instance.Name) $proto" -ErrorAction SilentlyContinue |
                Remove-NetFirewallRule -ErrorAction SilentlyContinue
        }
        return
    }
    $c = Get-LumenBoxConfig
    if (Get-Command Get-NetNatStaticMapping -ErrorAction SilentlyContinue) {
        Get-NetNatStaticMapping -NatName $c.NatName -ErrorAction SilentlyContinue |
            Where-Object { $_.InternalIPAddress -eq $Instance.Ip } |
            Remove-NetNatStaticMapping -Confirm:$false -ErrorAction SilentlyContinue
    }
    Get-NetFirewallRule -Group 'LumenBox' -ErrorAction SilentlyContinue |
        Where-Object { $_.DisplayName -like "LumenBox $($Instance.Name) *" } |
        Remove-NetFirewallRule -ErrorAction SilentlyContinue
}

function New-LumenBox {
    <#
        Creates an isolated user: differencing disk on top of the Zygote, its own IP on a NAT and Sunshine ports forwarded on the host.
          -Backend Hcs (default): lightweight VM, like Windows Sandbox or WSL2. Uses RAM on demand (MemoryGB is the maximum),
                                      shares the whole GPU through GPU-PV and doesn't show up in Hyper-V Manager.
          -Backend HyperV: classic Hyper-V VM with a fixed slice of the GPU (GPU-P) and all its RAM reserved.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][ValidatePattern('^[A-Za-z][A-Za-z0-9-]{1,10}$')][string]$Name,
        [ValidateSet('', 'Hcs', 'HyperV')][string]$Backend = '',
        [int]$Port = 0,
        [int]$MemoryGB = 0,
        [int]$Cpu = 0,
        [ValidateRange(0, 100)][int]$GpuPercent = 0,
        [string]$UserName = '',
        # Size of C: in GB. 0 = the Zygote's (ZygoteDiskGB). It can be more (the disk grows) or less (C: shrinks).
        [ValidateRange(0, 4096)][int]$DiskGB = 0,
        # Instead of a clean Windows: a copy of a template (its disk stays shared, read-only), of another user (off)
        # or of a backup folder made with Backup-LumenBox. Only for lightweight VMs.
        [string]$Template,
        [string]$CloneFrom,
        [string]$BackupPath,
        [Security.SecureString]$BackupPassword,
        # Drive for its folder (disk, snapshots): '' or the data folder's drive = in the data folder. Only for lightweight VMs.
        [ValidatePattern('^$|^[A-Za-z]$')][string]$Drive = ''
    )
    Assert-LbAdmin
    $c = Get-LumenBoxConfig; $p = Get-LbPaths
    $source = $null   # what the copy comes from: its account and its GPU driver are kept
    if (@($Template, $CloneFrom, $BackupPath | Where-Object { $_ }).Count -gt 1) { throw 'Choose only one of -Template, -CloneFrom and -BackupPath.' }
    if ($Template) { $source = Get-LumenBoxTemplate -Template $Template; if (-not $source) { throw "The template '$Template' doesn't exist." } }
    if ($CloneFrom) {
        $source = Read-LbInstance $CloneFrom
        if ((Get-LbBackend $source) -ne 'Hcs') { throw 'Only light VMs can be cloned.' }
        Assert-LbInstanceOff $source
    }
    if ($BackupPath) { $source = Read-LbBackup -Path $BackupPath -Password $BackupPassword }
    if ($source) {
        $Backend = 'Hcs'
        if (-not $UserName) { $UserName = $source.UserName }
        if (-not $MemoryGB) { $MemoryGB = [int]$source.MemoryGB }
        if (-not $Cpu) { $Cpu = [int]$source.Cpu }
    }
    if (-not $Backend) { $Backend = if ($c.DefaultBackend -eq 'HyperV') { 'HyperV' } else { 'Hcs' } }
    $hcs = $Backend -eq 'Hcs'
    if (-not (Test-Path $p.ZygoteInfo)) { throw 'First create the Zygote with New-LumenBoxZygote (or finish it with -Resume).' }
    if (-not $hcs -and -not (Get-VMSwitch -Name $c.SwitchName -ErrorAction SilentlyContinue)) { throw 'First set up the host with Initialize-LumenBoxHost -HyperV.' }
    $Name = $Name.ToLower()
    if (Test-Path (Join-Path (Get-LbInstanceDir $Name) 'instance.json')) { throw "The isolated user '$Name' already exists." }
    $vmName = "LumenBox-$Name"
    if (-not $hcs -and (Get-VM -Name $vmName -ErrorAction SilentlyContinue)) { throw "A VM called $vmName already exists." }
    if (-not $MemoryGB) { $MemoryGB = $c.DefaultMemoryGB }
    if (-not $Cpu) { $Cpu = $c.DefaultCpu }
    if (-not $GpuPercent) { $GpuPercent = $c.DefaultGpuPercent }
    if (-not $UserName) { $UserName = $Name }

    # Two users created at the same time (different processes) would pick the same IP and ports: picking them and
    # saving instance.json run under a system-wide mutex.
    $alloc = New-Object Threading.Mutex($false, 'Global\LumenBoxAllocate')
    $acquired = $false
    try { $acquired = $alloc.WaitOne([TimeSpan]::FromMinutes(2)) } catch [Threading.AbandonedMutexException] { $acquired = $true }
    if (-not $acquired) { $alloc.Dispose(); throw 'Timed out waiting for another user creation to finish.' }
    try {
    if (Test-Path (Join-Path (Get-LbInstanceDir $Name) 'instance.json')) { throw "The isolated user '$Name' already exists." }
    $others = @(Get-LbAllInstances)
    $netPrefix = if ($hcs) { $c.LiteNetworkPrefix } else { $c.NetworkPrefix }
    $usedIps = @($others | Where-Object { $_.Ip } | ForEach-Object { $_.Ip })
    $octet = [int]$c.FirstHostOctet
    while ($usedIps -contains "$netPrefix.$octet") { $octet++ }
    if ($octet -gt 250) { throw 'There are no free IPs left on the isolated users network.' }

    $reserved = @($others | Where-Object { $_.Port } | ForEach-Object { [int]$_.Port }) + @(Get-LbForeignBasePorts)
    if ($Port) {
        if (-not (Test-LbPortFree -BasePort $Port -ReservedBases $reserved)) { throw "Port $Port (or one of its neighbors) is not free, or falls in the range Hyper-V reserves." }
    } else {
        $Port = [int]$c.PortStart
        while (-not (Test-LbPortFree -BasePort $Port -ReservedBases $reserved)) {
            $Port += [int]$c.PortStep
            if ($Port -gt 49100) { throw 'Can''t find a free port below 49152.' }
        }
    }

    $vmMacs = if (Get-Command Get-VMNetworkAdapter -ErrorAction SilentlyContinue) {
        @(Get-VMNetworkAdapter -All -ErrorAction SilentlyContinue | ForEach-Object { $_.MacAddress })
    } else { @() }
    $macs = @($others | Where-Object { $_.Mac } | ForEach-Object { ([string]$_.Mac) -replace '[-:]', '' }) + $vmMacs
    do { $mac = '00155D' + ((1..3 | ForEach-Object { '{0:X2}' -f (Get-Random -Maximum 256) }) -join '') } while ($macs -contains $mac)

    $zinfo = Get-Content $p.ZygoteInfo -Raw -Encoding UTF8 | ConvertFrom-Json
    $fields = [ordered]@{ Name = $Name; Backend = $Backend }
    if ($hcs) { $fields.VmId = [guid]::NewGuid().ToString(); $fields.EndpointId = [guid]::NewGuid().ToString() }
    else { $fields.VMName = $vmName; $fields.GpuPercent = $GpuPercent }
    $rest = [ordered]@{
        Created          = (Get-Date).ToString('s')
        Ip               = "$netPrefix.$octet"
        Gateway          = "$netPrefix.1"
        PrefixLength     = 24
        Dns              = @(Get-LbHostDns)
        Mac              = $mac
        Port             = $Port
        MemoryGB         = $MemoryGB
        Cpu              = $Cpu
        UserName         = $UserName
        UserPassword     = $(if ($source) { Protect-LbSecret (Unprotect-LbSecret $source.UserPassword) } else { Protect-LbSecret (New-LbPassword) })
        SunshineUser     = 'lumenbox'
        SunshinePassword = Protect-LbSecret (New-LbPassword)
        # Which version of the guest files and of the GPU driver it has (to warn when it needs an update).
        GuestVersion     = Get-LbGuestRevision
        GpuDriverDirs    = $(if ($source) { @($source.GpuDriverDirs) } else { @($zinfo.GpuDriverDirs) })
    }
    if ($Template) { $rest.Template = $source.Name }
    foreach ($k in 'CpuLimit', 'CpuPriority', 'Library') {
        if ($source -and $source.PSObject.Properties.Name -contains $k -and $null -ne $source.$k) { $rest[$k] = $source.$k }
    }
    foreach ($k in $rest.Keys) { $fields[$k] = $rest[$k] }
    $inst = [pscustomobject]$fields
    $Drive = $Drive.ToUpper()
    if ($Drive -and $Drive -ne (Get-LbRootDrive)) {
        if (-not $hcs) { throw 'Only light VMs can be on another drive.' }
        [void](Assert-LbUserDrive $Drive)
        $target = Join-Path (New-LbDriveInstancesDir $Drive) $Name
        # What a failed creation with this name left there.
        if (Test-Path -LiteralPath $target) { Remove-Item -LiteralPath $target -Recurse -Force }
        New-Item -ItemType Directory -Force $target | Out-Null
        New-Item -ItemType Directory -Force $p.Instances | Out-Null
        New-Item -ItemType Junction -Path (Get-LbInstanceDir $Name) -Target $target | Out-Null
        Write-LbInfo "Its disk goes on ${Drive}: ($target)."
    }
    Save-LbInstance $inst
    } finally { if ($acquired) { try { $alloc.ReleaseMutex() } catch { } }; $alloc.Dispose() }
    try {
        if ($hcs) {
            Write-LbInfo "Creating its connection to the network '$($c.LiteNetworkName)': IP $($inst.Ip) and ports $($Port - 5)-$($Port + 21) forwarded..."
            [void](New-LbLiteEndpoint -Instance $inst)
        }
        if ($source) {
            $vhd = Join-Path (Get-LbInstanceDir $Name) 'disk.vhdx'
            if ($Template) {
                Write-LbInfo "Creating the disk of '$Name' on top of the template '$Template'..."
                New-VHD -Path $vhd -ParentPath (Get-LbTemplateDisk $Template) -Differencing | Out-Null
            } elseif ($CloneFrom) {
                Write-LbInfo "Copying the disk of '$($CloneFrom.ToLower())' (only what differs from the Zygote; it can take a few minutes)..."
                Copy-LbFlatDisk -From (Get-LbDiskPath $source) -To $vhd
            } else {
                Write-LbInfo "Copying the disk of the backup (it can take a few minutes)..."
                Copy-LbBackupDisk -Backup $source -To $vhd
            }
            Write-LbInstanceIdentity -Instance $inst -VhdPath $vhd -CloneId ([guid]::NewGuid().ToString())
            if (-not $DiskGB -and $source.PSObject.Properties.Name -contains 'DiskGB' -and $source.DiskGB) {
                # The copy already has that C: size: it is only written down.
                $inst | Add-Member -NotePropertyName DiskGB -NotePropertyValue ([int]$source.DiskGB) -Force
                Save-LbInstance $inst
            }
        } else {
            Write-LbInfo "Creating the disk of '$Name' on top of the Zygote..."
            $vhd = New-LbInstanceDisk -Instance $inst
        }
        if ($DiskGB) {
            if ($DiskGB -lt 32) { throw 'The disk has to be at least 32 GB.' }
            $d = Set-LbWindowsDiskSize -VhdPath $vhd -SizeGB $DiskGB
            $inst | Add-Member -NotePropertyName DiskGB -NotePropertyValue $DiskGB -Force
            Save-LbInstance $inst
            Write-LbInfo "Disk of '$Name': C: of $($d.SizeGB) GB ($($d.FreeGB) GB free)."
        }
        if ($hcs) {
            Add-LbFirewallRules -Instance $inst
            Write-LbInfo "Light VM: up to $MemoryGB GB of RAM (used on demand), $Cpu CPUs and the shared GPU."
        } else {
            Write-LbInfo "Creating the VM $vmName ($MemoryGB GB, $Cpu CPUs, $GpuPercent% of GPU)..."
            New-LbInstanceVM -Instance $inst -VhdPath $vhd
            Write-LbInfo "Forwarding ports $($Port - 5)-$($Port + 21) to $($inst.Ip)..."
            Add-LbInstancePorts -Instance $inst
        }
    } catch {
        $err = $_
        Write-Warning "Failed to create '$Name': $($err.Exception.Message). Undoing what was created..."
        Remove-LumenBox -Name $Name -Force -ErrorAction SilentlyContinue
        throw $err
    }
    Write-LbInfo "Isolated user '$Name' created."
    Get-LumenBox -Name $Name
}

function Get-LumenBox {
    <#
        Lists the isolated users: type, state, Moonlight address and RAM.
        RAM_GB is the maximum; RAM_used_GB is what it really takes on the host (a Hyper-V VM takes all of its maximum while running).
    #>
    [CmdletBinding()] param([string]$Name)
    $list = if ($Name) { @(Read-LbInstance $Name) } else { @(Get-LbAllInstances) }
    $lan = @(Get-LbHostLanIPs)
    foreach ($i in $list) {
        $backend = Get-LbBackend $i
        $hcs = $backend -eq 'Hcs'
        $isSession = $backend -eq 'Session'
        $state = '?'
        $ramUse = $null
        if ($hcs) {
            try { $state = Get-LbLiteVmState $i.VmId } catch { Write-Verbose (Get-LbErrorText $_) }
            $proc = Get-LbLiteProcess $i
            if ($proc) { $ramUse = [math]::Round($proc.WorkingSet64 / 1GB, 1) } elseif ($state -eq 'Off') { $ramUse = 0 }
        } elseif ($isSession) {
            $st = Get-LbSessionState $i.WindowsUser
            $state = $st.State
            if ($st.SessionId) {
                $bytes = (Get-Process -ErrorAction SilentlyContinue | Where-Object { $_.SessionId -eq $st.SessionId } | Measure-Object WorkingSet64 -Sum).Sum
                if ($null -ne $bytes) { $ramUse = [math]::Round([double]$bytes / 1GB, 1) }
            } elseif ($state -eq 'Off') { $ramUse = 0 }
        } else {
            try {
                if (Get-Command Get-VM -ErrorAction SilentlyContinue) {
                    $vm = Get-VM -Name $i.VMName -ErrorAction Stop
                    $state = [string]$vm.State
                    $ramUse = [math]::Round($vm.MemoryAssigned / 1GB, 1)
                } else { $state = 'No Hyper-V' }
            } catch { if ($_.Exception.Message -match 'encontr|find') { $state = 'No VM' } }
        }
        $sunshine = '-'
        if ($i.Ip -and $i.Port -and (Test-LbTcp $i.Ip ([int]$i.Port) 600)) { $sunshine = 'Listening' }
        [pscustomobject][ordered]@{
            Name        = $i.Name
            Type        = if ($hcs) { 'Light' } elseif ($isSession) { 'Session' } else { 'Hyper-V' }
            State       = $state
            Sunshine    = $sunshine
            IP          = $i.Ip
            Port        = $i.Port
            Moonlight   = (($lan | ForEach-Object { "$($_):$($i.Port)" }) -join ', ')
            RAM_GB      = if ($isSession) { $null } else { $i.MemoryGB }
            RAM_used_GB = $ramUse
            CPU         = if ($isSession) { $null } else { $i.Cpu }
            GPU         = if ($hcs) { 'shared' } elseif ($isSession) { 'host' } else { "$($i.GpuPercent)%" }
        }
    }
}

function Get-LbRemoteTarget {
    <#
        How the host reaches PowerShell inside the user:
          - Hyper-V VM: PowerShell Direct (no network).
          - Lightweight VM: PowerShell Direct can't see it, so it goes through WinRM over HTTPS to its internal IP. With HTTPS there is no need
            to touch TrustedHosts on the host; the guest certificate is self-signed and it is only reached through the internal network.
    #>
    param($Instance)
    $backend = Get-LbBackend $Instance
    if ($backend -eq 'Session') { throw "'$($Instance.Name)' is a Windows user session, not a virtual machine." }
    if ($backend -eq 'Hcs') {
        @{ ComputerName = $Instance.Ip; Port = 5986; UseSSL = $true
           SessionOption = (New-PSSessionOption -SkipCACheck -SkipCNCheck -SkipRevocationCheck -OpenTimeout 15000) }
    } else { @{ VMName = $Instance.VMName } }
}

function Test-LbGuestSession {
    <# Is a user session signed in inside? $null if PowerShell can't reach the user yet. #>
    param($Instance)
    $target = Get-LbRemoteTarget $Instance
    try {
        Invoke-Command @target -Credential (Get-LbCredentialObject $Instance) -ErrorAction Stop -ScriptBlock {
            [bool](Get-Process explorer -ErrorAction SilentlyContinue | Where-Object { $_.SessionId -ne 0 })
        }
    } catch { $null }
}

function Wait-LbSunshine {
    <# Waits until Sunshine answers and the user is signed in (with no session, Sunshine only sees the sign-in screen). #>
    param($Instance, [int]$TimeoutMinutes = 25)
    $deadline = (Get-Date).AddMinutes($TimeoutMinutes)
    $first = if ((Get-LbBackend $Instance) -eq 'Hcs') { 'about 4 minutes' } else { 'about 10 minutes' }
    Write-LbInfo "Waiting for Sunshine at $($Instance.Ip):$($Instance.Port) (the first start takes $first)..."
    $listening = $false
    while ((Get-Date) -lt $deadline) {
        if (Test-LbTcp $Instance.Ip $Instance.Port 1000) { $listening = $true; break }
        Start-Sleep -Seconds 5
    }
    if (-not $listening) { Write-Warning 'Sunshine didn''t respond in time.'; return $false }
    Write-LbInfo 'Sunshine responds. Waiting for the user''s session to start...'
    while ((Get-Date) -lt $deadline) {
        if (Test-LbGuestSession $Instance) { Write-LbInfo 'Session started: ready for Moonlight.'; return $true }
        Start-Sleep -Seconds 10
    }
    Write-Warning 'Sunshine responds, but the user''s session has not started (check C:\LumenBox\setup-Boot.log inside the VM).'
    $false
}

function Start-LumenBox {
    [CmdletBinding()] param([Parameter(Mandatory)][string]$Name, [switch]$Wait, [int]$TimeoutMinutes = 25)
    Assert-LbAdmin
    $i = Read-LbInstance $Name
    $backend = Get-LbBackend $i
    if ($backend -eq 'Session') { throw "'$Name' is a Windows user session: start it from the LumenBox app or service." }
    if ($backend -eq 'Hcs') {
        $mode = Start-LbLiteVm -Instance $i
        if ($mode) {
            $gpu = if ($mode -eq 'List') { 'only the chosen GPU' } else { 'all the host GPUs' }
            Write-LbInfo "'$Name' started (light VM; shared GPU: $gpu)."
        }
    } else {
        Start-VM -Name $i.VMName
        Write-LbInfo "'$Name' started."
    }
    if ($Wait) { [void](Wait-LbSunshine -Instance $i -TimeoutMinutes $TimeoutMinutes) }
}

function Stop-LumenBox {
    [CmdletBinding()] param([Parameter(Mandatory)][string]$Name, [switch]$TurnOff)
    Assert-LbAdmin
    $i = Read-LbInstance $Name
    $backend = Get-LbBackend $i
    if ($backend -eq 'Session') { Stop-LbSession -Instance $i }
    elseif ($backend -eq 'Hcs') { Stop-LbLiteVm -Instance $i -TurnOff:$TurnOff }
    elseif ($TurnOff) { Stop-VM -Name $i.VMName -TurnOff -Force }
    else { Stop-VM -Name $i.VMName -Force }
    Write-LbInfo "'$Name' is off."
}

function Reset-LumenBox {
    <# Resets an isolated user to factory state (deletes everything of theirs). #>
    [CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'High')]
    param([Parameter(Mandatory)][string]$Name, [switch]$Force)
    Assert-LbAdmin
    $i = Read-LbInstance $Name
    if ((Get-LbBackend $i) -eq 'Session') { throw "'$Name' is a Windows user session: reset is only available for virtual machines." }
    if (-not ($Force -or $PSCmdlet.ShouldProcess($Name, 'Delete all its data and reset it to factory state'))) { return }
    if ((Get-LbBackend $i) -eq 'Hcs') {
        # The lightweight VM gets permission on the new disk when it starts (HcsGrantVmAccess).
        Stop-LbLiteVm -Instance $i -TurnOff
        if ($i.PSObject.Properties.Name -contains 'Template' -and $i.Template) {
            # It came from a template: back to the template as it was.
            $vhd = Get-LbDiskPath $i
            Remove-Item $vhd -Force -ErrorAction SilentlyContinue
            New-VHD -Path $vhd -ParentPath (Get-LbTemplateDisk $i.Template) -Differencing | Out-Null
            Write-LbInstanceIdentity -Instance $i -VhdPath $vhd -CloneId ([guid]::NewGuid().ToString())
        } else {
            [void](New-LbInstanceDisk -Instance $i)
        }
        # Its snapshots stay (they can still be restored), but the disk no longer comes from them.
        if ($i.PSObject.Properties.Name -contains 'DiskParent') { $i.PSObject.Properties.Remove('DiskParent'); Save-LbInstance $i }
    } else {
        $vm = Get-VM -Name $i.VMName
        if ($vm.State -ne 'Off') { Stop-VM -VM $vm -TurnOff -Force }
        # The disk is detached, a new one is created and attached again: that way Hyper-V gives the VM permissions on the new file.
        $old = Get-VMHardDiskDrive -VMName $i.VMName | Select-Object -First 1
        $old | Remove-VMHardDiskDrive
        $vhd = New-LbInstanceDisk -Instance $i
        Add-VMHardDiskDrive -VMName $i.VMName -ControllerType $old.ControllerType -ControllerNumber $old.ControllerNumber -ControllerLocation $old.ControllerLocation -Path $vhd
        Set-VMFirmware -VMName $i.VMName -FirstBootDevice (Get-VMHardDiskDrive -VMName $i.VMName | Select-Object -First 1)
    }
    # With the new disk it no longer has WARP inside or paired devices: its invitations go too.
    $i = Read-LbInstance $Name
    foreach ($p in 'WarpIp', 'WarpDeviceId') { if ($i.PSObject.Properties.Name -contains $p) { $i.PSObject.Properties.Remove($p) } }
    Save-LbInstance $i
    Remove-Item (Join-Path (Get-LbInstanceDir $Name) 'invites.json') -Force -ErrorAction SilentlyContinue
    Write-LbInfo "'$Name' is in factory state. When it starts it is set up again and Moonlight has to be paired again."
}

function Remove-LumenBox {
    [CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'High')]
    param([Parameter(Mandatory)][string]$Name, [switch]$Force)
    Assert-LbAdmin
    $Name = $Name.ToLower()
    $dir = Get-LbInstanceDir $Name
    $i = $null
    try { $i = Read-LbInstance $Name } catch { }
    if (-not ($Force -or $PSCmdlet.ShouldProcess($Name, 'Delete the isolated user and all its data'))) { return }
    if ($i -and (Get-LbBackend $i) -eq 'Hcs') {
        if ($i.VmId) {
            try { Stop-LbLiteVm -Instance $i -TurnOff } catch { Write-Warning "I couldn't shut down its light VM: $(Get-LbErrorText $_)" }
        }
        Remove-LbLiteEndpoint $i.EndpointId
    } elseif ($i -and (Get-LbBackend $i) -eq 'Session') {
        try { Stop-LbSession -Instance $i } catch { Write-Warning "I couldn't stop session '$Name': $(Get-LbErrorText $_)" }
        if ($i.PSObject.Properties.Name -contains 'ManagedWindowsUser' -and $i.ManagedWindowsUser -eq $true -and $i.WindowsUser) {
            # Its profile folder (C:\Users\<user>) too, while its SID can still be resolved.
            try {
                $sid = (New-Object Security.Principal.NTAccount($env:COMPUTERNAME, [string]$i.WindowsUser)).Translate([Security.Principal.SecurityIdentifier]).Value
                for ($t = 0; $t -lt 10; $t++) {
                    $prof = Get-CimInstance Win32_UserProfile -Filter "SID='$sid'" -ErrorAction SilentlyContinue
                    if (-not $prof) { break }
                    if (-not $prof.Loaded -and -not $prof.Special) { $prof | Remove-CimInstance -ErrorAction Stop; break }
                    Start-Sleep -Seconds 1
                }
            } catch { Write-Warning "I couldn't delete the profile folder of '$($i.WindowsUser)': $(Get-LbErrorText $_)" }
            try {
                if (Get-Command Remove-LocalUser -ErrorAction SilentlyContinue) {
                    Remove-LocalUser -Name ([string]$i.WindowsUser) -ErrorAction Stop
                } else {
                    & net.exe user ([string]$i.WindowsUser) /delete 2>&1 | Out-Null
                }
            } catch { Write-Warning "I couldn't delete the managed Windows account '$($i.WindowsUser)': $(Get-LbErrorText $_)" }
        }
    } else {
        $vmName = if ($i -and $i.PSObject.Properties.Name -contains 'VMName' -and $i.VMName) { $i.VMName } else { "LumenBox-$Name" }
        if (Get-Command Get-VM -ErrorAction SilentlyContinue) {
            $vm = Get-VM -Name $vmName -ErrorAction SilentlyContinue
            if ($vm) {
                if ($vm.State -ne 'Off') { Stop-VM -VM $vm -TurnOff -Force }
                Remove-VM -VM $vm -Force
            }
        }
    }
    if ($i) { Remove-LbInstancePorts -Instance $i }
    # On another drive: first its folder there, then the junction (never Remove-Item -Recurse on the junction).
    $target = Get-LbInstanceTarget $Name
    # Right after the VM shuts down, its process can take a moment to release the disk.
    $real = if ($target) { $target } else { $dir }
    $steamSub = Join-Path $real 'steam'
    if (Test-Path -LiteralPath $steamSub) {
        Get-ChildItem -LiteralPath $steamSub -Directory -Force -ErrorAction SilentlyContinue |
            Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint } |
            ForEach-Object { Remove-LbJunction $_.FullName }
    }
    for ($t = 0; (Test-Path -LiteralPath $real) -and $t -lt 15; $t++) {
        try { Remove-Item -LiteralPath $real -Recurse -Force -ErrorAction Stop } catch { if ($t -eq 14) { throw } ; Start-Sleep -Seconds 2 }
    }
    if ($target) {
        Remove-LbJunction $dir
        Remove-LbEmptyDriveDirs $target

    }
    Write-LbInfo "'$Name' deleted."
}

function Move-LumenBox {
    <#
        Moves a user's folder (its disk, snapshots and its layer of the game library) to another drive. It has to be off.
        On another drive the data folder keeps a junction to it, so nothing else changes; moved back to the data folder's
        drive it is a normal folder again. The base image (Zygote), templates and the game library stay where they are.
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$Name, [Parameter(Mandatory)][ValidatePattern('^[A-Za-z]$')][string]$Drive)
    Assert-LbAdmin
    $i = Read-LbInstance $Name
    if ((Get-LbBackend $i) -ne 'Hcs') { throw 'Only light VMs can be moved to another drive.' }
    Assert-LbInstanceOff $i
    $Name = $Name.ToLower(); $Drive = $Drive.ToUpper()
    $dir = Get-LbInstanceDir $Name
    $target = Get-LbInstanceTarget $Name
    $from = if ($target) { $target } else { $dir }
    if ($from.Substring(0, 1).ToUpper() -eq $Drive) { Write-LbInfo "'$Name' is already on ${Drive}:."; return }
    $vol = Assert-LbUserDrive $Drive
    $bytes = Get-LbFolderBytes $from
    if ($bytes + 2GB -gt $vol.SizeRemaining) {
        throw ("The drive {0}: has {1:N1} GB free and '{2}' takes {3:N1} GB." -f $Drive, ($vol.SizeRemaining / 1GB), $Name, ($bytes / 1GB))
    }
    $toOther = $Drive -ne (Get-LbRootDrive)
    $dest = if ($toOther) { Join-Path (New-LbDriveInstancesDir $Drive) $Name } else { "$dir.moving" }
    # A copy left by a move that didn't finish (the user's folder is still $from).
    if (Test-Path -LiteralPath $dest) { Remove-Item -LiteralPath $dest -Recurse -Force }

    Write-LbInfo ("Copying '{0}' ({1:N1} GB) to {2}: (it can take a few minutes)..." -f $Name, ($bytes / 1GB), $Drive)
    # /COPY:DATSO keeps the permissions (the VM's on its disk); /XJ doesn't follow junctions inside.
    & robocopy.exe $from $dest /E /COPY:DATSO /DCOPY:DAT /R:2 /W:2 /XJ /NP /NFL /NDL /NJH /NJS | Out-Null
    $rc = $LASTEXITCODE
    $copied = if (Test-Path -LiteralPath $dest) { Get-LbFolderBytes $dest } else { 0 }
    if ($rc -ge 8 -or $copied -ne $bytes) {
        Remove-Item -LiteralPath $dest -Recurse -Force -ErrorAction SilentlyContinue
        throw "The copy failed (robocopy $rc, $copied of $bytes bytes). Nothing was changed."
    }

    # From here the copy becomes the user's folder.
    $old = if ($target) { $target } else { "$dir.old" }
    if ($target) { Remove-LbJunction $dir } else { Rename-Item -LiteralPath $dir -NewName "$Name.old" }
    try {
        if ($toOther) { New-Item -ItemType Junction -Path $dir -Target $dest | Out-Null }
        else { Rename-Item -LiteralPath $dest -NewName $Name }
    } catch {
        $err = $_
        # As it was before.
        if ($target) { New-Item -ItemType Junction -Path $dir -Target $target | Out-Null } else { Rename-Item -LiteralPath "$dir.old" -NewName $Name }
        Remove-Item -LiteralPath $dest -Recurse -Force -ErrorAction SilentlyContinue
        throw $err
    }
    Write-LbInfo 'Deleting the old copy...'
    try { Remove-Item -LiteralPath $old -Recurse -Force -ErrorAction Stop }
    catch { Write-Warning "I couldn't delete the old copy in ${old}: $(Get-LbErrorText $_). You can delete it by hand." }
    if ($target) { Remove-LbEmptyDriveDirs $target }
    Write-LbInfo "'$Name' is now on ${Drive}:."
}

function Get-LumenBoxCredential {
    <# Accounts of an isolated user (Windows and its Sunshine web UI). #>
    [CmdletBinding()] param([Parameter(Mandatory)][string]$Name)
    $i = Read-LbInstance $Name
    $winUser = if ((Get-LbBackend $i) -eq 'Session') { $i.WindowsUser } else { $i.UserName }
    [pscustomobject]@{
        WindowsUser      = $winUser
        WindowsPassword  = Unprotect-LbSecret $i.UserPassword
        SunshineUser     = $i.SunshineUser
        SunshinePassword = Unprotect-LbSecret $i.SunshinePassword
        SunshineWebUI    = "https://$($i.Ip):$($i.Port + 1)"
    }
}

function Get-LbGuestComputerName {
    param($Instance)
    $computer = ('SBX-' + $Instance.Name).ToUpper()
    if ($computer.Length -gt 15) { $computer = $computer.Substring(0, 15) }
    $computer
}

function Get-LbCredentialObject {
    <# The user's Windows account. Through WinRM (lightweight VMs) it is qualified with the guest computer name. #>
    param($Instance)
    $pw = ConvertTo-SecureString (Unprotect-LbSecret $Instance.UserPassword) -AsPlainText -Force
    $user = if ((Get-LbBackend $Instance) -eq 'Hcs') { "$(Get-LbGuestComputerName $Instance)\$($Instance.UserName)" } else { $Instance.UserName }
    New-Object Management.Automation.PSCredential ($user, $pw)
}

function Invoke-LumenBoxCommand {
    <# Runs a PowerShell block inside the isolated user (classic VM: PowerShell Direct; lightweight VM: WinRM over HTTPS). #>
    [CmdletBinding()] param([Parameter(Mandatory)][string]$Name, [Parameter(Mandatory)][scriptblock]$ScriptBlock, [object[]]$ArgumentList = @())
    Assert-LbAdmin
    $i = Read-LbInstance $Name
    $target = Get-LbRemoteTarget $i
    Invoke-Command @target -Credential (Get-LbCredentialObject $i) -ScriptBlock $ScriptBlock -ArgumentList $ArgumentList
}

# =====================================================================
#  Rescue mode (without Sunshine)
# =====================================================================

function Get-LbRescueKey {
    <# Rescue mode key of a user (64 hex) in instances\<n>\rescue.key; created if missing.
       With it, LumenShot (inside the VM) accepts mouse and keyboard from the app. The service reads it the same way. #>
    param($Instance)
    $f = Join-Path (Get-LbInstanceDir $Instance.Name) 'rescue.key'
    if (Test-Path $f) {
        $k = (Get-Content $f -Raw).Trim()
        if ($k -match '^[0-9a-f]{64}$') { return $k }
    }
    $bytes = New-Object byte[] 32
    $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
    $k = -join ($bytes | ForEach-Object { $_.ToString('x2') })
    [IO.File]::WriteAllText($f, $k, (New-Object Text.ASCIIEncoding))
    $k
}

function Write-LbGuestRescueKey {
    <# Puts the rescue mode key in C:\LumenBox\rescue.key on the user's (mounted) disk. #>
    param($Instance, [string]$WindowsDrive)
    $dir = Join-Path $WindowsDrive 'LumenBox'
    New-Item -ItemType Directory -Force $dir | Out-Null
    [IO.File]::WriteAllText((Join-Path $dir 'rescue.key'), (Get-LbRescueKey $Instance), (New-Object Text.ASCIIEncoding))
}

function Invoke-LumenBoxRescue {
    <#
        Rescue actions through WinRM, for when Sunshine can't be used:
          SyncKey    copies the rescue mode key to the VM (if LumenShot says "no key" or "wrong key")
          Sunshine   restarts the Sunshine service
          Logoff     signs the user out of Windows (automatic sign-in logs back in)
          Reboot     restarts its Windows cleanly
          Processes  the processes using the most CPU and memory
          Kill       closes a process (-ProcessId)
    #>
    [CmdletBinding()] param(
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)][ValidateSet('SyncKey', 'Sunshine', 'Logoff', 'Reboot', 'Processes', 'Kill')][string]$Action,
        [int]$ProcessId
    )
    Assert-LbAdmin
    $i = Read-LbInstance $Name
    if ((Get-LbBackend $i) -ne 'Hcs') { throw 'Rescue mode is only available for light VMs.' }
    if ((Get-LbLiteVmState $i.VmId) -ne 'Running') { throw "'$Name' is off." }
    $target = Get-LbRemoteTarget $i
    $cred = Get-LbCredentialObject $i
    $run = { param($sb, $argList) Invoke-Command @target -Credential $cred -ErrorAction Stop -ScriptBlock $sb -ArgumentList $argList }
    switch ($Action) {
        'SyncKey' {
            & $run {
                param($k)
                $f = 'C:\LumenBox\rescue.key'
                [IO.File]::WriteAllText($f, $k, (New-Object Text.ASCIIEncoding))
                # Only SYSTEM and Administrators.
                & icacls.exe $f /inheritance:r /grant:r '*S-1-5-18:F' '*S-1-5-32-544:F' | Out-Null
            } @(, (Get-LbRescueKey $i))
            Write-LbInfo "Rescue mode key copied to '$Name'."
        }
        'Sunshine' {
            $r = & $run {
                Restart-Service SunshineService -Force -ErrorAction Stop
                Start-Sleep -Seconds 2
                [string](Get-Service SunshineService).Status
            } @()
            Write-LbInfo "Sunshine restarted on '$Name' (status: $r)."
        }
        'Logoff' {
            $r = & $run {
                # Sessions with a desktop (explorer). If explorer is dead, the winlogon ones other than session 0.
                $s = @(Get-CimInstance Win32_Process -Filter "Name='explorer.exe'" | Where-Object SessionId -ne 0 | ForEach-Object SessionId | Select-Object -Unique)
                if (-not $s) { $s = @(Get-CimInstance Win32_Process -Filter "Name='winlogon.exe'" | Where-Object SessionId -ne 0 | ForEach-Object SessionId | Select-Object -Unique) }
                foreach ($id in $s) { & logoff.exe $id 2>$null }
                ($s -join ',')
            } @()
            Write-LbInfo "Signed out on '$Name' (sessions: $(if ($r) { $r } else { 'none' })). Automatic sign-in logs back in within a few seconds."
        }
        'Reboot' {
            & $run { & shutdown.exe /r /t 2 /f /c 'LumenBox: restart from rescue mode' | Out-Null } @()
            Write-LbInfo "'$Name' is restarting (its Windows; the VM stays on)."
        }
        'Processes' {
            & $run {
                $cores = [Environment]::ProcessorCount
                $a = @{}; Get-Process | ForEach-Object { try { $a[$_.Id] = $_.TotalProcessorTime.TotalMilliseconds } catch { } }
                Start-Sleep -Milliseconds 1000
                $owners = @{}
                Get-CimInstance Win32_Process | ForEach-Object { $owners[[int]$_.ProcessId] = [int]$_.SessionId }
                Get-Process | ForEach-Object {
                    $cpu = 0
                    try { if ($a.ContainsKey($_.Id)) { $cpu = ($_.TotalProcessorTime.TotalMilliseconds - $a[$_.Id]) / 10 / $cores } } catch { }
                    [pscustomobject]@{
                        Id = $_.Id; Name = $_.ProcessName; Cpu = [math]::Round($cpu, 1)
                        MemMB = [math]::Round($_.WorkingSet64 / 1MB); Session = $owners[[int]$_.Id]
                    }
                } | Where-Object { $_.Id -ne 0 -and $_.Name -ne 'Idle' } | Sort-Object Cpu, MemMB -Descending | Select-Object -First 25
            } @() | Select-Object Id, Name, Cpu, MemMB, Session
        }
        'Kill' {
            if ($ProcessId -le 4) { throw 'Missing the process (-ProcessId).' }
            $r = & $run {
                param($id)
                $p = Get-Process -Id $id -ErrorAction Stop
                $n = $p.ProcessName
                $p | Stop-Process -Force -ErrorAction Stop
                $n
            } @(, $ProcessId)
            Write-LbInfo "Process $r ($ProcessId) closed on '$Name'."
        }
    }
}

function Enter-LumenBox {
    [CmdletBinding()] param([Parameter(Mandatory)][string]$Name)
    Assert-LbAdmin
    $i = Read-LbInstance $Name
    $target = Get-LbRemoteTarget $i
    Enter-PSSession @target -Credential (Get-LbCredentialObject $i)
}

function Enable-LbInsecureTls {
    # Sunshine uses its own certificate: all are accepted (only for its API, on the internal network or through WARP).
    # Launched from the service, Add-Type without references doesn't find System.dll (ICertificatePolicy): it is given the path.
    # If it still doesn't compile, a PowerShell callback works (Invoke-WebRequest requests are synchronous).
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    if (-not ('LbTrustAllCerts' -as [type])) {
        try {
            Add-Type -ReferencedAssemblies ([Net.ServicePoint].Assembly.Location) -ErrorAction Stop -TypeDefinition @'
using System.Net;
using System.Security.Cryptography.X509Certificates;
public class LbTrustAllCerts : ICertificatePolicy {
    public bool CheckValidationResult(ServicePoint sp, X509Certificate cert, WebRequest req, int problem) { return true; }
}
'@
        } catch { Write-Verbose "LbTrustAllCerts doesn't compile: $($_.Exception.Message)" }
    }
    if ('LbTrustAllCerts' -as [type]) { [Net.ServicePointManager]::CertificatePolicy = New-Object LbTrustAllCerts }
    else { [Net.ServicePointManager]::ServerCertificateValidationCallback = { $true } }
}

function Invoke-LbSunshineApi {
    <# Calls the Sunshine web UI API of an isolated user. If it fails, the error includes Sunshine's reply. #>
    param($Instance, [string]$Path, [string]$Method = 'Get', $Body = $null, [int]$TimeoutSec = 20)
    Enable-LbInsecureTls   # the Sunshine web UI uses a self-signed certificate
    [Net.ServicePointManager]::Expect100Continue = $false
    $pass = Unprotect-LbSecret $Instance.SunshinePassword
    $p = @{
        Uri        = "https://$($Instance.Ip):$($Instance.Port + 1)/api/$Path"
        Method     = $Method
        Headers    = @{ Authorization = 'Basic ' + [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes("$($Instance.SunshineUser):$pass")) }
        TimeoutSec = $TimeoutSec
    }
    if ($null -ne $Body) { $p.Body = ($Body | ConvertTo-Json -Compress); $p.ContentType = 'application/json' }
    try { Invoke-RestMethod @p }
    catch [Net.WebException] {
        $resp = $_.Exception.Response
        $txt = ''
        if ($resp) {
            try {
                $stream = $resp.GetResponseStream()
                if ($stream) {
                    $sr = New-Object IO.StreamReader($stream)
                    try { $txt = $sr.ReadToEnd() } finally { $sr.Dispose() }
                }
            } catch { }
            finally { try { $resp.Close() } catch { } }
        }
        throw "Sunshine ($Method /api/$Path): $($_.Exception.Message) $txt".Trim()
    }
}

function Connect-LumenBox {
    <#
        Pairs a Moonlight with the isolated user's Sunshine using the PIN Moonlight shows.
        Since 2026, Sunshine also asks for the id of the pending request: it is read with GET /api/pin.
        If there are several pending, pick one with -PairingId (the error lists them).
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)][ValidatePattern('^\d{4}$')][string]$Pin,
        [string]$ClientName = 'Moonlight',
        [ValidatePattern('^[0-9a-fA-F]{32}$')][string]$PairingId
    )
    $i = Read-LbInstance $Name
    $body = [ordered]@{ pin = $Pin; name = $ClientName }
    $pending = $null
    try { $pending = Invoke-LbSunshineApi -Instance $i -Path 'pin' } catch { Write-Verbose $_ }   # Sunshine prior to 2026: endpoint does not exist
    if ($PairingId) {
        $body = [ordered]@{ pairing_id = $PairingId.ToLower(); pin = $Pin; name = $ClientName }
    } elseif ($pending -and ($pending.PSObject.Properties.Name -contains 'pairings')) {
        $list = @($pending.pairings)
        if ($list.Count -eq 0) { throw "There is no pending pairing request on '$Name'. In Moonlight, tap the PC so it shows the PIN and try again." }
        if ($list.Count -gt 1) {
            $txt = ($list | ForEach-Object { "$($_.id) (from $($_.address))" }) -join '; '
            throw "There are $($list.Count) pending requests on '$Name': $txt. Choose one with -PairingId."
        }
        $body = [ordered]@{ pairing_id = $list[0].id; pin = $Pin; name = $ClientName }
    }
    # Sunshine answers the PIN when the exchange with Moonlight finishes; on a freshly created user it took more than 20 s.
    $r = Invoke-LbSunshineApi -Instance $i -Path 'pin' -Method Post -Body $body -TimeoutSec 60
    if ($r.status -eq $true -or $r.status -eq 'true') { Write-LbInfo "Moonlight paired with '$Name'." }
    else { Write-Warning "Sunshine didn't accept the PIN: $($r | ConvertTo-Json -Compress)" }
}

function Update-LumenBoxGpuDriver {
    <# Copies the host GPU driver again (do it after updating the host's NVIDIA driver). #>
    [CmdletBinding()] param([Parameter(Mandatory)][string]$Name)
    Assert-LbAdmin
    $i = Read-LbInstance $Name
    if ((Get-LbBackend $i) -eq 'Session') { throw "'$Name' is a Windows user session: it already uses the host GPU driver directly." }
    Assert-LbInstanceOff $i
    $driver = Get-LbGpuDriverFiles -GpuInstancePath (Get-LbPartitionableGpu).Name
    $vhd = Join-Path (Get-LbInstanceDir $Name) 'disk.vhdx'
    $W = Mount-LbWindowsVhd -VhdPath $vhd
    try { Copy-LbGpuDriver -WindowsDrive $W -DriverFiles $driver -RemoveOld }
    finally { Dismount-VHD -Path $vhd }
    $i | Add-Member -NotePropertyName GpuDriverDirs -NotePropertyValue @($driver.StoreDirs | ForEach-Object { Split-Path $_ -Leaf }) -Force
    Save-LbInstance $i
    Write-LbInfo "GPU driver updated on '$Name' ($(@($i.GpuDriverDirs) -join ', '))."
}

function Update-LumenBoxGuest {
    <# Copies the guest scripts (setup.ps1) to the user's disk again, with the user off. They are applied on its next start. #>
    [CmdletBinding()] param([Parameter(Mandatory)][string]$Name)
    Assert-LbAdmin
    $i = Read-LbInstance $Name
    if ((Get-LbBackend $i) -eq 'Session') { throw "'$Name' is a Windows user session: guest scripts only apply to virtual machines." }
    Assert-LbInstanceOff $i
    $vhd = Join-Path (Get-LbInstanceDir $Name) 'disk.vhdx'
    $W = Mount-LbWindowsVhd -VhdPath $vhd
    try { Copy-LbGuestFiles -WindowsDrive $W; Write-LbGuestRescueKey -Instance $i -WindowsDrive $W }
    finally { Dismount-VHD -Path $vhd }
    $i | Add-Member -NotePropertyName GuestVersion -NotePropertyValue (Get-LbGuestRevision) -Force
    Save-LbInstance $i
    Write-LbInfo "Guest scripts updated on '$Name': they apply at its next start."
}

function Set-LbLiteMemorySize {
    <# Changes on the fly the RAM a lightweight VM's Windows sees (as hcsshim does with its VMs). #>
    param([string]$VmId, [int64]$SizeMB)
    $req = ConvertTo-LbJson ([ordered]@{ ResourcePath = 'VirtualMachine/ComputeTopology/Memory/SizeInMB'; RequestType = 'Update'; Settings = $SizeMB })
    [void][LbHcs]::Modify($VmId, $req, 180000)
}

function Optimize-LumenBoxMemory {
    <#
        Returns to the host the RAM the lightweight VMs no longer use.
        The vmmem process of a lightweight VM keeps all the memory its Windows has touched since it started, cache included,
        even after it frees it. This shrinks the VM on the fly to what it uses plus a margin (Windows drops its cache and the host
        takes back the rest) and right away gives it its size back. It takes a few seconds and the VM keeps running.
        Best when nobody is playing on that user: it empties its Windows file cache.
    #>
    [CmdletBinding()] param([string]$Name, [ValidateRange(0.5, 16)][double]$MarginGB = 1)
    Assert-LbAdmin
    Add-LbHcsType
    $list = if ($Name) { @(Read-LbInstance $Name) } else { @(Get-LbAllInstances | Where-Object { (Get-LbBackend $_) -eq 'Hcs' }) }
    foreach ($i in $list) {
        $backend = Get-LbBackend $i
        if ($backend -eq 'Session') { Write-Warning "'$($i.Name)' is a Windows user session: memory optimization only applies to light VMs."; continue }
        if ($backend -ne 'Hcs') { Write-Warning "'$($i.Name)' is a classic VM: its whole RAM is reserved while it is on."; continue }
        $id = [string]$i.VmId
        if ((Get-LbLiteVmState $id) -ne 'Running') { if ($Name) { Write-Warning "'$($i.Name)' is off." }; continue }
        $p = Get-LbLiteProcess $i
        $beforeMB = if ($p) { [math]::Round($p.WorkingSet64 / 1MB) } else { 0 }
        $fullMB = [int64]$i.MemoryGB * 1024
        try {
            $target = Get-LbRemoteTarget $i
            $usedMB = Invoke-Command @target -Credential (Get-LbCredentialObject $i) -ErrorAction Stop -ScriptBlock {
                $os = Get-CimInstance Win32_OperatingSystem
                [int64](($os.TotalVisibleMemorySize - $os.FreePhysicalMemory) / 1KB)
            }
        } catch { Write-Warning "I couldn't ask '$($i.Name)' how much RAM it uses: $(Get-LbErrorText $_)"; continue }
        # What it uses plus the margin, in 256 MB blocks and never below 2 GB.
        $sizeMB = [int64][math]::Max(2048, [math]::Ceiling(([double]$usedMB + $MarginGB * 1024) / 256) * 256)
        if ($sizeMB -lt $fullMB -and $beforeMB -gt $sizeMB + 256) {
            try {
                Set-LbLiteMemorySize -VmId $id -SizeMB $sizeMB
                for ($t = 0; $t -lt 15; $t++) {   # the host usually takes it back in 1-2 s
                    $p = Get-LbLiteProcess $i
                    if (-not $p -or $p.WorkingSet64 / 1MB -le $sizeMB + 256) { break }
                    Start-Sleep -Seconds 1
                }
            } catch {
                Write-Warning "'$($i.Name)': HCS couldn't shrink its memory: $(Get-LbErrorText $_)"
            } finally {
                # It always gets its size back, even if something fails.
                try { Set-LbLiteMemorySize -VmId $id -SizeMB $fullMB }
                catch { Write-Warning "'$($i.Name)' hasn't got its $fullMB MB back ($(Get-LbErrorText $_)). Restart it with Stop-LumenBox and Start-LumenBox." }
            }
        }
        $p = Get-LbLiteProcess $i
        $afterMB = if ($p) { [math]::Round($p.WorkingSet64 / 1MB) } else { 0 }
        [pscustomobject][ordered]@{
            Name       = $i.Name
            Used_GB    = [math]::Round($usedMB / 1024, 1)    # inside its Windows, not counting the cache
            Before_GB  = [math]::Round($beforeMB / 1024, 1)  # host RAM it was taking
            After_GB   = [math]::Round($afterMB / 1024, 1)
        }
    }
}

# =====================================================================
#  Playing from outside: Cloudflare WARP inside the user (WARP-to-WARP)
# =====================================================================
#  Each user opened to friends runs Cloudflare WARP inside its VM, joined to the owner's Zero Trust organization
#  with a service token (no sign-in). Friends install WARP with the same token (the invitation .exe) and reach the
#  user's 100.96.x IP. WARP runs inside the VM, never on the host: if its driver fails, only that VM goes down.
#  The configuration is in <StorageRoot>\warp\warp.json (only SYSTEM and Administrators; the secret, with machine DPAPI).

$script:WarpDownloadUrl = 'https://downloads.cloudflareclient.com/v1/download/windows/ga'

function Get-LbWarpFile { Join-Path (Get-LbPaths).Root 'warp\warp.json' }

function Get-LumenBoxWarp {
    <# WARP configuration (without the secret). $null if it isn't configured. #>
    [CmdletBinding()] param()
    $f = Get-LbWarpFile
    if (-not (Test-Path $f)) { return $null }
    $w = Get-Content $f -Raw -Encoding UTF8 | ConvertFrom-Json
    [pscustomobject]@{ Organization = $w.Organization; ClientId = $w.ClientId; HasSecret = [bool]$w.ClientSecret }
}

function Get-LbWarpSecretConfig {
    $f = Get-LbWarpFile
    if (-not (Test-Path $f)) { throw 'Cloudflare WARP is not set up (Set-LumenBoxWarp): the Zero Trust organization and its service token.' }
    $w = Get-Content $f -Raw -Encoding UTF8 | ConvertFrom-Json
    [pscustomobject]@{ Organization = $w.Organization; ClientId = $w.ClientId; ClientSecret = (Unprotect-LbSecret $w.ClientSecret) }
}

function Set-LumenBoxWarp {
    <#
        Saves the Cloudflare Zero Trust organization and the service token WARP clients enroll with (users and friends).
        -FromFile: a token.json with organization, auth_client_id and auth_client_secret.
    #>
    [CmdletBinding(DefaultParameterSetName = 'Values')]
    param(
        [Parameter(ParameterSetName = 'Values', Mandatory)][ValidatePattern('^[a-z0-9-]{3,63}$')][string]$Organization,
        [Parameter(ParameterSetName = 'Values', Mandatory)][ValidatePattern('^[0-9a-f]{32}\.access$')][string]$ClientId,
        [Parameter(ParameterSetName = 'Values', Mandatory)][string]$ClientSecret,
        [Parameter(ParameterSetName = 'File', Mandatory)][string]$FromFile
    )
    Assert-LbAdmin
    if ($FromFile) {
        $t = Get-Content -LiteralPath $FromFile -Raw -Encoding UTF8 | ConvertFrom-Json
        $Organization = $t.organization; $ClientId = $t.auth_client_id; $ClientSecret = $t.auth_client_secret
        if ($Organization -notmatch '^[a-z0-9-]{3,63}$' -or $ClientId -notmatch '^[0-9a-f]{32}\.access$' -or -not $ClientSecret) { throw "$FromFile doesn't have a valid WARP token." }
    }
    $f = Get-LbWarpFile
    New-Item -ItemType Directory -Force (Split-Path $f) | Out-Null
    $json = ConvertTo-Json -InputObject ([ordered]@{ Organization = $Organization; ClientId = $ClientId; ClientSecret = (Protect-LbSecret $ClientSecret) })
    [IO.File]::WriteAllText($f, $json, (New-Object Text.UTF8Encoding($false)))
    Protect-LbInstanceFile $f
    Write-LbInfo "Cloudflare WARP configured (organization $Organization)."
}

function Test-LbCloudflareSignature {
    param([string]$Path)
    $sig = Get-AuthenticodeSignature -LiteralPath $Path
    $sig.Status -eq 'Valid' -and $sig.SignerCertificate.Subject -match 'O="?Cloudflare, Inc'
}

function Get-LbWarpMsi {
    <# The WARP installer: payload\warp\*.msi; if there is none, it is downloaded from Cloudflare's official site. Always signed by Cloudflare. #>
    $dir = Join-Path (Get-LbPaths).Payload 'warp'
    $msi = Get-ChildItem $dir -Filter 'Cloudflare_WARP*.msi' -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($msi -and (Test-LbCloudflareSignature $msi.FullName)) { return $msi.FullName }
    New-Item -ItemType Directory -Force $dir | Out-Null
    $dest = Join-Path $dir 'Cloudflare_WARP.msi'
    Write-LbInfo 'Downloading Cloudflare WARP from the official Cloudflare website...'
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    $ProgressPreference = 'SilentlyContinue'
    Invoke-WebRequest -Uri $script:WarpDownloadUrl -OutFile $dest -UseBasicParsing
    if (-not (Test-LbCloudflareSignature $dest)) { Remove-Item $dest -Force; throw 'The downloaded WARP installer doesn''t carry Cloudflare''s signature.' }
    $dest
}

function Enable-LumenBoxRemote {
    <#
        Installs Cloudflare WARP inside the user (running) and joins it to the organization, so friends can reach it
        through WARP-to-WARP from outside the home. Saves its WARP IP (100.96.x) in instance.json (WarpIp). Can be repeated.
    #>
    [CmdletBinding()] param([Parameter(Mandatory)][string]$Name)
    Assert-LbAdmin
    $i = Read-LbInstance $Name
    if ((Get-LbBackend $i) -ne 'Hcs') { throw 'Playing from outside is only available for light VMs.' }
    if ((Get-LbLiteVmState $i.VmId) -ne 'Running') { throw "'$Name' is off: start it first." }
    $w = Get-LbWarpSecretConfig
    $msi = Get-LbWarpMsi
    $target = Get-LbRemoteTarget $i
    # Freshly created, the user restarts twice in its first minutes: meanwhile WinRM doesn't answer. It waits.
    $s = $null
    $until = (Get-Date).AddMinutes(5); $warned = $false
    while (-not $s) {
        try { $s = New-PSSession @target -Credential (Get-LbCredentialObject $i) -ErrorAction Stop }
        catch {
            if ((Get-Date) -gt $until -or (Get-LbLiteVmState $i.VmId) -ne 'Running') { throw }
            if (-not $warned) { Write-LbInfo "'$Name' doesn't answer yet (it may be restarting after its installation); waiting..."; $warned = $true }
            Start-Sleep -Seconds 10
        }
    }
    try {
        $installed =Invoke-Command -Session $s { Test-Path (Join-Path $env:ProgramFiles 'Cloudflare\Cloudflare WARP\warp-cli.exe') }
        if (-not $installed) {
            Write-LbInfo "Copying Cloudflare WARP to '$Name' ($([math]::Round((Get-Item $msi).Length / 1MB)) MB)..."
            Invoke-Command -Session $s { New-Item -ItemType Directory -Force 'C:\LumenBox\warp' | Out-Null }
            Copy-Item -LiteralPath $msi -Destination 'C:\LumenBox\warp\Cloudflare_WARP.msi' -ToSession $s -Force
        }
        Write-LbInfo "Installing and connecting WARP inside '$Name' (up to 3 minutes)..."
        $r = Invoke-Command -Session $s -ArgumentList $w.Organization, $w.ClientId, $w.ClientSecret, (-not $installed) -ScriptBlock {
            param($org, $id, $secret, $install)
            $ErrorActionPreference = 'Stop'
            $cli = Join-Path $env:ProgramFiles 'Cloudflare\Cloudflare WARP\warp-cli.exe'
            if ($install) {
                $p = Start-Process msiexec.exe -ArgumentList @('/i', '"C:\LumenBox\warp\Cloudflare_WARP.msi"', '/qn', '/norestart', "ORGANIZATION=$org",
                    '/l*v', '"C:\LumenBox\warp\install.log"') -Wait -PassThru
                if ($p.ExitCode -notin 0, 3010) { throw "The WARP installer finished with code $($p.ExitCode) (C:\LumenBox\warp\install.log)." }
                Remove-Item 'C:\LumenBox\warp\Cloudflare_WARP.msi' -Force -ErrorAction SilentlyContinue
            }
            # Managed configuration: organization and service token (no sign-in), always connected and without the welcome screen.
            # It goes after installing: the installer rewrites mdm.xml with only the organization.
            $xOrg = [Security.SecurityElement]::Escape([string]$org)
            $xId = [Security.SecurityElement]::Escape([string]$id)
            $xSec = [Security.SecurityElement]::Escape([string]$secret)
            $xml = "<dict>`n  <key>organization</key>`n  <string>$xOrg</string>`n  <key>auth_client_id</key>`n  <string>$xId</string>`n" +
                   "  <key>auth_client_secret</key>`n  <string>$xSec</string>`n  <key>auto_connect</key>`n  <integer>1</integer>`n" +
                   "  <key>onboarding</key>`n  <false/>`n</dict>`n"
            $mdm = Join-Path $env:ProgramData 'Cloudflare\mdm.xml'
            New-Item -ItemType Directory -Force (Split-Path $mdm) | Out-Null
            # If it was already registered with other credentials (another organization or another token), that registration is no longer valid:
            # it is deleted so the client registers again with the ones in mdm.xml.
            $old = if (Test-Path $mdm) { [IO.File]::ReadAllText($mdm) } else { '' }
            if (-not $install -and $old -ne $xml) {
                $ErrorActionPreference = 'Continue'
                & $cli --accept-tos registration delete 2>&1 | Out-Null
                $ErrorActionPreference = 'Stop'
            }
            [IO.File]::WriteAllText($mdm, $xml, (New-Object Text.UTF8Encoding($false)))
            & icacls.exe $mdm /inheritance:r /grant:r '*S-1-5-18:F' '*S-1-5-32-544:F' | Out-Null
            Set-Service CloudflareWARP -StartupType Automatic
            Restart-Service CloudflareWARP -Force
            $ErrorActionPreference = 'Continue'   # warp-cli writes to stderr while the service starts
            $st = ''; $ip = $null; $renewed = $false
            for ($t = 0; $t -lt 60; $t++) {
                Start-Sleep -Seconds 3
                $st = (& $cli --accept-tos status 2>&1 | Out-String).Trim()
                if ($st -match 'Connected') {
                    $ip = (Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue |
                           Where-Object { $_.IPAddress -like '100.*' -and $_.InterfaceAlias -match 'WARP|Cloudflare' } | Select-Object -First 1).IPAddress
                    if ($ip) { break }
                }
                if ($st -match 'Registration Missing' -and -not $renewed -and $t -ge 5) {
                    # Registration with the token failed (or the old one no longer exists in the organization) and the client doesn't retry by itself.
                    # "registration new" doesn't work here (with mdm.xml it opens the browser); restarting the service does repeat the enrollment with the token.
                    & $cli --accept-tos registration delete 2>&1 | Out-Null
                    Restart-Service CloudflareWARP -Force
                    $renewed = $true
                }
                if ($t -eq 10 -or $t -eq 30) { & $cli --accept-tos connect 2>&1 | Out-Null }
            }
            # Device id in Cloudflare: the broker uses it to check that the IP is its own.
            $dev = $null
            if ($ip) {
                $reg = (& $cli --accept-tos registration show 2>&1 | Out-String)
                if ($reg -match 'Device ID:\s*([0-9a-fA-F-]{8,64})') { $dev = $Matches[1] }
            }
            # Without the WARP app on screen: the service keeps the connection, and the app would only show its window
            # (and a "missing certificate" warning, because the organization doesn't install its root certificate) in the stream.
            Remove-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run' -Name CloudflareWARP -ErrorAction SilentlyContinue
            Get-Process 'Cloudflare WARP' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
            [pscustomobject]@{ Status = $st; Ip = $ip; DeviceId = $dev }
        }
    } finally { Remove-PSSession $s }
    if (-not $r.Ip) { throw "WARP didn't manage to connect inside '$Name'. Status: $($r.Status -replace '\s+', ' ')" }
    $i = Read-LbInstance $Name
    $i | Add-Member -NotePropertyName WarpIp -NotePropertyValue $r.Ip -Force
    if ($r.DeviceId) { $i | Add-Member -NotePropertyName WarpDeviceId -NotePropertyValue $r.DeviceId -Force }
    Save-LbInstance $i
    Write-LbInfo "WARP connected inside '$Name': its friends reach $($r.Ip):$($i.Port)."
    $r.Ip
}

function Disable-LumenBoxRemote {
    <# Removes Cloudflare WARP from inside the user (running): it is no longer reachable from outside. Also deletes its invitations. #>
    [CmdletBinding()] param([Parameter(Mandatory)][string]$Name)
    Assert-LbAdmin
    $i = Read-LbInstance $Name
    if ((Get-LbBackend $i) -ne 'Hcs') { throw 'Playing from outside is only available for light VMs.' }
    if ((Get-LbLiteVmState $i.VmId) -ne 'Running') { throw "'$Name' is off: start it first." }
    Invoke-LumenBoxCommand -Name $Name -ScriptBlock {
        $p = Get-CimInstance Win32_Product -Filter "Name LIKE 'Cloudflare%'" -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($p) { Start-Process msiexec.exe -ArgumentList @('/x', $p.IdentifyingNumber, '/qn', '/norestart') -Wait | Out-Null }
        Remove-Item (Join-Path $env:ProgramData 'Cloudflare\mdm.xml') -Force -ErrorAction SilentlyContinue
    }
    $i = Read-LbInstance $Name
    foreach ($p in 'WarpIp', 'WarpDeviceId') { if ($i.PSObject.Properties.Name -contains $p) { $i.PSObject.Properties.Remove($p) } }
    Save-LbInstance $i
    Remove-Item (Join-Path (Get-LbInstanceDir $Name) 'invites.json') -Force -ErrorAction SilentlyContinue
    Write-LbInfo "WARP removed from '$Name': it can no longer be reached from outside."
}

function Assert-LbInstanceOff {
    param($Instance)
    $backend = Get-LbBackend $Instance
    $state = if ($backend -eq 'Hcs') { Get-LbLiteVmState $Instance.VmId }
             elseif ($backend -eq 'Session') { (Get-LbSessionState $Instance.WindowsUser).State }
             else { [string](Get-VM -Name $Instance.VMName).State }
    if ($state -ne 'Off') { throw "First shut down '$($Instance.Name)' (Stop-LumenBox)." }
}

# =====================================================================
#  Disks: snapshots, templates, clones and backups
# =====================================================================
# A user's disk is a chain of differencing VHDX: disk.vhdx (what it writes now) -> [snapshots] -> [template] -> Zygote.
# Everything below disk.vhdx is read-only and shared: the VM only writes to disk.vhdx.

function Get-LbDiskPath { param($Instance) Join-Path (Get-LbInstanceDir $Instance.Name) 'disk.vhdx' }

function Grant-LbVmRead {
    <# The VM worker processes read the parents of a VM disk: like the Zygote, they get read access for "Virtual Machines". #>
    param([string]$Path)
    & icacls.exe $Path /grant '*S-1-5-83-0:(R)' | Out-Null
}

function Copy-LbFlatDisk {
    <#
        Copies a disk chain to a new differencing disk of the Zygote with only what differs from it (a few GB instead of the whole
        Windows). The copy doesn't depend on the snapshots or templates of the original.
    #>
    param([string]$From, [string]$To)
    # Convert-VHD -VHDType Differencing -ParentPath only keeps the top layer of the chain, so it can't be used here.
    # Instead: copy each layer above the Zygote, chain the copies again and merge them down into the bottom one.
    $zygote = [IO.Path]::GetFullPath((Get-LbPaths).ZygoteVhd)
    $layers = New-Object Collections.Generic.List[string]
    $p = [IO.Path]::GetFullPath($From)
    while ($p -and $p -ne $zygote) {
        if ($layers.Count -ge 64) { throw "The disk chain of $From is too long." }
        $layers.Add($p)
        $parent = (Get-VHD -Path $p).ParentPath
        if (-not $parent) { throw "The disk $p doesn't come from the Windows base image (Zygote)." }
        $p = [IO.Path]::GetFullPath($parent)
    }
    if ($layers.Count -eq 0) { throw "$From is the Windows base image itself." }
    $work = "$To.layers"
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Force $work | Out-Null
    try {
        # $layers[0] is the top (the user's disk); the last one sits on the Zygote and becomes the copy.
        Copy-Item -LiteralPath $layers[$layers.Count - 1] -Destination $To -Force
        Set-VHD -Path $To -ParentPath $zygote
        $below = $To
        for ($k = $layers.Count - 2; $k -ge 0; $k--) {
            $copy = Join-Path $work "$k.vhdx"
            Copy-Item -LiteralPath $layers[$k] -Destination $copy -Force
            Set-VHD -Path $copy -ParentPath $below
            $below = $copy
        }
        if ($below -ne $To) { Merge-VHD -Path $below -DestinationPath $To }
    } catch {
        Remove-Item -LiteralPath $To -Force -ErrorAction SilentlyContinue
        throw
    } finally {
        Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Get-LbSnapshotFile { param([string]$Name) Join-Path (Get-LbInstanceDir $Name) 'snapshots.json' }

function Read-LbSnapshots {
    param([string]$Name)
    $f = Get-LbSnapshotFile $Name
    if (-not (Test-Path $f)) { return @() }
    # Windows PowerShell's ConvertFrom-Json emits a JSON array as ONE object: assign it first so foreach enumerates it
    # (inside @(...) it stays a single item, and += would nest it).
    $all = Get-Content $f -Raw -Encoding UTF8 | ConvertFrom-Json
    foreach ($s in $all) { $s }
}

function Save-LbSnapshots {
    param([string]$Name, $Snapshots)
    $json = ConvertTo-Json -InputObject @($Snapshots) -Depth 4
    [IO.File]::WriteAllText((Get-LbSnapshotFile $Name), $json, (New-Object Text.UTF8Encoding($false)))
}

function Get-LbSnapshotVhd { param([string]$Name, [string]$Id) Join-Path (Get-LbInstanceDir $Name) "snapshots\$Id.vhdx" }

function Get-LumenBoxSnapshot {
    <# Snapshots of a user, oldest first. Current = the one its disk comes from now; Size_GB = what it takes on the PC. #>
    [CmdletBinding()] param([Parameter(Mandatory)][string]$Name)
    $i = Read-LbInstance $Name
    $current = if ($i.PSObject.Properties.Name -contains 'DiskParent') { [string]$i.DiskParent } else { '' }
    foreach ($s in Read-LbSnapshots $i.Name) {
        $f = Get-LbSnapshotVhd $i.Name $s.Id
        [pscustomobject]@{
            Id = $s.Id; Label = $s.Label; CreatedUtc = $s.CreatedUtc; Parent = $s.Parent
            Current = ($s.Id -eq $current)
            Size_GB = if (Test-Path $f) { [math]::Round((Get-Item $f).Length / 1GB, 1) } else { $null }
        }
    }
}

function New-LumenBoxSnapshot {
    <#
        Saves the current state of a user's disk (with the user off). The disk becomes read-only and the user keeps writing to
        a new disk on top: taking one is instant and takes no space until it changes.
    #>
    [CmdletBinding()] param([Parameter(Mandatory)][string]$Name, [string]$Label)
    Assert-LbAdmin
    $i = Read-LbInstance $Name
    if ((Get-LbBackend $i) -ne 'Hcs') { throw 'Snapshots are only available for light VMs.' }
    Assert-LbInstanceOff $i
    $list = @(Read-LbSnapshots $i.Name)
    if ($list.Count -ge 20) { throw 'It already has 20 snapshots: delete some first.' }
    $id = (Get-Date).ToString('yyyyMMdd-HHmmss')
    if (-not $Label) { $Label = (Get-Date).ToString('g') }
    $Label = $Label.Trim(); if ($Label.Length -gt 60) { $Label = $Label.Substring(0, 60) }
    $dir = Join-Path (Get-LbInstanceDir $i.Name) 'snapshots'
    New-Item -ItemType Directory -Force $dir | Out-Null
    $disk = Get-LbDiskPath $i
    $snap = Get-LbSnapshotVhd $i.Name $id
    Move-Item $disk $snap
    try {
        New-VHD -Path $disk -ParentPath $snap -Differencing | Out-Null
    } catch { Move-Item $snap $disk -Force; throw }
    Grant-LbVmRead $snap
    $parent = if ($i.PSObject.Properties.Name -contains 'DiskParent') { $i.DiskParent } else { $null }
    $list += [pscustomobject]@{ Id = $id; Label = $Label; CreatedUtc = (Get-Date).ToUniversalTime().ToString('o'); Parent = $parent
                               GuestVersion = $i.GuestVersion; GpuDriverDirs = @($i.GpuDriverDirs) }
    Save-LbSnapshots $i.Name $list
    $i | Add-Member -NotePropertyName DiskParent -NotePropertyValue $id -Force
    Save-LbInstance $i
    Write-LbInfo "Snapshot '$Label' of '$($i.Name)' saved."
    $id
}

function Restore-LumenBoxSnapshot {
    <# Goes back to a snapshot (with the user off). What the user changed since then is lost, unless -SaveCurrent saves it first. #>
    [CmdletBinding()] param([Parameter(Mandatory)][string]$Name, [Parameter(Mandatory)][string]$Id, [switch]$SaveCurrent)
    Assert-LbAdmin
    $i = Read-LbInstance $Name
    if ((Get-LbBackend $i) -ne 'Hcs') { throw 'Snapshots are only available for light VMs.' }
    Assert-LbInstanceOff $i
    $s = Read-LbSnapshots $i.Name | Where-Object Id -eq $Id
    if (-not $s) { throw "The snapshot $Id doesn't exist." }
    if ($SaveCurrent) { [void](New-LumenBoxSnapshot -Name $i.Name -Label "Before going back to '$($s.Label)'"); $i = Read-LbInstance $Name }
    $disk = Get-LbDiskPath $i
    for ($t = 0; (Test-Path $disk) -and $t -lt 15; $t++) {
        try { Remove-Item $disk -Force -ErrorAction Stop } catch { if ($t -eq 14) { throw } ; Start-Sleep -Seconds 2 }
    }
    New-VHD -Path $disk -ParentPath (Get-LbSnapshotVhd $i.Name $Id) -Differencing | Out-Null
    $i | Add-Member -NotePropertyName DiskParent -NotePropertyValue $Id -Force
    # The disk now has the guest files and the GPU driver it had then: the app offers "Update" if they are old.
    if ($s.PSObject.Properties.Name -contains 'GuestVersion') { $i | Add-Member -NotePropertyName GuestVersion -NotePropertyValue $s.GuestVersion -Force }
    if ($s.PSObject.Properties.Name -contains 'GpuDriverDirs') { $i | Add-Member -NotePropertyName GpuDriverDirs -NotePropertyValue @($s.GpuDriverDirs) -Force }
    Save-LbInstance $i
    Write-LbInfo "'$($i.Name)' is back to the snapshot '$($s.Label)'."
}

function Remove-LumenBoxSnapshot {
    <#
        Deletes a snapshot (with the user off). Its data isn't lost for whatever comes after it: if exactly one disk sits on top of it,
        that disk is merged into it. A snapshot with two branches on top (after going back to it) can't be deleted until one goes.
    #>
    [CmdletBinding()] param([Parameter(Mandatory)][string]$Name, [Parameter(Mandatory)][string]$Id)
    Assert-LbAdmin
    $i = Read-LbInstance $Name
    if ((Get-LbBackend $i) -ne 'Hcs') { throw 'Snapshots are only available for light VMs.' }
    Assert-LbInstanceOff $i
    $list = @(Read-LbSnapshots $i.Name)
    $s = $list | Where-Object Id -eq $Id
    if (-not $s) { throw "The snapshot $Id doesn't exist." }
    $file = Get-LbSnapshotVhd $i.Name $Id
    $current = if ($i.PSObject.Properties.Name -contains 'DiskParent') { [string]$i.DiskParent } else { '' }
    $children = @($list | Where-Object { [string]$_.Parent -eq $Id })
    $diskOnTop = $current -eq $Id
    $count = $children.Count + [int]$diskOnTop
    if ($count -gt 1) { throw "Other snapshots and the current disk come from '$($s.Label)': delete those snapshots first." }
    if ($count -eq 0) {
        Remove-Item $file -Force
    } else {
        # Its only child is merged into it, and the result takes the child's place (same file name).
        $childFile = if ($diskOnTop) { Get-LbDiskPath $i } else { Get-LbSnapshotVhd $i.Name $children[0].Id }
        Write-LbInfo "Merging the snapshot with what comes after it (it can take a few minutes)..."
        Merge-VHD -Path $childFile -DestinationPath $file
        Move-Item $file $childFile -Force
        if (-not $diskOnTop) {
            Grant-LbVmRead $childFile
            # What sits on the child now has to point to the merged file (it is another disk for Hyper-V).
            foreach ($g in @($list | Where-Object { [string]$_.Parent -eq $children[0].Id })) {
                Set-VHD -Path (Get-LbSnapshotVhd $i.Name $g.Id) -ParentPath $childFile -IgnoreIdMismatch
            }
            if ($current -eq $children[0].Id) { Set-VHD -Path (Get-LbDiskPath $i) -ParentPath $childFile -IgnoreIdMismatch }
            $children[0].Parent = $s.Parent
        } else {
            $i | Add-Member -NotePropertyName DiskParent -NotePropertyValue $s.Parent -Force
            Save-LbInstance $i
        }
    }
    Save-LbSnapshots $i.Name @($list | Where-Object Id -ne $Id)
    Write-LbInfo "Snapshot '$($s.Label)' of '$($i.Name)' deleted."
}

# --- Templates ---

function Get-LbTemplatesDir { Join-Path (Get-LbPaths).Root 'templates' }
function Get-LbTemplateDisk { param([string]$Template) Join-Path (Get-LbTemplatesDir) "$($Template.ToLower())\disk.vhdx" }

function Get-LumenBoxTemplate {
    <# Templates: users' disks saved to create new users from them (Users = who comes from each one). #>
    [CmdletBinding()] param([string]$Template)
    $root = Get-LbTemplatesDir
    if (-not (Test-Path $root)) { return }
    $users = @(Get-LbAllInstances)
    foreach ($d in Get-ChildItem $root -Directory) {
        if ($Template -and $d.Name -ne $Template.ToLower()) { continue }
        $f = Join-Path $d.FullName 'template.json'
        if (-not (Test-Path $f)) { continue }
        $t = Get-Content $f -Raw -Encoding UTF8 | ConvertFrom-Json
        $disk = Join-Path $d.FullName 'disk.vhdx'
        $t | Add-Member -NotePropertyName Size_GB -NotePropertyValue $(if (Test-Path $disk) { [math]::Round((Get-Item $disk).Length / 1GB, 1) } else { $null }) -Force
        $t | Add-Member -NotePropertyName Users -NotePropertyValue @($users | Where-Object { $_.PSObject.Properties.Name -contains 'Template' -and $_.Template -eq $t.Name } | ForEach-Object Name) -Force
        $t
    }
}

function New-LumenBoxTemplate {
    <#
        Saves a copy of a user's disk (with the user off) as a template: new users made from it already have everything it had
        installed (Steam, games, settings), with their own network, computer name and Sunshine.
    #>
    [CmdletBinding()] param(
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)][ValidatePattern('^[A-Za-z][A-Za-z0-9-]{1,20}$')][string]$Template,
        [string]$Label
    )
    Assert-LbAdmin
    $i = Read-LbInstance $Name
    if ((Get-LbBackend $i) -ne 'Hcs') { throw 'Templates are only available for light VMs.' }
    Assert-LbInstanceOff $i
    $Template = $Template.ToLower()
    $dir = Join-Path (Get-LbTemplatesDir) $Template
    if (Test-Path (Join-Path $dir 'template.json')) { throw "The template '$Template' already exists." }
    New-Item -ItemType Directory -Force $dir | Out-Null
    $disk = Join-Path $dir 'disk.vhdx'
    try {
        Write-LbInfo "Copying the disk of '$($i.Name)' to the template '$Template' (only what differs from the Zygote; it can take a few minutes)..."
        Remove-Item $disk -Force -ErrorAction SilentlyContinue
        Copy-LbFlatDisk -From (Get-LbDiskPath $i) -To $disk
        Grant-LbVmRead $disk
        $t = [ordered]@{
            Name          = $Template
            Label         = $(if ($Label) { $Label.Trim() } else { $Template })
            Source        = $i.Name
            CreatedUtc    = (Get-Date).ToUniversalTime().ToString('o')
            UserName      = $i.UserName
            UserPassword  = $i.UserPassword
            MemoryGB      = $i.MemoryGB
            Cpu           = $i.Cpu
            DiskGB        = $(if ($i.PSObject.Properties.Name -contains 'DiskGB') { $i.DiskGB } else { $null })
            GuestVersion  = $i.GuestVersion
            GpuDriverDirs = @($i.GpuDriverDirs)
        }
        $f = Join-Path $dir 'template.json'
        [IO.File]::WriteAllText($f, ($t | ConvertTo-Json -Depth 4), (New-Object Text.UTF8Encoding($false)))
        Protect-LbInstanceFile $f   # it carries the account's password (machine DPAPI)
    } catch {
        Remove-Item $dir -Recurse -Force -ErrorAction SilentlyContinue
        throw
    }
    Write-LbInfo "Template '$Template' saved from '$($i.Name)'."
}

function Remove-LumenBoxTemplate {
    [CmdletBinding()] param([Parameter(Mandatory)][string]$Template)
    Assert-LbAdmin
    $t = Get-LumenBoxTemplate -Template $Template
    if (-not $t) { throw "The template '$Template' doesn't exist." }
    if (@($t.Users).Count) { throw "These users come from the template and need it: $(@($t.Users) -join ', '). Delete them first." }
    Remove-Item (Join-Path (Get-LbTemplatesDir) $t.Name) -Recurse -Force
    Write-LbInfo "Template '$($t.Name)' deleted."
}

# --- Backups ---

function Protect-LbBackupSecret {
    <# Encrypts with a password (AES-256, key from PBKDF2-SHA256), so the backup works on another PC. Format "a:<salt>:<iv>:<data>". #>
    param([string]$Text, [Security.SecureString]$Password)
    $bstr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($Password)
    try { $plain = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr) }
    finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr) }
    $salt = New-Object byte[] 16
    $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($salt) } finally { $rng.Dispose() }
    $kdf = New-Object Security.Cryptography.Rfc2898DeriveBytes($plain, $salt, 200000, [Security.Cryptography.HashAlgorithmName]::SHA256)
    $aes = [Security.Cryptography.Aes]::Create()
    $enc = $null
    try {
        $aes.Key = $kdf.GetBytes(32); $aes.GenerateIV()
        $data = [Text.Encoding]::UTF8.GetBytes("LB1:$Text")   # LB1: lets a wrong password always be detected
        $enc = $aes.CreateEncryptor()
        $cipher = $enc.TransformFinalBlock($data, 0, $data.Length)
        'a:' + [Convert]::ToBase64String($salt) + ':' + [Convert]::ToBase64String($aes.IV) + ':' + [Convert]::ToBase64String($cipher)
    } finally {
        if ($enc) { $enc.Dispose() }
        $aes.Dispose()
        $kdf.Dispose()
    }
}

function Unprotect-LbBackupSecret {
    param([string]$Text, [Security.SecureString]$Password)
    if ($Text -notlike 'a:*') { return Unprotect-LbSecret $Text }
    if (-not $Password) { throw 'This backup has a password: give it to restore it.' }
    $parts = $Text.Split(':')
    if ($parts.Length -ne 4) { throw 'The backup secret is damaged.' }
    $bstr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($Password)
    try { $plain = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr) }
    finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr) }
    $kdf = New-Object Security.Cryptography.Rfc2898DeriveBytes($plain, [Convert]::FromBase64String($parts[1]), 200000, [Security.Cryptography.HashAlgorithmName]::SHA256)
    $aes = [Security.Cryptography.Aes]::Create()
    $dec = $null
    $out = $null
    try {
        $aes.Key = $kdf.GetBytes(32); $aes.IV = [Convert]::FromBase64String($parts[2])
        $enc = [Convert]::FromBase64String($parts[3])
        $dec = $aes.CreateDecryptor()
        try { $out = [Text.Encoding]::UTF8.GetString($dec.TransformFinalBlock($enc, 0, $enc.Length)) } catch { }
    } finally {
        if ($dec) { $dec.Dispose() }
        $aes.Dispose()
        $kdf.Dispose()
    }
    if (-not $out -or -not $out.StartsWith('LB1:')) { throw 'The backup password is not correct.' }
    $out.Substring(4)
}

function Backup-LumenBox {
    <#
        Copies a user (with the user off) to a folder: <Path>\LumenBox-<user>-<date>. Restore it with New-LumenBox -BackupPath.
          Normal: only what differs from the Zygote (small); it can only be restored on this PC (or one with the same Zygote).
          -Portable: the whole Windows (~20 GB more), protected with -Password; it can be restored on another PC.
    #>
    [CmdletBinding()] param(
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)][string]$Path,
        [switch]$Portable,
        [Security.SecureString]$Password
    )
    Assert-LbAdmin
    $i = Read-LbInstance $Name
    if ((Get-LbBackend $i) -ne 'Hcs') { throw 'Backups are only available for light VMs.' }
    Assert-LbInstanceOff $i
    if ($Portable -and -not $Password) { throw 'A portable backup needs a password (it carries the user''s Windows password).' }
    if (-not (Test-Path -LiteralPath $Path)) { New-Item -ItemType Directory -Force $Path | Out-Null }
    $dest = Join-Path $Path ("LumenBox-$($i.Name)-" + (Get-Date).ToString('yyyyMMdd-HHmm'))
    if (Test-Path $dest) { throw "The folder $dest already exists." }
    New-Item -ItemType Directory $dest | Out-Null
    try {
        $disk = Join-Path $dest 'disk.vhdx'
        if ($Portable) {
            Write-LbInfo "Copying the whole Windows of '$($i.Name)' (it can take 10-20 minutes)..."
            Convert-VHD -Path (Get-LbDiskPath $i) -DestinationPath $disk -VHDType Dynamic
        } else {
            Write-LbInfo "Copying the disk of '$($i.Name)' (only what differs from the Zygote)..."
            Copy-LbFlatDisk -From (Get-LbDiskPath $i) -To $disk
        }
        $secret = if ($Portable) { Protect-LbBackupSecret -Text (Unprotect-LbSecret $i.UserPassword) -Password $Password } else { $i.UserPassword }
        $b = [ordered]@{
            Format        = 1
            Name          = $i.Name
            CreatedUtc    = (Get-Date).ToUniversalTime().ToString('o')
            Portable      = [bool]$Portable
            ZygoteId      = $(if ($Portable) { $null } else { [string](Get-VHD (Get-LbPaths).ZygoteVhd).DiskIdentifier })
            UserName      = $i.UserName
            UserPassword  = $secret
            MemoryGB      = $i.MemoryGB
            Cpu           = $i.Cpu
            DiskGB        = $(if ($i.PSObject.Properties.Name -contains 'DiskGB') { $i.DiskGB } else { $null })
            GuestVersion  = $i.GuestVersion
            GpuDriverDirs = @($i.GpuDriverDirs)
            Machine       = $env:COMPUTERNAME
        }
        [IO.File]::WriteAllText((Join-Path $dest 'backup.json'), ($b | ConvertTo-Json -Depth 4), (New-Object Text.UTF8Encoding($false)))
    } catch {
        Remove-Item $dest -Recurse -Force -ErrorAction SilentlyContinue
        throw
    }
    $gb = [math]::Round(((Get-ChildItem $dest -File | Measure-Object Length -Sum).Sum) / 1GB, 1)
    Write-LbInfo "Backup of '$($i.Name)' saved in $dest ($gb GB)."
    $dest
}

function Read-LbBackup {
    <# Reads a backup folder. Its password comes back in machine format (Protect-LbSecret), like a user's. #>
    param([Parameter(Mandatory)][string]$Path, [Security.SecureString]$Password)
    $f = Join-Path $Path 'backup.json'
    if (-not (Test-Path -LiteralPath $f)) { throw "There is no LumenBox backup in $Path (backup.json is missing)." }
    if (-not (Test-Path -LiteralPath (Join-Path $Path 'disk.vhdx'))) { throw "The backup in $Path has no disk.vhdx." }
    $b = Get-Content -LiteralPath $f -Raw -Encoding UTF8 | ConvertFrom-Json
    if (-not $b.Portable) {
        $zid = [string](Get-VHD (Get-LbPaths).ZygoteVhd).DiskIdentifier
        if ($b.ZygoteId -and $b.ZygoteId -ne $zid) { throw 'This backup was made on another PC (or with another base image): only portable backups can be restored here.' }
    }
    $b.UserPassword = Protect-LbSecret (Unprotect-LbBackupSecret -Text $b.UserPassword -Password $Password)
    $b | Add-Member -NotePropertyName Path -NotePropertyValue (Resolve-Path -LiteralPath $Path).Path -Force
    $b
}

function Copy-LbBackupDisk {
    param($Backup, [string]$To)
    $from = Join-Path $Backup.Path 'disk.vhdx'
    Copy-Item -LiteralPath $from -Destination $To
    # A normal backup sits on the Zygote: its parent is pointed to this PC's (it can be in another place).
    if (-not $Backup.Portable) { Set-VHD -Path $To -ParentPath (Get-LbPaths).ZygoteVhd }
}

# --- Shared game library ---
# One disk (library.vhdx, NTFS "LumenBox Games") that every user with the library sees as G:. Each user writes to its own
# differencing disk on top (game updates, saves), so they don't get in each other's way. To install or update games for
# everyone: Enter-LumenBoxLibraryEdit with one user (the others with the library off), install, shut it down and
# Exit-LumenBoxLibraryEdit. The users then get the new library (their own changes on it are reset).

function Get-LbLibraryPaths {
    $d = Join-Path (Get-LbPaths).Root 'library'
    [pscustomobject]@{ Dir = $d; Vhd = Join-Path $d 'library.vhdx'; Info = Join-Path $d 'library.json' }
}

function Read-LbLibrary {
    $p = Get-LbLibraryPaths
    if (-not (Test-Path $p.Info) -or -not (Test-Path $p.Vhd)) { return $null }
    Get-Content $p.Info -Raw -Encoding UTF8 | ConvertFrom-Json
}

function Save-LbLibrary {
    param($Library)
    [IO.File]::WriteAllText((Get-LbLibraryPaths).Info, ($Library | ConvertTo-Json -Depth 3), (New-Object Text.UTF8Encoding($false)))
}

function Test-LbUsesLibrary { param($Instance) $Instance.PSObject.Properties.Name -contains 'Library' -and $Instance.Library -eq $true }

function Get-LumenBoxLibrary {
    <# The shared library: size, what it takes, who uses it and who is editing it ($null if there isn't one). #>
    [CmdletBinding()] param()
    $lib = Read-LbLibrary
    if (-not $lib) { return $null }
    $p = Get-LbLibraryPaths
    [pscustomobject]@{
        SizeGB    = $lib.SizeGB
        File_GB   = [math]::Round((Get-Item $p.Vhd).Length / 1GB, 1)
        Version   = $lib.Version
        EditingBy = $lib.EditingBy
        Users     = @(Get-LbAllInstances | Where-Object { Test-LbUsesLibrary $_ } | ForEach-Object Name)
    }
}

function New-LumenBoxLibrary {
    [CmdletBinding()] param([ValidateRange(64, 8192)][int]$SizeGB = 1024)
    Assert-LbAdmin
    $p = Get-LbLibraryPaths
    if (Read-LbLibrary) { throw 'The library already exists.' }
    New-Item -ItemType Directory -Force $p.Dir | Out-Null
    Remove-Item $p.Vhd -Force -ErrorAction SilentlyContinue
    New-VHD -Path $p.Vhd -SizeBytes ([int64]$SizeGB * 1GB) -Dynamic | Out-Null
    try {
        $disk = Mount-VHD -Path $p.Vhd -Passthru | Get-Disk
        Initialize-Disk -Number $disk.Number -PartitionStyle GPT
        $part = New-Partition -DiskNumber $disk.Number -UseMaximumSize
        Format-Volume -Partition $part -FileSystem NTFS -NewFileSystemLabel 'LumenBox Games' -AllocationUnitSize 65536 -Confirm:$false | Out-Null
    } finally { Dismount-VHD -Path $p.Vhd -ErrorAction SilentlyContinue }
    Grant-LbVmRead $p.Vhd
    Save-LbLibrary ([ordered]@{ SizeGB = $SizeGB; Version = 1; EditingBy = $null; CreatedUtc = (Get-Date).ToUniversalTime().ToString('o') })
    Write-LbInfo "Game library created ($SizeGB GB, it only takes what it holds)."
}

function Remove-LumenBoxLibrary {
    [CmdletBinding()] param()
    Assert-LbAdmin
    $p = Get-LbLibraryPaths
    $users = @(Get-LbAllInstances | Where-Object { (Get-LbBackend $_) -eq 'Hcs' -and (Test-LbUsesLibrary $_) })
    $on = @($users | Where-Object { (Get-LbLiteVmState $_.VmId) -ne 'Off' } | ForEach-Object Name)
    if ($on) { throw "Shut down first the users that have the library: $($on -join ', ')." }
    foreach ($u in $users) {
        Remove-Item (Join-Path (Get-LbInstanceDir $u.Name) 'library.*') -Force -ErrorAction SilentlyContinue
        $u.Library = $false; Save-LbInstance $u
    }
    Remove-Item $p.Dir -Recurse -Force -ErrorAction SilentlyContinue
    Write-LbInfo 'Game library deleted.'
}

function Set-LumenBoxLibrary {
    <# Gives (or takes away) the library to a user. It applies at its next start. #>
    [CmdletBinding()] param([Parameter(Mandatory)][string]$Name, [Parameter(Mandatory)][bool]$Enabled)
    Assert-LbAdmin
    $i = Read-LbInstance $Name
    if ((Get-LbBackend $i) -ne 'Hcs') { throw 'The library is only available for light VMs.' }
    if ($Enabled -and -not (Read-LbLibrary)) { throw 'There is no game library yet.' }
    $lib = Read-LbLibrary
    if (-not $Enabled -and $lib -and $lib.EditingBy -eq $i.Name) { throw "'$($i.Name)' is editing the library: finish the edit first." }
    $i | Add-Member -NotePropertyName Library -NotePropertyValue $Enabled -Force
    Save-LbInstance $i
    if (-not $Enabled -and (Get-LbLiteVmState $i.VmId) -eq 'Off') { Remove-Item (Join-Path (Get-LbInstanceDir $i.Name) 'library.*') -Force -ErrorAction SilentlyContinue }
    Write-LbInfo $(if ($Enabled) { "'$($i.Name)' will have the game library (G:) from its next start." } else { "'$($i.Name)' will no longer have the game library." })
}

function Enter-LumenBoxLibraryEdit {
    <# The user (off) gets the library itself, writable, at its next start: what it installs there goes to everyone. #>
    [CmdletBinding()] param([Parameter(Mandatory)][string]$Name)
    Assert-LbAdmin
    $i = Read-LbInstance $Name
    if ((Get-LbBackend $i) -ne 'Hcs') { throw 'The library is only available for light VMs.' }
    $lib = Read-LbLibrary
    if (-not $lib) { throw 'There is no game library yet.' }
    if ($lib.EditingBy) { throw "'$($lib.EditingBy)' is already editing the library." }
    Assert-LbInstanceOff $i
    $on = @(Get-LbAllInstances | Where-Object { $_.Name -ne $i.Name -and (Get-LbBackend $_) -eq 'Hcs' -and (Test-LbUsesLibrary $_) -and (Get-LbLiteVmState $_.VmId) -ne 'Off' } | ForEach-Object Name)
    if ($on) { throw "Shut down first the other users that have the library: $($on -join ', ')." }
    if (-not (Test-LbUsesLibrary $i)) { $i | Add-Member -NotePropertyName Library -NotePropertyValue $true -Force; Save-LbInstance $i }
    $lib.EditingBy = $i.Name
    Save-LbLibrary $lib
    Write-LbInfo "'$($i.Name)' edits the library: start it, install or update the games on G: and shut it down. The other users start without the library meanwhile."
}

function Exit-LumenBoxLibraryEdit {
    <# Ends the edit (the editing user off): the other users get the new library at their next start. #>
    [CmdletBinding()] param()
    Assert-LbAdmin
    $lib = Read-LbLibrary
    if (-not $lib -or -not $lib.EditingBy) { throw 'Nobody is editing the library.' }
    try { $ed = Read-LbInstance $lib.EditingBy } catch { $ed = $null }
    if ($ed -and (Get-LbLiteVmState $ed.VmId) -ne 'Off') { throw "Shut down '$($ed.Name)' first, so everything it wrote reaches the library." }
    $lib.EditingBy = $null
    $lib.Version = [int]$lib.Version + 1
    Save-LbLibrary $lib
    Write-LbInfo 'Library edit finished: the users get the new games at their next start.'
}

function Get-LbLibraryAttachment {
    <# Disk the user's VM gets as its second disk (the library), or $null. Its own differencing disk is (re)made when the library changed. #>
    param($Instance)
    if (-not (Test-LbUsesLibrary $Instance)) { return $null }
    $lib = Read-LbLibrary
    if (-not $lib) { Write-Warning 'This user has the game library, but it no longer exists.'; return $null }
    $p = Get-LbLibraryPaths
    if ($lib.EditingBy -eq $Instance.Name) { return $p.Vhd }
    $dir = Get-LbInstanceDir $Instance.Name
    $child = Join-Path $dir 'library.vhdx'; $ver = Join-Path $dir 'library.version'
    if ($lib.EditingBy) {
        Write-Warning "'$($lib.EditingBy)' is editing the game library: '$($Instance.Name)' starts without it."
        return $null
    }
    $have = if (Test-Path $ver) { (Get-Content $ver -Raw).Trim() } else { '' }
    if (-not (Test-Path $child) -or $have -ne [string]$lib.Version) {
        Remove-Item $child -Force -ErrorAction SilentlyContinue
        New-VHD -Path $child -ParentPath $p.Vhd -Differencing | Out-Null
        Set-Content $ver ([string]$lib.Version) -Encoding ASCII
    }
    $child
}

# --- Limits ---

function Set-LumenBoxLimits {
    <#
        CPU limits of a user: CpuLimit = % of each of its CPUs it can use (10-100) and CpuPriority (Low, Normal, High) against the
        others when the PC is busy. They apply at its next start (and also right away if the HCS of this Windows allows it).
        The shared GPU (GPU-PV) has no limit: Windows shares it among the users like among programs.
    #>
    [CmdletBinding()] param(
        [Parameter(Mandatory)][string]$Name,
        [ValidateRange(10, 100)][int]$CpuLimit = 100,
        [ValidateSet('Low', 'Normal', 'High')][string]$CpuPriority = 'Normal'
    )
    Assert-LbAdmin
    $i = Read-LbInstance $Name
    if ((Get-LbBackend $i) -ne 'Hcs') { throw 'Limits are only available for light VMs.' }
    $i | Add-Member -NotePropertyName CpuLimit -NotePropertyValue $CpuLimit -Force
    $i | Add-Member -NotePropertyName CpuPriority -NotePropertyValue $CpuPriority -Force
    Save-LbInstance $i
    $now = $false
    if ((Get-LbLiteVmState $i.VmId) -eq 'Running') { $now = Update-LbLiteCpuLimits $i }
    Write-LbInfo "Limits of '$($i.Name)': $CpuLimit % of CPU, priority $CpuPriority$(if (-not $now -and (Get-LbLiteVmState $i.VmId) -eq 'Running') { ' (from its next start)' })."
    $now
}

function Get-LbCpuWeight { param($Instance) switch ([string]$Instance.CpuPriority) { 'Low' { 30 } 'High' { 400 } default { 100 } } }
function Get-LbCpuLimit { param($Instance) if ($Instance.PSObject.Properties.Name -contains 'CpuLimit' -and $Instance.CpuLimit) { [int]$Instance.CpuLimit } else { 100 } }

function Update-LbLiteCpuLimits {
    <# Applies CpuLimit and CpuPriority to a running VM. $false if HCS doesn't allow changing them on the fly. #>
    param($Instance)
    Add-LbHcsType
    $req = ConvertTo-LbJson ([ordered]@{
        ResourcePath = 'VirtualMachine/ComputeTopology/Processor/CpuLimits'; RequestType = 'Update'
        Settings     = [ordered]@{ Limit = [uint64](Get-LbCpuLimit $Instance) * 1000; Weight = [uint64](Get-LbCpuWeight $Instance) }
    })
    try { [void][LbHcs]::Modify([string]$Instance.VmId, $req, 30000); $true }
    catch { Write-Verbose "CPU limits on the fly: $(Get-LbErrorText $_)"; $false }
}

Export-ModuleMember -Function @(
    'Get-LumenBoxConfig', 'Test-LumenBoxHost', 'Initialize-LumenBoxHost', 'Uninstall-LumenBoxHost', 'New-LumenBoxZygote',
    'New-LumenBox', 'Get-LumenBox', 'Start-LumenBox', 'Stop-LumenBox', 'Reset-LumenBox', 'Remove-LumenBox', 'Move-LumenBox',
    'Get-LumenBoxCredential', 'Invoke-LumenBoxCommand', 'Enter-LumenBox', 'Connect-LumenBox',
    'Update-LumenBoxGpuDriver', 'Update-LumenBoxGuest', 'Optimize-LumenBoxMemory', 'Install-LumenBoxAudio', 'Resize-LumenBoxDisk', 'Set-LumenBoxPort', 'Set-LumenBoxResources',
    'Invoke-LumenBoxRescue', 'Get-LumenBoxWarp', 'Set-LumenBoxWarp', 'Enable-LumenBoxRemote', 'Disable-LumenBoxRemote',
    'Get-LumenBoxSnapshot', 'New-LumenBoxSnapshot', 'Restore-LumenBoxSnapshot', 'Remove-LumenBoxSnapshot',
    'Get-LumenBoxTemplate', 'New-LumenBoxTemplate', 'Remove-LumenBoxTemplate', 'Backup-LumenBox',
    'Get-LumenBoxLibrary', 'New-LumenBoxLibrary', 'Remove-LumenBoxLibrary', 'Set-LumenBoxLibrary', 'Enter-LumenBoxLibraryEdit', 'Exit-LumenBoxLibraryEdit',
    'Set-LumenBoxLimits'
)
