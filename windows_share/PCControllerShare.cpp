#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <shellapi.h>
#include <shlobj.h>

#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Foundation.Collections.h>
#include <winrt/Windows.ApplicationModel.h>
#include <winrt/Windows.ApplicationModel.Activation.h>
#include <winrt/Windows.ApplicationModel.DataTransfer.h>
#include <winrt/Windows.ApplicationModel.DataTransfer.ShareTarget.h>
#include <winrt/Windows.Storage.h>
#include <winrt/Windows.Storage.Streams.h>

#include <cstdint>
#include <string>
#include <vector>

using namespace winrt::Windows::Foundation;
using namespace winrt::Windows::Foundation::Collections;
using namespace winrt::Windows::ApplicationModel;
using namespace winrt::Windows::ApplicationModel::Activation;
using namespace winrt::Windows::ApplicationModel::DataTransfer;
using namespace winrt::Windows::ApplicationModel::DataTransfer::ShareTarget;
using namespace winrt::Windows::Storage;
using namespace winrt::Windows::Storage::Streams;

namespace
{
    const wchar_t* kPipeName = L"\\\\.\\pipe\\PCController_CmdPipe_v4";

    std::string WideToUtf8(const std::wstring& w)
    {
        if (w.empty()) return std::string();
        int len = WideCharToMultiByte(CP_UTF8, 0, w.data(), static_cast<int>(w.size()), nullptr, 0, nullptr, nullptr);
        if (len <= 0) return std::string();
        std::string out(static_cast<size_t>(len), '\0');
        WideCharToMultiByte(CP_UTF8, 0, w.data(), static_cast<int>(w.size()), &out[0], len, nullptr, nullptr);
        return out;
    }

    std::string Base64Encode(const std::string& input)
    {
        static const char kTable[] = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
        std::string out;
        out.reserve(((input.size() + 2) / 3) * 4);
        size_t i = 0;
        while (i < input.size())
        {
            uint32_t octetA = static_cast<unsigned char>(input[i++]);
            bool hasB = (i < input.size());
            uint32_t octetB = hasB ? static_cast<unsigned char>(input[i++]) : 0;
            bool hasC = (i < input.size());
            uint32_t octetC = hasC ? static_cast<unsigned char>(input[i++]) : 0;

            uint32_t triple = (octetA << 16) | (octetB << 8) | octetC;
            out.push_back(kTable[(triple >> 18) & 0x3F]);
            out.push_back(kTable[(triple >> 12) & 0x3F]);
            out.push_back(hasB ? kTable[(triple >> 6) & 0x3F] : '=');
            out.push_back(hasC ? kTable[triple & 0x3F] : '=');
        }
        return out;
    }

    bool FileOrDirExists(const std::wstring& path)
    {
        if (path.empty()) return false;
        DWORD attrs = GetFileAttributesW(path.c_str());
        return attrs != INVALID_FILE_ATTRIBUTES;
    }

    bool RegularFileExists(const std::wstring& path)
    {
        if (path.empty()) return false;
        DWORD attrs = GetFileAttributesW(path.c_str());
        return attrs != INVALID_FILE_ATTRIBUTES && (attrs & FILE_ATTRIBUTE_DIRECTORY) == 0;
    }

    std::wstring BaseName(const std::wstring& path)
    {
        size_t pos = path.find_last_of(L"\\/");
        if (pos == std::wstring::npos) return path;
        return path.substr(pos + 1);
    }

    std::wstring TrimWhitespace(const std::wstring& s)
    {
        size_t start = 0;
        while (start < s.size() && (s[start] == L' ' || s[start] == L'\t' || s[start] == L'\r' || s[start] == L'\n'))
        {
            ++start;
        }
        size_t end = s.size();
        while (end > start && (s[end - 1] == L' ' || s[end - 1] == L'\t' || s[end - 1] == L'\r' || s[end - 1] == L'\n'))
        {
            --end;
        }
        return s.substr(start, end - start);
    }

    std::wstring ExtractExeFromCommand(const std::wstring& raw)
    {
        std::wstring s = TrimWhitespace(raw);
        if (s.empty()) return std::wstring();
        if (s[0] == L'"')
        {
            size_t endQuote = s.find(L'"', 1);
            if (endQuote != std::wstring::npos && endQuote > 1)
            {
                return s.substr(1, endQuote - 1);
            }
        }
        size_t space = s.find(L' ');
        return (space == std::wstring::npos) ? s : s.substr(0, space);
    }

