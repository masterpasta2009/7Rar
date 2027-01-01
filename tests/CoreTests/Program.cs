// Runs the operations of 7Rar with the real engine, in a temporary folder.
using System.Security.Cryptography;
using System.Text;
using SevenRar.Core;

var root = Path.Combine(Path.GetTempPath(), "7Rar-tests-" + Environment.ProcessId);
var engine = args.Length > 0 ? args[0] : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "Release", "7z.exe"));
Engine.ExePath = engine;
Store.Folder = Path.Combine(root, "settings");
TempFolders.Root = Path.Combine(root, "temp");
var filter = args.Length > 1 ? args[1] : "";
var failed = 0;

string P(params string[] p) => Path.Combine([root, .. p]);
static void Check(bool ok, string what) { if (!ok) throw new Exception("Check failed: " + what); }
static string Hash(string dir) => string.Join('\n', Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
    .Select(f => Path.GetRelativePath(dir, f) + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f)))).Order(StringComparer.Ordinal));
static uint Crc32Ref(byte[] data)
{
    var crc = 0xFFFFFFFFu;
    foreach (var b in data)
    {
        crc ^= b;
        for (var k = 0; k < 8; k++)
            crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
    }
    return ~crc;
}
static ulong Crc64Ref(byte[] data)
{
    var crc = ulong.MaxValue;
    foreach (var b in data)
    {
        crc ^= b;
        for (var k = 0; k < 8; k++)
            crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xC96C5795D7870F42UL : crc >> 1;
    }
    return ~crc;
}
static async Task<Job> Run(Func<Job, Task> work, JobState expected = JobState.Done)
{
    var job = new Job("test", work);
    await job.ExecuteAsync();
    Check(job.State == expected, $"state {job.State}, log: {job.Log}");
    return job;
}
async Task Test(string name, Func<Task> body)
{
    if (!name.Contains(filter, StringComparison.OrdinalIgnoreCase))
        return;
    if (Directory.Exists(root))
        Directory.Delete(root, true);
    Directory.CreateDirectory(P("src", "папка ü"));
    File.WriteAllText(P("src", "a.txt"), string.Concat(Enumerable.Repeat("hello world\n", 20000)));
    File.WriteAllText(P("src", "папка ü", "файл [1] 日本.txt"), "unicode");
    File.WriteAllBytes(P("src", "r.bin"), RandomNumberGenerator.GetBytes(500_000));
    File.WriteAllText(P("src", "run.exe"), "not a program");
    File.WriteAllBytes(P("src", "empty"), []);
    try
    {
        await body();
        var left = Directory.Exists(TempFolders.Root) ? Directory.GetFiles(TempFolders.Root, "*", SearchOption.AllDirectories) : [];
        Check(left.Length == 0, "temporary files: " + string.Join(", ", left));
        var parts = Directory.GetFiles(root, "*tmp*", SearchOption.AllDirectories);
        Check(parts.Length == 0, "partial files: " + string.Join(", ", parts));
        Console.WriteLine("ok    " + name);
    }
    catch (Exception e)
    {
        failed++;
        Console.WriteLine($"FAIL  {name}\n{e.Message}\n{e.StackTrace?.Split('\n').LastOrDefault(l => l.Contains("d.MoveNext") && !l.Contains("g__Test"))}");
    }
}
CreateOptions New(string name, Profile p, string? password = null, bool replace = true) =>
    new() { ArchivePath = P(name), Sources = [P("src")], Profile = p, Password = password, Replace = replace };
Task<Job> Extract(string name, string to, string? password = null, JobState expected = JobState.Done) =>
    Run(j => Operations.ExtractAsync(j, new() { ArchivePath = P(name), Destination = P(to), Password = password }), expected);
void Damage(string name, int pos, int len)
{
    using var f = File.OpenWrite(P(name));
    f.Position = pos;
    f.Write(RandomNumberGenerator.GetBytes(len));
}

