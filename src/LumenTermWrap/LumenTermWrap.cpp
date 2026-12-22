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

struct Image
{
    BYTE* base = nullptr;
    IMAGE_NT_HEADERS* nt = nullptr;
    BYTE* text = nullptr;
    DWORD textSize = 0;
    BYTE* rdata = nullptr;
    DWORD rdataSize = 0;
};

struct SessionLimitPatch
{
    BYTE* at = nullptr;
    BYTE bytes[32]{};
    size_t size = 0;
};

bool OpenImage(HMODULE hMod, Image& img)
{
    auto* base = reinterpret_cast<BYTE*>(hMod);
    auto* dos = reinterpret_cast<IMAGE_DOS_HEADER*>(base);
    if (dos->e_magic != IMAGE_DOS_SIGNATURE)
        return false;

    auto* nt = reinterpret_cast<IMAGE_NT_HEADERS*>(base + dos->e_lfanew);
    if (nt->Signature != IMAGE_NT_SIGNATURE || nt->FileHeader.Machine != IMAGE_FILE_MACHINE_AMD64)
        return false;

    img.base = base;
    img.nt = nt;
    auto* sec = IMAGE_FIRST_SECTION(nt);
    for (WORD i = 0; i < nt->FileHeader.NumberOfSections; ++i)
    {
        if (std::memcmp(sec[i].Name, ".text", 6) == 0)
        {
            img.text = base + sec[i].VirtualAddress;
            img.textSize = sec[i].Misc.VirtualSize;
        }
        else if (std::memcmp(sec[i].Name, ".rdata", 7) == 0)
        {
            img.rdata = base + sec[i].VirtualAddress;
            img.rdataSize = sec[i].Misc.VirtualSize;
        }
    }
    return img.text && img.textSize > 64 && img.rdata && img.rdataSize > 64;
}

bool WriteCode(BYTE* at, const BYTE* bytes, size_t size)
{
    DWORD oldProt = 0;
    if (!VirtualProtect(at, size, PAGE_EXECUTE_READWRITE, &oldProt))
        return false;
    std::memcpy(at, bytes, size);
    VirtualProtect(at, size, oldProt, &oldProt);
    FlushInstructionCache(GetCurrentProcess(), at, size);
    return true;
}

LONG ReadRel32(const BYTE* p)
{
    LONG v;
    std::memcpy(&v, p, sizeof(v));
    return v;
}

// Bounds of the function (or function fragment) that contains an address, from the exception directory.
bool FindFunctionBounds(const Image& img, const BYTE* at, BYTE*& begin, BYTE*& end)
{
    auto& dir = img.nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_EXCEPTION];
    if (!dir.VirtualAddress || !dir.Size)
        return false;
    auto* fn = reinterpret_cast<RUNTIME_FUNCTION*>(img.base + dir.VirtualAddress);
    const DWORD rva = static_cast<DWORD>(at - img.base);
    for (DWORD i = 0, n = dir.Size / sizeof(RUNTIME_FUNCTION); i < n; ++i)
    {
        if (rva >= fn[i].BeginAddress && rva < fn[i].EndAddress)
        {
            begin = img.base + fn[i].BeginAddress;
            end = img.base + fn[i].EndAddress;
            return true;
        }
    }
    return false;
}

// "mov r32, [base+disp32]" (opcode 8B), "cmp r32, [base+disp32]" (3B) or "cmp [base+disp32], r32" (39).
struct MemOp
{
    size_t length;
    BYTE opcode;
    BYTE reg;
    BYTE base;
    LONG disp;
};

bool DecodeMemOp(const BYTE* p, const BYTE* end, MemOp& op)
{
    const BYTE* start = p;
    if (end - p < 7)
        return false;
    BYTE rex = 0;
    if ((*p & 0xF0) == 0x40)
        rex = *p++;
    if (rex & 0x0A) // 64-bit operand or index register: not one of ours
        return false;
    op.opcode = *p++;
    if (op.opcode != 0x8B && op.opcode != 0x3B && op.opcode != 0x39)
        return false;
    const BYTE modrm = *p++;
    if ((modrm & 0xC0) != 0x80 || (modrm & 7) == 4)
        return false;
    op.reg = static_cast<BYTE>(((modrm >> 3) & 7) | ((rex & 4) ? 8 : 0));
    op.base = static_cast<BYTE>((modrm & 7) | ((rex & 1) ? 8 : 0));
    op.disp = ReadRel32(p);
    op.length = static_cast<size_t>(p + 4 - start);
    return true;
}

