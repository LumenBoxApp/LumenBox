#include "LumenRdsProtocol.h"

CLumenProtocolManager::CLumenProtocolManager() {
    g_moduleRefCount.fetch_add(1, std::memory_order_relaxed);
}

CLumenProtocolManager::~CLumenProtocolManager() {
    if (m_pSettings) {
        m_pSettings->Release();
        m_pSettings = nullptr;
    }
    g_moduleRefCount.fetch_sub(1, std::memory_order_relaxed);
}

IFACEMETHODIMP CLumenProtocolManager::QueryInterface(REFIID riid, void** ppvObject) {
    if (!ppvObject) return E_POINTER;
    *ppvObject = nullptr;
    if (riid == IID_IUnknown || riid == __uuidof(IWRdsProtocolManager)) {
        *ppvObject = static_cast<IWRdsProtocolManager*>(this);
        AddRef();
        return S_OK;
    }
    return E_NOINTERFACE;
}

IFACEMETHODIMP_(ULONG) CLumenProtocolManager::AddRef() {
    return static_cast<ULONG>(m_refCount.fetch_add(1, std::memory_order_relaxed) + 1);
}

IFACEMETHODIMP_(ULONG) CLumenProtocolManager::Release() {
    long count = m_refCount.fetch_sub(1, std::memory_order_acq_rel) - 1;
    if (count == 0) delete this;
    return static_cast<ULONG>(count);
}

IFACEMETHODIMP CLumenProtocolManager::Initialize(
    IWRdsProtocolSettings* pIWRdsSettings,
    PWRDS_SETTINGS /*pWRdsSettings*/) {
    LumenLog(L"IWRdsProtocolManager::Initialize");
    if (m_pSettings) {
        m_pSettings->Release();
        m_pSettings = nullptr;
    }
    if (pIWRdsSettings) {
        m_pSettings = pIWRdsSettings;
        m_pSettings->AddRef();
    }
    return S_OK;
}

IFACEMETHODIMP CLumenProtocolManager::CreateListener(
    WCHAR* wszListenerName,
    IWRdsProtocolListener** pProtocolListener) {
    LumenLog(L"IWRdsProtocolManager::CreateListener(%s)", wszListenerName ? wszListenerName : L"<null>");
    if (!pProtocolListener) return E_POINTER;
    *pProtocolListener = nullptr;

    auto* listener = new (std::nothrow) CLumenProtocolListener();
    if (!listener) return E_OUTOFMEMORY;

    *pProtocolListener = static_cast<IWRdsProtocolListener*>(listener);
    return S_OK;
}

IFACEMETHODIMP CLumenProtocolManager::NotifyServiceStateChange(
    WRDS_SERVICE_STATE* pTSServiceStateChange) {
    if (pTSServiceStateChange) {
        LumenLog(L"NotifyServiceStateChange(RcmServiceState=%d, DrainState=%d)",
            static_cast<int>(pTSServiceStateChange->RcmServiceState),
            static_cast<int>(pTSServiceStateChange->RcmDrainState));
    }
    return S_OK;
}

IFACEMETHODIMP CLumenProtocolManager::NotifySessionOfServiceStart(WRDS_SESSION_ID* SessionId) {
    if (SessionId) {
        LumenLog(L"NotifySessionOfServiceStart(SessionId=%lu)", SessionId->SessionId);
    }
    return S_OK;
}

IFACEMETHODIMP CLumenProtocolManager::NotifySessionOfServiceStop(WRDS_SESSION_ID* SessionId) {
    if (SessionId) {
        LumenLog(L"NotifySessionOfServiceStop(SessionId=%lu)", SessionId->SessionId);
    }
    return S_OK;
}

IFACEMETHODIMP CLumenProtocolManager::NotifySessionStateChange(
    WRDS_SESSION_ID* SessionId,
    ULONG EventId) {
    if (SessionId) {
        LumenLog(L"NotifySessionStateChange(SessionId=%lu, EventId=%lu)", SessionId->SessionId, EventId);
    }
    return S_OK;
}

IFACEMETHODIMP CLumenProtocolManager::NotifySettingsChange(PWRDS_SETTINGS /*pWRdsSettings*/) {
    LumenLog(L"NotifySettingsChange");
    return S_OK;
}

IFACEMETHODIMP CLumenProtocolManager::Uninitialize() {
    LumenLog(L"IWRdsProtocolManager::Uninitialize");
    if (m_pSettings) {
        m_pSettings->Release();
        m_pSettings = nullptr;
    }
    return S_OK;
}