foreach (var p in new Profile[]
{
    new() { Format = "7z" }, new() { Format = "zip" }, new() { Format = "tar" }, new() { Format = "tar.gz" },
    new() { Format = "tar.xz" }, new() { Format = "tar.bz2" }, new() { Format = "7z", Method = "PPMd", Dictionary = "32m", Threads = 2, Solid = false },
    new() { Format = "zip", Method = "LZMA", Dictionary = "8m" }, new() { Format = "zip", Gpu = true }, new() { Format = "7z", Level = 0 },
    new() { Format = "7z", ExtraArgs = "-mf=off \"-xr!no such file\"", TestAfter = true }, new() { Format = "7z", RecoveryPercent = 5 },
    new() { Format = "zip", RecoveryPercent = 5, TestAfter = true }, new() { Format = "7z", Sfx = true },
    new() { Format = "7z", Threads = 4 },
})
    await Test($"create + extract {p.Format} {p.Method} level {p.Level} rr {p.RecoveryPercent} sfx {p.Sfx} gpu {p.Gpu} threads {p.Threads}", async () =>
    {
        var name = "x." + p.Extension;
        var job = await Run(j => Operations.CreateAsync(j, New(name, p)));
        Check(job.Output == P(name) && File.Exists(job.Output) && !job.HasLog, "output " + job.Log);
        await Extract(name, "out");
        Check(Hash(P("src")) == Hash(P("out", "src")), "content");
        Check(await Operations.RecordPercentAsync(P(name)) == p.RecoveryPercent, "recovery record");
    });

foreach (var f in new[] { "7z", "zip" })
    await Test("password " + f, async () =>
    {
        var psw = f == "zip" ? "p$ \"ss\" %a" : "pä$ \"ss\" 日本";
        await Run(j => Operations.CreateAsync(j, New("x." + f, new() { Format = f, TestAfter = true, RecoveryPercent = 3 }, psw)));
        await Extract("x." + f, "out", psw);
        Check(Hash(P("src")) == Hash(P("out", "src")), "content");
        await Extract("x." + f, "bad", "wrong", JobState.Failed);
        await Extract("x." + f, "none", null, JobState.Failed);
        Check(await Archive.FindPasswordAsync(P("x." + f), ["a", "b"]) == (false, null), "no password");
        Check(await Archive.FindPasswordAsync(P("x." + f), ["a", psw, "b"]) == (true, psw), "find password");
        // the change of encrypted archive
        await Run(j => Operations.AddItemsAsync(j, P("x." + f), @"src\new", [P("src", "a.txt")], psw, f == "7z"));
        var l = await Archive.ListAsync(P("x." + f), psw);
        Check(l.Entries.Where(e => !e.IsDir && e.Size > 0).All(e => e.Encrypted), "new file is encrypted");
        if (f == "7z")
            try { await Archive.ListAsync(P("x." + f)); Check(false, "names are encrypted"); } catch (EngineException e) { Check(e.Result.Asked, "asked"); }
        Check(await Operations.RecordPercentAsync(P("x." + f)) == 3, "recovery record");
        await Run(j => Operations.DeleteItemsAsync(j, P("x." + f), [@"src\new"], psw));
        await Run(j => Operations.RenameItemAsync(j, P("x." + f), "src", "dst", psw));
        await Extract("x." + f, "out2", psw);
        Check(Hash(P("src")) == Hash(P("out2", "dst")), "content after changes");
    });

await Test("list", async () =>
{
    await Run(j => Operations.CreateAsync(j, New("x.7z", new())));
    var l = await Archive.ListAsync(P("x.7z"));
    Check(l.Entries.Count == 7 && l.Type == "7z" && l.CanModify && !l.IsEncrypted && l.SingleRoot() == "src", "properties");
    var a = l.Entries.Single(e => e.Path == @"src\a.txt");
    Check(a is { Size: 240000, IsDir: false, Crc.Length: 8 } && a.Modified > DateTime.Now.AddMinutes(-5), "entry");
});

foreach (var f in new[] { "7z", "zip" })
    await Test("compact listing matches " + f, async () =>
    {
        var p = f == "7z" ? new Profile() : new Profile { Format = "zip" };
        await Run(j => Operations.CreateAsync(j, New("x." + f, p)));
        var full = await Archive.ListAsync(P("x." + f));
        var entries = new List<ArchiveEntry>();
        var compact = await Archive.ListCompactAsync(P("x." + f), null, null, default,
            (path, isDir, hasSize, size, hasPacked, packed, hasModified, modified, crc, encrypted, method) =>
                entries.Add(new ArchiveEntry
                {
                    Path = path.ToString(), IsDir = isDir, Size = hasSize ? size : null, Packed = hasPacked ? packed : null,
                    Modified = hasModified ? modified : null, Crc = crc.ToString(), Encrypted = encrypted, Method = method.ToString(),
                }));
        Check(compact.Type == full.Type && compact.CanModify == full.CanModify, "header properties");
        Check(entries.Count == full.Entries.Count, $"count {entries.Count} != {full.Entries.Count}");
        foreach (var e in full.Entries)
        {
            var c = entries.Single(x => x.Path == e.Path);
            Check(c.IsDir == e.IsDir && c.Size == e.Size && c.Packed == e.Packed && c.Encrypted == e.Encrypted, "entry " + e.Path);
            Check(c.Crc.Equals(e.Crc, StringComparison.OrdinalIgnoreCase), "crc " + e.Path);
            Check(c.Method == e.Method, $"method {e.Path}: '{c.Method}' != '{e.Method}'");
            if (e.Modified is { } t)
                Check(c.Modified is { } ct && Math.Abs((t - ct).TotalSeconds) < 1, "time " + e.Path);
        }
        var streamed = new List<ArchiveEntry>();
        var l = await Archive.ListAsync(P("x." + f), onEntry: e => streamed.Add(e));
        Check(l.Entries.Count == 0 && streamed.Count == full.Entries.Count, "streamed listing");
    });

