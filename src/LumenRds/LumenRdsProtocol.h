#pragma once

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif

#include <winsock2.h>
#include <windows.h>
#include <unknwn.h>
#include <wtsdefs.h>
#include <wtsprotocol.h>
#include <atomic>
#include <cstdint>
#include <map>
#include <mutex>
#include <string>
#include <thread>

// {7E4A8C31-9B2D-4F1E-8A5C-3D6E7F8A9B01}
static const GUID CLSID_LumenRdsProtocolManager = {
    0x7e4a8c31, 0x9b2d, 0x4f1e, { 0x8a, 0x5c, 0x3d, 0x6e, 0x7f, 0x8a, 0x9b, 0x01 }
};

static constexpr wchar_t LUMEN_RDS_CLSID_STR[] = L"{7E4A8C31-9B2D-4F1E-8A5C-3D6E7F8A9B01}";
static constexpr wchar_t LUMEN_RDS_PIPE_NAME[] = L"\\\\.\\pipe\\LumenRdsControl";
static constexpr uint32_t LUMEN_RDS_MAGIC = 0x4C524453; // 'LRDS'
static constexpr uint32_t LUMEN_RDS_VERSION = 1;

enum class LumenRdsCommand : uint32_t {
    Ping = 0,
    Connect = 1,
    Disconnect = 2,
};

#pragma pack(push, 1)
struct LumenRdsRequest {
    uint32_t Magic;
    uint32_t Version;
    uint32_t Command;
    uint32_t TargetSessionId; // 0xFFFFFFFF = new session
    uint16_t Width;
    uint16_t Height;
    uint16_t ColorDepth;
    uint16_t Flags; // bit 0: MaximizeShell, bit 1: DisableCtrlAltDel
    wchar_t UserName[256];
    wchar_t Domain[256];
    wchar_t Password[256];
    wchar_t InitialProgram[260];
    wchar_t WorkDirectory[260];
};

struct LumenRdsResponse {
    uint32_t Magic;
    uint32_t Version;
    int32_t HResult;
    uint32_t SessionId;
    uint32_t Win32Error;
};
#pragma pack(pop)

// Global module refcount for DllCanUnloadNow
extern std::atomic<long> g_moduleRefCount;
extern HMODULE g_hModule;

void LumenLog(const wchar_t* fmt, ...);

class CLumenProtocolConnection;

class CLumenProtocolListener final : public IWRdsProtocolListener {
public:
    CLumenProtocolListener();
    ~CLumenProtocolListener();

    // IUnknown
    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppvObject) override;
    IFACEMETHODIMP_(ULONG) AddRef() override;
    IFACEMETHODIMP_(ULONG) Release() override;

    // IWRdsProtocolListener
    IFACEMETHODIMP GetSettings(
        WRDS_LISTENER_SETTING_LEVEL WRdsListenerSettingLevel,
        PWRDS_LISTENER_SETTINGS pWRdsListenerSettings) override;

    IFACEMETHODIMP StartListen(
        IWRdsProtocolListenerCallback* pCallback) override;

    IFACEMETHODIMP StopListen() override;

    void UnregisterConnection(ULONG sessionId);

private:
    void PipeServerLoop();
    void HandlePipeClient(HANDLE hPipe);
    HRESULT HandleConnect(const LumenRdsRequest& req, ULONG* outSessionId);
    HRESULT HandleDisconnect(ULONG sessionId);

    std::atomic<long> m_refCount{ 1 };
    std::mutex m_callbackMutex;
    IWRdsProtocolListenerCallback* m_pCallback = nullptr;

    std::atomic<bool> m_stopRequested{ false };
    HANDLE m_stopEvent = nullptr;
    std::thread m_pipeThread;

    std::mutex m_connMutex;
    std::map<ULONG, CLumenProtocolConnection*> m_connections;
};

class CLumenProtocolManager final : public IWRdsProtocolManager {
public:
    CLumenProtocolManager();
    ~CLumenProtocolManager();

    // IUnknown
    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppvObject) override;
    IFACEMETHODIMP_(ULONG) AddRef() override;
    IFACEMETHODIMP_(ULONG) Release() override;

    // IWRdsProtocolManager
    IFACEMETHODIMP Initialize(
        IWRdsProtocolSettings* pIWRdsSettings,
        PWRDS_SETTINGS pWRdsSettings) override;

    IFACEMETHODIMP CreateListener(
        WCHAR* wszListenerName,
        IWRdsProtocolListener** pProtocolListener) override;

    IFACEMETHODIMP NotifyServiceStateChange(
        WRDS_SERVICE_STATE* pTSServiceStateChange) override;

    IFACEMETHODIMP NotifySessionOfServiceStart(
        WRDS_SESSION_ID* SessionId) override;

    IFACEMETHODIMP NotifySessionOfServiceStop(
        WRDS_SESSION_ID* SessionId) override;

    IFACEMETHODIMP NotifySessionStateChange(
        WRDS_SESSION_ID* SessionId,
        ULONG EventId) override;

    IFACEMETHODIMP NotifySettingsChange(
        PWRDS_SETTINGS pWRdsSettings) override;

    IFACEMETHODIMP Uninitialize() override;

private:
    std::atomic<long> m_refCount{ 1 };
    IWRdsProtocolSettings* m_pSettings = nullptr;
};

