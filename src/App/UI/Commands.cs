using Microsoft.UI.Xaml;
using SevenRar.Core;

namespace SevenRar.UI;

/// <summary>The operations that are used in some places of user interface: dialogs first, then a task in the queue.</summary>
public static class Commands
{
    public static async Task<Job?> CreateAsync(XamlRoot root, IReadOnlyList<string> sources, string folder)
    {
        if (sources.Count == 0 || await Dialogs.CreateAsync(root, sources, folder) is not { } o)
            return null;
        return await AddCreateCheckedAsync(root, o);
    }

    public static async Task<Job?> AddCreateCheckedAsync(XamlRoot root, CreateOptions o)
    {
        // encrypted names: 7-Zip needs the old password to add files
        if (!o.Replace && o.Password == null && File.Exists(o.ArchivePath))
        {
            var (ok, password) = await Dialogs.GetPasswordAsync(root, o.ArchivePath);
            if (!ok)
                return null;
            o.Password = password;
        }
        return AddCreate(o);
    }

    static Job AddCreate(CreateOptions o) =>
        App.Queue.Add("Create " + Path.GetFileName(o.ArchivePath), j => Operations.CreateAsync(j, o));

    /// <summary>Asks for the password and about existing files, and adds the task.</summary>
    public static async Task<Job?> ExtractAsync(XamlRoot root, ExtractOptions o, bool openFolder)
    {
        if (o.Password == null)
        {
            (var ok, o.Password) = await Dialogs.GetPasswordAsync(root, o.ArchivePath);
            if (!ok)
                return null;
        }
        if (!await Dialogs.ResolveOverwriteAsync(root, o))
            return null;
        var job = App.Queue.Add("Extract " + Path.GetFileName(o.ArchivePath), j => Operations.ExtractAsync(j, o));
        if (openFolder)
            _ = OpenWhenFinishedAsync(job);
        return job;
    }

    static async Task OpenWhenFinishedAsync(Job job)
    {
        await job.Finished;
        if (job.State == JobState.Done && job.Output != null)
            TasksView.ShowInFolder(job.Output);
    }

    public static async Task ExtractWithDialogAsync(XamlRoot root, IReadOnlyList<string> archives, string folder, string? password = null,
        IReadOnlyList<string>? items = null, string baseFolder = "", string? type = null)
    {
        if (archives.Count == 0 || await Dialogs.ExtractAsync(root, archives, folder, items, baseFolder, type) is not { } list)
            return;
        var open = Store.LoadSettings().OpenFolderAfterExtract;
        foreach (var o in list)
        {
            o.Password = password;
            await ExtractAsync(root, o, open);
        }
    }

    public static async Task<Job?> TestAsync(XamlRoot root, IReadOnlyList<string> archives, string? type = null)
    {
        if (archives.Count == 0)
            return null;
        var passwords = new Dictionary<string, string?>();
        if (type != "hash")
            foreach (var a in archives)
            {
                var (ok, password) = await Dialogs.GetPasswordAsync(root, a);
                if (!ok)
                    return null;
                passwords[a] = password;
            }
        return App.Queue.Add(archives.Count == 1 ? "Test " + Path.GetFileName(archives[0]) : $"Test {archives.Count} archives",
            j => Operations.TestAsync(j, archives, a => passwords.GetValueOrDefault(a), type));
    }

    public static async Task HashAsync(XamlRoot root, IReadOnlyList<string> files, string method)
    {
        if (files.Count == 0)
            return;
        EngineResult? r = null;
        var job = App.Queue.Add("Checksum " + method, async j => r = await Operations.HashAsync(j, files, method));
        await job.Finished;
        if (r != null)
            await Dialogs.MessageAsync(root, "Checksum", string.Join('\n', r.Lines.SkipWhile(l => !l.StartsWith("---", StringComparison.Ordinal) && !l.Contains(" for ", StringComparison.Ordinal)).DefaultIfEmpty(string.Join('\n', r.Lines))));
    }

    public static void Repair(IReadOnlyList<string> archives)
    {
        foreach (var a in archives)
        {
            // the password can't be tested in damaged archive, so a wrong saved password must not stop the repair
            var password = Store.PasswordsFor(a).FirstOrDefault();
            App.Queue.Add("Repair " + Path.GetFileName(a), async j =>
            {
                try { await Operations.RepairAsync(j, a, password); }
                catch (EngineException e) when (e.Result.Asked || e.Result.WrongPassword)
                {
                    throw new JobFailedException("The password is needed to repair this archive. Add it to the Passwords page, and repeat the repair.");
                }
            });
        }
    }

    public static async Task<Job?> ProtectAsync(XamlRoot root, string archive)
    {
        if (Archive.IsVolume(archive))
        {
            var s = await Dialogs.InputAsync(root, "Recovery volumes", "Number of recovery volumes. Each of them can replace any lost volume.", "1", v => CheckNumber(v, 1));
            return s != null
                ? App.Queue.Add("Recovery volumes " + Path.GetFileName(archive), j => Operations.AddRecoveryVolumesAsync(j, archive, int.Parse(s)))
                : null;
        }
        var old = await Task.Run(() => Operations.RecordPercentAsync(archive));
        var p = await Dialogs.InputAsync(root, "Recovery record", "Size of recovery record, % of the archive (0: remove it)", old > 0 ? old.ToString() : "5", v => CheckNumber(v, 0));
        return p != null
            ? App.Queue.Add("Recovery record " + Path.GetFileName(archive), j => Operations.AddRecordAsync(j, archive, int.Parse(p)))
            : null;
    }

    static string? CheckNumber(string s, int min) => int.TryParse(s, out var n) && n >= min && n <= 100 ? null : $"Enter a number from {min} to 100.";
}
