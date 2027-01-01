using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Pickers;

namespace SevenRar.UI;

/// <summary>Short functions that create controls.</summary>
public static partial class Ui
{
    public static Style Style(string key) => (Style)Application.Current.Resources[key];

    public static TextBlock Text(string s, string style = "BodyTextBlockStyle") => new() { Text = s, Style = Style(style), TextWrapping = TextWrapping.Wrap };
    public static TextBlock Hint(string s) => new() { Text = s, Style = Style("SecondaryTextStyle") };

    public static StackPanel Column(double spacing, params UIElement[] items)
    {
        var p = new StackPanel { Spacing = spacing };
        foreach (var i in items)
            p.Children.Add(i);
        return p;
    }

    public static StackPanel Row(double spacing, params UIElement[] items)
    {
        var p = Column(spacing, items);
        p.Orientation = Orientation.Horizontal;
        return p;
    }

    /// <summary>Width of columns: "*", "Auto" or number of stars.</summary>
    public static Grid Columns(string widths, params FrameworkElement[] items)
    {
        var g = new Grid { ColumnSpacing = 8 };
        var i = 0;
        foreach (var w in widths.Split(','))
        {
            g.ColumnDefinitions.Add(new() { Width = w == "Auto" ? GridLength.Auto : new GridLength(w == "*" ? 1 : double.Parse(w), GridUnitType.Star) });
            Grid.SetColumn(items[i], i);
            g.Children.Add(items[i++]);
        }
        return g;
    }

    /// <summary>One line of settings page: text at left, control at right.</summary>
    public static Border Card(string title, string hint, FrameworkElement control)
    {
        var text = Column(2, Text(title));
        if (hint.Length > 0)
            text.Children.Add(Hint(hint));
        text.VerticalAlignment = control.VerticalAlignment = VerticalAlignment.Center;
        if (string.IsNullOrEmpty(AutomationProperties.GetName(control)))
            AutomationProperties.SetName(control, title);
        var g = Columns("*,Auto", text, control);
        g.ColumnSpacing = 24;
        return new Border { Style = Style("CardStyle"), Child = g };
    }

    public static ToggleSwitch Toggle(bool value, Action<bool> changed)
    {
        var t = new ToggleSwitch { IsOn = value, OnContent = "", OffContent = "", MinWidth = 0 };
        t.Toggled += (_, _) => changed(t.IsOn);
        return t;
    }

    public static ComboBox Combo(IEnumerable<object> items, int index, Action<int>? changed = null, string? header = null)
    {
        var c = new ComboBox { Header = header, HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var i in items)
            c.Items.Add(i);
        c.SelectedIndex = index;
        if (changed != null)
            c.SelectionChanged += (_, _) => { if (c.SelectedIndex >= 0) changed(c.SelectedIndex); };
        return c;
    }

    public static Button Button(string text, string? glyph, Action click, bool accent = false)
    {
        var b = new Button { Content = glyph == null ? text : Row(8, new FontIcon { Glyph = glyph, FontSize = 14 }, new TextBlock { Text = text }) };
        AutomationProperties.SetName(b, text);
        if (accent)
            b.Style = Style("AccentButtonStyle");
        b.Click += (_, _) => click();
        return b;
    }

    public static Button IconButton(string glyph, string name, Action click)
    {
        var b = new Button { Content = new FontIcon { Glyph = glyph, FontSize = 14 }, Style = Style("HeaderButtonStyle") };
        AutomationProperties.SetName(b, name);
        ToolTipService.SetToolTip(b, name);
        b.Click += (_, _) => click();
        return b;
    }

    /// <summary>Page with title and toolbar for the tools.</summary>
    public static Border Page(string title, string hint, UIElement content, params UIElement[] buttons)
    {
        var body = Column(12, Text(title, "TitleTextBlockStyle"));
        if (hint.Length > 0)
            body.Children.Add(Hint(hint));
        if (buttons.Length > 0)
            body.Children.Add(Row(8, buttons));
        body.Children.Add(content);
        body.Margin = new Thickness(36, 24, 36, 24);
        body.MaxWidth = 1000;
        // ScrollViewer doesn't center its content again after the navigation pane is closed, and Grid does
        var center = new Grid();
        center.Children.Add(body);
        return new Border { Style = Style("PageStyle"), Child = new ScrollViewer { Content = center } };
    }

    // ---- pickers

    static T Init<T>(T picker, XamlRoot root) where T : notnull
    {
        WinRT.Interop.InitializeWithWindow.Initialize(picker, Hwnd(root));
        return picker;
    }

    public static IntPtr Hwnd(XamlRoot root) => Microsoft.UI.Win32Interop.GetWindowFromWindowId(root.ContentIslandEnvironment.AppWindowId);

    public static async Task<string?> PickFolderAsync(XamlRoot root)
    {
        var p = Init(new FolderPicker(), root);
        p.FileTypeFilter.Add("*");
        return (await p.PickSingleFolderAsync())?.Path;
    }

    public static async Task<List<string>> PickFilesAsync(XamlRoot root)
    {
        var p = Init(new FileOpenPicker(), root);
        p.FileTypeFilter.Add("*");
        return [.. (await p.PickMultipleFilesAsync()).Select(f => f.Path)];
    }

