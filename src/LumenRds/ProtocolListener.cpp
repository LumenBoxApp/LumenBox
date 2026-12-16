#include "LumenRdsProtocol.h"
#include <sddl.h>
#include <climits>

CLumenProtocolListener::CLumenProtocolListener() {
    g_moduleRefCount.fetch_add(1, std::memory_order_relaxed);
    m_stopEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
}

CLumenProtocolListener::~CLumenProtocolListener() {
    StopListen();
    if (m_stopEvent) {
        CloseHandle(m_stopEvent);
        m_stopEvent = nullptr;
    }
    g_moduleRefCount.fetch_sub(1, std::memory_order_relaxed);
}

IFACEMETHODIMP CLumenProtocolListener::QueryInterface(REFIID riid, void** ppvObject) {
    if (!ppvObject) return E_POINTER;
    *ppvObject = nullptr;
    if (riid == IID_IUnknown || riid == __uuidof(IWRdsProtocolListener)) {
        *ppvObject = static_cast<IWRdsProtocolListener*>(this);
        AddRef();
        return S_OK;
    }
    return E_NOINTERFACE;
}

IFACEMETHODIMP_(ULONG) CLumenProtocolListener::AddRef() {
    return static_cast<ULONG>(m_refCount.fetch_add(1, std::memory_order_relaxed) + 1);
}

IFACEMETHODIMP_(ULONG) CLumenProtocolListener::Release() {
    long count = m_refCount.fetch_sub(1, std::memory_order_acq_rel) - 1;
    if (count == 0) delete this;
    return static_cast<ULONG>(count);
}

IFACEMETHODIMP CLumenProtocolListener::GetSettings(
    WRDS_LISTENER_SETTING_LEVEL WRdsListenerSettingLevel,
    PWRDS_LISTENER_SETTINGS pWRdsListenerSettings) {
    LumenLog(L"IWRdsProtocolListener::GetSettings(level=%d)", static_cast<int>(WRdsListenerSettingLevel));
    if (!pWRdsListenerSettings) return E_POINTER;
    if (WRdsListenerSettingLevel != WRDS_LISTENER_SETTING_LEVEL_1) {
        return E_INVALIDARG;
    }

    ZeroMemory(pWRdsListenerSettings, sizeof(*pWRdsListenerSettings));
    pWRdsListenerSettings->WRdsListenerSettingLevel = WRDS_LISTENER_SETTING_LEVEL_1;
    pWRdsListenerSettings->WRdsListenerSetting.WRdsListenerSettings1.MaxProtocolListenerConnectionCount = ULONG_MAX;
    pWRdsListenerSettings->WRdsListenerSetting.WRdsListenerSettings1.SecurityDescriptorSize = 0;
    pWRdsListenerSettings->WRdsListenerSetting.WRdsListenerSettings1.pSecurityDescriptor = nullptr;
    return S_OK;
}

IFACEMETHODIMP CLumenProtocolListener::StartListen(IWRdsProtocolListenerCallback* pCallback) {
    LumenLog(L"IWRdsProtocolListener::StartListen");
    if (!pCallback) return E_POINTER;

    {
        std::lock_guard<std::mutex> lock(m_callbackMutex);
        if (m_pCallback) {
            m_pCallback->Release();
            m_pCallback = nullptr;
        }
        m_pCallback = pCallback;
        m_pCallback->AddRef();
    }

    m_stopRequested.store(false, std::memory_order_release);
    if (m_stopEvent) ResetEvent(m_stopEvent);

    if (!m_pipeThread.joinable()) {
        m_pipeThread = std::thread(&CLumenProtocolListener::PipeServerLoop, this);
    }

    return S_OK;
}

IFACEMETHODIMP CLumenProtocolListener::StopListen() {
    LumenLog(L"IWRdsProtocolListener::StopListen");
    m_stopRequested.store(true, std::memory_order_release);
    if (m_stopEvent) SetEvent(m_stopEvent);

    if (m_pipeThread.joinable()) {
        m_pipeThread.join();
    }

    {
        std::lock_guard<std::mutex> lock(m_callbackMutex);
        if (m_pCallback) {
            m_pCallback->Release();
            m_pCallback = nullptr;
        }
    }

    {
        std::lock_guard<std::mutex> lock(m_connMutex);
        for (auto& kv : m_connections) {
            if (kv.second) kv.second->Release();
        }
        m_connections.clear();
    }

    return S_OK;
}

void CLumenProtocolListener::UnregisterConnection(ULONG sessionId) {
    std::lock_guard<std::mutex> lock(m_connMutex);
    auto it = m_connections.find(sessionId);
    if (it != m_connections.end()) {
        if (it->second) it->second->Release();
        m_connections.erase(it);
    }
}