class CLumenProtocolConnection final
    : public IWRdsProtocolConnection
    , public IWRdsWddmIddProps {
public:
    explicit CLumenProtocolConnection(
        const LumenRdsRequest& req,
        CLumenProtocolListener* listener);
    ~CLumenProtocolConnection();

    // IUnknown
    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppvObject) override;
    IFACEMETHODIMP_(ULONG) AddRef() override;
    IFACEMETHODIMP_(ULONG) Release() override;

    // IWRdsProtocolConnection
    IFACEMETHODIMP GetLogonErrorRedirector(
        IWRdsProtocolLogonErrorRedirector** ppLogonErrorRedir) override;
    IFACEMETHODIMP AcceptConnection() override;
    IFACEMETHODIMP GetClientData(WRDS_CLIENT_DATA* pClientData) override;
    IFACEMETHODIMP GetClientMonitorData(UINT* pNumMonitors, UINT* pPrimaryMonitor) override;
    IFACEMETHODIMP GetUserCredentials(WRDS_USER_CREDENTIAL* pUserCreds) override;
    IFACEMETHODIMP GetLicenseConnection(
        IWRdsProtocolLicenseConnection** ppLicenseConnection) override;
    IFACEMETHODIMP AuthenticateClientToSession(WRDS_SESSION_ID* SessionId) override;
    IFACEMETHODIMP NotifySessionId(
        WRDS_SESSION_ID* SessionId,
        HANDLE_PTR SessionHandle) override;
    IFACEMETHODIMP GetInputHandles(
        HANDLE_PTR* pKeyboardHandle,
        HANDLE_PTR* pMouseHandle,
        HANDLE_PTR* pBeepHandle) override;
    IFACEMETHODIMP GetVideoHandle(HANDLE_PTR* pVideoHandle) override;
    IFACEMETHODIMP ConnectNotify(ULONG SessionId) override;
    IFACEMETHODIMP IsUserAllowedToLogon(
        ULONG SessionId,
        HANDLE_PTR UserToken,
        WCHAR* pDomainName,
        WCHAR* pUserName) override;
    IFACEMETHODIMP SessionArbitrationEnumeration(
        HANDLE_PTR hUserToken,
        BOOL bSingleSessionPerUserEnabled,
        ULONG* pSessionIdArray,
        ULONG* pdwSessionIdentifierCount) override;
    IFACEMETHODIMP LogonNotify(
        HANDLE_PTR hClientToken,
        WCHAR* wszUserName,
        WCHAR* wszDomainName,
        WRDS_SESSION_ID* SessionId,
        PWRDS_CONNECTION_SETTINGS pWRdsConnectionSettings) override;
    IFACEMETHODIMP PreDisconnect(ULONG DisconnectReason) override;
    IFACEMETHODIMP DisconnectNotify() override;
    IFACEMETHODIMP Close() override;
    IFACEMETHODIMP GetProtocolStatus(WRDS_PROTOCOL_STATUS* pProtocolStatus) override;
    IFACEMETHODIMP GetLastInputTime(ULONG64* pLastInputTime) override;
    IFACEMETHODIMP SetErrorInfo(ULONG ulError) override;
    IFACEMETHODIMP CreateVirtualChannel(
        CHAR* szEndpointName,
        BOOL bStatic,
        ULONG RequestedPriority,
        ULONG_PTR* phChannel) override;
    IFACEMETHODIMP QueryProperty(
        GUID QueryType,
        ULONG ulNumEntriesIn,
        ULONG ulNumEntriesOut,
        PWRDS_PROPERTY_VALUE pPropertyEntriesIn,
        PWRDS_PROPERTY_VALUE pPropertyEntriesOut) override;
    IFACEMETHODIMP GetShadowConnection(
        IWRdsProtocolShadowConnection** ppShadowConnection) override;
    IFACEMETHODIMP NotifyCommandProcessCreated(ULONG SessionId) override;

    // IWRdsWddmIddProps
    IFACEMETHODIMP GetHardwareId(
        WCHAR* pDisplayDriverHardwareId,
        DWORD Count) override;
    IFACEMETHODIMP OnDriverLoad(
        ULONG SessionId,
        HANDLE_PTR DriverHandle) override;
    IFACEMETHODIMP OnDriverUnload(ULONG SessionId) override;
    IFACEMETHODIMP EnableWddmIdd(BOOL Enabled) override;

    void SetConnectionCallback(IWRdsProtocolConnectionCallback* pCallback);
    void SignalBrokenConnection(ULONG reason = 0);
    bool WaitForSessionReady(DWORD timeoutMs, ULONG* outSessionId, HRESULT* outError);
    bool IsClosed() const { return m_closed.load(std::memory_order_acquire); }

private:
    std::atomic<long> m_refCount{ 1 };
    LumenRdsRequest m_req{};
    CLumenProtocolListener* m_pListener = nullptr;

    std::mutex m_cbMutex;
    IWRdsProtocolConnectionCallback* m_pCallback = nullptr;

    HANDLE m_readyEvent = nullptr;
    std::atomic<ULONG> m_sessionId{ 0xFFFFFFFF };
    std::atomic<HRESULT> m_errorHr{ S_OK };
    std::atomic<bool> m_closed{ false };
    bool m_wddmIddEnabled = false;
};
