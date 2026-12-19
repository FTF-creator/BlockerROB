using System.ComponentModel;
using System.Diagnostics;

namespace RobloxBlocker;

/// <summary>
/// Фоновый движок. Применяет уровни из настроек:
///   1 - завершает процессы (раз в секунду);
///   2 - правила брандмауэра на exe (при изменениях и каждые 30 с);
///   3 - запрет запуска через IFEO (при изменениях и каждые 30 с).
/// Работает в собственном потоке и не зависит от окна.
/// </summary>
public sealed record RestoreAllResult(
    int FirewallPathsRestored,
    int LaunchEntriesCleared,
    IReadOnlyList<string> Failures,
    long ElapsedMilliseconds);

public sealed class Enforcer
{
    private static readonly TimeSpan FullSyncInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LogThrottle = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(1);

    private readonly Config _config;
    public Schedule Schedule { get; } = new();
    private bool? _lastScheduleActive;
    private readonly Thread _thread;
    private readonly object _wake = new();
    private readonly object _operationLock = new();
    private readonly Dictionary<string, DateTime> _lastLog = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _runningNetPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _failedPaths = new(StringComparer.OrdinalIgnoreCase);
    private bool _dirty = true;
    private bool _stop;
    private DateTime _lastFullSync = DateTime.MinValue;

    public Enforcer(Config config)
    {
        _config = config;
        _thread = new Thread(Loop) { IsBackground = true, Name = "RobloxBlocker.Enforcer" };
    }

    /// <summary>Сообщения для журнала (вызывается из фонового потока).</summary>
    public event Action<string>? Logged;

    public void Start() => _thread.Start();

    public long Stop()
    {
        var timer = Stopwatch.StartNew();
        lock (_wake)
        {
            _stop = true;
            Monitor.PulseAll(_wake);
        }

        bool stopped = !_thread.IsAlive || _thread.Join(TimeSpan.FromSeconds(5));
        timer.Stop();
        if (!stopped)
            Log("Enforcer shutdown timed out after 5 seconds.");
        return timer.ElapsedMilliseconds;
    }

    /// <summary>Пересинхронизировать сеть и запреты (после изменения настроек).</summary>
    public void MarkDirty()
    {
        lock (_wake)
        {
            _dirty = true;
            Monitor.PulseAll(_wake);
        }
    }

    /// <summary>
    /// Disables enforcement and removes all firewall/IFEO entries recorded as managed by this app.
    /// The target list and password are intentionally preserved.
    /// </summary>
    public RestoreAllResult RestoreAllManagedRules()
    {
        var timer = Stopwatch.StartNew();
        int firewallCleared = 0;
        int launchCleared = 0;
        var failures = new List<string>();

        lock (_operationLock)
        {
            _config.SetEnabled(false);
            _runningNetPaths.Clear();
            _failedPaths.Clear();

            var remainingFirewall = new List<string>();
            foreach (string path in _config.GetAppliedFirewall().Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (Firewall.RemoveBlock(path, out string error))
                {
                    firewallCleared++;
                    Log($"Network rule restored: {Path.GetFileName(path)}");
                }
                else
                {
                    remainingFirewall.Add(path);
                    failures.Add($"Firewall rule for {path}: {error}");
                }
            }
            _config.SetAppliedFirewall(remainingFirewall);

            var remainingLaunch = new List<string>();
            foreach (string name in _config.GetAppliedBans().Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (Ifeo.Set(name, ban: false, out string error))
                {
                    launchCleared++;
                    Log($"Launch restriction removed: {name}");
                }
                else
                {
                    remainingLaunch.Add(name);
                    failures.Add($"Launch restriction for {name}: {error}");
                }
            }
            _config.SetAppliedBans(remainingLaunch);
        }

        MarkDirty();
        timer.Stop();
        Log($"Timing: restore-all operation took {timer.ElapsedMilliseconds} ms.");
        return new RestoreAllResult(firewallCleared, launchCleared, failures, timer.ElapsedMilliseconds);
    }

    private void Loop()
    {
        while (true)
        {
            lock (_wake)
            {
                if (_stop) return;
            }

            try
            {
                lock (_operationLock)
                    Tick();
            }
            catch (Exception ex)
            {
                Log("Enforcer error: " + ex.Message);
            }

            lock (_wake)
            {
                if (_stop) return;
                if (!_dirty) Monitor.Wait(_wake, TickInterval);
            }
        }
    }

