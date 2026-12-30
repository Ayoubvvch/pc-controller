#include "PCControllerCredProvider.h"
#include <new>
#include <vector>
#include <stdio.h>
#include <stdarg.h>

static std::atomic<LONG> g_cRef(0);
static HINSTANCE g_hInst = nullptr;
static CRITICAL_SECTION g_logCs;
static bool g_logCsInit = false;

void DllAddRef() { ++g_cRef; }
void DllRelease() { --g_cRef; }

void CpLog(const char* fmt, ...)
{
    if (!g_logCsInit || !fmt) return;
    char msg[512] = { 0 };
    va_list args;
    va_start(args, fmt);
    _vsnprintf_s(msg, sizeof(msg), _TRUNCATE, fmt, args);
    va_end(args);

    SYSTEMTIME st = {};
    GetLocalTime(&st);
    char line[600] = { 0 };
    int len = _snprintf_s(line, sizeof(line), _TRUNCATE,
        "%04d-%02d-%02d [%02d:%02d:%02d.%03d] [P%lu/T%lu] %s\r\n",
        st.wYear, st.wMonth, st.wDay,
        st.wHour, st.wMinute, st.wSecond, st.wMilliseconds,
        GetCurrentProcessId(), GetCurrentThreadId(), msg);
    if (len <= 0) return;

    EnterCriticalSection(&g_logCs);
    HANDLE hFile = CreateFileW(
        PCC_LOG_FILE,
        FILE_APPEND_DATA,
        FILE_SHARE_READ | FILE_SHARE_WRITE,
        nullptr,
        OPEN_ALWAYS,
        FILE_ATTRIBUTE_NORMAL,
        nullptr);
    if (hFile != INVALID_HANDLE_VALUE)
    {
        LARGE_INTEGER sz = {};
        if (GetFileSizeEx(hFile, &sz) && sz.QuadPart > 262144)
        {
            SetFilePointer(hFile, 0, nullptr, FILE_BEGIN);
            SetEndOfFile(hFile);
        }
        DWORD wr = 0;
        WriteFile(hFile, line, static_cast<DWORD>(len), &wr, nullptr);
        CloseHandle(hFile);
    }
    LeaveCriticalSection(&g_logCs);
}

static void WipeWString(std::wstring& s)
{
    if (!s.empty())
    {
        SecureZeroMemory(&s[0], s.size() * sizeof(wchar_t));
        s.clear();
    }
}

static HRESULT AllocCoTaskStr(const wchar_t* src, LPWSTR* ppwsz)
{
    if (!ppwsz) return E_POINTER;
    *ppwsz = nullptr;
    if (!src) src = L"";
    return SHStrDupW(src, ppwsz);
}

static void CopyUnicodeStringToBuf(
    BYTE* base,
    size_t& offset,
    const std::wstring& str,
    UNICODE_STRING& outUs)
{
    const size_t byteLen = str.size() * sizeof(wchar_t);
    const size_t allocLen = byteLen + sizeof(wchar_t); // null-terminated per official Microsoft sample
    outUs.Length = static_cast<USHORT>(byteLen);
    outUs.MaximumLength = static_cast<USHORT>(allocLen);
    if (byteLen > 0)
    {
        memcpy(base + offset, str.data(), byteLen);
    }
    base[offset + byteLen] = 0;
    base[offset + byteLen + 1] = 0;
    outUs.Buffer = reinterpret_cast<PWSTR>(offset); // relative offset per CredProvider contract
    offset += allocLen;
}

static HRESULT RetrieveNegotiateAuthPackage(ULONG* pulAuthPackage)
{
    if (!pulAuthPackage) return E_POINTER;
    *pulAuthPackage = 0;
    HANDLE hLsa = nullptr;
    NTSTATUS status = LsaConnectUntrusted(&hLsa);
    if (status != 0 || !hLsa) return HRESULT_FROM_NT(status ? status : 0xC0000001L);

    LSA_STRING name;
    char pkg[] = "Negotiate";
    name.Buffer = pkg;
    name.Length = static_cast<USHORT>(sizeof(pkg) - 1);
    name.MaximumLength = static_cast<USHORT>(sizeof(pkg));

    status = LsaLookupAuthenticationPackage(hLsa, &name, pulAuthPackage);
    LsaDeregisterLogonProcess(hLsa);
    return (status == 0) ? S_OK : HRESULT_FROM_NT(status);
}

static HRESULT PackKerbUnlockLogon(
    bool isUnlockScenario,
    const std::wstring& domain,
    const std::wstring& user,
    const std::wstring& pass,
    BYTE** ppBuf,
    DWORD* pdwSize)
{
    if (!ppBuf || !pdwSize) return E_POINTER;
    *ppBuf = nullptr;
    *pdwSize = 0;

    if (domain.size() > 255 || user.size() > 255 || pass.size() > 512)
        return HRESULT_FROM_WIN32(ERROR_INVALID_PARAMETER);

    const size_t headerSize = sizeof(KERB_INTERACTIVE_UNLOCK_LOGON);
    const size_t domBytes = (domain.size() + 1) * sizeof(wchar_t);
    const size_t usrBytes = (user.size() + 1) * sizeof(wchar_t);
    const size_t pwdBytes = (pass.size() + 1) * sizeof(wchar_t);
    const size_t totalSize = headerSize + domBytes + usrBytes + pwdBytes;

    BYTE* buf = static_cast<BYTE*>(CoTaskMemAlloc(totalSize));
    if (!buf) return E_OUTOFMEMORY;
    SecureZeroMemory(buf, totalSize);

    auto* pUnlock = reinterpret_cast<KERB_INTERACTIVE_UNLOCK_LOGON*>(buf);
    pUnlock->Logon.MessageType = isUnlockScenario ? KerbWorkstationUnlockLogon : KerbInteractiveLogon;

    size_t offset = headerSize;
    CopyUnicodeStringToBuf(buf, offset, domain, pUnlock->Logon.LogonDomainName);
    CopyUnicodeStringToBuf(buf, offset, user, pUnlock->Logon.UserName);
    CopyUnicodeStringToBuf(buf, offset, pass, pUnlock->Logon.Password);

    *ppBuf = buf;
    *pdwSize = static_cast<DWORD>(totalSize);
    return S_OK;
}

