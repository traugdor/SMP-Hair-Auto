using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text.Json;

namespace SmpHairTool;

/// <summary>
/// Everything the window (<c>--progress</c>) uses to follow a run, in one place:
/// <list type="bullet">
/// <item>every event goes out through <see cref="Event"/> (one "@@{json}" line, written in one call, so lines never interleave);</item>
/// <item>the current phase and the work in progress (hairs, NPCs) are tracked, and a heartbeat thread of its own reports them every
/// second ("alive" events), so a long step is never silent and a frozen engine is told from a busy one;</item>
/// <item>cancel: a line "cancel" on stdin (or the window going away: end of stdin) sets <see cref="Cancelled"/>, which the loops check;</item>
/// <item>the per-hair watchdog (<see cref="RunHair"/>): a hair that runs longer than <see cref="HairTimeout"/> is reported as an error and
/// skipped, so one stuck hair can never hang a whole run.</item>
/// </list>
/// Without <c>--progress</c> nothing is written and nothing starts, so the command-line tool behaves as before.
/// </summary>
internal static class Status
{
    private static bool _enabled;
    private static JsonSerializerOptions _json = new();
    private static volatile string _phase = "";
    private static int _cancel;
    private static long _nextId;
    private static readonly ConcurrentDictionary<long, (string Name, long Start)> Work = new();
    private static Thread? _beat;
    private static int _beatStarted;
    private static bool _unhandledHooked;

    /// <summary>A hair that runs longer than this is given up on (reported as an error, the run goes on). Zero: no limit. See <c>--hair-timeout</c>.</summary>
    public static TimeSpan HairTimeout = TimeSpan.FromMinutes(10);

    public static bool Enabled => _enabled;

    /// <summary>A cancel arrived on stdin (or stdin ended because the window is gone): loops stop before starting the next piece of work.</summary>
    public static bool Cancelled => Volatile.Read(ref _cancel) != 0;

    public static void RequestCancel() => Volatile.Write(ref _cancel, 1);

