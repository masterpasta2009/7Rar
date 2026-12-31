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

/// <summary>The archive that is opened in the tab. All its folders are in memory.</summary>
public sealed class OpenedArchive
{
    readonly Dictionary<string, List<Item>> _folders = new(StringComparer.OrdinalIgnoreCase) { [""] = [] };

    public ArchiveListing Listing { get; }
    /// <summary>The path that the user sees. It's different for an archive inside another archive.</summary>
    public string DisplayPath { get; }
    public bool IsNested => DisplayPath != Listing.ArchivePath;
    public bool HeadersEncrypted { get; init; }
    public DateTime FileTime { get; }
    public string? OpenType { get; init; }
    public int FileCount { get; }
    public long TotalSize { get; }
    public long TotalPacked { get; }
    public bool IsEncrypted { get; }

    public OpenedArchive(ArchiveListing listing, string displayPath)
    {
        Listing = listing;
        DisplayPath = displayPath;
        FileTime = File.GetLastWriteTimeUtc(listing.ArchivePath);
        var dirs = new Dictionary<string, Item>(StringComparer.OrdinalIgnoreCase);
        int files = 0;
        long totalSize = 0, totalPacked = 0;
        var encrypted = false;
        foreach (var e in listing.Entries)
        {
            files += e.IsDir ? 0 : 1;
            totalSize += e.Size ?? 0;
            totalPacked += e.Packed ?? 0;
            encrypted |= e.Encrypted;
            var path = e.Path.Replace('/', '\\').Trim('\\');
            if (path.Length == 0)
                continue;
            if (e.IsDir)
            {
                var d = AddFolder(dirs, path);
                (d.Modified, d.Crc, d.Method) = (e.Modified, e.Crc, e.Method);
                continue;
            }
            var i = path.LastIndexOf('\\');
            var parent = i < 0 ? "" : path[..i];
            if (parent.Length > 0)
                AddFolder(dirs, parent);
            _folders[parent].Add(new Item
            {
                Name = path[(i + 1)..], Path = path, Size = e.Size, Packed = e.Packed, Modified = e.Modified,
                Encrypted = e.Encrypted, Crc = e.Crc, Method = e.Method, InArchive = true,
            });
            for (; parent.Length > 0; parent = parent.LastIndexOf('\\') is >= 0 and var k ? parent[..k] : "")
            {
                var d = dirs[parent];
                d.Size = (d.Size ?? 0) + (e.Size ?? 0);
                d.Packed = (d.Packed ?? 0) + (e.Packed ?? 0);
            }
        }
        FileCount = files;
        TotalSize = totalSize;
        TotalPacked = totalPacked;
        IsEncrypted = encrypted;
        listing.Entries.Clear();
    }

    Item AddFolder(Dictionary<string, Item> dirs, string path)
    {
        if (dirs.TryGetValue(path, out var d))
            return d;
        var i = path.LastIndexOf('\\');
        var parent = i < 0 ? "" : path[..i];
        if (parent.Length > 0)
            AddFolder(dirs, parent);
        d = dirs[path] = new Item { Name = path[(i + 1)..], Path = path, IsDir = true, InArchive = true };
        _folders[parent].Add(d);
        _folders[path] = [];
        return d;
    }

    public bool HasFolder(string path) => _folders.ContainsKey(path);
    public List<Item> GetFolder(string path) => _folders.GetValueOrDefault(path) ?? [];
    public IEnumerable<Item> AllItems(string folder) =>
        _folders.Where(f => folder.Length == 0 || f.Key.Equals(folder, StringComparison.OrdinalIgnoreCase) || f.Key.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase)).SelectMany(f => f.Value);
}

/// <summary>One step of history. Archive == null: Path is the folder on disk ("" is the list of drives).</summary>
public sealed record Location(string Path, OpenedArchive? Archive = null)
{
    public string Display => Archive == null ? Path.Length == 0 ? "This PC" : Path : Path.Length == 0 ? Archive.DisplayPath : Archive.DisplayPath + "\\" + Path;
}
