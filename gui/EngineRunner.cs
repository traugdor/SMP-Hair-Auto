using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows.Controls;
using System.Windows.Threading;

namespace SmpHairAuto;

/// <summary>What the status bar shows: the sentence, the bar, and whether something looks wrong (the engine went quiet).</summary>
public readonly record struct StatusInfo(string Text, double Value, double Max, bool Indeterminate, bool Warn);

public enum CancelOutcome { NothingRunning, Requested, Stopped }

/// <summary>How a run of smp-hair-tool.exe ended, as far as the window could tell.</summary>
public sealed class EngineResult
{
    /// <summary>The engine could be started at all.</summary>
    public bool Started { get; set; }
    public int ExitCode { get; set; } = -1;
    /// <summary>The engine reported how it ended ("done", "scan-done", "reverted-done", ...): it ran to the end of its work. False with exit code 0 means the two are out of step.</summary>
    public bool Finished { get; set; }
    /// <summary>The user asked to stop (the engine finished the hair in progress) or the process was stopped.</summary>
    public bool Cancelled { get; set; }
    /// <summary>The process was ended from outside (Stop now, closing the window).</summary>
    public bool Killed { get; set; }
    /// <summary>The engine's own error message ("error" or "fatal" event), if it sent one.</summary>
    public string? Error { get; set; }
    public string? EngineVersion { get; set; }
    public TimeSpan Elapsed { get; set; }
    /// <summary>A plain sentence for the end of a run that did not go as planned; null when everything is as expected.</summary>
    public string? Problem { get; set; }
}

/// <summary>
/// Starts smp-hair-tool.exe and keeps the window in step with it, for the main window and the baked-hairs window alike:
/// <list type="bullet">
/// <item>the engine's output is read on threads of their own and queued; the window drains the queue on a timer in short slices, so a flood of
/// events can never starve the user interface; log lines are appended in batches;</item>
/// <item>a run ends only after the process has exited AND every line it wrote has been read and handled, in order (the old Exited event could
/// fire before the last results were handled);</item>
/// <item>the status bar is built here from every event the engine sends (phase, scan, hair, result, npc, inspected, revert, baked-*) plus its
/// heartbeat, with the elapsed time, and it turns to a warning when the engine has been silent for several seconds;</item>
/// <item>Cancel: a line "cancel" on the engine's stdin finishes the hair in progress and keeps what was converted; asking again, or for a command
/// that cannot stop politely, ends the process;</item>
/// <item>the engine is put in a job object, so it ends with this window even if the window crashes (no engine left writing files on its own).</item>
/// </list>
/// Only one run at a time over all windows: two engines in one output mod would write over each other.
/// </summary>
public sealed class EngineRunner
{
    private static bool _anyRunning;
    /// <summary>An engine is running for some window. Everything that starts an engine checks this first.</summary>
    public static bool AnyRunning => _anyRunning;
    public static event Action? AnyRunningChanged;

    private readonly Dispatcher _ui;
    private readonly string _engine;
    private readonly string _expectedVersion;
    private readonly Action<string> _log;
    private readonly Action<StatusInfo> _onStatus;
    private readonly ConcurrentQueue<Msg> _queue = new();
    private readonly DispatcherTimer _timer;

    private Process? _process;
    private readonly object _stdinLock = new();
    private Action<string, JsonElement>? _onEvent;
    private bool _graceful, _cancelSent, _cancelAck, _killed, _inTick, _pumpsDone, _running;
    private TaskCompletionSource? _drained;
    private readonly Stopwatch _clock = new();
    private long _lastRx;                       // Stopwatch timestamp of the last thing the engine wrote
    private bool _hello, _helloWarned, _terminal;
    private string? _engineVersion, _error, _lastText;

    // ---- what the status bar is built from (touched on the UI thread only)
    private enum Mode { Starting, Phase, Scan, Convert, Npc, Inspect, Revert }
    private Mode _mode;
    private string _phase = "", _current = "", _label = "Converting";
    private int _done, _started, _total;
    private List<(string Name, int Seconds)> _working = [];
    private long _silentWarnedAt;

    private readonly record struct Msg(string? Text, string? Kind, JsonElement Event);

    public EngineRunner(Dispatcher ui, string engine, string expectedVersion, Action<string> log, Action<StatusInfo> onStatus)
    {
        _ui = ui; _engine = engine; _expectedVersion = expectedVersion; _log = log; _onStatus = onStatus;
        _timer = new DispatcherTimer(DispatcherPriority.Background, ui) { Interval = TimeSpan.FromMilliseconds(60) };
        _timer.Tick += Tick;
    }

