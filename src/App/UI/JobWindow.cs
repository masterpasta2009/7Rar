using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SevenRar.Core;
using Windows.Graphics;

namespace SevenRar.UI;

/// <summary>Small window for the commands from Explorer menu. It closes after success.</summary>
public sealed partial class JobWindow : Window
{
    readonly CommandLine _command;

    public JobWindow(CommandLine command)
    {
        _command = command;
        Title = "7Rar";
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "7Rar.ico"));
        SystemBackdrop = new MicaBackdrop();
        var root = new Grid { Children = { new TasksView(true) } };
        Content = root;
        App.Register(this);
        root.Loaded += async (_, _) =>
        {
            var scale = root.XamlRoot.RasterizationScale;
            AppWindow.Resize(command.ShowDialog ? new SizeInt32((int)(680 * scale), (int)(720 * scale)) : new SizeInt32((int)(560 * scale), (int)(280 * scale)));
            await RunAsync(root.XamlRoot);
        };
        Closed += (_, _) =>
        {
            foreach (var j in App.Jobs)
                j.Cancel();
        };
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
        switch (c.Verb)
        {
            case Verb.Extract:
                var open = c.ShowDialog && Store.LoadSettings().OpenFolderAfterExtract;
                if (c.ShowDialog)
                {
                    await Commands.ExtractWithDialogAsync(root, c.Paths, Path.GetDirectoryName(c.Paths[0])!, type: type);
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
                    if (await Dialogs.CreateAsync(root, c.Paths, folder, c.Output.Length > 0 ? Archive.BaseName(c.Output) : null, type) is { } o)
                        await Commands.AddCreateCheckedAsync(root, o);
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
