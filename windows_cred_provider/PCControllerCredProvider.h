#pragma once

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif

#include <windows.h>
#include <credentialprovider.h>
#include <ntsecapi.h>
#include <objbase.h>
#include <shlwapi.h>
#include <strsafe.h>
#include <atomic>
#include <string>

// {E4B8A9C2-7F1D-4E63-9A5B-2C8D0F4E1B77}
static const GUID CLSID_PCControllerCredProvider =
{ 0xe4b8a9c2, 0x7f1d, 0x4e63, { 0x9a, 0x5b, 0x2c, 0x8d, 0x0f, 0x4e, 0x1b, 0x77 } };

#define PCC_CP_CLSID_STR  L"{E4B8A9C2-7F1D-4E63-9A5B-2C8D0F4E1B77}"
#define PCC_PIPE_NAME     L"\\\\.\\pipe\\PCControllerUnlock"
#define PCC_REG_KEY       L"SOFTWARE\\PCController"
#define PCC_VAULT_FILE    L"C:\\ProgramData\\PCController\\unlock_vault.bin"
#define PCC_LOG_FILE      L"C:\\ProgramData\\PCController\\credprov.log"
#define PCC_TICKET_TTL_MS 15000ULL

enum PCC_FIELD_ID
{
    PFI_TILEIMAGE = 0,
    PFI_LABEL = 1,
    PFI_STATUS = 2,
    PFI_SUBMIT = 3,
    PFI_NUM_FIELDS = 4
};

struct FIELD_STATE_PAIR
{
    CREDENTIAL_PROVIDER_FIELD_STATE cpfs;
    CREDENTIAL_PROVIDER_FIELD_INTERACTIVE_STATE cpfis;
};

static const FIELD_STATE_PAIR s_rgFieldStatePairs[PFI_NUM_FIELDS] =
{
    { CPFS_DISPLAY_IN_BOTH, CPFIS_NONE },
    { CPFS_DISPLAY_IN_BOTH, CPFIS_NONE },
    { CPFS_DISPLAY_IN_BOTH, CPFIS_NONE },
    { CPFS_DISPLAY_IN_SELECTED_TILE, CPFIS_NONE }
};

// Official Microsoft Credential Provider field type GUIDs (avoids header macro ordering issues)
static const GUID PCC_CPFG_LOGO =
{ 0x2d837775, 0xf6cd, 0x464e, { 0xa7, 0x45, 0x48, 0x2f, 0xd0, 0xb4, 0x74, 0x93 } };
static const GUID PCC_CPFG_LABEL =
{ 0x286bbff3, 0xbad4, 0x438f, { 0xb0, 0x07, 0x79, 0xb7, 0x26, 0x7c, 0x3d, 0x48 } };

static const CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR s_rgCredProvFieldDescriptors[PFI_NUM_FIELDS] =
{
    { PFI_TILEIMAGE, CPFT_TILE_IMAGE,    const_cast<LPWSTR>(L"Logo"),          PCC_CPFG_LOGO },
    { PFI_LABEL,     CPFT_LARGE_TEXT,    const_cast<LPWSTR>(L"PC Controller"), PCC_CPFG_LABEL },
    { PFI_STATUS,    CPFT_SMALL_TEXT,    const_cast<LPWSTR>(L"Status"),        GUID_NULL },
    { PFI_SUBMIT,    CPFT_SUBMIT_BUTTON, const_cast<LPWSTR>(L"Unlock"),        GUID_NULL }
};

void DllAddRef();
void DllRelease();
void CpLog(const char* fmt, ...);

class CPCCredential;

class CPCProvider : public ICredentialProvider
{
public:
    IFACEMETHODIMP_(ULONG) AddRef();
    IFACEMETHODIMP_(ULONG) Release();
    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv);

    IFACEMETHODIMP SetUsageScenario(CREDENTIAL_PROVIDER_USAGE_SCENARIO cpus, DWORD dwFlags);
    IFACEMETHODIMP SetSerialization(const CREDENTIAL_PROVIDER_CREDENTIAL_SERIALIZATION* pcpcs);
    IFACEMETHODIMP Advise(ICredentialProviderEvents* pcpe, UINT_PTR upAdviseContext);
    IFACEMETHODIMP UnAdvise();
    IFACEMETHODIMP GetFieldDescriptorCount(DWORD* pdwCount);
    IFACEMETHODIMP GetFieldDescriptorAt(DWORD dwIndex, CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR** ppcpfd);
    IFACEMETHODIMP GetCredentialCount(DWORD* pdwCount, DWORD* pdwDefault, BOOL* pbAutoLogonWithDefault);
    IFACEMETHODIMP GetCredentialAt(DWORD dwIndex, ICredentialProviderCredential** ppcpc);

    CPCProvider();
    ~CPCProvider();

    // Ticket management (thread-safe, TTL-enforced)
    bool HasPendingTicket();
    bool ConsumeTicket(std::wstring& outDomain, std::wstring& outUser, std::wstring& outPass, std::string& outTicketId);
    void SendPipeResult(const std::string& line);
    void SetStatusMessage(const wchar_t* msg);
    void GetStatusMessage(std::wstring& outMsg);
    CREDENTIAL_PROVIDER_USAGE_SCENARIO GetUsageScenario() const { return _cpus; }
    IGlobalInterfaceTable* GetGIT();

