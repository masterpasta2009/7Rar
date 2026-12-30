using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SevenRar.Core;

namespace SevenRar.UI;

public sealed partial class TasksView : UserControl
{
    public TasksView(bool compact = false)
    {
        InitializeComponent();
        Header.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        ParallelBox.SelectedIndex = Math.Clamp(App.Queue.Parallel, 1, 4) - 1;
        List.ItemsSource = App.Jobs;
        Loaded += (_, _) => { App.JobsChanged += Update; Update(); };
        Unloaded += (_, _) => App.JobsChanged -= Update;
    }

    void Update()
    {
        EmptyText.Visibility = App.Jobs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearButton.IsEnabled = App.Jobs.Any(j => !j.IsActive);
    }

    public static Visibility IsWaiting(JobState s) => s == JobState.Waiting ? Visibility.Visible : Visibility.Collapsed;
    public static Visibility HasOutput(JobState s, string? output) => s == JobState.Done && output != null ? Visibility.Visible : Visibility.Collapsed;
    public static Visibility ShowLog(bool active, bool hasLog) => !active && hasLog ? Visibility.Visible : Visibility.Collapsed;

    static Job JobOf(object sender) => (Job)((FrameworkElement)sender).Tag;
    void Pause_Click(object sender, RoutedEventArgs e) => JobOf(sender).TogglePause();
    void First_Click(object sender, RoutedEventArgs e) => App.Queue.Prioritize(JobOf(sender));
    void Cancel_Click(object sender, RoutedEventArgs e) => JobOf(sender).Cancel();
    void Show_Click(object sender, RoutedEventArgs e) => ShowInFolder(JobOf(sender).Output!);

    public static void ShowInFolder(string path)
    {
        var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        if (Directory.Exists(path))
            Process.Start(explorer, "\"" + path + "\"");
        else if (File.Exists(path))
            Process.Start(explorer, $"/select,\"{path}\"");
    }

    void Clear_Click(object sender, RoutedEventArgs e)
    {
        foreach (var j in App.Jobs.Where(j => !j.IsActive).ToList())
            App.Jobs.Remove(j);
        Update();
    }

    void Parallel_Changed(object sender, SelectionChangedEventArgs e)
    {
        var n = ParallelBox.SelectedIndex + 1;
        if (n == App.Queue.Parallel || n < 1)
            return;
        App.Queue.Parallel = n;
        App.Queue.StartNext();
        var s = Store.LoadSettings();
        s.ParallelTasks = n;
        Store.Save(s);
    }
}
