#include "LumenRdsProtocol.h"
#include <cstdarg>
#include <cstdio>

std::atomic<long> g_moduleRefCount{ 0 };
HMODULE g_hModule = nullptr;
static std::mutex g_logMutex;

void LumenLog(const wchar_t* fmt, ...) {
    wchar_t buf[1024];
    va_list args;
    va_start(args, fmt);
    _vsnwprintf_s(buf, _countof(buf), _TRUNCATE, fmt, args);
    va_end(args);

    OutputDebugStringW(L"[LumenRds] ");
    OutputDebugStringW(buf);
    OutputDebugStringW(L"\n");

    std::lock_guard<std::mutex> lock(g_logMutex);
    HANDLE hFile = CreateFileW(
        L"C:\\ProgramData\\LumenBox\\logs\\LumenRds.log",
        FILE_APPEND_DATA,
        FILE_SHARE_READ | FILE_SHARE_WRITE,
        nullptr,
        OPEN_EXISTING,
        FILE_ATTRIBUTE_NORMAL,
        nullptr);
    if (hFile == INVALID_HANDLE_VALUE) {
        // Only create if parent logs dir exists
        DWORD attrs = GetFileAttributesW(L"C:\\ProgramData\\LumenBox\\logs");
        if (attrs != INVALID_FILE_ATTRIBUTES && (attrs & FILE_ATTRIBUTE_DIRECTORY)) {
            hFile = CreateFileW(
                L"C:\\ProgramData\\LumenBox\\logs\\LumenRds.log",
                FILE_APPEND_DATA,
                FILE_SHARE_READ | FILE_SHARE_WRITE,
                nullptr,
                CREATE_NEW,
                FILE_ATTRIBUTE_NORMAL,
                nullptr);
        }
    }
    if (hFile != INVALID_HANDLE_VALUE) {
        SYSTEMTIME st{};
        GetLocalTime(&st);
        wchar_t line[1200];
        int len = _snwprintf_s(
            line, _countof(line), _TRUNCATE,
            L"%04u-%02u-%02u %02u:%02u:%02u.%03u [TID:%lu] %s\r\n",
            st.wYear, st.wMonth, st.wDay,
            st.wHour, st.wMinute, st.wSecond, st.wMilliseconds,
            GetCurrentThreadId(), buf);
        if (len > 0) {
            char utf8[2400];
            int bytes = WideCharToMultiByte(CP_UTF8, 0, line, len, utf8, sizeof(utf8), nullptr, nullptr);
            if (bytes > 0) {
                DWORD written = 0;
                WriteFile(hFile, utf8, static_cast<DWORD>(bytes), &written, nullptr);
            }
        }
        CloseHandle(hFile);
    }
}

class CLumenClassFactory final : public IClassFactory {
public:
    CLumenClassFactory() { g_moduleRefCount.fetch_add(1, std::memory_order_relaxed); }
    ~CLumenClassFactory() { g_moduleRefCount.fetch_sub(1, std::memory_order_relaxed); }

    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppvObject) override {
        if (!ppvObject) return E_POINTER;
        *ppvObject = nullptr;
        if (riid == IID_IUnknown || riid == IID_IClassFactory) {
            *ppvObject = static_cast<IClassFactory*>(this);
            AddRef();
            return S_OK;
        }
        return E_NOINTERFACE;
    }

    IFACEMETHODIMP_(ULONG) AddRef() override {
        return static_cast<ULONG>(m_refCount.fetch_add(1, std::memory_order_relaxed) + 1);
    }

    IFACEMETHODIMP_(ULONG) Release() override {
        long count = m_refCount.fetch_sub(1, std::memory_order_acq_rel) - 1;
        if (count == 0) delete this;
        return static_cast<ULONG>(count);
    }

    IFACEMETHODIMP CreateInstance(IUnknown* pUnkOuter, REFIID riid, void** ppvObject) override {
        if (!ppvObject) return E_POINTER;
        *ppvObject = nullptr;
        if (pUnkOuter != nullptr) return CLASS_E_NOAGGREGATION;

        auto* mgr = new (std::nothrow) CLumenProtocolManager();
        if (!mgr) return E_OUTOFMEMORY;

        HRESULT hr = mgr->QueryInterface(riid, ppvObject);
        mgr->Release();
        return hr;
    }

    IFACEMETHODIMP LockServer(BOOL fLock) override {
        if (fLock) g_moduleRefCount.fetch_add(1, std::memory_order_relaxed);
        else g_moduleRefCount.fetch_sub(1, std::memory_order_relaxed);
        return S_OK;
    }