await Test("count existing for extraction", async () =>
{
    await Run(j => Operations.CreateAsync(j, New("x.7z", new())));
    var dest = P("out", "src");
    Directory.CreateDirectory(Path.Combine(dest, "папка ü"));
    File.WriteAllText(Path.Combine(dest, "a.txt"), "x");
    Check(await Operations.CountExistingAsync(P("x.7z"), null, null, dest, null, "", true) == 1, "root prefix");
    Check(await Operations.CountExistingAsync(P("x.7z"), null, null, dest, null, "", false) == 0, "no prefix strip");
    var dest2 = P("out2", "other");
    Directory.CreateDirectory(Path.Combine(dest2, "src"));
    File.WriteAllText(Path.Combine(dest2, "src", "a.txt"), "x");
    Check(await Operations.CountExistingAsync(P("x.7z"), null, null, dest2, null, "", true) == 1, "other folder name");
    var dest3 = P("out3");
    Directory.CreateDirectory(dest3);
    File.WriteAllText(Path.Combine(dest3, "a.txt"), "x");
    Check(await Operations.CountExistingAsync(P("x.7z"), null, null, dest3, [@"src\a.txt", @"src\папка ü"], "src", false) == 1, "items and base folder");
    Check(await Operations.CountExistingAsync(P("x.7z"), null, null, dest3, null, "src", false) == 1, "base folder");
    Check(await Operations.CountExistingAsync(P("x.7z"), null, null, dest, [@"src\a.txt", @"src\b.txt"], "", true) == 1, "items");
});

await Test("extract selected items from folder", async () =>
{
    await Run(j => Operations.CreateAsync(j, New("x.zip", new() { Format = "zip" })));
    await Run(j => Operations.ExtractAsync(j, new() { ArchivePath = P("x.zip"), Destination = P("out"), BaseFolder = "src", Items = [@"src\папка ü", @"src\a.txt"] }));
    Check(Directory.GetFileSystemEntries(P("out")).Select(Path.GetFileName).Order().SequenceEqual(["a.txt", "папка ü"]), "items");
    Check(File.Exists(P("out", "папка ü", "файл [1] 日本.txt")), "folder content");
});

await Test("overwrite modes", async () =>
{
    await Run(j => Operations.CreateAsync(j, New("x.7z", new())));
    foreach (var (mode, content, count) in new[] { (OverwriteMode.Skip, "old", 1), (OverwriteMode.Replace, "unicode", 1), (OverwriteMode.KeepBoth, "old", 2) })
        foreach (var items in new[] { null, new[] { @"src\папка ü" } })
        {
            var dir = P("out" + mode + (items == null), "src", "папка ü");
            var file = Path.Combine(dir, "файл [1] 日本.txt");
            Directory.CreateDirectory(dir);
            File.WriteAllText(file, "old");
            await Run(j => Operations.ExtractAsync(j, new() { ArchivePath = P("x.7z"), Overwrite = mode, Items = items, BaseFolder = items == null ? "" : "src",
                Destination = items == null ? P("out" + mode + true) : P("out" + mode + false, "src") }));
            Check(File.ReadAllText(file) == content && Directory.GetFiles(dir).Length == count, $"{mode} {items == null}");
        }
});

