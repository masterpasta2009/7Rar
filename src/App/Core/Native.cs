using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SevenRar.Core;

public static partial class Native
{
    // ---- child processes

    [LibraryImport("kernel32.dll")] private static partial IntPtr GetCommandLineW();
    public static string RawCommandLine => Marshal.PtrToStringUni(GetCommandLineW()) ?? "";

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int MessageBoxW(IntPtr hwnd, string text, string caption, uint type);

    // ---- window AppUserModelID

    [StructLayout(LayoutKind.Sequential)] struct PropertyKey { public Guid Format; public uint Id; }
    [StructLayout(LayoutKind.Sequential)] struct PropVariant { public ushort Type; public ushort R1, R2, R3; public IntPtr Data; public IntPtr Data2; }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore
    {
        void GetCount(out uint count);
        void GetAt(uint index, out PropertyKey key);
        void GetValue(ref PropertyKey key, out PropVariant value);
        void SetValue(ref PropertyKey key, ref PropVariant value);
        void Commit();
    }

    [DllImport("shell32.dll", PreserveSig = false)]
    static extern void SHGetPropertyStoreForWindow(IntPtr hwnd, ref Guid iid, out IPropertyStore store);

    [LibraryImport("kernel32.dll")]
    private static partial int GetCurrentPackageFullName(ref uint length, IntPtr name);

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr GetCurrentProcess();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessWorkingSetSize(IntPtr process, IntPtr min, IntPtr max);

    /// <summary>Returns resident memory to Windows while 7Rar is idle. The pages are loaded again when needed.</summary>
    public static void TrimWorkingSet()
    {
        try { _ = SetProcessWorkingSetSize(GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1)); }
        catch (DllNotFoundException) { }
    }

    /// <summary>Windows 11 menu starts the program inside its context-menu package. Such a process has the package's
    /// AppUserModelID, and the taskbar shows the package's logo (a grey placeholder) instead of the icon of the window.</summary>
    public static bool HasPackageIdentity
    {
        get { uint length = 0; return GetCurrentPackageFullName(ref length, IntPtr.Zero) != 15700; } // APPMODEL_ERROR_NO_PACKAGE
    }

    public static void SetWindowAppId(IntPtr hwnd, string appId)
    {
        var iid = typeof(IPropertyStore).GUID;
        SHGetPropertyStoreForWindow(hwnd, ref iid, out var store);
        var key = new PropertyKey { Format = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), Id = 5 };
        var text = Marshal.StringToCoTaskMemUni(appId);
        try
        {
            var value = new PropVariant { Type = 31, Data = text }; // VT_LPWSTR
            store.SetValue(ref key, ref value);
            store.Commit();
        }
        finally { Marshal.FreeCoTaskMem(text); }
        Marshal.FinalReleaseComObject(store);
    }

    [LibraryImport("ntdll.dll")] private static partial int NtSuspendProcess(IntPtr process);
    [LibraryImport("ntdll.dll")] private static partial int NtResumeProcess(IntPtr process);

    public static void Suspend(Process p, bool suspend)
    {
        try { _ = suspend ? NtSuspendProcess(p.Handle) : NtResumeProcess(p.Handle); }
        catch (InvalidOperationException) { } // it has already finished
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateJobObjectW", SetLastError = true)]
    private static partial IntPtr CreateJobObject(IntPtr attributes, IntPtr name);
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(IntPtr job, int infoClass, in JobLimits info, int size);
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    // JOBOBJECT_EXTENDED_LIMIT_INFORMATION for x64
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct JobLimits { [FieldOffset(16)] public uint LimitFlags; }

    private static readonly Lazy<IntPtr> s_job = new(() =>
    {
        var job = CreateJobObject(0, 0);
        var limits = new JobLimits { LimitFlags = 0x2000 }; // KILL_ON_JOB_CLOSE
        SetInformationJobObject(job, 9, limits, Marshal.SizeOf<JobLimits>());
        return job;
    });

    /// <summary>Windows stops the engine, if 7Rar was closed or crashed.</summary>
    public static void KillWithParent(Process p)
    {
        try { AssignProcessToJobObject(s_job.Value, p.Handle); }
        catch (InvalidOperationException) { }
    }

    // ---- DPAPI: only the same Windows user can decrypt the data

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob { public int Size; public IntPtr Data; }

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptProtectData(in Blob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);
    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptUnprotectData(in Blob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);

    public static unsafe byte[] Protect(byte[] data, bool protect)
    {
        const int uiForbidden = 1;
        fixed (byte* p = data)
        {
            var input = new Blob { Size = data.Length, Data = (IntPtr)p };
            if (!(protect
                ? CryptProtectData(input, 0, 0, 0, 0, uiForbidden, out var output)
                : CryptUnprotectData(input, 0, 0, 0, 0, uiForbidden, out output)))
                throw new Win32Exception();
            try
            {
                var res = new byte[output.Size];
                Marshal.Copy(output.Data, res, 0, res.Length);
                new Span<byte>((void*)output.Data, output.Size).Clear();
                return res;
            }
            finally { Marshal.FreeHGlobal(output.Data); }
        }
    }

    // ---- files

    [LibraryImport("kernel32.dll", EntryPoint = "CreateHardLinkW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CreateHardLink(string newPath, string existingPath, IntPtr attributes);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FileOp
    {
        public IntPtr Hwnd;
        public uint Func;
        public string From;
        public string? To;
        public ushort Flags;
        public int Aborted;
        public IntPtr NameMappings;
        public string? Title;
    }

    [DllImport("shell32.dll", EntryPoint = "SHFileOperationW", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref FileOp op);

    /// <summary>Moves files to the Recycle Bin. Windows asks the user before permanent deletion, if a file doesn't fit there.</summary>
    public static bool Recycle(IEnumerable<string> paths, IntPtr hwnd = 0)
    {
        const uint delete = 3;
        const ushort allowUndo = 0x40, noConfirmation = 0x10, wantNukeWarning = 0x4000;
        var op = new FileOp
        {
            Hwnd = hwnd,
            Func = delete,
            From = string.Join('\0', paths) + "\0",
            Flags = allowUndo | noConfirmation | wantNukeWarning,
        };
        return SHFileOperation(ref op) == 0 && op.Aborted == 0;
    }

    // ---- GPU

    [LibraryImport("d3d11.dll")]
    private static partial int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software, uint flags,
        in uint levels, uint numLevels, uint sdkVersion, IntPtr device, out uint level, IntPtr context);

    /// <summary>The engine needs Direct3D 11.0 hardware device for GPU compression.</summary>
    public static bool HasGpu()
    {
        try
        {
            const uint level11 = 0xB000;
            const int hardware = 1;
            return D3D11CreateDevice(0, hardware, 0, 0, level11, 1, 7, 0, out _, 0) >= 0;
        }
        catch (DllNotFoundException) { return false; }
    }
}
