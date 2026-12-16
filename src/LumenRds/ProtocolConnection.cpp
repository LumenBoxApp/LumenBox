#include "LumenRdsProtocol.h"

CLumenProtocolConnection::CLumenProtocolConnection(
    const LumenRdsRequest& req,
    CLumenProtocolListener* listener)
    : m_req(req)
    , m_pListener(listener) {
    g_moduleRefCount.fetch_add(1, std::memory_order_relaxed);
    if (m_pListener) m_pListener->AddRef();
    m_readyEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
}

CLumenProtocolConnection::~CLumenProtocolConnection() {
    SecureZeroMemory(m_req.Password, sizeof(m_req.Password));
    if (m_readyEvent) {
        CloseHandle(m_readyEvent);
        m_readyEvent = nullptr;
    }
    {
        std::lock_guard<std::mutex> lock(m_cbMutex);
        if (m_pCallback) {
            m_pCallback->Release();
            m_pCallback = nullptr;
        }
    }
    if (m_pListener) {
        m_pListener->Release();
        m_pListener = nullptr;
    }
    g_moduleRefCount.fetch_sub(1, std::memory_order_relaxed);
}

IFACEMETHODIMP CLumenProtocolConnection::QueryInterface(REFIID riid, void** ppvObject) {
    if (!ppvObject) return E_POINTER;
    *ppvObject = nullptr;
    if (riid == IID_IUnknown || riid == __uuidof(IWRdsProtocolConnection)) {
        *ppvObject = static_cast<IWRdsProtocolConnection*>(this);
        AddRef();
        return S_OK;
    }
    if (riid == __uuidof(IWRdsWddmIddProps)) {
        *ppvObject = static_cast<IWRdsWddmIddProps*>(this);
        AddRef();
        return S_OK;
    }
    return E_NOINTERFACE;
}

IFACEMETHODIMP_(ULONG) CLumenProtocolConnection::AddRef() {
    return static_cast<ULONG>(m_refCount.fetch_add(1, std::memory_order_relaxed) + 1);
}

IFACEMETHODIMP_(ULONG) CLumenProtocolConnection::Release() {
    long count = m_refCount.fetch_sub(1, std::memory_order_acq_rel) - 1;
    if (count == 0) delete this;
    return static_cast<ULONG>(count);
}

void CLumenProtocolConnection::SetConnectionCallback(IWRdsProtocolConnectionCallback* pCallback) {
    std::lock_guard<std::mutex> lock(m_cbMutex);
    if (m_pCallback) {
        m_pCallback->Release();
        m_pCallback = nullptr;
    }
    if (pCallback) {
        m_pCallback = pCallback;
        m_pCallback->AddRef();
    }
}

void CLumenProtocolConnection::SignalBrokenConnection(ULONG reason) {
    IWRdsProtocolConnectionCallback* cb = nullptr;
    {
        std::lock_guard<std::mutex> lock(m_cbMutex);
        cb = m_pCallback;
        if (cb) cb->AddRef();
    }
    if (cb) {
        cb->BrokenConnection(reason, 0);
        cb->Release();
    }
}

bool CLumenProtocolConnection::WaitForSessionReady(
    DWORD timeoutMs,
    ULONG* outSessionId,
    HRESULT* outError) {
    if (!m_readyEvent) return false;
    DWORD w = WaitForSingleObject(m_readyEvent, timeoutMs);
    if (w != WAIT_OBJECT_0) return false;
    if (outSessionId) *outSessionId = m_sessionId.load(std::memory_order_acquire);
    if (outError) *outError = m_errorHr.load(std::memory_order_acquire);
    return true;
}

IFACEMETHODIMP CLumenProtocolConnection::GetLogonErrorRedirector(
    IWRdsProtocolLogonErrorRedirector** ppLogonErrorRedir) {
    if (!ppLogonErrorRedir) return E_POINTER;
    *ppLogonErrorRedir = nullptr;
    return E_NOTIMPL;
}

IFACEMETHODIMP CLumenProtocolConnection::AcceptConnection() {
    LumenLog(L"AcceptConnection");
    return S_OK;
}

