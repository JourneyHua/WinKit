using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace WinKit.Services;

public sealed class FileLocker
{
    public int ProcessId { get; init; }
    public string ProcessName { get; init; } = "";
    public string AppName { get; init; } = "";
    public string ExecutablePath { get; init; } = "";
    public string AppTypeText { get; init; } = "";
    public string StartTimeText { get; init; } = "";
    public long? StartTimeUtcTicks { get; init; }
    public ProcessTargetIdentity Identity => new(ProcessId, StartTimeUtcTicks, ExecutablePath);
    public bool CanKill { get; init; }
    public bool CanGracefullyClose { get; init; }
    public bool IsCritical { get; init; }
    public string Note { get; init; } = "";
    public IReadOnlyList<string> LockedPaths { get; init; } = [];
}

public sealed record FileLockScanResult(
    IReadOnlyList<FileLocker> Lockers,
    bool IsComplete,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> SkippedReparsePoints,
    IReadOnlyList<string> SkippedDirectories)
{
    public string? ErrorText => Errors.Count == 0 ? null : string.Join("\n", Errors);
    public bool HasLimitedDirectoryCoverage => SkippedDirectories.Count > 0;
}

/// <summary>用 Restart Manager 查询文件或目录范围内的占用，并通过已核验身份请求关闭或结束单个进程。</summary>
public sealed class FileLockService : IFileLockViewService
{
    private const int ErrorMoreData = 234;
    private const int ErrorSuccess = 0;
    private readonly FileOperationService _fileOperations;
    private readonly IFileLockProcessActions _processActions;
    private readonly Func<string, (List<FileLocker> Lockers, string? Error)> _restartManagerQuery;

    public FileLockService() : this(new FileOperationService(), new VerifiedFileLockProcessActions()) { }

    internal FileLockService(FileOperationService fileOperations, IFileLockProcessActions processActions,
        Func<string, (List<FileLocker> Lockers, string? Error)>? restartManagerQuery = null)
    {
        _fileOperations = fileOperations;
        _processActions = processActions;
        _restartManagerQuery = restartManagerQuery ?? QueryRestartManager;
    }

    public FileOperationPreview InspectTarget(string path, CancellationToken cancellationToken = default)
        => _fileOperations.Inspect(path, cancellationToken);

    public FileLockScanResult ScanTarget(FileOperationPreview scope, CancellationToken cancellationToken = default)
    {
        if (scope.Root is null || !scope.IsComplete)
            return new([], false, scope.Issues.Count > 0 ? scope.Issues : ["无法完整读取目标范围。"], [], []);

        var errors = new List<string>();
        var skippedReparse = new List<string>();
        var skippedDirectories = new List<string>();
        var merged = new Dictionary<string, FileLocker>(StringComparer.OrdinalIgnoreCase);
        var complete = true;
        foreach (var entry in scope.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.IsReparsePoint)
            {
                // Restart Manager may resolve a link to its target; skip it so queries stay within the selected tree.
                skippedReparse.Add(entry.Path);
                continue;
            }
            if (entry.IsDirectory)
            {
                // Restart Manager rejects directory resources; do not report that limitation as a file-query failure.
                skippedDirectories.Add(entry.Path);
                continue;
            }

            var (lockers, error) = _restartManagerQuery(entry.Path);
            if (error is not null)
            {
                complete = false;
                errors.Add($"占用查询不完整：{entry.Path}：{error}");
                var fallback = ScanLoadedModules(entry.Path);
                foreach (var locker in fallback) MergeLocker(merged, locker, entry.Path);
                var sharing = ProbeExclusiveOpen(entry.Path);
                if (sharing == true && fallback.Count == 0)
                    errors.Add($"检测到共享冲突，但无法识别占用进程：{entry.Path}");
                continue;
            }

            foreach (var locker in lockers) MergeLocker(merged, locker, entry.Path);
        }

