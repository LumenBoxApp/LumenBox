<#
    LumenBox - preparation of the isolated user. Runs INSIDE the VM.

    -Stage Machine : launched by SetupComplete.cmd as SYSTEM when Windows setup finishes.
    -Stage Logon   : launched by the first sign-in. If SetupComplete didn't run, it does the machine
                     preparation here; it also applies the user settings.
    -Stage Boot    : scheduled task on every start (SYSTEM). Ensures WinRM over HTTPS for the host. If Windows stays on the sign-in
                     screen with nobody signed in, it redoes automatic sign-in and restarts (2 times at most).
                     Needed because the Windows 11 OOBE, when it finishes (above all after installing its
                     updates and restarting), clears automatic sign-in ("Clearing Auto-logon values").
                     It also installs the virtual audio if it is missing.
    -Stage Audio   : only installs the virtual audio (to give it to a running user from the host).
    -Stage Display : on every sign-in, in the user's session: sets the display to 1920x1080 at 60 Hz.

    Input data: C:\LumenBox\instance.json (written by the host when it creates or resets the user).
#>
param([ValidateSet('Machine', 'Logon', 'Boot', 'Audio', 'Display')][string]$Stage = 'Machine')

$ErrorActionPreference = 'Continue'

# Version of the cleanup and gaming optimization: if it changes, it is applied again (machine and each user).
$OptimizeVersion = 1

function Set-LbReg([string]$Path, [string]$Name, $Value, [string]$Type = 'DWord') {
    try {
        if (-not (Test-Path $Path)) { New-Item -Path $Path -Force -ErrorAction Stop | Out-Null }
        New-ItemProperty -Path $Path -Name $Name -Value $Value -PropertyType $Type -Force -ErrorAction Stop | Out-Null
    } catch { }
}

function Set-LbUserGamingTweaks([string]$Root) {
    <#
        User settings for game streaming. $Root: 'HKCU:' (the current user) or 'Registry::HKEY_USERS\<hive>' (the default profile,
        which new users are created from). HKCU Policies keys can only be written by an elevated administrator: from the user's
        normal session they simply fail (the machine policies cover them).
    #>
    # Game Bar recording (Game DVR) off: it uses GPU while you play. Game Mode on.
    Set-LbReg "$Root\System\GameConfigStore" 'GameDVR_Enabled' 0
    Set-LbReg "$Root\Software\Microsoft\Windows\CurrentVersion\GameDVR" 'AppCaptureEnabled' 0
    Set-LbReg "$Root\Software\Microsoft\GameBar" 'AutoGameModeEnabled' 1
    Set-LbReg "$Root\Software\Microsoft\GameBar" 'AllowAutoGameMode' 1
    Set-LbReg "$Root\Software\Microsoft\GameBar" 'ShowStartupPanel' 0
    # The controller's Xbox button doesn't open Game Bar (it is used in games and in Steam).
    Set-LbReg "$Root\Software\Microsoft\GameBar" 'UseNexusForGameBarEnabled' 0
    # Mouse without acceleration ("enhance pointer precision" off): movement arrives 1:1 from Moonlight.
    Set-LbReg "$Root\Control Panel\Mouse" 'MouseSpeed' '0' 'String'
    Set-LbReg "$Root\Control Panel\Mouse" 'MouseThreshold1' '0' 'String'
    Set-LbReg "$Root\Control Panel\Mouse" 'MouseThreshold2' '0' 'String'
    # No suggested apps, silent installs or ads in Start, the lock screen and Settings.
    $cdm = "$Root\Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager"
    foreach ($n in 'ContentDeliveryAllowed', 'OemPreInstalledAppsEnabled', 'PreInstalledAppsEnabled', 'PreInstalledAppsEverEnabled',
        'SilentInstalledAppsEnabled', 'SystemPaneSuggestionsEnabled', 'SoftLandingEnabled', 'SubscribedContentEnabled', 'RotatingLockScreenOverlayEnabled',
        'SubscribedContent-310093Enabled', 'SubscribedContent-338388Enabled', 'SubscribedContent-338389Enabled', 'SubscribedContent-338393Enabled',
        'SubscribedContent-353694Enabled', 'SubscribedContent-353696Enabled', 'SubscribedContent-353698Enabled') { Set-LbReg $cdm $n 0 }
    $adv = "$Root\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced"
    Set-LbReg $adv 'Start_IrisRecommendations' 0     # no recommendations in Start
    Set-LbReg $adv 'Start_AccountNotifications' 0
    Set-LbReg $adv 'ShowTaskViewButton' 0
    Set-LbReg $adv 'TaskbarMn' 0
    Set-LbReg $adv 'HideFileExt' 0                    # show file extensions
    Set-LbReg $adv 'LaunchTo' 1                       # File Explorer opens "This PC"
    Set-LbReg "$Root\Software\Microsoft\Windows\CurrentVersion\Search" 'SearchboxTaskbarMode' 1
    Set-LbReg "$Root\Software\Microsoft\Windows\CurrentVersion\Search" 'BingSearchEnabled' 0
    Set-LbReg "$Root\Software\Policies\Microsoft\Windows\Explorer" 'DisableSearchBoxSuggestions' 1
    Set-LbReg "$Root\Software\Policies\Microsoft\Windows\WindowsCopilot" 'TurnOffWindowsCopilot' 1
    # Store apps don't keep running in the background.
    Set-LbReg "$Root\Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications" 'GlobalUserDisabled' 1
    Set-LbReg "$Root\Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo" 'Enabled' 0
    Set-LbReg "$Root\Software\Microsoft\Windows\CurrentVersion\Privacy" 'TailoredExperiencesWithDiagnosticDataEnabled' 0
    Set-LbReg "$Root\Software\Microsoft\Windows\CurrentVersion\UserProfileEngagement" 'ScoobeSystemSettingEnabled' 0
    Set-LbReg "$Root\Software\Microsoft\Windows\CurrentVersion\Notifications\Settings\Windows.SystemToast.Suggested" 'Enabled' 0
    # OneDrive isn't installed and doesn't start with the session.
    foreach ($n in 'OneDrive', 'OneDriveSetup') {
        Remove-ItemProperty "$Root\Software\Microsoft\Windows\CurrentVersion\Run" -Name $n -ErrorAction SilentlyContinue
        Remove-ItemProperty "$Root\Software\Microsoft\Windows\CurrentVersion\RunOnce" -Name $n -ErrorAction SilentlyContinue
    }
    Set-LbReg "$Root\Software\LumenBox" 'OptimizeVersion' $OptimizeVersion
}

function Remove-LbUserOneDrive {
    # In the user's session: OneDrive is installed per user (in AppData), so it is uninstalled from here.
    $exe = Join-Path $env:LOCALAPPDATA 'Microsoft\OneDrive\OneDrive.exe'
    if (-not (Test-Path $exe)) { return 'OneDrive is not installed.' }
    Get-Process OneDrive -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    $setup = @("$env:SystemRoot\System32\OneDriveSetup.exe", "$env:SystemRoot\SysWOW64\OneDriveSetup.exe") + @(Get-ChildItem (Join-Path $env:LOCALAPPDATA 'Microsoft\OneDrive') -Filter OneDriveSetup.exe -Recurse -ErrorAction SilentlyContinue | ForEach-Object FullName) |
        Where-Object { Test-Path $_ } | Select-Object -First 1
    if (-not $setup) { return 'Can''t find OneDriveSetup.exe to uninstall OneDrive.' }
    Start-Process $setup -ArgumentList '/uninstall' -Wait -WindowStyle Hidden
    "OneDrive uninstalled ($((Test-Path $exe) -eq $false))."
}

