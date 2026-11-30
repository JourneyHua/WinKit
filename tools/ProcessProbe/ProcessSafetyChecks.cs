using WinKit.Services;

internal static class ProcessSafetyChecks
{
    public static int Run()
    {
        var checks = 0;
        void Check(bool value, string message)
        {
            checks++;
            if (!value) throw new InvalidOperationException($"Process safety {checks}: {message}");
        }

        var pid = Environment.ProcessId + 10000; // Fixture only; never opened on the host.
        var expected = new ProcessTargetIdentity(pid, 100, @"C:\Fixture\app.exe");
        var opened = 0;
        FakeTarget? target = null;
        (bool Ok, string Message) Run(ProcessTargetIdentity snapshot, ProcessTargetIdentity? current = null,
            bool wholeTree = false, bool exited = false, bool wait = true, bool failKill = false)
        {
            opened = 0;
            target = null;
            return ProcessService.TerminateProcess(snapshot, wholeTree, requestedPid =>
            {
                opened++;
                Check(requestedPid == snapshot.ProcessId, "open the snapshotted PID only");
                return target = new FakeTarget(current ?? expected)
                    { Exited = exited, WaitResult = wait, FailKill = failKill };
            });
        }
        void Refused(ProcessTargetIdentity snapshot, ProcessTargetIdentity current, string detail)
        {
            var result = Run(snapshot, current);
            Check(!result.Ok && result.Message.Contains("刷新"), detail + " requests refresh");
            Check(target is { KillCalls: 0, Disposed: true }, detail + " never kills and disposes pinned target");
        }

        foreach (var protectedPid in new[] { -1, 0, 4, Environment.ProcessId })
        {
            Check(!Run(expected with { ProcessId = protectedPid }).Ok, "protected PID is refused");
            Check(opened == 0, "protected PID is never opened");
        }
        foreach (var unknownStart in new long?[] { null, 0, -1 })
        {
            var result = Run(expected with { StartTimeUtcTicks = unknownStart });
            Check(!result.Ok && result.Message.Contains("刷新"), "unknown scanned identity refuses and requests refresh");
            Check(opened == 0, "unknown identity is refused before opening a process");
        }
        Refused(expected, expected with { ProcessId = pid + 1 }, "wrong PID");
        Refused(expected, expected with { StartTimeUtcTicks = 200 }, "reused PID with same name/path");
        Refused(expected, expected with { StartTimeUtcTicks = null }, "unreadable current start");
        Refused(expected, expected with { ExecutablePath = @"C:\Other\app.exe" }, "changed executable path");
        Refused(expected, expected with { ExecutablePath = "" }, "previously readable path becomes unreadable");
        Refused(expected with { ExecutablePath = "app.exe" }, expected, "nonabsolute scanned path");

        Check(Run(expected, expected with { ExecutablePath = @"c:\fixture\APP.exe" }).Ok, "Windows full paths compare case-insensitively");
        Check(target is { KillCalls: 1, KilledTree: false, Disposed: true, WaitMilliseconds: 3000 }, "single-process termination and bounded wait");
        Check(target!.Events.SequenceEqual(new[] { "identity", "exited", "kill", "wait", "dispose" }), "validate before killing on the same target");
        Check(Run(expected, wholeTree: true).Ok && target is { KillCalls: 1, KilledTree: true }, "tree choice reaches target without changing identity");
        Check(Run(expected with { ExecutablePath = "" }).Ok, "known startup identity is sufficient when scan path is protected");

        var exitedResult = Run(expected, exited: true);
        Check(!exitedResult.Ok && target is { KillCalls: 0, Disposed: true }, "exited process is not killed");
        var pendingResult = Run(expected, wait: false);
        Check(!pendingResult.Ok && pendingResult.Message.Contains("刷新") && target is { KillCalls: 1 }, "timeout is not reported as success");
        var failedResult = Run(expected, failKill: true);
        Check(!failedResult.Ok && failedResult.Message.Contains("刷新") && target is { Disposed: true }, "access/kill failure is explicit and disposes target");
        var openFailed = ProcessService.TerminateProcess(expected, false, _ => throw new UnauthorizedAccessException("fixture access denied"));
        Check(!openFailed.Ok && openFailed.Message.Contains("fixture access denied") && openFailed.Message.Contains("刷新"), "cannot open target means refuse");
        var gone = ProcessService.TerminateProcess(expected, false, _ => throw new ArgumentException("fixture gone"));
        Check(!gone.Ok && gone.Message.Contains("已不存在"), "disappeared PID is not a success");
        Console.WriteLine($"PASS process termination safety: {checks} fake-target checks; no host processes opened or killed");
        return checks;
    }

    private sealed class FakeTarget(ProcessTargetIdentity identity) : IProcessTerminationTarget
    {
        public List<string> Events { get; } = [];
        public ProcessTargetIdentity Identity { get { Events.Add("identity"); return identity; } }
        public bool HasExited { get { Events.Add("exited"); return Exited; } }
        public bool Exited { get; init; }
        public bool WaitResult { get; init; } = true;
        public bool FailKill { get; init; }
        public int KillCalls { get; private set; }
        public bool KilledTree { get; private set; }
        public int WaitMilliseconds { get; private set; }
        public bool Disposed { get; private set; }
        public void Kill(bool wholeTree)
        {
            Events.Add("kill");
            KillCalls++;
            KilledTree = wholeTree;
            if (FailKill) throw new UnauthorizedAccessException("fixture denied");
        }
        public bool WaitForExit(int milliseconds)
        {
            Events.Add("wait");
            WaitMilliseconds = milliseconds;
            return WaitResult;
        }
        public void Dispose() { Events.Add("dispose"); Disposed = true; }
    }
}
