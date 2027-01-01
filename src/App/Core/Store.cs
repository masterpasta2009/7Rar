using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace SevenRar.Core;

public enum AppTheme { System, Light, Dark }
public enum OverwriteMode { Ask, Replace, Skip, KeepBoth }
public enum ZoneMode { Never, Always, OfficeFiles }
public enum Schedule { Manual, Hourly, Daily, Weekly }

public sealed class Settings
{
    public AppTheme Theme { get; set; }
    public int ParallelTasks { get; set; } = 1;
    public bool OpenFolderAfterExtract { get; set; }
    public OverwriteMode Overwrite { get; set; }
    public string DefaultProfile { get; set; } = "";
    // Security
    public bool DeleteTempFiles { get; set; } = true;
    public bool WipeTempFiles { get; set; }
    public bool BlockFileTypes { get; set; }
    public string BlockedFileTypes { get; set; } = DefaultBlockedTypes;
    public bool UseSavedPasswords { get; set; } = true;
    public bool RememberRecent { get; set; } = true;

    public const string DefaultBlockedTypes =
        "*.exe *.com *.scr *.pif *.bat *.cmd *.ps1 *.vbs *.vbe *.js *.jse *.wsf *.wsh *.hta *.lnk *.msi *.cpl *.reg";

    /// <summary>"exe" and ".exe" mean "*.exe"</summary>
    public static IEnumerable<string> ParseMasks(string s) =>
        s.Split([' ', ';', ','], StringSplitOptions.RemoveEmptyEntries).Select(m =>
            m.Contains('*') || m.Contains('?') ? m : m.StartsWith('.') ? "*" + m : m.Contains('.') ? m : "*." + m);

    [JsonIgnore] public IEnumerable<string> ActiveBlockMasks => BlockFileTypes ? ParseMasks(BlockedFileTypes) : [];
}

public sealed class Profile
{
    public string Name { get; set; } = "";
    public string Format { get; set; } = "7z"; // 7z zip tar tar.gz tar.xz tar.bz2
    public int Level { get; set; } = 5;
    public string Method { get; set; } = "";
    public string Dictionary { get; set; } = "";
    public bool Solid { get; set; } = true;
    public int Threads { get; set; }
    public string VolumeSize { get; set; } = "";
    public bool EncryptNames { get; set; } = true;
    public bool Sfx { get; set; }
    public bool Gpu { get; set; }
    public int RecoveryPercent { get; set; }
    public int RecoveryVolumes { get; set; }
    public bool TestAfter { get; set; }
    public bool DeleteSources { get; set; }
    public string ExtraArgs { get; set; } = "";

    public Profile Clone() => (Profile)MemberwiseClone();
    [JsonIgnore] public string Extension => Sfx && Format == "7z" ? "exe" : Format;
    public override string ToString() => Name;

    public static List<Profile> Defaults =>
    [
        new() { Name = "Normal (7z)" },
        new() { Name = "Fast (ZIP)", Format = "zip", Level = 1 },
        new() { Name = "Compatible (ZIP)", Format = "zip" },
        new() { Name = "Smallest (7z)", Level = 9 },
        new() { Name = "Long-term storage (7z, 10% recovery)", RecoveryPercent = 10, TestAfter = true },
    ];
}

public sealed class SavedPassword
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Label { get; set; } = "";
    public string Mask { get; set; } = "*";
    public string Password { get; set; } = "";
    public override string ToString() => Label;
}

public sealed class BackupPlan
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public List<string> Sources { get; set; } = [];
    public string Destination { get; set; } = "";
    public string Profile { get; set; } = "";
    public Guid? PasswordId { get; set; }
    public Schedule Schedule { get; set; } = Schedule.Daily;
    public TimeSpan Time { get; set; } = new(12, 0, 0);
    public DayOfWeek Day { get; set; } = DayOfWeek.Sunday;
    public int Keep { get; set; } = 10;
    public DateTime? LastRun { get; set; }
    public string LastResult { get; set; } = "";
}

[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(Settings))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(List<Profile>))]
[JsonSerializable(typeof(List<SavedPassword>))]
[JsonSerializable(typeof(List<BackupPlan>))]
sealed partial class StoreJsonContext : JsonSerializerContext { }