// Looks for "if (activeSessions == maxSessions) reject" and builds "maxSessions = 256; never reject".
// The two counters are neighbours in CDefPolicy, the maximum first. Compilers have emitted it as
//   mov eax,[rcx+638h] / cmp [rcx+63Ch],eax / jne          (Windows 11 24H2)
//   mov r8d,[rdi+63Ch] / mov r9d,[rdi+638h] / cmp r8d,r9d / jne   (24H2/25H2/26H2 updates of late 2026)
// so registers and offsets are decoded instead of being fixed.
bool FindLimitCheck(BYTE* begin, BYTE* end, SessionLimitPatch& patch)
{
    for (BYTE* p = begin; p < end; ++p)
    {
        MemOp first{}, second{};
        if (!DecodeMemOp(p, end, first) || first.opcode != 0x8B)
            continue;
        BYTE* q = p + first.length;
        if (!DecodeMemOp(q, end, second) || second.base != first.base)
            continue;
        const LONG diff = second.disp - first.disp;
        if (diff != 4 && diff != -4)
            continue;
        q += second.length;

        if (second.opcode == 0x8B)
        {
            // Both counters were loaded: a register-register compare of those two registers must follow.
            if (end - q < 5 || second.reg == first.reg || first.reg == first.base)
                continue;
            BYTE rex = 0;
            if ((*q & 0xF0) == 0x40)
                rex = *q++;
            if ((rex & 0x0A) || (q[0] != 0x3B && q[0] != 0x39) || (q[1] & 0xC0) != 0xC0)
                continue;
            const BYTE r1 = static_cast<BYTE>(((q[1] >> 3) & 7) | ((rex & 4) ? 8 : 0));
            const BYTE r2 = static_cast<BYTE>((q[1] & 7) | ((rex & 1) ? 8 : 0));
            if (!((r1 == first.reg && r2 == second.reg) || (r1 == second.reg && r2 == first.reg)))
                continue;
            q += 2;
        }
        else if (second.reg != first.reg)
        {
            continue;
        }

        // The conditional jump: jne skips the rejection, je goes to it.
        BYTE jump[6]{};
        size_t jumpSize = 0;
        if (end - q >= 2 && (q[0] == 0x75 || q[0] == 0x74))
        {
            jumpSize = 2;
            jump[0] = static_cast<BYTE>(q[0] == 0x75 ? 0xEB : 0x90);
            jump[1] = static_cast<BYTE>(q[0] == 0x75 ? q[1] : 0x90);
        }
        else if (end - q >= 6 && q[0] == 0x0F && (q[1] == 0x85 || q[1] == 0x84))
        {
            jumpSize = 6;
            std::memset(jump, 0x90, sizeof(jump));
            if (q[1] == 0x85)
            {
                jump[1] = 0xE9; // nop + jmp rel32 ends where the original jne did, so the offset is the same
                std::memcpy(jump + 2, q + 2, 4);
            }
        }
        else
        {
            continue;
        }

        const size_t before = static_cast<size_t>(q - p);
        if (before < 11 || before + jumpSize > sizeof(patch.bytes))
            continue;

        // mov dword ptr [base+max], 256
        const LONG maxDisp = first.disp < second.disp ? first.disp : second.disp;
        const DWORD maxSessions = 256;
        std::memset(patch.bytes, 0x90, sizeof(patch.bytes));
        size_t n = 0;
        if (first.base >= 8)
            patch.bytes[n++] = 0x41;
        patch.bytes[n++] = 0xC7;
        patch.bytes[n++] = static_cast<BYTE>(0x80 | (first.base & 7));
        std::memcpy(patch.bytes + n, &maxDisp, 4);
        std::memcpy(patch.bytes + n + 4, &maxSessions, 4);
        std::memcpy(patch.bytes + before, jump, jumpSize);
        patch.at = p;
        patch.size = before + jumpSize;
        return true;
    }
    return false;
}