static const char* ScenarioName(CREDENTIAL_PROVIDER_USAGE_SCENARIO s)
{
    if (s == CPUS_UNLOCK_WORKSTATION) return "unlock";
    if (s == CPUS_LOGON) return "logon";
    if (s == CPUS_CHANGE_PASSWORD) return "changepw";
    if (s == CPUS_CREDUI) return "credui";
    return "other";
}

// ============================================================
// CPCProvider (COM Apartment-Safe via IGlobalInterfaceTable)
// ============================================================

CPCProvider::CPCProvider()
    : _cRef(1),
      _cpus(CPUS_INVALID),
      _pGIT(nullptr),
      _dwPcpeCookie(0),
      _upAdviseContext(0),
      _pCred(nullptr),
      _hasTicket(false),
      _ticketTickMs(0),
      _statusMsg(L"Tap Unlock on your paired phone"),
      _hPipeThread(nullptr),
      _hStopEvent(nullptr),
      _hActivePipe(INVALID_HANDLE_VALUE),
      _stopping(false)
{
    InitializeCriticalSection(&_cs);
    InitializeCriticalSection(&_writeCs);
    _hStopEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    HRESULT hr = CoCreateInstance(CLSID_StdGlobalInterfaceTable, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&_pGIT));
    if (FAILED(hr))
    {
        _pGIT = nullptr;
        CpLog("WARN: CoCreateInstance(GIT) failed hr=0x%08lX", static_cast<unsigned long>(hr));
    }
    DllAddRef();
}

CPCProvider::~CPCProvider()
{
    UnAdvise();
    EnterCriticalSection(&_cs);
    ClearTicketLocked();
    if (_pCred)
    {
        _pCred->Release();
        _pCred = nullptr;
    }
    LeaveCriticalSection(&_cs);

    if (_pGIT)
    {
        _pGIT->Release();
        _pGIT = nullptr;
    }
    if (_hStopEvent)
    {
        CloseHandle(_hStopEvent);
        _hStopEvent = nullptr;
    }
    DeleteCriticalSection(&_writeCs);
    DeleteCriticalSection(&_cs);
    DllRelease();
}

IGlobalInterfaceTable* CPCProvider::GetGIT()
{
    return _pGIT;
}

void CPCProvider::ClearTicketLocked()
{
    _hasTicket = false;
    _ticketTickMs = 0;
    WipeWString(_domain);
    WipeWString(_username);
    WipeWString(_password);
    _ticketId.clear();
}

bool CPCProvider::IsTicketFreshLocked() const
{
    if (!_hasTicket) return false;
    ULONGLONG age = GetTickCount64() - _ticketTickMs;
    return age <= PCC_TICKET_TTL_MS;
}

void CPCProvider::RevokeGitCookieLocked()
{
    DWORD cookie = _dwPcpeCookie;
    _dwPcpeCookie = 0;
    _upAdviseContext = 0;
    if (cookie != 0 && _pGIT)
    {
        _pGIT->RevokeInterfaceFromGlobal(cookie);
    }
}

bool CPCProvider::IsDisabledOrUnconfigured(const char** outReason)
{
    if (outReason) *outReason = "";

    // 1. Always disabled in Safe Mode
    if (GetSystemMetrics(SM_CLEANBOOT) != 0)
    {
        if (outReason) *outReason = "safe_mode";
        return true;
    }

    // 2. Fail-closed opt-in: registry value MUST explicitly exist and equal 0
    HKEY hKey = nullptr;
    LSTATUS openSt = RegOpenKeyExW(HKEY_LOCAL_MACHINE, PCC_REG_KEY, 0, KEY_READ | KEY_WOW64_64KEY, &hKey);
    if (openSt != ERROR_SUCCESS)
    {
        if (outReason) *outReason = "reg_key_missing";
        return true;
    }

    DWORD val = 1; // fail-closed default!
    DWORD cb = sizeof(val);
    DWORD type = 0;
    LSTATUS qSt = RegQueryValueExW(hKey, L"DisableCredentialProvider", nullptr, &type, reinterpret_cast<LPBYTE>(&val), &cb);
    RegCloseKey(hKey);
    if (qSt != ERROR_SUCCESS || type != REG_DWORD || val != 0)
    {
        if (outReason) *outReason = "disabled_by_policy_or_default";
        return true;
    }

    // 3. Never hook LogonUI if the DPAPI password vault has not been configured yet
    DWORD attr = GetFileAttributesW(PCC_VAULT_FILE);
    if (attr == INVALID_FILE_ATTRIBUTES || (attr & FILE_ATTRIBUTE_DIRECTORY) != 0)
    {
        if (outReason) *outReason = "vault_not_configured";
        return true;
    }

    return false;
}

IFACEMETHODIMP_(ULONG) CPCProvider::AddRef()
{
    return static_cast<ULONG>(++_cRef);
}

IFACEMETHODIMP_(ULONG) CPCProvider::Release()
{
    LONG ref = --_cRef;
    if (ref == 0) delete this;
    return static_cast<ULONG>(ref);
}

IFACEMETHODIMP CPCProvider::QueryInterface(REFIID riid, void** ppv)
{
    if (!ppv) return E_POINTER;
    *ppv = nullptr;
    if (IsEqualIID(riid, IID_IUnknown) || IsEqualIID(riid, IID_ICredentialProvider))
    {
        *ppv = static_cast<ICredentialProvider*>(this);
        AddRef();
        return S_OK;
    }
    return E_NOINTERFACE;
}

IFACEMETHODIMP CPCProvider::SetUsageScenario(CREDENTIAL_PROVIDER_USAGE_SCENARIO cpus, DWORD /*dwFlags*/)
{
    try
    {
        const char* reason = "";
        if (IsDisabledOrUnconfigured(&reason))
        {
            CpLog("SetUsageScenario(%s) -> E_NOTIMPL (%s)", ScenarioName(cpus), reason);
            return E_NOTIMPL;
        }

        if (cpus == CPUS_LOGON || cpus == CPUS_UNLOCK_WORKSTATION)
        {
            _cpus = cpus;
            EnterCriticalSection(&_cs);
            if (!_pCred)
            {
                _pCred = new (std::nothrow) CPCCredential(this);
            }
            LeaveCriticalSection(&_cs);
            CpLog("SetUsageScenario(%s) -> S_OK", ScenarioName(cpus));
            return _pCred ? S_OK : E_OUTOFMEMORY;
        }
        return E_NOTIMPL;
    }
    catch (...)
    {
        return E_FAIL;
    }
}

