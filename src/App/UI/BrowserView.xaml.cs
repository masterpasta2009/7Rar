using System.Diagnostics;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using SevenRar.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.System;
using Windows.UI.Core;

namespace SevenRar.UI;

/// <summary>Shows folders of disk and folders inside archives.</summary>
public sealed partial class BrowserView : UserControl
{
    sealed record OpenedFile(OpenedArchive Archive, Item Item, string File, string TempFolder) { public DateTime Time; public long Size; }

    const int MaxHistory = 20;
    const int FillThreshold = 4000;
    readonly List<Location> _history = [];
    readonly List<OpenedFile> _opened = [];
    readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _timer;
    FileSystemWatcher? _watcher;
    int _index = -1, _sort, _fillVersion;
    bool _descending, _dragging, _checking, _suspended, _filling, _suppressSearch;
    OpenedArchive? _shown;
    CancellationTokenSource _loading = new();
    CancellationTokenSource _fillCancel = new();
    List<Item> _items = [];

    public event Action<string>? TitleChanged;
    public event Action<string>? OpenInNewTab;

    public BrowserView()
    {
        InitializeComponent();
        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(400);
        _timer.IsRepeating = false;
        _timer.Tick += async (_, _) => { if (Loc is { Archive: null }) await ShowAsync(true); };
        foreach (var b in Bar.Children.OfType<AppBarButton>())
            b.IsEnabledChanged += (_, _) => b.Icon.Opacity = b.IsEnabled ? 1 : 0.35; // the icons have their own colors
        UpdateHeader();
    }

    public bool IsArchive => Loc?.Archive != null;

    Location? Loc => _index >= 0 ? _history[_index] : null;

    public void SuspendView()
    {
        _suspended = true;
        CancelFill();
        if (_watcher != null)
            _watcher.EnableRaisingEvents = false;
        List.ItemsSource = null;
        Tree.RootNodes.Clear();
        _shown = null;
        if (Loc?.Archive != null)
            _items = [];
    }

    public void ResumeView()
    {
        _suspended = false;
        if (Loc is not { } loc)
            return;
        if (_watcher != null)
            _watcher.EnableRaisingEvents = true;
        UpdateArchive(loc);
        if (loc.Archive != null)
        {
            _items = loc.Archive.GetFolder(loc.Path);
            Fill(false);
        }
        else
        {
            // show the cached items at once, and reload them in background to catch changes made while hidden
            Fill(false);
            _ = RefreshResumedAsync(loc);
        }
    }