        var ordered = merged.Values.OrderBy(locker => locker.ProcessName, StringComparer.CurrentCulture)
            .ThenBy(locker => locker.ProcessId).ToArray();
        return new FileLockScanResult(ordered, complete, errors, skippedReparse, skippedDirectories);
    }

    public (List<FileLocker> Lockers, string? Error) FindLockers(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return ([], "请先选择或输入文件或文件夹路径。");
        var scope = InspectTarget(path);
        if (scope.Root is null) return ([], scope.Issues.FirstOrDefault() ?? "目标不存在或不可读取。");
        var result = ScanTarget(scope);
        return (result.Lockers.ToList(), result.ErrorText);
    }

    public bool TargetMatchesCurrent(FileOperationPreview scope, CancellationToken cancellationToken = default)
        => _fileOperations.MatchesCurrent(scope, cancellationToken);

    public FileOperationResult DeleteTarget(FileOperationPreview scope, CancellationToken cancellationToken = default)
        => _fileOperations.Delete(scope, cancellationToken);

    public (bool Ok, string Message) RequestGracefulClose(FileLocker locker)
    {
        if (!locker.CanGracefullyClose)
            return (false, string.IsNullOrWhiteSpace(locker.Note) ? "该进程不是可核验的普通桌面程序，不能请求关闭。" : locker.Note);
        return _processActions.RequestGracefulClose(locker);
    }

    public (bool Ok, string Message) ForceTerminate(FileLocker locker)
    {
        if (!locker.CanKill)
            return (false, string.IsNullOrWhiteSpace(locker.Note) ? "该进程身份或非关键状态无法确认，不能结束。" : locker.Note);
        return _processActions.ForceTerminate(locker);
    }

    // Kept as a narrow compatibility alias; all callers still pass through the same verified single-process path.
    public (bool Ok, string Message) Kill(FileLocker locker) => ForceTerminate(locker);

    internal static bool IsVerifiedNonCriticalIdentity(ProcessTargetIdentity expected,
        ProcessTargetIdentity current, bool isCritical)
    {
        if (isCritical || expected.ProcessId <= 4 || expected.ProcessId == Environment.ProcessId
            || !expected.IsKnown || string.IsNullOrWhiteSpace(expected.ExecutablePath)
            || !Path.IsPathFullyQualified(expected.ExecutablePath)) return false;
        return expected.Validate(current).Ok;
    }

    private static void MergeLocker(Dictionary<string, FileLocker> merged, FileLocker locker, string path)
    {
        var key = $"{locker.ProcessId}|{locker.StartTimeUtcTicks}|{locker.ExecutablePath}";
        if (!merged.TryGetValue(key, out var previous))
        {
            merged.Add(key, CopyWithPaths(locker, [path]));
            return;
        }
        if (previous.LockedPaths.Contains(path, StringComparer.OrdinalIgnoreCase)) return;
        merged[key] = CopyWithPaths(previous, previous.LockedPaths.Append(path).ToArray());
    }

    private static FileLocker CopyWithPaths(FileLocker source, IReadOnlyList<string> paths) => new()
    {
        ProcessId = source.ProcessId,
        ProcessName = source.ProcessName,
        AppName = source.AppName,
        ExecutablePath = source.ExecutablePath,
        AppTypeText = source.AppTypeText,
        StartTimeText = source.StartTimeText,
        StartTimeUtcTicks = source.StartTimeUtcTicks,
        CanKill = source.CanKill,
        CanGracefullyClose = source.CanGracefullyClose,
        IsCritical = source.IsCritical,
        Note = source.Note,
        LockedPaths = paths
    };

    private bool? ProbeExclusiveOpen(string path)
    {
        if (Directory.Exists(path)) return null;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            return false;
        }
        catch (IOException ex)
        {
            return (ex.HResult & 0xFFFF) is 32 or 33 ? true : null;
        }
        catch { return null; }
    }

    private List<FileLocker> ScanLoadedModules(string path)
    {
        var results = new List<FileLocker>();
        var ext = Path.GetExtension(path);
        if (!ext.Equals(".dll", StringComparison.OrdinalIgnoreCase)
            && !ext.Equals(".exe", StringComparison.OrdinalIgnoreCase)
            && !ext.Equals(".ocx", StringComparison.OrdinalIgnoreCase)) return results;

        var target = NormalizeModulePath(path);
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                if (process.Id is 0 or 4) continue;
                ProcessModuleCollection modules;
                try { modules = process.Modules; }
                catch { continue; }
                var hit = false;
                for (var i = 0; i < modules.Count; i++)
                {
                    var modulePath = modules[i].FileName;
                    if (string.IsNullOrWhiteSpace(modulePath)) continue;
                    if (!NormalizeModulePath(modulePath).Equals(target, StringComparison.OrdinalIgnoreCase)) continue;
                    hit = true;
                    break;
                }
                if (!hit) continue;

                var identity = ProcessTargetIdentity.Capture(process);
                var startTime = identity.StartTimeUtcTicks is long ticks ? new DateTime(ticks, DateTimeKind.Utc) : (DateTime?)null;
                var safe = _processActions.IsVerifiedNonCritical(identity);
                var hasWindow = process.MainWindowHandle != IntPtr.Zero;
                results.Add(new FileLocker
                {
                    ProcessId = process.Id,
                    ProcessName = process.ProcessName,
                    AppName = process.ProcessName,
                    ExecutablePath = identity.ExecutablePath,
                    AppTypeText = "已加载该模块",
                    StartTimeText = startTime?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "",
                    StartTimeUtcTicks = identity.StartTimeUtcTicks,
                    CanKill = safe,
                    CanGracefullyClose = safe && hasWindow,
                    IsCritical = !safe,
                    Note = safe ? "由已加载模块扫描得出" : "进程身份或非关键状态无法确认"
                });
            }
            catch { }
            finally { process.Dispose(); }
        }
        return results.OrderBy(locker => locker.ProcessName, StringComparer.CurrentCulture).ToList();
    }

    private (List<FileLocker> Lockers, string? Error) QueryRestartManager(string path)
    {
        var lockers = new List<FileLocker>();
        var key = new StringBuilder(33);
        var result = RmStartSession(out var session, 0, key);
        if (result != ErrorSuccess)
        {
            var hint = result == 29
                ? "无法连接 Restart Manager 服务（错误码 29）；占用列表无法完整核验。"
                : $"无法启动 Restart Manager 会话（错误码 {result}）";
            return (lockers, hint);
        }

        try
        {
            result = RmRegisterResources(session, 1, [path], 0, null, 0, null);
            if (result != ErrorSuccess) return (lockers, $"登记资源失败（错误码 {result}）");

            uint needed = 0;
            uint count = 0;
            RM_PROCESS_INFO[]? infos = null;
            for (var attempt = 0; attempt < 4; attempt++)
            {
                result = RmGetList(session, out needed, ref count, infos, out _);
                if (result == ErrorSuccess) break;
                if (result != ErrorMoreData) return (lockers, $"查询占用进程失败（错误码 {result}）");
                count = needed;
                infos = new RM_PROCESS_INFO[checked((int)count)];
            }
            if (result == ErrorSuccess && count == 0) return (lockers, null);
            if (result != ErrorSuccess || infos is null)
                return (lockers, $"查询占用进程失败（错误码 {result}），结果不完整，请重试");

            for (var i = 0; i < count && i < infos.Length; i++)
            {
                var info = infos[i];
                var pid = info.Process.dwProcessId;
                if (pid <= 0) continue;
                var name = info.strAppName;
                var exePath = "";
                var startText = "";
                long? startTicks = null;
                var canKill = false;
                var canClose = false;
                var critical = info.ApplicationType == RM_APP_TYPE.RmCritical;
                var note = "";
                try
                {
                    using var process = Process.GetProcessById(pid);
                    var identity = ProcessTargetIdentity.Capture(process);
                    if (string.IsNullOrWhiteSpace(name)) name = process.ProcessName;
                    exePath = identity.ExecutablePath;
                    var startTime = identity.StartTimeUtcTicks is long ticks ? new DateTime(ticks, DateTimeKind.Utc) : (DateTime?)null;
                    var rmFileTime = ((long)info.Process.ProcessStartTime.dwHighDateTime << 32)
                        | (uint)info.Process.ProcessStartTime.dwLowDateTime;
                    var startMatches = startTime.HasValue && rmFileTime > 0 && startTime.Value.ToFileTimeUtc() == rmFileTime;
                    if (startMatches)
                    {
                        startTicks = identity.StartTimeUtcTicks;
                        startText = startTime!.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
                        var verified = _processActions.IsVerifiedNonCritical(identity);
                        canKill = !critical && verified;
                        var userApplication = info.ApplicationType is RM_APP_TYPE.RmMainWindow or RM_APP_TYPE.RmOtherWindow;
                        canClose = canKill && userApplication && process.MainWindowHandle != IntPtr.Zero;
                        if (!canKill) note = critical ? "Restart Manager 标记为系统关键进程，不能结束" : "进程身份或非关键状态无法确认，请刷新查询";
                    }
                    else
                    {
                        critical |= pid is 0 or 4 || pid == Environment.ProcessId;
                        note = "进程启动身份无法确认或已变化，请刷新查询";
                    }
                    if (pid is 0 or 4 || pid == Environment.ProcessId)
                    {
                        critical = true;
                        canKill = false;
                        canClose = false;
                        note = "系统关键进程或 WinKit 自身，不能操作";
                    }
                }
                catch
                {
                    note = "进程已退出或无权访问，身份无法确认";
                }

                lockers.Add(new FileLocker
                {
                    ProcessId = pid,
                    ProcessName = string.IsNullOrWhiteSpace(name) ? $"PID {pid}" : name,
                    AppName = info.strAppName,
                    ExecutablePath = exePath,
                    AppTypeText = info.ApplicationType switch
                    {
                        RM_APP_TYPE.RmMainWindow => "桌面程序",
                        RM_APP_TYPE.RmOtherWindow => "普通窗口程序",
                        RM_APP_TYPE.RmService => "后台服务",
                        RM_APP_TYPE.RmExplorer => "资源管理器",
                        RM_APP_TYPE.RmConsole => "控制台程序",
                        RM_APP_TYPE.RmCritical => "系统关键进程",
                        _ => "其它"
                    },
                    StartTimeText = startText,
                    StartTimeUtcTicks = startTicks,
                    CanKill = canKill,
                    CanGracefullyClose = canClose,
                    IsCritical = critical,
                    Note = note
                });
            }
        }
        finally { _ = RmEndSession(session); }

        return (lockers.OrderBy(locker => locker.ProcessName, StringComparer.CurrentCulture).ToList(), null);
    }

    internal static string NormalizeModulePath(string path)
    {
        var full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) full = @"\\" + full[8..];
        else if (full.StartsWith(@"\\?\", StringComparison.Ordinal)) full = full[4..];
        var buffer = new StringBuilder(full.Length + 1);
        var length = GetLongPathName(full, buffer, (uint)buffer.Capacity);
        if (length >= buffer.Capacity)
        {
            buffer = new StringBuilder(checked((int)length + 1));
            length = GetLongPathName(full, buffer, (uint)buffer.Capacity);
        }
        return length > 0 && length < buffer.Capacity ? buffer.ToString() : full;
    }

    private enum RM_APP_TYPE
    {
        RmUnknownApp = 0,
        RmMainWindow = 1,
        RmOtherWindow = 2,
        RmService = 3,
        RmExplorer = 4,
        RmConsole = 5,
        RmCritical = 1000
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RM_UNIQUE_PROCESS
    {
        public int dwProcessId;
        public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RM_PROCESS_INFO
    {
        public RM_UNIQUE_PROCESS Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string strAppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string strServiceShortName;
        public RM_APP_TYPE ApplicationType;
        public uint AppStatus;
        public uint TSSessionId;
        [MarshalAs(UnmanagedType.Bool)] public bool bRestartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, StringBuilder strSessionKey);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint pSessionHandle);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint pSessionHandle, uint nFiles, string[] rgsFilenames,
        uint nApplications, [In] RM_UNIQUE_PROCESS[]? rgApplications, uint nServices, string[]? rgsServiceNames);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(uint dwSessionHandle, out uint pnProcInfoNeeded, ref uint pnProcInfo,
        [In, Out] RM_PROCESS_INFO[]? rgAffectedApps, out uint lpdwRebootReasons);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetLongPathName(string shortPath, StringBuilder longPath, uint bufferLength);
}

