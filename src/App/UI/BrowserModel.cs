using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using SevenRar.Core;

namespace SevenRar.UI;

public sealed class Item
{
    public required string Name;
    /// <summary>Path in the file system, or path in the archive.</summary>
    public required string Path;
    public bool IsDir, Encrypted, InArchive;
    public long? Size, Packed;
    public DateTime? Modified;
    public string Crc = "", Method = "";

    (ImageSource? Icon, string Type)? _type;
    (ImageSource? Icon, string Type) FileType => _type ??= Ui.FileType(IsDir && Path.EndsWith(":\\", StringComparison.Ordinal) ? Path : Name, IsDir);
    public ImageSource? Icon => FileType.Icon;
    public string TypeName => FileType.Type;
    public string DisplayName => Encrypted ? Name + " *" : Name;
    public string SizeText => Ui.SizeText(Size);
    public string PackedText => Packed > 0 ? Ui.SizeText(Packed) : ""; // it's unknown for the files in solid block
    public string RatioText => Size > 0 && Packed > 0 ? $"{Packed * 100.0 / Size:0}%" : "";
    public string CrcText => Crc;
    /// <summary>These columns are only for archives.</summary>
    public GridLength PackedWidth => Column(InArchive, 80);
    public GridLength RatioWidth => Column(InArchive, 60);
    public GridLength CrcWidth => Column(InArchive, 84);
    public static GridLength Column(bool visible, double width) => new(visible ? width : 0);
    public string ModifiedText => Modified?.ToString("g", CultureInfo.CurrentCulture) ?? "";
    public override string ToString() => Name; // for screen readers
}

/// <summary>The archive that is opened in the tab. Entries are kept compact and the items of a folder are created when it is shown.</summary>
public sealed class OpenedArchive
{
    const byte FlagEncrypted = 2, FlagHasSize = 4, FlagHasPacked = 8, FlagHasCrc = 16, FlagHasModified = 32;

    struct Entry
    {
        public int NameChunk, NameOffset, NameLength;
        public long Size, Packed, ModifiedTicks;
        public uint Crc;
        public int Method;
        public byte Flags;
    }

    sealed class NameArena
    {
        const int InitialChunk = 1 << 16, MaxChunk = 1 << 20;
        readonly List<char[]> _chunks = [];
        int _chunk = -1, _used;

        public (int Chunk, int Offset, int Length) Add(ReadOnlySpan<char> s)
        {
            if (_chunk < 0 || _used + s.Length > _chunks[_chunk].Length)
            {
                var size = _chunks.Count == 0 ? InitialChunk : Math.Min(MaxChunk, _chunks[^1].Length * 2);
                _chunks.Add(new char[Math.Max(size, s.Length)]);
                _chunk = _chunks.Count - 1;
                _used = 0;
            }
            var offset = _used;
            s.CopyTo(_chunks[_chunk].AsSpan(offset, s.Length));
            _used += s.Length;
            return (_chunk, offset, s.Length);
        }

        public ReadOnlySpan<char> Span(int chunk, int offset, int length) => _chunks[chunk].AsSpan(offset, length);
        public string Get(int chunk, int offset, int length) => new(_chunks[chunk], offset, length);
    }

    sealed class Folder
    {
        public string Path = "";
        public string Name = "";
        public int Parent = -1;
        public readonly List<int> Files = [];
        public readonly List<int> Subfolders = [];
        public long Size, Packed, ModifiedTicks;
        public uint Crc;
        public int Method = -1;
        public byte Flags;
    }

    readonly List<Entry> _entries = [];
    readonly NameArena _names = new();
    readonly List<Folder> _folders = [];
    readonly Dictionary<string, int> _folderIndex = new(StringComparer.OrdinalIgnoreCase);
    readonly List<string> _methods = [];
    int _lastFolder = -1;

    public ArchiveListing Listing { get; private set; } = null!;
    /// <summary>The path that the user sees. It's different for an archive inside another archive.</summary>
    public string DisplayPath { get; }
    public bool IsNested => DisplayPath != Listing.ArchivePath;
    public bool HeadersEncrypted { get; init; }
    public DateTime FileTime { get; private set; }
    public string? OpenType { get; init; }
    public int FileCount { get; private set; }
    public long TotalSize { get; private set; }
    public long TotalPacked { get; private set; }
    public bool IsEncrypted { get; private set; }