function Set-LbDefaultAudioEndpoints {
    # Ensure VB-CABLE (non-16Ch speaker) is the default playback device and Steam Streaming Microphone is the default recording device.
    # Otherwise installing SteamStreamingMicrophone makes Windows switch the default speaker to Steam Streaming Microphone, looping VM audio into the mic.
    $cs = @'
using System;
using System.Runtime.InteropServices;

public static class LbAudioPolicy {
    [ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")]
    class PolicyConfigClient {}

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    class MMDeviceEnumerator {}

    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator {
        int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IntPtr ppDevices);
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
        int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice ppDevice);
    }

    [Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice {
        int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        int OpenPropertyStore(int stgmAccess, out IntPtr ppProperties);
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
        int GetState(out int pdwState);
    }

    [Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioEndpointVolume {
        int RegisterControlChangeNotify(IntPtr pNotify);
        int UnregisterControlChangeNotify(IntPtr pNotify);
        int GetChannelCount(out uint pnChannelCount);
        int SetMasterVolumeLevel(float fLevelDB, ref Guid pguidEventContext);
        int SetMasterVolumeLevelScalar(float fLevel, ref Guid pguidEventContext);
        int GetMasterVolumeLevel(out float pfLevelDB);
        int GetMasterVolumeLevelScalar(out float pfLevel);
        int SetChannelVolumeLevel(uint nChannel, float fLevelDB, ref Guid pguidEventContext);
        int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, ref Guid pguidEventContext);
        int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);
        int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid pguidEventContext);
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
    }

    [Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPolicyConfig {
        int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string a, out IntPtr b);
        int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string a, int bDefault, out IntPtr c);
        int ResetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string a);
        int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string a, IntPtr endpointFormat, IntPtr mixFormat);
        int GetProcessingPeriod(string a, int b, out long c, out long d);
        int SetProcessingPeriod(string a, ref long b);
        int GetShareMode(string a, out IntPtr b);
        int SetShareMode(string a, IntPtr b);
        int GetPropertyValue(string a, IntPtr b, out IntPtr c);
        int SetPropertyValue(string a, IntPtr b, IntPtr c);
        int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string wszDeviceId, int eRole);
        int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string wszDeviceId, int bVisible);
    }

    public static bool SetDefaultIfNeeded(string deviceId, int dataFlow) {
        var enumObj = (IMMDeviceEnumerator)new MMDeviceEnumerator();
        bool needSet = false;
        try {
            for (int role = 0; role <= 2; role++) {
                IMMDevice defDev = null;
                try {
                    if (enumObj.GetDefaultAudioEndpoint(dataFlow, role, out defDev) == 0 && defDev != null) {
                        string curId;
                        if (defDev.GetId(out curId) == 0 && string.Equals(curId, deviceId, StringComparison.OrdinalIgnoreCase))
                            continue;
                    }
                    needSet = true;
                    break;
                } finally {
                    if (defDev != null) Marshal.ReleaseComObject(defDev);
                }
            }
        } finally {
            Marshal.ReleaseComObject(enumObj);
        }
        if (!needSet) return false;
        var pc = (IPolicyConfig)new PolicyConfigClient();
        try {
            pc.SetDefaultEndpoint(deviceId, 0); // eConsole
            pc.SetDefaultEndpoint(deviceId, 1); // eMultimedia
            pc.SetDefaultEndpoint(deviceId, 2); // eCommunications
        } finally {
            Marshal.ReleaseComObject(pc);
        }
        return true;
    }

    public static void EnsureAudioLevel(string deviceId, bool unmute, float minScalar) {
        var enumObj = (IMMDeviceEnumerator)new MMDeviceEnumerator();
        IMMDevice dev = null;
        try {
            if (enumObj.GetDevice(deviceId, out dev) != 0 || dev == null) return;
            object volObj;
            Guid iidVol = typeof(IAudioEndpointVolume).GUID;
            if (dev.Activate(ref iidVol, 23, IntPtr.Zero, out volObj) != 0 || volObj == null) return;
            try {
                var vol = (IAudioEndpointVolume)volObj;
                Guid ctx = Guid.Empty;
                if (unmute) {
                    bool muted;
                    if (vol.GetMute(out muted) == 0 && muted)
                        vol.SetMute(false, ref ctx);
                }
                if (minScalar > 0.0f) {
                    float level;
                    if (vol.GetMasterVolumeLevelScalar(out level) == 0 && level < minScalar - 0.01f)
                        vol.SetMasterVolumeLevelScalar(minScalar, ref ctx);
                }
            } finally {
                Marshal.ReleaseComObject(volObj);
            }
        } finally {
            if (dev != null) Marshal.ReleaseComObject(dev);
            Marshal.ReleaseComObject(enumObj);
        }
    }

    // The Steam Streaming Microphone driver copies the frames Sunshine renders (stereo, 48 kHz) straight to its capture
    // side. If the capture side uses another rate (it defaults to 44.1 kHz) or is mono (also a default), the voice plays
    // slower and sounds deep: mono halves the speed. Sets the capture side to stereo 48 kHz.
    // Returns the old format as channels * 1000000 + rate when it changed it, 0 when nothing changed, -1 on failure.
    public static int EnsureStereo48k(string deviceId) {
        var pc = (IPolicyConfig)new PolicyConfigClient();
        IntPtr cur = IntPtr.Zero, fmt = IntPtr.Zero;
        try {
            if (pc.GetDeviceFormat(deviceId, 0, out cur) != 0 || cur == IntPtr.Zero) return -1;
            int channels = Marshal.ReadInt16(cur, 2);
            int rate = Marshal.ReadInt32(cur, 4);
            if (rate == 48000 && channels == 2) return 0;
            int cbSize = Marshal.ReadInt16(cur, 16);
            int size = 18 + cbSize;
            var bytes = new byte[size];
            Marshal.Copy(cur, bytes, 0, size);
            fmt = Marshal.AllocCoTaskMem(size);
            Marshal.Copy(bytes, 0, fmt, size);
            int blockAlign = 2 * Marshal.ReadInt16(cur, 14) / 8;
            Marshal.WriteInt16(fmt, 2, 2);
            Marshal.WriteInt32(fmt, 4, 48000);
            Marshal.WriteInt32(fmt, 8, 48000 * blockAlign);
            Marshal.WriteInt16(fmt, 12, (short)blockAlign);
            if (cbSize >= 22) Marshal.WriteInt32(fmt, 20, 0x3); // SPEAKER_FRONT_LEFT | SPEAKER_FRONT_RIGHT
            return pc.SetDeviceFormat(deviceId, fmt, fmt) == 0 ? channels * 1000000 + rate : -1;
        } finally {
            if (fmt != IntPtr.Zero) Marshal.FreeCoTaskMem(fmt);
            if (cur != IntPtr.Zero) Marshal.FreeCoTaskMem(cur);
            Marshal.ReleaseComObject(pc);
        }
    }

    // Capture endpoints can have a boost range (Steam Streaming Microphone goes up to +30 dB, and 100% means +30 dB),
    // which clips any normal voice. Keep the mic at unity gain: unmute it and reset it to 0 dB when it is boosted or almost silent.
    public static bool EnsureUnityGain(string deviceId) {
        var enumObj = (IMMDeviceEnumerator)new MMDeviceEnumerator();
        IMMDevice dev = null;
        try {
            if (enumObj.GetDevice(deviceId, out dev) != 0 || dev == null) return false;
            object volObj;
            Guid iidVol = typeof(IAudioEndpointVolume).GUID;
            if (dev.Activate(ref iidVol, 23, IntPtr.Zero, out volObj) != 0 || volObj == null) return false;
            try {
                var vol = (IAudioEndpointVolume)volObj;
                Guid ctx = Guid.Empty;
                bool muted;
                if (vol.GetMute(out muted) == 0 && muted)
                    vol.SetMute(false, ref ctx);
                float db;
                if (vol.GetMasterVolumeLevel(out db) == 0 && (db > 0.5f || db < -40.0f)) {
                    vol.SetMasterVolumeLevel(0.0f, ref ctx);
                    return true;
                }
                return false;
            } finally {
                Marshal.ReleaseComObject(volObj);
            }
        } finally {
            if (dev != null) Marshal.ReleaseComObject(dev);
            Marshal.ReleaseComObject(enumObj);
        }
    }
}
'@
    $writeMsg = {
        param([string]$Msg)
        if (Get-Command Log -ErrorAction SilentlyContinue) { Log $Msg }
    }
    try {
        if (-not ('LbAudioPolicy' -as [type])) { Add-Type -TypeDefinition $cs -ErrorAction Stop }
        $renderId = $null
        $steamRenderIds = @()
        $renderKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render'
        foreach ($sub in Get-ChildItem $renderKey -ErrorAction SilentlyContinue) {
            if ((Get-ItemProperty $sub.PSPath -ErrorAction SilentlyContinue).DeviceState -ne 1) { continue }
            $p = Get-ItemProperty (Join-Path $sub.PSPath 'Properties') -ErrorAction SilentlyContinue
            $desc = [string]$p.'{a45c254e-df1c-4efd-8020-67d146a850e0},2'
            $adapter = [string]$p.'{b3f8fa53-0004-438e-9003-51a46e139bfc},6'
            $epId = "{0.0.0.00000000}.$($sub.PSChildName)"
            if (-not $renderId -and $adapter -match 'VB-Audio Virtual Cable' -and $desc -notmatch '16 Ch') {
                $renderId = $epId
            } elseif ($adapter -match 'Steam Streaming Microphone') {
                $steamRenderIds += $epId
            }
        }
        if ($renderId) {
            if ([LbAudioPolicy]::SetDefaultIfNeeded($renderId, 0)) {
                & $writeMsg "Default speaker set to VB-Audio Virtual Cable ($renderId)."
            }
            [LbAudioPolicy]::EnsureAudioLevel($renderId, $true, 0.0)
        }
        foreach ($srId in $steamRenderIds) {
            [LbAudioPolicy]::EnsureAudioLevel($srId, $true, 1.0)
        }

        $captureId = $null
        $captureKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Capture'
        foreach ($sub in Get-ChildItem $captureKey -ErrorAction SilentlyContinue) {
            if ((Get-ItemProperty $sub.PSPath -ErrorAction SilentlyContinue).DeviceState -ne 1) { continue }
            $p = Get-ItemProperty (Join-Path $sub.PSPath 'Properties') -ErrorAction SilentlyContinue
            $adapter = [string]$p.'{b3f8fa53-0004-438e-9003-51a46e139bfc},6'
            if ($adapter -match 'Steam Streaming Microphone') {
                $captureId = "{0.0.1.00000000}.$($sub.PSChildName)"
                break
            }
        }
        if ($captureId) {
            if ([LbAudioPolicy]::SetDefaultIfNeeded($captureId, 1)) {
                & $writeMsg "Default microphone set to Steam Streaming Microphone ($captureId)."
            }
            if ([LbAudioPolicy]::EnsureUnityGain($captureId)) {
                & $writeMsg "Steam Streaming Microphone level reset to 0 dB (it was boosted or almost silent)."
            }
            $oldFormat = [LbAudioPolicy]::EnsureStereo48k($captureId)
            if ($oldFormat -gt 0) { & $writeMsg ("Steam Streaming Microphone format changed from {0} ch {1} Hz to 2 ch 48000 Hz." -f [math]::Floor($oldFormat / 1000000), ($oldFormat % 1000000)) }
            elseif ($oldFormat -lt 0) { & $writeMsg "Couldn't set the Steam Streaming Microphone format to 2 ch 48000 Hz." }
        }
    } catch {
        & $writeMsg "Set-LbDefaultAudioEndpoints warning: $($_.Exception.Message)"
    }
}