IFACEMETHODIMP CPCProvider::SetSerialization(const CREDENTIAL_PROVIDER_CREDENTIAL_SERIALIZATION* /*pcpcs*/)
{
    return E_NOTIMPL;
}

IFACEMETHODIMP CPCProvider::Advise(ICredentialProviderEvents* pcpe, UINT_PTR upAdviseContext)
{
    try
    {
        UnAdvise();

        const char* reason = "";
        if (IsDisabledOrUnconfigured(&reason))
        {
            CpLog("Advise skipped (%s)", reason);
            return S_OK;
        }

        if (pcpe && _pGIT)
        {
            DWORD cookie = 0;
            HRESULT hr = _pGIT->RegisterInterfaceInGlobal(pcpe, IID_ICredentialProviderEvents, &cookie);
            if (SUCCEEDED(hr))
            {
                EnterCriticalSection(&_cs);
                _dwPcpeCookie = cookie;
                _upAdviseContext = upAdviseContext;
                LeaveCriticalSection(&_cs);
                CpLog("Advise(%s) GIT cookie=%lu", ScenarioName(_cpus), cookie);
            }
            else
            {
                CpLog("Advise GIT register failed hr=0x%08lX", static_cast<unsigned long>(hr));
            }
        }

        _stopping = false;
        if (_hStopEvent) ResetEvent(_hStopEvent);
        _hPipeThread = CreateThread(nullptr, 0, PipeThreadProc, this, 0, nullptr);
        return S_OK;
    }
    catch (...)
    {
        return E_FAIL;
    }
}

IFACEMETHODIMP CPCProvider::UnAdvise()
{
    _stopping = true;
    if (_hStopEvent) SetEvent(_hStopEvent);

    // Wait briefly for pipe thread to notice _hStopEvent cleanly BEFORE revoking GIT cookie
    HANDLE hThread = _hPipeThread;
    _hPipeThread = nullptr;
    if (hThread)
    {
        DWORD wr = WaitForSingleObject(hThread, 1500);
        if (wr == WAIT_TIMEOUT)
        {
            CpLog("WARN: PipeThread still exiting after 1500ms");
        }
        CloseHandle(hThread);
    }

    EnterCriticalSection(&_cs);
    RevokeGitCookieLocked();
    LeaveCriticalSection(&_cs);
    return S_OK;
}

void CPCProvider::NotifyCredentialsChangedMarshaled()
{
    if (!_pGIT || _stopping) return;

    DWORD cookie = 0;
    UINT_PTR ctx = 0;
    EnterCriticalSection(&_cs);
    cookie = _dwPcpeCookie;
    ctx = _upAdviseContext;
    LeaveCriticalSection(&_cs);

    if (cookie == 0)
    {
        CpLog("NotifyCredentialsChanged skipped: no GIT cookie");
        return;
    }

    ICredentialProviderEvents* pEv = nullptr;
    HRESULT hr = _pGIT->GetInterfaceFromGlobal(cookie, IID_PPV_ARGS(&pEv));
    if (SUCCEEDED(hr) && pEv)
    {
        hr = pEv->CredentialsChanged(ctx);
        pEv->Release();
        CpLog("CredentialsChanged(ctx=%llu) -> hr=0x%08lX",
            static_cast<unsigned long long>(ctx), static_cast<unsigned long>(hr));
    }
    else
    {
        CpLog("GetInterfaceFromGlobal(pcpe) failed hr=0x%08lX", static_cast<unsigned long>(hr));
    }
}

IFACEMETHODIMP CPCProvider::GetFieldDescriptorCount(DWORD* pdwCount)
{
    if (!pdwCount) return E_POINTER;
    *pdwCount = PFI_NUM_FIELDS;
    return S_OK;
}

IFACEMETHODIMP CPCProvider::GetFieldDescriptorAt(DWORD dwIndex, CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR** ppcpfd)
{
    if (!ppcpfd) return E_POINTER;
    *ppcpfd = nullptr;
    if (dwIndex >= PFI_NUM_FIELDS) return E_INVALIDARG;

    auto* pfd = static_cast<CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR*>(CoTaskMemAlloc(sizeof(CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR)));
    if (!pfd) return E_OUTOFMEMORY;

    pfd->dwFieldID = s_rgCredProvFieldDescriptors[dwIndex].dwFieldID;
    pfd->cpft = s_rgCredProvFieldDescriptors[dwIndex].cpft;
    pfd->guidFieldType = s_rgCredProvFieldDescriptors[dwIndex].guidFieldType;
    pfd->pszLabel = nullptr;

    HRESULT hr = AllocCoTaskStr(s_rgCredProvFieldDescriptors[dwIndex].pszLabel, &pfd->pszLabel);
    if (FAILED(hr))
    {
        CoTaskMemFree(pfd);
        return hr;
    }

    *ppcpfd = pfd;
    return S_OK;
}

IFACEMETHODIMP CPCProvider::GetCredentialCount(DWORD* pdwCount, DWORD* pdwDefault, BOOL* pbAutoLogonWithDefault)
{
    if (!pdwCount || !pdwDefault || !pbAutoLogonWithDefault) return E_POINTER;
    *pdwCount = 0;
    *pdwDefault = CREDENTIAL_PROVIDER_NO_DEFAULT;
    *pbAutoLogonWithDefault = FALSE;

    const char* reason = "";
    if (IsDisabledOrUnconfigured(&reason) || !_pCred)
    {
        return S_OK;
    }

    *pdwCount = 1;
    bool hasFresh = false;
    bool expired = false;
    EnterCriticalSection(&_cs);
    if (_hasTicket)
    {
        if (IsTicketFreshLocked())
        {
            hasFresh = true;
        }
        else
        {
            ClearTicketLocked();
            expired = true;
        }
    }
    LeaveCriticalSection(&_cs);

    if (expired) CpLog("TicketExpired in GetCredentialCount");
    if (hasFresh)
    {
        *pdwDefault = 0;
        *pbAutoLogonWithDefault = TRUE;
    }
    CpLog("GetCredentialCount(%s) count=1 default=%lu auto=%d",
        ScenarioName(_cpus), static_cast<unsigned long>(*pdwDefault), hasFresh ? 1 : 0);
    return S_OK;
}