    public OpenedArchive(ArchiveListing listing, string displayPath)
    {
        DisplayPath = displayPath;
        InitRoot();
        foreach (var e in listing.Entries)
            AddEntry(e);
        listing.Entries.Clear();
        SetListing(listing);
    }

    internal OpenedArchive(string displayPath, bool headersEncrypted, string? openType)
    {
        DisplayPath = displayPath;
        HeadersEncrypted = headersEncrypted;
        OpenType = openType;
        InitRoot();
    }

    void InitRoot()
    {
        _folders.Add(new Folder { Path = "", Name = "", Parent = -1 });
        _folderIndex[""] = 0;
    }

    internal void SetListing(ArchiveListing listing)
    {
        Listing = listing;
        FileTime = File.GetLastWriteTimeUtc(listing.ArchivePath);
    }

    internal void SetCapacity(int count)
    {
        if (count > _entries.Count && count > _entries.Capacity)
            _entries.Capacity = count;
    }

    internal void AddEntry(ArchiveEntry e) =>
        AddEntry(e.Path.AsSpan(), e.IsDir, e.Size.HasValue, e.Size ?? 0, e.Packed.HasValue, e.Packed ?? 0,
            e.Modified.HasValue, e.Modified ?? default, e.Crc.AsSpan(), e.Encrypted, e.Method.AsSpan());

    internal void AddEntry(ReadOnlySpan<char> pathSpan, bool isDir, bool hasSize, long size, bool hasPacked, long packed,
        bool hasModified, DateTime modified, ReadOnlySpan<char> crc, bool encrypted, ReadOnlySpan<char> method)
    {
        FileCount += isDir ? 0 : 1;
        TotalSize += hasSize ? size : 0;
        TotalPacked += hasPacked ? packed : 0;
        IsEncrypted |= encrypted;
        while (!pathSpan.IsEmpty && (pathSpan[0] is '\\' or '/'))
            pathSpan = pathSpan[1..];
        while (!pathSpan.IsEmpty && (pathSpan[^1] is '\\' or '/'))
            pathSpan = pathSpan[..^1];
        if (pathSpan.IsEmpty)
            return;
        if (isDir)
        {
            var d = _folders[GetOrCreateFolder(NormalizePath(pathSpan))];
            SetFolderMeta(d, hasModified, modified, crc, method);
            return;
        }
        var sep = LastSeparator(pathSpan);
        var folder = sep < 0 ? 0 : GetFolderForParent(pathSpan, sep);
        long entrySize = hasSize ? size : 0, entryPacked = hasPacked ? packed : 0;
        var (nameChunk, nameOffset, nameLength) = _names.Add(pathSpan[(sep + 1)..]);
        var entry = new Entry
        {
            NameChunk = nameChunk,
            NameOffset = nameOffset,
            NameLength = nameLength,
            Size = entrySize,
            Packed = entryPacked,
            Method = GetMethodId(method),
        };
        if (hasSize)
            entry.Flags |= FlagHasSize;
        if (hasPacked)
            entry.Flags |= FlagHasPacked;
        if (hasModified)
        {
            entry.ModifiedTicks = modified.Ticks;
            entry.Flags |= FlagHasModified;
        }
        if (encrypted)
            entry.Flags |= FlagEncrypted;
        if (TryParseHex(crc, out var crcValue))
        {
            entry.Crc = crcValue;
            entry.Flags |= FlagHasCrc;
        }
        _folders[folder].Files.Add(_entries.Count);
        _entries.Add(entry);
        for (var f = folder; f >= 0; f = _folders[f].Parent)
        {
            var d = _folders[f];
            d.Size += entrySize;
            d.Packed += entryPacked;
            d.Flags = (byte)(d.Flags | FlagHasSize | FlagHasPacked);
        }
    }

    void SetFolderMeta(Folder d, bool hasModified, DateTime modified, ReadOnlySpan<char> crc, ReadOnlySpan<char> method)
    {
        d.ModifiedTicks = hasModified ? modified.Ticks : 0;
        d.Flags = (byte)((d.Flags & ~FlagHasModified) | (hasModified ? FlagHasModified : 0));
        d.Method = GetMethodId(method);
        if (TryParseHex(crc, out var dcrc))
        {
            d.Crc = dcrc;
            d.Flags = (byte)(d.Flags | FlagHasCrc);
        }
        else
        {
            d.Crc = 0;
            d.Flags = (byte)(d.Flags & ~FlagHasCrc);
        }
    }