    std::wstring ReadHkcuRegString(const wchar_t* subKey, const wchar_t* valueName)
    {
        HKEY hKey = nullptr;
        if (RegOpenKeyExW(HKEY_CURRENT_USER, subKey, 0, KEY_READ, &hKey) != ERROR_SUCCESS)
        {
            return std::wstring();
        }
        wchar_t buf[2048] = {};
        DWORD bufBytes = sizeof(buf) - sizeof(wchar_t);
        DWORD type = 0;
        LONG rc = RegQueryValueExW(hKey, valueName, nullptr, &type, reinterpret_cast<LPBYTE>(buf), &bufBytes);
        RegCloseKey(hKey);
        if (rc != ERROR_SUCCESS || (type != REG_SZ && type != REG_EXPAND_SZ))
        {
            return std::wstring();
        }
        return std::wstring(buf);
    }

    std::wstring FindMainExe()
    {
        std::wstring recorded = ReadHkcuRegString(L"Software\\PCController", L"ExePath");
        if (RegularFileExists(recorded)) return recorded;

        wchar_t* localAppData = nullptr;
        if (SUCCEEDED(SHGetKnownFolderPath(FOLDERID_LocalAppData, 0, nullptr, &localAppData)) && localAppData != nullptr)
        {
            std::wstring stdPath = std::wstring(localAppData) + L"\\Programs\\PCController\\PCController.exe";
            CoTaskMemFree(localAppData);
            if (RegularFileExists(stdPath)) return stdPath;
        }

        const wchar_t* runNames[] = { L"PCControllerApp", L"PCController" };
        for (const wchar_t* valName : runNames)
        {
            std::wstring exe = ExtractExeFromCommand(ReadHkcuRegString(L"Software\\Microsoft\\Windows\\CurrentVersion\\Run", valName));
            if (RegularFileExists(exe)) return exe;
        }

        std::wstring shellExe = ExtractExeFromCommand(ReadHkcuRegString(L"Software\\Classes\\*\\shell\\PCControllerSend\\command", nullptr));
        if (RegularFileExists(shellExe)) return shellExe;

        return std::wstring();
    }

    bool SendPipeLine(const std::string& utf8Line)
    {
        std::string payload = utf8Line + "\n";
        for (int attempt = 0; attempt < 3; ++attempt)
        {
            HANDLE hPipe = CreateFileW(
                kPipeName,
                GENERIC_WRITE,
                0,
                nullptr,
                OPEN_EXISTING,
                0,
                nullptr);
            if (hPipe != INVALID_HANDLE_VALUE)
            {
                DWORD written = 0;
                BOOL ok = WriteFile(hPipe, payload.data(), static_cast<DWORD>(payload.size()), &written, nullptr);
                FlushFileBuffers(hPipe);
                CloseHandle(hPipe);
                if (ok && written == payload.size())
                {
                    return true;
                }
            }
            Sleep(120);
        }
        return false;
    }

    bool SendPipePaths(const std::vector<std::wstring>& paths)
    {
        std::string line = "SEND";
        for (const std::wstring& p : paths)
        {
            line.push_back('|');
            line += Base64Encode(WideToUtf8(p));
        }
        return SendPipeLine(line);
    }

    bool EnsureMainAppRunning(bool waitForPipe, const std::wstring& args)
    {
        std::wstring exe = FindMainExe();
        if (!RegularFileExists(exe)) return false;

        std::wstring cmd = L"\"" + exe + L"\"";
        if (!args.empty())
        {
            cmd += L" ";
            cmd += args;
        }
        std::vector<wchar_t> cmdBuf(cmd.begin(), cmd.end());
        cmdBuf.push_back(L'\0');

        STARTUPINFOW si = {};
        si.cb = sizeof(si);
        PROCESS_INFORMATION pi = {};
        if (!CreateProcessW(exe.c_str(), cmdBuf.data(), nullptr, nullptr, FALSE, 0, nullptr, nullptr, &si, &pi))
        {
            return false;
        }
        CloseHandle(pi.hThread);
        CloseHandle(pi.hProcess);

        if (waitForPipe)
        {
            for (int i = 0; i < 20; ++i)
            {
                Sleep(200);
                if (WaitNamedPipeW(kPipeName, 150))
                {
                    return true;
                }
            }
        }
        return true;
    }

    std::wstring GetSharedTempDir()
    {
        wchar_t tempBuf[MAX_PATH + 4] = {};
        DWORD len = GetTempPathW(MAX_PATH, tempBuf);
        if (len == 0 || len > MAX_PATH) return std::wstring();
        std::wstring dir = std::wstring(tempBuf) + L"PCControllerShared";
        CreateDirectoryW(dir.c_str(), nullptr);
        return dir;
    }