if ($Stage -eq 'Display') {
    Set-LbDefaultAudioEndpoints
    # Once per user (and again if the version changes): gaming settings and OneDrive removed.
    $ulog = Join-Path $env:LOCALAPPDATA 'LumenBox-Optimize.log'
    $have = (Get-ItemProperty 'HKCU:\Software\LumenBox' -Name OptimizeVersion -ErrorAction SilentlyContinue).OptimizeVersion
    if ($have -ne $OptimizeVersion) {
        try {
            Set-LbUserGamingTweaks 'HKCU:'
            Add-Content $ulog ('[{0:yyyy-MM-dd HH:mm:ss}] User settings v{1} applied. {2}' -f (Get-Date), $OptimizeVersion, (Remove-LbUserOneDrive))
        } catch { Add-Content $ulog ('[{0:yyyy-MM-dd HH:mm:ss}] ERROR: {1}' -f (Get-Date), $_.Exception.Message) }
    }
    # Thumbnail for the PC app. Normally the system LumenShot already provides it ("LumenBox Preview" task); if it isn't there,
    # LumenShot.exe in this session (old mode, it only sees the desktop). It waits for the firewall rule (set by the Boot stage),
    # so Windows doesn't ask anything on screen when the port is opened.
    $shot = Join-Path $PSScriptRoot 'LumenShot.exe'
    if ((Test-Path $shot) -and -not (Get-Process LumenShot -ErrorAction SilentlyContinue)) {
        if (Get-NetFirewallRule -DisplayName 'LumenBox Preview' -ErrorAction SilentlyContinue) { Start-Process $shot }
        else {
            # The rule isn't there yet: a separate PowerShell waits (up to 2 min) and launches it; this script goes on without waiting.
            $cmd = "for(`$i=0;`$i -lt 60;`$i++){ if(Get-NetFirewallRule -DisplayName 'LumenBox Preview' -EA 0){ Start-Process '$shot'; break }; Start-Sleep 2 }"
            Start-Process powershell.exe -WindowStyle Hidden -ArgumentList '-NoProfile', '-NonInteractive', '-Command', $cmd
        }
    }
    # Runs in the user's session on every sign-in (HKLM\...\Run). Sets the display to 1920x1080 at 60 Hz,
    # the mode with nobody connected: on connect, Sunshine sets the client's and on disconnect it goes back to this one.
    Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class LbDisplay {
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DEVMODE {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public short dmSpecVersion; public short dmDriverVersion; public short dmSize; public short dmDriverExtra; public int dmFields;
        public int dmPositionX; public int dmPositionY; public int dmDisplayOrientation; public int dmDisplayFixedOutput;
        public short dmColor; public short dmDuplex; public short dmYResolution; public short dmTTOption; public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public short dmLogPixels; public int dmBitsPerPel; public int dmPelsWidth; public int dmPelsHeight; public int dmDisplayFlags; public int dmDisplayFrequency;
        public int dmICMMethod; public int dmICMIntent; public int dmMediaType; public int dmDitherType; public int dmReserved1; public int dmReserved2; public int dmPanningWidth; public int dmPanningHeight;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DISPLAY_DEVICE { public int cb; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString; public int StateFlags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey; }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool EnumDisplayDevicesW(string dev, int i, ref DISPLAY_DEVICE dd, int flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool EnumDisplaySettingsW(string dev, int mode, ref DEVMODE dm);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int ChangeDisplaySettingsExW(string dev, ref DEVMODE dm, IntPtr hwnd, uint flags, IntPtr lparam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int ChangeDisplaySettingsExW(string dev, IntPtr dm, IntPtr hwnd, uint flags, IntPtr lparam);
    const int DM_POSITION = 0x20, DM_PELSWIDTH = 0x80000, DM_PELSHEIGHT = 0x100000, DM_DISPLAYFREQUENCY = 0x400000;
    const uint CDS_UPDATEREGISTRY = 0x1, CDS_SET_PRIMARY = 0x10, CDS_NORESET = 0x10000000;

    static DEVMODE NewMode() { DEVMODE dm = new DEVMODE(); dm.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE)); return dm; }

    // Display state, one per line: "name | description | state | mode".
    public static string Describe() {
        string s = "";
        for (int i = 0; i < 16; i++) {
            DISPLAY_DEVICE d = new DISPLAY_DEVICE(); d.cb = Marshal.SizeOf(typeof(DISPLAY_DEVICE));
            if (!EnumDisplayDevicesW(null, i, ref d, 0)) break;
            DEVMODE m = NewMode();
            bool on = (d.StateFlags & 1) != 0;
            s += d.DeviceName + " | " + d.DeviceString + " | " + (on ? ((d.StateFlags & 4) != 0 ? "primary" : "active") : "off") +
                 (on && EnumDisplaySettingsW(d.DeviceName, -1, ref m) ? " | " + m.dmPelsWidth + "x" + m.dmPelsHeight + "@" + m.dmDisplayFrequency : "") + "\n";
        }
        return s;
    }

    // Makes the display named like 'match' (the virtual one) the only and primary display, with the requested mode.
    // The others (the Windows basic adapter, which can't be disabled) are turned off. Returns a text with the result.
    public static string OnlyDisplay(string match, int width, int height, int hz) {
        string target = null, log = "";
        for (int i = 0; i < 16; i++) {
            DISPLAY_DEVICE d = new DISPLAY_DEVICE(); d.cb = Marshal.SizeOf(typeof(DISPLAY_DEVICE));
            if (!EnumDisplayDevicesW(null, i, ref d, 0)) break;
            if (d.DeviceString.IndexOf(match, StringComparison.OrdinalIgnoreCase) >= 0) { target = d.DeviceName; continue; }
            if ((d.StateFlags & 1) != 0) {
                DEVMODE off = NewMode();
                off.dmFields = DM_POSITION | DM_PELSWIDTH | DM_PELSHEIGHT;   // 0x0 at 0,0 = remove it from the desktop
                log += "off " + d.DeviceName + " (" + d.DeviceString + "): " + ChangeDisplaySettingsExW(d.DeviceName, ref off, IntPtr.Zero, CDS_UPDATEREGISTRY | CDS_NORESET, IntPtr.Zero) + "; ";
            }
        }
        if (target == null) return log + "display not found: '" + match + "'";
        DEVMODE dm = NewMode();
        dm.dmPelsWidth = width; dm.dmPelsHeight = height; dm.dmDisplayFrequency = hz; dm.dmPositionX = 0; dm.dmPositionY = 0;
        dm.dmFields = DM_POSITION | DM_PELSWIDTH | DM_PELSHEIGHT | DM_DISPLAYFREQUENCY;
        log += "set " + target + " to " + width + "x" + height + "@" + hz + ": " +
               ChangeDisplaySettingsExW(target, ref dm, IntPtr.Zero, CDS_UPDATEREGISTRY | CDS_SET_PRIMARY | CDS_NORESET, IntPtr.Zero) + "; ";
        log += "apply: " + ChangeDisplaySettingsExW(null, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero) + " (0 = OK)";
        return log;
    }
}
'@
    $log = Join-Path $env:LOCALAPPDATA 'LumenBox-Display.log'
    function Write-DisplayLog([string]$Text) { Add-Content $log ('[{0:yyyy-MM-dd HH:mm:ss}] {1}' -f (Get-Date), $Text) }
    # After sign-in, the virtual display can take a few seconds to show up.
    for ($t = 0; $t -lt 30 -and ([LbDisplay]::Describe() -notmatch 'Virtual Display'); $t++) { Start-Sleep -Seconds 2 }
    $before = [LbDisplay]::Describe()
    $vdd = ($before -split "`n") | Where-Object { $_ -match 'Virtual Display' }
    $others = ($before -split "`n") | Where-Object { $_ -and $_ -notmatch 'Virtual Display' -and $_ -match '\| (primary|active)' }
    if ($vdd -match '\| primary \| 1920x1080@60$' -and -not $others) { Write-DisplayLog 'Display: it was already the only one at 1920x1080@60.'; exit 0 }
    Write-DisplayLog ("Before:`n" + $before.TrimEnd())
    Write-DisplayLog ([LbDisplay]::OnlyDisplay('Virtual Display', 1920, 1080, 60))
    Start-Sleep -Seconds 2
    Write-DisplayLog ("After:`n" + [LbDisplay]::Describe().TrimEnd())
    exit 0
}

$Root = 'C:\LumenBox'
$ConfigFile = Join-Path $Root 'instance.json'
$DoneFile = Join-Path $Root 'machine.done'
$SecretFile = Join-Path $Root 'autologon.bin'
$RestartFile = Join-Path $Root 'autologon.restarts'
Start-Transcript -Path (Join-Path $Root "setup-$Stage.log") -Append | Out-Null

function Log([string]$Message) { Write-Output ('[{0:HH:mm:ss}] {1}' -f (Get-Date), $Message) }

$cfg = Get-Content $ConfigFile -Raw -Encoding UTF8 | ConvertFrom-Json

Add-Type @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
public static class LbDevice {
    [StructLayout(LayoutKind.Sequential)]
    public struct SP_DEVINFO_DATA { public uint cbSize; public Guid ClassGuid; public uint DevInst; public IntPtr Reserved; }
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern IntPtr SetupDiCreateDeviceInfoList(ref Guid classGuid, IntPtr hwndParent);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool SetupDiCreateDeviceInfoW(IntPtr set, string deviceName, ref Guid classGuid, string description, IntPtr hwndParent, uint flags, ref SP_DEVINFO_DATA data);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool SetupDiSetDeviceRegistryPropertyW(IntPtr set, ref SP_DEVINFO_DATA data, uint property, byte[] buffer, uint size);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiCallClassInstaller(uint installFunction, IntPtr set, ref SP_DEVINFO_DATA data);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

    // Same as "devcon install": creates a ROOT\<class>\000N node with the given hardware ID.
    public static void CreateRootDevice(string hardwareId, string className, Guid classGuid) {
        IntPtr set = SetupDiCreateDeviceInfoList(ref classGuid, IntPtr.Zero);
        if (set == new IntPtr(-1)) throw new Win32Exception(Marshal.GetLastWin32Error());
        try {
            SP_DEVINFO_DATA data = new SP_DEVINFO_DATA();
            data.cbSize = (uint)Marshal.SizeOf(typeof(SP_DEVINFO_DATA));
            if (!SetupDiCreateDeviceInfoW(set, className, ref classGuid, null, IntPtr.Zero, 1, ref data))      // DICD_GENERATE_ID
                throw new Win32Exception(Marshal.GetLastWin32Error());
            byte[] hw = System.Text.Encoding.Unicode.GetBytes(hardwareId + "\0\0");
            if (!SetupDiSetDeviceRegistryPropertyW(set, ref data, 1, hw, (uint)hw.Length))                     // SPDRP_HARDWAREID
                throw new Win32Exception(Marshal.GetLastWin32Error());
            if (!SetupDiCallClassInstaller(0x19, set, ref data))                                                // DIF_REGISTERDEVICE
                throw new Win32Exception(Marshal.GetLastWin32Error());
        } finally { SetupDiDestroyDeviceInfoList(set); }
    }
}
'@

function Get-LbVirtualDisplay {
    Get-PnpDevice -ErrorAction SilentlyContinue | Where-Object { $_.HardwareID -contains 'Root\MttVDD' }
}

function Set-LbNetwork {
    $mac = ($cfg.Mac -replace '[-:]', '').ToUpper()
    $adapter = $null
    for ($t = 0; $t -lt 30 -and -not $adapter; $t++) {
        $adapter = Get-NetAdapter -ErrorAction SilentlyContinue | Where-Object { ($_.MacAddress -replace '-', '') -eq $mac } | Select-Object -First 1
        if (-not $adapter) { Start-Sleep -Seconds 2 }
    }
    if (-not $adapter) { Log "Can't find the network adapter with MAC $mac."; return }
    Log "Network: $($adapter.Name) -> $($cfg.Ip)/$($cfg.PrefixLength), gateway $($cfg.Gateway), DNS $(@($cfg.Dns) -join ', ')"
    Set-NetIPInterface -InterfaceIndex $adapter.ifIndex -Dhcp Disabled -ErrorAction SilentlyContinue
    Get-NetIPAddress -InterfaceIndex $adapter.ifIndex -AddressFamily IPv4 -ErrorAction SilentlyContinue | Remove-NetIPAddress -Confirm:$false -ErrorAction SilentlyContinue
    Get-NetRoute -InterfaceIndex $adapter.ifIndex -DestinationPrefix '0.0.0.0/0' -ErrorAction SilentlyContinue | Remove-NetRoute -Confirm:$false -ErrorAction SilentlyContinue
    New-NetIPAddress -InterfaceIndex $adapter.ifIndex -IPAddress $cfg.Ip -PrefixLength ([int]$cfg.PrefixLength) -DefaultGateway $cfg.Gateway | Out-Null
    Set-DnsClientServerAddress -InterfaceIndex $adapter.ifIndex -ServerAddresses @($cfg.Dns)
    if (-not (Get-NetFirewallRule -DisplayName 'LumenBox ping' -ErrorAction SilentlyContinue)) {
        New-NetFirewallRule -DisplayName 'LumenBox ping' -Direction Inbound -Protocol ICMPv4 -IcmpType 8 -Action Allow -Profile Any | Out-Null
    }
}

function Enable-LbRemoting {
    # Management from the host: WinRM over HTTPS (5986). Needed for lightweight VMs, which PowerShell Direct can't reach.
    # Only accepted from the gateway, which is the host, and the port isn't forwarded outside the host.
    # WinRM comes as "Automatic (delayed start)": it starts ~2 min after the rest, and the host waited all that time
    # to know whether the session was signed in. It is set to normal automatic.
    try {
        $k = 'HKLM:\SYSTEM\CurrentControlSet\Services\WinRM'
        if ((Get-ItemProperty $k -Name DelayedAutostart -ErrorAction SilentlyContinue).DelayedAutostart -ne 0 -or (Get-ItemProperty $k).Start -ne 2) {
            Set-ItemProperty $k -Name Start -Value 2 -Type DWord
            Set-ItemProperty $k -Name DelayedAutostart -Value 0 -Type DWord
            Start-Service WinRM -ErrorAction SilentlyContinue
            Log 'WinRM: automatic start without delay.'
        }
    } catch { Log "WinRM (startup): $($_.Exception.Message)" }
    try {
        # Checked in the registry: at boot, the WinRM service may not be ready to be asked yet.
        $https = [bool](Get-ChildItem 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\WSMAN\Listener' -ErrorAction SilentlyContinue |
            Where-Object { $_.PSChildName -match '\+HTTPS$' })
        if ($https -and (Get-NetFirewallRule -DisplayName 'LumenBox WinRM' -ErrorAction SilentlyContinue)) { return }
        Log 'Turning on WinRM over HTTPS, for the host only...'
        Enable-PSRemoting -SkipNetworkProfileCheck -Force -ErrorAction Stop | Out-Null
        Set-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System' -Name LocalAccountTokenFilterPolicy -Value 1 -Type DWord
        $subject = "CN=LumenBox-$($cfg.Name)"
        $cert = Get-ChildItem Cert:\LocalMachine\My | Where-Object { $_.Subject -eq $subject } | Select-Object -First 1
        if (-not $cert) { $cert = New-SelfSignedCertificate -Subject $subject -DnsName "LumenBox-$($cfg.Name)" -CertStoreLocation Cert:\LocalMachine\My -NotAfter (Get-Date).AddYears(20) }
        if (-not $https) { New-Item -Path WSMan:\localhost\Listener -Address * -Transport HTTPS -CertificateThumbPrint $cert.Thumbprint -Force | Out-Null }
        # The WinRM rules Windows creates (HTTP), also host-only.
        Get-NetFirewallRule -Name 'WINRM-HTTP-In-TCP*' -ErrorAction SilentlyContinue | Set-NetFirewallRule -RemoteAddress $cfg.Gateway
        Get-NetFirewallRule -DisplayName 'LumenBox WinRM' -ErrorAction SilentlyContinue | Remove-NetFirewallRule
        New-NetFirewallRule -DisplayName 'LumenBox WinRM' -Direction Inbound -Protocol TCP -LocalPort 5986 -RemoteAddress $cfg.Gateway -Action Allow -Profile Any | Out-Null
        Log 'WinRM over HTTPS on (port 5986, from the host only).'
    } catch { Log "WinRM: $($_.Exception.Message)" }
}

function Set-LbPower {
    Log 'Power: no sleep and no display off.'
    powercfg /change standby-timeout-ac 0 | Out-Null
    powercfg /change monitor-timeout-ac 0 | Out-Null
    powercfg /change hibernate-timeout-ac 0 | Out-Null
    powercfg /hibernate off | Out-Null
}

function Set-LbAutoLogon([string]$Password) {
    $winlogon = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon'
    Set-ItemProperty $winlogon -Name AutoAdminLogon -Value '1'
    Set-ItemProperty $winlogon -Name DefaultUserName -Value $cfg.UserName
    Set-ItemProperty $winlogon -Name DefaultPassword -Value $Password
    Set-ItemProperty $winlogon -Name DefaultDomainName -Value $env:COMPUTERNAME
    # If the session is closed (by hand or for any reason), Windows signs in again by itself instead of staying on the sign-in screen.
    Set-ItemProperty $winlogon -Name ForceAutoLogon -Value '1'
    Remove-ItemProperty $winlogon -Name AutoLogonCount -ErrorAction SilentlyContinue
    # "Only Windows Hello for Microsoft accounts": doesn't affect local accounts, but it is removed just in case.
    $pl = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\PasswordLess\Device'
    if (Test-Path $pl) { Set-ItemProperty $pl -Name DevicePasswordLessBuildVersion -Value 0 -Type DWord }
}

function Test-LbAutoLogon {
    $w = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon'
    ($w.AutoAdminLogon -eq '1') -and ($w.DefaultUserName -eq $cfg.UserName) -and [bool]$w.DefaultPassword
}

function Save-LbLogonSecret {
    # Encrypted for this machine (DPAPI) and readable only by SYSTEM and administrators:
    # used to redo automatic sign-in if Windows clears it.
    Add-Type -AssemblyName System.Security
    $enc = [Security.Cryptography.ProtectedData]::Protect([Text.Encoding]::UTF8.GetBytes([string]$cfg.UserPassword), $null, 'LocalMachine')
    [IO.File]::WriteAllBytes($SecretFile, $enc)
    & icacls.exe $SecretFile /inheritance:r /grant:r '*S-1-5-18:F' '*S-1-5-32-544:F' | Out-Null
}

function Get-LbLogonSecret {
    if (-not (Test-Path $SecretFile)) { return $null }
    Add-Type -AssemblyName System.Security
    [Text.Encoding]::UTF8.GetString([Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($SecretFile), $null, 'LocalMachine'))
}

function Set-LbAccount {
    Log "Account: $($cfg.UserName) (administrator, automatic sign-in)."
    Add-LocalGroupMember -SID 'S-1-5-32-544' -Member $cfg.UserName -ErrorAction SilentlyContinue
    Set-LocalUser -Name $cfg.UserName -PasswordNeverExpires $true -ErrorAction SilentlyContinue
    Save-LbLogonSecret
    Set-LbAutoLogon $cfg.UserPassword
    $policy = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\Personalization'
    New-Item -Path $policy -Force | Out-Null
    Set-ItemProperty $policy -Name NoLockScreen -Value 1 -Type DWord
}

function Register-LbBootTask {
    $action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument "-NoProfile -ExecutionPolicy Bypass -File `"$Root\setup.ps1`" -Stage Boot"
    $trigger = New-ScheduledTaskTrigger -AtStartup
    $principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
    # No time limit: the task keeps watching automatic sign-in (Watch-LbAutoLogon).
    $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew
    Register-ScheduledTask -TaskName 'LumenBox Boot' -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force | Out-Null
    Log 'Boot task registered: it watches the automatic sign-in.'
}

function Register-LbLogonStage {
    # On 26H2 the FirstLogonCommands of unattend.xml don't run (the OOBE drops them when cleaning up):
    # the user step is also launched from RunOnce, which runs at the next sign-in.
    $runOnce = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce'
    Set-ItemProperty $runOnce -Name 'LumenBoxLogon' -Value "powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$Root\setup.ps1`" -Stage Logon"
}

function Test-LbUserSession {
    [bool](Get-Process explorer -ErrorAction SilentlyContinue | Where-Object { $_.SessionId -ne 0 })
}

function Test-LbSetupRunning {
    $s = Get-ItemProperty 'HKLM:\SYSTEM\Setup' -ErrorAction SilentlyContinue
    ($s.OOBEInProgress -eq 1) -or ($s.SystemSetupInProgress -eq 1)
}

function Watch-LbAutoLogon {
    <#
        Watches automatic sign-in while the machine is on (it used to be only at boot).
        Reason (seen on 2026-12-03 on a test VM): after the OOBE restart, the session signs in, but a few seconds later
        Windows Update finishes the day-one updates, signs the user out and leaves autologon cleared.
          - With a session: if someone clears the autologon configuration, it is redone right away (with ForceAutoLogon,
            if the session is later closed, Windows signs in again by itself).
          - With no session and the sign-in screen for 45 s: it is redone and the machine restarts (2 times in a row at most;
            the counter goes back to 0 when a session lasts 10 minutes).
        Checks every 10 s: it costs almost nothing.
    #>
    $since = $null
    $sessionSince = $null
    $reported = $false
    $password = $null
    while ($true) {
        if (Test-LbUserSession) {
            $since = $null
            if (-not $sessionSince) { $sessionSince = Get-Date }
            if (-not $reported) { Set-LbDefaultAudioEndpoints; Log 'Signed in.'; $reported = $true }
            if ((Test-Path $RestartFile) -and ((Get-Date) - $sessionSince).TotalMinutes -ge 10) {
                Remove-Item $RestartFile -Force -ErrorAction SilentlyContinue
            }
            if (-not (Test-LbSetupRunning) -and -not (Test-LbAutoLogon)) {
                if (-not $password) { $password = Get-LbLogonSecret }
                if ($password) { Set-LbAutoLogon $password; Log 'Someone removed the automatic sign-in while the session was open: redone.' }
            }
        } else {
            $sessionSince = $null
            if ($reported) { Log 'The user''s session has been closed.'; $reported = $false }
            $atLogonScreen = (-not (Test-LbSetupRunning)) -and [bool](Get-Process LogonUI -ErrorAction SilentlyContinue)
            if (-not $atLogonScreen) { $since = $null } elseif (-not $since) { $since = Get-Date }
            if ($since -and ((Get-Date) - $since).TotalSeconds -ge 45) {
                Log "The sign-in screen has been empty for 45 s (automatic sign-in configured: $(Test-LbAutoLogon))."
                if (-not $password) { $password = Get-LbLogonSecret }
                if (-not $password) { Log 'I don''t have the saved password: I can''t redo the automatic sign-in.'; return }
                Set-LbAutoLogon $password
                $n = 0
                if (Test-Path $RestartFile) { $n = [int](Get-Content $RestartFile -Raw) }
                if ($n -ge 2) { Log 'I already restarted 2 times in a row without success: I won''t restart again.'; return }
                Set-Content -Path $RestartFile -Value ($n + 1)
                Log 'Automatic sign-in redone: restarting the computer.'
                & shutdown.exe /r /t 5 /c 'LumenBox: automatic sign-in'
                return
            }
        }
        Start-Sleep -Seconds 10
    }
}

function Update-LbBootTask {
    # Users created earlier have the task with a 25 min limit: watching now lasts the whole time the machine is on.
    $t = Get-ScheduledTask -TaskName 'LumenBox Boot' -ErrorAction SilentlyContinue
    if ($t -and $t.Settings.ExecutionTimeLimit -ne 'PT0S') {
        $t.Settings.ExecutionTimeLimit = 'PT0S'
        Set-ScheduledTask -InputObject $t | Out-Null
        Log 'Boot task updated: no time limit (applies from the next start).'
    }
}

function Set-LbVddModes {
    # Virtual display modes: those of the most common Moonlight clients (PCs, laptops, Steam Deck, 20:9 phones),
    # each at every global refresh rate. Sunshine can only set a mode that exists here. Returns $true if it changes.
    # With 19 resolutions (133 modes) the virtual display doesn't create its monitor; with these 14 it does (tested).
    $xmlPath = 'C:\VirtualDisplayDriver\vdd_settings.xml'
    if (-not (Test-Path $xmlPath)) { return $false }
    $modes = '1280x720', '1280x800', '1366x768', '1600x900', '1680x1050', '1920x1080', '1920x1200', '2340x1080', '2400x1080',
        '2560x1080', '2560x1440', '2560x1600', '3440x1440', '3840x2160'
    # Each resolution carries 30 Hz and the global ones add the rest. A repeated mode (e.g. 60 Hz in both places)
    # makes the virtual display not create its monitor.
    $rates = 60, 90, 120, 144, 165, 240
    $x = New-Object Xml.XmlDocument
    $x.Load($xmlPath)
    $before = $x.OuterXml
    $global = $x.SelectSingleNode('/vdd_settings/global')
    if (-not $global) { $global = $x.DocumentElement.AppendChild($x.CreateElement('global')) }
    $global.RemoveAll()
    foreach ($r in $rates) { $e = $x.CreateElement('g_refresh_rate'); $e.InnerText = $r; [void]$global.AppendChild($e) }
    $res = $x.SelectSingleNode('/vdd_settings/resolutions')
    if (-not $res) { $res = $x.DocumentElement.AppendChild($x.CreateElement('resolutions')) }
    $res.RemoveAll()
    foreach ($m in $modes) {
        $w, $h = $m -split 'x'
        $e = $x.CreateElement('resolution')
        foreach ($p in @(@('width', $w), @('height', $h), @('refresh_rate', 30))) { $c = $x.CreateElement($p[0]); $c.InnerText = $p[1]; [void]$e.AppendChild($c) }
        [void]$res.AppendChild($e)
    }
    if ($x.OuterXml -eq $before) { return $false }
    $ws = New-Object Xml.XmlWriterSettings
    $ws.Encoding = New-Object Text.UTF8Encoding($false); $ws.Indent = $true
    $w = [Xml.XmlWriter]::Create($xmlPath, $ws)
    try { $x.Save($w) } finally { $w.Close() }
    $true
}

function Update-LbVddModes {
    # On every start: if the list of modes changes, the virtual display is restarted so it reads it.
    if ((Set-LbVddModes) -and (Get-LbVirtualDisplay | Where-Object { $_.Status -eq 'OK' })) {
        Get-LbVirtualDisplay | ForEach-Object {
            Disable-PnpDevice -InstanceId $_.InstanceId -Confirm:$false -ErrorAction SilentlyContinue
            Enable-PnpDevice -InstanceId $_.InstanceId -Confirm:$false -ErrorAction SilentlyContinue
        }
        Log 'Virtual display modes updated.'
    }
}

function Register-LbDisplayStage {
    # On every sign-in, the display goes back to 1920x1080 at 60 Hz (the default mode with nobody connected).
    $run = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run'
    Set-ItemProperty $run -Name 'LumenBoxDisplay' -Value "powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$Root\setup.ps1`" -Stage Display"
}

function Install-LbVirtualDisplay {
    $dir = Join-Path $Root 'VirtualDisplayDriver'
    if (Get-LbVirtualDisplay | Where-Object { $_.Status -eq 'OK' }) { Log 'The virtual display is already installed.'; return }
    # Signed by SignPath Foundation: that publisher is trusted so it installs without prompts.
    $cert = (Get-AuthenticodeSignature (Join-Path $dir 'mttvdd.cat')).SignerCertificate
    if ($cert) {
        $store = New-Object Security.Cryptography.X509Certificates.X509Store 'TrustedPublisher', 'LocalMachine'
        $store.Open('ReadWrite'); $store.Add($cert); $store.Close()
    }
    New-Item -ItemType Directory -Force 'C:\VirtualDisplayDriver' | Out-Null
    $xmlPath = 'C:\VirtualDisplayDriver\vdd_settings.xml'
    Copy-Item (Join-Path $dir 'vdd_settings.xml') $xmlPath -Force
    # The virtual display must render on the partitioned GPU (otherwise Sunshine can't use NVENC).
    $gpuName = Get-CimInstance Win32_VideoController -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -and $_.Name -notmatch 'Microsoft|Hyper-V|Basic|Virtual Display|Remote|Parsec|Idd' } |
        Select-Object -First 1 -ExpandProperty Name
    if ($gpuName) {
        Log "The virtual display will use the GPU '$gpuName'."
        $x = New-Object Xml.XmlDocument
        $x.PreserveWhitespace = $true
        $x.Load($xmlPath)
        $node = $x.SelectSingleNode('/vdd_settings/gpu/friendlyname')
        if ($node) {
            $node.InnerText = $gpuName
            $ws = New-Object Xml.XmlWriterSettings
            $ws.Encoding = New-Object Text.UTF8Encoding($false)
            $w = [Xml.XmlWriter]::Create($xmlPath, $ws)
            try { $x.Save($w) } finally { $w.Close() }
        }
    } else {
        Log 'I don''t see the partitioned GPU: the virtual display will use the default GPU.'
    }
    [void](Set-LbVddModes)
    $reg = 'HKLM:\SOFTWARE\MikeTheTech\VirtualDisplayDriver'
    New-Item -Path $reg -Force | Out-Null
    Set-ItemProperty $reg -Name VDDPATH -Value 'C:\VirtualDisplayDriver'
    if (-not (Get-LbVirtualDisplay)) {
        Log 'Creating the Root\MttVDD device...'
        [LbDevice]::CreateRootDevice('Root\MttVDD', 'Display', [Guid]'4d36e968-e325-11ce-bfc1-08002be10318')
    }
    Log 'Installing the Virtual Display Driver...'
    $out = & pnputil.exe /add-driver (Join-Path $dir 'MttVDD.inf') /install 2>&1
    Log ("pnputil: " + (($out | Where-Object { $_ }) -join ' | '))
    for ($t = 0; $t -lt 15 -and -not (Get-LbVirtualDisplay | Where-Object { $_.Status -eq 'OK' }); $t++) { Start-Sleep -Seconds 2 }
    Get-LbVirtualDisplay | ForEach-Object { Log "Virtual display: $($_.FriendlyName), status $($_.Status)" }
}

