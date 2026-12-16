#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <delayimp.h>
#include <cstring>
#include <cwchar>

namespace {

using PFN_ServiceMain = VOID(WINAPI*)(DWORD dwArgc, LPWSTR* lpszArgv);
using PFN_SvchostPushServiceGlobals = VOID(WINAPI*)(PVOID lpGlobalData);
using PFN_GetProcAddress = FARPROC(WINAPI*)(HMODULE hModule, LPCSTR lpProcName);
using PFN_SLGetWindowsInformationDWORD = HRESULT(WINAPI*)(PCWSTR pwszValueName, DWORD* pdwValue);

INIT_ONCE g_initOnce = INIT_ONCE_STATIC_INIT;
HMODULE g_hTermsrv = nullptr;
PFN_ServiceMain g_pfnServiceMain = nullptr;
PFN_SvchostPushServiceGlobals g_pfnSvchostPushServiceGlobals = nullptr;
PFN_GetProcAddress g_origGetProcAddress = nullptr;
PFN_SLGetWindowsInformationDWORD g_origSLGetWindowsInformationDWORD = nullptr;

HRESULT WINAPI HookedSLGetWindowsInformationDWORD(PCWSTR pwszValueName, DWORD* pdwValue)
{
    if (pwszValueName && pdwValue)
    {
        if (_wcsicmp(pwszValueName, L"TerminalServices-RemoteConnectionManager-AllowRemoteConnections") == 0 ||
            _wcsicmp(pwszValueName, L"TerminalServices-RemoteConnectionManager-AllowMultipleSessions") == 0 ||
            _wcsicmp(pwszValueName, L"TerminalServices-RemoteConnectionManager-AllowAppServerMode") == 0 ||
            _wcsicmp(pwszValueName, L"TerminalServices-RemoteConnectionManager-AllowMultimon") == 0 ||
            _wcsicmp(pwszValueName, L"TerminalServices-DeviceRedirection-Licenses-TSEasyPrintAllowed") == 0 ||
            _wcsicmp(pwszValueName, L"TerminalServices-DeviceRedirection-Licenses-PnpRedirectionAllowed") == 0 ||
            _wcsicmp(pwszValueName, L"TerminalServices-DeviceRedirection-Licenses-CameraRedirectionAllowed") == 0)
        {
            *pdwValue = 1;
            return S_OK;
        }

        if (_wcsicmp(pwszValueName, L"TerminalServices-RemoteConnectionManager-MaxUserSessions") == 0 ||
            _wcsicmp(pwszValueName, L"TerminalServices-RemoteConnectionManager-45344fe7-00e6-4ac6-9f01-d01fd4ffadfb-LocalOnly") == 0 ||
            _wcsicmp(pwszValueName, L"TerminalServices-RemoteConnectionManager-ce0ad219-4670-4988-98fb-89b14c2f072b-MaxSessions") == 0 ||
            _wcsicmp(pwszValueName, L"TerminalServices-RemoteConnectionManager-ce0ad219-4670-4988-98fb-89b14c2f072b-MaxDebugSessions") == 0 ||
            _wcsicmp(pwszValueName, L"TerminalServices-RemoteConnectionManager-8dc86f1d-9969-4379-91c1-06fe1dc60575-MaxSessions") == 0 ||
            _wcsicmp(pwszValueName, L"TerminalServices-RemoteConnectionManager-cd051c59-3fe7-499c-9b66-02d99dbd8d3b-MaxSessions") == 0)
        {
            *pdwValue = 0;
            return S_OK;
        }
    }

    if (g_origSLGetWindowsInformationDWORD)
        return g_origSLGetWindowsInformationDWORD(pwszValueName, pdwValue);

    HMODULE hSlc = GetModuleHandleW(L"slc.dll");
    if (!hSlc)
        hSlc = LoadLibraryW(L"slc.dll");
    if (hSlc && g_origGetProcAddress)
    {
        auto pfn = reinterpret_cast<PFN_SLGetWindowsInformationDWORD>(
            g_origGetProcAddress(hSlc, "SLGetWindowsInformationDWORD"));
        if (pfn)
        {
            g_origSLGetWindowsInformationDWORD = pfn;
            return pfn(pwszValueName, pdwValue);
        }
    }
    return E_FAIL;
}

FARPROC WINAPI HookedGetProcAddress(HMODULE hModule, LPCSTR lpProcName)
{
    FARPROC real = g_origGetProcAddress ? g_origGetProcAddress(hModule, lpProcName) : nullptr;
    if (real && reinterpret_cast<ULONG_PTR>(lpProcName) > 0xFFFF &&
        std::strcmp(lpProcName, "SLGetWindowsInformationDWORD") == 0)
    {
        g_origSLGetWindowsInformationDWORD = reinterpret_cast<PFN_SLGetWindowsInformationDWORD>(real);
        return reinterpret_cast<FARPROC>(&HookedSLGetWindowsInformationDWORD);
    }
    return real;
}

bool WriteIatEntry(ULONG_PTR* slot, ULONG_PTR newValue)
{
    DWORD oldProt = 0;
    if (!VirtualProtect(slot, sizeof(ULONG_PTR), PAGE_READWRITE, &oldProt))
        return false;
    *slot = newValue;
    VirtualProtect(slot, sizeof(ULONG_PTR), oldProt, &oldProt);
    return true;
}

void HookTermsrvIat(HMODULE hMod)
{
    auto* base = reinterpret_cast<BYTE*>(hMod);
    auto* dos = reinterpret_cast<IMAGE_DOS_HEADER*>(base);
    if (dos->e_magic != IMAGE_DOS_SIGNATURE)
        return;

    auto* nt = reinterpret_cast<IMAGE_NT_HEADERS*>(base + dos->e_lfanew);
    if (nt->Signature != IMAGE_NT_SIGNATURE)
        return;

    // 1. Standard Import Address Table
    auto& impDir = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_IMPORT];
    if (impDir.VirtualAddress && impDir.Size)
    {
        auto* desc = reinterpret_cast<IMAGE_IMPORT_DESCRIPTOR*>(base + impDir.VirtualAddress);
        for (; desc->Name; ++desc)
        {
            if (!desc->OriginalFirstThunk || !desc->FirstThunk)
                continue;

            auto* intThunk = reinterpret_cast<IMAGE_THUNK_DATA*>(base + desc->OriginalFirstThunk);
            auto* iatThunk = reinterpret_cast<IMAGE_THUNK_DATA*>(base + desc->FirstThunk);

            for (; intThunk->u1.AddressOfData; ++intThunk, ++iatThunk)
            {
                if (IMAGE_SNAP_BY_ORDINAL(intThunk->u1.Ordinal))
                    continue;

                auto* ibn = reinterpret_cast<IMAGE_IMPORT_BY_NAME*>(base + intThunk->u1.AddressOfData);
                const char* fnName = reinterpret_cast<const char*>(ibn->Name);

                if (std::strcmp(fnName, "GetProcAddress") == 0)
                {
                    if (!g_origGetProcAddress)
                        g_origGetProcAddress = reinterpret_cast<PFN_GetProcAddress>(iatThunk->u1.Function);
                    WriteIatEntry(reinterpret_cast<ULONG_PTR*>(&iatThunk->u1.Function),
                                  reinterpret_cast<ULONG_PTR>(&HookedGetProcAddress));
                }
                else if (std::strcmp(fnName, "SLGetWindowsInformationDWORD") == 0)
                {
                    if (!g_origSLGetWindowsInformationDWORD)
                        g_origSLGetWindowsInformationDWORD = reinterpret_cast<PFN_SLGetWindowsInformationDWORD>(iatThunk->u1.Function);
                    WriteIatEntry(reinterpret_cast<ULONG_PTR*>(&iatThunk->u1.Function),
                                  reinterpret_cast<ULONG_PTR>(&HookedSLGetWindowsInformationDWORD));
                }
            }
        }
    }