void CLumenProtocolListener::PipeServerLoop() {
    LumenLog(L"PipeServerLoop started on %s", LUMEN_RDS_PIPE_NAME);

    PSECURITY_DESCRIPTOR pSD = nullptr;
    SECURITY_ATTRIBUTES sa{};
    if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(
            L"D:P(A;;GA;;;SY)(A;;GA;;;BA)",
            SDDL_REVISION_1,
            &pSD,
            nullptr)) {
        LumenLog(L"ConvertStringSecurityDescriptorToSecurityDescriptorW failed: %lu", GetLastError());
        return;
    }
    sa.nLength = sizeof(sa);
    sa.lpSecurityDescriptor = pSD;
    sa.bInheritHandle = FALSE;
    SECURITY_ATTRIBUTES* pSa = &sa;

    while (!m_stopRequested.load(std::memory_order_acquire)) {
        HANDLE hPipe = CreateNamedPipeW(
            LUMEN_RDS_PIPE_NAME,
            PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED,
            PIPE_TYPE_MESSAGE | PIPE_READMODE_MESSAGE | PIPE_WAIT,
            PIPE_UNLIMITED_INSTANCES,
            sizeof(LumenRdsResponse),
            sizeof(LumenRdsRequest),
            0,
            pSa);

        if (hPipe == INVALID_HANDLE_VALUE) {
            LumenLog(L"CreateNamedPipeW failed: %lu", GetLastError());
            Sleep(500);
            continue;
        }

        OVERLAPPED ov{};
        ov.hEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        BOOL connected = ConnectNamedPipe(hPipe, &ov);
        DWORD err = GetLastError();

        if (!connected) {
            if (err == ERROR_IO_PENDING) {
                HANDLE waits[2] = { m_stopEvent, ov.hEvent };
                DWORD waitRes = WaitForMultipleObjects(2, waits, FALSE, INFINITE);
                if (waitRes == WAIT_OBJECT_0) {
                    CancelIoEx(hPipe, &ov);
                    CloseHandle(ov.hEvent);
                    CloseHandle(hPipe);
                    break;
                }
                DWORD dummy = 0;
                connected = GetOverlappedResult(hPipe, &ov, &dummy, FALSE);
            } else if (err == ERROR_PIPE_CONNECTED) {
                connected = TRUE;
            }
        }

        CloseHandle(ov.hEvent);

        if (connected) {
            HandlePipeClient(hPipe);
        }

        DisconnectNamedPipe(hPipe);
        CloseHandle(hPipe);
    }

    if (pSD) LocalFree(pSD);
    LumenLog(L"PipeServerLoop stopped");
}

void CLumenProtocolListener::HandlePipeClient(HANDLE hPipe) {
    // Switch to synchronous read/write for this short-lived control request
    LumenRdsRequest req{};
    OVERLAPPED ovRead{};
    ovRead.hEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    DWORD bytesRead = 0;
    BOOL ok = ReadFile(hPipe, &req, sizeof(req), &bytesRead, &ovRead);
    if (!ok && GetLastError() == ERROR_IO_PENDING) {
        if (WaitForSingleObject(ovRead.hEvent, 5000) == WAIT_OBJECT_0) {
            ok = GetOverlappedResult(hPipe, &ovRead, &bytesRead, FALSE);
        } else {
            CancelIoEx(hPipe, &ovRead);
        }
    }
    CloseHandle(ovRead.hEvent);

    LumenRdsResponse resp{};
    resp.Magic = LUMEN_RDS_MAGIC;
    resp.Version = LUMEN_RDS_VERSION;
    resp.SessionId = 0xFFFFFFFF;

    if (!ok || bytesRead < sizeof(LumenRdsRequest) ||
        req.Magic != LUMEN_RDS_MAGIC || req.Version != LUMEN_RDS_VERSION) {
        resp.HResult = E_INVALIDARG;
        resp.Win32Error = ERROR_INVALID_DATA;
    } else {
        req.UserName[_countof(req.UserName) - 1] = L'\0';
        req.Domain[_countof(req.Domain) - 1] = L'\0';
        req.Password[_countof(req.Password) - 1] = L'\0';
        req.InitialProgram[_countof(req.InitialProgram) - 1] = L'\0';
        req.WorkDirectory[_countof(req.WorkDirectory) - 1] = L'\0';

        switch (static_cast<LumenRdsCommand>(req.Command)) {
        case LumenRdsCommand::Ping:
            resp.HResult = S_OK;
            break;
        case LumenRdsCommand::Connect: {
            ULONG sid = 0xFFFFFFFF;
            resp.HResult = HandleConnect(req, &sid);
            resp.SessionId = sid;
            break;
        }
        case LumenRdsCommand::Disconnect:
            resp.HResult = HandleDisconnect(req.TargetSessionId);
            resp.SessionId = req.TargetSessionId;
            break;
        default:
            resp.HResult = E_NOTIMPL;
            break;
        }
    }
    SecureZeroMemory(req.Password, sizeof(req.Password));

    OVERLAPPED ovWrite{};
    ovWrite.hEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    DWORD bytesWritten = 0;
    if (!WriteFile(hPipe, &resp, sizeof(resp), &bytesWritten, &ovWrite) &&
        GetLastError() == ERROR_IO_PENDING) {
        WaitForSingleObject(ovWrite.hEvent, 5000);
        GetOverlappedResult(hPipe, &ovWrite, &bytesWritten, FALSE);
    }
    CloseHandle(ovWrite.hEvent);
    FlushFileBuffers(hPipe);
}

