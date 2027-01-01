using System.Diagnostics;
using System.Globalization;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;

namespace SevenRar.Core;

public static class Backups
{
    const string TaskFolder = "7Rar";
    const string TimeFormat = "yyyy-MM-dd HH-mm-ss";

    static string SafeName(string name) => string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim(' ', '.');

    public static async Task RunAsync(Job job, BackupPlan plan)
    {
        try
        {
            if (plan.Sources.Count == 0 || plan.Destination.Length == 0)
                throw new JobFailedException("The backup has no source files or no destination folder.");
            var missing = plan.Sources.Where(s => !Path.Exists(s)).ToList();
            if (missing.Count == plan.Sources.Count)
                throw new JobFailedException("Cannot find source files: " + string.Join(", ", missing));
            foreach (var m in missing)
                job.AddLog("Cannot find " + m);

            string? password = null;
            if (plan.PasswordId is { } id)
                password = Store.LoadPasswords().FirstOrDefault(p => p.Id == id)?.Password
                    // the backup must not be saved without encryption, if the user has selected it
                    ?? throw new JobFailedException("The password of this backup was deleted. Select another password.");
            var profile = (Store.LoadProfiles().FirstOrDefault(p => p.Name == plan.Profile) ?? Store.DefaultProfile()).Clone();
            profile.DeleteSources = false;
            var name = $"{SafeName(plan.Name)} {DateTime.Now.ToString(TimeFormat, CultureInfo.InvariantCulture)}.{profile.Extension}";
            await Operations.CreateAsync(job, new CreateOptions
            {
                ArchivePath = Path.Combine(plan.Destination, name),
                Sources = plan.Sources.Except(missing).ToList(),
                Profile = profile,
                Password = password,
            });
            DeleteOld(plan, job);
            SetResult(plan, job.HasLog ? "Done, with warnings" : "Done");
        }
        catch (Exception e)
        {
            SetResult(plan, e is OperationCanceledException ? "Canceled" : "Failed: " + e.Message);
            throw;
        }
    }

    static void SetResult(BackupPlan plan, string result)
    {
        var all = Store.LoadBackups();
        if (all.FirstOrDefault(p => p.Id == plan.Id) is not { } p)
            return;
        p.LastRun = DateTime.Now;
        p.LastResult = result;
        Store.Save(all);
    }

    /// <summary>One copy can have some files (volumes). They have the same time in the name.</summary>
    static void DeleteOld(BackupPlan plan, Job job)
    {
        if (plan.Keep <= 0)
            return;
        string[] files;
        try { files = Directory.GetFiles(plan.Destination); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            job.AddLog("Old backups were not deleted: " + e.Message);
            return;
        }
        var regex = new Regex("^" + Regex.Escape(SafeName(plan.Name)) + @" (\d{4}-\d\d-\d\d \d\d-\d\d-\d\d)\.(7z|zip|exe|tar(\.\w+)?)(\.\d{3,}|\.rev\d+)?$");
        foreach (var copy in files
            .Select(f => (File: f, Match: regex.Match(Path.GetFileName(f))))
            .Where(x => x.Match.Success)
            .GroupBy(x => x.Match.Groups[1].Value)
            .OrderByDescending(g => g.Key, StringComparer.Ordinal)
            .Skip(plan.Keep))
            foreach (var (file, _) in copy)
                try { File.Delete(file); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    job.AddLog("Old backup was not deleted: " + Path.GetFileName(file) + " (" + e.Message + ")");
                }
    }

    static string TaskName(BackupPlan plan) => $@"\{TaskFolder}\{plan.Id}";

    public static string TaskXml(BackupPlan plan, string exe)
    {
        static string E(string s) => SecurityElement.Escape(s)!;
        var start = DateTime.Today.Add(plan.Schedule == Schedule.Hourly ? TimeSpan.Zero : plan.Time).ToString("s", CultureInfo.InvariantCulture);
        var trigger = plan.Schedule switch
        {
            Schedule.Hourly => $"<TimeTrigger><Repetition><Interval>PT1H</Interval></Repetition><StartBoundary>{start}</StartBoundary></TimeTrigger>",
            Schedule.Weekly => $"<CalendarTrigger><StartBoundary>{start}</StartBoundary><ScheduleByWeek><DaysOfWeek><{plan.Day}/></DaysOfWeek><WeeksInterval>1</WeeksInterval></ScheduleByWeek></CalendarTrigger>",
            _ => $"<CalendarTrigger><StartBoundary>{start}</StartBoundary><ScheduleByDay><DaysInterval>1</DaysInterval></ScheduleByDay></CalendarTrigger>",
        };
        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.3" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>{E("7Rar backup: " + plan.Name)}</Description></RegistrationInfo>
              <Triggers>{trigger}</Triggers>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <StartWhenAvailable>true</StartWhenAvailable>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>7</Priority>
              </Settings>
              <Actions><Exec><Command>{E(exe)}</Command><Arguments>--backup {plan.Id}</Arguments></Exec></Actions>
            </Task>
            """;
    }

    static async Task<(int Code, string Error)> SchtasksAsync(params string[] args)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
        };
        foreach (var a in args)
            info.ArgumentList.Add(a);
        using var p = Process.Start(info)!;
        _ = p.StandardOutput.ReadToEndAsync();
        var error = await p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        return (p.ExitCode, error.Trim());
    }

    /// <summary>Creates, changes or deletes the task in Windows Task Scheduler.</summary>
    public static async Task ScheduleAsync(BackupPlan plan, bool remove = false)
    {
        if (remove || plan.Schedule == Schedule.Manual)
        {
            if ((await SchtasksAsync("/Query", "/TN", TaskName(plan))).Code == 0)
                await SchtasksAsync("/Delete", "/F", "/TN", TaskName(plan));
            return;
        }
        var temp = TempFolders.Create();
        try
        {
            var xml = Path.Combine(temp, "task.xml");
            await File.WriteAllTextAsync(xml, TaskXml(plan, Environment.ProcessPath!), Encoding.Unicode);
            var (code, error) = await SchtasksAsync("/Create", "/F", "/TN", TaskName(plan), "/XML", xml);
            if (code != 0)
                throw new IOException("Cannot create the task in Windows Task Scheduler. " + error);
        }
        finally { TempFolders.Delete(temp); }
    }
}