// CDefPolicy::Query rejects a connection once the allowed number of sessions (1 on client Windows) is reached.
// Never touches termsrv.dll on disk; returns false when this build isn't recognized.
bool FindSessionLimitPatch(const Image& img, SessionLimitPatch& patch)
{
    // Windows 10 1809 - Windows 11 23H2: cmp [rcx+63Ch],eax / je rel32
    static const BYTE oldFind[] = { 0x39, 0x81, 0x3C, 0x06, 0x00, 0x00, 0x0F, 0x84 };
    static const BYTE oldRepl[] = { 0xB8, 0x00, 0x01, 0x00, 0x00, 0x89, 0x81, 0x38, 0x06, 0x00, 0x00, 0x90 };
    // Windows 11 24H2: mov eax,[rcx+638h] / cmp [rcx+63Ch],eax / jne
    static const BYTE midFind[] = { 0x8B, 0x81, 0x38, 0x06, 0x00, 0x00, 0x39, 0x81, 0x3C, 0x06, 0x00, 0x00, 0x75 };
    static const BYTE midRepl[] = { 0xB8, 0x00, 0x01, 0x00, 0x00, 0x89, 0x81, 0x38, 0x06, 0x00, 0x00, 0x90, 0xEB };

    auto findBytes = [&](const BYTE* find, size_t findLen, const BYTE* repl, size_t replLen) -> bool
    {
        for (DWORD i = 0; i + 16 <= img.textSize; ++i)
        {
            if (std::memcmp(img.text + i, find, findLen) == 0)
            {
                patch.at = img.text + i;
                std::memcpy(patch.bytes, repl, replLen);
                patch.size = replLen;
                return true;
            }
        }
        return false;
    };
    if (findBytes(oldFind, sizeof(oldFind), oldRepl, sizeof(oldRepl)) ||
        findBytes(midFind, sizeof(midFind), midRepl, sizeof(midRepl)))
        return true;

    // Newer builds: find the function through its own trace messages and decode the check.
    static const char traceName[] = "CDefPolicy::Query";
    const size_t traceLen = sizeof(traceName) - 1;
    for (DWORD i = 0; i + 7 <= img.textSize; ++i)
    {
        const BYTE* p = img.text + i;
        if ((p[0] & 0xFB) != 0x48 || p[1] != 0x8D || (p[2] & 0xC7) != 0x05) // lea r64,[rip+rel32]
            continue;
        const BYTE* target = p + 7 + ReadRel32(p + 3);
        if (target < img.rdata || target + traceLen > img.rdata + img.rdataSize ||
            std::memcmp(target, traceName, traceLen) != 0)
            continue;
        BYTE* begin = nullptr;
        BYTE* end = nullptr;
        if (FindFunctionBounds(img, p, begin, end) && FindLimitCheck(begin, end, patch))
            return true;
    }
    return false;
}

bool ImportsLicenseQuery(const Image& img)
{
    static const char name[] = "SLGetWindowsInformationDWORD";
    auto hasName = [&](DWORD nameTableRva) -> bool
    {
        for (auto* t = reinterpret_cast<IMAGE_THUNK_DATA*>(img.base + nameTableRva); t->u1.AddressOfData; ++t)
        {
            if (!IMAGE_SNAP_BY_ORDINAL(t->u1.Ordinal) &&
                std::strcmp(reinterpret_cast<IMAGE_IMPORT_BY_NAME*>(img.base + t->u1.AddressOfData)->Name, name) == 0)
                return true;
        }
        return false;
    };

    auto& impDir = img.nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_IMPORT];
    if (impDir.VirtualAddress && impDir.Size)
        for (auto* d = reinterpret_cast<IMAGE_IMPORT_DESCRIPTOR*>(img.base + impDir.VirtualAddress); d->Name; ++d)
            if (d->OriginalFirstThunk && hasName(d->OriginalFirstThunk))
                return true;

    auto& delayDir = img.nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_DELAY_IMPORT];
    if (delayDir.VirtualAddress && delayDir.Size)
        for (auto* d = reinterpret_cast<IMAGE_DELAYLOAD_DESCRIPTOR*>(img.base + delayDir.VirtualAddress); d->DllNameRVA; ++d)
            if (d->ImportNameTableRVA && hasName(d->ImportNameTableRVA))
                return true;
    return false;
}

// Recent termsrv.dll builds carry their own copy of SLGetWindowsInformationDWORD instead of importing it.
// It is the function called right after loading the name of a session policy: lea rcx,[name] / call.
BYTE* FindInlinedLicenseQuery(const Image& img)
{
    static const WCHAR* const names[] = {
        L"TerminalServices-RemoteConnectionManager-AllowRemoteConnections",
        L"TerminalServices-RemoteConnectionManager-AllowMultipleSessions",
        L"TerminalServices-RemoteConnectionManager-MaxUserSessions",
    };

    BYTE* callee = nullptr;
    int hits = 0;
    for (DWORD i = 0; i + 12 <= img.textSize; ++i)
    {
        const BYTE* p = img.text + i;
        if (p[0] != 0x48 || p[1] != 0x8D || p[2] != 0x0D || p[7] != 0xE8)
            continue;
        const BYTE* target = p + 7 + ReadRel32(p + 3);
        if (target < img.rdata || target >= img.rdata + img.rdataSize)
            continue;
        for (const WCHAR* name : names)
        {
            const size_t bytes = (std::wcslen(name) + 1) * sizeof(WCHAR);
            if (target + bytes > img.rdata + img.rdataSize || std::memcmp(target, name, bytes) != 0)
                continue;
            BYTE* called = const_cast<BYTE*>(p) + 12 + ReadRel32(p + 8);
            if (called < img.text || called >= img.text + img.textSize || (callee && called != callee))
                return nullptr; // not the shape we know: leave it alone
            callee = called;
            ++hits;
        }
    }
    return hits >= 2 ? callee : nullptr;
}

