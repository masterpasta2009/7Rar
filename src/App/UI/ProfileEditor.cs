using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SevenRar.Core;

namespace SevenRar.UI;

/// <summary>The settings of compression. It's used in the dialog for new archive and in the page of profiles.</summary>
public sealed partial class ProfileEditor : UserControl
{
    static readonly string[] s_formats = ["7z", "zip", "tar", "tar.gz", "tar.xz", "tar.bz2"];
    static readonly int[] s_levels = [0, 1, 3, 5, 7, 9];
    static readonly string[] s_dictionaries = ["", "1m", "4m", "16m", "32m", "64m", "128m", "256m", "512m", "1g"];
    static readonly Lazy<bool> s_hasGpu = new(Native.HasGpu);

    readonly ComboBox _format, _level, _method, _dictionary, _volume;
    readonly NumberBox _threads, _record, _rev;
    readonly CheckBox _solid = new() { Content = "Solid archive (smaller, but slower to extract one file)" };
    readonly CheckBox _names = new() { Content = "Encrypt file names, if there is a password" };
    readonly CheckBox _sfx = new() { Content = "Self-extracting program (.exe)" };
    readonly CheckBox _gpu = new() { Content = "Use GPU for files larger than 1 MB (faster, but larger archive)" };
    readonly CheckBox _test = new() { Content = "Test the archive when finished" };
    readonly CheckBox _delete = new() { Content = "Move source files to the Recycle Bin when finished" };
    readonly TextBox _extra = new() { Header = "Additional parameters of 7z.exe", PlaceholderText = "-mfb=64 -xr!*.tmp" };
    bool _loading;

    public event Action? FormatChanged;