private:
    static bool IsDisabledOrUnconfigured(const char** outReason);
    static DWORD WINAPI PipeThreadProc(LPVOID param);
    void PipeLoop();
    bool ReadExactOverlapped(HANDLE hPipe, void* buf, DWORD len, OVERLAPPED& ov, HANDLE hEvent);
    bool WriteAllOverlapped(HANDLE hPipe, const void* buf, DWORD len);
    void ClearTicketLocked();
    bool IsTicketFreshLocked() const;
    void NotifyCredentialsChangedMarshaled();
    void RevokeGitCookieLocked();

    std::atomic<LONG> _cRef;
    CREDENTIAL_PROVIDER_USAGE_SCENARIO _cpus;
    IGlobalInterfaceTable* _pGIT;
    DWORD _dwPcpeCookie;
    UINT_PTR _upAdviseContext;
    CPCCredential* _pCred;

    CRITICAL_SECTION _cs;
    CRITICAL_SECTION _writeCs;
    bool _hasTicket;
    ULONGLONG _ticketTickMs;
    std::wstring _domain;
    std::wstring _username;
    std::wstring _password;
    std::string _ticketId;
    std::wstring _statusMsg;

    HANDLE _hPipeThread;
    HANDLE _hStopEvent;
    HANDLE _hActivePipe;
    std::atomic<bool> _stopping;
};

class CPCCredential : public ICredentialProviderCredential
{
public:
    IFACEMETHODIMP_(ULONG) AddRef();
    IFACEMETHODIMP_(ULONG) Release();
    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv);

    IFACEMETHODIMP Advise(ICredentialProviderCredentialEvents* pcpce);
    IFACEMETHODIMP UnAdvise();
    IFACEMETHODIMP SetSelected(BOOL* pbAutoLogon);
    IFACEMETHODIMP SetDeselected();
    IFACEMETHODIMP GetFieldState(DWORD dwFieldID, CREDENTIAL_PROVIDER_FIELD_STATE* pcpfs, CREDENTIAL_PROVIDER_FIELD_INTERACTIVE_STATE* pcpfis);
    IFACEMETHODIMP GetStringValue(DWORD dwFieldID, LPWSTR* ppwsz);
    IFACEMETHODIMP GetBitmapValue(DWORD dwFieldID, HBITMAP* phbmp);
    IFACEMETHODIMP GetCheckboxValue(DWORD dwFieldID, BOOL* pbChecked, LPWSTR* ppwszLabel);
    IFACEMETHODIMP GetSubmitButtonValue(DWORD dwFieldID, DWORD* pdwAdjacentTo);
    IFACEMETHODIMP GetComboBoxValueCount(DWORD dwFieldID, DWORD* pcItems, DWORD* pdwSelectedItem);
    IFACEMETHODIMP GetComboBoxValueAt(DWORD dwFieldID, DWORD dwItem, LPWSTR* ppwszItem);
    IFACEMETHODIMP SetStringValue(DWORD dwFieldID, LPCWSTR pwz);
    IFACEMETHODIMP SetCheckboxValue(DWORD dwFieldID, BOOL bChecked);
    IFACEMETHODIMP SetComboBoxSelectedValue(DWORD dwFieldID, DWORD dwSelectedItem);
    IFACEMETHODIMP CommandLinkClicked(DWORD dwFieldID);
    IFACEMETHODIMP GetSerialization(CREDENTIAL_PROVIDER_GET_SERIALIZATION_RESPONSE* pcpgsr, CREDENTIAL_PROVIDER_CREDENTIAL_SERIALIZATION* pcpcs, LPWSTR* ppwszOptionalStatusText, CREDENTIAL_PROVIDER_STATUS_ICON* pcpsiOptionalStatusIcon);
    IFACEMETHODIMP ReportResult(NTSTATUS ntsStatus, NTSTATUS ntsSubstatus, LPWSTR* ppwszOptionalStatusText, CREDENTIAL_PROVIDER_STATUS_ICON* pcpsiOptionalStatusIcon);

    CPCCredential(CPCProvider* pProvider);
    ~CPCCredential();

    void RefreshStatusField();

private:
    void RevokeEventsCookieLocked();

    std::atomic<LONG> _cRef;
    CPCProvider* _pProvider;
    DWORD _dwEventsCookie;
    CRITICAL_SECTION _cs;
    std::string _lastTicketId;
};