    /// <summary>Called once per run, before anything else. Events, heartbeat and cancel are only active when <paramref name="progress"/> is set.</summary>
    public static void Start(bool progress, bool stdinCancel, JsonSerializerOptions json, string command, IEnumerable<string> args)
    {
        _json = json;
        _enabled = progress;
        _phase = "";
        Volatile.Write(ref _cancel, 0);
        Work.Clear();
        if (!_unhandledHooked)
        {
            _unhandledHooked = true;
            // A crash on a thread nobody awaits (a hair that was given up on, a worker) is still told to the window and logged.
            var argv = args.ToList();
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                if (e.ExceptionObject is not Exception ex) return;
                string log = Cli.CrashLog(ex, argv);
                Event(new { Event = "fatal", Message = $"{ex.GetType().Name}: {ex.Message}", Log = log });
                try { Console.Error.WriteLine($"ERROR: {ex.GetType().Name}: {ex.Message}\nDetails were written to {log}."); } catch (IOException) { }
            };
        }
        if (!progress) return;
        Event(new { Event = "hello", Version = Cli.ToolVersion, Pid = Environment.ProcessId, Command = command, HairTimeoutSeconds = (int)HairTimeout.TotalSeconds, Features = new[] { "alive", "scan", "hair-timeout", "cancel" } });
        if (Interlocked.Exchange(ref _beatStarted, 1) == 0)
        {
            // A thread of its own (not the thread pool, which a parallel run can starve): the heartbeat must keep going whatever the workers do.
            _beat = new Thread(BeatLoop) { IsBackground = true, Name = "heartbeat" };
            _beat.Start();
        }
        if (stdinCancel) WatchStdin();
    }

    /// <summary>Writes one event line. If the window is gone (the pipe is closed) the run is cancelled instead of crashing.</summary>
    public static void Event(object e)
    {
        if (!_enabled) return;
        try
        {
            string line = "@@" + JsonSerializer.Serialize(e, _json);
            if (line.Contains("\"Event\":\"phase\"", StringComparison.Ordinal) && e.GetType().GetProperty("Text")?.GetValue(e) is string text) _phase = text;
            Console.Out.WriteLine(line);
        }
        catch (IOException) { RequestCancel(); }
    }

    /// <summary>What the tool is doing now, as a sentence the window shows in its status bar. Use it before every step that can take a while.</summary>
    public static void Phase(string text)
    {
        _phase = text;
        Event(new { Event = "phase", Text = text });
    }

    /// <summary>Progress of the scan (NIFs read so far); the window shows it as a bar.</summary>
    public static void Scan(int index, int total) => Event(new { Event = "scan", Index = index, Total = total });

    /// <summary>Marks a piece of work (a hair, an NPC) as in progress until the returned scope is disposed: the heartbeat reports how long it has been running.</summary>
    public static IDisposable Working(string name) => new Scope(name);

    private sealed class Scope : IDisposable
    {
        private readonly long _id = Interlocked.Increment(ref _nextId);
        public Scope(string name) => Work[_id] = (name, Stopwatch.GetTimestamp());
        public void Dispose() => Work.TryRemove(_id, out _);
    }

    private static void BeatLoop()
    {
        while (true)
        {
            Thread.Sleep(1000);
            if (!_enabled) continue;
            long now = Stopwatch.GetTimestamp();
            var running = Work.Values.OrderBy(w => w.Start).Take(8)
                .Select(w => new { w.Name, Seconds = (int)Stopwatch.GetElapsedTime(w.Start, now).TotalSeconds }).ToArray();
            Event(new { Event = "alive", Phase = _phase, Running = running, RunningCount = Work.Count, Cancelled });
        }
    }

    private static void WatchStdin()
    {
        new Thread(() =>
        {
            try
            {
                for (string? line; (line = Console.In.ReadLine()) != null;)
                    if (line.Trim().Equals("cancel", StringComparison.OrdinalIgnoreCase))
                    {
                        RequestCancel();
                        Event(new { Event = "cancel-received" });
                        return;
                    }
                // The window closed stdin: it is gone (or crashed); nobody is watching, so stop cleanly after the current hair.
                RequestCancel();
            }
            catch (IOException) { RequestCancel(); }
        }) { IsBackground = true, Name = "stdin-cancel" }.Start();
    }

    /// <summary>
    /// Converts one hair on a thread of its own, under the watchdog: when it is still running after <see cref="HairTimeout"/> it is given up on
    /// (a .NET thread cannot be stopped from outside; it is a background thread and dies with the process) and the result is an error, so the
    /// run goes on with the next hair. An exception of the conversion is rethrown here unchanged, for the caller's usual handling.
    /// </summary>
    public static ConvertResult RunHair(string name, string source, Func<ConvertResult> work)
    {
        using var scope = Working(name);
        ConvertResult? result = null;
        ExceptionDispatchInfo? error = null;
        // A large stack: the main thread's, which this code was written for, is at least this big.
        var thread = new Thread(() =>
        {
            try { result = work(); }
            catch (Exception ex) { error = ExceptionDispatchInfo.Capture(ex); }
        }, 16 * 1024 * 1024) { IsBackground = true, Name = "convert " + name };
        thread.Start();
        bool finished;
        if (HairTimeout > TimeSpan.Zero) finished = thread.Join(HairTimeout);
        else { thread.Join(); finished = true; }
        if (!finished)
        {
            string msg = $"gave up after {HairTimeout.TotalMinutes:0.#} minute(s): the converter did not finish this hair, so it was skipped and the run went on " +
                         "(its output, if any appears later, is not in the hair list). Report this hair if it happens again.";
            Console.Error.WriteLine($"{name}: {msg}");
            return new ConvertResult { Source = source, Error = "timed out: " + msg };
        }
        error?.Throw();
        return result!;
    }
}
