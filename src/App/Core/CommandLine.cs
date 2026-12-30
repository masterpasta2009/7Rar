using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;

namespace SevenRar.Core;

public enum Verb { Open, Extract, Test, Create, Hash, Backup }

/// <summary>The commands from Explorer menu. See CompressCall.cpp</summary>
public sealed class CommandLine
{
    public Verb Verb;
    public List<string> Paths = [];
    public string Output = "";
    public string Type = "";
    public string Method = "";
    public bool ShowDialog, RemoveDuplicateRoot;
    public Guid BackupId;

    /// <summary>The rules of 7-Zip: '\' has no special meaning before '"', so -o"C:\folder\" is correct. .NET has other rules.</summary>
    public static List<string> Split(string line)
    {
        List<string> res = [];
        var s = new StringBuilder();
        bool quoted = false, any = false;
        foreach (var c in line + " ")
            if (c == '"')
                (quoted, any) = (!quoted, true);
            else if (quoted || c is not (' ' or '\t'))
                s.Append(c);
            else if (s.Length > 0 || any)
            {
                res.Add(s.ToString());
                s.Clear();
                any = false;
            }
        if (quoted)
            res.Add(s.ToString().TrimEnd());
        return res;
    }

    public static CommandLine Parse(IReadOnlyList<string> args)
    {
        var c = new CommandLine();
        if (args.Count == 0)
            return c;
        if (args[0] == "--backup")
        {
            c.Verb = Verb.Backup;
            _ = args.Count > 1 && Guid.TryParse(args[1], out c.BackupId);
            return c;
        }
        var first = 1;
        switch (args[0])
        {
            case "x": c.Verb = Verb.Extract; break;
            case "t": c.Verb = Verb.Test; break;
            case "a": c.Verb = Verb.Create; break;
            case "h": c.Verb = Verb.Hash; break;
            default: first = 0; break;
        }
        var switches = true;
        for (var i = first; i < args.Count; i++)
        {
            var a = args[i];
            if (!switches || !a.StartsWith('-'))
            {
                if (c.Verb == Verb.Create)
                    c.Output = a;
                else
                    c.Paths.Add(a);
            }
            else if (a == "--") switches = false;
            else if (a == "-ad") c.ShowDialog = true;
            else if (a == "-spe") c.RemoveDuplicateRoot = true;
            else if (a.StartsWith("-ai#", StringComparison.Ordinal)) c.Paths.AddRange(ReadMap(a[4..]));
            else if (a.StartsWith("-i#", StringComparison.Ordinal)) c.Paths.AddRange(ReadMap(a[3..]));
            else if (a.StartsWith("-scrc", StringComparison.Ordinal)) c.Method = a[5..];
            else if (a.StartsWith("-o", StringComparison.Ordinal)) c.Output = a[2..];
            else if (a.StartsWith("-t", StringComparison.Ordinal)) c.Type = a[2..];
        }
        return c;
    }

    /// <summary>name:size:event. The first wchar is 0, then there are zero-terminated strings.</summary>
    static string[] ReadMap(string s)
    {
        var p = s.Split(':');
        if (p.Length != 3 || !long.TryParse(p[1], out var size) || size is < 2 or > 1 << 28)
            return [];
        using var map = MemoryMappedFile.OpenExisting(p[0], MemoryMappedFileRights.Read);
        using var view = map.CreateViewAccessor(0, size, MemoryMappedFileAccess.Read);
        var data = new byte[size];
        view.ReadArray(0, data, 0, data.Length);
        using (var e = EventWaitHandle.OpenExisting(p[2]))
            e.Set(); // Explorer waits for it before it closes the map
        return new string(MemoryMarshal.Cast<byte, char>(data)).Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }
}
