using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SevenRar.Core;

public sealed class EngineResult
{
    public int ExitCode;
    public List<string> Lines = [];
    public List<string> Errors = [];

    // 1 : warnings, for example a locked file was skipped
    public bool Ok => ExitCode is 0 or 1;
    public bool Asked => Lines.Any(s => s.StartsWith("Enter password", StringComparison.Ordinal));
    public bool WrongPassword => Errors.Concat(Lines).Any(s => s.Contains("Wrong password", StringComparison.OrdinalIgnoreCase));
    public string? Value(string name) =>
        Lines.FirstOrDefault(s => s.StartsWith(name + " = ", StringComparison.Ordinal))?[(name.Length + 3)..];
    public string Message => Errors.Count > 0 ? string.Join('\n', Errors.Distinct().Take(20))
        : Lines.LastOrDefault(s => s.StartsWith("ERROR", StringComparison.Ordinal)) ?? $"7z.exe returned code {ExitCode}";
}

public sealed class EngineException(EngineResult result) : Exception(result.Message)
{
    public EngineResult Result => result;
}

/// <summary>Runs 7z.exe. The password goes through stdin, so other programs can't read it from the command line.</summary>
public static partial class Engine
{
    public static string ExePath { get; set; } = Path.Combine(AppContext.BaseDirectory, "7z.exe");

    const int MaxLines = 5000;

    public static async Task<EngineResult> RunAsync(IEnumerable<string> args, string? password = null,
        Action<int, string?>? progress = null, Action<Process?>? processChanged = null, CancellationToken token = default,
        Action<string>? lineReceived = null)
    {
        token.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo(ExePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args)
            info.ArgumentList.Add(a);

        using var p = Process.Start(info) ?? throw new IOException("Cannot start " + ExePath);
        Native.KillWithParent(p);
        processChanged?.Invoke(p);
        using var reg = token.Register(() => Kill(p));
        try
        {
            var r = new EngineResult();
            var stdout = ReadAsync(p.StandardOutput, s =>
            {
                if (lineReceived != null)
                    lineReceived(s);
                else if (r.Lines.Count < MaxLines)
                    r.Lines.Add(s);
            }, progress);
            var stderr = ReadAsync(p.StandardError, s => { if (r.Errors.Count < MaxLines) r.Errors.Add(s); }, null);
            try
            {
                if (password != null)
                    // it asks two times, if the archive with encrypted names is changed
                    await p.StandardInput.WriteAsync(password + "\n" + password + "\n");
                p.StandardInput.Close();
            }
            catch (IOException) { } // the process has already finished
            await Task.WhenAll(stdout, stderr);
            await p.WaitForExitAsync(CancellationToken.None);
            token.ThrowIfCancellationRequested();
            r.ExitCode = p.ExitCode;
            r.Errors.RemoveAll(string.IsNullOrWhiteSpace);
            return r;
        }
        finally
        {
            processChanged?.Invoke(null);
            try
            {
                if (!p.HasExited)
                    Kill(p);
            }
            catch (InvalidOperationException) { }
        }
    }

    public static async Task<EngineResult> CheckAsync(IEnumerable<string> args, string? password = null, CancellationToken token = default)
    {
        var r = await RunAsync(args, password, token: token);
        return r.Ok ? r : throw new EngineException(r);
    }

    static void Kill(Process p)
    {
        try { p.Kill(); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    [GeneratedRegex(@"^\s*(\d{1,3})%\s*(?:\d+\s*)?(?:[-+=UTAR.D]\s+)?(.*)$")]
    private static partial Regex PercentRegex();

    // Progress text is separated with \r or \b, and usual lines with \n
    static async Task ReadAsync(StreamReader reader, Action<string> addLine, Action<int, string?>? progress)
    {
        if (progress == null)
        {
            while (await reader.ReadLineAsync() is { } text)
                if (!string.IsNullOrWhiteSpace(text))
                    addLine(text);
            return;
        }
        var buf = new char[4096];
        var line = new StringBuilder();
        void Flush()
        {
            if (line.Length == 0)
                return;
            var s = line.ToString();
            line.Clear();
            var m = PercentRegex().Match(s);
            if (m.Success)
                progress(Math.Min(100, int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)), m.Groups[2].Value.Trim() is { Length: > 0 } f ? f : null);
            else if (!string.IsNullOrWhiteSpace(s))
                addLine(s);
        }
        int n;
        while ((n = await reader.ReadAsync(buf)) > 0)
            foreach (var c in buf.AsSpan(0, n))
                if (c is '\r' or '\n' or '\b')
                    Flush();
                else
                    line.Append(c);
        Flush();
    }
}
