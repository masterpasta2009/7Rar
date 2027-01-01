using System.Diagnostics;
using System.Reflection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SevenRar.Core;
using Windows.ApplicationModel.DataTransfer;

namespace SevenRar.UI;

/// <summary>The page with the list of cards. Update() creates them again after each change.</summary>
public abstract partial class ListPage : UserControl
{
    protected StackPanel Items { get; } = new() { Spacing = 4 };

    protected ListPage() => Loaded += (_, _) => Update();

    protected abstract void Update();

    protected void Fill(IEnumerable<UIElement> cards, string empty)
    {
        Items.Children.Clear();
        foreach (var c in cards)
            Items.Children.Add(c);
        if (Items.Children.Count == 0)
            Items.Children.Add(Ui.Hint(empty));
    }
}

public sealed partial class ProfilesPage : ListPage
{
    public ProfilesPage() => Content = Ui.Page("Compression profiles", "A profile keeps the settings for new archives. The default profile is selected in new dialogs.", Items,
        Ui.Button("New profile", "\uE710", async () =>
        {
            var p = new Profile();
            var all = Store.LoadProfiles();
            if (await Dialogs.EditProfileAsync(XamlRoot, p, n => all.All(x => x.Name != n)))
                Save([.. all, p]);
        }, true));

    void Save(List<Profile> all) { Store.Save(all); Update(); }

    static string Describe(Profile p) => string.Join(", ", new[]
    {
        p.Format, "level " + p.Level, p.Method, p.Dictionary.Length > 0 ? "dictionary " + p.Dictionary : "", p.VolumeSize.Length > 0 ? "volumes " + p.VolumeSize : "",
        p.RecoveryPercent > 0 ? $"recovery record {p.RecoveryPercent}%" : "", p.RecoveryVolumes > 0 ? $"recovery volumes {p.RecoveryVolumes}" : "",
        p.Sfx ? "self-extracting" : "", p.Gpu ? "GPU" : "", p.TestAfter ? "test" : "", p.DeleteSources ? "deletes source files" : "", p.ExtraArgs,
    }.Where(s => s.Length > 0));

    protected override void Update()
    {
        var all = Store.LoadProfiles();
        var def = Store.DefaultProfile().Name;
        Fill(all.Select((p, i) => Ui.Card(p.Name == def ? p.Name + "  (default)" : p.Name, Describe(p), Ui.Row(4,
            Ui.IconButton(p.Name == def ? "\uE735" : "\uE734", "Make default: " + p.Name, () => { var s = Store.LoadSettings(); s.DefaultProfile = p.Name; Store.Save(s); Update(); }),
            Ui.IconButton("\uE70F", "Edit: " + p.Name, async () =>
            {
                var old = p.Name;
                if (!await Dialogs.EditProfileAsync(XamlRoot, p, n => all.All(x => x == p || x.Name != n)))
                    return;
                // the backups and the settings use the name of profile
                var backups = Store.LoadBackups();
                foreach (var b in backups.Where(b => b.Profile == old))
                    b.Profile = p.Name;
                Store.Save(backups);
                var s = Store.LoadSettings();
                if (s.DefaultProfile == old) { s.DefaultProfile = p.Name; Store.Save(s); }
                Save(all);
            }),
            Ui.IconButton("\uE74D", "Delete: " + p.Name, async () =>
            {
                if (await Dialogs.ConfirmAsync(XamlRoot, "Delete the profile?", p.Name, "Delete")) { all.RemoveAt(i); Save(all); }
            })))), "There are no profiles.");
    }
}

public sealed partial class PasswordsPage : ListPage
{
    public PasswordsPage() => Content = Ui.Page("Passwords", "7Rar tries these passwords when it opens an encrypted archive. They are encrypted by Windows, and only your Windows account can read them.", Items,
        Ui.Button("Add password", "\uE710", async () =>
        {
            var p = new SavedPassword();
            if (await Dialogs.EditPasswordAsync(XamlRoot, p))
                Save([.. Store.LoadPasswords(), p]);
        }, true));

    void Save(List<SavedPassword> all) { Store.Save(all); Update(); }