function Get-LbAudioDriverInfo([string]$SubDir = 'VirtualAudio') {
    # The virtual audio/mic driver in C:\LumenBox\<SubDir>: its .inf, its hardware ID and its class (read from the .inf).
    # If there are several .inf files (the VB-CABLE package has one per Windows version), the one with the catalog signed
    # by Microsoft wins: a kernel driver without that signature doesn't load (code 52).
    $infs = @(Get-ChildItem (Join-Path $Root $SubDir) -Filter *.inf -Recurse -ErrorAction SilentlyContinue)
    if (-not $infs) { return $null }
    $inf = $infs | Where-Object {
        $catName = Get-Content $_.FullName | ForEach-Object { if ($_ -match '^\s*CatalogFile[^=]*=\s*([^\s;]+)') { $Matches[1] } } | Select-Object -First 1
        $cat = if ($catName) { Join-Path $_.DirectoryName $catName }
        $cat -and (Test-Path $cat) -and ((Get-AuthenticodeSignature $cat).SignerCertificate.Subject -match 'Microsoft Windows Hardware Compatibility')
    } | Select-Object -First 1
    if (-not $inf) { $inf = $infs[0] }
    $text = Get-Content $inf.FullName
    # [Strings]: the hardware ID usually comes as %HardwareId% (VB-CABLE: "VBAudioVACWDM", Steam Mic: "ROOT\SteamStreamingMicrophone").
    # The hardware ID comes from the model sections ("%Name% = Install, HwId"), not from [Manufacturer].
    $strings = @{}; $section = ''; $ids = @(); $hasDeviceInstall = $false
    foreach ($l in $text) {
        if ($l -match '^\s*\[([^\]]+)\]') { $section = $Matches[1].Trim(); continue }
        if ($section -eq 'Strings') {
            if ($l -match '^\s*([^;=\s]+)\s*=\s*"?([^";]*)"?') { $strings[$Matches[1]] = $Matches[2].Trim() }
        } elseif ($section -eq 'DeviceInstall32') {
            if ($l -match '^\s*AddDevice\s*=') { $hasDeviceInstall = $true }
        } elseif ($section -ne 'Manufacturer' -and $l -match '^\s*%[^%]+%\s*=\s*[^,;]+,\s*([^\s,;]+)') {
            $ids += $Matches[1]
        }
    }
    $hwid = $ids | ForEach-Object { if ($_ -match '^%(.+)%$') { $strings[$Matches[1]] } else { $_ } } | Where-Object { $_ } | Select-Object -First 1
    $class = $text | ForEach-Object { if ($_ -match '^\s*ClassGUID\s*=\s*(\{[0-9A-Fa-f-]+\})') { $Matches[1] } } | Select-Object -First 1
    if (-not $class) { $class = '{4d36e96c-e325-11ce-bfc1-08002be10318}' }   # MEDIA
    [pscustomobject]@{ Inf = $inf.FullName; HardwareId = $hwid; ClassGuid = [Guid]$class; HasDeviceInstall = $hasDeviceInstall }
}