    public ProfileEditor(bool expanded)
    {
        static NumberBox Number(string header, int max) => new()
        {
            Header = header, Minimum = 0, Maximum = max, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact, HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        _format = Ui.Combo(s_formats, 0, _ => Update(true), "Format");
        _level = Ui.Combo(["Store", "Fastest", "Fast", "Normal", "Maximum", "Ultra"], 3, header: "Compression level");
        _method = Ui.Combo([], -1, _ => Update(false), "Method");
        _dictionary = Ui.Combo(["Auto", "1 MB", "4 MB", "16 MB", "32 MB", "64 MB", "128 MB", "256 MB", "512 MB", "1 GB"], 0, header: "Dictionary");
        _volume = new ComboBox { Header = "Split to volumes", IsEditable = true, HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = "No", Items = { "", "10m", "25m", "100m", "700m", "4092m" } };
        _volume.SelectionChanged += (_, _) => DispatcherQueue.TryEnqueue(() => Update(false));
        _volume.TextSubmitted += (_, _) => DispatcherQueue.TryEnqueue(() => Update(false));
        _threads = Number("CPU threads (0: auto)", 256);
        _record = Number("Recovery record, %", 100);
        _rev = Number("Recovery volumes", 100);
        ToolTipService.SetToolTip(_record, "It can restore the archive, if this part of its data was damaged. 7z and zip only.");
        ToolTipService.SetToolTip(_rev, "Each recovery volume can replace any lost volume.");
        _sfx.Click += (_, _) => Update(true);
        _gpu.Click += (_, _) => Update(false);
        var more = new Expander
        {
            Header = "More options",
            IsExpanded = expanded,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = Ui.Column(12, Ui.Columns("*,*", _method, _dictionary), Ui.Columns("*,*", _threads, _volume),
                Ui.Columns("*,*", _record, _rev), Ui.Column(0, _solid, _names, _sfx, _gpu, _test, _delete), _extra),
        };
        Content = Ui.Column(12, Ui.Columns("*,*", _format, _level), more);
    }

    string Format => s_formats[Math.Max(0, _format.SelectedIndex)];

    void Update(bool format)
    {
        if (_loading)
            return;
        var is7z = Format == "7z";
        var isZip = Format == "zip";
        if (format)
        {
            var old = _method.SelectedItem as string;
            _method.Items.Clear();
            foreach (var m in is7z ? ["Auto", "LZMA2", "LZMA", "PPMd", "BZip2"] : isZip ? ["Auto", "Deflate", "Deflate64", "BZip2", "LZMA", "PPMd"] : new[] { "Auto" })
                _method.Items.Add(m);
            _method.SelectedIndex = Math.Max(0, _method.Items.IndexOf(old));
        }
        var hasVolumes = VolumeText.Length > 0;
        _method.IsEnabled = is7z || isZip;
        _solid.IsEnabled = _names.IsEnabled = _sfx.IsEnabled = is7z;
        _gpu.IsEnabled = isZip && _method.SelectedIndex is 0 or 1 && s_hasGpu.Value;
        _record.IsEnabled = (is7z || isZip) && !hasVolumes && !(is7z && _sfx.IsChecked == true);
        _rev.IsEnabled = hasVolumes;
        if (format)
            FormatChanged?.Invoke();
    }

    string VolumeText => (_volume.Text is { Length: > 0 } t ? t : _volume.SelectedItem as string ?? "").Trim();

    public void Load(Profile p)
    {
        _loading = true;
        _format.SelectedIndex = Math.Max(0, Array.IndexOf(s_formats, p.Format));
        _level.SelectedIndex = Math.Max(0, Array.FindLastIndex(s_levels, l => l <= p.Level));
        _dictionary.SelectedIndex = Math.Max(0, Array.IndexOf(s_dictionaries, p.Dictionary));
        _volume.SelectedIndex = -1;
        _volume.Text = p.VolumeSize;
        if (_volume.Items.IndexOf(p.VolumeSize) is >= 0 and var i)
            _volume.SelectedIndex = i;
        else
        {
            _volume.Items.Add(p.VolumeSize);
            _volume.SelectedIndex = _volume.Items.Count - 1;
        }
        _threads.Value = p.Threads;
        _record.Value = p.RecoveryPercent;
        _rev.Value = p.RecoveryVolumes;
        _solid.IsChecked = p.Solid;
        _names.IsChecked = p.EncryptNames;
        _sfx.IsChecked = p.Sfx;
        _gpu.IsChecked = p.Gpu;
        _test.IsChecked = p.TestAfter;
        _delete.IsChecked = p.DeleteSources;
        _extra.Text = p.ExtraArgs;
        _loading = false;
        Update(true);
        _method.SelectedIndex = Math.Max(0, _method.Items.IndexOf(p.Method));
    }

    public Profile Value
    {
        get
        {
            var p = new Profile();
            Save(p);
            return p;
        }
    }

    /// <summary>The options that are disabled for selected format are not used.</summary>
    public void Save(Profile p)
    {
        static int Int(NumberBox n) => !n.IsEnabled || double.IsNaN(n.Value) ? 0 : (int)n.Value;
        static bool On(CheckBox c) => c.IsEnabled && c.IsChecked == true;
        p.Format = Format;
        p.Level = s_levels[Math.Max(0, _level.SelectedIndex)];
        p.Method = _method.IsEnabled && _method.SelectedIndex > 0 ? (string)_method.SelectedItem : "";
        p.Dictionary = s_dictionaries[Math.Max(0, _dictionary.SelectedIndex)];
        p.VolumeSize = VolumeText;
        p.Threads = Int(_threads);
        p.RecoveryPercent = Int(_record);
        p.RecoveryVolumes = Int(_rev);
        p.Solid = _solid.IsChecked == true;
        p.EncryptNames = _names.IsChecked == true;
        p.Sfx = On(_sfx);
        p.Gpu = On(_gpu);
        p.TestAfter = On(_test);
        p.DeleteSources = On(_delete);
        p.ExtraArgs = _extra.Text.Trim();
    }

    public string? Check()
    {
        var v = VolumeText.ToLowerInvariant();
        if (v.Length > 0 && !(v.TrimEnd('b', 'k', 'm', 'g') is { Length: > 0 } n && n.Length >= v.Length - 1 && n.All(char.IsAsciiDigit) && n.TrimStart('0').Length > 0))
            return "Incorrect volume size. Examples: 700m, 4g, 1000k";
        if (_format.SelectedIndex == 1 && _method.SelectedItem as string is "Deflate" or "Deflate64" && _dictionary.SelectedIndex > 0)
            return "Deflate has a fixed dictionary. Select \"Auto\".";
        return null;
    }
}