    protected override void Update()
    {
        var all = Store.LoadPasswords();
        Fill(all.Select((p, i) => Ui.Card(p.Label, "For archives: " + p.Mask, Ui.Row(4,
            Ui.IconButton("\uE8C8", "Copy password: " + p.Label, () =>
            {
                var d = new DataPackage();
                d.SetText(p.Password);
                // the password must not stay in the history of clipboard or in the cloud
                Clipboard.SetContentWithOptions(d, new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false });
            }),
            Ui.IconButton("\uE70F", "Edit: " + p.Label, async () => { if (await Dialogs.EditPasswordAsync(XamlRoot, p)) Save(all); }),
            Ui.IconButton("\uE74D", "Delete: " + p.Label, async () =>
            {
                var used = Store.LoadBackups().Where(b => b.PasswordId == p.Id).Select(b => b.Name).ToList();
                var text = p.Label + "\nThe archives with this password can't be opened without it." + (used.Count > 0 ? "\nThese backups use it, and they will stop working: " + string.Join(", ", used) : "");
                if (await Dialogs.ConfirmAsync(XamlRoot, "Delete the password?", text, "Delete")) { all.RemoveAt(i); Save(all); }
            })))), "There are no saved passwords.");
    }
}

public sealed partial class BackupsPage : ListPage
{
    public BackupsPage() => Content = Ui.Page("Backups", "A backup is a new archive with date and time in its name. Windows Task Scheduler starts it, so 7Rar doesn't have to be open.", Items,
        Ui.Button("New backup", "\uE710", async () => await EditAsync(new BackupPlan()), true));

    async Task EditAsync(BackupPlan b)
    {
        if (!await Dialogs.EditBackupAsync(XamlRoot, b))
            return;
        var all = Store.LoadBackups();
        var i = all.FindIndex(x => x.Id == b.Id);
        if (i < 0) all.Add(b); else all[i] = b;
        Store.Save(all);
        Update();
        try { await Backups.ScheduleAsync(b); }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception) { await Dialogs.MessageAsync(XamlRoot, "The schedule was not saved", e.Message); }
    }

    static string Describe(BackupPlan b)
    {
        var when = b.Schedule switch
        {
            Schedule.Hourly => "Every hour", Schedule.Daily => $"Every day at {DateTime.Today + b.Time:t}",
            Schedule.Weekly => $"Every {b.Day} at {DateTime.Today + b.Time:t}", _ => "Only manually",
        };
        return $"{string.Join(", ", b.Sources)}\n\u2192 {b.Destination}\n{when}. {(b.LastRun is { } t ? $"Last: {t:g}, {b.LastResult}" : "It has not run yet.")}";
    }

    protected override void Update() => Fill(Store.LoadBackups().Select(b => Ui.Card(b.Name, Describe(b), Ui.Row(4,
        Ui.Button("Back up now", null, async () =>
        {
            await App.Queue.Add("Backup " + b.Name, j => Backups.RunAsync(j, b)).Finished;
            Update();
        }),
        Ui.IconButton("\uE838", "Open folder: " + b.Name, () => TasksView.ShowInFolder(b.Destination)),
        Ui.IconButton("\uE70F", "Edit: " + b.Name, async () => await EditAsync(b)),
        Ui.IconButton("\uE74D", "Delete: " + b.Name, async () =>
        {
            if (!await Dialogs.ConfirmAsync(XamlRoot, "Delete the backup?", b.Name + "\nExisting archives are not deleted.", "Delete"))
                return;
            await Backups.ScheduleAsync(b, true);
            var all = Store.LoadBackups();
            all.RemoveAll(x => x.Id == b.Id);
            Store.Save(all);
            Update();
        })))), "There are no backups.");
}

/// <summary>One operation for many files.</summary>
public sealed partial class BatchPage : UserControl
{
    readonly List<string> _paths = [];
    readonly ListView _list = new() { SelectionMode = ListViewSelectionMode.Extended, MinHeight = 160, MaxHeight = 320 };
    readonly TextBlock _hint = Ui.Hint("Drop files here, or use the buttons.");
    readonly ComboBox _operation, _profile;
    readonly TextBox _output = new() { Header = "Save to (empty: near the source file)" };
    readonly PasswordBox _password = new() { Header = "Password for new archives (optional)" };
    readonly InfoBar _bar = new();

