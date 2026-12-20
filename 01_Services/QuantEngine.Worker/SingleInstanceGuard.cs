using System.Text;

namespace ThatsMyQuant.Bot;

/// <summary>
/// Single-instance guard backed by a named OS mutex. The worker acquires it as the very first
/// thing in <c>Program.cs</c> — before any port is bound and before any exchange service is
/// registered — so a second launch (e.g. the boot-time launcher racing the watchdog, seen on
/// 2026-12-19 17:02:56 / 17:02:58) exits cleanly instead of colliding on port 18082 and
/// crashing with an unhandled .NET exception.
///
/// Why a dedicated thread: a Windows mutex is owned by the <i>thread</i> that acquired it, and
/// <c>Program.cs</c> awaits (so its continuation may land on another thread, where
/// <c>ReleaseMutex</c> would throw). A background thread owns the mutex for the guard's whole
/// lifetime and releases it when the guard is disposed. If the process dies the OS abandons the
/// mutex; the next launch acquires it (the abandoned case is treated as "acquired").
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    /// <summary>
    /// Process exit code used when another instance already holds the lock. Project-specific
    /// (not a sysexits.h value; 78 is already used for config errors). Documented in
    /// docs/ — a launcher/watchdog that sees it must treat it as "another instance is alive,
    /// do nothing", not as a crash that needs a relaunch.
    /// </summary>
    public const int ExitCodeAlreadyRunning = 79;

    private readonly ManualResetEventSlim _release;
    private readonly Thread? _owner;
    private int _disposed;

    private SingleInstanceGuard(bool acquired, Thread? owner, ManualResetEventSlim release, string? failure)
    {
        Acquired = acquired;
        _owner = owner;
        _release = release;
        Failure = failure;
    }

    /// <summary>True when this process now owns the lock (also true when the guard failed open).</summary>
    public bool Acquired { get; }

    /// <summary>
    /// Non-null when the OS refused to create the mutex (e.g. access denied). In that case the
    /// guard fails OPEN (<see cref="Acquired"/> is true): a broken guard must not keep the bot
    /// from starting, and the caller should log this once.
    /// </summary>
    public string? Failure { get; }

    /// <summary>Mutex name for a run mode, e.g. <c>Global\ThatsMyQuant.Bot.paper</c>.</summary>
    public static string BuildName(string? mode)
    {
        var sb = new StringBuilder();
        foreach (var ch in (mode ?? string.Empty).Trim().ToLowerInvariant())
            sb.Append(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_');
        var safe = sb.Length == 0 ? "live" : sb.ToString();
        return $@"Global\ThatsMyQuant.Bot.{safe}";
    }

    /// <summary>Try to become the single instance for <paramref name="mutexName"/>. Never throws.</summary>
    public static SingleInstanceGuard TryAcquire(string mutexName)
    {
        var result = new TaskCompletionSource<(bool Acquired, string? Failure)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSignal = new ManualResetEventSlim(false);

        var thread = new Thread(() =>
        {
            Mutex? mutex = null;
            var owned = false;
            try
            {
                mutex = new Mutex(initiallyOwned: false, mutexName);
                try
                {
                    owned = mutex.WaitOne(0);
                }
                catch (AbandonedMutexException)
                {
                    owned = true; // previous owner died without releasing: we own it now
                }
                result.TrySetResult((owned, null));
            }
            catch (Exception ex)
            {
                // Fail open: report acquired so a broken guard never blocks the bot.
                result.TrySetResult((true, $"{ex.GetType().Name}: {ex.Message}"));
                return;
            }

            if (!owned)
            {
                mutex.Dispose();
                return;
            }

            releaseSignal.Wait();
            try { mutex.ReleaseMutex(); } catch (ApplicationException) { }
            mutex.Dispose();
        })
        {
            IsBackground = true,
            Name = "SingleInstanceGuard",
        };
        thread.Start();

        var (acquired, failure) = result.Task.GetAwaiter().GetResult();
        return new SingleInstanceGuard(acquired, acquired && failure is null ? thread : null, releaseSignal, failure);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _release.Set();
        _owner?.Join(TimeSpan.FromSeconds(5));
    }
}
