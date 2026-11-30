using System.Diagnostics;
using System.Text.Json;
using WinKit.Services;

namespace WinKit.UpdateProbe;

internal static class PreferenceFixtures
{
    private static int _checks;
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 12, 0, 0, TimeSpan.FromHours(2));

    internal static async Task<int> RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "WinKit-PreferenceProbe-" + Guid.NewGuid().ToString("N"));
        var failures = 0;
        _checks = 0;
        try
        {
            Directory.CreateDirectory(root);
            (string Name, Func<string, Task> Run)[] cases =
            [
                ("five-minute future-clock tolerance and atomic recovery", ClockSkewAsync),
                ("bounded lock retry, latest-state merge and one reservation", ContentionAsync),
                ("failed persistence does not normalize or reserve a check", SaveFailureAsync)
            ];
            foreach (var (name, run) in cases)
            {
                try { await run(root); Console.WriteLine("PASS " + name); }
                catch (Exception exception) { failures++; Console.Error.WriteLine("FAIL " + name + Environment.NewLine + exception); }
            }
            Console.WriteLine($"PreferenceProbe: {cases.Length - failures}/{cases.Length} groups; {_checks} checks passed.");
        }
        catch (Exception exception) { failures++; Console.Error.WriteLine("Preference fixture setup failed: " + exception); }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
        return failures == 0 ? 0 : 1;
    }

    private static Task ClockSkewAsync(string root)
    {
        var directory = NewDirectory(root);
        var preferences = new AppUpdatePreferences(directory);
        foreach (var future in new[] { Now.AddTicks(1), Now.AddMinutes(5), Now.AddMinutes(5).AddTicks(1),
                     Now.AddHours(1), Now.AddYears(1), DateTimeOffset.MaxValue })
        {
            WriteState(directory, enabled: true, future);
            var original = File.ReadAllText(StatePath(directory));
            var due = future - Now > TimeSpan.FromMinutes(5);
            Check(preferences.IsAutomaticCheckDue(Now) == due, $"Future timestamp {future:o} tolerance boundary.");
            Check(File.ReadAllText(StatePath(directory)) == original, "Reading due state must not persist normalization.");
            Check(preferences.TryReserveAutomaticCheck(Now) == due, "Reservation must use the same skew policy.");
            if (!due)
            {
                Check(File.ReadAllText(StatePath(directory)) == original, "Tolerated skew must retain its saved timestamp.");
                continue;
            }
            Check(ReadLast(directory).EqualsExact(Now.ToUniversalTime()), "Recovered reservation must persist the current UTC timestamp.");
            var reopened = new AppUpdatePreferences(directory);
            Check(!reopened.TryReserveAutomaticCheck(Now), "A new instance cannot immediately repeat the recovered check.");
            Check(!reopened.IsAutomaticCheckDue(Now.AddHours(24).AddTicks(-1)), "Recovery must keep the full 24-hour interval.");
            Check(reopened.IsAutomaticCheckDue(Now.AddHours(24)), "Exactly 24 hours after recovery must be due.");
        }
        WriteState(directory, enabled: false, Now.AddYears(1));
        var disabled = File.ReadAllText(StatePath(directory));
        Check(!preferences.IsAutomaticCheckDue(Now) && !preferences.TryReserveAutomaticCheck(Now), "Clock recovery must respect disabled checks.");
        Check(File.ReadAllText(StatePath(directory)) == disabled, "Disabled future state must not be rewritten.");
        return Task.CompletedTask;
    }

    private static async Task ContentionAsync(string root)
    {
        var directory = NewDirectory(root);
        var preferences = new AppUpdatePreferences(directory);
        WriteState(directory, enabled: true, Now.AddDays(-2));
        // Separate preference instances have separate monitors; the OS file lock is the shared boundary.
        using (var held = HoldLock(directory))
        using (var started = new ManualResetEventSlim())
        {
            var save = Task.Factory.StartNew(() => { started.Set(); preferences.AutomaticChecksEnabled = false; },
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            try
            {
                Check(started.Wait(TimeSpan.FromSeconds(2)), "Contending setter must start.");
                await Task.Delay(150);
                Check(!save.IsCompleted, "A transient sharing violation must wait rather than fail immediately.");
                WriteState(directory, enabled: true, Now.AddHours(-1));
            }
            finally { held.Dispose(); }
            await save.WaitAsync(TimeSpan.FromSeconds(5));
            Check(!new AppUpdatePreferences(directory).AutomaticChecksEnabled, "Contending preference save must finish after the lock is released.");
            Check(ReadLast(directory) == Now.AddHours(-1), "Setter must merge the latest timestamp written by the lock holder.");
        }
        WriteState(directory, enabled: true, Now.AddDays(-2));
        using (var held = HoldLock(directory))
        using (var started = new ManualResetEventSlim())
        {
            var reserve = Task.Factory.StartNew(() => { started.Set(); return preferences.TryReserveAutomaticCheck(Now); },
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            try
            {
                Check(started.Wait(TimeSpan.FromSeconds(2)), "Contending reservation must start.");
                await Task.Delay(150);
                Check(!reserve.IsCompleted, "Reservation must wait for the held file lock.");
                WriteState(directory, enabled: false, Now.AddDays(-2));
            }
            finally { held.Dispose(); }
            Check(!await reserve.WaitAsync(TimeSpan.FromSeconds(5)), "Reservation must reread a disabling change made under the other lock.");
            Check(ReadLast(directory) == Now.AddDays(-2), "A disabled reservation cannot move the check timestamp.");
        }
        WriteState(directory, enabled: true, Now.AddDays(-2));
        var contenders = Enumerable.Range(0, 6).Select(_ => Task.Run(() =>
            new AppUpdatePreferences(directory).TryReserveAutomaticCheck(Now))).ToArray();
        Check((await Task.WhenAll(contenders).WaitAsync(TimeSpan.FromSeconds(5))).Count(value => value) == 1,
            "Concurrent independent instances must create exactly one automatic reservation.");
        Check(ReadLast(directory) == Now, "The winning reservation must persist its timestamp.");

        WriteState(directory, enabled: true, Now.AddDays(-2));
        var original = File.ReadAllText(StatePath(directory));
        using (var held = HoldLock(directory))
        {
            var elapsed = Stopwatch.StartNew();
            await Assert.ThrowsAsync<IOException>(() => Task.Run(() => preferences.TryReserveAutomaticCheck(Now)));
            Check(elapsed.Elapsed >= TimeSpan.FromMilliseconds(800) && elapsed.Elapsed < TimeSpan.FromSeconds(5),
                "A persistent sharing conflict must fail within the one-second retry budget, with scheduling allowance.");
            Check(File.ReadAllText(StatePath(directory)) == original, "Lock timeout must not advance or overwrite preferences.");
        }
        Check(preferences.TryReserveAutomaticCheck(Now), "An attempt after lock timeout must still be eligible.");
        var invalidDirectory = NewDirectory(root);
        Directory.CreateDirectory(LockPath(invalidDirectory));
        var invalid = new AppUpdatePreferences(invalidDirectory);
        var invalidElapsed = Stopwatch.StartNew();
        await Assert.ThrowsAsync<InvalidDataException>(() => Task.Run(() => invalid.AutomaticChecksEnabled));
        Check(invalidElapsed.Elapsed < TimeSpan.FromMilliseconds(800), "Invalid lock targets must fail immediately instead of retrying security failures.");
    }

    private static async Task SaveFailureAsync(string root)
    {
        var directory = NewDirectory(root);
        WriteState(directory, enabled: true, Now.AddYears(1));
        var original = File.ReadAllText(StatePath(directory));
        var preferences = new AppUpdatePreferences(directory);
        // The valid old file remains readable, but the held handle disallows atomic replacement.
        Exception? failure = null;
        using (var held = new FileStream(StatePath(directory), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            try { await Task.Run(() => preferences.TryReserveAutomaticCheck(Now)); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { failure = exception; }
        }
        Check(failure is not null, "A target held without delete sharing must reject atomic persistence.");
        Check(File.ReadAllText(StatePath(directory)) == original, "Failed atomic persistence must retain the future timestamp and old preferences.");
        Check(!Directory.EnumerateFiles(directory, "*.tmp").Any(), "Failed persistence must clean its own temporary file.");
        Check(preferences.IsAutomaticCheckDue(Now), "Failed persistence cannot consume the automatic interval.");
        Check(preferences.TryReserveAutomaticCheck(Now), "Retry after releasing the target must normalize successfully.");
        Check(ReadLast(directory) == Now, "Successful retry must persist the actual attempted UTC time.");
    }

    private static string NewDirectory(string root)
    {
        var directory = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static string StatePath(string directory) => Path.Combine(directory, "app-update-preferences.json");
    private static string LockPath(string directory) => Path.Combine(directory, "app-update-preferences.lock");
    private static FileStream HoldLock(string directory) => new(LockPath(directory), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    private static void WriteState(string directory, bool enabled, DateTimeOffset last) => File.WriteAllText(StatePath(directory),
        JsonSerializer.Serialize(new { schemaVersion = 1, automaticChecksEnabled = enabled, lastAutomaticCheckUtc = last }));
    private static DateTimeOffset ReadLast(string directory)
    {
        using var json = JsonDocument.Parse(File.ReadAllText(StatePath(directory)));
        return json.RootElement.GetProperty("lastAutomaticCheckUtc").GetDateTimeOffset();
    }
    private static void Check(bool condition, string message)
    {
        Assert.True(condition, message);
        _checks++;
    }
}
