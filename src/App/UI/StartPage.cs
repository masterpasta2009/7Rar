using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SevenRar.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;

namespace SevenRar.UI;

public sealed partial class StartPage : UserControl
{
    readonly StackPanel _recent = new() { Spacing = 4 };

    public event Action<string>? OpenArchive;
    public event Action<string>? OpenTool;

    public StartPage()
    {
        var create = DropCard("\uE710", Color.FromArgb(255, 0x2E, 0x9E, 0x4F), "Create an archive", "Drop files and folders here", CreateAsync,
            Ui.Button("Choose files", null, async () => await CreateAsync(await Ui.PickFilesAsync(XamlRoot)), true),
            Ui.Button("Choose folder", null, async () => { if (await Ui.PickFolderAsync(XamlRoot) is { } f) await CreateAsync([f]); }));
        var open = DropCard("\uE896", Color.FromArgb(255, 0x1E, 0x88, 0xD2), "Open or extract", "Drop archives here: ZIP, 7z, RAR, TAR, ISO and more", OpenAsync,
            Ui.Button("Open archive", null, async () => await OpenAsync(await Ui.PickFilesAsync(XamlRoot)), true),
            Ui.Button("Extract", null, async () => await ExtractAsync(await Ui.PickFilesAsync(XamlRoot))));
        var top = Ui.Columns("*,*", create, open);
        top.ColumnSpacing = 12;

        var tools = Ui.Columns("*,*,*,*",
            Tile("\uE73E", "Test archives", async () =>
            {
                if (await Commands.TestAsync(XamlRoot, await Ui.PickFilesAsync(XamlRoot)) != null)
                    OpenTool?.Invoke("Tasks");
            }),
            Tile("\uE90F", "Repair archives", async () =>
            {
                var files = await Ui.PickFilesAsync(XamlRoot);
                Commands.Repair(files);
                if (files.Count > 0)
                    OpenTool?.Invoke("Tasks");
            }),
            Tile("\uEA18", "Add recovery data", async () =>
            {
                foreach (var f in await Ui.PickFilesAsync(XamlRoot))
                    await Commands.ProtectAsync(XamlRoot, f);
            }),
            Tile("\uE8AB", "Convert archives", () => { OpenTool?.Invoke("Batch"); return Task.CompletedTask; }));

        var head = Ui.Text("Recent archives", "BodyStrongTextBlockStyle");
        head.Margin = new Thickness(0, 12, 0, 0);
        Content = Ui.Page("What do you want to do?", "", Ui.Column(12, top, tools, head, _recent));
        Loaded += async (_, _) => await UpdateAsync();
    }

    static Border DropCard(string glyph, Color color, string title, string hint, Func<IReadOnlyList<string>, Task> drop, params UIElement[] buttons)
    {
        var row = Ui.Row(8, buttons);
        var icon = new FontIcon { Glyph = glyph, FontSize = 40, Foreground = new SolidColorBrush(color) };
        var body = Ui.Column(10, icon, Ui.Text(title, "SubtitleTextBlockStyle"), Ui.Hint(hint), row);
        foreach (var c in body.Children.Cast<FrameworkElement>())
            c.HorizontalAlignment = HorizontalAlignment.Center;
        var card = new Border { Style = Ui.Style("CardStyle"), Child = body, Padding = new Thickness(16, 28, 16, 28), AllowDrop = true };
        card.DragOver += (_, e) =>
        {
            if (!e.DataView.Contains(StandardDataFormats.StorageItems))
                return;
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = title;
        };
        card.Drop += async (_, e) =>
        {
            List<string> paths;
            var d = e.GetDeferral();
            try { paths = [.. (await e.DataView.GetStorageItemsAsync()).Select(i => i.Path).Where(p => p.Length > 0)]; }
            finally { d.Complete(); }
            await drop(paths);
        };
        return card;
    }

    static Button Tile(string glyph, string text, Func<Task> click)
    {
        var b = Ui.Button(text, glyph, async () => await click());
        b.HorizontalAlignment = HorizontalAlignment.Stretch;
        b.Padding = new Thickness(12, 14, 12, 14);
        return b;
    }

    async Task CreateAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count > 0 && await Commands.CreateAsync(XamlRoot, paths, Path.GetDirectoryName(paths[0].TrimEnd('\\')) ?? paths[0]) != null)
            OpenTool?.Invoke("Tasks");
    }

    async Task OpenAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 1)
            OpenArchive?.Invoke(paths[0]);
        else
            await ExtractAsync(paths);
    }

    async Task ExtractAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count > 0)
            await Commands.ExtractWithDialogAsync(XamlRoot, paths, Path.GetDirectoryName(paths[0])!);
    }

    async Task UpdateAsync()
    {
        // a file on disconnected network drive can be slow
        var files = await Task.Run(() => Store.LoadRecent().Where(File.Exists).Select(p => new FileInfo(p)).ToList());
        _recent.Children.Clear();
        foreach (var f in files)
        {
            var open = new Button
            {
                Style = Ui.Style("HeaderButtonStyle"), Padding = new Thickness(12, 8, 12, 8),
                Content = Ui.Columns("Auto,*", new Image { Source = Ui.FileType(f.Name, false).Icon, Width = 20, Height = 20 },
                    Ui.Column(0, Ui.Text(f.Name), Ui.Hint($"{f.DirectoryName}  \u2022  {Ui.SizeText(f.Length)}"))),
            };
            AutomationProperties.SetName(open, "Open " + f.Name);
            open.Click += (_, _) => OpenArchive?.Invoke(f.FullName);
            var extract = Ui.IconButton("\uE896", "Extract " + f.Name, async () => await ExtractAsync([f.FullName]));
            _recent.Children.Add(new Border { Style = Ui.Style("CardStyle"), Padding = new Thickness(4), Child = Ui.Columns("*,Auto", open, extract) });
        }
        if (files.Count == 0)
            _recent.Children.Add(Ui.Hint("The archives that you open will be here."));
    }
}