private:
    std::atomic<long> m_refCount{ 1 };
};

BOOL APIENTRY DllMain(HMODULE hModule, DWORD ul_reason_for_call, LPVOID /*lpReserved*/) {
    if (ul_reason_for_call == DLL_PROCESS_ATTACH) {
        g_hModule = hModule;
        DisableThreadLibraryCalls(hModule);
    }
    return TRUE;
}

STDAPI DllCanUnloadNow(void) {
    return (g_moduleRefCount.load(std::memory_order_acquire) == 0) ? S_OK : S_FALSE;
}

STDAPI DllGetClassObject(_In_ REFCLSID rclsid, _In_ REFIID riid, _Outptr_ LPVOID* ppv) {
    if (!ppv) return E_POINTER;
    *ppv = nullptr;
    if (rclsid != CLSID_LumenRdsProtocolManager) {
        return CLASS_E_CLASSNOTAVAILABLE;
    }

    auto* factory = new (std::nothrow) CLumenClassFactory();
    if (!factory) return E_OUTOFMEMORY;

    HRESULT hr = factory->QueryInterface(riid, ppv);
    factory->Release();
    return hr;
}

static HRESULT SetRegString(HKEY root, const wchar_t* subkey, const wchar_t* valueName, const wchar_t* data) {
    HKEY hKey = nullptr;
    LONG rc = RegCreateKeyExW(root, subkey, 0, nullptr, REG_OPTION_NON_VOLATILE, KEY_WRITE, nullptr, &hKey, nullptr);
    if (rc != ERROR_SUCCESS) return HRESULT_FROM_WIN32(rc);
    rc = RegSetValueExW(
        hKey,
        valueName,
        0,
        REG_SZ,
        reinterpret_cast<const BYTE*>(data),
        static_cast<DWORD>((wcslen(data) + 1) * sizeof(wchar_t)));
    RegCloseKey(hKey);
    return HRESULT_FROM_WIN32(rc);
}

STDAPI DllRegisterServer(void) {
    wchar_t modulePath[MAX_PATH]{};
    if (!GetModuleFileNameW(g_hModule, modulePath, _countof(modulePath))) {
        return HRESULT_FROM_WIN32(GetLastError());
    }

    std::wstring clsidKey = std::wstring(L"CLSID\\") + LUMEN_RDS_CLSID_STR;
    std::wstring inprocKey = clsidKey + L"\\InprocServer32";

    HRESULT hr = SetRegString(HKEY_CLASSES_ROOT, clsidKey.c_str(), nullptr, L"LumenBox RDS Protocol Manager");
    if (FAILED(hr)) return hr;

    hr = SetRegString(HKEY_CLASSES_ROOT, inprocKey.c_str(), nullptr, modulePath);
    if (FAILED(hr)) return hr;

    hr = SetRegString(HKEY_CLASSES_ROOT, inprocKey.c_str(), L"ThreadingModel", L"Both");
    return hr;
}

STDAPI DllUnregisterServer(void) {
    std::wstring clsidKey = std::wstring(L"CLSID\\") + LUMEN_RDS_CLSID_STR;
    LONG rc = RegDeleteTreeW(HKEY_CLASSES_ROOT, clsidKey.c_str());
    if (rc == ERROR_FILE_NOT_FOUND) return S_OK;
    return HRESULT_FROM_WIN32(rc);
}
