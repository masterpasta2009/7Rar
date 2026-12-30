using System.Globalization;
using System.IO.Enumeration;

namespace SevenRar.Core;

public sealed class ArchiveEntry
{
    public string Path = "";
    public bool IsDir;
    public long? Size, Packed;
    public DateTime? Modified;
    public bool Encrypted;
    public string Crc = "", Method = "";
}

public sealed class ArchiveListing
{
    public required string ArchivePath;
    public string? Password;
    public Dictionary<string, string> Properties = [];
    public List<ArchiveEntry> Entries = [];
    public List<string> Warnings = [];

    public string Type => Properties.GetValueOrDefault("Type", "");
    public bool IsEncrypted => Entries.Any(e => e.Encrypted);
    public bool CanModify => Type.ToLowerInvariant() is "7z" or "zip" or "tar" or "wim" && !Properties.ContainsKey("Volumes")
        && !Properties.ContainsKey("Read-only");

    /// <summary>If all items are inside one folder, returns the name of that folder.</summary>
    public string? SingleRoot()
    {
        string? root = null;
        foreach (var e in Entries)
        {
            var i = e.Path.IndexOf('\\');
            if (i < 0 && !e.IsDir)
                return null;
            var r = i < 0 ? e.Path : e.Path[..i];
            if (root != null && !root.Equals(r, StringComparison.OrdinalIgnoreCase))
                return null;
            root = r;
        }
        return root;
    }
}

public static class Archive
{
    static readonly HashSet<string> s_ext = new(StringComparer.OrdinalIgnoreCase)
    {
        "7z", "zip", "zipx", "rar", "r00", "cbr", "cbz", "tar", "gz", "gzip", "tgz", "tpz", "bz2", "bzip2", "tbz2", "tbz", "xz", "txz", "zst", "tzst",
        "lzma", "lzma86", "z", "taz", "cab", "iso", "img", "udf", "wim", "swm", "esd", "arj", "lzh", "lha", "cpio", "rpm", "deb", "xar", "pkg", "dmg", "hfs", "hfsx",
        "vhd", "vhdx", "vdi", "vmdk", "qcow", "qcow2", "squashfs", "cramfs", "apfs", "001", "jar", "war", "ear", "apk", "xpi", "chm", "nupkg", "appx", "msix"
    };
    static readonly string[] s_tarExt = ["tgz", "tpz", "tbz2", "tbz", "txz", "tzst", "taz"];
    static readonly string[] s_compressedExt = ["gz", "gzip", "bz2", "bzip2", "xz", "zst", "lzma", "z"];

    static string Ext(string path) => Path.GetExtension(path).TrimStart('.');

    public static bool HasArchiveExtension(string path) => s_ext.Contains(Ext(path)) || IsRevVolume(path);

    public static bool IsRevVolume(string path)
    {
        var e = Ext(path);
        return e.Length > 3 && e.StartsWith("rev", StringComparison.OrdinalIgnoreCase) && e[3..].All(char.IsAsciiDigit);
    }

    public static bool IsVolume(string path) => Ext(path) is { Length: >= 3 } e && e.All(char.IsAsciiDigit);

    /// <summary>name.tar.gz, name.tgz : the archive with one .tar file inside.</summary>
    public static bool IsCompressedTar(string path) =>
        s_tarExt.Contains(Ext(path), StringComparer.OrdinalIgnoreCase)
        || s_compressedExt.Contains(Ext(path), StringComparer.OrdinalIgnoreCase)
            && Path.GetFileNameWithoutExtension(path).EndsWith(".tar", StringComparison.OrdinalIgnoreCase);

    /// <summary>The name for the folder with extracted files: name.7z.001 -> name, name.tar.gz -> name, name.part1.rar -> name</summary>
    public static string BaseName(string path)
    {
        var name = Path.GetFileName(path);
        if (IsVolume(name) || IsRevVolume(name))
            name = Path.GetFileNameWithoutExtension(name);
        var res = Path.GetFileNameWithoutExtension(name);
        if (res.EndsWith(".tar", StringComparison.OrdinalIgnoreCase))
            res = Path.GetFileNameWithoutExtension(res);
        var part = Path.GetExtension(res);
        if (part.StartsWith(".part", StringComparison.OrdinalIgnoreCase) && part.Length > 5 && part[5..].All(char.IsAsciiDigit))
            res = Path.GetFileNameWithoutExtension(res);
        res = res.TrimEnd('.', ' ');
        // the folder can't have the same path as the archive without extension
        return res.Length == 0 || res == Path.GetFileName(path) ? Path.GetFileName(path) + "~" : res;
    }