    public BatchPage()
    {
        _profile = Ui.Combo([], -1, header: "Profile");
        Loaded += (_, _) =>
        {
            var name = (_profile.SelectedItem as Profile)?.Name ?? Store.DefaultProfile().Name;
            _profile.Items.Clear();
            foreach (var p in Store.LoadProfiles())
                _profile.Items.Add(p);
            _profile.SelectedIndex = Math.Max(0, _profile.Items.Cast<Profile>().ToList().FindIndex(p => p.Name == name));
        };
        _operation = Ui.Combo(["Compress each item to its own archive", "Extract each archive to its own folder", "Test archives", "Convert archives to another format", "Add recovery record (5%)", "Repair archives"], 0,
            i => (_profile.IsEnabled, _password.IsEnabled, _output.IsEnabled) = (i is 0 or 3, i is 0 or 3, i is 0 or 1 or 3), "Operation");
        AutomationProperties.SetName(_list, "Items");
        var box = new Border { Style = Ui.Style("CardStyle"), Child = Ui.Column(8, _hint, _list), AllowDrop = true, Padding = new Thickness(12) };
        box.DragOver += (_, e) => { if (e.DataView.Contains(StandardDataFormats.StorageItems)) e.AcceptedOperation = DataPackageOperation.Copy; };
        box.Drop += async (_, e) =>
        {
            var d = e.GetDeferral();
            try { Add((await e.DataView.GetStorageItemsAsync()).Select(i => i.Path)); }
            finally { d.Complete(); }
        };
        var body = Ui.Column(12, box, _operation, Ui.Columns("*,*", _profile, _password), Ui.PathBox(_output, () => Ui.PickFolderAsync(XamlRoot)), _bar, Ui.Button("Start", "\uE768", Start, true));
        Content = Ui.Page("Batch", "The same operation for many files or archives.", body,
            Ui.Button("Add files", "\uE8A5", async () => Add(await Ui.PickFilesAsync(XamlRoot))),
            Ui.Button("Add folder", "\uE8B7", async () => { if (await Ui.PickFolderAsync(XamlRoot) is { } f) Add([f]); }),
            Ui.Button("Remove selected", null, () => { foreach (var s in _list.SelectedItems.Cast<string>().ToList()) _paths.Remove(s); Update(); }),
            Ui.Button("Clear", null, () => { _paths.Clear(); Update(); }));
    }

    void Add(IEnumerable<string> paths)
    {
        var known = _paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var p in paths)
            if (p.Length > 0 && known.Add(p))
                _paths.Add(p);
        Update();
    }

    void Update()
    {
        _list.ItemsSource = _paths.ToList();
        _hint.Text = _paths.Count == 0 ? "Drop files here, or use the buttons." : $"{_paths.Count} items";
    }

    static async Task<string?> SavedPasswordAsync(Job j, string archive)
    {
        var (found, password) = await Archive.FindPasswordAsync(archive, Store.PasswordsFor(archive), j.Token);
        return found ? password : throw new JobFailedException("The archive is encrypted. Add its password to the Passwords page.");
    }

    void Start()
    {
        var folder = _output.Text.Trim();
        var operation = _operation.SelectedIndex;
        string? error = _paths.Count == 0 ? "Add files first."
            : folder.Length > 0 && !Path.IsPathFullyQualified(folder) ? "Enter the full path of folder."
            : operation is 0 or 3 && _profile.SelectedItem == null ? "Select a profile."
            : operation != 0 && _paths.FirstOrDefault(Directory.Exists) is { } d ? $"\"{d}\" is a folder. This operation needs archives." : null;
        _bar.IsOpen = true;
        _bar.Severity = error == null ? InfoBarSeverity.Success : InfoBarSeverity.Error;
        _bar.Message = error ?? $"{_paths.Count} tasks were added. The Tasks page shows the progress.";
        if (error != null)
            return;
        var profile = (_profile.SelectedItem as Profile)?.Clone();
        var password = _password.Password.Length > 0 ? _password.Password : null;
        foreach (var p in _paths)
        {
            var name = Path.GetFileName(p.TrimEnd('\\'));
            var dir = folder.Length > 0 ? folder : Path.GetDirectoryName(p.TrimEnd('\\')) ?? p;
            // the name is selected when the task starts, because previous tasks also create files
            CreateOptions New(string baseName, IReadOnlyList<string> sources) => new()
            {
                ArchivePath = Operations.FreeName(Path.Combine(dir, baseName + "." + profile!.Extension)), Sources = sources, Profile = profile, Password = password, Replace = true,
            };
            switch (operation)
            {
                case 0: App.Queue.Add("Compress " + name, j => Operations.CreateAsync(j, New(Directory.Exists(p) ? name : Path.GetFileNameWithoutExtension(p), [p]))); break;
                case 1:
                    App.Queue.Add("Extract " + name, async j => await Operations.ExtractAsync(j, new()
                    {
                        ArchivePath = p, Destination = Operations.FreeName(Path.Combine(dir, Archive.BaseName(p))), Password = await SavedPasswordAsync(j, p), RemoveDuplicateRoot = true,
                    }));
                    break;
                case 2: App.Queue.Add("Test " + name, async j => { var s = await SavedPasswordAsync(j, p); await Operations.TestAsync(j, [p], _ => s); }); break;
                case 3: App.Queue.Add("Convert " + name, async j => await Operations.ConvertAsync(j, p, await SavedPasswordAsync(j, p), New(Archive.BaseName(p), [p]))); break;
                case 4: App.Queue.Add("Recovery record " + name, j => Operations.AddRecordAsync(j, p, 5)); break;
                case 5: Commands.Repair([p]); break;
            }
        }
        _paths.Clear();
        Update();
    }
}