public interface IFileLockViewService
{
    FileOperationPreview InspectTarget(string path, CancellationToken cancellationToken = default);
    FileLockScanResult ScanTarget(FileOperationPreview scope, CancellationToken cancellationToken = default);
    bool TargetMatchesCurrent(FileOperationPreview scope, CancellationToken cancellationToken = default);
    FileOperationResult DeleteTarget(FileOperationPreview scope, CancellationToken cancellationToken = default);
    (bool Ok, string Message) RequestGracefulClose(FileLocker locker);
    (bool Ok, string Message) ForceTerminate(FileLocker locker);
}

internal interface IFileLockProcessActions
{
    bool IsVerifiedNonCritical(ProcessTargetIdentity expected);
    (bool Ok, string Message) RequestGracefulClose(FileLocker locker);
    (bool Ok, string Message) ForceTerminate(FileLocker locker);
}

internal sealed class VerifiedFileLockProcessActions : IFileLockProcessActions
{
    public bool IsVerifiedNonCritical(ProcessTargetIdentity expected)
    {
        if (!expected.IsKnown || expected.ProcessId <= 4 || expected.ProcessId == Environment.ProcessId
            || string.IsNullOrWhiteSpace(expected.ExecutablePath) || !Path.IsPathFullyQualified(expected.ExecutablePath)) return false;
        return TryOpenVerified(expected, out var process, out _) && DisposeAfter(process, IsNonCritical(process));
    }