await Test("blocked file types", async () =>
{
    Store.Save(new Settings { BlockFileTypes = true, BlockedFileTypes = "exe" });
    File.WriteAllText(P("src", "run.exe.config"), "x");
    await Run(j => Operations.CreateAsync(j, New("x.7z", new())));
    var job = await Extract("x.7z", "out");
    Check(!File.Exists(P("out", "src", "run.exe")) && File.Exists(P("out", "src", "run.exe.config")) && job.Log.Contains("run.exe"), "blocked");
    Check(Operations.IsBlocked(@"a\RUN.EXE. .", ["*.exe"]) && Operations.IsBlocked("x.exe:s", ["*.exe"]) && !Operations.IsBlocked("exe", ["*.exe"]), "names");
});

await Test("mark of the web", async () =>
{
    var old = ShellSettings.Zone;
    foreach (var f in new[] { "7z", "tar.gz" })
        await Run(j => Operations.CreateAsync(j, New("x." + f, new() { Format = f })));
    foreach (var f in new[] { "7z", "tar.gz" })
    {
        File.WriteAllText(P("x." + f) + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
        await Extract("x." + f, "out" + f);
        Check(old == ZoneMode.Never || File.ReadAllText(P("out" + f, "src", "run.exe") + ":Zone.Identifier").Contains("ZoneId=3"), "zone " + f);
    }
});

await Test("repair with record", async () =>
{
    await Run(j => Operations.CreateAsync(j, New("x.7z", new() { RecoveryPercent = 10 })));
    var sha = SHA256.HashData(File.ReadAllBytes(P("x.7z")));
    Damage("x.7z", 100_000, 20_000);
    await Extract("x.7z", "bad", null, JobState.Failed);
    var job = await Run(j => Operations.RepairAsync(j, P("x.7z"), null));
    Check(SHA256.HashData(File.ReadAllBytes(job.Output!)).SequenceEqual(sha), "exact copy");
});

foreach (var f in new[] { "zip", "7z" })
    await Test("repair without record " + f, async () =>
    {
        await Run(j => Operations.CreateAsync(j, New("x." + f, new() { Format = f, Solid = false })));
        Damage("x." + f, 50_000, 100); // r.bin or a.txt
        if (f == "zip")
            using (var s = File.OpenWrite(P("x." + f))) s.SetLength(s.Length - 100); // the end of central directory
        var job = await Run(j => Operations.RepairAsync(j, P("x." + f), null));
        Check(job.Output!.Contains(".rebuilt") && job.Log.Contains("r.bin"), job.Log);
        var l = await Archive.ListAsync(job.Output);
        Check(l.Entries.Any(e => e.Path == @"src\a.txt") && l.Entries.All(e => !e.Path.EndsWith("r.bin")), string.Join('\n', l.Entries.Select(e => e.Path)));
        await Run(j => Operations.TestAsync(j, [job.Output], _ => null));
    });

await Test("volumes and recovery volumes", async () =>
{
    var job = await Run(j => Operations.CreateAsync(j, New("x.7z", new() { VolumeSize = "100k", RecoveryVolumes = 2, TestAfter = true })));
    Check(job.Output == P("x.7z.001") && File.Exists(P("x.7z.rev02")), "files");
    File.Delete(P("x.7z.001"));
    File.Delete(P("x.7z.003"));
    await Run(j => Operations.RepairAsync(j, P("x.7z.rev01"), null));
    await Extract("x.7z.001", "out");
    Check(Hash(P("src")) == Hash(P("out", "src")), "content");
    await Run(j => Operations.CreateAsync(j, New("x.7z", new() { VolumeSize = "100k" })), JobState.Failed); // it must not mix volumes
});

await Test("update keeps files and record, replace doesn't", async () =>
{
    await Run(j => Operations.CreateAsync(j, New("x.7z", new() { RecoveryPercent = 5 })));
    await Run(j => Operations.CreateAsync(j, new() { ArchivePath = P("x.7z"), Sources = [P("src", "a.txt")], Profile = new() }));
    Check((await Archive.ListAsync(P("x.7z"))).Entries.Count == 8 && await Operations.RecordPercentAsync(P("x.7z")) == 5, "update");
    await Run(j => Operations.CreateAsync(j, new() { ArchivePath = P("x.7z"), Sources = [P("src", "a.txt")], Profile = new(), Replace = true }));
    Check((await Archive.ListAsync(P("x.7z"))).Entries.Count == 1, "replace");
});

await Test("cancel keeps old archive", async () =>
{
    foreach (var replace in new[] { true, false })
    {
        await Run(j => Operations.CreateAsync(j, New("x.7z", new())));
        var old = File.ReadAllBytes(P("x.7z"));
        File.WriteAllBytes(P("src", "big"), RandomNumberGenerator.GetBytes(150_000_000));
        var job = new Job("", j => Operations.CreateAsync(j, New("x.7z", new() { Level = 9 }, replace: replace)));
        var run = job.ExecuteAsync();
        await Task.Delay(700);
        job.TogglePause();
        Check(job.State == JobState.Paused, "pause");
        var p = job.Percent;
        await Task.Delay(700);
        Check(job.Percent <= p + 1, "progress in pause");
        job.TogglePause();
        job.Cancel();
        await run;
        Check(job.State == JobState.Canceled && File.ReadAllBytes(P("x.7z")).SequenceEqual(old), "old archive " + job.State);
        File.Delete(P("src", "big"));
    }
});

await Test("queue", async () =>
{
    var q = new JobQueue();
    var active = 0; var max = 0; var order = new List<int>();
    var gate = new TaskCompletionSource();
    var jobs = Enumerable.Range(0, 6).Select(i => new Job("", async j =>
    {
        lock (order) { order.Add(i); max = Math.Max(max, ++active); }
        if (i == 0) await gate.Task;
        await Task.Delay(20);
        lock (order) active--;
        if (i == 3) throw new JobFailedException("x");
    })).ToList();
    jobs.ForEach(j => q.Add(j));
    jobs[2].Cancel();
    q.Prioritize(jobs[5]);
    gate.SetResult();
    await Task.WhenAll(jobs.Select(j => j.Finished));
    Check(max == 1 && order.SequenceEqual([0, 5, 1, 3, 4]) && jobs[2].State == JobState.Canceled && jobs[3].State == JobState.Failed, string.Join(',', order));
});

await Test("convert", async () =>
{
    await Run(j => Operations.CreateAsync(j, New("x.7z", new(), "p")));
    await Run(j => Operations.ConvertAsync(j, P("x.7z"), "p", New("y.zip", new() { Format = "zip" })));
    await Extract("y.zip", "out");
    Check(Hash(P("src")) == Hash(P("out", "src")), "content");
});

await Test("backup", async () =>
{
    var psw = new SavedPassword { Label = "b", Password = "secret" };
    Store.Save([psw]);
    Check(!Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(Store.Folder, "passwords.dat"))).Contains("secret"), "passwords are encrypted");
    var plan = new BackupPlan { Name = "My: files", Sources = [P("src")], Destination = P("bak"), Keep = 2, PasswordId = psw.Id };
    Store.Save([plan]);
    Directory.CreateDirectory(P("bak"));
    File.WriteAllText(P("bak", "My_ files other.7z"), "it must not be deleted");
    for (var i = 0; i < 3; i++)
    {
        await Run(j => Backups.RunAsync(j, plan));
        await Task.Delay(1100);
    }
    var files = Directory.GetFiles(P("bak"));
    Check(files.Length == 3, string.Join('\n', files));
    Check(Store.LoadBackups()[0].LastResult == "Done", "result");
    Store.Save(new List<SavedPassword>());
    await Run(j => Backups.RunAsync(j, plan), JobState.Failed);
    Check(Directory.GetFiles(P("bak")).Length == 3 && Store.LoadBackups()[0].LastResult.StartsWith("Failed"), "deleted password");
    foreach (var s in Enum.GetValues<Schedule>())
        _ = System.Xml.Linq.XDocument.Parse(Backups.TaskXml(new() { Name = "<&\">", Schedule = s }, @"C:\a & b\7Rar.exe").Replace("UTF-16", "UTF-8"));
});