IFACEMETHODIMP CPCProvider::GetCredentialAt(DWORD dwIndex, ICredentialProviderCredential** ppcpc)
{
    if (!ppcpc) return E_POINTER;
    *ppcpc = nullptr;
    if (dwIndex != 0 || !_pCred) return E_INVALIDARG;
    return _pCred->QueryInterface(IID_PPV_ARGS(ppcpc));
}

bool CPCProvider::HasPendingTicket()
{
    EnterCriticalSection(&_cs);
    bool fresh = IsTicketFreshLocked();
    if (_hasTicket && !fresh) ClearTicketLocked();
    LeaveCriticalSection(&_cs);
    return fresh;
}

bool CPCProvider::ConsumeTicket(std::wstring& outDomain, std::wstring& outUser, std::wstring& outPass, std::string& outTicketId)
{
    EnterCriticalSection(&_cs);
    if (!IsTicketFreshLocked())
    {
        bool had = _hasTicket;
        if (had) ClearTicketLocked();
        LeaveCriticalSection(&_cs);
        if (had) CpLog("TicketExpired in ConsumeTicket");
        return false;
    }
    outDomain = _domain;
    outUser = _username;
    outPass = _password;
    outTicketId = _ticketId;
    ClearTicketLocked();
    _statusMsg = L"Unlocking PC from phone...";
    LeaveCriticalSection(&_cs);
    return true;
}

void CPCProvider::SetStatusMessage(const wchar_t* msg)
{
    EnterCriticalSection(&_cs);
    _statusMsg = msg ? msg : L"";
    LeaveCriticalSection(&_cs);
    if (_pCred) _pCred->RefreshStatusField();
}

void CPCProvider::GetStatusMessage(std::wstring& outMsg)
{
    EnterCriticalSection(&_cs);
    outMsg = _statusMsg;
    LeaveCriticalSection(&_cs);
}

bool CPCProvider::WriteAllOverlapped(HANDLE hPipe, const void* buf, DWORD len)
{
    if (hPipe == INVALID_HANDLE_VALUE || !buf || len == 0) return false;
    HANDLE hEv = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    if (!hEv) return false;

    OVERLAPPED ov = {};
    ov.hEvent = hEv;
    DWORD written = 0;
    BOOL ok = WriteFile(hPipe, buf, len, &written, &ov);
    if (!ok)
    {
        DWORD err = GetLastError();
        if (err == ERROR_IO_PENDING)
        {
            HANDLE waits[2] = { _hStopEvent, hEv };
            DWORD wr = WaitForMultipleObjects(2, waits, FALSE, 2000);
            if (wr == WAIT_OBJECT_0 + 1)
            {
                ok = GetOverlappedResult(hPipe, &ov, &written, FALSE);
            }
            else
            {
                CancelIoEx(hPipe, &ov);
                DWORD dummy = 0;
                GetOverlappedResult(hPipe, &ov, &dummy, TRUE);
                ok = FALSE;
            }
        }
    }
    CloseHandle(hEv);
    return ok && written == len;
}

void CPCProvider::SendPipeResult(const std::string& line)
{
    EnterCriticalSection(&_writeCs);
    HANDLE hPipe = _hActivePipe;
    if (hPipe != INVALID_HANDLE_VALUE)
    {
        std::string payload = line;
        if (payload.empty() || payload.back() != '\n') payload.push_back('\n');
        WriteAllOverlapped(hPipe, payload.data(), static_cast<DWORD>(payload.size()));
    }
    LeaveCriticalSection(&_writeCs);
}

DWORD WINAPI CPCProvider::PipeThreadProc(LPVOID param)
{
    HRESULT coHr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    auto* self = static_cast<CPCProvider*>(param);
    if (self) self->PipeLoop();
    if (SUCCEEDED(coHr)) CoUninitialize();
    return 0;
}

bool CPCProvider::ReadExactOverlapped(HANDLE hPipe, void* buf, DWORD len, OVERLAPPED& ov, HANDLE hEvent)
{
    BYTE* p = static_cast<BYTE*>(buf);
    DWORD total = 0;
    while (total < len && !_stopping)
    {
        ResetEvent(hEvent);
        ZeroMemory(&ov, sizeof(ov));
        ov.hEvent = hEvent;

        DWORD got = 0;
        BOOL ok = ReadFile(hPipe, p + total, len - total, &got, &ov);
        if (!ok)
        {
            DWORD err = GetLastError();
            if (err != ERROR_IO_PENDING) return false;
            HANDLE waits[2] = { _hStopEvent, hEvent };
            DWORD wr = WaitForMultipleObjects(2, waits, FALSE, INFINITE);
            if (wr != WAIT_OBJECT_0 + 1)
            {
                CancelIoEx(hPipe, &ov);
                DWORD dummy = 0;
                GetOverlappedResult(hPipe, &ov, &dummy, TRUE);
                return false;
            }
            if (!GetOverlappedResult(hPipe, &ov, &got, FALSE)) return false;
        }
        if (got == 0) return false;
        total += got;
    }
    return total == len;
}