public sealed partial class SettingsPage : UserControl
{
    public SettingsPage() => Loaded += (_, _) => Build();

    void Build()
    {
        var s = Store.LoadSettings();
        // another page or process could change the file, so only one value is changed here
        static void Set(Action<Settings> change) { var x = Store.LoadSettings(); change(x); Store.Save(x); }
        static TextBlock Head(string t) { var b = Ui.Text(t, "BodyStrongTextBlockStyle"); b.Margin = new Thickness(0, 16, 0, 4); return b; }

        var masks = new TextBox { Text = s.BlockedFileTypes, Width = 360, IsEnabled = s.BlockFileTypes, TextWrapping = TextWrapping.Wrap };
        masks.LostFocus += (_, _) => Set(x => x.BlockedFileTypes = masks.Text.Trim());
        var clean = Ui.Button("Delete now", null, () => { });
        clean.Click += async (_, _) =>
        {
            clean.IsEnabled = false;
            await Task.Run(TempFolders.DeleteLeftovers);
            clean.IsEnabled = true;
            clean.Content = "Done";
        };
        var version = Assembly.GetExecutingAssembly().GetName().Version!.ToString(3);
        var links = Ui.Row(4,
            Ui.Button("License", null, () => OpenFile("License.txt")),
            Ui.Button("Read me", null, () => OpenFile("readme.txt")));

        Content = Ui.Page("Settings", "", Ui.Column(4,
            Ui.Card("Theme", "", Ui.Combo(["Use Windows setting", "Light", "Dark"], (int)s.Theme, i => { Set(x => x.Theme = (AppTheme)i); App.ApplyThemeToAll(); })),
            Ui.Card("Open the folder after extraction", "", Ui.Toggle(s.OpenFolderAfterExtract, v => Set(x => x.OpenFolderAfterExtract = v))),
            Ui.Card("If the extracted file already exists", "", Ui.Combo(["Ask", "Replace", "Skip", "Keep both files"], (int)s.Overwrite, i => Set(x => x.Overwrite = (OverwriteMode)i))),

            Head("Security"),
            Ui.Card("Delete temporary files", "When you open a file from an archive, 7Rar extracts it to a temporary folder. These files are deleted when 7Rar closes, and leftovers are deleted when it starts. The files that you changed or that are still open are kept.",
                Ui.Toggle(s.DeleteTempFiles, v => Set(x => x.DeleteTempFiles = v))),
            Ui.Card("Delete leftover temporary files", "For example, after a crash.", clean),
            Ui.Card("Overwrite temporary files before deletion", "It makes recovery harder on hard disks. SSDs can keep old copies of data, so use BitLocker for real protection.",
                Ui.Toggle(s.WipeTempFiles, v => Set(x => x.WipeTempFiles = v))),
            Ui.Card("Mark extracted files as downloaded", "If the archive was downloaded, Windows also checks the files from it before they are opened.",
                Ui.Combo(["Never", "Always", "Only Office files"], (int)ShellSettings.Zone, i => ShellSettings.Zone = (ZoneMode)i)),
            Ui.Card("Do not extract dangerous file types", "Blocked files are shown in the messages of task. Files inside nested archives are checked when that archive is opened.",
                Ui.Toggle(s.BlockFileTypes, v => { Set(x => x.BlockFileTypes = v); masks.IsEnabled = v; })),
            Ui.Card("Dangerous file types", "Masks separated with spaces.", masks),
            Ui.Card("Use saved passwords automatically", "", Ui.Toggle(s.UseSavedPasswords, v => Set(x => x.UseSavedPasswords = v))),

            Ui.Card("Remember recent archives", "The start page shows them. The list is deleted when you turn this off.",
                Ui.Toggle(s.RememberRecent, v => { Set(x => x.RememberRecent = v); if (!v) Store.ClearRecent(); })),

            Head("Explorer menu"),
            Ui.Card("Show 7Rar in the Explorer menu", "", Ui.Toggle(ShellSettings.MenuEnabled, v => ShellSettings.MenuEnabled = v)),
            Ui.Card("Use a submenu", "For the classic menu. The Windows 11 menu always has a submenu.", Ui.Toggle(ShellSettings.Cascaded, v => ShellSettings.Cascaded = v)),
            Ui.Card("Show icons in the classic menu", "", Ui.Toggle(ShellSettings.Icons, v => ShellSettings.Icons = v)),

            Head("About"),
            Ui.Card("7Rar " + version, "Based on 7-Zip by Igor Pavlov. GNU LGPL, with the unRAR license restriction for the code that extracts RAR archives.", links)));
    }

    static void OpenFile(string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, name);
        if (File.Exists(path))
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
    }
}