    public static async Task<ArchiveListing> ListAsync(string path, string? password = null, string? type = null, CancellationToken token = default)
    {
        var res = new ArchiveListing { ArchivePath = path, Password = password };
        ArchiveEntry? e = null;
        var entries = false;
        var head = new List<string>();
        List<string> args = ["l", "-slt", "-sccUTF-8", "-bd", "-spd"];
        if (!string.IsNullOrEmpty(type))
            args.Add("-t" + type);
        args.AddRange(["--", path]);
        var r = await Engine.RunAsync(args, password, token: token, lineReceived: s =>
        {
            if (!entries)
            {
                if (s == "----------")
                    entries = true;
                else
                {
                    head.Add(s);
                    var k = s.IndexOf(" = ", StringComparison.Ordinal);
                    if (k > 0)
                        res.Properties[s[..k]] = s[(k + 3)..];
                }
                return;
            }
            var i = s.IndexOf(" =", StringComparison.Ordinal);
            if (i < 0)
                return;
            var name = s[..i];
            var v = i + 3 <= s.Length ? s[(i + 3)..] : "";
            if (name == "Path")
                res.Entries.Add(e = new ArchiveEntry { Path = v });
            if (e == null)
                return;
            switch (name)
            {
                case "Folder": e.IsDir = v == "+"; break;
                case "Attributes": if (v.StartsWith('D')) e.IsDir = true; break;
                case "Size": if (long.TryParse(v, out var size)) e.Size = size; break;
                case "Packed Size": if (long.TryParse(v, out var packed)) e.Packed = packed; break;
                case "Modified":
                    if (v.Length >= 19 && DateTime.TryParseExact(v[..19], "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
                        e.Modified = t;
                    break;
                case "Encrypted": e.Encrypted = v == "+"; break;
                case "CRC": e.Crc = v; break;
                case "Method": e.Method = v; break;
            }
        });
        r.Lines.AddRange(head);
        if (!r.Ok && !entries)
            throw new EngineException(r);
        res.Warnings = r.Errors;
        // Formats like gzip can have no name
        foreach (var x in res.Entries)
            if (x.Path.Length == 0)
                x.Path = Path.GetFileNameWithoutExtension(path);
        return res;
    }

    /// <summary>(true, null): password is not needed. (false, null): no candidate is correct.</summary>
    public static async Task<(bool found, string? password)> FindPasswordAsync(string path, IEnumerable<string> candidates, CancellationToken token = default)
    {
        ArchiveListing? listing = null;
        try { listing = await ListAsync(path, null, null, token); }
        catch (EngineException x) when (x.Result.Asked || x.Result.WrongPassword) { }
        if (listing is { IsEncrypted: false })
            return (true, null);
        foreach (var c in candidates.Distinct())
        {
            try
            {
                var l = listing ?? await ListAsync(path, c, null, token);
                if (await TestPasswordAsync(l, c, token))
                    return (true, c);
            }
            catch (EngineException) { }
        }
        return (false, null);
    }

    /// <summary>Tests the smallest encrypted file only.</summary>
    static async Task<bool> TestPasswordAsync(ArchiveListing l, string password, CancellationToken token)
    {
        var e = l.Entries.Where(e => e.Encrypted && !e.IsDir).MinBy(e => e.Size ?? long.MaxValue);
        if (e == null)
            return true;
        var r = await Engine.RunAsync(["t", "-sccUTF-8", "-bd", "-spd", l.ArchivePath, "-i!" + e.Path], password, token: token);
        return r.ExitCode == 0;
    }

    public static bool MatchesMask(string mask, string path) =>
        mask.Split([';', ' '], StringSplitOptions.RemoveEmptyEntries)
            .Any(m => FileSystemName.MatchesSimpleExpression(m, Path.GetFileName(path)));
}