IFACEMETHODIMP CLumenProtocolConnection::GetClientData(WRDS_CLIENT_DATA* pClientData) {
    LumenLog(L"GetClientData");
    if (!pClientData) return E_POINTER;
    ZeroMemory(pClientData, sizeof(*pClientData));

    pClientData->fDisableCtrlAltDel = (m_req.Flags & 2) ? TRUE : FALSE;
    pClientData->fEnableWindowsKey = TRUE;
    pClientData->fInheritAutoLogon = TRUE;
    pClientData->fPromptForPassword = FALSE;
    pClientData->fUsingSavedCreds = FALSE;

    wcsncpy_s(pClientData->Domain, m_req.Domain, _TRUNCATE);
    wcsncpy_s(pClientData->UserName, m_req.UserName, _TRUNCATE);
    wcsncpy_s(pClientData->Password, m_req.Password, _TRUNCATE);

    pClientData->fInheritInitialProgram = (m_req.InitialProgram[0] != L'\0') ? TRUE : FALSE;
    wcsncpy_s(pClientData->InitialProgram, m_req.InitialProgram, _TRUNCATE);
    wcsncpy_s(pClientData->WorkDirectory, m_req.WorkDirectory, _TRUNCATE);
    pClientData->fMaximizeShell = (m_req.Flags & 1) ? TRUE : FALSE;

    wcsncpy_s(pClientData->ProtocolName, L"LumenRds", _TRUNCATE);
    pClientData->ProtocolType = 2;

    pClientData->fInheritColorDepth = TRUE;
    pClientData->HRes = m_req.Width ? m_req.Width : 1920;
    pClientData->VRes = m_req.Height ? m_req.Height : 1080;
    pClientData->ColorDepth = m_req.ColorDepth ? m_req.ColorDepth : 32;
    pClientData->fMouse = TRUE;
    pClientData->fNoAudioPlayback = TRUE;
    pClientData->fRemoteConsoleAudio = FALSE;

    wcsncpy_s(pClientData->ClientName, L"LumenBox", _TRUNCATE);
    wcsncpy_s(pClientData->ClientAddress, L"127.0.0.1", _TRUNCATE);
    pClientData->ClientAddressFamily = AF_INET;

    return S_OK;
}

IFACEMETHODIMP CLumenProtocolConnection::GetClientMonitorData(
    UINT* pNumMonitors,
    UINT* pPrimaryMonitor) {
    if (!pNumMonitors || !pPrimaryMonitor) return E_POINTER;
    *pNumMonitors = 1;
    *pPrimaryMonitor = 0;
    return S_OK;
}

IFACEMETHODIMP CLumenProtocolConnection::GetUserCredentials(WRDS_USER_CREDENTIAL* pUserCreds) {
    LumenLog(L"GetUserCredentials");
    if (!pUserCreds) return E_POINTER;
    ZeroMemory(pUserCreds, sizeof(*pUserCreds));
    wcsncpy_s(pUserCreds->UserName, m_req.UserName, _TRUNCATE);
    wcsncpy_s(pUserCreds->Domain, m_req.Domain, _TRUNCATE);
    wcsncpy_s(pUserCreds->Password, m_req.Password, _TRUNCATE);
    return S_OK;
}

IFACEMETHODIMP CLumenProtocolConnection::GetLicenseConnection(
    IWRdsProtocolLicenseConnection** ppLicenseConnection) {
    if (!ppLicenseConnection) return E_POINTER;
    *ppLicenseConnection = nullptr;
    return E_NOTIMPL;
}

IFACEMETHODIMP CLumenProtocolConnection::AuthenticateClientToSession(WRDS_SESSION_ID* SessionId) {
    if (!SessionId) return E_POINTER;
    if (m_req.TargetSessionId != 0xFFFFFFFF) {
        SessionId->SessionId = m_req.TargetSessionId;
        SessionId->SessionUniqueGuid = GUID_NULL;
        LumenLog(L"AuthenticateClientToSession -> target %lu", m_req.TargetSessionId);
        return S_OK;
    }
    SessionId->SessionId = 0xFFFFFFFF;
    SessionId->SessionUniqueGuid = GUID_NULL;
    return E_NOTIMPL;
}