    /// <summary>This runner has a process that has not been fully handled yet.</summary>
    public bool IsRunning => _running;

    public static string? Str(JsonElement ev, string name) => ev.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    public static int Int(JsonElement ev, string name, int fallback = 0) => ev.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int i) ? i : fallback;

    /// <summary>"Mod|meshes\x\hair.nif" as "hair.nif (Mod)".</summary>
    public static string ShortHair(string key)
    {
        int bar = key.IndexOf('|');
        if (bar <= 0) return key;
        string file = key[(bar + 1)..];
        int slash = file.LastIndexOfAny(['\\', '/']);
        return (slash >= 0 ? file[(slash + 1)..] : file) + " (" + key[..bar] + ")";
    }

    // ------------------------------------------------------------------ running

    /// <summary>
    /// Runs the engine with these arguments and returns when it has exited and everything it wrote has been handled. <paramref name="onEvent"/> gets
    /// every "@@" event in order (kind, event) on the UI thread, after the status bar has taken it in. <paramref name="gracefulCancel"/>: the command
    /// understands "cancel" on stdin (it was started with --stdin-cancel).
    /// </summary>
    public async Task<EngineResult> RunAsync(IReadOnlyList<string> args, bool gracefulCancel, Action<string, JsonElement>? onEvent = null)
    {
        var result = new EngineResult();
        if (_anyRunning || _running) { result.Problem = "Another job is already running."; return result; }
        var psi = new ProcessStartInfo(_engine)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        _log("> smp-hair-tool " + string.Join(" ", args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a)));

        _onEvent = onEvent; _graceful = gracefulCancel;
        _cancelSent = _cancelAck = _killed = _pumpsDone = _hello = _helloWarned = _terminal = false;
        _engineVersion = _error = _lastText = null; _silentWarnedAt = 0;
        _mode = Mode.Starting; _phase = _current = ""; _label = "Converting"; _done = _started = _total = 0; _working = [];
        while (_queue.TryDequeue(out _)) { }

        var p = new Process { StartInfo = psi };
        try { p.Start(); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            _log($"Could not start the engine: {ex.Message}");
            result.Problem = $"Could not start smp-hair-tool.exe: {ex.Message}";
            p.Dispose();
            return result;
        }
        result.Started = true;
        _process = p;
        _running = true;
        SetAnyRunning(true);
        EngineJob.Add(p);
        _clock.Restart();
        _lastRx = Stopwatch.GetTimestamp();
        _drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _timer.Start();
        _onStatus(BuildStatus());

        var pumps = new[] { Task.Run(() => Pump(p.StandardOutput)), Task.Run(() => Pump(p.StandardError)) };
        try
        {
            await Task.Run(() => p.WaitForExit());
            // The pipes close when the process ends; a child that inherited them could keep them open, so do not wait for ever.
            await Task.WhenAny(Task.WhenAll(pumps), Task.Delay(TimeSpan.FromSeconds(5)));
            _pumpsDone = true;
            await _drained.Task;      // the timer has handled every queued line, in order
        }
        finally
        {
            _timer.Stop();
            result.Elapsed = _clock.Elapsed;
            try { result.ExitCode = p.ExitCode; } catch (InvalidOperationException) { }
            try { p.Dispose(); } catch (InvalidOperationException) { }
            _process = null;
            _running = false;
            SetAnyRunning(false);
        }
        result.Finished = _terminal;
        result.Cancelled = _cancelSent || _killed;
        result.Killed = _killed;
        result.Error = _error;
        result.EngineVersion = _engineVersion;
        if (!_killed)
        {
            if (!_hello) result.Problem = $"smp-hair-tool.exe ended (exit code {result.ExitCode}) without identifying itself" + (_lastText != null ? $" - its last message was: {_lastText}" : "") + ". Either it is an older version than this window (keep both files from the same release: extract the whole archive over the old folder, replacing every file) or it could not start the command; the log above has its messages.";
            else if (_engineVersion != _expectedVersion) result.Problem = $"smp-hair-tool.exe is version {_engineVersion}, this window is {_expectedVersion}. Keep both files from the same release.";
        }
        return result;
    }

    private static void SetAnyRunning(bool v)
    {
        _anyRunning = v;
        AnyRunningChanged?.Invoke();
    }

    /// <summary>
    /// First call: asks the engine to stop after the hair in progress (what is converted so far is kept, the plugin is written for it), when the
    /// command can do that; otherwise, and on the second call, ends the process.
    /// </summary>
    public CancelOutcome RequestCancel()
    {
        var p = _process;
        if (!_running || p == null) return CancelOutcome.NothingRunning;
        if (_graceful && !_cancelSent)
        {
            _cancelSent = true;
            try
            {
                lock (_stdinLock) { p.StandardInput.WriteLine("cancel"); p.StandardInput.Flush(); }
                return CancelOutcome.Requested;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { /* the engine is gone or deaf: end it */ }
        }
        Kill();
        return CancelOutcome.Stopped;
    }

    /// <summary>Ends the process and everything it started.</summary>
    public void Kill()
    {
        var p = _process;
        if (p == null) return;
        _killed = true;
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
    }

    /// <summary>The first cancel was sent and the engine is finishing the hair in progress: the next one ends it.</summary>
    public bool CancelPending => _running && _cancelSent && !_killed;

    // ------------------------------------------------------------------ reading (threads of their own)

    private void Pump(StreamReader reader)
    {
        try
        {
            for (string? line; (line = reader.ReadLine()) != null;)
            {
                Volatile.Write(ref _lastRx, Stopwatch.GetTimestamp());
                if (line.StartsWith("@@", StringComparison.Ordinal))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(line.AsMemory(2));
                        var root = doc.RootElement.Clone();
                        string kind = Str(root, "Event") ?? "";
                        _queue.Enqueue(new Msg(null, kind, root));
                        continue;
                    }
                    catch (JsonException) { /* not an event after all: shown as text */ }
                }
                // The scan's own "  250/1000 NIFs..." lines: the scan event carries it to the status bar.
                if (IsNifProgress(line)) continue;
                _queue.Enqueue(new Msg(line, null, default));
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
    }

    private static bool IsNifProgress(string l)
    {
        var s = l.AsSpan().TrimStart();
        int slash = s.IndexOf('/');
        return slash > 0 && s[..slash].ToString().All(char.IsDigit) && s.EndsWith(" NIFs...", StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ handling (UI thread)

    private void Tick(object? sender, EventArgs e)
    {
        if (_inTick) return;
        _inTick = true;
        try
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 20 && _queue.TryDequeue(out var m)) Handle(m);
            CheckSilence();
            _onStatus(BuildStatus());
            if (_pumpsDone && _queue.IsEmpty) _drained?.TrySetResult();
        }
        catch (Exception ex)
        {
            _log("Internal error while following the engine: " + ex.Message);
            if (_pumpsDone) _drained?.TrySetResult();
        }
        finally { _inTick = false; }
    }

    private void Handle(Msg m)
    {
        if (m.Kind == null) { if (!string.IsNullOrWhiteSpace(m.Text)) _lastText = m.Text.Trim(); _log(m.Text ?? ""); return; }
        try
        {
            if (!Take(m.Kind, m.Event)) return;
            _onEvent?.Invoke(m.Kind, m.Event);
        }
        catch (Exception ex)
        {
            _log($"Could not handle a '{m.Kind}' message from smp-hair-tool.exe: {ex.Message}");
        }
    }

    /// <summary>Takes an event into the status model. Returns false for events the window has no use for (the heartbeat).</summary>
    private bool Take(string kind, JsonElement ev)
    {
        switch (kind)
        {
            case "hello":
                _hello = true;
                _engineVersion = Str(ev, "Version");
                if (_engineVersion != _expectedVersion)
                    _log($"WARNING: smp-hair-tool.exe is version {_engineVersion ?? "?"}, this window is {_expectedVersion}. Keep both files from the same release, or their messages can get out of step.");
                return true;
            case "alive":
                _working.Clear();
                if (ev.TryGetProperty("Running", out var run) && run.ValueKind == JsonValueKind.Array)
                    foreach (var r in run.EnumerateArray()) _working.Add((Str(r, "Name") ?? "", Int(r, "Seconds")));
                if (Str(ev, "Phase") is { Length: > 0 } ph && _mode == Mode.Starting) { _phase = ph; _mode = Mode.Phase; }
                return false;
            case "phase":
                _phase = Str(ev, "Text") ?? "";
                // The conversion's own status line stays while its checkpoint saves and resumes.
                if (!(_mode == Mode.Convert && _phase.StartsWith("Converting ", StringComparison.Ordinal))) _mode = Mode.Phase;
                break;
            case "start":
                _total = Int(ev, "Total"); _done = _started = 0;
                break;
            case "scan":
                if (_mode != Mode.Scan) { _mode = Mode.Scan; _done = 0; }
                _total = Int(ev, "Total"); _done = Math.Max(_done, Int(ev, "Index"));
                break;
            case "hair":
                _mode = Mode.Convert; _label = "Converting";
                _total = Int(ev, "Total", _total); _started = Math.Max(_started, Int(ev, "Index")); _current = Str(ev, "Hair") ?? _current;
                break;
            case "result":
                _mode = Mode.Convert; _label = "Converting";
                _done = Math.Max(_done, Int(ev, "Index"));
                break;
            case "baked-start":
                _total = Int(ev, "Total"); _done = _started = 0;
                break;
            case "baked-hair":
                _mode = Mode.Convert; _label = "Converting baked hair";
                _total = Int(ev, "Total", _total); _started = Math.Max(_started, Int(ev, "Index")); _current = Str(ev, "Hair") ?? _current;
                break;
            case "baked-result":
                _mode = Mode.Convert; _label = "Converting baked hair";
                _done = Math.Max(_done, Int(ev, "Index"));
                break;
            case "npc-start":
                _mode = Mode.Npc; _done = 0; _total = Int(ev, "Total"); _current = "";
                break;
            case "npc":
                _mode = Mode.Npc; _total = Int(ev, "Total", _total); _done = Math.Max(_done, Int(ev, "Index")); _current = Str(ev, "Npc") ?? "";
                break;
            case "inspected":
                if (_mode != Mode.Inspect) { _mode = Mode.Inspect; _done = 0; }
                _total = Int(ev, "Total", _total); _done = Math.Max(_done, Int(ev, "Index")); _current = Str(ev, "Hair") ?? _current;
                break;
            case "revert":
                _mode = Mode.Revert; _total = Int(ev, "Total", _total); _done = Math.Max(_done, Int(ev, "Index")); _current = Str(ev, "Hair") ?? _current;
                break;
            case "cancel-received":
            case "cancelled":
                _cancelAck = true;
                break;
            case "error":
            case "fatal":
                _error = Str(ev, "Message");
                break;
            case "done": case "scan-done": case "reverted-done": case "rewritten": case "baked-done": case "baked-scan-done":
                _terminal = true;
                break;
        }
        return true;
    }

    private void CheckSilence()
    {
        if (!_running) return;
        double silent = Stopwatch.GetElapsedTime(Volatile.Read(ref _lastRx)).TotalSeconds;
        // A modern engine speaks at least once a second (heartbeat). Quiet for a long time means it is frozen, not busy.
        if (_hello && silent > 60 && Stopwatch.GetElapsedTime(_silentWarnedAt).TotalSeconds > 120)
        {
            _silentWarnedAt = Stopwatch.GetTimestamp();
            _log($"WARNING: smp-hair-tool.exe has said nothing for {silent:0} seconds (it normally reports every second). It may be frozen: press Cancel, and again to stop it.");
        }
        if (!_hello && !_helloWarned && _clock.Elapsed.TotalSeconds > 10)
        {
            _helloWarned = true;
            _log("Note: smp-hair-tool.exe has not identified itself. It may be an older version than this window (keep both from the same release); the status bar cannot tell a frozen engine from a busy one.");
        }
    }

    private StatusInfo BuildStatus()
    {
        var sb = new StringBuilder();
        double silent = Stopwatch.GetElapsedTime(Volatile.Read(ref _lastRx)).TotalSeconds;
        bool warn = false;
        if (_hello && silent > 8 && _running)
        {
            warn = true;
            sb.Append($"No sign of life from smp-hair-tool.exe for {silent:0} s - ");
        }
        if (_cancelSent) sb.Append(_cancelAck ? "Stopping (finishing the current hair, then saving) - " : "Asking the engine to stop - ");
        double value = 0, max = 1;
        bool indeterminate = false;
        string now = _working.Count > 0 ? Working(_working[0]) : "";
        switch (_mode)
        {
            case Mode.Starting:
                sb.Append("Starting smp-hair-tool.exe..."); indeterminate = true; break;
            case Mode.Phase:
                sb.Append(_phase.Length > 0 ? _phase : "Working..."); indeterminate = true; break;
            case Mode.Scan:
                sb.Append($"Reading hair NIFs: {_done} / {_total}"); value = _done; max = Math.Max(1, _total); break;
            case Mode.Convert:
            {
                int inProgress = Math.Max(0, _started - _done);
                sb.Append($"{_label} {_done} / {_total} done");
                if (_working.Count > 1 || inProgress > 1) sb.Append($", {Math.Max(inProgress, _working.Count)} in progress{(now.Length > 0 ? " (longest: " + now + ")" : "")}");
                else if (now.Length > 0) sb.Append(" - now: " + now);
                else if (inProgress == 1 && _current.Length > 0) sb.Append(" - now: " + ShortHair(_current));
                value = _done; max = Math.Max(1, _total);
                break;
            }
            case Mode.Npc:
                sb.Append($"NPC faces {_done} / {_total}");
                if (_current.Length > 0) sb.Append("  " + _current);
                if (now.Length > 0 && _working[0].Seconds >= 3) sb.Append($" ({_working[0].Seconds} s)");
                value = _done; max = Math.Max(1, _total);
                break;
            case Mode.Inspect:
                sb.Append($"Inspecting {_done} / {_total}");
                if (_current.Length > 0) sb.Append("  " + _current);
                value = _done; max = Math.Max(1, _total);
                break;
            case Mode.Revert:
                sb.Append($"Reverting {_done} / {_total}");
                if (_current.Length > 0) sb.Append("  " + ShortHair(_current));
                value = _done; max = Math.Max(1, _total);
                break;
        }
        var t = _clock.Elapsed;
        sb.Append("   [" + (t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}") + "]");
        return new StatusInfo(sb.ToString(), value, max, indeterminate, warn);
    }

    private static string Working((string Name, int Seconds) w) => (w.Name.Contains('|') ? ShortHair(w.Name) : w.Name) + (w.Seconds >= 3 ? $" {w.Seconds} s" : "");

    // ------------------------------------------------------------------ the engine goes down with the window

    private static class EngineJob
    {
        private static IntPtr _job;
        private static bool _tried;

        public static void Add(Process p)
        {
            try
            {
                if (!_tried)
                {
                    _tried = true;
                    _job = CreateJobObject(IntPtr.Zero, null);
                    if (_job != IntPtr.Zero)
                    {
                        var info = new ExtendedLimit { Basic = new BasicLimit { LimitFlags = 0x2000 /* JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE */ } };
                        int len = Marshal.SizeOf<ExtendedLimit>();
                        IntPtr buf = Marshal.AllocHGlobal(len);
                        try
                        {
                            Marshal.StructureToPtr(info, buf, false);
                            if (!SetInformationJobObject(_job, 9 /* JobObjectExtendedLimitInformation */, buf, (uint)len)) { CloseHandle(_job); _job = IntPtr.Zero; }
                        }
                        finally { Marshal.FreeHGlobal(buf); }
                    }
                }
                if (_job != IntPtr.Zero) AssignProcessToJobObject(_job, p.Handle);
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or DllNotFoundException or EntryPointNotFoundException or MarshalDirectiveException) { }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BasicLimit
        {
            public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass, SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters { public ulong Read, Write, Other, ReadBytes, WriteBytes, OtherBytes; }

        [StructLayout(LayoutKind.Sequential)]
        private struct ExtendedLimit
        {
            public BasicLimit Basic;
            public IoCounters Io;
            public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);
    }
}

/// <summary>
/// The log box of a window: lines are collected and appended in one go (at most a few times a second), so thousands of lines cost one layout pass,
/// and the box is trimmed from the top when it gets very long (a TextBox slows down with megabytes of text).
/// </summary>
public sealed class LogBox
{
    private const int MaxChars = 800_000, KeepChars = 400_000;
    private readonly TextBox _box;
    private readonly StringBuilder _pending = new();
    private bool _scheduled;
    private int _length;

    public LogBox(TextBox box) => _box = box;

    public void Append(string line)
    {
        _pending.Append(line).Append(Environment.NewLine);
        if (_scheduled) return;
        _scheduled = true;
        _box.Dispatcher.BeginInvoke(Flush, DispatcherPriority.Background);
    }

    private void Flush()
    {
        _scheduled = false;
        if (_pending.Length == 0) return;
        string text = _pending.ToString();
        _pending.Clear();
        _box.AppendText(text);
        _length += text.Length;
        if (_length > MaxChars)
        {
            string all = _box.Text;
            int cut = all.IndexOf('\n', Math.Max(0, all.Length - KeepChars));
            _box.Text = "[earlier lines removed]" + Environment.NewLine + all[(cut + 1)..];
            _length = _box.Text.Length;
        }
        _box.ScrollToEnd();
    }
}