HRESULT CLumenProtocolListener::HandleConnect(const LumenRdsRequest& req, ULONG* outSessionId) {
    IWRdsProtocolListenerCallback* pCallback = nullptr;
    {
        std::lock_guard<std::mutex> lock(m_callbackMutex);
        pCallback = m_pCallback;
        if (pCallback) pCallback->AddRef();
    }
    if (!pCallback) return E_UNEXPECTED;

    auto* pConn = new (std::nothrow) CLumenProtocolConnection(req, this);
    if (!pConn) {
        pCallback->Release();
        return E_OUTOFMEMORY;
    }

    WRDS_CONNECTION_SETTINGS connSettings{};
    connSettings.WRdsConnectionSettingLevel = WRDS_CONNECTION_SETTING_LEVEL_1;
    auto& s1 = connSettings.WRdsConnectionSetting.WRdsConnectionSettings1;
    s1.fInheritAutoLogon = TRUE;
    s1.fInheritInitialProgram = (req.InitialProgram[0] != L'\0') ? TRUE : FALSE;
    s1.fInheritColorDepth = TRUE;
    s1.fMaximizeShell = (req.Flags & 1) ? TRUE : FALSE;
    s1.fDisableCtrlAltDel = (req.Flags & 2) ? TRUE : FALSE;
    s1.fEnableWindowsKey = TRUE;
    s1.fMouse = TRUE;
    s1.fNoAudioPlayback = TRUE;
    s1.fRemoteConsoleAudio = FALSE;
    s1.ColorDepth = req.ColorDepth ? req.ColorDepth : 32;
    s1.ProtocolType = 2;
    s1.HRes = req.Width ? req.Width : 1920;
    s1.VRes = req.Height ? req.Height : 1080;
    s1.ClientAddressFamily = AF_INET;

    wcsncpy_s(s1.UserName, req.UserName, _TRUNCATE);
    wcsncpy_s(s1.Domain, req.Domain, _TRUNCATE);
    wcsncpy_s(s1.Password, req.Password, _TRUNCATE);
    wcsncpy_s(s1.InitialProgram, req.InitialProgram, _TRUNCATE);
    wcsncpy_s(s1.WorkDirectory, req.WorkDirectory, _TRUNCATE);
    wcsncpy_s(s1.ProtocolName, L"LumenRds", _TRUNCATE);
    wcsncpy_s(s1.ClientName, L"LumenBox", _TRUNCATE);
    wcsncpy_s(s1.ClientAddress, L"127.0.0.1", _TRUNCATE);

    IWRdsProtocolConnectionCallback* pConnCallback = nullptr;
    LumenLog(L"Calling OnConnected for user='%s\\%s'", req.Domain, req.UserName);
    HRESULT hr = pCallback->OnConnected(
        static_cast<IWRdsProtocolConnection*>(pConn),
        &connSettings,
        &pConnCallback);
    SecureZeroMemory(s1.Password, sizeof(s1.Password));
    pCallback->Release();

    if (FAILED(hr)) {
        LumenLog(L"OnConnected failed: 0x%08X", hr);
        pConn->Release();
        return hr;
    }

    if (pConnCallback) {
        pConn->SetConnectionCallback(pConnCallback);
        pConnCallback->OnReady();
        pConnCallback->Release();
    }

    ULONG sessionId = 0xFFFFFFFF;
    HRESULT readyHr = S_OK;
    if (!pConn->WaitForSessionReady(30000, &sessionId, &readyHr)) {
        LumenLog(L"WaitForSessionReady timed out");
        pConn->SignalBrokenConnection(0);
        pConn->Release();
        return HRESULT_FROM_WIN32(ERROR_TIMEOUT);
    }

    if (SUCCEEDED(readyHr) && sessionId != 0xFFFFFFFF) {
        std::lock_guard<std::mutex> lock(m_connMutex);
        if (!pConn->IsClosed()) {
            auto it = m_connections.find(sessionId);
            if (it != m_connections.end()) {
                if (it->second) it->second->Release();
                it->second = pConn;
            } else {
                m_connections.emplace(sessionId, pConn);
            }
            pConn->AddRef();
        }
    }

    *outSessionId = sessionId;
    pConn->Release();
    return readyHr;
}

HRESULT CLumenProtocolListener::HandleDisconnect(ULONG sessionId) {
    CLumenProtocolConnection* pConn = nullptr;
    {
        std::lock_guard<std::mutex> lock(m_connMutex);
        auto it = m_connections.find(sessionId);
        if (it != m_connections.end() && it->second) {
            pConn = it->second;
            pConn->AddRef();
        }
    }
    if (!pConn) return HRESULT_FROM_WIN32(ERROR_NOT_FOUND);

    pConn->SignalBrokenConnection(0);
    pConn->Release();
    return S_OK;
}