IFACEMETHODIMP CLumenProtocolConnection::NotifySessionId(
    WRDS_SESSION_ID* SessionId,
    HANDLE_PTR /*SessionHandle*/) {
    if (SessionId) {
        LumenLog(L"NotifySessionId(%lu)", SessionId->SessionId);
        m_sessionId.store(SessionId->SessionId, std::memory_order_release);
    }
    return S_OK;
}

IFACEMETHODIMP CLumenProtocolConnection::GetInputHandles(
    HANDLE_PTR* pKeyboardHandle,
    HANDLE_PTR* pMouseHandle,
    HANDLE_PTR* pBeepHandle) {
    if (pKeyboardHandle) *pKeyboardHandle = 0;
    if (pMouseHandle) *pMouseHandle = 0;
    if (pBeepHandle) *pBeepHandle = 0;
    return S_OK;
}

IFACEMETHODIMP CLumenProtocolConnection::GetVideoHandle(HANDLE_PTR* pVideoHandle) {
    if (pVideoHandle) *pVideoHandle = 0;
    return E_NOTIMPL;
}

IFACEMETHODIMP CLumenProtocolConnection::ConnectNotify(ULONG SessionId) {
    LumenLog(L"ConnectNotify(%lu)", SessionId);
    m_sessionId.store(SessionId, std::memory_order_release);
    return S_OK;
}

IFACEMETHODIMP CLumenProtocolConnection::IsUserAllowedToLogon(
    ULONG SessionId,
    HANDLE_PTR /*UserToken*/,
    WCHAR* pDomainName,
    WCHAR* pUserName) {
    LumenLog(L"IsUserAllowedToLogon(SessionId=%lu, User=%s\\%s)",
        SessionId,
        pDomainName ? pDomainName : L"",
        pUserName ? pUserName : L"");
    return S_OK;
}

IFACEMETHODIMP CLumenProtocolConnection::SessionArbitrationEnumeration(
    HANDLE_PTR /*hUserToken*/,
    BOOL /*bSingleSessionPerUserEnabled*/,
    ULONG* /*pSessionIdArray*/,
    ULONG* pdwSessionIdentifierCount) {
    if (!pdwSessionIdentifierCount) return E_POINTER;
    *pdwSessionIdentifierCount = 0;
    return S_OK;
}

IFACEMETHODIMP CLumenProtocolConnection::LogonNotify(
    HANDLE_PTR /*hClientToken*/,
    WCHAR* wszUserName,
    WCHAR* wszDomainName,
    WRDS_SESSION_ID* SessionId,
    PWRDS_CONNECTION_SETTINGS /*pWRdsConnectionSettings*/) {
    if (SessionId) {
        LumenLog(L"LogonNotify(SessionId=%lu, User=%s\\%s)",
            SessionId->SessionId,
            wszDomainName ? wszDomainName : L"",
            wszUserName ? wszUserName : L"");
        m_sessionId.store(SessionId->SessionId, std::memory_order_release);
    }
    m_errorHr.store(S_OK, std::memory_order_release);
    if (m_readyEvent) SetEvent(m_readyEvent);
    return S_OK;
}

IFACEMETHODIMP CLumenProtocolConnection::PreDisconnect(ULONG DisconnectReason) {
    LumenLog(L"PreDisconnect(reason=%lu)", DisconnectReason);
    return S_OK;
}

IFACEMETHODIMP CLumenProtocolConnection::DisconnectNotify() {
    LumenLog(L"DisconnectNotify");
    return S_OK;
}

IFACEMETHODIMP CLumenProtocolConnection::Close() {
    m_closed.store(true, std::memory_order_release);
    ULONG sid = m_sessionId.load(std::memory_order_acquire);
    LumenLog(L"Close(SessionId=%lu)", sid);
    if (m_pListener && sid != 0xFFFFFFFF) {
        m_pListener->UnregisterConnection(sid);
    }
    {
        std::lock_guard<std::mutex> lock(m_cbMutex);
        if (m_pCallback) {
            m_pCallback->Release();
            m_pCallback = nullptr;
        }
    }
    if (m_readyEvent) SetEvent(m_readyEvent);
    return S_OK;
}