void CPCProvider::PipeLoop()
{
    HANDLE hReadEv = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    if (!hReadEv) return;

    while (!_stopping)
    {
        const char* reason = "";
        if (IsDisabledOrUnconfigured(&reason))
        {
            CpLog("PipeLoop exiting: %s", reason);
            break;
        }

        HANDLE hPipe = CreateFileW(
            PCC_PIPE_NAME,
            GENERIC_READ | GENERIC_WRITE,
            0,
            nullptr,
            OPEN_EXISTING,
            FILE_FLAG_OVERLAPPED,
            nullptr);

        if (hPipe == INVALID_HANDLE_VALUE)
        {
            if (WaitForSingleObject(_hStopEvent, 900) == WAIT_OBJECT_0) break;
            continue;
        }

        DWORD mode = PIPE_READMODE_BYTE;
        SetNamedPipeHandleState(hPipe, &mode, nullptr, nullptr);

        EnterCriticalSection(&_writeCs);
        _hActivePipe = hPipe;
        LeaveCriticalSection(&_writeCs);

        const char* scen = ScenarioName(_cpus);
        char hello[64] = { 0 };
        int hlen = _snprintf_s(hello, sizeof(hello), _TRUNCATE, "HELLO|%s\n", scen);
        if (hlen > 0) SendPipeResult(std::string(hello, hlen));
        CpLog("Pipe connected (scenario=%s)", scen);

        OVERLAPPED ov = {};
        while (!_stopping)
        {
            char magic[4] = { 0 };
            if (!ReadExactOverlapped(hPipe, magic, 4, ov, hReadEv)) break;

            if (memcmp(magic, "PING", 4) == 0)
            {
                SendPipeResult("PONG\n");
                continue;
            }

            if (memcmp(magic, "PCU1", 4) != 0)
            {
                CpLog("Pipe invalid frame magic");
                break;
            }

            DWORD domLen = 0, usrLen = 0, pwdLen = 0, tidLen = 0;
            if (!ReadExactOverlapped(hPipe, &domLen, 4, ov, hReadEv)) break;
            if (!ReadExactOverlapped(hPipe, &usrLen, 4, ov, hReadEv)) break;
            if (!ReadExactOverlapped(hPipe, &pwdLen, 4, ov, hReadEv)) break;
            if (!ReadExactOverlapped(hPipe, &tidLen, 4, ov, hReadEv)) break;

            if (domLen > 512 || usrLen > 512 || pwdLen > 1024 || tidLen > 128 ||
                (domLen % 2) != 0 || (usrLen % 2) != 0 || (pwdLen % 2) != 0)
            {
                CpLog("Pipe invalid frame lengths");
                break;
            }

            std::vector<wchar_t> domBuf(domLen / 2 + 1, 0);
            std::vector<wchar_t> usrBuf(usrLen / 2 + 1, 0);
            std::vector<wchar_t> pwdBuf(pwdLen / 2 + 1, 0);
            std::vector<char> tidBuf(tidLen + 1, 0);

            bool ok = true;
            if (domLen > 0) ok = ok && ReadExactOverlapped(hPipe, domBuf.data(), domLen, ov, hReadEv);
            if (usrLen > 0) ok = ok && ReadExactOverlapped(hPipe, usrBuf.data(), usrLen, ov, hReadEv);
            if (pwdLen > 0) ok = ok && ReadExactOverlapped(hPipe, pwdBuf.data(), pwdLen, ov, hReadEv);
            if (tidLen > 0) ok = ok && ReadExactOverlapped(hPipe, tidBuf.data(), tidLen, ov, hReadEv);

            if (!ok)
            {
                if (!pwdBuf.empty()) SecureZeroMemory(pwdBuf.data(), pwdBuf.size() * sizeof(wchar_t));
                break;
            }

            std::string tid(tidBuf.data(), tidLen);
            EnterCriticalSection(&_cs);
            ClearTicketLocked();
            _domain.assign(domBuf.data(), domLen / 2);
            _username.assign(usrBuf.data(), usrLen / 2);
            _password.assign(pwdBuf.data(), pwdLen / 2);
            _ticketId = tid;
            _hasTicket = !_username.empty();
            _ticketTickMs = GetTickCount64();
            _statusMsg = L"Phone unlock approved — signing in...";
            LeaveCriticalSection(&_cs);

            if (!pwdBuf.empty()) SecureZeroMemory(pwdBuf.data(), pwdBuf.size() * sizeof(wchar_t));

            char ack[160] = { 0 };
            int alen = _snprintf_s(ack, sizeof(ack), _TRUNCATE, "ACK|%s\n", tid.c_str());
            if (alen > 0) SendPipeResult(std::string(ack, alen));
            CpLog("TicketReceived tid=%s scenario=%s", tid.c_str(), scen);

            // Apartment-safe marshaled notification via IGlobalInterfaceTable (MTA -> LogonUI STA)
            NotifyCredentialsChangedMarshaled();
        }

        EnterCriticalSection(&_writeCs);
        if (_hActivePipe == hPipe) _hActivePipe = INVALID_HANDLE_VALUE;
        LeaveCriticalSection(&_writeCs);
        CloseHandle(hPipe);
        CpLog("Pipe disconnected (scenario=%s)", scen);

        if (_stopping) break;
        if (WaitForSingleObject(_hStopEvent, 900) == WAIT_OBJECT_0) break;
    }

    CloseHandle(hReadEv);
}

// ============================================================
// CPCCredential (COM Apartment-Safe)
// ============================================================

CPCCredential::CPCCredential(CPCProvider* pProvider)
    : _cRef(1),
      _pProvider(pProvider),
      _dwEventsCookie(0)
{
    InitializeCriticalSection(&_cs);
    if (_pProvider) _pProvider->AddRef();
}

CPCCredential::~CPCCredential()
{
    UnAdvise();
    if (_pProvider)
    {
        _pProvider->Release();
        _pProvider = nullptr;
    }
    DeleteCriticalSection(&_cs);
}

void CPCCredential::RevokeEventsCookieLocked()
{
    DWORD cookie = _dwEventsCookie;
    _dwEventsCookie = 0;
    if (cookie != 0 && _pProvider)
    {
        IGlobalInterfaceTable* pGIT = _pProvider->GetGIT();
        if (pGIT) pGIT->RevokeInterfaceFromGlobal(cookie);
    }
}

IFACEMETHODIMP_(ULONG) CPCCredential::AddRef()
{
    return static_cast<ULONG>(++_cRef);
}

IFACEMETHODIMP_(ULONG) CPCCredential::Release()
{
    LONG ref = --_cRef;
    if (ref == 0) delete this;
    return static_cast<ULONG>(ref);
}

IFACEMETHODIMP CPCCredential::QueryInterface(REFIID riid, void** ppv)
{
    if (!ppv) return E_POINTER;
    *ppv = nullptr;
    if (IsEqualIID(riid, IID_IUnknown) || IsEqualIID(riid, IID_ICredentialProviderCredential))
    {
        *ppv = static_cast<ICredentialProviderCredential*>(this);
        AddRef();
        return S_OK;
    }
    return E_NOINTERFACE;
}