/// <summary>Files in %APPDATA%\7Rar. The files are read again for each request, because several 7Rar processes can work at the same time.</summary>
public static class Store
{
    public static string Folder { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "7Rar");

    static readonly JsonSerializerOptions s_json = StoreJsonContext.Default.Options;
    static readonly Lock s_io = new();

    static T Load<T>(string name, Func<T> defaults, bool secret = false)
    {
        var path = Path.Combine(Folder, name);
        lock (s_io)
        {
            if (!File.Exists(path))
                return defaults();
            try
            {
                var data = File.ReadAllBytes(path);
                return JsonSerializer.Deserialize<T>(secret ? Native.Protect(data, false) : data, s_json) ?? defaults();
            }
            catch (Exception e) when (e is JsonException or System.ComponentModel.Win32Exception)
            {
                // The user can repair or decrypt the copy, for example after the password of Windows was reset
                File.Move(path, path + ".damaged", true);
                return defaults();
            }
        }
    }

    static void Save<T>(string name, T value, bool secret = false)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(value, s_json);
        var path = Path.Combine(Folder, name);
        var temp = $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        lock (s_io)
        {
            Directory.CreateDirectory(Folder);
            try
            {
                File.WriteAllBytes(temp, secret ? Native.Protect(data, true) : data);
                File.Move(temp, path, true);
            }
            catch
            {
                try { File.Delete(temp); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                throw;
            }
        }
    }

    public static Settings LoadSettings() => Load("settings.json", () => new Settings());
    public static void Save(Settings s) { Save("settings.json", s); TempFolders.Wipe = s.WipeTempFiles; }

    public static List<string> LoadRecent() => Load("recent.json", () => new List<string>());
    public static void AddRecent(string path)
    {
        if (LoadSettings().RememberRecent)
            Save("recent.json", LoadRecent().Where(p => !p.Equals(path, StringComparison.OrdinalIgnoreCase)).Prepend(path).Take(10).ToList());
    }
    public static void ClearRecent()
    {
        lock (s_io)
            File.Delete(Path.Combine(Folder, "recent.json"));
    }

    public static List<Profile> LoadProfiles() => Load("profiles.json", () => Profile.Defaults);
    public static void Save(List<Profile> p) => Save("profiles.json", p);
    public static Profile DefaultProfile()
    {
        var all = LoadProfiles();
        var name = LoadSettings().DefaultProfile;
        return all.FirstOrDefault(p => p.Name == name) ?? all.FirstOrDefault() ?? new Profile();
    }

    public static List<SavedPassword> LoadPasswords() => Load("passwords.dat", () => new List<SavedPassword>(), true);
    public static void Save(List<SavedPassword> p) => Save("passwords.dat", p, true);
    public static IEnumerable<string> PasswordsFor(string archive) =>
        LoadSettings().UseSavedPasswords
            ? LoadPasswords().Where(p => Archive.MatchesMask(p.Mask, archive)).Select(p => p.Password)
            : [];

    public static List<BackupPlan> LoadBackups() => Load("backups.json", () => new List<BackupPlan>());
    public static void Save(List<BackupPlan> p) => Save("backups.json", p);
}

/// <summary>The settings that are shared with 7RarShell.dll. See ZipRegistry.cpp</summary>
public static class ShellSettings
{
    const string KeyPath = @"HKEY_CURRENT_USER\Software\7Rar\Options";

    static int Get(string name, int def) => Registry.GetValue(KeyPath, name, def) is int v ? v : def;

    public static bool MenuEnabled { get => Get("ExplorerMenu", 1) != 0; set => Registry.SetValue(KeyPath, "ExplorerMenu", value ? 1 : 0); }
    public static bool Cascaded { get => Get("CascadedMenu", 1) != 0; set => Registry.SetValue(KeyPath, "CascadedMenu", value ? 1 : 0); }
    public static bool Icons { get => Get("MenuIcons", 0) != 0; set => Registry.SetValue(KeyPath, "MenuIcons", value ? 1 : 0); }
    public static ZoneMode Zone
    {
        get => (ZoneMode)Math.Clamp(Get("WriteZoneIdExtract", 1), 0, 2);
        set => Registry.SetValue(KeyPath, "WriteZoneIdExtract", (int)value);
    }
}