    public static Grid PathBox(TextBox box, Func<Task<string?>> pick)
    {
        var b = new Button { Content = "Browse...", VerticalAlignment = VerticalAlignment.Bottom };
        b.Click += async (_, _) => { if (await pick() is { } s) box.Text = s; };
        return Columns("*,Auto", box, b);
    }

    // ---- text

    public static string SizeText(long? size) => size is not { } n ? "" : n switch
    {
        < 1024 => n + " B",
        < 1L << 20 => $"{n / 1024.0:0.#} KB",
        < 1L << 30 => $"{n / 1048576.0:0.#} MB",
        _ => $"{n / 1073741824.0:0.##} GB",
    };

    [LibraryImport("shlwapi.dll", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int StrCmpLogicalW(string a, string b);

    /// <summary>Natural order like StrCmpLogicalW, without the call overhead for very large folders.</summary>
    public static int StrCmpLogical(string a, string b)
    {
        int i = 0, j = 0, la = a.Length, lb = b.Length;
        while (i < la && j < lb)
        {
            var ca = a[i];
            var cb = b[j];
            var da = ca is >= '0' and <= '9';
            var db = cb is >= '0' and <= '9';
            if (da && db)
            {
                int sa = i, sb = j;
                while (i < la && a[i] is >= '0' and <= '9') i++;
                while (j < lb && b[j] is >= '0' and <= '9') j++;
                int za = sa, zb = sb;
                while (za < i - 1 && a[za] == '0') za++;
                while (zb < j - 1 && b[zb] == '0') zb++;
                int na = i - za, nb = j - zb;
                if (na != nb)
                    return na < nb ? -1 : 1;
                var r = a.AsSpan(za, na).SequenceCompareTo(b.AsSpan(zb, nb));
                if (r != 0)
                    return r < 0 ? -1 : 1;
                int digitsA = i - sa, digitsB = j - sb;
                if (digitsA != digitsB)
                    return digitsA > digitsB ? -1 : 1;
                continue;
            }
            var ua = char.ToUpperInvariant(ca);
            var ub = char.ToUpperInvariant(cb);
            if (ua != ub)
                return ua < ub ? -1 : 1;
            i++;
            j++;
        }
        return i < la ? 1 : j < lb ? -1 : 0;
    }

    // ---- icons of file types

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct FileInfoW
    {
        public IntPtr Icon;
        public int Index;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName;
    }

    [StructLayout(LayoutKind.Sequential)] struct IconInfo { public int IsIcon, X, Y; public IntPtr Mask, Color; }
    [StructLayout(LayoutKind.Sequential)]
    struct BitmapHeader { public int Size, Width, Height; public short Planes, BitCount; public int Compression, ImageSize, X, Y, Used, Important; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SHGetFileInfoW(string path, uint attributes, ref FileInfoW info, int size, uint flags);
    [DllImport("user32.dll")] static extern bool GetIconInfo(IntPtr icon, out IconInfo info);
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr icon);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] static extern int GetDIBits(IntPtr dc, IntPtr bitmap, int start, int lines, byte[] bits, ref BitmapHeader info, uint usage);

    static readonly Dictionary<string, (ImageSource? Icon, string Type)> s_types = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>key: extension, "folder" or the root of drive.</summary>
    public static (ImageSource? Icon, string Type) FileType(string name, bool isDir)
    {
        var isDrive = isDir && name.EndsWith(":\\", StringComparison.Ordinal);
        var key = isDrive ? name : isDir ? "folder" : Path.GetExtension(name);
        if (s_types.TryGetValue(key, out var res))
            return res;
        if (s_types.Count >= 256)
            s_types.Clear();
        const uint icon = 0x100, typeName = 0x400, useAttributes = 0x10;
        var info = new FileInfoW();
        SHGetFileInfoW(isDrive ? name : isDir ? "folder" : "x" + key, isDir ? 0x10u : 0x80u, ref info, Marshal.SizeOf<FileInfoW>(), icon | typeName | (isDrive ? 0 : useAttributes));
        res = (ToImage(info.Icon), info.TypeName ?? "");
        if (info.Icon != 0)
            DestroyIcon(info.Icon);
        return s_types[key] = res;
    }

    static WriteableBitmap? ToImage(IntPtr icon)
    {
        if (icon == 0 || !GetIconInfo(icon, out var ii))
            return null;
        var dc = GetDC(0);
        try
        {
            const int size = 32;
            var h = new BitmapHeader { Size = Marshal.SizeOf<BitmapHeader>(), Width = size, Height = -size, Planes = 1, BitCount = 32 };
            var bits = new byte[size * size * 4];
            if (GetDIBits(dc, ii.Color, 0, size, bits, ref h, 0) == 0)
                return null;
            for (var i = 0; i < bits.Length; i += 4) // premultiplied alpha
                for (var k = 0; k < 3; k++)
                    bits[i + k] = (byte)(bits[i + k] * bits[i + 3] / 255);
            var bmp = new WriteableBitmap(size, size);
            using (var s = bmp.PixelBuffer.AsStream())
                s.Write(bits);
            return bmp;
        }
        finally
        {
            ReleaseDC(0, dc);
            DeleteObject(ii.Color);
            DeleteObject(ii.Mask);
        }
    }
}