function Get-LbVirtualAudio([string]$HardwareId) {
    if (-not $HardwareId) { return }
    Get-PnpDevice -ErrorAction SilentlyContinue | Where-Object { $_.HardwareID -contains $HardwareId }
}

function Remove-LbDuplicateVirtualAudio($DriverInfo, [string]$Label) {
    $devs = @(Get-LbVirtualAudio $DriverInfo.HardwareId | Where-Object { $_.Present })
    if ($devs.Count -gt 1) {
        $dups = @($devs | Where-Object { $_.InstanceId -like 'ROOT\MEDIA\*' })
        foreach ($dup in $dups) {
            if (@(Get-LbVirtualAudio $DriverInfo.HardwareId | Where-Object { $_.Present }).Count -gt 1) {
                & pnputil.exe /remove-device $dup.InstanceId 2>&1 | Out-Null
                Log "Removed duplicate $Label node: $($dup.InstanceId)"
            }
        }
    }
    foreach ($ghost in @(Get-LbVirtualAudio $DriverInfo.HardwareId | Where-Object { -not $_.Present })) {
        & pnputil.exe /remove-device $ghost.InstanceId 2>&1 | Out-Null
        Log "Removed disconnected $Label node: $($ghost.InstanceId)"
    }
    if ($DriverInfo.HardwareId -match 'SteamStreamingMicrophone') {
        $ghostEps = @(Get-PnpDevice -Class AudioEndpoint -ErrorAction SilentlyContinue |
            Where-Object { -not $_.Present -and $_.FriendlyName -match 'Steam Streaming Microphone' })
        foreach ($ep in $ghostEps) {
            & pnputil.exe /remove-device $ep.InstanceId 2>&1 | Out-Null
            Log "Removed stale audio endpoint: $($ep.FriendlyName) ($($ep.InstanceId))"
        }
    }
}

function Install-LbVirtualAudioDevice([string]$SubDir, [string]$Label) {
    $d = Get-LbAudioDriverInfo $SubDir
    if (-not $d) { return }
    if (-not $d.HardwareId) { Log "Can't find the hardware ID in $($d.Inf)."; return }
    if (Get-LbVirtualAudio $d.HardwareId | Where-Object { $_.Status -eq 'OK' }) {
        Remove-LbDuplicateVirtualAudio $d $Label
        return
    }
    foreach ($cat in Get-ChildItem (Split-Path $d.Inf) -Filter *.cat -ErrorAction SilentlyContinue) {
        $sig = Get-AuthenticodeSignature $cat.FullName
        if ($sig.SignerCertificate -and $sig.SignerCertificate.Subject -notmatch 'Microsoft') {
            $store = New-Object Security.Cryptography.X509Certificates.X509Store 'TrustedPublisher', 'LocalMachine'
            $store.Open('ReadWrite'); $store.Add($sig.SignerCertificate); $store.Close()
        }
    }
    # SteamStreamingMicrophone.inf defines [DeviceInstall32] AddDevice, so pnputil /install creates ROOT\STEAMSTREAMINGMICROPHONE\0000 itself;
    # creating ROOT\MEDIA\xxxx upfront would leave two devices ("2- Steam Streaming Microphone").
    if (-not $d.HasDeviceInstall -and -not (Get-LbVirtualAudio $d.HardwareId)) {
        Log "Creating the $Label ($($d.HardwareId))..."
        [LbDevice]::CreateRootDevice($d.HardwareId, 'MEDIA', $d.ClassGuid)
    }
    $out = & pnputil.exe /add-driver $d.Inf /install 2>&1
    Log ("pnputil ($Label): " + (($out | Where-Object { $_ }) -join ' | '))
    for ($t = 0; $t -lt 10 -and -not (Get-LbVirtualAudio $d.HardwareId | Where-Object { $_.Status -eq 'OK' }); $t++) { Start-Sleep -Seconds 2 }
    Remove-LbDuplicateVirtualAudio $d $Label
    Get-LbVirtualAudio $d.HardwareId | ForEach-Object { Log "Virtual $Label`: $($_.FriendlyName), status $($_.Status)" }
}