    std::wstring SaveWinRtStreamToTemp(IRandomAccessStreamWithContentType const& stream, const std::wstring& rawFileName)
    {
        try
        {
            std::wstring dir = GetSharedTempDir();
            if (dir.empty()) return std::wstring();

            std::wstring safeName = BaseName(rawFileName);
            if (safeName.empty())
            {
                safeName = L"shared_" + std::to_wstring(GetTickCount64());
            }
            std::wstring dest = dir + L"\\" + safeName;

            HANDLE hFile = CreateFileW(dest.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
            if (hFile == INVALID_HANDLE_VALUE) return std::wstring();

            DataReader reader(stream);
            while (true)
            {
                uint32_t loaded = reader.LoadAsync(65536).get();
                if (loaded == 0) break;
                std::vector<uint8_t> buf(loaded);
                reader.ReadBytes(winrt::array_view<uint8_t>(buf));
                DWORD written = 0;
                if (!WriteFile(hFile, buf.data(), loaded, &written, nullptr) || written != loaded)
                {
                    CloseHandle(hFile);
                    DeleteFileW(dest.c_str());
                    return std::wstring();
                }
            }
            CloseHandle(hFile);
            reader.Close();
            stream.Close();
            return dest;
        }
        catch (...)
        {
            return std::wstring();
        }
    }

    void HandleShareOperation(ShareOperation const& op)
    {
        std::vector<std::wstring> paths;
        std::wstring textPayload;

        try
        {
            DataPackageView data = op.Data();

            if (data.Contains(StandardDataFormats::StorageItems()))
            {
                IVectorView<IStorageItem> items = data.GetStorageItemsAsync().get();
                if (items)
                {
                    for (IStorageItem const& item : items)
                    {
                        if (!item) continue;
                        std::wstring itemPath(item.Path());
                        if (FileOrDirExists(itemPath))
                        {
                            paths.push_back(itemPath);
                        }
                        else if (auto sf = item.try_as<StorageFile>())
                        {
                            IRandomAccessStreamWithContentType src = sf.OpenReadAsync().get();
                            std::wstring saved = SaveWinRtStreamToTemp(src, std::wstring(sf.Name()));
                            if (!saved.empty()) paths.push_back(saved);
                        }
                    }
                }
            }
            else if (data.Contains(StandardDataFormats::Bitmap()))
            {
                RandomAccessStreamReference bmpRef = data.GetBitmapAsync().get();
                if (bmpRef)
                {
                    IRandomAccessStreamWithContentType src = bmpRef.OpenReadAsync().get();
                    std::wstring fname = L"SharedImage_" + std::to_wstring(GetTickCount64()) + L".png";
                    std::wstring saved = SaveWinRtStreamToTemp(src, fname);
                    if (!saved.empty()) paths.push_back(saved);
                }
            }
            else if (data.Contains(StandardDataFormats::WebLink()))
            {
                Uri uri = data.GetWebLinkAsync().get();
                if (uri) textPayload = std::wstring(uri.AbsoluteUri());
            }
            else if (data.Contains(StandardDataFormats::ApplicationLink()))
            {
                Uri uri = data.GetApplicationLinkAsync().get();
                if (uri) textPayload = std::wstring(uri.AbsoluteUri());
            }
            else if (data.Contains(StandardDataFormats::Text()))
            {
                textPayload = std::wstring(data.GetTextAsync().get());
            }
        }
        catch (...)
        {
        }

        try { op.ReportDataRetrieved(); } catch (...) {}
        try { op.ReportCompleted(); } catch (...) {}

        if (!paths.empty())
        {
            if (!SendPipePaths(paths))
            {
                std::wstring launchArgs = L"--send";
                for (const std::wstring& p : paths)
                {
                    launchArgs += L" \"";
                    launchArgs += p;
                    launchArgs += L"\"";
                }
                if (EnsureMainAppRunning(true, launchArgs))
                {
                    Sleep(200);
                }
            }
        }
        else if (!TrimWhitespace(textPayload).empty())
        {
            std::string clipLine = "CLIP|" + Base64Encode(WideToUtf8(textPayload));
            if (!SendPipeLine(clipLine))
            {
                if (EnsureMainAppRunning(true, L"--minimized"))
                {
                    SendPipeLine(clipLine);
                }
            }
        }
    }
}

int WINAPI wWinMain(HINSTANCE, HINSTANCE, PWSTR, int)
{
    winrt::init_apartment();

    try
    {
        IActivatedEventArgs act = AppInstance::GetActivatedEventArgs();
        if (act && act.Kind() == ActivationKind::ShareTarget)
        {
            if (auto shareArgs = act.try_as<ShareTargetActivatedEventArgs>())
            {
                ShareOperation op = shareArgs.ShareOperation();
                if (op)
                {
                    HandleShareOperation(op);
                    return 0;
                }
            }
        }
    }
    catch (...)
    {
    }

    EnsureMainAppRunning(false, std::wstring());
    SendPipeLine("SHOW");
    return 0;
}