    static bool TryParseHex(ReadOnlySpan<char> v, out uint value)
    {
        value = 0;
        if (v.IsEmpty || v.Length > 8)
            return false;
        var n = 0u;
        for (var i = 0; i < v.Length; i++)
        {
            var c = v[i];
            int d = c is >= '0' and <= '9' ? c - '0'
                : c is >= 'a' and <= 'f' ? c - 'a' + 10
                : c is >= 'A' and <= 'F' ? c - 'A' + 10 : -1;
            if (d < 0)
                return false;
            n = (n << 4) | (uint)d;
        }
        value = n;
        return true;
    }

    int GetMethodId(string? method) => GetMethodId(method.AsSpan());

    int GetMethodId(ReadOnlySpan<char> method)
    {
        if (method.IsEmpty)
            return -1;
        for (var i = 0; i < _methods.Count; i++)
            if (method.SequenceEqual(_methods[i]))
                return i;
        var text = method.ToString();
        var id = _methods.Count;
        _methods.Add(text);
        return id;
    }

    static int LastSeparator(ReadOnlySpan<char> path)
    {
        for (var i = path.Length - 1; i >= 0; i--)
            if (path[i] is '\\' or '/')
                return i;
        return -1;
    }

    static bool PathEquals(ReadOnlySpan<char> path, string folder)
    {
        if (path.Length != folder.Length)
            return false;
        var exact = true;
        for (var i = 0; i < path.Length; i++)
            if (path[i] != folder[i])
            {
                exact = false;
                break;
            }
        if (exact)
            return true;
        for (var i = 0; i < path.Length; i++)
        {
            var a = path[i] == '/' ? '\\' : path[i];
            var b = folder[i] == '/' ? '\\' : folder[i];
            if (char.ToUpperInvariant(a) != char.ToUpperInvariant(b))
                return false;
        }
        return true;
    }

    static string NormalizePath(ReadOnlySpan<char> path)
    {
        for (var i = 0; i < path.Length; i++)
            if (path[i] == '/')
                return path.ToString().Replace('/', '\\');
        return path.ToString();
    }

    int GetFolderForParent(ReadOnlySpan<char> path, int sep)
    {
        if (_lastFolder >= 0)
        {
            var last = _folders[_lastFolder].Path;
            if (last.Length == sep && PathEquals(path[..sep], last))
                return _lastFolder;
        }
        var parent = sep <= 0 ? "" : NormalizePath(path[..sep]);
        var folder = parent.Length == 0 ? 0 : GetOrCreateFolder(parent);
        _lastFolder = folder;
        return folder;
    }

    int GetOrCreateFolder(string path)
    {
        if (path.Length == 0)
            return 0;
        if (_folderIndex.TryGetValue(path, out var index))
            return index;
        var sep = path.LastIndexOf('\\');
        var parent = sep < 0 ? 0 : GetOrCreateFolder(path[..sep]);
        index = _folders.Count;
        _folders.Add(new Folder { Path = path, Name = sep < 0 ? path : path[(sep + 1)..], Parent = parent });
        _folderIndex[path] = index;
        _folders[parent].Subfolders.Add(index);
        return index;
    }

    Item ToItem(Folder folder, Entry e)
    {
        var name = _names.Get(e.NameChunk, e.NameOffset, e.NameLength);
        return new Item
        {
            Name = name,
            Path = folder.Path.Length == 0 ? name : folder.Path + "\\" + name,
            Size = (e.Flags & FlagHasSize) != 0 ? e.Size : null,
            Packed = (e.Flags & FlagHasPacked) != 0 ? e.Packed : null,
            Modified = (e.Flags & FlagHasModified) != 0 ? new DateTime(e.ModifiedTicks) : null,
            Encrypted = (e.Flags & FlagEncrypted) != 0,
            Crc = (e.Flags & FlagHasCrc) != 0 ? e.Crc.ToString("X8", CultureInfo.InvariantCulture) : "",
            Method = e.Method >= 0 ? _methods[e.Method] : "",
            InArchive = true,
        };
    }

