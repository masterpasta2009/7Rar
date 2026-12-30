using System.Diagnostics;
using System.Globalization;

namespace SevenRar.Core;

/// <summary>
/// %TEMP%\7Rar\{process id}-{start time}\{number} : each process has its own folder.
/// So the folders of closed (or crashed) processes can be found and deleted.
/// </summary>
public static class TempFolders
{
    public static string Root { get; set; } = Path.Combine(Path.GetTempPath(), "7Rar");
    public static bool Wipe { get; set; }

    static readonly string s_own = $"{Environment.ProcessId}-{StartTime(Process.GetCurrentProcess())}";
    static int s_count;

    static long StartTime(Process p) => p.StartTime.ToFileTimeUtc();

    public static string Create()
    {
        var dir = Path.Combine(Root, s_own, Interlocked.Increment(ref s_count).ToString(CultureInfo.InvariantCulture));
        Directory.CreateDirectory(dir);
        return dir;
    }

    const string OpenedMark = ".7rar-opened";

    /// <summary>Another program works with the files of this folder. If the user changes them, they are not deleted.</summary>
    public static void MarkOpened(string dir)
    {
        var mark = Path.Combine(dir, OpenedMark);
        File.Delete(mark); // a hidden file can't be overwritten
        File.WriteAllBytes(mark, []);
        File.SetAttributes(mark, FileAttributes.Hidden);
    }

    public static void ClearMark(string dir) => File.Delete(Path.Combine(dir, OpenedMark));

    static bool HasChanges(DirectoryInfo dir)
    {
        var mark = new FileInfo(Path.Combine(dir.FullName, OpenedMark));
        return mark.Exists && dir.EnumerateFiles("*", SearchOption.AllDirectories).Any(f => f.LastWriteTimeUtc > mark.LastWriteTimeUtc);
    }

    /// <summary>Returns false, if some file is still open in another program.</summary>
    public static bool Delete(string dir)
    {
        var full = Path.GetFullPath(dir);
        if (!full.StartsWith(Path.GetFullPath(Root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("It's not a temporary folder: " + dir);
        return DeleteDir(new DirectoryInfo(full));
    }

    static bool DeleteDir(DirectoryInfo dir)
    {
        var ok = true;
        try
        {
            if (!dir.Exists)
                return true;
            if (HasChanges(dir))
                return false;
            // the target of a link is not temporary
            if ((dir.Attributes & FileAttributes.ReparsePoint) == 0)
                foreach (var x in dir.EnumerateFileSystemInfos())
                    ok &= x is DirectoryInfo d ? DeleteDir(d) : DeleteFile((FileInfo)x);
            if (ok)
                dir.Delete();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        return ok;
    }

    static bool DeleteFile(FileInfo file)
    {
        try
        {
            if (file.IsReadOnly)
                file.IsReadOnly = false;
            // staging folders have hard links to files of the user, so only the files of extraction are overwritten
            if (Wipe && (file.Attributes & FileAttributes.ReparsePoint) == 0 && !IsHardLink(file.FullName))
                Overwrite(file);
            file.Delete();
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    static bool IsHardLink(string path)
    {
        using var h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return NativeFile.LinkCount(h) != 1;
    }

    // shortcut: one pass of zeros. It doesn't erase old copies of data on SSD, that requires full disk encryption
    static void Overwrite(FileInfo file)
    {
        using var f = new FileStream(file.FullName, FileMode.Open, FileAccess.Write, FileShare.None, 1);
        var zeros = new byte[1 << 16];
        for (var rem = f.Length; rem > 0; rem -= zeros.Length)
            f.Write(zeros, 0, (int)Math.Min(rem, zeros.Length));
        f.Flush(true);
    }

    /// <summary>Deletes the folders of 7Rar processes that don't exist already.</summary>
    public static void DeleteLeftovers()
    {
        if (!Directory.Exists(Root))
            return;
        foreach (var dir in new DirectoryInfo(Root).EnumerateDirectories())
            if (dir.Name != s_own && !IsAlive(dir.Name))
                DeleteDir(dir);
    }

    public static bool DeleteOwn() => DeleteDir(new DirectoryInfo(Path.Combine(Root, s_own)));

    static bool IsAlive(string name)
    {
        var parts = name.Split('-');
        if (parts.Length != 2 || !int.TryParse(parts[0], out var id) || !long.TryParse(parts[1], out var time))
            return true; // it's not our folder
        try
        {
            using var p = Process.GetProcessById(id);
            return StartTime(p) == time; // process id can be reused
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return true; }
    }
}

static partial class NativeFile
{
    [System.Runtime.InteropServices.LibraryImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandleEx(Microsoft.Win32.SafeHandles.SafeFileHandle file, int infoClass, out StandardInfo info, int size);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct StandardInfo { public long Allocation, End; public uint Links; public int Flags; }

    public static uint LinkCount(Microsoft.Win32.SafeHandles.SafeFileHandle file) =>
        GetFileInformationByHandleEx(file, 1, out var info, 24) ? info.Links : 0;
}
