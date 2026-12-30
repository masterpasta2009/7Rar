// Shows the commands of Windows 11 menu for the files, and runs one of them. It doesn't need the registration of 7RarShell.dll.
// ShellTests.exe <7RarShell.dll> <command or ""> <file>...
using System.Runtime.InteropServices;

if (args.Length < 3)
{
    Console.WriteLine("ShellTests.exe <7RarShell.dll> <command or \"\"> <file>...");
    return 2;
}
var getClass = Marshal.GetDelegateForFunctionPointer<GetClass>(NativeLibrary.GetExport(NativeLibrary.Load(Path.GetFullPath(args[0])), "DllGetClassObject"));
var clsid = new Guid("E1F3B0C2-7A52-4D1B-9C55-37A2526172A1");
Marshal.ThrowExceptionForHR(getClass(clsid, typeof(IClassFactory).GUID, out var f));
Marshal.ThrowExceptionForHR(((IClassFactory)f).CreateInstance(null, typeof(IExplorerCommand).GUID, out var o));

var pidls = args[2..].Select(p => { Marshal.ThrowExceptionForHR(SHParseDisplayName(Path.GetFullPath(p), 0, out var id, 0, out _)); return id; }).ToArray();
Marshal.ThrowExceptionForHR(SHCreateShellItemArrayFromIDLists(pidls.Length, pidls, out var items));
var found = args[1].Length == 0;
Show((IExplorerCommand)o, "");
Thread.Sleep(500);
return found ? 0 : 1;

void Show(IExplorerCommand c, string indent)
{
    c.GetFlags(out var flags);
    c.GetState(items, true, out var state);
    var title = c.GetTitle(items, out var t) == 0 && t != 0 ? Marshal.PtrToStringUni(t) : "";
    Console.WriteLine($"{indent}{title}{(state == 0 ? "" : $"  [state {state}]")}{((flags & 8) != 0 ? "---" : "")}");
    if (title == args[1] && !found)
    {
        found = true;
        Console.WriteLine($"{indent}  invoke: {c.Invoke(items, null):x}");
    }
    if ((flags & 1) == 0 || c.EnumSubCommands(out var e) != 0 || e == null)
        return;
    while (e.Next(1, out var sub, out var n) == 0 && n == 1)
        Show(sub, indent + "  ");
}

[DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHParseDisplayName(string name, IntPtr ctx, out IntPtr pidl, uint attributes, out uint res);
[DllImport("shell32.dll")] static extern int SHCreateShellItemArrayFromIDLists(int count, IntPtr[] pidls, out IntPtr items);

delegate int GetClass(in Guid clsid, in Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object res);

[ComImport, Guid("00000001-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IClassFactory
{
    [PreserveSig] int CreateInstance([MarshalAs(UnmanagedType.IUnknown)] object? outer, in Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object res);
}

[ComImport, Guid("a08ce4d0-fa25-44ab-b57c-c7b1c323e0b9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IExplorerCommand
{
    [PreserveSig] int GetTitle(IntPtr items, out IntPtr name);
    [PreserveSig] int GetIcon(IntPtr items, out IntPtr icon);
    [PreserveSig] int GetToolTip(IntPtr items, out IntPtr tip);
    [PreserveSig] int GetCanonicalName(out Guid name);
    [PreserveSig] int GetState(IntPtr items, [MarshalAs(UnmanagedType.Bool)] bool okToBeSlow, out uint state);
    [PreserveSig] int Invoke(IntPtr items, [MarshalAs(UnmanagedType.IUnknown)] object? ctx);
    [PreserveSig] int GetFlags(out uint flags);
    [PreserveSig] int EnumSubCommands(out IEnumExplorerCommand? res);
}

[ComImport, Guid("a88826f8-186f-4987-aade-ea0cef8fbfe8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IEnumExplorerCommand
{
    [PreserveSig] int Next(uint count, out IExplorerCommand cmd, out uint fetched);
}