    async Task RefreshResumedAsync(Location loc)
    {
        try
        {
            var items = await Task.Run(() => ReadFolder(loc.Path));
            if (!_suspended && ReferenceEquals(Loc, loc))
            {
                _items = items;
                await FillAsync(true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    void CancelFill()
    {
        _fillCancel.Cancel();
        _fillCancel = new();
    }

    /// <summary>The folder on disk for new files.</summary>
    public string FolderPath => Loc switch
    {
        null => "",
        { Archive: null } l => l.Path,
        { Archive: var a } => Path.GetDirectoryName(OuterPath(a)) is { } d && Directory.Exists(d) ? d : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
    };

    /// <summary>The archive on disk, for nested archive.</summary>
    static string OuterPath(OpenedArchive a)
    {
        var s = a.DisplayPath;
        while (!File.Exists(s) && Path.GetDirectoryName(s) is { } d)
            s = d;
        return s;
    }

    List<Item> Selected => [.. List.SelectedItems.Cast<Item>()];

    public void Close()
    {
        _loading.Cancel();
        CancelFill();
        _timer.Stop();
        _watcher?.Dispose();
        _watcher = null;
        _suspended = true;
        _history.Clear();
        _opened.Clear();
        _items = [];
        _shown = null;
        List.ItemsSource = null;
        Tree.RootNodes.Clear();
        TitleChanged = null;
        OpenInNewTab = null;
    }

    // ---- navigation

    async Task RunAsync(Func<CancellationToken, Task> work)
    {
        _loading.Cancel();
        _loading = new();
        var token = _loading.Token;
        Busy.IsActive = true;
        Message.IsOpen = false;
        try { await work(token); }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or EngineException or System.ComponentModel.Win32Exception
            or ArgumentException or NotSupportedException)
        {
            if (!token.IsCancellationRequested)
                ShowMessage(e.Message);
        }
        finally
        {
            if (!token.IsCancellationRequested)
                Busy.IsActive = false;
        }
    }

    void ShowMessage(string text, InfoBarSeverity severity = InfoBarSeverity.Error)
    {
        Message.Message = text.Trim();
        Message.Severity = severity;
        Message.IsOpen = true;
    }

    /// <summary>path: folder, archive, or the folder inside archive.</summary>
    public async void Navigate(string path, string type = "")
    {
        if (XamlRoot == null) // the password dialog needs it
        {
            var loaded = new TaskCompletionSource();
            Loaded += (_, _) => loaded.TrySetResult();
            await loaded.Task;
        }
        await RunAsync(async token =>
        {
            path = path.Trim().Trim('"');
            if (path is "" or "This PC")
            {
                await GoAsync(new(""));
                return;
            }
            path = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path));
            if (await Task.Run(() => Directory.Exists(path), token))
            {
                await GoAsync(new(path));
                return;
            }
            // archive.zip\folder
            var file = path;
            while (!File.Exists(file))
                file = Path.GetDirectoryName(file) ?? throw new FileNotFoundException("Cannot find " + path);
            var a = await OpenArchiveAsync(file, file, type, token);
            if (a != null)
                Store.AddRecent(file);
            if (a == null)
            {
                if (_index < 0)
                    await GoAsync(new(Path.GetDirectoryName(file) ?? ""));
                return;
            }
            var inner = path.Length > file.Length ? path[(file.Length + 1)..] : "";
            await GoAsync(new(a.HasFolder(inner) ? inner : "", a));
        });
        if (_index < 0)
            await GoAsync(new(""), true);
    }

    async Task<OpenedArchive?> OpenArchiveAsync(string file, string display, string type, CancellationToken token)
    {
        var openType = type.Length > 0 ? type : null;
        if (Archive.IsCompressedTar(file) && type.Length == 0)
        {
            ArchiveListing l;
            var headers = false;
            try { l = await Task.Run(() => Archive.ListAsync(file, null, type, token), token); }
            catch (EngineException e) when (e.Result.Asked || e.Result.WrongPassword)
            {
                var (ok, password) = await Dialogs.GetPasswordAsync(XamlRoot, file);
                if (!ok)
                    return null;
                headers = true;
                l = await Task.Run(() => Archive.ListAsync(file, password, type, token), token);
            }
            // name.tar.gz : the user needs the files from the .tar
            if (l.Entries.Count == 1)
            {
                var temp = TempFolders.Create();
                await Task.Run(() => Engine.CheckAsync(["x", "-y", "-sccUTF-8", "-bd", "-snz1", "-spd", "-o" + temp, "--", file], l.Password, token), token);
                if (Directory.GetFiles(temp) is [var tar])
                {
                    var inner = new OpenedArchive(display, false, null);
                    inner.SetListing(await Task.Run(() => Archive.ListCompactAsync(tar, null, "tar", token, inner.AddEntry, inner.SetCapacity), token));
                    return inner;
                }
            }
            return new OpenedArchive(l, display) { HeadersEncrypted = headers, OpenType = openType };
        }
        var archive = new OpenedArchive(display, false, openType);
        try { archive.SetListing(await Task.Run(() => Archive.ListCompactAsync(file, null, type, token, archive.AddEntry, archive.SetCapacity), token)); }
        catch (EngineException e) when (e.Result.Asked || e.Result.WrongPassword)
        {
            var (ok, password) = await Dialogs.GetPasswordAsync(XamlRoot, file);
            if (!ok)
                return null;
            archive = new OpenedArchive(display, true, openType);
            archive.SetListing(await Task.Run(() => Archive.ListCompactAsync(file, password, type, token, archive.AddEntry, archive.SetCapacity), token));
        }
        return archive;
    }

    void ClearSearch()
    {
        if (SearchBox.Text.Length == 0)
            return;
        _suppressSearch = true;
        SearchBox.Text = "";
        _suppressSearch = false;
    }

    async Task GoAsync(Location to, bool keepMessage = false)
    {
        _history.RemoveRange(_index + 1, _history.Count - _index - 1);
        _history.Add(to);
        _index++;
        TrimHistory();
        ClearSearch();
        await ShowAsync(false, keepMessage);
    }

    void TrimHistory()
    {
        if (_history.Count > MaxHistory)
        {
            var drop = _history.Count - MaxHistory;
            _history.RemoveRange(0, drop);
            _index -= drop;
        }
        var live = _history.Select(l => l.Archive).OfType<OpenedArchive>().ToHashSet();
        _opened.RemoveAll(o => !live.Contains(o.Archive));
    }

    async Task MoveHistoryAsync(int delta)
    {
        if (_index + delta < 0 || _index + delta >= _history.Count)
            return;
        _index += delta;
        ClearSearch();
        await ShowAsync(false);
    }

    async Task ShowAsync(bool keepSelection, bool keepMessage = false)
    {
        if (Loc is not { } loc)
            return;
        if (!keepMessage)
            Message.IsOpen = false;
        if (AddressBox.FocusState == FocusState.Unfocused)
            AddressBox.Text = loc.Display;
        BackButton.IsEnabled = _index > 0;
        ForwardButton.IsEnabled = _index < _history.Count - 1;
        UpButton.IsEnabled = loc.Archive != null || loc.Path.Length > 0;
        TitleChanged?.Invoke(loc.Archive != null ? Path.GetFileName(loc.Archive.DisplayPath)
            : loc.Path.Length == 0 ? "This PC" : Path.GetFileName(loc.Path) is { Length: > 0 } n ? n : loc.Path);
        UpdateArchive(loc);
        Watch(loc);

        List<Item> items = [];
        if (loc.Archive != null)
            items = loc.Archive.GetFolder(loc.Path);
        else
            try { items = await Task.Run(() => ReadFolder(loc.Path)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { ShowMessage(e.Message); }
        if (loc != Loc)
            return;
        _items = items;
        if (_suspended)
            return;
        if (loc.Archive?.Listing.Warnings is { Count: > 0 } w && !keepSelection)
            ShowMessage("There are errors in this archive. \"Repair\" can help.\n" + string.Join('\n', w.Take(5)), InfoBarSeverity.Warning);
        await FillAsync(keepSelection);
    }

    // ---- archive: summary and tree of folders

    void UpdateArchive(Location loc)
    {
        var a = loc.Archive;
        C2.Width = Item.Column(a != null, 80);
        C3.Width = Item.Column(a != null, 60);
        C5.Width = Item.Column(a != null, 84);
        Card.Visibility = a != null ? Visibility.Visible : Visibility.Collapsed;
        if (a == null)
        {
            Tree.Visibility = Visibility.Collapsed;
            _shown = null;
            return;
        }
        if (_shown != a)
        {
            _shown = a;
            ShowSummary(a, 0);
            Tree.RootNodes.Clear();
            var root = new TreeViewNode { Content = new FolderNode(Path.GetFileName(a.DisplayPath), "") };
            Tree.RootNodes.Add(root);
            FillNode(root);
            Tree.Visibility = root.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (!a.IsNested)
                _ = AddRecordInfoAsync(a);
        }
        // selects the current folder
        var node = Tree.RootNodes[0];
        node.IsExpanded = true;
        while (((FolderNode)node.Content).Path is var path && !path.Equals(loc.Path, StringComparison.OrdinalIgnoreCase))
        {
            var next = node.Children.FirstOrDefault(n => (loc.Path + "\\").StartsWith(((FolderNode)n.Content).Path + "\\", StringComparison.OrdinalIgnoreCase));
            if (next == null)
                break;
            FillNode(next);
            node.IsExpanded = true;
            node = next;
        }
        Tree.SelectedNode = node;
    }

    async Task AddRecordInfoAsync(OpenedArchive a)
    {
        try
        {
            var percent = await Task.Run(() => Operations.RecordPercentAsync(a.Listing.ArchivePath));
            if (_shown == a && percent > 0)
                ShowSummary(a, percent);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or EngineException or System.ComponentModel.Win32Exception) { }
    }

    void ShowSummary(OpenedArchive a, int recovery)
    {
        var l = a.Listing;
        var files = a.FileCount;
        CardTitle.Text = Path.GetFileName(a.DisplayPath);
        CardText.Text = string.Join("  \u2022  ", new[]
        {
            l.Type.ToUpperInvariant(), files == 1 ? "1 file" : $"{files:N0} files", Ui.SizeText(a.TotalSize), l.Properties.GetValueOrDefault("Method", ""),
            l.Properties.GetValueOrDefault("Solid") == "+" ? "Solid" : "", a.IsEncrypted || a.HeadersEncrypted ? "Encrypted" : "",
            recovery > 0 ? $"Recovery record {recovery}%" : "", l.Warnings.Count > 0 ? "Damaged" : "", l.CanModify && !a.IsNested ? "" : "Read-only",
        }.Where(s => s.Length > 0));
        var ratio = a.TotalSize > 0 ? a.TotalPacked * 100.0 / a.TotalSize : 100;
        PackedInfo.Text = a.TotalPacked > 0 ? $"{Ui.SizeText(a.TotalPacked)} packed, {ratio:0}% of original" : "";
        RatioBar.Value = Math.Min(100, ratio);
        RatioBar.Visibility = a.TotalPacked > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    sealed record FolderNode(string Name, string Path) { public override string ToString() => Name; }

    /// <summary>The nodes are created only when their parent is opened, because an archive can have many folders.</summary>
    void FillNode(TreeViewNode node)
    {
        if (_shown is not { } a || node.Children.Count > 0)
            return;
        var folders = a.GetSubfolders(((FolderNode)node.Content).Path);
        var fastSort = folders.Count > 20000;
        folders.Sort((x, y) => fastSort ? Ui.StrCmpLogical(x.Name, y.Name) : Ui.StrCmpLogicalW(x.Name, y.Name));
        foreach (var f in folders)
            node.Children.Add(new TreeViewNode { Content = new FolderNode(f.Name, f.Path), HasUnrealizedChildren = a.HasSubfolders(f.Path) });
        node.HasUnrealizedChildren = false;
    }

    void Tree_Expanding(TreeView sender, TreeViewExpandingEventArgs e) => FillNode(e.Node);

    async void Tree_Invoked(TreeView sender, TreeViewItemInvokedEventArgs e)
    {
        if (e.InvokedItem is TreeViewNode { Content: FolderNode f } && Loc is { Archive: { } a } l && f.Path != l.Path)
            await RunAsync(_ => GoAsync(new(f.Path, a)));
    }

    static List<Item> ReadFolder(string path)
    {
        if (path.Length == 0)
            return [.. DriveInfo.GetDrives().Where(d => d.IsReady).Select(d => new Item
            {
                Name = $"{(d.VolumeLabel.Length > 0 ? d.VolumeLabel : "Disk")} ({d.Name.TrimEnd('\\')})", Path = d.Name, IsDir = true, Size = d.TotalSize,
            })];
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = System.IO.FileAttributes.Hidden | System.IO.FileAttributes.System };
        if (!Directory.Exists(path))
            throw new DirectoryNotFoundException("Cannot find " + path);
        return [.. new DirectoryInfo(path).EnumerateFileSystemInfos("*", options).Select(f => new Item
        {
            Name = f.Name, Path = f.FullName, IsDir = f is DirectoryInfo, Size = (f as FileInfo)?.Length, Modified = f.LastWriteTime,
        })];
    }

    void Watch(Location loc)
    {
        var path = loc.Archive == null ? loc.Path : "";
        if (_watcher?.Path == path)
            return;
        _watcher?.Dispose();
        _watcher = null;
        if (path.Length == 0)
            return;
        try
        {
            _watcher = new FileSystemWatcher(path) { NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite };
            void Changed(object s, FileSystemEventArgs e) => DispatcherQueue.TryEnqueue(() => { if (!_timer.IsRunning) _timer.Start(); });
            _watcher.Created += Changed;
            _watcher.Deleted += Changed;
            _watcher.Changed += Changed;
            _watcher.Renamed += (s, e) => Changed(s, e);
            _watcher.EnableRaisingEvents = !_suspended;
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { } // some network folders: F5 still works
    }

    void Fill(bool keepSelection) => _ = FillAsync(keepSelection);

    Task FillAsync(bool keepSelection)
    {
        if (Loc is not { } loc)
            return Task.CompletedTask;
        var selected = keepSelection ? Selected.Select(i => i.Path).ToHashSet(StringComparer.OrdinalIgnoreCase) : [];
        var search = SearchBox.Text.Trim();
        var filterArchives = loc.Archive == null && FilterButton.IsChecked == true;
        var archive = loc.Archive;
        var folder = loc.Path;
        var source = _items;
        var sort = _sort;
        var descending = _descending;
        var version = ++_fillVersion;
        CancelFill();
        var token = _fillCancel.Token;
        var estimate = search.Length > 0 && archive != null ? archive.FileCount : source.Count;
        if (estimate <= FillThreshold)
        {
            List<Item>? list;
            try { list = Build(source, archive, folder, search, filterArchives, sort, descending, token); }
            catch (OperationCanceledException) { return Task.CompletedTask; }
            Apply(version, loc, list!, selected, search);
            return Task.CompletedTask;
        }
        return FillInBackgroundAsync(version, loc, source, archive, folder, search, filterArchives, sort, descending, selected, token);
    }

    async Task FillInBackgroundAsync(int version, Location loc, List<Item> source, OpenedArchive? archive, string folder,
        string search, bool filterArchives, int sort, bool descending, HashSet<string> selected, CancellationToken token)
    {
        List<Item>? list;
        try { list = await Task.Run(() => Build(source, archive, folder, search, filterArchives, sort, descending, token), token); }
        catch (OperationCanceledException) { return; }
        catch (Exception e) { App.Report(e); return; }
        if (!token.IsCancellationRequested)
            Apply(version, loc, list!, selected, search);
    }

    void Apply(int version, Location loc, List<Item> list, HashSet<string> selected, string search)
    {
        if (version != _fillVersion || _suspended || !ReferenceEquals(loc, Loc))
            return;
        _filling = true;
        try
        {
            List.ItemsSource = list;
            if (selected.Count > 0)
                foreach (var i in list)
                    if (selected.Contains(i.Path))
                        List.SelectedItems.Add(i);
        }
        finally { _filling = false; }
        EmptyText.Text = list.Count > 0 ? "" : search.Length > 0 ? "Nothing was found" : loc.Archive != null ? "This folder is empty" : "This folder is empty. Drop files here to compress them.";
        UpdateButtons();
    }

    static List<Item> Build(List<Item> source, OpenedArchive? archive, string folder, string search, bool filterArchives,
        int sort, bool descending, CancellationToken token)
    {
        var wildcard = search.Contains('*') || search.Contains('?');
        var masks = wildcard ? Archive.SplitMasks(search) : null;
        bool Match(string name) => wildcard
            ? Archive.MatchesAnyMask(masks!, name)
            : name.Contains(search, StringComparison.CurrentCultureIgnoreCase);
        List<Item> list;
        if (search.Length > 0 && archive != null)
            list = archive.Search(folder, search, token);
        else
        {
            list = new List<Item>(source.Count);
            for (var i = 0; i < source.Count; i++)
            {
                if ((i & 4095) == 0)
                    token.ThrowIfCancellationRequested();
                var item = source[i];
                if (search.Length > 0 && !Match(item.Name))
                    continue;
                if (filterArchives && !item.IsDir && !Archive.HasArchiveExtension(item.Name))
                    continue;
                list.Add(item);
            }
        }
        token.ThrowIfCancellationRequested();
        var fastSort = list.Count > 20000;
        int Compare(Item a, Item b)
        {
            if (a.IsDir != b.IsDir)
                return a.IsDir ? -1 : 1;
            var c = sort switch
            {
                1 => (a.Size ?? -1).CompareTo(b.Size ?? -1),
                2 => (a.Packed ?? -1).CompareTo(b.Packed ?? -1),
                3 => ((double)(a.Packed ?? 0) / Math.Max(1, a.Size ?? 0)).CompareTo((double)(b.Packed ?? 0) / Math.Max(1, b.Size ?? 0)),
                4 => (a.Modified ?? default).CompareTo(b.Modified ?? default),
                5 => string.CompareOrdinal(a.CrcText, b.CrcText),
                6 => string.Compare(Path.GetExtension(a.Name), Path.GetExtension(b.Name), StringComparison.CurrentCultureIgnoreCase),
                _ => 0,
            };
            if (c == 0)
                c = fastSort ? Ui.StrCmpLogical(a.Name, b.Name) : Ui.StrCmpLogicalW(a.Name, b.Name);
            return descending ? -c : c;
        }
        list.Sort(Compare);
        return list;
    }

    void UpdateButtons()
    {
        if (Loc is not { } loc)
            return;
        var sel = Selected;
        var a = loc.Archive;
        var inArchive = a != null;
        var canModify = a is { IsNested: false } && a.Listing.CanModify && a.OpenType == null && !Archive.IsVolume(a.Listing.ArchivePath);
        var archives = sel.Count > 0 && !inArchive && sel.All(i => !i.IsDir && Archive.HasArchiveExtension(i.Name));
        static Visibility V(bool b) => b ? Visibility.Visible : Visibility.Collapsed;
        CreateButton.Visibility = FilterButton.Visibility = V(!inArchive);
        AddButton.Visibility = ViewButton.Visibility = RenameButton.Visibility = DeleteButton.Visibility = V(inArchive);
        AddButton.IsEnabled = canModify;
        CreateButton.IsEnabled = !inArchive && sel.Count > 0 && loc.Path.Length > 0;
        ViewButton.IsEnabled = sel is [{ IsDir: false }];
        ExtractButton.IsEnabled = TestButton.IsEnabled = inArchive || archives;
        RenameButton.IsEnabled = sel.Count == 1 && (inArchive ? canModify : loc.Path.Length > 0);
        DeleteButton.IsEnabled = sel.Count > 0 && (inArchive ? canModify : loc.Path.Length > 0);
        ProtectButton.IsEnabled = CurrentArchives() is [var one] && (Archive.IsVolume(one) || Path.GetExtension(one).ToLowerInvariant() is ".7z" or ".zip");
        RepairButton.IsEnabled = CurrentArchives().Count > 0;
        InfoButton.IsEnabled = sel.Count == 1 || inArchive;
        var size = sel.Sum(i => i.Size ?? 0);
        StatusText.Text = (List.ItemsSource is List<Item> { Count: var n } && n != 1 ? $"{n} items" : "1 item") + (sel.Count > 0 ? $"    {sel.Count} selected" + (size > 0 && loc.Path.Length > 0 | inArchive ? $"  {Ui.SizeText(size)}" : "") : "");
    }

    /// <summary>The opened archive, or the selected archives.</summary>
    List<string> CurrentArchives() => Loc switch
    {
        { Archive: { IsNested: false } a } => [a.Listing.ArchivePath],
        { Archive: null } => Selected is { Count: > 0 } s && s.All(i => !i.IsDir && Archive.HasArchiveExtension(i.Name)) ? [.. s.Select(i => i.Path)] : [],
        _ => [],
    };

    void UpdateHeader()
    {
        var names = new[] { "Name", "Size", "Packed", "Ratio", "Modified", "CRC", "Type" };
        var buttons = new[] { H0, H1, H2, H3, H4, H5, H6 };
        for (var i = 0; i < names.Length; i++)
        {
            AutomationProperties.SetName(buttons[i], "Sort by " + names[i]);
            buttons[i].Content = names[i] + (i == _sort ? _descending ? "  \u2193" : "  \u2191" : "");
        }
    }

    void Header_Click(object sender, RoutedEventArgs e)
    {
        var i = int.Parse((string)((FrameworkElement)sender).Tag);
        _descending = i == _sort && !_descending;
        _sort = i;
        UpdateHeader();
        Fill(true);
    }

    async void Back_Click(object sender, RoutedEventArgs e) => await RunAsync(_ => MoveHistoryAsync(-1));
    async void Forward_Click(object sender, RoutedEventArgs e) => await RunAsync(_ => MoveHistoryAsync(1));
    async void Up_Click(object sender, RoutedEventArgs e) => await RunAsync(_ => UpAsync());
    async void Back_Key(KeyboardAccelerator s, KeyboardAcceleratorInvokedEventArgs e) { e.Handled = true; await RunAsync(_ => MoveHistoryAsync(-1)); }
    async void Forward_Key(KeyboardAccelerator s, KeyboardAcceleratorInvokedEventArgs e) { e.Handled = true; await RunAsync(_ => MoveHistoryAsync(1)); }
    async void Up_Key(KeyboardAccelerator s, KeyboardAcceleratorInvokedEventArgs e) { e.Handled = true; await RunAsync(_ => UpAsync()); }
    void Refresh_Click(object sender, RoutedEventArgs e) => Refresh();
    void Refresh_Key(KeyboardAccelerator s, KeyboardAcceleratorInvokedEventArgs e) { e.Handled = true; Refresh(); }
    void Address_Key(KeyboardAccelerator s, KeyboardAcceleratorInvokedEventArgs e) { e.Handled = true; AddressBox.Focus(FocusState.Keyboard); AddressBox.SelectAll(); }
    void Search_Key(KeyboardAccelerator s, KeyboardAcceleratorInvokedEventArgs e) { e.Handled = true; SearchBox.Focus(FocusState.Keyboard); }
    void Search_Changed(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs e)
    {
        if (!_suppressSearch)
            Fill(false);
    }
    void Address_LostFocus(object sender, RoutedEventArgs e) => AddressBox.Text = Loc?.Display ?? "";

    void Address_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            var path = AddressBox.Text;
            List.Focus(FocusState.Programmatic);
            Navigate(path);
        }
        else if (e.Key == VirtualKey.Escape)
            List.Focus(FocusState.Programmatic);
    }

    async Task UpAsync()
    {
        if (Loc is not { } l)
            return;
        if (l.Path.Length > 0)
        {
            var parent = Path.GetDirectoryName(l.Path) ?? "";
            await GoAsync(new(parent, l.Archive));
        }
        else if (l.Archive is { IsNested: false } a)
            await GoAsync(new(Path.GetDirectoryName(a.Listing.ArchivePath) ?? ""));
        else if (l.Archive != null)
        {
            // from the nested archive to the archive that contains it
            var outer = _history.Take(_index).LastOrDefault(h => h.Archive != l.Archive);
            await GoAsync(outer ?? new(FolderPath));
        }
    }

    async void Refresh() => await RefreshAsync();

    async Task RefreshAsync()
    {
        if (Loc is { Archive: { IsNested: false } a } l)
            await RunAsync(async token =>
            {
                var file = a.Listing.ArchivePath;
                if (!File.Exists(file))
                    throw new FileNotFoundException("Cannot find " + file);
                // the password of opened archive is known already
                OpenedArchive next;
                var builder = new OpenedArchive(file, a.HeadersEncrypted, a.OpenType);
                try
                {
                    builder.SetListing(await Task.Run(() => Archive.ListCompactAsync(file, a.Listing.Password, a.OpenType, token, builder.AddEntry, builder.SetCapacity), token));
                    next = builder;
                }
                catch (EngineException e) when (e.Result.Asked || e.Result.WrongPassword)
                {
                    if (await OpenArchiveAsync(file, file, a.OpenType ?? "", token) is not { } x)
                        return;
                    next = x;
                }
                for (var i = 0; i < _history.Count; i++)
                    if (_history[i].Archive == a)
                        _history[i] = new(next.HasFolder(_history[i].Path) ? _history[i].Path : "", next);
                for (var i = 0; i < _opened.Count; i++)
                    if (_opened[i].Archive == a)
                        _opened[i] = _opened[i] with { Archive = next };
                TrimHistory();
                await ShowAsync(true);
            });
        else
            await ShowAsync(true);
    }

    // ---- items

    void List_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_filling)
            UpdateButtons();
    }