function Install-LbVirtualAudio {
    # Virtual speaker (VB-CABLE) + dedicated virtual microphone (Steam Streaming Microphone) for voice chat
    # + Steam Streaming Speakers, the sink Sunshine switches to while a stream runs (and back afterwards).
    # WASAPI loopback of VB-CABLE returns only silence in these VMs, so Sunshine can't stream desktop audio from it.
    Install-LbVirtualAudioDevice 'VirtualAudio' 'virtual speaker'
    Install-LbVirtualAudioDevice 'VirtualMic' 'virtual microphone'
    Install-LbVirtualAudioDevice 'VirtualSpeakers' 'stream speaker'
    Set-LbDefaultAudioEndpoints
    Get-PnpDevice -Class AudioEndpoint -PresentOnly -ErrorAction SilentlyContinue | ForEach-Object { Log "Sound endpoint: $($_.FriendlyName)" }
}

function Find-LbSunshineExe {
    foreach ($c in 'C:\Program Files\Sunshine\sunshine.exe', 'C:\Program Files\LizardByte\Sunshine\sunshine.exe') {
        if (Test-Path $c) { return $c }
    }
    Get-ChildItem 'C:\Program Files' -Filter sunshine.exe -Recurse -Depth 3 -ErrorAction SilentlyContinue |
        Select-Object -First 1 -ExpandProperty FullName
}

function Set-LbSunshineConf([string]$Conf) {
    # Returns $true if anything changed. Display: Sunshine sets on the virtual display the resolution and FPS the
    # Moonlight client asks for (dd_*_option = auto), makes it the only display while the connection lasts and, on
    # disconnect, goes back to the previous mode (1080p at 60 Hz, see -Stage Display).
    $settings = [ordered]@{
        sunshine_name                  = $cfg.Name
        port                           = $cfg.Port
        min_log_level                  = 'info'
        origin_web_ui_allowed          = 'lan'
        dd_configuration_option        = 'ensure_only_display'
        dd_resolution_option           = 'auto'
        dd_refresh_rate_option         = 'auto'
        dd_config_revert_on_disconnect = 'enabled'
        # Stability on lossy networks (5G, Wi-Fi, internet): 30 % FEC packets (default 20 %), so Moonlight
        # rebuilds lost packets without freezing the picture or asking for a whole new frame.
        fec_percentage                 = 30
        # NVENC P1 (the fastest) and a one-frame VBV: every frame weighs about the same and there are no spikes that clog the upload.
        # This Sunshine version has no "intra refresh"; it doesn't send periodic keyframes either, only when one is lost.
        nvenc_preset                   = 1
        nvenc_vbv_increase             = 0
        nvenc_latency_over_power       = 'enabled'
    }
    New-Item -ItemType Directory -Force (Split-Path $Conf) | Out-Null
    $old = @()
    if (Test-Path $Conf) { $old = @(Get-Content $Conf) }
    $pattern = '^\s*(' + (@($settings.Keys) -join '|') + ')\s*='
    $lines = @($old | Where-Object { $_ -notmatch $pattern })
    foreach ($k in $settings.Keys) { $lines += "$k = $($settings[$k])" }
    if (($old -join "`n") -eq ($lines -join "`n")) { return $false }
    [IO.File]::WriteAllLines($Conf, [string[]]$lines, (New-Object Text.UTF8Encoding($false)))
    $true
}

function Update-LbSunshineConf {
    # On every start: users created earlier get the new Sunshine settings.
    $exe = Find-LbSunshineExe
    if (-not $exe) { return }
    if (Set-LbSunshineConf (Join-Path (Split-Path $exe) 'config\sunshine.conf')) {
        $svc = Get-CimInstance Win32_Service -ErrorAction SilentlyContinue | Where-Object { $_.PathName -match 'sunshine' } | Select-Object -First 1
        if ($svc) { Restart-Service $svc.Name -Force -ErrorAction SilentlyContinue }
        Log 'Sunshine settings updated (client resolution and FPS).'
    }
}

function Get-LbSunshineMsiHash {
    $msi = Join-Path $Root 'Sunshine-Windows-AMD64-installer.msi'
    if (-not (Test-Path $msi)) { return $null }
    (Get-FileHash $msi -Algorithm SHA256).Hash
}