    private void Tick()
    {
        var tickTimer = Stopwatch.StartNew();
        bool dirty;
        lock (_wake)
        {
            dirty = _dirty;
            _dirty = false;
        }

        ConfigSnapshot snap = _config.Snapshot();
        bool active = Schedule.IsActive();
        bool enabled = snap.Enabled && active;
        if (_lastScheduleActive != active) { dirty = true; _lastScheduleActive = active; Log(active ? "Schedule: restrictions active (or trusted time unavailable)." : "Schedule: restrictions inactive."); }

        var killRules = new Dictionary<string, TargetRule>(StringComparer.OrdinalIgnoreCase);
        var netKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (enabled)
        {
            foreach (var t in snap.Targets)
            {
                string key = Config.KeyOf(t.Name);
                if (t.Kill) killRules[key] = t;
                if (t.Network) netKeys.Add(key);
            }
        }

        var appliedFw = new HashSet<string>(_config.GetAppliedFirewall(), StringComparer.OrdinalIgnoreCase);
        _runningNetPaths.Clear();
        bool newPath = false;

        // ---- уровень 1 (и поиск путей для уровня 2) ----
        var processTimer = Stopwatch.StartNew();
        Process[] procs = Process.GetProcesses();
        try
        {
            foreach (var p in procs)
            {
                string name;
                try { name = p.ProcessName; }
                catch (Exception) { continue; }

                if (netKeys.Contains(name))
                {
                    string? path = TryGetPath(p);
                    if (path != null)
                    {
                        _runningNetPaths.Add(path);
                        if (!appliedFw.Contains(path) && !_failedPaths.Contains(path))
                            newPath = true;
                    }
                }

                if (killRules.TryGetValue(name, out var rule))
                    KillProcess(p, rule);
            }
        }
        finally
        {
            foreach (var p in procs) p.Dispose();
            processTimer.Stop();
        }

        // ---- уровни 2 и 3: синхронизация по событию или раз в 30 с ----
        bool needSync = dirty || newPath || DateTime.UtcNow - _lastFullSync > FullSyncInterval;
        long firewallMs = 0;
        long launchMs = 0;
        if (needSync)
        {
            _lastFullSync = DateTime.UtcNow;
            _failedPaths.Clear();

            var firewallTimer = Stopwatch.StartNew();
            SyncFirewall(snap.Targets, enabled);
            firewallTimer.Stop();
            firewallMs = firewallTimer.ElapsedMilliseconds;

            var launchTimer = Stopwatch.StartNew();
            SyncBans(snap.Targets, enabled);
            launchTimer.Stop();
            launchMs = launchTimer.ElapsedMilliseconds;
        }

        tickTimer.Stop();
        if (needSync || tickTimer.ElapsedMilliseconds >= 250)
        {
            Log($"Timing: process scan={processTimer.ElapsedMilliseconds} ms; firewall sync={firewallMs} ms; IFEO sync={launchMs} ms; total tick={tickTimer.ElapsedMilliseconds} ms.");
        }
    }

    // ---------- уровень 1 ----------

    private void KillProcess(Process p, TargetRule rule)
    {
        try
        {
            int pid = p.Id;
            p.Kill();
            AttemptHistory.Terminated(rule.Name, pid);
            LogThrottled("kill:" + rule.Name, $"Terminated: {rule.Name} (PID {p.Id})");
        }
        catch (InvalidOperationException)
        {
            // процесс уже завершился
        }
        catch (Win32Exception)
        {
            LogThrottled("denied:" + rule.Name, $"Permission denied while terminating {rule.Name}. Run the app as administrator");
        }
    }

    // ---------- уровень 2: брандмауэр ----------

    private void SyncFirewall(List<TargetRule> targets, bool enabled)
    {
        var desired = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (enabled)
        {
            foreach (var t in targets.Where(t => t.Network))
                foreach (var path in FindInstalls(t.Name))
                    desired.Add(path);

            foreach (var path in _runningNetPaths)
                desired.Add(path);
        }

        var applied = _config.GetAppliedFirewall();
        var appliedSet = new HashSet<string>(applied, StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();

        foreach (var path in applied)
        {
            if (desired.Contains(path))
            {
                result.Add(path);
                continue;
            }

            if (Firewall.RemoveBlock(path, out string error))
                Log($"Network access restored: {Path.GetFileName(path)}");
            else
            {
                result.Add(path);
                Log($"Could not restore network access for {Path.GetFileName(path)}: {error}");
            }
        }

        foreach (var path in desired)
        {
            if (appliedSet.Contains(path))
                continue;

            if (Firewall.AddBlock(path, out string error))
            {
                result.Add(path);
                Log($"Network blocked: {Path.GetFileName(path)}");
            }
            else
            {
                _failedPaths.Add(path);
                Log($"Could not block network access ({Path.GetFileName(path)}): {error}");
            }
        }

        _config.SetAppliedFirewall(result);
    }

    /// <summary>Ищет установленные копии exe в стандартных папках Roblox.</summary>
    private static List<string> FindInstalls(string exeName)
    {
        var roots = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roblox"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Roblox"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Roblox"),
        };

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            MatchCasing = MatchCasing.CaseInsensitive,
        };

        var found = new List<string>();
        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(root)) continue;
            try
            {
                found.AddRange(Directory.EnumerateFiles(root, exeName, options));
            }
            catch (Exception)
            {
                // папка недоступна - пропускаем
            }
        }
        return found;
    }

    // ---------- уровень 3: запрет запуска ----------

    private void SyncBans(List<TargetRule> targets, bool enabled)
    {
        var desired = enabled
            ? targets.Where(t => t.Ban).Select(t => t.Name).ToList()
            : new List<string>();
        var desiredKeys = new HashSet<string>(desired.Select(Config.KeyOf), StringComparer.OrdinalIgnoreCase);

        var result = new List<string>();

        foreach (var name in _config.GetAppliedBans())
        {
            if (desiredKeys.Contains(Config.KeyOf(name)))
            {
                result.Add(name);
                continue;
            }

            if (Ifeo.Set(name, ban: false, out string error))
                Log($"Launch allowed: {name}");
            else
            {
                result.Add(name);
                Log($"Could not remove launch restriction for {name}: {error}");
            }
        }

        foreach (var name in desired)
        {
            if (result.Any(r => Config.KeyOf(r) == Config.KeyOf(name)))
                continue;

            if (Ifeo.Set(name, ban: true, out string error))
            {
                result.Add(name);
                Log($"Launch blocked: {name}");
            }
            else
            {
                Log($"Could not block launch of {name}: {error}");
            }
        }

        _config.SetAppliedBans(result);
    }

    // ---------- утилиты ----------

    private static string? TryGetPath(Process p)
    {
        try { return p.MainModule?.FileName; }
        catch (Exception) { return null; }
    }

    private void Log(string message) => Logged?.Invoke(message);

    private void LogThrottled(string key, string message)
    {
        var now = DateTime.UtcNow;
        if (_lastLog.TryGetValue(key, out var last) && now - last < LogThrottle)
            return;

        _lastLog[key] = now;
        Log(message);
    }
}
