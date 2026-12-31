using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SevenRar.Core;
using Windows.Graphics;

namespace SevenRar.UI;

/// <summary>Small window for the commands from Explorer menu. It closes after success.</summary>
public sealed partial class JobWindow : Window
{
    const double TitleBarHeight = 36;
    readonly CommandLine _command;
    readonly Grid _root = new();
    readonly Grid _content = new();
    readonly bool _dialog;

    public JobWindow(CommandLine command)
    {
        _command = command;
        _dialog = command.ShowDialog && command.Verb is Verb.Create or Verb.Extract;
        Title = "7Rar";
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "7Rar.ico"));
        ExtendsContentIntoTitleBar = true;
        if (_dialog && AppWindow.Presenter is OverlappedPresenter p)
        {
            p.IsMinimizable = false;
            p.IsMaximizable = false;
            p.IsResizable = false;
        }
        var drag = new Grid { Height = TitleBarHeight, Padding = new Thickness(12, 0, 140, 0) };
        drag.Children.Add(new TextBlock { Text = "7Rar", VerticalAlignment = VerticalAlignment.Center });
        _root.Style = Ui.Style("WindowStyle");
        _root.RowDefinitions.Add(new() { Height = new GridLength(TitleBarHeight) });
        _root.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(_content, 1);
        _root.Children.Add(drag);
        _root.Children.Add(_content);
        Content = _root;
        SetTitleBar(drag);
        App.Register(this);
        _root.Loaded += async (_, _) =>
        {
            if (!_dialog)
                ShowTasks();
            await RunAsync(_root.XamlRoot);
        };
        Closed += (_, _) =>
        {
            foreach (var j in App.Jobs)
                j.Cancel();
        };
    }

    void ShowTasks()
    {
        _content.Children.Clear();
        _content.Children.Add(new TasksView(true));
        var scale = _root.XamlRoot.RasterizationScale;
        AppWindow.ResizeClient(new SizeInt32((int)(560 * scale), (int)(300 * scale)));
    }

    async Task RunAsync(XamlRoot root)
    {
        var show = false;
        try { show = await StartAsync(root); }
        catch (EngineException e) { await Dialogs.MessageAsync(root, "Error", e.Message); }
        await Task.WhenAll(App.Jobs.Select(j => j.Finished));
        if (!show && App.Jobs.All(j => j.State is JobState.Canceled || j.State == JobState.Done && !j.HasLog))
            Close();
    }

    /// <summary>true: the window must stay open to show the result.</summary>
    async Task<bool> StartAsync(XamlRoot root)
    {
        var c = _command;
        if (c.Paths.Count == 0)
            return false;
        var type = c.Type.Length > 0 ? c.Type : null;
        var host = _dialog ? new Dialogs.FormHost(this, _content) : null;
        switch (c.Verb)
        {
            case Verb.Extract:
                var open = c.ShowDialog && Store.LoadSettings().OpenFolderAfterExtract;
                if (c.ShowDialog)
                {
                    if (await Dialogs.ExtractAsync(root, c.Paths, Path.GetDirectoryName(c.Paths[0])!, type: type, host: host) is { } list)
                    {
                        ShowTasks();
                        foreach (var o in list)
                            await Commands.ExtractAsync(root, o, open);
                    }
                    break;
                }
                foreach (var p in c.Paths)
                {
                    // '*' is replaced with the name of archive
                    var dest = c.Output.Replace("*", Archive.BaseName(p));
                    await Commands.ExtractAsync(root, new() { ArchivePath = p, Destination = dest.Length == 0 ? Path.GetDirectoryName(p)! : dest, RemoveDuplicateRoot = c.RemoveDuplicateRoot, Overwrite = OverwriteMode.Ask, Type = type }, open);
                }
                break;
            case Verb.Test:
                return await Commands.TestAsync(root, c.Paths, type) != null;
            case Verb.Hash:
                await Commands.HashAsync(root, c.Paths, c.Method.Length > 0 ? c.Method : "SHA256");
                break;
            case Verb.Create:
                if (type == "hash")
                {
                    App.Queue.Add("Checksum file", j => j.RunAsync(["a", "-thash", "-sccUTF-8", "-bsp1", "-y", "-spd", "--", c.Output, .. c.Paths]));
                    break;
                }
                var folder = Path.GetDirectoryName(c.Paths[0])!;
                if (c.ShowDialog)
                {
                    if (await Dialogs.CreateAsync(root, c.Paths, folder, c.Output.Length > 0 ? Archive.BaseName(c.Output) : null, type, host) is { } o)
                    {
                        ShowTasks();
                        await Commands.AddCreateCheckedAsync(root, o);
                    }
                    break;
                }
                var output = Path.IsPathFullyQualified(c.Output) ? c.Output : Path.Combine(folder, c.Output);
                var ext = "." + (type ?? "7z");
                if (!output.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                    output += ext;
                await Commands.AddCreateCheckedAsync(root, new() { ArchivePath = output, Sources = c.Paths, Profile = new() { Format = type ?? "7z" } });
                break;
        }
        return false;
    }
}