await Test("hash algorithms", async () =>
{
    var alg = Enumerable.Range(0, 20000).Select(i => (byte)(i * 37 + (i >> 3))).ToArray();
    File.WriteAllBytes(P("src", "alg.bin"), alg);
    File.WriteAllBytes(P("src", "nine.bin"), "123456789"u8.ToArray());
    var files = new[] { P("src", "alg.bin"), P("src", "nine.bin") };
    var expected = new Dictionary<string, string[]>
    {
        ["CRC32"] = [Crc32Ref(alg).ToString("X8"), "CBF43926"],
        ["CRC64"] = [Crc64Ref(alg).ToString("X16"), "995DC9BBDF1939FA"],
        ["SHA1"] = [Convert.ToHexString(SHA1.HashData(alg)), "F7C3BC1D808E04732ADF679965CCC34CA7AE3441"],
        ["SHA256"] = [Convert.ToHexString(SHA256.HashData(alg)), "15E2B0D3C33891EBB0F1EF609EC419420C20E320CE94C65FBC8C3312448EB225"],
    };
    foreach (var (method, hashes) in expected)
    {
        var r = await Operations.HashAsync(new Job("", _ => Task.CompletedTask), files, method);
        foreach (var h in hashes)
            Check(r.Lines.Any(l => l.Contains(h, StringComparison.OrdinalIgnoreCase)), $"{method} missing {h}: {string.Join('\n', r.Lines)}");
    }
});