IFACEMETHODIMP CPCCredential::Advise(ICredentialProviderCredentialEvents* pcpce)
{
    EnterCriticalSection(&_cs);
    RevokeEventsCookieLocked();
    if (pcpce && _pProvider)
    {
        IGlobalInterfaceTable* pGIT = _pProvider->GetGIT();
        if (pGIT)
        {
            DWORD cookie = 0;
            if (SUCCEEDED(pGIT->RegisterInterfaceInGlobal(pcpce, IID_ICredentialProviderCredentialEvents, &cookie)))
            {
                _dwEventsCookie = cookie;
            }
        }
    }
    LeaveCriticalSection(&_cs);
    return S_OK;
}

IFACEMETHODIMP CPCCredential::UnAdvise()
{
    EnterCriticalSection(&_cs);
    RevokeEventsCookieLocked();
    LeaveCriticalSection(&_cs);
    return S_OK;
}

void CPCCredential::RefreshStatusField()
{
    if (!_pProvider) return;
    IGlobalInterfaceTable* pGIT = _pProvider->GetGIT();
    if (!pGIT) return;

    EnterCriticalSection(&_cs);
    DWORD cookie = _dwEventsCookie;
    LeaveCriticalSection(&_cs);
    if (cookie == 0) return;

    ICredentialProviderCredentialEvents* pEv = nullptr;
    if (SUCCEEDED(pGIT->GetInterfaceFromGlobal(cookie, IID_PPV_ARGS(&pEv))) && pEv)
    {
        std::wstring msg;
        _pProvider->GetStatusMessage(msg);
        pEv->SetFieldString(this, PFI_STATUS, msg.c_str());
        pEv->Release();
    }
}

IFACEMETHODIMP CPCCredential::SetSelected(BOOL* pbAutoLogon)
{
    bool autoLogon = (_pProvider && _pProvider->HasPendingTicket());
    if (pbAutoLogon) *pbAutoLogon = autoLogon ? TRUE : FALSE;
    CpLog("SetSelected(autoLogon=%d)", autoLogon ? 1 : 0);
    return S_OK;
}

IFACEMETHODIMP CPCCredential::SetDeselected() { return S_OK; }

IFACEMETHODIMP CPCCredential::GetFieldState(
    DWORD dwFieldID,
    CREDENTIAL_PROVIDER_FIELD_STATE* pcpfs,
    CREDENTIAL_PROVIDER_FIELD_INTERACTIVE_STATE* pcpfis)
{
    if (!pcpfs || !pcpfis) return E_POINTER;
    if (dwFieldID >= PFI_NUM_FIELDS) return E_INVALIDARG;
    *pcpfs = s_rgFieldStatePairs[dwFieldID].cpfs;
    *pcpfis = s_rgFieldStatePairs[dwFieldID].cpfis;
    return S_OK;
}

IFACEMETHODIMP CPCCredential::GetStringValue(DWORD dwFieldID, LPWSTR* ppwsz)
{
    if (!ppwsz) return E_POINTER;
    *ppwsz = nullptr;
    if (dwFieldID == PFI_LABEL)
        return AllocCoTaskStr(L"PC Controller", ppwsz);
    if (dwFieldID == PFI_STATUS)
    {
        std::wstring msg = L"Tap Unlock on your paired phone";
        if (_pProvider) _pProvider->GetStatusMessage(msg);
        return AllocCoTaskStr(msg.c_str(), ppwsz);
    }
    return E_INVALIDARG;
}

IFACEMETHODIMP CPCCredential::GetBitmapValue(DWORD dwFieldID, HBITMAP* phbmp)
{
    if (!phbmp) return E_POINTER;
    *phbmp = nullptr;
    if (dwFieldID != PFI_TILEIMAGE) return E_INVALIDARG;

    HDC hdcScreen = GetDC(nullptr);
    if (!hdcScreen) return E_FAIL;

    BITMAPINFO bmi = {};
    bmi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    bmi.bmiHeader.biWidth = 128;
    bmi.bmiHeader.biHeight = 128;
    bmi.bmiHeader.biPlanes = 1;
    bmi.bmiHeader.biBitCount = 32;
    bmi.bmiHeader.biCompression = BI_RGB;

    void* bits = nullptr;
    HBITMAP hbmp = CreateDIBSection(hdcScreen, &bmi, DIB_RGB_COLORS, &bits, nullptr, 0);
    ReleaseDC(nullptr, hdcScreen);
    if (!hbmp || !bits) return E_OUTOFMEMORY;

    DWORD* px = static_cast<DWORD*>(bits);
    for (int y = 0; y < 128; ++y)
    {
        for (int x = 0; x < 128; ++x)
        {
            double dx = (x - 63.5) / 64.0;
            double dy = (y - 63.5) / 64.0;
            double r = dx * dx + dy * dy;
            double rc = (r < 1.0) ? r : 1.0;
            int blue = static_cast<int>(90 + (1.0 - rc) * 130);
            int green = static_cast<int>(40 + (1.0 - rc) * 110);
            int red = static_cast<int>(18 + (1.0 - rc) * 35);

            int sy = 127 - y;
            bool inBody = (x >= 40 && x <= 88 && sy >= 56 && sy <= 94);
            bool inHole = (x >= 59 && x <= 69 && sy >= 68 && sy <= 82);
            double sdx = x - 64.0;
            double sdy = sy - 54.0;
            double sdist = sdx * sdx + sdy * sdy;
            bool inShackle = (sy >= 30 && sy <= 58 && sdist >= 14.0 * 14.0 && sdist <= 22.0 * 22.0);
            if ((inBody && !inHole) || inShackle)
            {
                red = 232; green = 248; blue = 255;
            }
            px[y * 128 + x] = (0xFFu << 24) | (static_cast<DWORD>(red) << 16) | (static_cast<DWORD>(green) << 8) | static_cast<DWORD>(blue);
        }
    }

    *phbmp = hbmp;
    return S_OK;
}