    Item ToItem(Folder f)
    {
        return new Item
        {
            Name = f.Name,
            Path = f.Path,
            IsDir = true,
            Size = (f.Flags & FlagHasSize) != 0 ? f.Size : null,
            Packed = (f.Flags & FlagHasPacked) != 0 ? f.Packed : null,
            Modified = (f.Flags & FlagHasModified) != 0 ? new DateTime(f.ModifiedTicks) : null,
            Crc = (f.Flags & FlagHasCrc) != 0 ? f.Crc.ToString("X8", CultureInfo.InvariantCulture) : "",
            Method = f.Method >= 0 ? _methods[f.Method] : "",
            InArchive = true,
        };
    }

    static string NormalizeLookup(string path)
    {
        path = path.Trim('\\');
        return path.IndexOf('/') >= 0 ? path.Replace('/', '\\') : path;
    }

    public bool HasFolder(string path) => _folderIndex.ContainsKey(NormalizeLookup(path));
    public bool HasSubfolders(string path) => _folderIndex.TryGetValue(NormalizeLookup(path), out var index) && _folders[index].Subfolders.Count > 0;

    public bool ContainsName(string folder, string name)
    {
        if (!_folderIndex.TryGetValue(NormalizeLookup(folder), out var index))
            return false;
        var f = _folders[index];
        return f.Subfolders.Any(s => _folders[s].Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            || f.Files.Any(i => _names.Span(_entries[i].NameChunk, _entries[i].NameOffset, _entries[i].NameLength)
                .Equals(name.AsSpan(), StringComparison.OrdinalIgnoreCase));
    }

    public List<Item> GetSubfolders(string path)
    {
        if (!_folderIndex.TryGetValue(NormalizeLookup(path), out var index))
            return [];
        var f = _folders[index];
        var items = new List<Item>(f.Subfolders.Count);
        foreach (var s in f.Subfolders)
            items.Add(ToItem(_folders[s]));
        return items;
    }

    public List<Item> GetFolder(string path)
    {
        if (!_folderIndex.TryGetValue(NormalizeLookup(path), out var index))
            return [];
        var f = _folders[index];
        var items = new List<Item>(f.Subfolders.Count + f.Files.Count);
        foreach (var s in f.Subfolders)
            items.Add(ToItem(_folders[s]));
        foreach (var i in f.Files)
            items.Add(ToItem(f, _entries[i]));
        return items;
    }

    /// <summary>All items whose names match, without creating items for the rest. Used by the search box.</summary>
    public List<Item> Search(string folder, string query, CancellationToken token = default)
    {
        folder = NormalizeLookup(folder);
        var wildcard = query.Contains('*') || query.Contains('?');
        var masks = wildcard ? Archive.SplitMasks(query) : null;
        bool Match(ReadOnlySpan<char> name) => masks != null
            ? Archive.MatchesAnyMask(masks, name)
            : name.Contains(query.AsSpan(), StringComparison.CurrentCultureIgnoreCase);
        var prefix = folder.Length == 0 ? null : folder + "\\";
        var items = new List<Item>();
        var checkedCount = 0;
        foreach (var f in _folders)
        {
            if (folder.Length != 0 && !f.Path.Equals(folder, StringComparison.OrdinalIgnoreCase)
                && (prefix == null || !f.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                continue;
            if ((++checkedCount & 1023) == 0)
                token.ThrowIfCancellationRequested();
            foreach (var s in f.Subfolders)
                if (Match(_folders[s].Name))
                    items.Add(ToItem(_folders[s]));
            foreach (var i in f.Files)
            {
                if ((++checkedCount & 4095) == 0)
                    token.ThrowIfCancellationRequested();
                if (Match(_names.Span(_entries[i].NameChunk, _entries[i].NameOffset, _entries[i].NameLength)))
                    items.Add(ToItem(f, _entries[i]));
            }
        }
        return items;
    }

    public IEnumerable<Item> AllItems(string folder)
    {
        folder = NormalizeLookup(folder);
        foreach (var f in _folders)
        {
            if (folder.Length != 0 && !f.Path.Equals(folder, StringComparison.OrdinalIgnoreCase) && !f.Path.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase))
                continue;
            foreach (var s in f.Subfolders)
                yield return ToItem(_folders[s]);
            foreach (var i in f.Files)
                yield return ToItem(f, _entries[i]);
        }
    }
}

/// <summary>One step of history. Archive == null: Path is the folder on disk ("" is the list of drives).</summary>
public sealed record Location(string Path, OpenedArchive? Archive = null)
{
    public string Display => Archive == null ? Path.Length == 0 ? "This PC" : Path : Path.Length == 0 ? Archive.DisplayPath : Archive.DisplayPath + "\\" + Path;
}