await Test("hash and test", async () =>
{
    var r = await Task.Run(() => Operations.HashAsync(new Job("", _ => Task.CompletedTask), [P("src", "a.txt")], "SHA256"));
    Check(r.Lines.Any(l => l.Contains(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(P("src", "a.txt")))), StringComparison.OrdinalIgnoreCase)), string.Join('\n', r.Lines));
    await Run(j => Operations.CreateAsync(j, New("x.7z", new())));
    await Run(j => Operations.TestAsync(j, [P("x.7z")], _ => null));
    Damage("x.7z", 60_000, 50);
    await Run(j => Operations.TestAsync(j, [P("x.7z")], _ => null), JobState.Failed);
});

await Test("temporary folders", () =>
{
    var dead = Path.Combine(TempFolders.Root, "99999996-1", "1");
    var other = Path.Combine(TempFolders.Root, "user folder");
    Directory.CreateDirectory(dead);
    Directory.CreateDirectory(other);
    File.WriteAllText(Path.Combine(dead, "x"), "x");
    File.SetAttributes(Path.Combine(dead, "x"), FileAttributes.ReadOnly);
    TempFolders.Wipe = true;
    var opened = Path.Combine(TempFolders.Root, "99999996-2", "1");
    Directory.CreateDirectory(opened);
    File.WriteAllText(Path.Combine(opened, "x"), "x");
    TempFolders.MarkOpened(opened);
    TempFolders.MarkOpened(opened);
    File.SetLastWriteTimeUtc(Path.Combine(opened, "x"), DateTime.UtcNow.AddSeconds(5));
    TempFolders.DeleteLeftovers();
    Check(File.Exists(Path.Combine(opened, "x")), "changed file is kept");
    TempFolders.ClearMark(opened);
    TempFolders.DeleteLeftovers();
    Check(!Directory.Exists(opened), "opened file");
    var own = TempFolders.Create();
    File.WriteAllText(P("mine"), "mine");
    Native.CreateHardLink(Path.Combine(own, "link"), P("mine"), 0);
    TempFolders.DeleteLeftovers();
    Check(!Directory.Exists(dead) && Directory.Exists(other) && Directory.Exists(own), "leftovers");
    Check(TempFolders.DeleteOwn() && !Directory.Exists(own) && File.ReadAllText(P("mine")) == "mine", "hard link is not wiped");
    TempFolders.Wipe = false;
    try { TempFolders.Delete(P("src")); Check(false, "delete outside"); } catch (ArgumentException) { }
    return Task.CompletedTask;
});

await Test("names", () =>
{
    foreach (var (path, name) in new[] { ("a.7z", "a"), ("a.tar.gz", "a"), ("a.7z.001", "a"), ("a.part01.rar", "a"), ("a.7z.rev01", "a"), ("a.b.zip", "a.b"), ("a", "a~"), ("setup.partial.zip", "setup.partial") })
        Check(Archive.BaseName(path) == name, path + " " + Archive.BaseName(path));
    Check(Settings.ParseMasks("exe;.bat *.c, d.txt").SequenceEqual(["*.exe", "*.bat", "*.c", "d.txt"]), "masks");
    var c = CommandLine.Parse(["x", "-oC:\\a b\\", "-spe", "-snz1", "-ad", "-an"]);
    Check(CommandLine.Split("\"C:\\a b\\7Rar.exe\" x  -o\"C:\\x y\\\" -ad \"\" -- \"C:\\ф.7z\"").SequenceEqual(["C:\\a b\\7Rar.exe", "x", "-oC:\\x y\\", "-ad", "", "--", "C:\\ф.7z"]), "split");
    Check(c is { Verb: Verb.Extract, Output: "C:\\a b\\", RemoveDuplicateRoot: true, ShowDialog: true }, "command line");
    return Task.CompletedTask;
});

if (Directory.Exists(root))
    Directory.Delete(root, true);
Console.WriteLine(failed == 0 ? "All tests passed" : $"Failed: {failed}");
return failed == 0 ? 0 : 1;
