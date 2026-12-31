using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SevenRar.Core;
using Windows.Foundation;
using Windows.Graphics;

namespace SevenRar.UI;

public static class Dialogs
{
    /// <summary>For dialogs that are shown in a small window instead of the main window: the form is placed in this window.</summary>
    public sealed record FormHost(Window Window, Panel Host);

    // WinUI can show only one dialog at the same time
    static readonly SemaphoreSlim s_one = new(1);

    public static async Task<ContentDialogResult> ShowAsync(XamlRoot root, ContentDialog d)
    {
        await s_one.WaitAsync();
        try
        {
            d.XamlRoot = root;
            d.Style = Ui.Style("DefaultContentDialogStyle");
            if (root.Content is FrameworkElement e)
                d.RequestedTheme = e.ActualTheme;
            return await d.ShowAsync();
        }
        finally { s_one.Release(); }
    }

    static ContentDialog New(string title, object content, string ok, string? cancel = "Cancel") => new()
    {
        Title = title,
        Content = content is string s ? new ScrollViewer { Content = new TextBlock { Text = s, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true } } : content,
        PrimaryButtonText = ok,
        CloseButtonText = cancel ?? "",
        DefaultButton = ContentDialogButton.Primary,
    };

    public static Task MessageAsync(XamlRoot root, string title, string text) => ShowAsync(root, New(title, text, "OK", null));

    public static async Task<bool> ConfirmAsync(XamlRoot root, string title, string text, string ok) =>
        await ShowAsync(root, New(title, text, ok)) == ContentDialogResult.Primary;

