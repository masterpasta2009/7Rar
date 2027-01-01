using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SevenRar.Core;

public sealed class CreateOptions
{
    public required string ArchivePath;
    public required IReadOnlyList<string> Sources;
    public required Profile Profile;
    public string? Password;
    /// <summary>true: old archive is replaced after success. false: files are added to it.</summary>
    public bool Replace;
}

public sealed class ExtractOptions
{
    public required string ArchivePath;
    public required string Destination;
    public string? Password;
    public OverwriteMode Overwrite = OverwriteMode.Skip;
    /// <summary>Paths in archive. null: all files.</summary>
    public IReadOnlyList<string>? Items;
    /// <summary>These folders are removed from the paths of items.</summary>
    public string BaseFolder = "";
    public bool RemoveDuplicateRoot;
    public bool DeleteArchive;
    public string? Type;
}

/// <summary>The work of tasks. All methods are called from the Job, in background thread.</summary>
public static partial class Operations
{
    static readonly string[] s_common = ["-sccUTF-8", "-scsUTF-8", "-bsp1", "-y"];

    static async Task WithTemp(Func<string, Task> work)
    {
        var temp = TempFolders.Create();
        try { await work(temp); }
        finally { TempFolders.Delete(temp); }
    }

    // ---- create

    [GeneratedRegex(@"^\d+[bkmg]?$", RegexOptions.IgnoreCase)] private static partial Regex SizeRegex();
    [GeneratedRegex(@"""([^""]*)""|(\S+)")] private static partial Regex ArgRegex();

    static List<string> MethodArgs(Profile p, string format)
    {
        List<string> a = ["-t" + format, "-mx" + p.Level.ToString(CultureInfo.InvariantCulture)];
        if (p.Method.Length > 0)
            a.Add(format == "zip" ? "-mm=" + p.Method : "-m0=" + p.Method);
        if (p.Dictionary.Length > 0 && p.Level > 0)
        {
            if (!SizeRegex().IsMatch(p.Dictionary))
                throw new JobFailedException("Incorrect dictionary size: " + p.Dictionary);
            var ppmd = p.Method.Equals("PPMd", StringComparison.OrdinalIgnoreCase);
            a.Add((ppmd ? "-mmem=" : "-md=") + p.Dictionary);
        }
        if (format == "7z" && !p.Solid)
            a.Add("-ms=off");
        if (p.Threads > 0)
            a.Add("-mmt" + p.Threads.ToString(CultureInfo.InvariantCulture));
        if (format == "zip" && p.Gpu)
            a.Add("-mgpu=on");
        foreach (Match m in ArgRegex().Matches(p.ExtraArgs))
        {
            var s = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
            if (!s.StartsWith('-') || s == "--")
                throw new JobFailedException("Additional parameters must start with '-': " + s);
            a.Add(s);
        }
        return a;
    }

    public static Task CreateAsync(Job job, CreateOptions o) => WithTemp(async temp =>
    {
        var p = o.Profile;
        var archive = Path.GetFullPath(o.ArchivePath);
        foreach (var s in o.Sources)
        {
            if (!Path.Exists(s))
                throw new JobFailedException("Cannot find " + s);
            if (o.Replace && s.Equals(archive, StringComparison.OrdinalIgnoreCase))
                throw new JobFailedException("The archive can't replace its own source file: " + s);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(archive)!);

        var isTar = p.Format.StartsWith("tar.", StringComparison.Ordinal);
        var volumes = p.VolumeSize.Trim();
        if (volumes.Length > 0 && !SizeRegex().IsMatch(volumes))
            throw new JobFailedException("Incorrect volume size: " + volumes);
        var useRecord = p.RecoveryPercent > 0 && p.Format is ("7z" or "zip") && volumes.Length == 0 && !p.Sfx;
        var useRev = p.RecoveryVolumes > 0 && volumes.Length > 0;

        // New archive is written with another name. So old archive is not lost after error or cancel.
        var update = !o.Replace && volumes.Length == 0 && !isTar && File.Exists(archive);
        var percent = update ? await RecordPercentAsync(archive, job.Token) : 0;
        var stages = (isTar ? 2 : 1) + (useRecord || useRev || percent > 0 ? 1 : 0) + (p.TestAfter ? 1 : 0);
        var stage = 0;
        var output = update || volumes.Length > 0 ? archive : archive + ".new.7rar-tmp";
        if (volumes.Length > 0 && File.Exists(archive + ".001"))
            throw new JobFailedException("The archive already exists: " + archive + ".001");

        List<string> encrypt = [];
        if (!string.IsNullOrEmpty(o.Password))
        {
            if (p.Format is not ("7z" or "zip"))
                throw new JobFailedException("Only 7z and zip archives can be encrypted");
            if (o.Password.Contains('\n') || o.Password.Contains('\r'))
                throw new JobFailedException("The password can't contain line breaks.");
            if (p.Format == "zip" && !o.Password.All(char.IsAscii))
                throw new JobFailedException("ZIP passwords can contain only Latin letters, digits and common symbols. Use another password or the 7z format.");
            encrypt.Add("-p");
            if (p.Format == "7z" && p.EncryptNames)
                encrypt.Add("-mhe=on");
            if (p.Format == "zip")
                encrypt.Add("-mem=AES256");
        }

        try
        {
            job.SetStage(stage++, stages, "Compressing");
            var list = "-i@" + WriteList(temp, "list.txt", o.Sources);
            if (isTar)
            {
                // shortcut: it needs free space for the .tar file. A pipe between two processes doesn't need it
                var tar = Path.Combine(temp, Archive.BaseName(archive) + ".tar");
                await job.RunAsync(["a", "-ttar", .. s_common, "-ssw", "-spd", list, "--", tar]);
                job.SetStage(stage++, stages, "Compressing");
                var format = p.Format[4..] switch { "gz" => "gzip", "bz2" => "bzip2", var x => x };
                await job.RunAsync(["a", .. MethodArgs(p, format), .. s_common, "--", output, tar]);
            }
            else
            {
                List<string> args = ["a", .. MethodArgs(p, p.Format), .. s_common, "-ssw", "-spd", .. encrypt];
                if (volumes.Length > 0)
                    args.Add("-v" + volumes);
                if (p.Sfx && p.Format == "7z")
                    args.Add("-sfx" + Path.Combine(Path.GetDirectoryName(Engine.ExePath)!, "7z.sfx"));
                await job.RunAsync([.. args, list, "--", output], encrypt.Count > 0 ? o.Password : null);
            }

            var first = volumes.Length > 0 ? archive + ".001" : output;
            if (useRecord || percent > 0 && !useRev)
            {
                if (useRecord)
                    job.SetStage(stage++, stages, "Adding recovery record");
                await job.RunAsync(["rr", "-sccUTF-8", $"-n{(useRecord ? p.RecoveryPercent : percent)}", "--", first]);
            }
            else if (useRev && File.Exists(first))
            {
                job.SetStage(stage++, stages, "Creating recovery volumes");
                await job.RunAsync(["rv", "-sccUTF-8", $"-n{p.RecoveryVolumes}", "--", first]);
            }
            if (p.TestAfter)
            {
                job.SetStage(stage, stages, "Testing");
                await job.RunAsync(["t", .. s_common, "-spd", "--", first], o.Password);
            }
            if (output != archive)
                File.Move(output, archive, true);
            job.Output = volumes.Length > 0 ? first : archive;
        }
        catch
        {
            DeletePartial(output, volumes.Length > 0, update);
            throw;
        }

        if (p.DeleteSources)
        {
            if (job.HasLog)
                job.AddLog("Source files were not deleted, because there were warnings.");
            else if (!Native.Recycle(o.Sources))
                job.AddLog("Cannot move source files to the Recycle Bin.");
        }
    });

    static void DeletePartial(string output, bool volumes, bool update)
    {
        List<string> files = [output + ".tmp", output + ".7rar-tmp"];
        if (volumes)
        {
            // there was no name.001 before the start
            var dir = Path.GetDirectoryName(output)!;
            if (Directory.Exists(dir))
                files.AddRange(Directory.GetFiles(dir, Path.GetFileName(output) + ".*")
                    .Where(f => VolumeRegex().IsMatch(f[output.Length..])));
        }
        else if (!update)
            files.Add(output);
        foreach (var f in files)
            TryDelete(f);
    }

    [GeneratedRegex(@"^\.(\d{3,}|rev\d+)(\.tmp|\.7rar-tmp)?$", RegexOptions.IgnoreCase)] private static partial Regex VolumeRegex();

    static void TryDelete(string file)
    {
        try { File.Delete(file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    // ---- extract, test

    public static Task ExtractAsync(Job job, ExtractOptions o) => WithTemp(async temp =>
    {
        Directory.CreateDirectory(o.Destination);
        var archive = o.ArchivePath;
        var type = o.Type;
        if (o.Items == null && string.IsNullOrEmpty(type) && Archive.IsCompressedTar(archive))
        {
            job.SetStage(0, 2, "Decompressing");
            await job.RunAsync(["x", .. s_common, "-snz1", "-spd", "-o" + temp, "--", archive], o.Password);
            var files = Directory.GetFiles(temp);
            if (files.Length == 1)
                archive = files[0];
            type = null;
            job.SetStage(1, 2, "Extracting");
        }
        else
            job.SetStage(0, 1, "Extracting");

        List<string> args = ["x", .. s_common, "-spd", "-snz" + (int)ShellSettings.Zone, "-o" + o.Destination.TrimEnd('\\') + "\\"];
        args.Add(o.Overwrite switch { OverwriteMode.Replace => "-aoa", OverwriteMode.KeepBoth => "-aou", _ => "-aos" });
        if (o.RemoveDuplicateRoot)
            args.Add("-spe");
        if (!string.IsNullOrEmpty(type))
            args.Add("-t" + type);

        // names are checked here, because 7-Zip doesn't report about excluded files
        IReadOnlyList<string>? items = o.Items;
        var masks = Store.LoadSettings().ActiveBlockMasks.ToList();
        if (masks.Count > 0)
        {
            var blocked = new List<string>();
            await Archive.ListAsync(archive, o.Password, type, job.Token, e =>
            {
                if (!e.IsDir && IsSelected(e.Path, o.Items) && IsBlocked(e.Path, masks))
                    blocked.Add(e.Path);
            });
            if (blocked.Count > 0)
            {
                foreach (var b in blocked)
                    job.AddLog("Blocked by the security settings: " + b);
                args.Add("-x@" + WriteList(temp, "blocked.txt", blocked));
            }
        }

        if (o.BaseFolder.Length > 0 && items != null)
        {
            // 7-Zip can't remove parent folders, so files are extracted to the folder in destination, and then moved
            var stage = Path.Combine(o.Destination, ".7rar-" + Guid.NewGuid().ToString("N")[..8]);
            try
            {
                var i = args.FindIndex(a => a.StartsWith("-o", StringComparison.Ordinal));
                args[i] = "-o" + stage;
                await job.RunAsync([.. args, "-i@" + WriteList(temp, "items.txt", items), "--", archive], o.Password);
                var from = Path.Combine(stage, o.BaseFolder);
                if (Directory.Exists(from))
                    MoveTree(from, o.Destination, o.Overwrite, job.Token);
            }
            finally
            {
                if (Directory.Exists(stage))
                    Directory.Delete(stage, true);
            }
        }
        else
        {
            if (items != null)
                args.Add("-i@" + WriteList(temp, "items.txt", items));
            await job.RunAsync([.. args, "--", archive], o.Password);
        }
        job.Output = o.Destination;
        if (o.DeleteArchive)
        {
            if (job.HasLog)
                job.AddLog("The archive was not deleted, because there were messages.");
            else if (!Native.Recycle(VolumesOf(o.ArchivePath)))
                job.AddLog("Cannot move the archive to the Recycle Bin.");
        }
    });

    static string WriteList(string temp, string name, IEnumerable<string> lines)
    {
        var path = Path.Combine(temp, name);
        File.WriteAllLines(path, lines, new UTF8Encoding(false));
        return path;
    }

    static bool IsSelected(string path, IReadOnlyList<string>? items) =>
        items == null || items.Any(i => path.Equals(i, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(i + "\\", StringComparison.OrdinalIgnoreCase));

    /// <summary>Number of files that the extraction would overwrite. Streaming, without keeping the listing.</summary>
    public static async Task<int> CountExistingAsync(string archive, string? password, string? type, string destination,
        IReadOnlyList<string>? items, string baseFolder, bool removeDuplicateRoot, CancellationToken token = default)
    {
        var destinationName = Path.GetFileName(destination);
        var basePrefix = baseFolder.Length > 0 ? baseFolder + "\\" : null;
        var trackRoot = basePrefix == null && removeDuplicateRoot;
        string? root = null;
        var rootValid = true;
        var plain = 0;
        var prefixed = 0;
        await Archive.ListAsync(archive, password, type, token, e =>
        {
            var path = e.Path;
            var sep = path.IndexOfAny(['\\', '/']);
            if (trackRoot)
            {
                if (sep < 0 && !e.IsDir)
                    rootValid = false;
                var r = sep < 0 ? path : path[..sep];
                if (root == null)
                    root = r;
                else if (!root.Equals(r, StringComparison.OrdinalIgnoreCase))
                    rootValid = false;
            }
            if (e.IsDir || (items != null && !IsSelected(path, items)))
                return;
            if (basePrefix != null)
            {
                var rel = path.StartsWith(basePrefix, StringComparison.OrdinalIgnoreCase) ? path[basePrefix.Length..] : path;
                if (File.Exists(Path.Combine(destination, rel)))
                    plain++;
                return;
            }
            if (File.Exists(Path.Combine(destination, path)))
                plain++;
            if (trackRoot && root != null && path.Length > root.Length + 1
                && path.StartsWith(root, StringComparison.OrdinalIgnoreCase) && path[root.Length] is '\\' or '/'
                && File.Exists(Path.Combine(destination, path[(root.Length + 1)..])))
                prefixed++;
        });
        if (basePrefix != null)
            return plain;
        return trackRoot && rootValid && root != null && root.Equals(destinationName, StringComparison.OrdinalIgnoreCase) ? prefixed : plain;
    }

    /// <summary>Windows ignores dots and spaces at the end of names, and ':' starts the name of stream.</summary>
    public static bool IsBlocked(string path, IEnumerable<string> masks)
    {
        var name = path[(path.LastIndexOfAny(['\\', '/']) + 1)..].Split(':')[0].TrimEnd('.', ' ', '_');
        return masks.Any(m => Archive.MatchesMask(m, name));
    }

    static void MoveTree(string from, string to, OverwriteMode mode, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(to);
        foreach (var d in Directory.GetDirectories(from))
        {
            token.ThrowIfCancellationRequested();
            var target = Path.Combine(to, Path.GetFileName(d));
            if (Path.Exists(target) || (File.GetAttributes(d) & FileAttributes.ReparsePoint) != 0 && Directory.Exists(target))
                MoveTree(d, target, mode, token);
            else
                Directory.Move(d, target);
        }
        foreach (var f in Directory.GetFiles(from))
        {
            token.ThrowIfCancellationRequested();
            var target = Path.Combine(to, Path.GetFileName(f));
            if (Path.Exists(target))
            {
                if (mode == OverwriteMode.KeepBoth)
                    target = FreeName(target);
                else if (mode != OverwriteMode.Replace)
                    continue;
            }
            File.Move(f, target, true);
        }
    }

    public static string FreeName(string path)
    {
        if (!Path.Exists(path))
            return path;
        var dir = Path.GetDirectoryName(path)!;
        var name = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (var i = 2; ; i++)
        {
            var s = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!Path.Exists(s))
                return s;
        }
    }

    static List<string> VolumesOf(string path)
    {
        if (Archive.IsVolume(path))
        {
            var prefix = path[..path.LastIndexOf('.')];
            return [.. Directory.GetFiles(Path.GetDirectoryName(Path.GetFullPath(path))!, Path.GetFileName(prefix) + ".*")
                .Where(f => Archive.IsVolume(f) || Archive.IsRevVolume(f))];
        }
        var m = PartRegex().Match(path);
        if (m.Success)
            return [.. Directory.GetFiles(Path.GetDirectoryName(Path.GetFullPath(path))!, Path.GetFileName(m.Groups[1].Value) + ".part*.rar")
                .Where(f => PartRegex().Match(f) is { Success: true } x && Path.GetFileName(x.Groups[1].Value).Equals(Path.GetFileName(m.Groups[1].Value), StringComparison.OrdinalIgnoreCase))];
        return [path];
    }

    [GeneratedRegex(@"^(.*)\.part\d+\.rar$", RegexOptions.IgnoreCase)] private static partial Regex PartRegex();

    public static async Task TestAsync(Job job, IReadOnlyList<string> archives, Func<string, string?> password, string? type = null)
    {
        for (var i = 0; i < archives.Count; i++)
        {
            job.SetStage(i, archives.Count, "Testing " + Path.GetFileName(archives[i]));
            List<string> args = ["t", .. s_common, "-spd"];
            if (!string.IsNullOrEmpty(type))
                args.Add("-t" + type);
            var r = await job.RunAsync([.. args, "--", archives[i]], password(archives[i]), true);
            if (r.ExitCode > 1)
                job.AddLog($"{archives[i]}\n{r.Message}");
        }
        if (job.HasLog)
            throw new JobFailedException("Errors were found.");
    }

    // ---- change archive

    public static async Task<int> RecordPercentAsync(string archive, CancellationToken token = default)
    {
        if (Path.GetExtension(archive).ToLowerInvariant() is not (".7z" or ".zip"))
            return 0;
        var r = await Engine.RunAsync(["ri", "-sccUTF-8", "--", archive], token: token);
        return int.TryParse(r.Value("Recovery record")?.TrimEnd('%'), out var p) ? p : 0;
    }

    /// <summary>7-Zip writes new archive without the recovery record, so it's created again.</summary>
    static async Task ModifyAsync(Job job, string archive, Func<Task> change)
    {
        var percent = await RecordPercentAsync(archive, job.Token);
        job.SetStage(0, percent > 0 ? 2 : 1, "Updating archive");
        try { await change(); }
        catch
        {
            TryDelete(archive + ".tmp");
            throw;
        }
        if (percent > 0)
        {
            job.SetStage(1, 2, "Adding recovery record");
            await job.RunAsync(["rr", "-sccUTF-8", $"-n{percent}", "--", archive]);
        }
        job.Output = archive;
    }

    public static Task DeleteItemsAsync(Job job, string archive, IReadOnlyList<string> items, string? password) => WithTemp(temp =>
        ModifyAsync(job, archive, () => job.RunAsync(["d", .. s_common, "-spd", "-i@" + WriteList(temp, "list.txt", items), "--", archive], password)));

    public static Task RenameItemAsync(Job job, string archive, string oldPath, string newPath, string? password) =>
        ModifyAsync(job, archive, () => job.RunAsync(["rn", .. s_common, "-spd", "--", archive, oldPath, newPath], password));

    /// <summary>Adds files to the folder that is inside the archive. encryptNames is for 7z only.</summary>
    public static Task AddItemsAsync(Job job, string archive, string folder, IReadOnlyList<string> files, string? password, bool encryptNames) => WithTemp(temp =>
        ModifyAsync(job, archive, async () =>
        {
            List<string> args = ["a", .. s_common, "-ssw", "-spd"];
            if (!string.IsNullOrEmpty(password))
            {
                args.Add("-p");
                if (encryptNames)
                    args.Add("-mhe=on");
            }
            if (folder.Length == 0)
                await job.RunAsync([.. args, "-i@" + WriteList(temp, "list.txt", files), "--", archive], password);
            else
            {
                // 7-Zip uses the names from disk. So the same folders are created in temporary folder
                var stage = Path.Combine(temp, "stage");
                var target = Path.Combine(stage, folder);
                Directory.CreateDirectory(target);
                foreach (var f in files)
                    LinkTree(f, Path.Combine(target, Path.GetFileName(f)), job.Token);
                await job.RunAsync([.. args, "--", archive, Path.Combine(stage, folder.Split('\\')[0])], password);
            }
        }));

    static void LinkTree(string from, string to, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Directory.Exists(from))
        {
            Directory.CreateDirectory(to);
            foreach (var x in Directory.EnumerateFileSystemEntries(from))
                LinkTree(x, Path.Combine(to, Path.GetFileName(x)), token);
        }
        // hard links work only inside one volume. The attributes of link are the attributes of the source file.
        else if ((File.GetAttributes(from) & FileAttributes.ReadOnly) != 0 || !Native.CreateHardLink(to, from, 0))
            File.Copy(from, to, true);
    }

    // ---- recovery

    public static async Task AddRecordAsync(Job job, string archive, int percent)
    {
        job.SetStage(0, 1, "Adding recovery record");
        try { await job.RunAsync([percent == 0 ? "rr-" : "rr", "-sccUTF-8", .. percent == 0 ? Array.Empty<string>() : [$"-n{percent}"], "--", archive]); }
        catch
        {
            TryDelete(archive + ".7rar-tmp");
            throw;
        }
        job.Output = archive;
    }

    public static async Task AddRecoveryVolumesAsync(Job job, string volume, int count)
    {
        job.SetStage(0, 1, "Creating recovery volumes");
        await job.RunAsync(["rv", "-sccUTF-8", $"-n{count}", "--", volume]);
    }

    /// <summary>
    /// 1. Recovery record or recovery volumes restore the exact copy of original data.
    /// 2. Without them, all readable files are saved to new archive.
    /// </summary>
    public static Task RepairAsync(Job job, string archive, string? password) => WithTemp(async temp =>
    {
        job.SetStage(0, 3, "Searching for recovery data");
        var r = await job.RunAsync(["rc", "-sccUTF-8", "--", archive], allowErrors: true);
        foreach (var s in r.Lines)
            job.AddLog(s);
        if (r.ExitCode == 0)
        {
            job.Output = r.Value("Repaired archive") ?? archive;
            return;
        }
        if (Archive.IsVolume(archive) || Archive.IsRevVolume(archive))
            throw new JobFailedException("The volumes can't be restored.");

        job.SetStage(1, 3, "Extracting readable files");
        var files = Path.Combine(temp, "files");
        Directory.CreateDirectory(files);
        r = await job.RunAsync(["x", .. s_common, "-spd", "-o" + files, "--", archive], password, true);
        if (r.Asked && password == null || r.WrongPassword && !Directory.EnumerateFileSystemEntries(files).Any())
            throw new EngineException(r);
        // "ERROR: CRC Failed : folder\name" : these files were written, but their data is incorrect
        var damaged = 0;
        foreach (var e in r.Errors)
        {
            var i = e.LastIndexOf(" : ", StringComparison.Ordinal);
            if (!e.StartsWith("ERROR: ", StringComparison.Ordinal) || i < 0)
                continue;
            var path = Path.GetFullPath(Path.Combine(files, e[(i + 3)..].Trim()));
            if (path.StartsWith(files + "\\", StringComparison.OrdinalIgnoreCase) && File.Exists(path))
            {
                File.Delete(path);
                damaged++;
                job.AddLog("Lost: " + e[(i + 3)..].Trim());
            }
        }
        var num = Directory.EnumerateFiles(files, "*", SearchOption.AllDirectories).Count();
        if (num == 0)
            throw new JobFailedException("There are no readable files in this archive.");
        if (damaged == 0 && r.ExitCode == 0)
        {
            job.AddLog("All files in the archive are correct. Repair is not needed.");
            job.Output = archive;
            return;
        }

        job.SetStage(2, 3, "Creating new archive");
        var zip = Path.GetExtension(archive).Equals(".zip", StringComparison.OrdinalIgnoreCase);
        var output = FreeName(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(archive))!,
            Archive.BaseName(archive) + ".rebuilt" + (zip ? ".zip" : ".7z")));
        List<string> args = ["a", zip ? "-tzip" : "-t7z", .. s_common];
        if (password != null)
            args.Add("-p");
        try { await job.RunAsync([.. args, "--", output, files + "\\*"], password); }
        catch
        {
            DeletePartial(output, false, false);
            throw;
        }
        job.Output = output;
        job.AddLog($"Saved files: {num}. Damaged files: {damaged}. New archive: {output}");
    });

    // ---- other

    public static Task ConvertAsync(Job job, string archive, string? password, CreateOptions to) => WithTemp(async temp =>
    {
        var files = Path.Combine(temp, "files");
        await ExtractAsync(job, new ExtractOptions { ArchivePath = archive, Destination = files, Password = password, Overwrite = OverwriteMode.KeepBoth });
        if (job.HasLog)
            throw new JobFailedException("The archive was not converted, because some files were not extracted.");
        await CreateAsync(job, new CreateOptions
        {
            ArchivePath = to.ArchivePath,
            Sources = Directory.GetFileSystemEntries(files),
            Profile = to.Profile,
            Password = to.Password,
            Replace = to.Replace,
        });
    });

    public static async Task<EngineResult> HashAsync(Job job, IReadOnlyList<string> files, string method)
    {
        EngineResult? r = null;
        await WithTemp(async temp =>
        {
            job.SetStage(0, 1, "Calculating checksums");
            r = await job.RunAsync(["h", "-scrc" + method, .. s_common, "-spd", "-i@" + WriteList(temp, "list.txt", files)]);
        });
        return r!;
    }
}