    public (bool Ok, string Message) RequestGracefulClose(FileLocker locker)
    {
        if (!locker.CanGracefullyClose) return (false, "该进程没有可核验的用户窗口，不能请求关闭。");
        if (!TryOpenVerified(locker.Identity, out var process, out var error)) return (false, error);
        using (process)
        {
            if (!IsNonCritical(process)) return (false, "无法确认该进程为非关键进程，已拒绝请求关闭。");
            if (process.MainWindowHandle == IntPtr.Zero) return (false, "进程已没有可关闭的主窗口，请刷新占用状态。");
            return process.CloseMainWindow()
                ? (true, $"已向 {locker.ProcessName} (PID {locker.ProcessId}) 请求正常关闭；应用可提示保存未保存的数据。")
                : (false, "应用未接受正常关闭请求，请刷新占用状态。");
        }
    }

    public (bool Ok, string Message) ForceTerminate(FileLocker locker)
    {
        if (!locker.CanKill) return (false, "该进程身份或非关键状态无法确认，不能结束。");
        if (!TryOpenVerified(locker.Identity, out var process, out var error)) return (false, error);
        using (process)
        {
            if (!IsNonCritical(process)) return (false, "无法确认该进程为非关键进程，已拒绝结束。");
            if (process.HasExited) return (false, $"PID {locker.ProcessId} 已退出，请刷新查询。");
            try { process.Kill(entireProcessTree: false); }
            catch (Exception ex) { return (false, $"无法结束 PID {locker.ProcessId}：{ex.Message}"); }
            return process.WaitForExit(3000)
                ? (true, $"已结束单个进程（PID {locker.ProcessId}），未结束其子进程。")
                : (false, $"已发出结束请求，但 PID {locker.ProcessId} 在 3 秒内没有退出，请刷新确认。");
        }
    }

