#include "PCControllerCredProvider.h"
#include <new>
#include <vector>
#include <stdio.h>

static std::atomic<LONG> g_cRef(0);
static HINSTANCE g_hInst = nullptr;

void DllAddRef() { ++g_cRef; }
void DllRelease() { --g_cRef; }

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

// ============================================================
// CPCProvider
// ============================================================

CPCProvider::CPCProvider()
    : _cRef(1),
      _cpus(CPUS_INVALID),
      _pcpe(nullptr),
      _upAdviseContext(0),
      _pCred(nullptr),
      _hasTicket(false),
      _statusMsg(L"Tap Unlock on your paired phone"),
      _hPipeThread(nullptr),
      _hStopEvent(nullptr),
      _hActivePipe(INVALID_HANDLE_VALUE),
      _stopping(false)
{
    InitializeCriticalSection(&_cs);
    _hStopEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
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
    if (_hStopEvent)
    {
        CloseHandle(_hStopEvent);
        _hStopEvent = nullptr;
    }
    DeleteCriticalSection(&_cs);
    DllRelease();
}

void CPCProvider::ClearTicketLocked()
{
    _hasTicket = false;
    WipeWString(_domain);
    WipeWString(_username);
    WipeWString(_password);
    _ticketId.clear();
}

bool CPCProvider::IsDisabledOrSafeMode()
{
    if (GetSystemMetrics(SM_CLEANBOOT) != 0)
        return true;

    HKEY hKey = nullptr;
    if (RegOpenKeyExW(HKEY_LOCAL_MACHINE, PCC_REG_KEY, 0, KEY_READ | KEY_WOW64_64KEY, &hKey) == ERROR_SUCCESS)
    {
        DWORD val = 0;
        DWORD cb = sizeof(val);
        DWORD type = 0;
        LSTATUS st = RegQueryValueExW(hKey, L"DisableCredentialProvider", nullptr, &type, reinterpret_cast<LPBYTE>(&val), &cb);
        RegCloseKey(hKey);
        if (st == ERROR_SUCCESS && type == REG_DWORD && val != 0)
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
        if (IsDisabledOrSafeMode())
            return E_NOTIMPL;

        if (cpus == CPUS_LOGON || cpus == CPUS_UNLOCK_WORKSTATION)
        {
            _cpus = cpus;
            EnterCriticalSection(&_cs);
            if (!_pCred)
            {
                _pCred = new (std::nothrow) CPCCredential(this);
            }
            LeaveCriticalSection(&_cs);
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
        if (pcpe)
        {
            _pcpe = pcpe;
            _pcpe->AddRef();
            _upAdviseContext = upAdviseContext;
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

    EnterCriticalSection(&_cs);
    HANDLE hPipe = _hActivePipe;
    _hActivePipe = INVALID_HANDLE_VALUE;
    LeaveCriticalSection(&_cs);

    if (hPipe != INVALID_HANDLE_VALUE)
    {
        CancelIoEx(hPipe, nullptr);
        CloseHandle(hPipe);
    }

    if (_hPipeThread)
    {
        WaitForSingleObject(_hPipeThread, 2500);
        CloseHandle(_hPipeThread);
        _hPipeThread = nullptr;
    }

    if (_pcpe)
    {
        _pcpe->Release();
        _pcpe = nullptr;
    }
    _upAdviseContext = 0;
    return S_OK;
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

    if (IsDisabledOrSafeMode() || !_pCred)
        return S_OK;

    *pdwCount = 1;
    EnterCriticalSection(&_cs);
    bool has = _hasTicket;
    LeaveCriticalSection(&_cs);

    if (has)
    {
        *pdwDefault = 0;
        *pbAutoLogonWithDefault = TRUE;
    }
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
    bool has = _hasTicket;
    LeaveCriticalSection(&_cs);
    return has;
}

bool CPCProvider::ConsumeTicket(std::wstring& outDomain, std::wstring& outUser, std::wstring& outPass, std::string& outTicketId)
{
    EnterCriticalSection(&_cs);
    if (!_hasTicket)
    {
        LeaveCriticalSection(&_cs);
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

void CPCProvider::SendPipeResult(const std::string& line)
{
    EnterCriticalSection(&_cs);
    HANDLE hPipe = _hActivePipe;
    if (hPipe != INVALID_HANDLE_VALUE)
    {
        DWORD written = 0;
        std::string payload = line;
        if (payload.empty() || payload.back() != '\n') payload.push_back('\n');
        WriteFile(hPipe, payload.data(), static_cast<DWORD>(payload.size()), &written, nullptr);
        FlushFileBuffers(hPipe);
    }
    LeaveCriticalSection(&_cs);
}

DWORD WINAPI CPCProvider::PipeThreadProc(LPVOID param)
{
    auto* self = static_cast<CPCProvider*>(param);
    if (self) self->PipeLoop();
    return 0;
}

bool CPCProvider::ReadExact(HANDLE hPipe, void* buf, DWORD len)
{
    BYTE* p = static_cast<BYTE*>(buf);
    DWORD total = 0;
    while (total < len && !_stopping)
    {
        DWORD got = 0;
        if (!ReadFile(hPipe, p + total, len - total, &got, nullptr) || got == 0)
            return false;
        total += got;
    }
    return total == len;
}

void CPCProvider::PipeLoop()
{
    while (!_stopping)
    {
        HANDLE hPipe = CreateFileW(
            PCC_PIPE_NAME,
            GENERIC_READ | GENERIC_WRITE,
            0,
            nullptr,
            OPEN_EXISTING,
            FILE_ATTRIBUTE_NORMAL,
            nullptr);

        if (hPipe == INVALID_HANDLE_VALUE)
        {
            if (WaitForSingleObject(_hStopEvent, 900) == WAIT_OBJECT_0) break;
            continue;
        }

        DWORD mode = PIPE_READMODE_BYTE;
        SetNamedPipeHandleState(hPipe, &mode, nullptr, nullptr);

        EnterCriticalSection(&_cs);
        _hActivePipe = hPipe;
        LeaveCriticalSection(&_cs);

        // Announce presence & scenario to SYSTEM service
        const char* hello = (_cpus == CPUS_UNLOCK_WORKSTATION) ? "HELLO|unlock\n" : "HELLO|logon\n";
        DWORD wr = 0;
        WriteFile(hPipe, hello, static_cast<DWORD>(strlen(hello)), &wr, nullptr);
        FlushFileBuffers(hPipe);

        while (!_stopping)
        {
            char magic[4] = { 0 };
            if (!ReadExact(hPipe, magic, 4)) break;

            if (memcmp(magic, "PING", 4) == 0)
            {
                const char* pong = "PONG\n";
                WriteFile(hPipe, pong, 5, &wr, nullptr);
                FlushFileBuffers(hPipe);
                continue;
            }

            if (memcmp(magic, "PCU1", 4) != 0)
                break;

            DWORD domLen = 0, usrLen = 0, pwdLen = 0, tidLen = 0;
            if (!ReadExact(hPipe, &domLen, 4)) break;
            if (!ReadExact(hPipe, &usrLen, 4)) break;
            if (!ReadExact(hPipe, &pwdLen, 4)) break;
            if (!ReadExact(hPipe, &tidLen, 4)) break;

            if (domLen > 512 || usrLen > 512 || pwdLen > 1024 || tidLen > 128 || (domLen % 2) != 0 || (usrLen % 2) != 0 || (pwdLen % 2) != 0)
                break;

            std::vector<wchar_t> domBuf(domLen / 2 + 1, 0);
            std::vector<wchar_t> usrBuf(usrLen / 2 + 1, 0);
            std::vector<wchar_t> pwdBuf(pwdLen / 2 + 1, 0);
            std::vector<char> tidBuf(tidLen + 1, 0);

            bool ok = true;
            if (domLen > 0) ok = ok && ReadExact(hPipe, domBuf.data(), domLen);
            if (usrLen > 0) ok = ok && ReadExact(hPipe, usrBuf.data(), usrLen);
            if (pwdLen > 0) ok = ok && ReadExact(hPipe, pwdBuf.data(), pwdLen);
            if (tidLen > 0) ok = ok && ReadExact(hPipe, tidBuf.data(), tidLen);

            if (!ok)
            {
                if (!pwdBuf.empty()) SecureZeroMemory(pwdBuf.data(), pwdBuf.size() * sizeof(wchar_t));
                break;
            }

            EnterCriticalSection(&_cs);
            ClearTicketLocked();
            _domain.assign(domBuf.data(), domLen / 2);
            _username.assign(usrBuf.data(), usrLen / 2);
            _password.assign(pwdBuf.data(), pwdLen / 2);
            _ticketId.assign(tidBuf.data(), tidLen);
            _hasTicket = !_username.empty();
            _statusMsg = L"Phone unlock approved — signing in...";
            LeaveCriticalSection(&_cs);

            if (!pwdBuf.empty()) SecureZeroMemory(pwdBuf.data(), pwdBuf.size() * sizeof(wchar_t));

            const char* ack = "ACK\n";
            WriteFile(hPipe, ack, 4, &wr, nullptr);
            FlushFileBuffers(hPipe);

            if (_pcpe && !_stopping)
            {
                _pcpe->CredentialsChanged(_upAdviseContext);
            }
        }

        EnterCriticalSection(&_cs);
        if (_hActivePipe == hPipe) _hActivePipe = INVALID_HANDLE_VALUE;
        LeaveCriticalSection(&_cs);
        CloseHandle(hPipe);

        if (_stopping) break;
        if (WaitForSingleObject(_hStopEvent, 900) == WAIT_OBJECT_0) break;
    }
}

// ============================================================
// CPCCredential
// ============================================================

CPCCredential::CPCCredential(CPCProvider* pProvider)
    : _cRef(1),
      _pProvider(pProvider),
      _pEvents(nullptr)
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
    if (_pEvents) _pEvents->Release();
    _pEvents = pcpce;
    if (_pEvents) _pEvents->AddRef();
    LeaveCriticalSection(&_cs);
    return S_OK;
}

IFACEMETHODIMP CPCCredential::UnAdvise()
{
    EnterCriticalSection(&_cs);
    if (_pEvents)
    {
        _pEvents->Release();
        _pEvents = nullptr;
    }
    LeaveCriticalSection(&_cs);
    return S_OK;
}

void CPCCredential::RefreshStatusField()
{
    EnterCriticalSection(&_cs);
    ICredentialProviderCredentialEvents* pEv = _pEvents;
    if (pEv) pEv->AddRef();
    LeaveCriticalSection(&_cs);

    if (pEv)
    {
        std::wstring msg;
        if (_pProvider) _pProvider->GetStatusMessage(msg);
        pEv->SetFieldString(this, PFI_STATUS, msg.c_str());
        pEv->Release();
    }
}

IFACEMETHODIMP CPCCredential::SetSelected(BOOL* pbAutoLogon)
{
    if (pbAutoLogon)
        *pbAutoLogon = (_pProvider && _pProvider->HasPendingTicket()) ? TRUE : FALSE;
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

    // Clean 128x128 gradient emblem (rendered natively with zero external image assets)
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
            // Deep obsidian blue-emerald radial background
            double dx = (x - 63.5) / 64.0;
            double dy = (y - 63.5) / 64.0;
            double r = dx * dx + dy * dy;
            double rc = (r < 1.0) ? r : 1.0;
            int blue = static_cast<int>(90 + (1.0 - rc) * 130);
            int green = static_cast<int>(40 + (1.0 - rc) * 110);
            int red = static_cast<int>(18 + (1.0 - rc) * 35);

            // Minimal crisp lock shackle + body silhouette
            int sy = 127 - y; // top-down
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
            return S_OK;
        }

        ULONG authPkg = 0;
        HRESULT hr = RetrieveNegotiateAuthPackage(&authPkg);
        if (FAILED(hr))
        {
            WipeWString(pass);
            _pProvider->SendPipeResult("RESULT|-1|-1|lsa_lookup_failed");
            if (ppwszOptionalStatusText)
                AllocCoTaskStr(L"Negotiate auth package unavailable.", ppwszOptionalStatusText);
            if (pcpsiOptionalStatusIcon) *pcpsiOptionalStatusIcon = CPSI_ERROR;
            return hr;
        }

        bool isUnlock = (_pProvider->GetUsageScenario() == CPUS_UNLOCK_WORKSTATION);
        BYTE* buf = nullptr;
        DWORD cbBuf = 0;
        hr = PackKerbUnlockLogon(isUnlock, domain, user, pass, &buf, &cbBuf);
        WipeWString(pass);

        if (FAILED(hr) || !buf)
        {
            _pProvider->SendPipeResult("RESULT|-1|-1|pack_failed");
            return FAILED(hr) ? hr : E_FAIL;
        }

        pcpcs->ulAuthenticationPackage = authPkg;
        pcpcs->clsidCredentialProvider = CLSID_PCControllerCredProvider;
        pcpcs->cbSerialization = cbBuf;
        pcpcs->rgbSerialization = buf;

        *pcpgsr = CPGSR_RETURN_CREDENTIAL_FINISHED;
        _pProvider->SendPipeResult(std::string("SUBMITTED|") + ticketId);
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

    char line[128] = { 0 };
    _snprintf_s(line, sizeof(line), _TRUNCATE, "RESULT|%ld|%ld", static_cast<long>(ntsStatus), static_cast<long>(ntsSubstatus));
    if (_pProvider) _pProvider->SendPipeResult(line);

    if (ntsStatus != 0)
    {
        if (_pProvider) _pProvider->SetStatusMessage(L"Unlock failed — check saved Windows password");
        if (ppwszOptionalStatusText)
            AllocCoTaskStr(L"Phone unlock failed. Update saved password in PC Controller Settings or use your normal PIN/Password.", ppwszOptionalStatusText);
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
        DisableThreadLibraryCalls(hInstance);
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