function Invoke-LbSunshineMsi {
    # Installs the MSI in C:\LumenBox, or replaces the installed Sunshine with it (the MSI allows any
    # version to replace another). Configuration, credentials and paired clients stay. Remembers which MSI it was.
    $msi = Join-Path $Root 'Sunshine-Windows-AMD64-installer.msi'
    $p = Start-Process msiexec.exe -ArgumentList @('/i', "`"$msi`"", '/qn', '/norestart', '/l*v', "`"$Root\sunshine-msi.log`"") -Wait -PassThru
    Log "msiexec finished with code $($p.ExitCode)."
    if ($p.ExitCode -in 0, 3010) { Set-Content (Join-Path $Root 'sunshine-msi.sha256') (Get-LbSunshineMsiHash) -Encoding ASCII }
    $p.ExitCode
}

function Update-LbSunshine {
    # On every start: if the host brought a different Sunshine (Update-LumenBoxGuest), install it once.
    $exe = Find-LbSunshineExe
    $hash = Get-LbSunshineMsiHash
    if (-not $exe -or -not $hash) { return }
    $marker = Join-Path $Root 'sunshine-msi.sha256'
    if ((Test-Path $marker) -and (Get-Content $marker -Raw).Trim() -eq $hash) { return }
    Log 'Updating Sunshine...'
    $before = (Get-FileHash $exe -Algorithm SHA256).Hash
    # Every MSI build has its own ProductCode and <MajorUpgrade AllowDowngrades="yes">, so a plain /i replaces the installed
    # Sunshine (config, credentials and paired clients stay). REINSTALL=ALL/REINSTALLMODE do nothing here: msiexec treats
    # the new ProductCode as not installed. Only if msiexec fails: clean uninstall + install, keeping the config folder.
    $code = Invoke-LbSunshineMsi
    if ($code -notin 0, 3010) {
        Log 'msiexec failed: performing clean uninstall + install preserving config.'
        $msi = Join-Path $Root 'Sunshine-Windows-AMD64-installer.msi'
        $svcStop = Get-CimInstance Win32_Service -ErrorAction SilentlyContinue | Where-Object { $_.PathName -match 'sunshine' } | Select-Object -First 1
        if ($svcStop) { Stop-Service $svcStop.Name -Force -ErrorAction SilentlyContinue }
        Get-Process sunshine -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
        $cfgDir = Join-Path (Split-Path $exe) 'config'
        $cfgBak = Join-Path $Root 'sunshine-config-bak'
        if (Test-Path $cfgDir) {
            New-Item -ItemType Directory -Force $cfgBak | Out-Null
            Copy-Item (Join-Path $cfgDir '*') $cfgBak -Recurse -Force
        }
        $prod = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*', 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*' -ErrorAction SilentlyContinue |
            Where-Object { $_.DisplayName -like '*Sunshine*' -and $_.PSChildName -match '^\{' } | Select-Object -First 1
        if ($prod) { Start-Process msiexec.exe -ArgumentList @('/x', $prod.PSChildName, '/qn', '/norestart') -Wait | Out-Null }
        $p = Start-Process msiexec.exe -ArgumentList @('/i', "`"$msi`"", '/qn', '/norestart', '/l*v', "`"$Root\sunshine-msi-clean.log`"") -Wait -PassThru
        Log "msiexec (clean install) finished with code $($p.ExitCode)."
        if (Test-Path $cfgBak) {
            New-Item -ItemType Directory -Force $cfgDir | Out-Null
            Copy-Item (Join-Path $cfgBak '*') $cfgDir -Recurse -Force
        }
        if ($p.ExitCode -in 0, 3010) {
            Set-Content (Join-Path $Root 'sunshine-msi.sha256') $hash -Encoding ASCII
        } else {
            Log 'Sunshine could not be updated: it will be tried again at the next start.'
        }
    }
    $after = Find-LbSunshineExe
    if ($after -and (Get-FileHash $after -Algorithm SHA256).Hash -eq $before) { Log 'sunshine.exe is unchanged (the new MSI carries the same binary).' }
    $svc = Get-CimInstance Win32_Service -ErrorAction SilentlyContinue | Where-Object { $_.PathName -match 'sunshine' } | Select-Object -First 1
    if ($svc) {
        Set-Service $svc.Name -StartupType Automatic -ErrorAction SilentlyContinue
        Start-Service $svc.Name -ErrorAction SilentlyContinue
        Log "Service $($svc.Name): $((Get-Service $svc.Name -ErrorAction SilentlyContinue).Status)"
    } else { Log 'The Sunshine service is missing after the update.' }
}

function Install-LbSunshine {
    $exe = Find-LbSunshineExe
    if (-not $exe) {
        Log 'Installing Sunshine...'
        $null = Invoke-LbSunshineMsi
        $exe = Find-LbSunshineExe
    }
    if (-not $exe) { Log 'Sunshine has not been installed.'; return }
    $sunDir = Split-Path $exe

    $svc = Get-CimInstance Win32_Service -ErrorAction SilentlyContinue | Where-Object { $_.PathName -match 'sunshine' } | Select-Object -First 1
    $svcName = if ($svc) { $svc.Name } else { 'SunshineService' }
    Log "Sunshine: $exe (service $svcName)."
    Stop-Service $svcName -Force -ErrorAction SilentlyContinue

    [void](Set-LbSunshineConf (Join-Path $sunDir 'config\sunshine.conf'))
    Log "Sunshine: name $($cfg.Name), port $($cfg.Port)."

    Push-Location $sunDir
    $out = & $exe --creds $cfg.SunshineUser $cfg.SunshinePassword 2>&1
    Pop-Location
    Log ("Web UI credentials: " + (($out | Where-Object { $_ } | Select-Object -Last 1) -join ''))
    Set-Service $svcName -StartupType Automatic -ErrorAction SilentlyContinue
    Start-Service $svcName -ErrorAction SilentlyContinue
    Log "Service $svcName`: $((Get-Service $svcName -ErrorAction SilentlyContinue).Status)"
    if (-not (Get-NetFirewallRule -DisplayName 'LumenBox Sunshine' -ErrorAction SilentlyContinue)) {
        New-NetFirewallRule -DisplayName 'LumenBox Sunshine' -Direction Inbound -Program $exe -Action Allow -Profile Any | Out-Null
    }
}

function Disable-LbHyperVVideo {
    # With the Hyper-V display active, the desktop is split across two monitors.
    # If the virtual display works, it is left as the only display (the one Sunshine captures).
    if (-not (Get-LbVirtualDisplay | Where-Object { $_.Status -eq 'OK' })) {
        Log 'The virtual display is not ready: leaving the Hyper-V display on.'
        return
    }
    Get-PnpDevice -Class Display -ErrorAction SilentlyContinue | Where-Object { $_.InstanceId -like 'VMBUS\*' -and $_.Status -eq 'OK' } | ForEach-Object {
        Log "Turning off $($_.FriendlyName)."
        Disable-PnpDevice -InstanceId $_.InstanceId -Confirm:$false -ErrorAction SilentlyContinue
    }
}

function Clear-LbSecrets {
    $j = Get-Content $ConfigFile -Raw -Encoding UTF8 | ConvertFrom-Json
    $j.UserPassword = ''
    $j.SunshinePassword = ''
    [IO.File]::WriteAllText($ConfigFile, ($j | ConvertTo-Json), (New-Object Text.UTF8Encoding($false)))
}

function Update-LbCloneIdentity {
    <#
        A clone, a user made from a template or a restored backup starts with another user's installed Windows. On its first start it
        takes its own identity once: its network, a computer name, a new Sunshine (its own certificate and ID, no paired devices:
        Moonlight would mix it up with the original) and no Cloudflare WARP registration. Returns $true if it has to restart.
    #>
    if (-not ($cfg.PSObject.Properties.Name -contains 'CloneId') -or -not $cfg.CloneId) { return $false }
    $marker = Join-Path $Root 'clone.done'
    if ((Test-Path $marker) -and (Get-Content $marker -Raw).Trim() -eq $cfg.CloneId) { return $false }
    Log "New identity: '$($cfg.Name)' (copy of another user)."
    Set-LbNetwork
    $exe = Find-LbSunshineExe
    if ($exe -and $cfg.SunshinePassword) {
        $sunDir = Split-Path $exe
        $svc = Get-CimInstance Win32_Service -ErrorAction SilentlyContinue | Where-Object { $_.PathName -match 'sunshine' } | Select-Object -First 1
        if ($svc) { Stop-Service $svc.Name -Force -ErrorAction SilentlyContinue }
        Get-Process sunshine -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
        # Its state (unique ID and paired devices) and its certificate: Sunshine makes new ones when it starts.
        foreach ($f in 'config\sunshine_state.json', 'config\credentials\cacert.pem', 'config\credentials\cakey.pem') {
            Remove-Item (Join-Path $sunDir $f) -Force -ErrorAction SilentlyContinue
        }
        [void](Set-LbSunshineConf (Join-Path $sunDir 'config\sunshine.conf'))
        Push-Location $sunDir
        $null = & $exe --creds $cfg.SunshineUser $cfg.SunshinePassword 2>&1
        Pop-Location
        if ($svc) { Start-Service $svc.Name -ErrorAction SilentlyContinue }
        Log 'Sunshine: new identity, no paired devices.'
    }
    $warp = 'C:\Program Files\Cloudflare\Cloudflare WARP\warp-cli.exe'
    if (Test-Path $warp) {
        & $warp --accept-tos registration delete 2>&1 | Out-Null
        Log 'Cloudflare WARP: registration of the original removed (turn on "Play with friends" again if you want it).'
    }
    # The WinRM certificate keeps the original's name: a new one with this user's name.
    Get-ChildItem Cert:\LocalMachine\My | Where-Object { $_.Subject -like 'CN=LumenBox-*' -and $_.Subject -ne "CN=LumenBox-$($cfg.Name)" } | Remove-Item -ErrorAction SilentlyContinue
    Get-ChildItem WSMan:\localhost\Listener -ErrorAction SilentlyContinue | Where-Object { $_.Keys -contains 'Transport=HTTPS' } | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
    Clear-LbSecrets
    Set-Content -Path $marker -Value $cfg.CloneId
    $restart = $false
    if ($cfg.ComputerName -and $env:COMPUTERNAME -ne $cfg.ComputerName) {
        Rename-Computer -NewName $cfg.ComputerName -Force -ErrorAction SilentlyContinue
        Log "Computer name: $($cfg.ComputerName) (after restarting)."
        $restart = $true
    }
    $restart
}

function Set-LbLibraryDrive {
    # Shared game library (second disk, "LumenBox Games"): online, writable and always as G:, so Steam and the other launchers
    # find their library in the same place on every user.
    Get-Disk -ErrorAction SilentlyContinue | Where-Object { $_.Number -ne 0 -and ($_.IsOffline -or $_.IsReadOnly) } | ForEach-Object {
        Set-Disk -Number $_.Number -IsOffline $false -ErrorAction SilentlyContinue
        Set-Disk -Number $_.Number -IsReadOnly $false -ErrorAction SilentlyContinue
    }
    $vol = Get-Volume -ErrorAction SilentlyContinue | Where-Object FileSystemLabel -eq 'LumenBox Games' | Select-Object -First 1
    if (-not $vol -or $vol.DriveLetter -eq 'G') { return }
    if (Get-Volume -DriveLetter G -ErrorAction SilentlyContinue) { Log 'Game library: G: is taken, it keeps its letter.'; return }
    $part = Get-Partition -ErrorAction SilentlyContinue | Where-Object { $_.AccessPaths -contains $vol.Path } | Select-Object -First 1
    if ($part) {
        if ($part.DriveLetter) { Set-Partition -InputObject $part -NewDriveLetter G -ErrorAction SilentlyContinue }
        else { Add-PartitionAccessPath -InputObject $part -AccessPath 'G:\' -ErrorAction SilentlyContinue }
        Log 'Game library: G:.'
    }
}

function Set-LbPreviewFirewall {
    # Thumbnail for the PC app (LumenShot.exe, TCP 47100): only the PC (192.168.251.1) can ask for it, not the other users.
    $exe = Join-Path $Root 'LumenShot.exe'
    $name = 'LumenBox Preview'
    # Any other rule for LumenShot (for example under a previous name) is removed: this one is the only door.
    Get-NetFirewallApplicationFilter -Program $exe -ErrorAction SilentlyContinue | Get-NetFirewallRule -ErrorAction SilentlyContinue |
        Where-Object DisplayName -ne $name | Remove-NetFirewallRule
    $r = Get-NetFirewallRule -DisplayName $name -ErrorAction SilentlyContinue
    if ($r) {
        $app = ($r | Get-NetFirewallApplicationFilter).Program
        $addr = ($r | Get-NetFirewallAddressFilter).RemoteAddress
        if ($app -eq $exe -and "$addr" -eq '192.168.251.1') { return }
        $r | Remove-NetFirewallRule
    }
    New-NetFirewallRule -DisplayName $name -Direction Inbound -Program $exe -Protocol TCP -LocalPort 47100 `
        -RemoteAddress 192.168.251.1 -Action Allow -Profile Any | Out-Null
    Log 'Firewall: thumbnail (TCP 47100) for the PC only.'
}

function Register-LbPreviewTask {
    # LumenShot --launcher as SYSTEM from boot: the thumbnail also sees the sign-in screen, the lock screen, UAC and the
    # update screens, not just the user's desktop. If it weren't there, the Display stage launches the old mode.
    $exe = Join-Path $Root 'LumenShot.exe'
    if (-not (Test-Path $exe)) { return }
    $name = 'LumenBox Preview'
    # Only one watcher can hold the port: any other task that runs LumenShot (for example under a previous name)
    # is stopped and removed, together with its capturer.
    $others = @(Get-ScheduledTask -ErrorAction SilentlyContinue | Where-Object { $_.TaskName -ne $name -and ($_.Actions | Where-Object { $_.Execute -eq $exe }) })
    if ($others) {
        $others | Stop-ScheduledTask -ErrorAction SilentlyContinue
        $others | Unregister-ScheduledTask -Confirm:$false -ErrorAction SilentlyContinue
        Get-Process LumenShot -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
        Log ('Thumbnail: removed other LumenShot task(s): ' + (($others | ForEach-Object TaskName) -join ', '))
    }
    $t = Get-ScheduledTask -TaskName $name -ErrorAction SilentlyContinue
    $ok = $t -and $t.Actions[0].Execute -eq $exe -and $t.Actions[0].Arguments -eq '--launcher'
    if (-not $ok) {
        $action = New-ScheduledTaskAction -Execute $exe -Argument '--launcher' -WorkingDirectory $Root
        $trigger = New-ScheduledTaskTrigger -AtStartup
        $principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
        # No time limit; if it crashes, it starts again.
        $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) `
            -MultipleInstances IgnoreNew -RestartCount 999 -RestartInterval (New-TimeSpan -Minutes 1)
        Register-ScheduledTask -TaskName $name -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force | Out-Null
        Log 'Thumbnail: system task registered (it also sees the sign-in screen and updates).'
    }
    if ((Get-ScheduledTask -TaskName $name).State -ne 'Running') { Start-ScheduledTask -TaskName $name -ErrorAction SilentlyContinue }
}

function Set-LbRescueSas {
    # App rescue mode: LumenShot (SYSTEM) can send a real Ctrl+Alt+Del with SendSAS.
    # 3 = services and accessibility apps can generate it.
    Set-LbReg 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System' 'SoftwareSASGeneration' 3
}

function Set-LbNoRecovery {
    # Without a screen nobody can press a key: after a forced shutdown or a failed boot, Windows would go into
    # "Automatic Repair" (WinRE) and stay stuck there forever. This way it always boots normally.
    $cur = (& bcdedit /enum '{current}' 2>$null) -join "`n"
    if ($cur -match 'recoveryenabled\s+No' -and $cur -match 'bootstatuspolicy\s+IgnoreAllFailures') { return }
    & bcdedit /set '{current}' recoveryenabled No | Out-Null
    & bcdedit /set '{current}' bootstatuspolicy IgnoreAllFailures | Out-Null
    Log "Boot: no automatic repair (bcdedit, code $LASTEXITCODE)."
}

function Install-LbGamepad {
    # Controllers: Sunshine creates a virtual Xbox 360 / DualShock 4 controller for each Moonlight controller, with the ViGEmBus bus.
    if (Get-Service ViGEmBus -ErrorAction SilentlyContinue) { return }
    $exe = Get-ChildItem (Join-Path $Root 'ViGEmBus') -Filter 'ViGEmBus_*.exe' -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $exe) { Log 'Controllers: there is no ViGEmBus installer.'; return }
    $sig = Get-AuthenticodeSignature $exe.FullName
    if ($sig.Status -ne 'Valid') { Log "Controllers: the signature of $($exe.Name) is not valid ($($sig.Status))."; return }
    Log "Controllers: installing $($exe.Name)..."
    # Advanced Installer installer: /exenoui /qn = no windows.
    $p = Start-Process $exe.FullName -ArgumentList '/exenoui', '/qn', '/norestart' -Wait -PassThru
    Log "Controllers: the installer finished with code $($p.ExitCode); ViGEmBus service: $([bool](Get-Service ViGEmBus -ErrorAction SilentlyContinue))."
    # Sunshine detects the bus when it starts.
    if (Get-Service ViGEmBus -ErrorAction SilentlyContinue) {
        $svc = Get-CimInstance Win32_Service -ErrorAction SilentlyContinue | Where-Object { $_.PathName -match 'sunshine' } | Select-Object -First 1
        if ($svc -and $svc.State -eq 'Running') { Restart-Service $svc.Name -Force -ErrorAction SilentlyContinue }
    }
}

function Optimize-LbWindows {
    <#
        Cleanup and gaming settings, once per version ($OptimizeVersion). As SYSTEM.
        Kept: Microsoft Store, Xbox and Game Bar (Game Pass games need them), Edge, Photos, Paint, Notepad,
        Calculator, Snipping Tool, Terminal and winget. Windows Defender and Windows Update stay on.
    #>
    $marker = Join-Path $Root "optimize-v$OptimizeVersion.done"
    if (Test-Path $marker) { return }
    Log "Optimizing Windows for gaming (v$OptimizeVersion)..."

    # 1) Built-in apps a game streaming PC doesn't need. Also the "provisioned" ones (those every new user gets).
    $apps = 'Clipchamp.Clipchamp', 'Microsoft.BingNews', 'Microsoft.BingWeather', 'Microsoft.BingSearch', 'Microsoft.Copilot',
        'Microsoft.GetHelp', 'Microsoft.Getstarted', 'Microsoft.MicrosoftOfficeHub', 'Microsoft.MicrosoftSolitaireCollection',
        'Microsoft.MicrosoftStickyNotes', 'Microsoft.OutlookForWindows', 'Microsoft.People', 'Microsoft.PowerAutomateDesktop', 'Microsoft.Todos',
        'Microsoft.WindowsAlarms', 'Microsoft.WindowsCamera', 'Microsoft.WindowsFeedbackHub', 'Microsoft.WindowsMaps', 'Microsoft.WindowsSoundRecorder',
        'Microsoft.YourPhone', 'Microsoft.ZuneMusic', 'Microsoft.ZuneVideo', 'Microsoft.549981C3F5F10', 'Microsoft.Windows.DevHome',
        'MicrosoftCorporationII.QuickAssist', 'MicrosoftCorporationII.MicrosoftFamily', 'MicrosoftTeams', 'MSTeams', 'Microsoft.MicrosoftJournal',
        'Microsoft.Windows.Ai.Copilot.Provider', '*LinkedIn*', '*Spotify*', '*Disney*', '*TikTok*', '*Instagram*', '*Facebook*', '*CandyCrush*', '*king.com*'
    $removed = @()
    $prov = @(Get-AppxProvisionedPackage -Online -ErrorAction SilentlyContinue)
    foreach ($a in $apps) {
        foreach ($p in $prov | Where-Object { $_.DisplayName -like $a }) {
            try { Remove-AppxProvisionedPackage -Online -PackageName $p.PackageName -ErrorAction Stop | Out-Null; $removed += $p.DisplayName } catch { }
        }
        foreach ($p in Get-AppxPackage -AllUsers -Name $a -ErrorAction SilentlyContinue) {
            try { Remove-AppxPackage -Package $p.PackageFullName -AllUsers -ErrorAction Stop; $removed += $p.Name } catch { }
        }
    }
    Log "Apps removed: $(if ($removed) { ($removed | Sort-Object -Unique) -join ', ' } else { 'none' })."

    # 2) OneDrive: removed from new users' setup and blocked by policy.
    Set-LbReg 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\OneDrive' 'DisableFileSyncNGSC' 1
    Set-LbReg 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\OneDrive' 'DisableLibrariesDefaultSaveToOneDrive' 1

    # 3) Policies: no optional telemetry, Copilot, Recall, widgets, ads, suggested apps or web search in Start.
    $pol = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows'
    Set-LbReg "$pol\DataCollection" 'AllowTelemetry' 0
    Set-LbReg "$pol\DataCollection" 'DoNotShowFeedbackNotifications' 1
    Set-LbReg "$pol\CloudContent" 'DisableWindowsConsumerFeatures' 1
    Set-LbReg "$pol\CloudContent" 'DisableConsumerAccountStateContent' 1
    Set-LbReg "$pol\CloudContent" 'DisableCloudOptimizedContent' 1
    Set-LbReg "$pol\CloudContent" 'DisableSoftLanding' 1
    Set-LbReg "$pol\WindowsCopilot" 'TurnOffWindowsCopilot' 1
    Set-LbReg "$pol\WindowsAI" 'DisableAIDataAnalysis' 1
    Set-LbReg "$pol\WindowsAI" 'AllowRecallEnablement' 0
    Set-LbReg 'HKLM:\SOFTWARE\Policies\Microsoft\Dsh' 'AllowNewsAndInterests' 0
    Set-LbReg "$pol\Windows Search" 'AllowCortana' 0
    Set-LbReg "$pol\Windows Search" 'DisableWebSearch' 1
    Set-LbReg "$pol\Windows Search" 'ConnectedSearchUseWeb' 0
    Set-LbReg "$pol\AdvertisingInfo" 'DisabledByGroupPolicy' 1
    Set-LbReg "$pol\System" 'EnableActivityFeed' 0
    Set-LbReg "$pol\System" 'PublishUserActivities' 0
    # Game DVR (background recording) off for everyone.
    Set-LbReg "$pol\GameDVR" 'AllowGameDVR' 0
    # Windows Update: downloads, but installs when the user wants, and never restarts with a session signed in.
    # It used to install on shutdown and restart several times at boot (seen on a test VM: the restart took 8 minutes).
    Set-LbReg "$pol\WindowsUpdate\AU" 'NoAutoUpdate' 0
    Set-LbReg "$pol\WindowsUpdate\AU" 'AUOptions' 3
    Set-LbReg "$pol\WindowsUpdate\AU" 'NoAutoRebootWithLoggedOnUsers' 1
    # Delivery Optimization without sharing with other PCs (no upload used while playing).
    Set-LbReg "$pol\DeliveryOptimization" 'DODownloadMode' 0
    # Edge doesn't stay open in the background or start with Windows.
    Set-LbReg 'HKLM:\SOFTWARE\Policies\Microsoft\Edge' 'StartupBoostEnabled' 0
    Set-LbReg 'HKLM:\SOFTWARE\Policies\Microsoft\Edge' 'BackgroundModeEnabled' 0
    Set-LbReg 'HKLM:\SOFTWARE\Policies\Microsoft\Edge' 'HideFirstRunExperience' 1

    # 4) Priority for games (multimedia scheduler) and unthrottled network while streaming.
    $mm = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile'
    Set-LbReg $mm 'SystemResponsiveness' 10
    Set-LbReg $mm 'NetworkThrottlingIndex' 0xffffffff
    Set-LbReg "$mm\Tasks\Games" 'GPU Priority' 8
    Set-LbReg "$mm\Tasks\Games" 'Priority' 6
    Set-LbReg "$mm\Tasks\Games" 'Scheduling Category' 'High' 'String'
    Set-LbReg "$mm\Tasks\Games" 'SFIO Priority' 'High' 'String'

    # 5) Power: high performance (no core parking or frequency scaling).
    & powercfg.exe /setactive 8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c 2>&1 | Out-Null

    # 6) Services a virtual gaming PC doesn't need: telemetry, search indexing, Superfetch, maps, fax, printing.
    foreach ($s in 'DiagTrack', 'dmwappushservice', 'WSearch', 'SysMain', 'MapsBroker', 'Fax', 'RetailDemo', 'Spooler', 'lfsvc', 'WMPNetworkSvc') {
        $svc = Get-Service $s -ErrorAction SilentlyContinue
        if ($svc) {
            Stop-Service $s -Force -ErrorAction SilentlyContinue
            Set-Service $s -StartupType Disabled -ErrorAction SilentlyContinue
        }
    }
    # 7) Telemetry scheduled tasks.
    foreach ($t in @(
            @('\Microsoft\Windows\Application Experience\', 'Microsoft Compatibility Appraiser'),
            @('\Microsoft\Windows\Application Experience\', 'ProgramDataUpdater'),
            @('\Microsoft\Windows\Customer Experience Improvement Program\', 'Consolidator'),
            @('\Microsoft\Windows\Customer Experience Improvement Program\', 'UsbCeip'),
            @('\Microsoft\Windows\Autochk\', 'Proxy'),
            @('\Microsoft\Windows\DiskDiagnostic\', 'Microsoft-Windows-DiskDiagnosticDataCollector'),
            @('\Microsoft\Windows\Feedback\Siuf\', 'DmClient'),
            @('\Microsoft\Windows\Feedback\Siuf\', 'DmClientOnScenarioDownload'),
            @('\Microsoft\Windows\Windows Error Reporting\', 'QueueReporting'),
            @('\Microsoft\Windows\Maps\', 'MapsUpdateTask'))) {
        Disable-ScheduledTask -TaskPath $t[0] -TaskName $t[1] -ErrorAction SilentlyContinue | Out-Null
    }

    # 8) Default profile (which new users are created from): the same user settings and no OneDrive.
    $hive = 'C:\Users\Default\NTUSER.DAT'
    if (Test-Path $hive) {
        & reg.exe load 'HKU\LbDefault' $hive 2>&1 | Out-Null
        try { Set-LbUserGamingTweaks 'Registry::HKEY_USERS\LbDefault' }
        finally {
            [GC]::Collect(); [GC]::WaitForPendingFinalizers()
            for ($t = 0; $t -lt 5; $t++) { & reg.exe unload 'HKU\LbDefault' 2>&1 | Out-Null; if ($LASTEXITCODE -eq 0) { break }; Start-Sleep 1 }
        }
    }
    # Existing users get their settings at their next sign-in (-Stage Display).

    Set-Content -Path $marker -Value (Get-Date -Format s)
    Log 'Windows optimization finished.'
}

function Set-LbUserTweaks {
    $k = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\UserProfileEngagement'
    New-Item -Path $k -Force | Out-Null
    Set-ItemProperty $k -Name ScoobeSystemSettingEnabled -Value 0 -Type DWord
}

try {
    Log "=== LumenBox ($Stage) on $env:COMPUTERNAME as $([Security.Principal.WindowsIdentity]::GetCurrent().Name) ==="
    if ($Stage -eq 'Audio') { Install-LbVirtualAudio }
    elseif ($Stage -eq 'Boot') {
        # Install-LbVirtualAudio here too: that way users created before audio get it with Update-LumenBoxGuest.
        if (Test-Path $DoneFile) {
            if (Update-LbCloneIdentity) {
                Enable-LbRemoting
                Log 'Restarting to take the new computer name...'
                Restart-Computer -Force
                return
            }
            Set-LbLibraryDrive
            Enable-LbRemoting; Install-LbVirtualAudio; Update-LbVddModes; Update-LbSunshine; Update-LbSunshineConf; Register-LbDisplayStage
            Update-LbBootTask
            Set-LbNoRecovery
            Set-LbPreviewFirewall
            Register-LbPreviewTask
            Set-LbRescueSas
            Install-LbGamepad
            Optimize-LbWindows
            Watch-LbAutoLogon
        } else { Log 'The machine is not set up yet.' }
    }
    elseif (-not (Test-Path $DoneFile)) {
        Set-LbNetwork
        Set-LbPower
        Set-LbNoRecovery
        Set-LbPreviewFirewall
        Register-LbPreviewTask
        Set-LbRescueSas
        Set-LbAccount
        Register-LbBootTask
        Enable-LbRemoting
        if ($Stage -eq 'Machine') { Register-LbLogonStage }
        Register-LbDisplayStage
        Install-LbVirtualDisplay
        Install-LbVirtualAudio
        Install-LbSunshine
        Install-LbGamepad
        Disable-LbHyperVVideo
        Optimize-LbWindows
        $vddOk = [bool](Get-LbVirtualDisplay | Where-Object { $_.Status -eq 'OK' })
        if ($vddOk -and (Find-LbSunshineExe)) {
            Clear-LbSecrets
            Set-Content -Path $DoneFile -Value (Get-Date -Format s)
            Log 'Machine setup finished.'
            # If the OOBE doesn't restart, the task wouldn't fire until the next start: it is launched now (it waits for the OOBE to finish).
            if ($Stage -eq 'Machine') { Start-ScheduledTask -TaskName 'LumenBox Boot' -ErrorAction SilentlyContinue }
        } else {
            Log 'Setup incomplete: it will be retried at the next sign-in.'
        }
    } else {
        Log 'The machine setup was already done.'
    }
    if ($Stage -eq 'Logon') { Set-LbUserTweaks }
}
catch { Log "ERROR: $($_.Exception.Message)" }
finally { Stop-Transcript | Out-Null }