    // 2. Delay-Load Import Address Table
    auto& delayDir = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_DELAY_IMPORT];
    if (delayDir.VirtualAddress && delayDir.Size)
    {
        auto* desc = reinterpret_cast<IMAGE_DELAYLOAD_DESCRIPTOR*>(base + delayDir.VirtualAddress);
        for (; desc->DllNameRVA; ++desc)
        {
            if (!desc->ImportNameTableRVA || !desc->ImportAddressTableRVA)
                continue;

            auto* intThunk = reinterpret_cast<IMAGE_THUNK_DATA*>(base + desc->ImportNameTableRVA);
            auto* iatThunk = reinterpret_cast<IMAGE_THUNK_DATA*>(base + desc->ImportAddressTableRVA);

            for (; intThunk->u1.AddressOfData; ++intThunk, ++iatThunk)
            {
                if (IMAGE_SNAP_BY_ORDINAL(intThunk->u1.Ordinal))
                    continue;

                auto* ibn = reinterpret_cast<IMAGE_IMPORT_BY_NAME*>(base + intThunk->u1.AddressOfData);
                const char* fnName = reinterpret_cast<const char*>(ibn->Name);

                if (std::strcmp(fnName, "SLGetWindowsInformationDWORD") == 0)
                {
                    WriteIatEntry(reinterpret_cast<ULONG_PTR*>(&iatThunk->u1.Function),
                                  reinterpret_cast<ULONG_PTR>(&HookedSLGetWindowsInformationDWORD));
                }
            }
        }
    }
}