IFACEMETHODIMP CPCCredential::GetCheckboxValue(DWORD, BOOL*, LPWSTR*) { return E_NOTIMPL; }
IFACEMETHODIMP CPCCredential::GetSubmitButtonValue(DWORD dwFieldID, DWORD* pdwAdjacentTo)
{
    if (!pdwAdjacentTo) return E_POINTER;
    if (dwFieldID != PFI_SUBMIT) return E_INVALIDARG;
    *pdwAdjacentTo = PFI_STATUS;
    return S_OK;
}
IFACEMETHODIMP CPCCredential::GetComboBoxValueCount(DWORD, DWORD*, DWORD*) { return E_NOTIMPL; }
IFACEMETHODIMP CPCCredential::GetComboBoxValueAt(DWORD, DWORD, LPWSTR*) { return E_NOTIMPL; }
IFACEMETHODIMP CPCCredential::SetStringValue(DWORD, LPCWSTR) { return E_NOTIMPL; }
IFACEMETHODIMP CPCCredential::SetCheckboxValue(DWORD, BOOL) { return E_NOTIMPL; }
IFACEMETHODIMP CPCCredential::SetComboBoxSelectedValue(DWORD, DWORD) { return E_NOTIMPL; }
IFACEMETHODIMP CPCCredential::CommandLinkClicked(DWORD) { return E_NOTIMPL; }

IFACEMETHODIMP CPCCredential::GetSerialization(
    CREDENTIAL_PROVIDER_GET_SERIALIZATION_RESPONSE* pcpgsr,
    CREDENTIAL_PROVIDER_CREDENTIAL_SERIALIZATION* pcpcs,
    LPWSTR* ppwszOptionalStatusText,
    CREDENTIAL_PROVIDER_STATUS_ICON* pcpsiOptionalStatusIcon)
{
    if (!pcpgsr || !pcpcs) return E_POINTER;
    *pcpgsr = CPGSR_NO_CREDENTIAL_NOT_FINISHED;
    if (ppwszOptionalStatusText) *ppwszOptionalStatusText = nullptr;
    if (pcpsiOptionalStatusIcon) *pcpsiOptionalStatusIcon = CPSI_NONE;
    ZeroMemory(pcpcs, sizeof(*pcpcs));

    try
    {
        std::wstring domain, user, pass;
        std::string ticketId;
        if (!_pProvider || !_pProvider->ConsumeTicket(domain, user, pass, ticketId))
        {
            if (ppwszOptionalStatusText)
                AllocCoTaskStr(L"Open PC Controller on your phone and tap Unlock.", ppwszOptionalStatusText);
            if (pcpsiOptionalStatusIcon) *pcpsiOptionalStatusIcon = CPSI_WARNING;
            CpLog("GetSerialization: no fresh ticket");
            return S_OK;
        }

        ULONG authPkg = 0;
        HRESULT hr = RetrieveNegotiateAuthPackage(&authPkg);
        if (FAILED(hr))
        {
            WipeWString(pass);
            _pProvider->SendPipeResult(std::string("RESULT|-1|-1|") + ticketId + "|lsa_lookup_failed");
            if (ppwszOptionalStatusText)
                AllocCoTaskStr(L"Negotiate auth package unavailable.", ppwszOptionalStatusText);
            if (pcpsiOptionalStatusIcon) *pcpsiOptionalStatusIcon = CPSI_ERROR;
            CpLog("GetSerialization(%s): LSA lookup failed hr=0x%08lX", ticketId.c_str(), static_cast<unsigned long>(hr));
            return hr;
        }

        bool isUnlock = (_pProvider->GetUsageScenario() == CPUS_UNLOCK_WORKSTATION);
        BYTE* buf = nullptr;
        DWORD cbBuf = 0;
        hr = PackKerbUnlockLogon(isUnlock, domain, user, pass, &buf, &cbBuf);
        WipeWString(pass);

        if (FAILED(hr) || !buf)
        {
            _pProvider->SendPipeResult(std::string("RESULT|-1|-1|") + ticketId + "|pack_failed");
            CpLog("GetSerialization(%s): PackKerbUnlockLogon failed hr=0x%08lX", ticketId.c_str(), static_cast<unsigned long>(hr));
            return FAILED(hr) ? hr : E_FAIL;
        }

        EnterCriticalSection(&_cs);
        _lastTicketId = ticketId;
        LeaveCriticalSection(&_cs);

        pcpcs->ulAuthenticationPackage = authPkg;
        pcpcs->clsidCredentialProvider = CLSID_PCControllerCredProvider;
        pcpcs->cbSerialization = cbBuf;
        pcpcs->rgbSerialization = buf;

        *pcpgsr = CPGSR_RETURN_CREDENTIAL_FINISHED;
        _pProvider->SendPipeResult(std::string("SUBMITTED|") + ticketId);
        CpLog("GetSerialization(%s): SUBMITTED (scenario=%s, bytes=%lu)",
            ticketId.c_str(), isUnlock ? "unlock" : "logon", cbBuf);
        return S_OK;
    }
    catch (...)
    {
        return E_FAIL;
    }
}

IFACEMETHODIMP CPCCredential::ReportResult(
    NTSTATUS ntsStatus,
    NTSTATUS ntsSubstatus,
    LPWSTR* ppwszOptionalStatusText,
    CREDENTIAL_PROVIDER_STATUS_ICON* pcpsiOptionalStatusIcon)
{
    if (ppwszOptionalStatusText) *ppwszOptionalStatusText = nullptr;
    if (pcpsiOptionalStatusIcon) *pcpsiOptionalStatusIcon = CPSI_NONE;

    std::string tid;
    EnterCriticalSection(&_cs);
    tid = _lastTicketId;
    _lastTicketId.clear();
    LeaveCriticalSection(&_cs);

    char line[160] = { 0 };
    _snprintf_s(line, sizeof(line), _TRUNCATE, "RESULT|%ld|%ld|%s",
        static_cast<long>(ntsStatus), static_cast<long>(ntsSubstatus), tid.c_str());
    if (_pProvider) _pProvider->SendPipeResult(line);
    CpLog("ReportResult tid=%s status=0x%08lX substatus=0x%08lX",
        tid.c_str(), static_cast<unsigned long>(ntsStatus), static_cast<unsigned long>(ntsSubstatus));

    if (ntsStatus != 0)
    {
        if (_pProvider) _pProvider->SetStatusMessage(L"Unlock failed — check saved Windows password");
        if (ppwszOptionalStatusText)
            AllocCoTaskStr(L"Phone unlock failed. Use your normal PIN/Password or update Remote Unlock Setup.", ppwszOptionalStatusText);
        if (pcpsiOptionalStatusIcon) *pcpsiOptionalStatusIcon = CPSI_ERROR;
    }
    else
    {
        if (_pProvider) _pProvider->SetStatusMessage(L"Unlocked from phone!");
    }
    return S_OK;
}