    async void List_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is Item i)
            await OpenAsync(i);
    }

    async void List_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Enter when Selected is [var i]:
                e.Handled = true;
                await OpenAsync(i);
                break;
            case VirtualKey.Back:
                e.Handled = true;
                await RunAsync(_ => UpAsync());
                break;
            case VirtualKey.F2 when RenameButton.IsEnabled:
                e.Handled = true;
                Rename_Click(this, e);
                break;
            case VirtualKey.Delete when DeleteButton.IsEnabled:
                e.Handled = true;
                Delete_Click(this, e);
                break;
        }
    }

    async Task OpenAsync(Item i)
    {
        if (Loc is not { } loc)
            return;
        if (i.IsDir)
        {
            await RunAsync(_ => GoAsync(new(i.Path, loc.Archive)));
            return;
        }
        if (loc.Archive == null)
        {
            if (Archive.HasArchiveExtension(i.Name) && !Archive.IsRevVolume(i.Name))
                Navigate(i.Path);
            else
                await RunAsync(_ => { Start(i.Path); return Task.CompletedTask; });
            return;
        }
        await RunAsync(async token =>
        {
            if (Operations.IsBlocked(i.Path, Store.LoadSettings().ActiveBlockMasks))
                throw new IOException($"\"{i.Name}\" was not opened, because the security settings block this file type.");
            if (await ExtractToTempAsync(loc.Archive, [i], token) is not var (temp, files) || files is not [var file])
                return;
            if (Archive.HasArchiveExtension(i.Name))
            {
                if (await OpenArchiveAsync(file, loc.Archive.DisplayPath + "\\" + i.Path, "", token) is { } inner)
                    await GoAsync(new("", inner));
                return;
            }
            var info = new FileInfo(file);
            _opened.Add(new(loc.Archive, i, file, temp) { Time = info.LastWriteTimeUtc, Size = info.Length });
            TempFolders.MarkOpened(temp);
            Start(file);
        });
    }

    static void Start(string path) => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(path)! })?.Dispose();

    /// <summary>null: the user has canceled the password dialog.</summary>
    async Task<(string Temp, List<string> Files)?> ExtractToTempAsync(OpenedArchive a, IReadOnlyList<Item> items, CancellationToken token)
    {
        var password = await PasswordAsync(a);
        if (password is (false, _))
            return null;
        var temp = TempFolders.Create();
        await Task.Run(async () =>
        {
            // the search shows the items from subfolders, so each item has its own parent
            foreach (var g in items.GroupBy(i => Path.GetDirectoryName(i.Path) ?? ""))
            {
                var job = new Job("", j => Operations.ExtractAsync(j, new() { ArchivePath = a.Listing.ArchivePath, Destination = temp, Password = password.Password, Items = [.. g.Select(i => i.Path)], BaseFolder = g.Key, Type = a.OpenType }));
                await using var reg = token.Register(job.Cancel);
                await job.ExecuteAsync();
                token.ThrowIfCancellationRequested();
                if (job.State != JobState.Done)
                    throw new IOException(job.Log);
            }
        }, token);
        return (temp, [.. items.Select(i => Path.Combine(temp, i.Name)).Where(Path.Exists)]);
    }

    async Task<(bool Ok, string? Password)> PasswordAsync(OpenedArchive a)
    {
        if (a.Listing.Password == null && a.IsEncrypted)
        {
            var (ok, password) = await Dialogs.GetPasswordAsync(XamlRoot, a.Listing.ArchivePath);
            if (!ok)
                return (false, null);
            a.Listing.Password = password;
        }
        return (true, a.Listing.Password);
    }

    /// <summary>The user could change the files that were opened from the archive in another program.</summary>
    public async void CheckOpenedFiles()
    {
        if (_checking || XamlRoot == null)
            return;
        _checking = true;
        try
        {
            foreach (var o in _opened.ToList())
            {
                var info = new FileInfo(o.File);
                if (!info.Exists || info.LastWriteTimeUtc == o.Time && info.Length == o.Size)
                    continue;
                (o.Time, o.Size) = (info.LastWriteTimeUtc, info.Length);
                if (o.Archive.IsNested || !o.Archive.Listing.CanModify)
                {
                    await Dialogs.MessageAsync(XamlRoot, "The file was changed", $"This archive can't be updated. The changed file is here:\n{o.File}");
                    continue;
                }
                if (!await Dialogs.ConfirmAsync(XamlRoot, "Update the archive?", $"\"{o.Item.Name}\" was changed. Save it to {Path.GetFileName(o.Archive.DisplayPath)}?", "Update"))
                {
                    TempFolders.ClearMark(o.TempFolder);
                    continue;
                }
                var job = AddFiles(o.Archive, Path.GetDirectoryName(o.Item.Path) ?? "", [o.File]);
                await job.Finished;
                if (job.State == JobState.Done)
                {
                    TempFolders.MarkOpened(o.TempFolder); // these changes are in the archive now
                    await RefreshAsync();
                }
            }
        }
        finally { _checking = false; }
    }

    // ---- commands

    XamlRoot Root => XamlRoot;

    static Job AddFiles(OpenedArchive a, string folder, IReadOnlyList<string> files) =>
        App.Queue.Add("Update " + Path.GetFileName(a.DisplayPath), j => Operations.AddItemsAsync(j, a.Listing.ArchivePath, folder, files, a.Listing.Password, a.HeadersEncrypted));

    async Task RefreshAfterAsync(Job job)
    {
        await job.Finished;
        await RefreshAsync();
        if (job.State == JobState.Failed)
            ShowMessage(job.Log);
    }

    void Filter_Click(object sender, RoutedEventArgs e) => Fill(false);
    async void View_Click(object sender, RoutedEventArgs e) { if (Selected is [var i]) await OpenAsync(i); }

    async void Create_Click(object sender, RoutedEventArgs e) => await Commands.CreateAsync(Root, [.. Selected.Select(i => i.Path)], FolderPath);

    async Task AddToArchiveAsync(IReadOnlyList<string> files)
    {
        if (files.Count == 0 || Loc is not { Archive: { } a } loc || !AddButton.IsEnabled)
            return;
        // new files are encrypted with the same password
        if (await PasswordAsync(a) is (true, _))
            await RefreshAfterAsync(AddFiles(a, loc.Path, files));
    }

    async void Add_Click(object sender, RoutedEventArgs e) => await AddToArchiveAsync(await Ui.PickFilesAsync(Root));

    async void Extract_Click(object sender, RoutedEventArgs e)
    {
        if (Loc is not { } loc)
            return;
        if (loc.Archive is not { } a)
        {
            await Commands.ExtractWithDialogAsync(Root, CurrentArchives(), FolderPath);
            return;
        }
        if (await PasswordAsync(a) is not (true, var password))
            return;
        var sel = Selected;
        // the items that were found in different folders keep their paths
        var sameFolder = sel.All(i => (Path.GetDirectoryName(i.Path) ?? "").Equals(loc.Path, StringComparison.OrdinalIgnoreCase));
        var items = sel.Count > 0 ? sel.Select(i => i.Path).ToList() : loc.Path.Length > 0 ? [loc.Path] : null;
        await Commands.ExtractWithDialogAsync(Root, [a.Listing.ArchivePath], FolderPath, password, items, sel.Count > 0 && sameFolder ? loc.Path : "", a.OpenType);
    }

    async void Test_Click(object sender, RoutedEventArgs e)
    {
        var job = await Commands.TestAsync(Root, Loc?.Archive is { } a ? [a.Listing.ArchivePath] : CurrentArchives(), Loc?.Archive?.OpenType);
        if (job == null)
            return;
        await job.Finished;
        if (job.State == JobState.Done)
            ShowMessage("There are no errors.", InfoBarSeverity.Success);
        else if (job.State == JobState.Failed)
            ShowMessage(job.Log);
    }

    async void NewFolder_Click(object sender, RoutedEventArgs e)
    {
        if (await Dialogs.InputAsync(Root, "New folder", "Name", "New folder", Dialogs.CheckFileName) is { } name)
            await RunAsync(async _ =>
            {
                Directory.CreateDirectory(Path.Combine(FolderPath, name));
                await ShowAsync(true);
            });
    }

    async void Rename_Click(object sender, RoutedEventArgs e)
    {
        if (Loc is not { } loc || Selected is not [var i])
            return;
        var parent = Path.GetDirectoryName(i.Path) ?? "";
        var name = await Dialogs.InputAsync(Root, "Rename", "New name", i.Name, s => Dialogs.CheckFileName(s)
            ?? (!s.Equals(i.Name, StringComparison.OrdinalIgnoreCase) && (loc.Archive?.ContainsName(parent, s) ?? Path.Exists(Path.Combine(parent, s)))
                ? "This name is already used." : null));
        if (name == null || name == i.Name)
            return;
        if (loc.Archive is { } a)
        {
            if (await PasswordAsync(a) is (true, var password))
                await RefreshAfterAsync(App.Queue.Add("Rename in " + Path.GetFileName(a.DisplayPath), j => Operations.RenameItemAsync(j, a.Listing.ArchivePath, i.Path, Path.Combine(parent, name), password)));
            return;
        }
        await RunAsync(async _ =>
        {
            Directory.Move(i.Path, Path.Combine(parent, name)); // it works for files also
            await ShowAsync(true);
        });
    }

    async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (Loc is not { } loc || Selected is not { Count: > 0 } sel)
            return;
        var what = sel.Count == 1 ? $"\"{sel[0].Name}\"" : $"{sel.Count} items";
        if (loc.Archive is not { } a)
        {
            if (await Dialogs.ConfirmAsync(Root, "Delete?", $"{what} will be moved to the Recycle Bin.", "Delete"))
            {
                var hwnd = Ui.Hwnd(Root);
                if (!await Task.Run(() => Native.Recycle(sel.Select(i => i.Path), hwnd)))
                    ShowMessage("Some items were not deleted.");
                await ShowAsync(false, true);
            }
            return;
        }
        if (await Dialogs.ConfirmAsync(Root, "Delete from the archive?", $"{what} will be deleted permanently.", "Delete") && await PasswordAsync(a) is (true, var password))
            await RefreshAfterAsync(App.Queue.Add("Delete from " + Path.GetFileName(a.DisplayPath), j => Operations.DeleteItemsAsync(j, a.Listing.ArchivePath, [.. sel.Select(i => i.Path)], password)));
    }

    async void Protect_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentArchives() is not [var archive])
            return;
        if (await Commands.ProtectAsync(Root, archive) is not { } job)
            return;
        await job.Finished;
        if (job.State == JobState.Done)
            await RefreshAsync();
        else if (job.State == JobState.Failed)
            ShowMessage(job.Log);
    }
    void Repair_Click(object sender, RoutedEventArgs e) => Commands.Repair(CurrentArchives());

    async void Hash_Click(object sender, RoutedEventArgs e)
    {
        var method = (string)((FrameworkElement)sender).Tag;
        if (Loc is { Archive: { } a })
            await Commands.HashAsync(Root, [a.Listing.ArchivePath], method);
        else
            await Commands.HashAsync(Root, [.. Selected.Select(i => i.Path)], method);
    }

    async void Info_Click(object sender, RoutedEventArgs e)
    {
        var lines = new List<string>();
        void Add(string name, string? value) { if (!string.IsNullOrEmpty(value)) lines.Add($"{name}: {value}"); }
        var sel = Selected;
        if (sel is [var i])
        {
            Add("Name", i.Name);
            Add("Path", i.Path);
            Add("Type", i.TypeName);
            Add("Size", i.Size is { } s ? $"{Ui.SizeText(s)} ({s:N0} bytes)" : null);
            Add("Packed size", i.PackedText);
            Add("Modified", i.Modified?.ToString());
            Add("Method", i.Method);
            Add("CRC", i.Crc);
            if (i.Encrypted)
                Add("Encrypted", "Yes");
        }
        var archive = Loc?.Archive;
        if (archive != null && sel.Count != 1)
        {
            foreach (var p in archive.Listing.Properties)
                Add(p.Key, p.Value);
            Add("Files", archive.FileCount.ToString("N0"));
            Add("Encrypted", archive.IsEncrypted || archive.HeadersEncrypted ? "Yes" : "No");
        }
        if (CurrentArchives() is [var file] && (archive == null || sel.Count != 1))
        {
            var percent = await Task.Run(() => Operations.RecordPercentAsync(file));
            Add("Recovery record", percent > 0 ? percent + "%" : "No");
        }
        await Dialogs.MessageAsync(Root, "Properties", string.Join('\n', lines));
    }

    void List_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is Item i && !List.SelectedItems.Contains(i))
            List.SelectedItem = i;
        var menu = new MenuFlyout();
        void Add(string text, AppBarButton? b, RoutedEventHandler click)
        {
            if (b is { IsEnabled: false })
                return;
            var m = new MenuFlyoutItem { Text = text };
            m.Click += click;
            menu.Items.Add(m);
        }
        if (Selected is [var one])
        {
            Add("Open", null, async (_, _) => await OpenAsync(one));
            if (Loc?.Archive == null && (one.IsDir || Archive.HasArchiveExtension(one.Name)))
                Add("Open in new tab", null, (_, _) => OpenInNewTab?.Invoke(one.Path));
            if (Loc?.Archive == null && one.IsDir == false && !Archive.HasArchiveExtension(one.Name))
                Add("Open as archive", null, (_, _) => Navigate(one.Path));
        }
        Add("Create archive...", CreateButton, Create_Click);
        Add("Extract...", ExtractButton, Extract_Click);
        Add("Test", TestButton, Test_Click);
        Add("Protect...", ProtectButton, Protect_Click);
        Add("Repair", RepairButton, Repair_Click);
        if (Loc is { Archive: null, Path.Length: > 0 })
            Add("New folder", null, NewFolder_Click);
        Add("Rename", RenameButton, Rename_Click);
        Add("Delete", DeleteButton, Delete_Click);
        Add("Properties", InfoButton, Info_Click);
        menu.ShowAt(List, e.GetPosition(List));
    }

    // ---- drag and drop

    void List_DragStarting(object sender, DragItemsStartingEventArgs e)
    {
        if (Loc is not { } loc || loc is { Archive: null, Path.Length: 0 })
        {
            e.Cancel = true;
            return;
        }
        var items = e.Items.Cast<Item>().ToList();
        e.Data.RequestedOperation = DataPackageOperation.Copy;
        _dragging = true;
        // the files are extracted only when another program asks for them
        e.Data.SetDataProvider(StandardDataFormats.StorageItems, async request =>
        {
            var deferral = request.GetDeferral();
            try
            {
                var paths = items.Select(i => i.Path).ToList();
                if (loc.Archive != null)
                {
                    var done = new TaskCompletionSource<List<string>>();
                    DispatcherQueue.TryEnqueue(async () =>
                    {
                        List<string> files = [];
                        await RunAsync(async token => files = await ExtractToTempAsync(loc.Archive, items, token) is var (_, f) ? f : []);
                        done.SetResult(files);
                    });
                    paths = await done.Task;
                }
                var res = new List<IStorageItem>();
                foreach (var p in paths)
                    res.Add(Directory.Exists(p) ? await StorageFolder.GetFolderFromPathAsync(p) : await StorageFile.GetFileFromPathAsync(p));
                request.SetData(res);
            }
            finally { deferral.Complete(); }
        });
        List.DragItemsCompleted += Completed;
        void Completed(ListViewBase s, DragItemsCompletedEventArgs a)
        {
            _dragging = false;
            List.DragItemsCompleted -= Completed;
        }
    }

    void List_DragOver(object sender, DragEventArgs e)
    {
        if (_dragging || !e.DataView.Contains(StandardDataFormats.StorageItems) || Loc is not { } loc || loc.Archive != null && !AddButton.IsEnabled || loc is { Archive: null, Path.Length: 0 })
            return;
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = loc.Archive != null ? "Add to " + Path.GetFileName(loc.Archive.DisplayPath) : "Create archive";
    }

    async void List_Drop(object sender, DragEventArgs e)
    {
        if (_dragging)
            return;
        var deferral = e.GetDeferral();
        List<string> paths;
        try { paths = [.. (await e.DataView.GetStorageItemsAsync()).Select(i => i.Path).Where(p => p.Length > 0)]; }
        finally { deferral.Complete(); }
        if (Loc?.Archive != null)
            await AddToArchiveAsync(paths);
        else
            await Commands.CreateAsync(Root, paths, FolderPath);
    }
}