// Fallback in-memory patch for CDefPolicy::Query on builds that check it directly.
// Never touches termsrv.dll on disk; silently no-ops if a pattern is not present.
void PatchDefPolicyInMemory(HMODULE hMod)
{
    auto* base = reinterpret_cast<BYTE*>(hMod);
    auto* dos = reinterpret_cast<IMAGE_DOS_HEADER*>(base);
    if (dos->e_magic != IMAGE_DOS_SIGNATURE)
        return;

    auto* nt = reinterpret_cast<IMAGE_NT_HEADERS*>(base + dos->e_lfanew);
    if (nt->Signature != IMAGE_NT_SIGNATURE)
        return;

    auto* sec = IMAGE_FIRST_SECTION(nt);
    BYTE* textStart = nullptr;
    DWORD textSize = 0;
    for (WORD i = 0; i < nt->FileHeader.NumberOfSections; ++i)
    {
        if (std::memcmp(sec[i].Name, ".text", 5) == 0)
        {
            textStart = base + sec[i].VirtualAddress;
            textSize = sec[i].Misc.VirtualSize;
            break;
        }
    }
    if (!textStart || textSize < 16)
        return;

    auto tryPatch = [&](const BYTE* find, size_t findLen, const BYTE* replace, size_t replaceLen) -> bool
    {
        for (DWORD i = 0; i + findLen <= textSize; ++i)
        {
            if (std::memcmp(textStart + i, find, findLen) == 0)
            {
                DWORD oldProt = 0;
                if (VirtualProtect(textStart + i, replaceLen, PAGE_EXECUTE_READWRITE, &oldProt))
                {
                    std::memcpy(textStart + i, replace, replaceLen);
                    VirtualProtect(textStart + i, replaceLen, oldProt, &oldProt);
                    FlushInstructionCache(GetCurrentProcess(), textStart + i, replaceLen);
                }
                return true;
            }
        }
        return false;
    };

    // Pattern 1: Win10 1809 - Win11 23H2: 39 81 3C 06 00 00 0F 84 xx xx xx xx
    static const BYTE p1Find[] = { 0x39, 0x81, 0x3C, 0x06, 0x00, 0x00, 0x0F, 0x84 };
    static const BYTE p1Repl[] = { 0xB8, 0x00, 0x01, 0x00, 0x00, 0x89, 0x81, 0x38, 0x06, 0x00, 0x00, 0x90 };
    if (tryPatch(p1Find, sizeof(p1Find), p1Repl, sizeof(p1Repl)))
        return;

    // Pattern 2: Win11 24H2 (26100.1742+): 8B 81 38 06 00 00 39 81 3C 06 00 00 75
    static const BYTE p2Find[] = { 0x8B, 0x81, 0x38, 0x06, 0x00, 0x00, 0x39, 0x81, 0x3C, 0x06, 0x00, 0x00, 0x75 };
    static const BYTE p2Repl[] = { 0xB8, 0x00, 0x01, 0x00, 0x00, 0x89, 0x81, 0x38, 0x06, 0x00, 0x00, 0x90, 0xEB };
    tryPatch(p2Find, sizeof(p2Find), p2Repl, sizeof(p2Repl));
}

BOOL CALLBACK InitTermsrvOnce(PINIT_ONCE, PVOID, PVOID*)
{
    WCHAR sysDir[MAX_PATH]{};
    UINT len = GetSystemDirectoryW(sysDir, MAX_PATH);
    if (len == 0 || len + 16 >= MAX_PATH)
        return FALSE;

    WCHAR termsrvPath[MAX_PATH]{};
    std::swprintf(termsrvPath, MAX_PATH, L"%ls\\termsrv.dll", sysDir);

    g_hTermsrv = LoadLibraryExW(termsrvPath, nullptr, LOAD_WITH_ALTERED_SEARCH_PATH);
    if (!g_hTermsrv)
        return FALSE;

    g_origGetProcAddress = &GetProcAddress;
    HookTermsrvIat(g_hTermsrv);
    PatchDefPolicyInMemory(g_hTermsrv);

    g_pfnServiceMain = reinterpret_cast<PFN_ServiceMain>(
        g_origGetProcAddress(g_hTermsrv, "ServiceMain"));
    g_pfnSvchostPushServiceGlobals = reinterpret_cast<PFN_SvchostPushServiceGlobals>(
        g_origGetProcAddress(g_hTermsrv, "SvchostPushServiceGlobals"));

    return g_pfnServiceMain != nullptr;
}

void EnsureInitialized()
{
    InitOnceExecuteOnce(&g_initOnce, InitTermsrvOnce, nullptr, nullptr);
}

} // namespace

extern "C" VOID WINAPI ServiceMain(DWORD dwArgc, LPWSTR* lpszArgv)
{
    EnsureInitialized();
    if (g_pfnServiceMain)
        g_pfnServiceMain(dwArgc, lpszArgv);
}

extern "C" VOID WINAPI SvchostPushServiceGlobals(PVOID lpGlobalData)
{
    EnsureInitialized();
    if (g_pfnSvchostPushServiceGlobals)
        g_pfnSvchostPushServiceGlobals(lpGlobalData);
}

BOOL APIENTRY DllMain(HMODULE hModule, DWORD ul_reason_for_call, LPVOID)
{
    if (ul_reason_for_call == DLL_PROCESS_ATTACH)
        DisableThreadLibraryCalls(hModule);
    return TRUE;
}
