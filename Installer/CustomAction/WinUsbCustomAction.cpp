#include <windows.h>
#include <knownfolders.h>
#include <msi.h>
#include <msiquery.h>
#include <shlobj.h>
#include <shobjidl.h>

#include <string>
#include <vector>

namespace {
constexpr DWORD PNPUTIL_NO_MORE_ITEMS = 259;

std::wstring GetCustomActionData(MSIHANDLE install)
{
    wchar_t buffer[4096] = {};
    DWORD size = static_cast<DWORD>(sizeof(buffer) / sizeof(buffer[0]));
    if (MsiGetPropertyW(install, L"CustomActionData", buffer, &size) != ERROR_SUCCESS)
    {
        return {};
    }

    return std::wstring(buffer, size);
}

DWORD RunProcess(const std::wstring& fileName, const std::wstring& arguments)
{
    std::wstring commandLine = L"\"" + fileName + L"\" " + arguments;
    std::vector<wchar_t> mutableCommandLine(commandLine.begin(), commandLine.end());
    mutableCommandLine.push_back(L'\0');

    STARTUPINFOW startupInfo = {};
    startupInfo.cb = sizeof(startupInfo);
    PROCESS_INFORMATION processInfo = {};

    if (!CreateProcessW(
            nullptr,
            mutableCommandLine.data(),
            nullptr,
            nullptr,
            FALSE,
            CREATE_NO_WINDOW,
            nullptr,
            nullptr,
            &startupInfo,
            &processInfo))
    {
        return ERROR_INSTALL_FAILURE;
    }

    WaitForSingleObject(processInfo.hProcess, INFINITE);
    DWORD exitCode = ERROR_INSTALL_FAILURE;
    GetExitCodeProcess(processInfo.hProcess, &exitCode);
    CloseHandle(processInfo.hThread);
    CloseHandle(processInfo.hProcess);
    return exitCode;
}

bool GetUserDesktopPath(std::wstring& desktopPath)
{
    PWSTR path = nullptr;
    const HRESULT result = SHGetKnownFolderPath(
        FOLDERID_Desktop,
        0,
        nullptr,
        &path);
    if (FAILED(result))
    {
        return false;
    }

    desktopPath = path;
    CoTaskMemFree(path);
    return true;
}

bool GetShortcutPath(std::wstring& shortcutPath)
{
    std::wstring desktopPath;
    if (!GetUserDesktopPath(desktopPath))
    {
        return false;
    }

    shortcutPath = desktopPath + L"\\PixelSigma.lnk";
    return true;
}
}

extern "C" UINT __declspec(dllexport) InstallWinUsb(MSIHANDLE install)
{
    const std::wstring installFolder = GetCustomActionData(install);
    if (installFolder.empty())
    {
        return ERROR_INSTALL_FAILURE;
    }

    const std::wstring infPath = installFolder + L"PixelSigmaWinUSB.inf";
    const std::wstring certPath = installFolder + L"PixelSigmaWinUSB.cer";
    const std::wstring systemFolder = L"C:\\Windows\\System32\\";
    const std::wstring certUtil = systemFolder + L"certutil.exe";
    const std::wstring pnPUtil = systemFolder + L"pnputil.exe";

    if (RunProcess(certUtil, L"-addstore Root \"" + certPath + L"\"") != ERROR_SUCCESS)
    {
        return ERROR_INSTALL_FAILURE;
    }

    if (RunProcess(certUtil, L"-addstore TrustedPublisher \"" + certPath + L"\"") != ERROR_SUCCESS)
    {
        return ERROR_INSTALL_FAILURE;
    }

    const DWORD pnPUtilResult = RunProcess(
        pnPUtil,
        L"/add-driver \"" + infPath + L"\" /install");

    if (pnPUtilResult == ERROR_SUCCESS ||
        pnPUtilResult == PNPUTIL_NO_MORE_ITEMS ||
        pnPUtilResult == ERROR_SUCCESS_REBOOT_REQUIRED)
    {
        return ERROR_SUCCESS;
    }

    return ERROR_INSTALL_FAILURE;
}

extern "C" UINT __declspec(dllexport) CreateDesktopShortcut(MSIHANDLE install)
{
    const std::wstring installFolder = GetCustomActionData(install);
    if (installFolder.empty())
    {
        return ERROR_INSTALL_FAILURE;
    }

    std::wstring shortcutPath;
    if (!GetShortcutPath(shortcutPath))
    {
        return ERROR_INSTALL_FAILURE;
    }

    const HRESULT coInitializeResult = CoInitializeEx(
        nullptr,
        COINIT_APARTMENTTHREADED);
    if (FAILED(coInitializeResult))
    {
        return ERROR_INSTALL_FAILURE;
    }

    IShellLinkW* shellLink = nullptr;
    IPersistFile* persistFile = nullptr;
    HRESULT result = CoCreateInstance(
        CLSID_ShellLink,
        nullptr,
        CLSCTX_INPROC_SERVER,
        IID_PPV_ARGS(&shellLink));

    if (SUCCEEDED(result))
    {
        const std::wstring executablePath =
            installFolder + L"PixelSigma.exe";
        result = shellLink->SetPath(executablePath.c_str());
        if (SUCCEEDED(result))
        {
            result = shellLink->SetIconLocation(executablePath.c_str(), 0);
        }
    }

    if (SUCCEEDED(result))
    {
        result = shellLink->SetWorkingDirectory(installFolder.c_str());
    }

    if (SUCCEEDED(result))
    {
        result = shellLink->SetDescription(L"PixelSigma");
    }

    if (SUCCEEDED(result))
    {
        result = shellLink->QueryInterface(IID_PPV_ARGS(&persistFile));
    }

    if (SUCCEEDED(result))
    {
        result = persistFile->Save(shortcutPath.c_str(), TRUE);
    }

    if (persistFile != nullptr)
    {
        persistFile->Release();
    }

    if (shellLink != nullptr)
    {
        shellLink->Release();
    }

    CoUninitialize();
    return SUCCEEDED(result) ? ERROR_SUCCESS : ERROR_INSTALL_FAILURE;
}

extern "C" UINT __declspec(dllexport) RemoveDesktopShortcut(MSIHANDLE install)
{
    (void)install;
    std::wstring shortcutPath;
    if (!GetShortcutPath(shortcutPath))
    {
        return ERROR_INSTALL_FAILURE;
    }

    if (!DeleteFileW(shortcutPath.c_str()))
    {
        const DWORD error = GetLastError();
        if (error != ERROR_FILE_NOT_FOUND && error != ERROR_PATH_NOT_FOUND)
        {
            return ERROR_INSTALL_FAILURE;
        }
    }

    return ERROR_SUCCESS;
}