    private static bool TryOpenVerified(ProcessTargetIdentity expected, out Process process, out string error)
    {
        process = null!;
        if (!expected.IsKnown || expected.ProcessId <= 4 || expected.ProcessId == Environment.ProcessId
            || string.IsNullOrWhiteSpace(expected.ExecutablePath) || !Path.IsPathFullyQualified(expected.ExecutablePath))
        {
            error = "PID 或完整进程身份不可验证，已拒绝操作。";
            return false;
        }
        try
        {
            process = Process.GetProcessById(expected.ProcessId);
            _ = process.SafeHandle;
            var current = ProcessTargetIdentity.Capture(process);
            var validation = FileLockService.IsVerifiedNonCriticalIdentity(expected, current, isCritical: false);
            if (!validation)
            {
                process.Dispose();
                error = $"PID {expected.ProcessId} 的进程身份已变化或无法确认，已拒绝操作；请刷新查询。";
                return false;
            }
            error = "";
            return true;
        }
        catch (Exception ex)
        {
            process?.Dispose();
            error = $"无法打开并核验 PID {expected.ProcessId}：{ex.Message}";
            return false;
        }
    }

    private static bool IsNonCritical(Process process)
    {
        try
        {
            return IsProcessCritical(process.SafeHandle.DangerousGetHandle(), out var critical) && !critical;
        }
        catch { return false; }
    }

    private static bool DisposeAfter(Process process, bool result)
    {
        process.Dispose();
        return result;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsProcessCritical(IntPtr process, [MarshalAs(UnmanagedType.Bool)] out bool critical);
}