// ============================================================
// Class Factory & DLL Exports
// ============================================================

class CPCClassFactory : public IClassFactory
{
public:
    IFACEMETHODIMP_(ULONG) AddRef() { return static_cast<ULONG>(++_cRef); }
    IFACEMETHODIMP_(ULONG) Release()
    {
        LONG ref = --_cRef;
        if (ref == 0) delete this;
        return static_cast<ULONG>(ref);
    }
    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv)
    {
        if (!ppv) return E_POINTER;
        *ppv = nullptr;
        if (IsEqualIID(riid, IID_IUnknown) || IsEqualIID(riid, IID_IClassFactory))
        {
            *ppv = static_cast<IClassFactory*>(this);
            AddRef();
            return S_OK;
        }
        return E_NOINTERFACE;
    }
    IFACEMETHODIMP CreateInstance(IUnknown* pUnkOuter, REFIID riid, void** ppv)
    {
        if (!ppv) return E_POINTER;
        *ppv = nullptr;
        if (pUnkOuter) return CLASS_E_NOAGGREGATION;
        CPCProvider* p = new (std::nothrow) CPCProvider();
        if (!p) return E_OUTOFMEMORY;
        HRESULT hr = p->QueryInterface(riid, ppv);
        p->Release();
        return hr;
    }
    IFACEMETHODIMP LockServer(BOOL bLock)
    {
        if (bLock) DllAddRef();
        else DllRelease();
        return S_OK;
    }

    CPCClassFactory() : _cRef(1) { DllAddRef(); }
    ~CPCClassFactory() { DllRelease(); }

private:
    std::atomic<LONG> _cRef;
};

BOOL APIENTRY DllMain(HINSTANCE hInstance, DWORD dwReason, LPVOID)
{
    if (dwReason == DLL_PROCESS_ATTACH)
    {
        g_hInst = hInstance;
        InitializeCriticalSection(&g_logCs);
        g_logCsInit = true;
        DisableThreadLibraryCalls(hInstance);
    }
    else if (dwReason == DLL_PROCESS_DETACH)
    {
        if (g_logCsInit)
        {
            g_logCsInit = false;
            DeleteCriticalSection(&g_logCs);
        }
    }
    return TRUE;
}

STDAPI DllCanUnloadNow()
{
    return (g_cRef == 0) ? S_OK : S_FALSE;
}

STDAPI DllGetClassObject(REFCLSID rclsid, REFIID riid, void** ppv)
{
    if (!ppv) return E_POINTER;
    *ppv = nullptr;
    if (!IsEqualCLSID(rclsid, CLSID_PCControllerCredProvider))
        return CLASS_E_CLASSNOTAVAILABLE;

    CPCClassFactory* pf = new (std::nothrow) CPCClassFactory();
    if (!pf) return E_OUTOFMEMORY;
    HRESULT hr = pf->QueryInterface(riid, ppv);
    pf->Release();
    return hr;
}

STDAPI DllRegisterServer()
{
    wchar_t modPath[MAX_PATH] = { 0 };
    if (!GetModuleFileNameW(g_hInst, modPath, MAX_PATH))
        return HRESULT_FROM_WIN32(GetLastError());

    const wchar_t* friendly = L"PC Controller Phone Unlock";
    const wchar_t* threading = L"Apartment";

    HKEY hKey = nullptr;
    LSTATUS st = RegCreateKeyExW(HKEY_CLASSES_ROOT, L"CLSID\\" PCC_CP_CLSID_STR, 0, nullptr, 0, KEY_WRITE | KEY_WOW64_64KEY, nullptr, &hKey, nullptr);
    if (st != ERROR_SUCCESS) return HRESULT_FROM_WIN32(st);
    RegSetValueExW(hKey, nullptr, 0, REG_SZ, reinterpret_cast<const BYTE*>(friendly), static_cast<DWORD>((wcslen(friendly) + 1) * sizeof(wchar_t)));

    HKEY hInproc = nullptr;
    st = RegCreateKeyExW(hKey, L"InprocServer32", 0, nullptr, 0, KEY_WRITE | KEY_WOW64_64KEY, nullptr, &hInproc, nullptr);
    if (st == ERROR_SUCCESS)
    {
        RegSetValueExW(hInproc, nullptr, 0, REG_SZ, reinterpret_cast<const BYTE*>(modPath), static_cast<DWORD>((wcslen(modPath) + 1) * sizeof(wchar_t)));
        RegSetValueExW(hInproc, L"ThreadingModel", 0, REG_SZ, reinterpret_cast<const BYTE*>(threading), static_cast<DWORD>((wcslen(threading) + 1) * sizeof(wchar_t)));
        RegCloseKey(hInproc);
    }
    RegCloseKey(hKey);

    HKEY hCp = nullptr;
    st = RegCreateKeyExW(HKEY_LOCAL_MACHINE, L"SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Authentication\\Credential Providers\\" PCC_CP_CLSID_STR, 0, nullptr, 0, KEY_WRITE | KEY_WOW64_64KEY, nullptr, &hCp, nullptr);
    if (st != ERROR_SUCCESS) return HRESULT_FROM_WIN32(st);
    RegSetValueExW(hCp, nullptr, 0, REG_SZ, reinterpret_cast<const BYTE*>(friendly), static_cast<DWORD>((wcslen(friendly) + 1) * sizeof(wchar_t)));
    RegCloseKey(hCp);

    return S_OK;
}

STDAPI DllUnregisterServer()
{
    RegDeleteTreeW(HKEY_LOCAL_MACHINE, L"SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Authentication\\Credential Providers\\" PCC_CP_CLSID_STR);
    RegDeleteTreeW(HKEY_CLASSES_ROOT, L"CLSID\\" PCC_CP_CLSID_STR);
    return S_OK;
}
