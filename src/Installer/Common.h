/* Shared by Setup.c and Uninstall.c, which define path[], g_HWND and g_SilentMode first. */

#define k_ProgId L"7Rar.Archive"
#define k_Reg_ProgId L"Software\\Classes\\" k_ProgId
#define k_Reg_Capabilities L"Software\\7Rar\\Capabilities"
#define k_Reg_RegisteredApps L"Software\\RegisteredApplications"

static LPCWSTR const k_ArchiveTypes[] =
{
  L".7z", L".zip", L".zipx", L".rar", L".001", L".r00", L".tar", L".gz", L".tgz", L".bz2", L".tbz2",
  L".xz", L".txz", L".zst", L".tzst", L".lzma", L".z", L".taz", L".cab", L".arj", L".lzh", L".lha",
  L".iso", L".wim", L".swm", L".esd", L".cpio", L".rpm", L".deb", L".xar", L".jar"
};

// Runs a command of Windows PowerShell in the installation folder and waits for it.
static BoolInt RunPowerShell(LPCWSTR command)
{
  WCHAR exe[MAX_PATH + 60];
  WCHAR line[1024];
  STARTUPINFOW si;
  PROCESS_INFORMATION pi;
  DWORD code = 1;
  const UINT len = GetSystemDirectoryW(exe, MAX_PATH);
  if (len == 0 || len >= MAX_PATH)
    return False;
  lstrcatW(exe, L"\\WindowsPowerShell\\v1.0\\powershell.exe");
  lstrcpyW(line, L"powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"");
  lstrcatW(line, command);
  lstrcatW(line, L"\"");
  memset(&si, 0, sizeof(si));
  si.cb = sizeof(si);
  if (!CreateProcessW(exe, line, NULL, NULL, FALSE, CREATE_NO_WINDOW, NULL, path, &si, &pi))
    return False;
  WaitForSingleObject(pi.hProcess, 120 * 1000);
  GetExitCodeProcess(pi.hProcess, &code);
  CloseHandle(pi.hThread);
  CloseHandle(pi.hProcess);
  return code == 0;
}

// The program keeps its files open: replacing them would need a restart of Windows.
static BoolInt WaitForProgramExit(LPCWSTR title)
{
  WCHAR exe[MAX_PATH * 2 + 40];
  if (g_SilentMode)
    return True;
  lstrcpyW(exe, path);
  lstrcatW(exe, L"7Rar.exe");
  for (;;)
  {
    const HANDLE h = CreateFileW(exe, GENERIC_WRITE, FILE_SHARE_READ, NULL, OPEN_EXISTING, 0, NULL);
    if (h != INVALID_HANDLE_VALUE)
    {
      CloseHandle(h);
      return True;
    }
    if (GetLastError() != ERROR_SHARING_VIOLATION)
      return True;
    if (MessageBoxW(g_HWND, L"7Rar is running. Close it, then select Retry.",
        title, MB_ICONWARNING | MB_RETRYCANCEL) != IDRETRY)
      return False;
  }
}