    /// <summary>Shows an error of input inside the dialog, so the entered data is not lost.</summary>
    static async Task<bool> ShowFormAsync(XamlRoot root, string title, FrameworkElement form, string ok, Func<string?> check, FormHost? host = null)
    {
        var bar = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = false };
        form.MinWidth = 440;
        if (host != null)
            return await ShowInWindowAsync(host, title, form, ok, check, bar);
        var body = Ui.Column(12, bar, form);
        body.Margin = new Thickness(0, 0, 16, 0);
        var d = New(title, new ScrollViewer { Content = body }, ok);
        d.Resources["ContentDialogMaxWidth"] = 640.0;
        d.PrimaryButtonClick += (_, e) =>
        {
            if (check() is { } error)
            {
                e.Cancel = true;
                bar.Message = error;
                bar.IsOpen = true;
            }
        };
        return await ShowAsync(root, d) == ContentDialogResult.Primary;
    }

    /// <summary>Shows the form directly in a small window without the background of the main window.</summary>
    static async Task<bool> ShowInWindowAsync(FormHost host, string title, FrameworkElement form, string ok, Func<string?> check, InfoBar bar)
    {
        var okButton = new Button { Content = ok, Style = Ui.Style("AccentButtonStyle"), HorizontalAlignment = HorizontalAlignment.Stretch };
        var cancelButton = new Button { Content = "Cancel", HorizontalAlignment = HorizontalAlignment.Stretch };
        var buttons = Ui.Columns("*,*", okButton, cancelButton);
        var scroll = new ScrollViewer { Content = Ui.Column(12, bar, form), HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var body = new Grid { Padding = new Thickness(24, 20, 24, 24), RowSpacing = 12 };
        body.RowDefinitions.Add(new() { Height = GridLength.Auto });
        body.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new() { Height = GridLength.Auto });
        Grid.SetRow(scroll, 1);
        Grid.SetRow(buttons, 2);
        body.Children.Add(Ui.Text(title, "TitleTextBlockStyle"));
        body.Children.Add(scroll);
        body.Children.Add(buttons);
        host.Host.Children.Clear();
        host.Host.Children.Add(body);
        var result = new TaskCompletionSource<bool>();
        okButton.Click += (_, _) =>
        {
            if (check() is { } error)
            {
                bar.Message = error;
                bar.IsOpen = true;
                return;
            }
            result.TrySetResult(true);
        };
        cancelButton.Click += (_, _) => result.TrySetResult(false);
        host.Window.Closed += (_, _) => result.TrySetResult(false);
        FitToContent(host);
        return await result.Task;
    }

    static void FitToContent(FormHost host)
    {
        if (host.Window.Content is not FrameworkElement root || root.XamlRoot is not { } xr)
            return;
        const double width = 560;
        root.Measure(new Size(width, double.PositiveInfinity));
        var scale = xr.RasterizationScale;
        var area = DisplayArea.GetFromWindowId(host.Window.AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        var height = Math.Min(root.DesiredSize.Height, area.Height / scale);
        host.Window.AppWindow.ResizeClient(new SizeInt32((int)Math.Ceiling(width * scale), (int)Math.Ceiling(height * scale)));
    }

    public static async Task<string?> InputAsync(XamlRoot root, string title, string label, string value, Func<string, string?>? check = null)
    {
        var box = new TextBox { Header = label, Text = value };
        box.Loaded += (_, _) =>
        {
            box.Focus(FocusState.Programmatic);
            var dot = value.LastIndexOf('.');
            box.Select(0, dot > 0 ? dot : value.Length);
        };
        return await ShowFormAsync(root, title, box, "OK", () => box.Text.Trim().Length == 0 ? "Enter a value." : check?.Invoke(box.Text.Trim())) ? box.Text.Trim() : null;
    }

    public static string? CheckFileName(string s) =>
        s.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || s is "." or ".." ? "The name can't contain  \\ / : * ? \" < > |" : null;

    // ---- passwords

    /// <summary>Finds the password in the saved passwords, or asks the user. ok = false: canceled.</summary>
    public static async Task<(bool Ok, string? Password)> GetPasswordAsync(XamlRoot root, string archive)
    {
        var (found, password) = await Task.Run(() => Archive.FindPasswordAsync(archive, Store.PasswordsFor(archive)));
        var wrong = false;
        while (!found)
        {
            var box = new PasswordBox { Header = "Password for " + Path.GetFileName(archive) };
            var save = new CheckBox { Content = "Save this password for archives with the same name" };
            box.Loaded += (_, _) => box.Focus(FocusState.Programmatic);
            var bar = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = false, IsOpen = wrong, Message = "The password is incorrect." };
            if (await ShowAsync(root, New("Enter password", Ui.Column(12, bar, box, save), "OK")) != ContentDialogResult.Primary)
                return (false, null);
            password = box.Password;
            (found, _) = await Task.Run(() => Archive.FindPasswordAsync(archive, [password]));
            wrong = true;
            if (found && save.IsChecked == true)
            {
                var all = Store.LoadPasswords();
                all.Add(new() { Label = Archive.BaseName(archive), Mask = Path.GetFileName(archive), Password = password });
                Store.Save(all);
            }
        }
        return (true, password);
    }

    public static async Task<bool> EditPasswordAsync(XamlRoot root, SavedPassword p)
    {
        var label = new TextBox { Header = "Name", Text = p.Label };
        var password = new PasswordBox { Header = "Password", Password = p.Password };
        var mask = new TextBox { Header = "Use for archives", Text = p.Mask, PlaceholderText = "*.zip" };
        var form = Ui.Column(12, label, password, mask, Ui.Hint("Masks for the names of archives, separated with ';'. For example: invoice*.zip;*.7z"));
        if (!await ShowFormAsync(root, "Password", form, "Save", () => label.Text.Trim().Length == 0 || password.Password.Length == 0 ? "Enter the name and the password." : null))
            return false;
        (p.Label, p.Password, p.Mask) = (label.Text.Trim(), password.Password, mask.Text.Trim().Length == 0 ? "*" : mask.Text.Trim());
        return true;
    }

    // ---- create

    public static async Task<CreateOptions?> CreateAsync(XamlRoot root, IReadOnlyList<string> sources, string folder, string? name = null, string? format = null, FormHost? host = null)
    {
        var profiles = Store.LoadProfiles();
        var profile = Store.DefaultProfile();
        var editor = new ProfileEditor(false);
        name ??= sources.Count == 1
            ? Directory.Exists(sources[0]) ? Path.GetFileName(sources[0].TrimEnd('\\')) : Path.GetFileNameWithoutExtension(sources[0])
            : Path.GetFileName(folder.TrimEnd('\\'));
        if (name.Length == 0)
            name = "Archive";
        var path = new TextBox { Header = "Archive", Text = Path.Combine(folder, name) };
        var exists = new ComboBox { Header = "If the archive already exists", HorizontalAlignment = HorizontalAlignment.Stretch, Items = { "Add files to it", "Replace it" }, SelectedIndex = 0 };
        var password = new PasswordBox { Header = "Password (optional)" };
        var again = new PasswordBox { Header = "Repeat password" };

        var ext = "";
        void SetExtension()
        {
            var next = "." + editor.Value.Extension;
            var s = path.Text;
            if (ext.Length > 0 && s.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                s = s[..^ext.Length];
            ext = next;
            path.Text = s + ext;
            password.IsEnabled = again.IsEnabled = editor.Value.Format is "7z" or "zip";
        }
        editor.FormatChanged += SetExtension;
        var select = Ui.Combo(profiles, Math.Max(0, profiles.FindIndex(p => p.Name == profile.Name)), i => editor.Load(profiles[i]), "Profile");
        if (format != null)
        {
            profile = profile.Clone();
            profile.Format = format;
        }
        editor.Load(profile);
        SetExtension();

        var form = Ui.Column(12,
            Ui.PathBox(path, async () => await Ui.PickFolderAsync(root) is { } f ? Path.Combine(f, Path.GetFileName(path.Text)) : null),
            Ui.Columns("*,*", select, exists),
            Ui.Columns("*,*", password, again),
            editor);
        if (!await ShowFormAsync(root, sources.Count == 1 ? $"Add \"{Path.GetFileName(sources[0].TrimEnd('\\'))}\" to archive" : $"Add {sources.Count} items to archive", form, "Create", () =>
            {
                if (!Path.IsPathFullyQualified(path.Text.Trim()))
                    return "Enter the full path of archive.";
                if (password.IsEnabled && password.Password != again.Password)
                    return "The passwords are different.";
                return editor.Check();
            }, host))
            return null;
        return new()
        {
            ArchivePath = path.Text.Trim(),
            Sources = sources,
            Profile = editor.Value,
            Password = password.IsEnabled && password.Password.Length > 0 ? password.Password : null,
            Replace = exists.SelectedIndex == 1,
        };
    }

    // ---- extract

    /// <summary>folder: the folder without the name of archive.</summary>
    public static async Task<List<ExtractOptions>?> ExtractAsync(XamlRoot root, IReadOnlyList<string> archives, string folder, IReadOnlyList<string>? items = null, string baseFolder = "", string? type = null, FormHost? host = null)
    {
        var settings = Store.LoadSettings();
        var path = new TextBox { Header = "Extract to", Text = folder };
        var sub = new CheckBox
        {
            Content = archives.Count == 1 ? $"Create folder \"{Archive.BaseName(archives[0])}\"" : "Create a folder for each archive",
            IsChecked = items == null,
        };
        var root2 = new CheckBox { Content = "Skip the root folder of archive, if it has the same name", IsChecked = true };
        var overwrite = Ui.Combo(["Ask", "Replace", "Skip", "Keep both files"], (int)settings.Overwrite, header: "If the file already exists");
        var open = new CheckBox { Content = "Open the folder when finished", IsChecked = settings.OpenFolderAfterExtract };
        var delete = new CheckBox { Content = "Move the archive to the Recycle Bin when finished" };
        var form = Ui.Column(12, Ui.PathBox(path, () => Ui.PickFolderAsync(root)), sub);
        if (items == null)
            form.Children.Add(root2);
        form.Children.Add(overwrite);
        form.Children.Add(open);
        if (items == null)
            form.Children.Add(delete);
        if (!await ShowFormAsync(root, archives.Count == 1 ? $"Extract \"{Path.GetFileName(archives[0])}\"" : $"Extract {archives.Count} archives", form, "Extract",
            () => Path.IsPathFullyQualified(path.Text.Trim()) ? null : "Enter the full path of folder.", host))
            return null;
        settings.OpenFolderAfterExtract = open.IsChecked == true;
        settings.Overwrite = (OverwriteMode)overwrite.SelectedIndex;
        Store.Save(settings);
        return
        [
            .. archives.Select(a => new ExtractOptions
            {
                ArchivePath = a,
                Destination = sub.IsChecked == true ? Path.Combine(path.Text.Trim(), Archive.BaseName(a)) : path.Text.Trim(),
                Overwrite = settings.Overwrite,
                Items = items,
                BaseFolder = baseFolder,
                RemoveDuplicateRoot = sub.IsChecked == true && root2.IsChecked == true && items == null,
                DeleteArchive = delete.IsChecked == true && items == null,
                Type = type,
            })
        ];
    }

    /// <summary>For OverwriteMode.Ask: searches for the existing files before the extraction.</summary>
    public static async Task<bool> ResolveOverwriteAsync(XamlRoot root, ExtractOptions o)
    {
        if (o.Overwrite != OverwriteMode.Ask)
            return true;
        var count = 0;
        if (Directory.Exists(o.Destination) && Directory.EnumerateFileSystemEntries(o.Destination).Any())
            count = await Task.Run(async () =>
            {
                if (o.Items == null && Archive.IsCompressedTar(o.ArchivePath))
                    return -1; // the names are known only after decompression
                var l = await Archive.ListAsync(o.ArchivePath, o.Password, o.Type);
                var prefix = o.BaseFolder.Length > 0 ? o.BaseFolder + "\\"
                    : o.RemoveDuplicateRoot && l.SingleRoot() is { } r && r.Equals(Path.GetFileName(o.Destination), StringComparison.OrdinalIgnoreCase) ? r + "\\" : "";
                return l.Entries.Count(e => !e.IsDir
                    && (o.Items == null || o.Items.Any(i => e.Path == i || e.Path.StartsWith(i + "\\", StringComparison.Ordinal)))
                    && File.Exists(Path.Combine(o.Destination, e.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? e.Path[prefix.Length..] : e.Path)));
            });
        o.Overwrite = OverwriteMode.Skip;
        if (count == 0)
            return true;
        var d = New(count < 0 ? "The folder is not empty" : count == 1 ? "1 file already exists" : $"{count} files already exist",
            Ui.Text($"What do you want to do with existing files in\n{o.Destination}?"), "Replace");
        d.SecondaryButtonText = "Skip";
        var keep = new CheckBox { Content = "Keep both files (new files get another name)" };
        ((StackPanel)(d.Content = Ui.Column(12, (UIElement)d.Content, keep))).MinWidth = 400;
        var res = await ShowAsync(root, d);
        if (res == ContentDialogResult.None)
            return false;
        o.Overwrite = keep.IsChecked == true ? OverwriteMode.KeepBoth : res == ContentDialogResult.Primary ? OverwriteMode.Replace : OverwriteMode.Skip;
        return true;
    }

    // ---- profiles and backups

    public static async Task<bool> EditProfileAsync(XamlRoot root, Profile p, Func<string, bool> isFree)
    {
        var name = new TextBox { Header = "Name", Text = p.Name };
        var editor = new ProfileEditor(true);
        editor.Load(p);
        if (!await ShowFormAsync(root, "Compression profile", Ui.Column(12, name, editor), "Save", () =>
            name.Text.Trim().Length == 0 ? "Enter the name." : !isFree(name.Text.Trim()) ? "There is another profile with this name." : editor.Check()))
            return false;
        editor.Save(p);
        p.Name = name.Text.Trim();
        return true;
    }

    public static async Task<bool> EditBackupAsync(XamlRoot root, BackupPlan b)
    {
        var name = new TextBox { Header = "Name", Text = b.Name };
        var sources = new TextBox { Header = "Folders and files (one per line)", AcceptsReturn = true, MinHeight = 90, Text = string.Join('\r', b.Sources) };
        void AddSources(IEnumerable<string> add) => sources.Text = string.Join('\r', Lines(sources.Text).Concat(add).Distinct());
        var add = Ui.Row(8,
            Ui.Button("Add folder", "\uE8B7", async () => { if (await Ui.PickFolderAsync(root) is { } f) AddSources([f]); }),
            Ui.Button("Add files", "\uE8A5", async () => AddSources(await Ui.PickFilesAsync(root))));
        var dest = new TextBox { Header = "Save backups to", Text = b.Destination };
        var profiles = Store.LoadProfiles();
        var profile = Ui.Combo(profiles, Math.Max(0, profiles.FindIndex(p => p.Name == b.Profile)), header: "Profile");
        var passwords = Store.LoadPasswords();
        var password = Ui.Combo(["No password", .. passwords], passwords.FindIndex(p => p.Id == b.PasswordId) + 1, header: "Password");
        var time = new TimePicker { Header = "Time", Time = b.Time };
        var day = Ui.Combo(Enum.GetNames<DayOfWeek>(), (int)b.Day, header: "Day");
        void Update(int s) => (time.IsEnabled, day.IsEnabled) = (s >= 2, s == 3);
        var schedule = Ui.Combo(["Only manually", "Every hour", "Every day", "Every week"], (int)b.Schedule, Update, "Schedule");
        Update((int)b.Schedule);
        var keep = new NumberBox { Header = "Number of copies to keep (0: all)", Value = b.Keep, Minimum = 0, Maximum = 10000, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
        var form = Ui.Column(12, name, sources, add, Ui.PathBox(dest, () => Ui.PickFolderAsync(root)), Ui.Columns("*,*", profile, password),
            Ui.Columns("*,*", schedule, day), time, keep, Ui.Hint("Passwords are selected from the Passwords page. Scheduled backups work when you are signed in to Windows. A missed backup starts later."));
        if (!await ShowFormAsync(root, "Backup", form, "Save", () =>
            {
                var s = Lines(sources.Text);
                if (name.Text.Trim().Length == 0) return "Enter the name.";
                if (s.Count == 0) return "Add a folder or a file.";
                if (s.FirstOrDefault(x => !Path.IsPathFullyQualified(x) || !Path.Exists(x)) is { } bad) return "Cannot find " + bad;
                if (!Path.IsPathFullyQualified(dest.Text.Trim())) return "Enter the full path of the folder for backups.";
                if (s.Any(x => (Path.GetFullPath(dest.Text.Trim()) + "\\").StartsWith(Path.GetFullPath(x).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)))
                    return "The folder for backups must not be inside the source folder.";
                if (profiles[profile.SelectedIndex].Format is not ("7z" or "zip") && password.SelectedIndex > 0) return "Only 7z and zip archives can be encrypted.";
                return null;
            }))
            return false;
        b.Name = name.Text.Trim();
        b.Sources = Lines(sources.Text);
        b.Destination = dest.Text.Trim();
        b.Profile = profiles[profile.SelectedIndex].Name;
        b.PasswordId = password.SelectedIndex > 0 ? passwords[password.SelectedIndex - 1].Id : null;
        b.Schedule = (Schedule)schedule.SelectedIndex;
        b.Day = (DayOfWeek)day.SelectedIndex;
        b.Time = time.Time;
        b.Keep = double.IsNaN(keep.Value) ? 0 : (int)keep.Value;
        return true;
    }

    static List<string> Lines(string s) => [.. s.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
}
