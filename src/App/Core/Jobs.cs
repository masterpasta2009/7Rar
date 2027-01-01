using System.ComponentModel;
using System.Diagnostics;

namespace SevenRar.Core;

public enum JobState { Waiting, Running, Paused, Done, Failed, Canceled }

public sealed class JobFailedException(string message) : Exception(message);

/// <summary>One item of the task queue.</summary>
public sealed class Job(string title, Func<Job, Task> work) : INotifyPropertyChanged
{
    /// <summary>The user interface sets it, because its controls work only in one thread.</summary>
    public static Action<Action> Dispatch { get; set; } = a => a();

    readonly CancellationTokenSource _cancel = new();
    readonly Stopwatch _time = new();
    readonly Lock _lock = new();
    readonly List<string> _log = [];
    readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    TaskCompletionSource? _resume;
    Process? _process;
    string? _logText;
    long _lastReport;
    int _stage, _numStages = 1, _percent;

    static readonly PropertyChangedEventArgs s_changed = new(null);

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Title { get; } = title;
    public override string ToString() => Title; // for screen readers
    public JobState State { get; private set; }
    public string Detail { get; private set; } = "";
    public double Percent => (_stage * 100.0 + _percent) / _numStages;
    public CancellationToken Token => _cancel.Token;
    /// <summary>Completed after success, error or cancel.</summary>
    public Task Finished => _finished.Task;
    /// <summary>The main result, for example the path of created archive.</summary>
    public string? Output { get; set; }

    public string Log { get { lock (_lock) return _logText ??= string.Join(Environment.NewLine, _log); } }
    public bool HasLog { get { lock (_lock) return _log.Count > 0; } }
    public bool IsActive => State is JobState.Waiting or JobState.Running or JobState.Paused;
    public bool CanPause => State is JobState.Running or JobState.Paused;
    public string PauseText => State == JobState.Paused ? "Resume" : "Pause";
    public string StateText => State switch
    {
        JobState.Waiting => "Waiting",
        JobState.Running => $"{Percent:0}%{Remaining()}",
        JobState.Paused => "Paused",
        JobState.Done => HasLog ? "Done, with messages" : "Done",
        JobState.Canceled => "Canceled",
        _ => "Failed",
    };

    string Remaining()
    {
        if (Percent < 3 || _time.Elapsed.TotalSeconds < 2)
            return "";
        var t = _time.Elapsed * ((100 - Percent) / Percent);
        return t.TotalSeconds < 1 ? "" : t.TotalHours >= 1 ? $", {t:h\\:mm\\:ss} left" : $", {t:m\\:ss} left";
    }

    void Changed() => Dispatch(() => PropertyChanged?.Invoke(this, s_changed));

    public void SetStage(int stage, int count, string detail)
    {
        (_stage, _numStages, _percent) = (stage, count, 0);
        Detail = detail;
        Changed();
    }

    public void Report(int percent, string? file = null)
    {
        if (percent == _percent && (file == null || file == Detail))
            return;
        _percent = percent;
        if (file != null)
            Detail = file;
        // the engine can report thousands of files per second, and every report redraws all its bindings
        var now = Environment.TickCount64;
        if (now - _lastReport < 50)
            return;
        _lastReport = now;
        Changed();
    }

    public void AddLog(string text)
    {
        lock (_lock)
        {
            _logText = null;
            const int maxLines = 2000;
            if (_log.Count >= maxLines)
                _log.RemoveRange(0, _log.Count - maxLines + 1);
            _log.Add(text);
        }
        Changed();
    }

    /// <summary>Runs 7z.exe for this task. Warnings go to the log, errors are thrown.</summary>
    public async Task<EngineResult> RunAsync(IEnumerable<string> args, string? password = null, bool allowErrors = false)
    {
        await WaitResumeAsync();
        var r = await Engine.RunAsync(args, password, Report, SetProcess, Token);
        if (!r.Ok && !allowErrors)
            throw new EngineException(r);
        if (r.ExitCode != 0)
            foreach (var e in r.Errors)
                AddLog(e);
        return r;
    }

    void SetProcess(Process? p)
    {
        lock (_lock)
        {
            _process = p;
            if (p != null && State == JobState.Paused)
                Native.Suspend(p, true);
        }
    }

    Task WaitResumeAsync() { lock (_lock) return _resume?.Task.WaitAsync(Token) ?? Task.CompletedTask; }

    public void TogglePause()
    {
        lock (_lock)
        {
            if (!CanPause)
                return;
            var pause = State == JobState.Running;
            State = pause ? JobState.Paused : JobState.Running;
            if (pause)
            {
                _time.Stop();
                _resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            else
            {
                _time.Start();
                _resume?.SetResult();
                _resume = null;
            }
            if (_process != null)
                Native.Suspend(_process, pause);
        }
        Changed();
    }

    public void Cancel()
    {
        var waiting = false;
        lock (_lock)
            if (State == JobState.Waiting)
            {
                waiting = true;
                State = JobState.Canceled;
            }
        _cancel.Cancel();
        if (waiting)
        {
            _finished.TrySetResult();
            Changed();
        }
    }

    public async Task ExecuteAsync()
    {
        lock (_lock)
        {
            if (State != JobState.Waiting)
                return;
            State = JobState.Running;
        }
        _time.Start();
        Changed();
        JobState res;
        try
        {
            await Task.Run(() => work(this));
            res = JobState.Done;
        }
        catch (OperationCanceledException) { res = JobState.Canceled; }
        catch (Exception e) when (e is EngineException or JobFailedException or IOException or UnauthorizedAccessException or Win32Exception)
        {
            AddLog(e.Message);
            res = JobState.Failed;
        }
        catch (Exception e)
        {
            AddLog(e.ToString()); // it's a bug: details are useful
            res = JobState.Failed;
        }
        _time.Stop();
        lock (_lock)
            State = res;
        Detail = "";
        _finished.TrySetResult();
        Changed();
    }
}

/// <summary>Runs the tasks in the order of adding.</summary>
public sealed class JobQueue
{
    readonly Lock _lock = new();
    readonly LinkedList<Job> _waiting = [];
    int _running;

    public int Parallel { get; set; } = 1;
    public event Action<Job>? Added;

    public Job Add(Job job)
    {
        lock (_lock)
            _waiting.AddLast(job);
        Added?.Invoke(job);
        StartNext();
        return job;
    }

    public Job Add(string title, Func<Job, Task> work) => Add(new Job(title, work));

    /// <summary>Moves the task to the start of queue.</summary>
    public void Prioritize(Job job)
    {
        lock (_lock)
            if (_waiting.Remove(job))
                _waiting.AddFirst(job);
    }

    public void StartNext()
    {
        lock (_lock)
            while (_running < Math.Max(1, Parallel) && _waiting.First is { } node)
            {
                _waiting.RemoveFirst();
                if (node.Value.State != JobState.Waiting)
                    continue;
                _running++;
                _ = RunAsync(node.Value);
            }
    }

    async Task RunAsync(Job job)
    {
        try { await job.ExecuteAsync(); }
        finally
        {
            lock (_lock)
                _running--;
            StartNext();
        }
    }
}