// Sends every call to the inlined license query to our hook. The function itself stays intact, so the hook
// can still ask it for the policies it doesn't answer.
bool RedirectInlinedLicenseQuery(const Image& img)
{
    BYTE* query = FindInlinedLicenseQuery(img);
    if (!query)
        return false;

    // The calls are rel32: they need a jump to the hook within 2 GB of termsrv.dll.
    BYTE* stub = nullptr;
    const auto imageEnd = reinterpret_cast<ULONG_PTR>(img.base) + img.nt->OptionalHeader.SizeOfImage;
    const ULONG_PTR step = 0x10000;
    for (ULONG_PTR at = (imageEnd + step - 1) & ~(step - 1); !stub && at < imageEnd + 0x70000000; at += step)
        stub = static_cast<BYTE*>(VirtualAlloc(reinterpret_cast<void*>(at), 4096, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
    for (ULONG_PTR at = reinterpret_cast<ULONG_PTR>(img.base) - step;
         !stub && at > step && at > reinterpret_cast<ULONG_PTR>(img.base) - 0x70000000; at -= step)
        stub = static_cast<BYTE*>(VirtualAlloc(reinterpret_cast<void*>(at), 4096, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
    if (!stub)
        return false;

    // jmp qword ptr [rip+0] / address
    static const BYTE jmp[] = { 0xFF, 0x25, 0x00, 0x00, 0x00, 0x00 };
    const auto hook = reinterpret_cast<ULONG_PTR>(&HookedSLGetWindowsInformationDWORD);
    std::memcpy(stub, jmp, sizeof(jmp));
    std::memcpy(stub + sizeof(jmp), &hook, sizeof(hook));
    DWORD oldProt = 0;
    if (!VirtualProtect(stub, 4096, PAGE_EXECUTE_READ, &oldProt))
    {
        VirtualFree(stub, 0, MEM_RELEASE);
        return false;
    }
    FlushInstructionCache(GetCurrentProcess(), stub, 4096);

    g_origSLGetWindowsInformationDWORD = reinterpret_cast<PFN_SLGetWindowsInformationDWORD>(query);
    bool any = false;
    for (DWORD i = 0; i + 5 <= img.textSize; ++i)
    {
        BYTE* p = img.text + i;
        if (p[0] != 0xE8 || p + 5 + ReadRel32(p + 1) != query)
            continue;
        const LONG rel = static_cast<LONG>(stub - (p + 5));
        any |= WriteCode(p + 1, reinterpret_cast<const BYTE*>(&rel), sizeof(rel));
    }
    return any;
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

    Image img;
    if (OpenImage(g_hTermsrv, img))
    {
        SessionLimitPatch limit;
        if (FindSessionLimitPatch(img, limit))
            WriteCode(limit.at, limit.bytes, limit.size);
        RedirectInlinedLicenseQuery(img);
    }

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

// Tells whether this wrapper knows how to unlock a termsrv.dll, without running or changing it.
// path = nullptr checks the one in System32. Used by the LumenBox service (System health).
//   bit 0: the file could be read   bit 1: session limit found   bit 2: license query found
extern "C" DWORD WINAPI LumenTermWrapProbe(LPCWSTR path)
{
    WCHAR termsrvPath[MAX_PATH]{};
    if (!path)
    {
        WCHAR sysDir[MAX_PATH]{};
        UINT len = GetSystemDirectoryW(sysDir, MAX_PATH);
        if (len == 0 || len + 16 >= MAX_PATH)
            return 0;
        std::swprintf(termsrvPath, MAX_PATH, L"%ls\\termsrv.dll", sysDir);
        path = termsrvPath;
    }

    HMODULE mapped = LoadLibraryExW(path, nullptr, LOAD_LIBRARY_AS_IMAGE_RESOURCE | LOAD_LIBRARY_AS_DATAFILE);
    if (!mapped)
        return 0;

    DWORD result = 0;
    Image img;
    // The low bits of the handle flag how the file was mapped.
    if (OpenImage(reinterpret_cast<HMODULE>(reinterpret_cast<ULONG_PTR>(mapped) & ~static_cast<ULONG_PTR>(3)), img))
    {
        result |= 1;
        SessionLimitPatch limit;
        if (FindSessionLimitPatch(img, limit))
            result |= 2;
        if (ImportsLicenseQuery(img) || FindInlinedLicenseQuery(img))
            result |= 4;
    }
    FreeLibrary(mapped);
    return result;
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
