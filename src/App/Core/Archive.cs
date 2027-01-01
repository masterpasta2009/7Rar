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
            var i = e.Path.IndexOfAny(['\\', '/']);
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

public delegate void ArchiveEntryHandler(ReadOnlySpan<char> path, bool isDir, bool hasSize, long size, bool hasPacked, long packed,
    bool hasModified, DateTime modified, ReadOnlySpan<char> crc, bool encrypted, ReadOnlySpan<char> method);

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

    public static async Task<ArchiveListing> ListAsync(string path, string? password = null, string? type = null, CancellationToken token = default, Action<ArchiveEntry>? onEntry = null)
    {
        try
        {
            return await ListOnceAsync(path, password, type, token, onEntry, true);
        }
        catch (EngineException e) when (e.Result.ExitCode == 7 && e.Result.Message.Contains("Unknown switch", StringComparison.Ordinal))
        {
            return await ListOnceAsync(path, password, type, token, onEntry, false);
        }
    }

    public static async Task<ArchiveListing> ListCompactAsync(string path, string? password, string? type, CancellationToken token, ArchiveEntryHandler onEntry, Action<int>? onCount = null)
    {
        try
        {
            return await ListOnceCompactAsync(path, password, type, token, onEntry, onCount);
        }
        catch (EngineException e) when (e.Result.ExitCode == 7 && e.Result.Message.Contains("Unknown switch", StringComparison.Ordinal))
        {
            return await ListOnceAsync(path, password, type, token, entry => onEntry(
                entry.Path, entry.IsDir, entry.Size.HasValue, entry.Size ?? 0, entry.Packed.HasValue, entry.Packed ?? 0,
                entry.Modified.HasValue, entry.Modified ?? default, entry.Crc, entry.Encrypted, entry.Method), false);
        }
    }

    static async Task<ArchiveListing> ListOnceCompactAsync(string path, string? password, string? type, CancellationToken token, ArchiveEntryHandler onEntry, Action<int>? onCount)
    {
        var res = new ArchiveListing { ArchivePath = path, Password = password };
        var entries = false;
        var head = new List<string>();
        List<string> args = ["l", "-slc", "-sccUTF-8", "-bd", "-spd"];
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
                    {
                        if (s.AsSpan(0, k).SequenceEqual("Entries"))
                        {
                            if (int.TryParse(s.AsSpan(k + 3), out var entryCount))
                                onCount?.Invoke(entryCount);
                        }
                        else
                            res.Properties[s[..k]] = s[(k + 3)..];
                    }
                }
                return;
            }
            var line = s.AsSpan();
            if (line.Length == 0 || line[0] is not ('D' or 'F'))
                return;
            Span<int> cuts = stackalloc int[7];
            int count = 0;
            for (var k = 0; k < line.Length && count < cuts.Length; k++)
                if (line[k] == '\t')
                    cuts[count++] = k;
            if (count < cuts.Length)
                return;
            var dir = line[..cuts[0]];
            var size = line[(cuts[0] + 1)..cuts[1]];
            var packed = line[(cuts[1] + 1)..cuts[2]];
            var modified = line[(cuts[2] + 1)..cuts[3]];
            var crc = line[(cuts[3] + 1)..cuts[4]];
            var encrypted = line[(cuts[4] + 1)..cuts[5]];
            var method = line[(cuts[5] + 1)..cuts[6]];
            ReadOnlySpan<char> name = line[(cuts[6] + 1)..];
            string? fallback = null;
            if (name.IsEmpty)
            {
                fallback = Path.GetFileNameWithoutExtension(path);
                name = fallback;
            }
            long sz = 0, packedSize = 0;
            bool hasSize = TryParseSize(size, out sz);
            bool hasPacked = TryParseSize(packed, out packedSize);
            DateTime modTime = default;
            bool hasModified = modified.Length >= 19 && TryParseTimestamp(modified, out modTime);
            onEntry(name, dir.Length > 0 && dir[0] == 'D', hasSize, sz, hasPacked, packedSize, hasModified, modTime,
                crc, encrypted.Length > 0 && encrypted[0] == '+', method);
        });
        r.Lines.AddRange(head);
        if (!r.Ok && !entries)
            throw new EngineException(r);
        res.Warnings = r.Errors;
        return res;
    }

    static int Digits(ReadOnlySpan<char> v, int start, int count)
    {
        var n = 0;
        for (var i = 0; i < count; i++)
        {
            var c = v[start + i];
            if (c is < '0' or > '9')
                return -1;
            n = n * 10 + (c - '0');
        }
        return n;
    }

    static bool TryParseSize(ReadOnlySpan<char> v, out long value)
    {
        value = 0;
        if (v.IsEmpty)
            return false;
        long n = 0;
        for (var i = 0; i < v.Length; i++)
        {
            var c = v[i];
            if (c is < '0' or > '9')
                return false;
            var d = c - '0';
            if (n > (long.MaxValue - d) / 10)
                return false;
            n = n * 10 + d;
        }
        value = n;
        return true;
    }

    static bool TryParseTimestamp(ReadOnlySpan<char> v, out DateTime value)
    {
        value = default;
        if (v.Length < 19)
            return false;
        var year = Digits(v, 0, 4);
        var month = Digits(v, 5, 2);
        var day = Digits(v, 8, 2);
        var hour = Digits(v, 11, 2);
        var minute = Digits(v, 14, 2);
        var second = Digits(v, 17, 2);
        if (year is < 1 or > 9999 || month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month)
            || hour is < 0 or > 23 || minute is < 0 or > 59 || second is < 0 or > 59)
            return false;
        value = new DateTime(year, month, day, hour, minute, second);
        return true;
    }

    static async Task<ArchiveListing> ListOnceAsync(string path, string? password, string? type, CancellationToken token, Action<ArchiveEntry>? onEntry, bool compact)
    {
        var res = new ArchiveListing { ArchivePath = path, Password = password };
        ArchiveEntry? e = null, pending = null;
        void Deliver(ArchiveEntry entry)
        {
            if (onEntry != null)
                onEntry(entry);
            else
                res.Entries.Add(entry);
        }
        void Flush()
        {
            if (pending == null)
                return;
            // Formats like gzip can have no name
            if (pending.Path.Length == 0)
                pending.Path = Path.GetFileNameWithoutExtension(path);
            Deliver(pending);
            pending = null;
        }
        var entries = false;
        var head = new List<string>();
        var methods = new List<string>();
        string InternMethod(ReadOnlySpan<char> v)
        {
            foreach (var m in methods)
                if (v.SequenceEqual(m))
                    return m;
            var s = v.ToString();
            methods.Add(s);
            return s;
        }
        List<string> args = ["l", compact ? "-slc" : "-slt", "-sccUTF-8", "-bd", "-spd"];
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
                    {
                        if (compact && s.AsSpan(0, k).SequenceEqual("Entries"))
                        {
                            if (int.TryParse(s.AsSpan(k + 3), out var count) && count > res.Entries.Capacity)
                                res.Entries.Capacity = count;
                        }
                        else
                            res.Properties[s[..k]] = s[(k + 3)..];
                    }
                }
                return;
            }
            if (compact)
            {
                var line = s.AsSpan();
                if (line.Length == 0 || line[0] is not ('D' or 'F'))
                    return;
                Span<int> cuts = stackalloc int[7];
                int count = 0;
                for (var k = 0; k < line.Length && count < cuts.Length; k++)
                    if (line[k] == '\t')
                        cuts[count++] = k;
                if (count < cuts.Length)
                    return;
                var dir = line[..cuts[0]];
                var size = line[(cuts[0] + 1)..cuts[1]];
                var packed = line[(cuts[1] + 1)..cuts[2]];
                var modified = line[(cuts[2] + 1)..cuts[3]];
                var crc = line[(cuts[3] + 1)..cuts[4]];
                var encrypted = line[(cuts[4] + 1)..cuts[5]];
                var method = line[(cuts[5] + 1)..cuts[6]];
                var name = line[(cuts[6] + 1)..];
                var entry = new ArchiveEntry
                {
                    Path = name.Length == 0 ? Path.GetFileNameWithoutExtension(path) : name.ToString(),
                    IsDir = dir.Length > 0 && dir[0] == 'D',
                    Encrypted = encrypted.Length > 0 && encrypted[0] == '+',
                    Method = method.Length == 0 ? "" : InternMethod(method),
                };
                if (size.Length > 0 && TryParseSize(size, out var sz))
                    entry.Size = sz;
                if (packed.Length > 0 && TryParseSize(packed, out var packedSize))
                    entry.Packed = packedSize;
                if (modified.Length >= 19 && TryParseTimestamp(modified, out var t))
                    entry.Modified = t;
                if (crc.Length > 0)
                    entry.Crc = crc.ToString();
                Deliver(entry);
                return;
            }
            var i = s.IndexOf(" =", StringComparison.Ordinal);
            if (i < 0)
                return;
            var name2 = s.AsSpan(0, i);
            var v = s.AsSpan(i + 3 <= s.Length ? i + 3 : s.Length);
            if (name2.SequenceEqual("Path"))
            {
                Flush();
                pending = e = new ArchiveEntry { Path = v.ToString() };
                return;
            }
            if (e == null)
                return;
            if (name2.SequenceEqual("Folder"))
                e.IsDir = v.Length == 1 && v[0] == '+';
            else if (name2.SequenceEqual("Attributes"))
                e.IsDir = v.Length > 0 && v[0] == 'D';
            else if (name2.SequenceEqual("Size"))
                e.Size = long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var size) ? size : e.Size;
            else if (name2.SequenceEqual("Packed Size"))
                e.Packed = long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var packed) ? packed : e.Packed;
            else if (name2.SequenceEqual("Modified"))
                e.Modified = v.Length >= 19 && DateTime.TryParseExact(v[..19], "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : e.Modified;
            else if (name2.SequenceEqual("Encrypted"))
                e.Encrypted = v.Length == 1 && v[0] == '+';
            else if (name2.SequenceEqual("CRC"))
                e.Crc = v.ToString();
            else if (name2.SequenceEqual("Method"))
                e.Method = InternMethod(v);
        });
        if (!compact)
            Flush();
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
        var anyEncrypted = false;
        string? smallest = null;
        var smallestSize = long.MaxValue;
        try
        {
            listing = await ListAsync(path, null, null, token, onEntry: e =>
            {
                if (!e.Encrypted)
                    return;
                anyEncrypted = true;
                if (!e.IsDir)
                {
                    var size = e.Size ?? long.MaxValue;
                    if (smallest == null || size < smallestSize)
                    {
                        smallestSize = size;
                        smallest = e.Path;
                    }
                }
            });
        }
        catch (EngineException x) when (x.Result.Asked || x.Result.WrongPassword) { }
        if (listing != null && !anyEncrypted)
            return (true, null);
        foreach (var c in candidates.Distinct())
        {
            try
            {
                if (listing != null)
                {
                    if (await TestPasswordAsync(path, smallest, c, token))
                        return (true, c);
                }
                else
                {
                    // header encryption: a listing with the password checks it
                    var l = await ListAsync(path, c, null, token);
                    var e = l.Entries.Where(e => e.Encrypted && !e.IsDir).MinBy(e => e.Size ?? long.MaxValue);
                    if (await TestPasswordAsync(l.ArchivePath, e?.Path, c, token))
                        return (true, c);
                }
            }
            catch (EngineException) { }
        }
        return (false, null);
    }

    /// <summary>Tests the smallest encrypted file only.</summary>
    static async Task<bool> TestPasswordAsync(string archivePath, string? itemPath, string password, CancellationToken token)
    {
        if (itemPath == null)
            return true;
        var r = await Engine.RunAsync(["t", "-sccUTF-8", "-bd", "-spd", archivePath, "-i!" + itemPath], password, token: token);
        return r.ExitCode == 0;
    }

    public static string[] SplitMasks(string mask) => mask.Split([';', ' '], StringSplitOptions.RemoveEmptyEntries);

    public static bool MatchesAnyMask(string[] masks, ReadOnlySpan<char> name)
    {
        foreach (var m in masks)
            if (FileSystemName.MatchesSimpleExpression(m, name))
                return true;
        return false;
    }

    public static bool MatchesMask(string mask, string path) =>
        MatchesAnyMask(SplitMasks(mask), Path.GetFileName(path));
}
