using System.Collections.ObjectModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using SevenRar.Core;
using Microsoft.UI;
using Windows.UI;

namespace SevenRar.UI;

public static class Program
{
    [STAThread]
    static int Main()
    {
        var settings = Store.LoadSettings();
        App.StartupSettings = settings;
        TempFolders.Wipe = settings.WipeTempFiles;
        CommandLine command;
        try { command = CommandLine.Parse(CommandLine.Split(Native.RawCommandLine).Skip(1).ToList()); }
        catch (IOException) { return 1; } // Explorer has closed the list of files
        if (command.Verb == Verb.Backup)
            return RunBackup(command.BackupId);

        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(p =>
        {
            SynchronizationContext.SetSynchronizationContext(new UiContext(DispatcherQueue.GetForCurrentThread()));
            new App(command);
        });
        if (Store.LoadSettings().DeleteTempFiles)
            TempFolders.DeleteOwn();
        return 0;
    }

    /// <summary>Windows Task Scheduler starts it without window. The result is shown in the page of backups.</summary>
    static int RunBackup(Guid id)
    {
        if (Store.LoadBackups().FirstOrDefault(p => p.Id == id) is not { } plan)
            return 1;
        var job = new Job(plan.Name, j => Backups.RunAsync(j, plan));
        job.ExecuteAsync().Wait();
        TempFolders.DeleteOwn();
        return job.State == JobState.Done ? 0 : 1;
    }
}

/// <summary>Without it, an exception after "await" in "async void" closes the program and doesn't call UnhandledException.</summary>
sealed class UiContext(DispatcherQueue queue) : SynchronizationContext
{
    public override void Post(SendOrPostCallback d, object? state) => queue.TryEnqueue(() =>
    {
        SetSynchronizationContext(this);
        try { d(state); }
        catch (Exception e) { App.Report(e); }
    });
    public override SynchronizationContext CreateCopy() => this;
}

public partial class App : Application
{
    readonly CommandLine _command;

    public static JobQueue Queue { get; } = new();
    public static ObservableCollection<Job> Jobs { get; } = [];
    public static List<Window> Windows { get; } = [];
    public static Settings StartupSettings { get; internal set; } = new();
    public static event Action? JobsChanged;

    public App(CommandLine command)
    {
        _command = command;
        InitializeComponent();
        UnhandledException += (_, e) => e.Handled = Report(e.Exception);
    }

    /// <summary>One wrong operation must not close other tabs and tasks.</summary>
    public static bool Report(Exception e)
    {
        if (Windows.FirstOrDefault(w => w.Content?.XamlRoot != null) is not { } w)
        {
            _ = Native.MessageBoxW(0, e.ToString(), "7Rar", 0x10);
            return false;
        }
        _ = Dialogs.MessageAsync(w.Content.XamlRoot, "Unexpected error", e.ToString());
        return true;
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var ui = DispatcherQueue.GetForCurrentThread();
        Job.Dispatch = a => { if (ui.HasThreadAccess) a(); else ui.TryEnqueue(() => a()); };
        Queue.Added += job =>
        {
            Jobs.Insert(0, job);
            job.PropertyChanged += (_, _) => JobsChanged?.Invoke();
            JobsChanged?.Invoke();
        };
        var settings = StartupSettings;
        Queue.Parallel = settings.ParallelTasks;
        if (settings.DeleteTempFiles)
            _ = DeleteTempLeftoversLaterAsync();

        if (_command.Verb == Verb.Open)
        {
            var w = new MainWindow(_command.Paths, _command.Type);
            w.Activate();
        }
        else
            new JobWindow(_command).Activate();
    }

    static async Task DeleteTempLeftoversLaterAsync()
    {
        await Task.Delay(1500);
        TempFolders.DeleteLeftovers();
    }

    /// <summary>Lets Windows release resident pages when 7Rar is idle, without interrupting running tasks.</summary>
    public static bool TrimMemory()
    {
        if (Jobs.Any(j => j.IsActive))
            return false;
        Native.TrimWorkingSet();
        return true;
    }

    public static void Register(Window w)
    {
        Windows.Add(w);
        w.Closed += (_, _) => Windows.Remove(w);
        ((FrameworkElement)w.Content).ActualThemeChanged += (_, _) => ApplyTitleBarTheme(w);
        ApplyTheme(w, StartupSettings.Theme);
        // The Windows 11 menu runs the program inside the context-menu package. Its AppUserModelID gives the window
        // the grey icon of the package, so the window uses the usual AppUserModelID of the program instead.
        if (Native.HasPackageIdentity)
            Native.SetWindowAppId(Microsoft.UI.Win32Interop.GetWindowFromWindowId(w.AppWindow.Id),
                Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "7Rar.exe"));
    }

    public static void ApplyThemeToAll()
    {
        var theme = Store.LoadSettings().Theme;
        Windows.ForEach(w => ApplyTheme(w, theme));
    }

    static void ApplyTheme(Window w, AppTheme theme)
    {
        if (w.Content is FrameworkElement e)
            e.RequestedTheme = theme switch { AppTheme.Light => ElementTheme.Light, AppTheme.Dark => ElementTheme.Dark, _ => ElementTheme.Default };
        ApplyTitleBarTheme(w);
    }

    static void ApplyTitleBarTheme(Window w)
    {
        if (w.Content is not FrameworkElement e)
            return;
        var dark = e.ActualTheme == ElementTheme.Dark;
        var bar = w.AppWindow.TitleBar;
        bar.PreferredTheme = dark ? Microsoft.UI.Windowing.TitleBarTheme.Dark : Microsoft.UI.Windowing.TitleBarTheme.Light;
        // the default colors depend on the accent color of Windows, and they can be invisible on the background of tabs
        var (text, inactive, hover) = dark ? (Colors.White, Color.FromArgb(255, 160, 160, 160), Color.FromArgb(40, 255, 255, 255))
            : (Colors.Black, Color.FromArgb(255, 110, 110, 110), Color.FromArgb(25, 0, 0, 0));
        bar.ButtonBackgroundColor = bar.ButtonInactiveBackgroundColor = Colors.Transparent;
        bar.ButtonForegroundColor = bar.ButtonHoverForegroundColor = bar.ButtonPressedForegroundColor = text;
        bar.ButtonInactiveForegroundColor = inactive;
        bar.ButtonHoverBackgroundColor = bar.ButtonPressedBackgroundColor = hover;
    }
}