IFACEMETHODIMP CLumenProtocolConnection::GetProtocolStatus(WRDS_PROTOCOL_STATUS* pProtocolStatus) {
    if (!pProtocolStatus) return E_POINTER;
    ZeroMemory(pProtocolStatus, sizeof(*pProtocolStatus));
    return S_OK;
}

IFACEMETHODIMP CLumenProtocolConnection::GetLastInputTime(ULONG64* pLastInputTime) {
    if (!pLastInputTime) return E_POINTER;
    *pLastInputTime = 0;
    return S_OK;
}

IFACEMETHODIMP CLumenProtocolConnection::SetErrorInfo(ULONG ulError) {
    LumenLog(L"SetErrorInfo(0x%08X)", ulError);
    if (ulError != 0) {
        m_errorHr.store(HRESULT_FROM_WIN32(ulError), std::memory_order_release);
        if (m_readyEvent) SetEvent(m_readyEvent);
    }
    return S_OK;
}

IFACEMETHODIMP CLumenProtocolConnection::CreateVirtualChannel(
    CHAR* /*szEndpointName*/,
    BOOL /*bStatic*/,
    ULONG /*RequestedPriority*/,
    ULONG_PTR* phChannel) {
    if (phChannel) *phChannel = 0;
    return E_NOTIMPL;
}

IFACEMETHODIMP CLumenProtocolConnection::QueryProperty(
    GUID QueryType,
    ULONG /*ulNumEntriesIn*/,
    ULONG ulNumEntriesOut,
    PWRDS_PROPERTY_VALUE /*pPropertyEntriesIn*/,
    PWRDS_PROPERTY_VALUE pPropertyEntriesOut) {
    if (QueryType == PROPERTY_TYPE_GET_FAST_RECONNECT &&
        ulNumEntriesOut >= 1 && pPropertyEntriesOut) {
        pPropertyEntriesOut[0].Type = WRDS_VALUE_TYPE_ULONG;
        pPropertyEntriesOut[0].u.ulVal = 0;
        return S_OK;
    }
    return E_NOTIMPL;
}

IFACEMETHODIMP CLumenProtocolConnection::GetShadowConnection(
    IWRdsProtocolShadowConnection** ppShadowConnection) {
    if (!ppShadowConnection) return E_POINTER;
    *ppShadowConnection = nullptr;
    return E_NOTIMPL;
}

IFACEMETHODIMP CLumenProtocolConnection::NotifyCommandProcessCreated(ULONG SessionId) {
    LumenLog(L"NotifyCommandProcessCreated(SessionId=%lu)", SessionId);
    return S_OK;
}

// IWRdsWddmIddProps
IFACEMETHODIMP CLumenProtocolConnection::GetHardwareId(
    WCHAR* pDisplayDriverHardwareId,
    DWORD Count) {
    LumenLog(L"IWRdsWddmIddProps::GetHardwareId(Count=%lu)", Count);
    if (!pDisplayDriverHardwareId || Count == 0) return E_INVALIDARG;
    pDisplayDriverHardwareId[0] = L'\0';
    return E_NOTIMPL;
}

IFACEMETHODIMP CLumenProtocolConnection::OnDriverLoad(
    ULONG SessionId,
    HANDLE_PTR /*DriverHandle*/) {
    LumenLog(L"IWRdsWddmIddProps::OnDriverLoad(SessionId=%lu)", SessionId);
    return S_OK;
}

IFACEMETHODIMP CLumenProtocolConnection::OnDriverUnload(ULONG SessionId) {
    LumenLog(L"IWRdsWddmIddProps::OnDriverUnload(SessionId=%lu)", SessionId);
    return S_OK;
}

IFACEMETHODIMP CLumenProtocolConnection::EnableWddmIdd(BOOL Enabled) {
    LumenLog(L"IWRdsWddmIddProps::EnableWddmIdd(%d)", Enabled ? 1 : 0);
    m_wddmIddEnabled = (Enabled != FALSE);
    return S_OK;
}
