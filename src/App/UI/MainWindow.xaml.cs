using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SevenRar.Core;
using Windows.Graphics;

namespace SevenRar.UI;

public sealed partial class MainWindow : Window
{
    static readonly (string Name, string Glyph, Func<UserControl> Create)[] s_tools =
    [
        ("Start", "\uE7B8", () => new StartPage()),
        ("Tasks", "\uE9D5", () => new TasksView()),
        ("Batch", "\uE8F1", () => new BatchPage()),
        ("Backups", "\uE81C", () => new BackupsPage()),
        ("Passwords", "\uE8D7", () => new PasswordsPage()),
        ("Profiles", "\uE9E9", () => new ProfilesPage()),
        ("Settings", "\uE713", () => new SettingsPage()),
    ];

    bool _closing, _selecting;

    public MainWindow(IReadOnlyList<string> paths, string type)
    {
        InitializeComponent();
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "7Rar.ico"));
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(DragArea);
        App.Register(this);
        AddNavigation();
        App.JobsChanged += UpdateTasks;
        Activated += (_, e) =>
        {
            if (e.WindowActivationState != WindowActivationState.Deactivated)
                foreach (var b in Browsers)
                    b.CheckOpenedFiles();
        };
        AppWindow.Closing += async (_, e) =>
        {
            if (_closing || !App.Jobs.Any(j => j.IsActive))
                return;
            e.Cancel = true;
            if (!await Dialogs.ConfirmAsync(Root.XamlRoot, "Stop the tasks?", "Some tasks are not finished. If you close 7Rar, they will be canceled.", "Stop and close"))
                return;
            _closing = true;
            foreach (var j in App.Jobs)
                j.Cancel();
            await Task.WhenAll(App.Jobs.Select(j => j.Finished));
            Close();
        };
        Closed += (_, _) => App.JobsChanged -= UpdateTasks;

        foreach (var p in paths)
            AddBrowser(p, type);
        if (paths.Count == 0)
            Show(AddTab(), "Start");
        Tabs.SelectedIndex = 0;
        var first = true;
        Root.Loaded += (_, _) =>
        {
            if (!first)
                return;
            first = false;
            var scale = Root.XamlRoot.RasterizationScale;
            AppWindow.Resize(new SizeInt32((int)(1180 * scale), (int)(740 * scale)));
        };
    }

    IEnumerable<BrowserView> Browsers => Tabs.TabItems.Cast<TabViewItem>().Select(t => ((TabPages)t.Tag).Browser).OfType<BrowserView>().ToList();

    void AddNavigation()
    {
        foreach (var t in s_tools.Where(t => t.Name != "Settings"))
        {
            Nav.MenuItems.Add(new NavigationViewItem { Content = t.Name, Icon = new FontIcon { Glyph = t.Glyph }, Tag = t.Name });
            if (t.Name != "Start")
                continue;
            Nav.MenuItems.Add(new NavigationViewItem { Content = "Browse", Icon = new FontIcon { Glyph = "\uE8B7" }, Tag = "Browse" });
            Nav.MenuItems.Add(new NavigationViewItemSeparator());
        }
    }

    void Nav_Invoked(NavigationView sender, NavigationViewItemInvokedEventArgs e)
    {
        if (_selecting) // NavigationView calls it also when the program changes SelectedItem
            return;
        var name = e.IsSettingsInvoked ? "Settings" : (string)e.InvokedItemContainer.Tag;
        if (name != "Browse")
            OpenTool(name);
        else if (CurrentTab is { } c && c.Browser == null)
            Browse((TabViewItem)Tabs.SelectedItem, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        else
            Show((TabViewItem)Tabs.SelectedItem, "Browse");
        UpdateNavigation();
    }

    void UpdateNavigation()
    {
        var name = CurrentTab?.Name;
        _selecting = true;
        Nav.SelectedItem = name == "Settings" ? Nav.SettingsItem : Nav.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(n => (string)n.Tag == name);
        _selecting = false;
    }

    // ---- tabs. TabView shows only the strip, and the page is shown under it, near the navigation pane

    /// <summary>Pages that were opened in one tab. They are kept, so "Browse" returns to the archive after a look at the settings.</summary>
    sealed class TabPages
    {
        public readonly Dictionary<string, UserControl> Pages = [];
        public string Name = "";
        public string BrowserTitle = "7Rar";
        public BrowserView? Browser => Pages.GetValueOrDefault("Browse") as BrowserView;
    }

    TabPages? CurrentTab => (Tabs.SelectedItem as TabViewItem)?.Tag as TabPages;

    TabViewItem AddTab()
    {
        var tab = new TabViewItem { Tag = new TabPages() };
        Tabs.TabItems.Add(tab);
        return tab;
    }

    public void AddBrowser(string path, string type = "") => Browse(AddTab(), path, type);

    void Browse(TabViewItem tab, string path, string type = "")
    {
        var pages = (TabPages)tab.Tag;
        if (pages.Browser is not { } b)
        {
            pages.Pages["Browse"] = b = new BrowserView();
            b.TitleChanged += title =>
            {
                pages.BrowserTitle = title;
                if (pages.Name == "Browse")
                    Show(tab, "Browse", false);
            };
            b.Loaded += (_, _) => b.CheckOpenedFiles();
            b.OpenInNewTab += p => AddBrowser(p);
        }
        Show(tab, "Browse");
        b.Navigate(path, type);
    }

    void Show(TabViewItem tab, string name, bool select = true)
    {
        var pages = (TabPages)tab.Tag;
        var tool = s_tools.FirstOrDefault(t => t.Name == name);
        if (!pages.Pages.ContainsKey(name))
        {
            var page = pages.Pages[name] = tool.Create();
            if (page is StartPage start)
            {
                start.OpenTool += n => Show(tab, n);
                start.OpenArchive += path => Browse(tab, path);
            }
        }
        pages.Name = name;
        tab.Header = name == "Browse" ? pages.BrowserTitle : name;
        tab.IconSource = new FontIconSource { Glyph = name != "Browse" ? tool.Glyph : pages.Browser!.IsArchive ? "\uF012" : "\uE8B7" };
        if (select)
            Tabs.SelectedItem = tab;
        if (ReferenceEquals(tab, Tabs.SelectedItem))
            ShowCurrent();
    }

    void OpenTool(string name) => Show(Tabs.SelectedItem as TabViewItem ?? AddTab(), name);

    void ShowCurrent()
    {
        var page = CurrentTab?.Pages.GetValueOrDefault(CurrentTab.Name);
        if (Host.Children.FirstOrDefault() != page)
        {
            Host.Children.Clear();
            if (page != null)
                Host.Children.Add(page);
        }
        if (page != null)
            Title = ((TabViewItem)Tabs.SelectedItem).Header + " - 7Rar";
        UpdateNavigation();
    }

    void Tabs_Changed(object sender, SelectionChangedEventArgs e) => ShowCurrent();

    void Tabs_Add(TabView sender, object args) => Show(AddTab(), "Start");

    void Tabs_Close(TabView sender, TabViewTabCloseRequestedEventArgs e) => CloseTab(e.Tab);

    void CloseTab(TabViewItem tab)
    {
        ((TabPages)tab.Tag).Browser?.Close();
        Tabs.TabItems.Remove(tab);
        if (Tabs.TabItems.Count == 0)
            Close();
    }

    void NewTab_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e) { e.Handled = true; Tabs_Add(Tabs, e); }
    void CloseTab_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e) { e.Handled = true; if (Tabs.SelectedItem is TabViewItem t) CloseTab(t); }

    // ---- tasks

    void UpdateTasks()
    {
        var active = App.Jobs.Where(j => j.IsActive).ToList();
        var failed = App.Jobs.Count(j => j.State == JobState.Failed);
        TaskButton.Visibility = active.Count > 0 || failed > 0 ? Visibility.Visible : Visibility.Collapsed;
        TaskProgress.Visibility = active.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        var current = active.LastOrDefault(j => j.State != JobState.Waiting);
        TaskProgress.Value = current?.Percent ?? 0;
        TaskText.Text = current != null ? $"{current.Title}: {current.StateText}" + (active.Count > 1 ? $" (+{active.Count - 1})" : "")
            : active.Count > 0 ? $"Tasks: {active.Count}" : failed == 1 ? "1 task failed. Click for details" : $"{failed} tasks failed. Click for details";
    }

    void TaskButton_Click(object sender, RoutedEventArgs e) => OpenTool("Tasks");
}
