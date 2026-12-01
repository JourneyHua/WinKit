using System.Diagnostics;
using System.IO;
using WinKit.Core;

namespace WinKit.Services;

internal sealed record InstalledUpdateReadResult(List<WindowsUpdateInfo> Installed, string? Error);

public sealed class WindowsUpdateInfo
{
    public string Title { get; init; } = "";
    public string Kb { get; init; } = "";
    public string SizeText { get; init; } = "";
    public string CategoryText { get; init; } = "";
    public bool IsInstalled { get; init; }
    public DateTime? InstalledOn { get; init; }
    public string InstalledText => InstalledOn is null ? "" : InstalledOn.Value.ToString("yyyy-MM-dd");
}

public sealed class WindowsUpdateState
{
    public bool PauseSupported { get; init; }
    public DateTime? PausedUntil { get; init; }
    public bool PauseStateKnown { get; init; }
    public string PausedText => !PauseStateKnown ? "暂停状态未知"
        : PausedUntil is null ? "未暂停" : $"暂停至 {PausedUntil.Value:yyyy-MM-dd}";
    public string UpdateCachePath { get; init; } = "";
    public long UpdateCacheBytes { get; init; }
    public bool CacheSizeKnown { get; init; }
    public string UpdateCacheText => CacheSizeKnown ? ThisPcService.FormatSize(UpdateCacheBytes) : "大小未知";
    public string ServiceStateText { get; init; } = "";
    public bool ServiceRunning { get; init; }
    public bool ServiceStateKnown { get; init; }
    public string Note { get; init; } = "";
}

/// <summary>
/// Windows 更新管理：只读列出已安装补丁、暂停与恢复、清理下载缓存、重启更新服务。
/// 全部走系统接口（CBS/Uninstall 注册表，读不到时离线查询 Microsoft.Update.Session；USO 注册表；sc.exe 控制 wuauserv），不下载第三方补丁。
/// </summary>
public sealed class WindowsUpdateService
{
    private const string UsoKey = @"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings";
    private const string UsoKeyHkcu = @"Software\Microsoft\WindowsUpdate\UX\Settings";
    private const string WuPolicyKey = @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate";
    internal static string DownloadFolder { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SoftwareDistribution", "Download");

    private readonly ChangeJournal _journal;

    public WindowsUpdateService(ChangeJournal journal) => _journal = journal;

    public WindowsUpdateState LoadState()
    {
        var notes = new List<string>();
        DateTime? pausedUntil = null;
        var pauseStateKnown = false;
        try
        {
            var (key, status) = Reg.TryOpen(RegPath.Hklm(UsoKey), false);
            using (key)
            {
                if (status != Reg.OpenStatus.Denied)
                {
                    var expiry = key?.GetValue("PauseUpdatesExpiryTime")?.ToString();
                    if (string.IsNullOrWhiteSpace(expiry)) pauseStateKnown = true;
                    else if (DateTime.TryParse(expiry, out var parsed))
                    {
                        pauseStateKnown = true;
                        if (parsed > DateTime.Now) pausedUntil = parsed;
                    }
                }
            }
        }
        catch (Exception) { }
        if (!pauseStateKnown) notes.Add("无法读取暂停状态，请刷新或打开 Windows 更新设置确认");

        var cacheBytes = 0L;
        var cacheSizeKnown = false;
        try
        {
            var directory = new DirectoryInfo(DownloadFolder);
            _ = directory.Attributes; // Exists 会把拒绝访问当成目录不存在。
            foreach (var file in directory.EnumerateFiles("*", SearchOption.AllDirectories))
                cacheBytes += file.Length;
            cacheSizeKnown = true;
        }
        catch (DirectoryNotFoundException) { cacheSizeKnown = true; }
        catch (FileNotFoundException) { }
        catch (Exception) { }
        if (!cacheSizeKnown) notes.Add("下载缓存大小未能完整读取，不能按 0 处理");

        // wuauserv 由 svchost 托管，必须查询服务，而不是查询同名进程。
        var serviceStatus = QueryServiceStatus("wuauserv");
        var serviceStateKnown = serviceStatus is "RUNNING" or "STOPPED";
        var running = serviceStatus == "RUNNING";
        if (!serviceStateKnown) notes.Add("更新服务状态未知或正在切换，请稍后刷新");
        else if (!running) notes.Add("wuauserv 未运行，检查更新时会由系统按需拉起");

        var serviceText = "未知";
        try
        {
            using var key = Reg.Open(RegPath.Hklm(@"SYSTEM\CurrentControlSet\Services\wuauserv"), false);
            var start = key?.GetValue("Start") is int s ? s : -1;
            serviceText = start switch
            {
                0 => "引导启动",
                1 => "系统启动",
                2 => "自动（触发式）",
                3 => "手动",
                4 => "已禁用",
                _ => "未知"
            };
        }
        catch (Exception) { }

        return new WindowsUpdateState
        {
            PauseSupported = Reg.Exists(RegPath.Hklm(UsoKey)) || Reg.Exists(RegPath.Hkcu(UsoKeyHkcu)),
            PausedUntil = pausedUntil,
            PauseStateKnown = pauseStateKnown,
            UpdateCachePath = DownloadFolder,
            UpdateCacheBytes = cacheBytes,
            CacheSizeKnown = cacheSizeKnown,
            ServiceStateText = serviceText,
            ServiceRunning = running,
            ServiceStateKnown = serviceStateKnown,
            Note = string.Join("；", notes)
        };
    }

    /// <summary>
    /// 列出已安装的补丁。优先读本地卸载登记项（快、不需要提权），
    /// 读不到时再退回 Microsoft.Update.Session（慢，且非管理员会拒绝访问）。
    /// </summary>
    public async Task<(List<WindowsUpdateInfo> Installed, string? Error)> LoadInstalledAsync(int take = 40,
        CancellationToken cancellationToken = default)
    {
        if (take < 1 || take > 200) throw new ArgumentOutOfRangeException(nameof(take), "已安装历史条数必须在 1 到 200 之间");
        try
        {
            var result = await ReportCollectionWorker.ReadAsync<InstalledUpdateReadResult>("update-history",
                TimeSpan.FromSeconds(8), cancellationToken).ConfigureAwait(false);
            return (result.Installed.Take(take).ToList(), result.Error);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) { return (new List<WindowsUpdateInfo>(), $"本地已安装历史未能完成：{ex.Message}"); }
    }

    internal static InstalledUpdateReadResult ReadInstalledInWorker()
    {
        var fromRegistry = LoadInstalledFromRegistry(200);
        if (fromRegistry.Count > 0) return new(fromRegistry, null);
        var (installed, error) = LoadInstalledFromCom(200);
        return new(installed, error);
    }

    private static List<WindowsUpdateInfo> LoadInstalledFromRegistry(int take)
    {
        var list = new List<WindowsUpdateInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Win11 的补丁登记在 CBS 包仓库里（Uninstall 里通常已经没有 KB 条目）
        const string cbs = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\Packages";
        foreach (var sub in Reg.SubKeyNames(RegPath.Hklm(cbs)))
        {
            var path = RegPath.Hklm($@"{cbs}\{sub}");
            var state = Reg.GetInt(path, "CurrentState") ?? 0;
            // 只读取当前已安装包，不从已取代/暂存包的位置带回旧 KB。
            if (state != 0x70) continue;
            var match = System.Text.RegularExpressions.Regex.Match(sub, @"KB\d{6,8}", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (!match.Success && sub.StartsWith("Package_for_RollupFix~", StringComparison.OrdinalIgnoreCase))
                match = System.Text.RegularExpressions.Regex.Match(Reg.GetString(path, "InstallLocation") ?? "", @"KB\d{6,8}", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (!match.Success) continue;
            if (!seen.Add(match.Value)) continue;

            DateTime? installed = null;
            var high = Reg.GetInt(path, "InstallTimeHigh");
            var low = Reg.GetInt(path, "InstallTimeLow");
            if (high is not null && low is not null)
            {
                try
                {
                    var fileTime = ((long)(uint)high.Value << 32) | (uint)low.Value;
                    if (fileTime > 0) installed = DateTime.FromFileTime(fileTime);
                }
                catch (Exception)
                {
                    // 时间戳异常时留空
                }
            }

            var releaseType = Reg.GetString(path, "ReleaseType") ?? "";

            list.Add(new WindowsUpdateInfo
            {
                Title = $"{match.Value} 系统更新包",
                Kb = match.Value,
                CategoryText = string.IsNullOrWhiteSpace(releaseType) ? "已安装补丁" : releaseType,
                IsInstalled = true,
                InstalledOn = installed
            });
        }

        // 兜底：老式 Uninstall 登记项
        foreach (var (hive, root) in new[]
                 {
                     (HiveKind.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
                     (HiveKind.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall")
                 })
        {
            foreach (var sub in Reg.SubKeyNames(RegPath.Of(hive, root)))
            {
                var path = RegPath.Of(hive, $@"{root}\{sub}");
                var name = Reg.GetString(path, "DisplayName");
                if (string.IsNullOrWhiteSpace(name)) continue;

                var kbMatch = System.Text.RegularExpressions.Regex.Match(name!, @"KB\d{6,8}");
                var looksLikePatch = kbMatch.Success
                                     || name!.Contains("Update for", StringComparison.OrdinalIgnoreCase)
                                     || name.Contains("Hotfix", StringComparison.OrdinalIgnoreCase)
                                     || name.Contains("Security Update", StringComparison.OrdinalIgnoreCase);
                if (!looksLikePatch) continue;
                if (!seen.Add(kbMatch.Success ? kbMatch.Value : name!)) continue;

                DateTime? installed = null;
                var raw = Reg.GetString(path, "InstallDate");
                if (raw is { Length: 8 } && DateTime.TryParseExact(raw, "yyyyMMdd", null,
                        System.Globalization.DateTimeStyles.None, out var parsed))
                    installed = parsed;

                list.Add(new WindowsUpdateInfo
                {
                    Title = name!,
                    Kb = kbMatch.Success ? kbMatch.Value : "",
                    CategoryText = "已安装补丁",
                    IsInstalled = true,
                    InstalledOn = installed
                });
            }
        }

        return list
            .OrderByDescending(i => i.InstalledOn ?? DateTime.MinValue)
            .ThenBy(i => i.Title, StringComparer.CurrentCulture)
            .Take(take)
            .ToList();
    }

    private static (List<WindowsUpdateInfo> Installed, string? Error) LoadInstalledFromCom(int take)
    {
        var list = new List<WindowsUpdateInfo>();
        object? session = null;
        object? searcher = null;
        object? result = null;
        object? updates = null;

        try
        {
            var type = Type.GetTypeFromProgID("Microsoft.Update.Session");
            if (type is null) return (list, "系统未提供 Microsoft.Update.Session 接口");

            session = Activator.CreateInstance(type);
            if (session is null) return (list, "无法创建 Microsoft.Update.Session");

            searcher = ((dynamic)session).CreateUpdateSearcher();

            result = SearchInstalledOffline(searcher!);
            updates = ((dynamic)result).Updates;

            var updateCollection = (dynamic)updates!;
            var count = (int)updateCollection.Count;
            for (var i = 0; i < count && i < take * 4; i++)
            {
                dynamic update = updateCollection.Item(i);
                string title;
                try { title = (string)update.Title; } catch (Exception) { continue; }
                if (string.IsNullOrWhiteSpace(title)) continue;

                var category = "";
                try
                {
                    var cats = update.Categories;
                    var catCount = (int)cats.Count;
                    var names = new List<string>();
                    for (var c = 0; c < catCount; c++) names.Add((string)cats.Item(c).Name);
                    category = string.Join(" / ", names);
                }
                catch (Exception)
                {
                    // 忽略
                }

                DateTime? installedOn = null;
                try
                {
                    var raw = update.LastDeploymentChangeTime;
                    if (raw is DateTime dt) installedOn = dt;
                }
                catch (Exception)
                {
                    // 忽略
                }

                var kb = "";
                try
                {
                    dynamic kbs = update.KBArticleIDs;
                    var kbCount = (int)kbs.Count;
                    var ids = new List<string>();
                    for (var k = 0; k < kbCount; k++) ids.Add("KB" + kbs.Item(k));
                    kb = string.Join(", ", ids);
                }
                catch (Exception)
                {
                    // 忽略
                }

                long size = 0;
                try { size = Convert.ToInt64(update.MaxDownloadSize); } catch (Exception) { }

                list.Add(new WindowsUpdateInfo
                {
                    Title = title,
                    Kb = kb,
                    SizeText = size > 0 ? ThisPcService.FormatSize(size) : "",
                    CategoryText = category,
                    IsInstalled = true,
                    InstalledOn = installedOn
                });

                if (list.Count >= take) break;
            }
        }
        catch (Exception ex)
        {
            return (list, ex.Message);
        }
        finally
        {
            // 每个 RCW 都要显式释放，否则每次刷新都会给 wuauserv 侧留一整套会话
            ReleaseCom(updates);
            ReleaseCom(result);
            ReleaseCom(searcher);
            ReleaseCom(session);
        }

        return (list.OrderByDescending(i => i.InstalledOn ?? DateTime.MinValue).ToList(), null);
    }

    internal static object SearchInstalledOffline(object searcher)
    {
        dynamic offline = searcher;
        // 已安装筛选不控制联网；必须先明确禁用 Online，并确认属性被接受。
        offline.Online = false;
        if ((bool)offline.Online) throw new InvalidOperationException("Windows 更新搜索器未接受离线模式");
        return offline.Search("IsInstalled=1 and IsHidden=0");
    }

    private static void ReleaseCom(object? comObject)
    {
        if (comObject is null) return;
        try
        {
            if (System.Runtime.InteropServices.Marshal.IsComObject(comObject))
                System.Runtime.InteropServices.Marshal.FinalReleaseComObject(comObject);
        }
        catch (Exception)
        {
            // 释放失败不影响已取到的数据
        }
    }

    /// <summary>暂停更新（系统允许上限 35 天，这里按 7 / 14 / 35 天三档）。</summary>
    public void Pause(int days)
    {
        // USO 的这两个值都是 UTC；用 DateTime.Now 再拼字面量 'Z' 会把时区偏移吞掉，
        // 在 UTC+8 上等于把“现在”声明成 8 小时之前，暂停窗口整体偏移。
        var nowUtc = DateTime.UtcNow;
        var untilUtc = nowUtc.AddDays(days);

        _journal.Record($"暂停 Windows 更新 {days} 天", new[]
        {
            (HiveKind.LocalMachine, UsoKey)
        }, () =>
        {
            Reg.SetString(RegPath.Hklm(UsoKey), "PauseUpdatesStartTime",
                nowUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture));
            Reg.SetString(RegPath.Hklm(UsoKey), "PauseUpdatesExpiryTime",
                untilUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture));
        });
    }

    public void Resume()
    {
        _journal.Record("恢复 Windows 更新", new[]
        {
            (HiveKind.LocalMachine, UsoKey)
        }, () =>
        {
            Reg.DeleteValue(RegPath.Hklm(UsoKey), "PauseUpdatesStartTime");
            Reg.DeleteValue(RegPath.Hklm(UsoKey), "PauseUpdatesExpiryTime");
        });
    }

    /// <summary>清理下载缓存；Error 非空表示未完成或部分完成，包含恢复服务失败。</summary>
    public (long Freed, int Count, string? Error) CleanCache(Action<string>? progress = null)
    {
        try
        {
            using var entries = Directory.EnumerateFileSystemEntries(DownloadFolder).GetEnumerator();
            _ = entries.MoveNext();
        }
        catch (DirectoryNotFoundException) { return (0, 0, null); }
        catch (FileNotFoundException) { return (0, 0, null); }
        catch (Exception ex) { return (0, 0, $"无法访问更新下载缓存目录，未执行清理：{ex.Message}"); }

        return CleanCacheCore(() => QueryServiceStatus("wuauserv"),
            verb => RunService("wuauserv", verb), CleanDownloadFiles, progress);
    }

    // 状态转换与文件操作分离，回归检查可注入模拟行为，不接触系统服务或更新目录。
    internal static (long Freed, int Count, string? Error) CleanCacheCore(
        Func<string> queryState, Func<string, (bool Ok, string Message)> runService,
        Func<(long Freed, int Count, string? Error)> cleanFiles, Action<string>? progress = null)
    {
        var initialState = queryState();
        if (initialState is not ("RUNNING" or "STOPPED"))
            return (0, 0, "无法确认 Windows 更新服务的稳定状态，未清理缓存；请稍后重试");

        var restoreRunning = initialState == "RUNNING";
        (long Freed, int Count, string? Error) result = (0, 0, null);
        try
        {
            var canClean = true;
            if (restoreRunning)
            {
                Notify("停止 Windows 更新服务…");
                var stop = runService("stop");
                if (!stop.Ok)
                {
                    result.Error = $"停止更新服务失败，未清理缓存：{stop.Message}";
                    canClean = false;
                }
            }

            if (canClean && queryState() != "STOPPED")
            {
                result.Error = "未确认 Windows 更新服务已停止，未清理缓存";
                canClean = false;
            }
            if (canClean) result = cleanFiles();
        }
        catch (Exception ex)
        {
            result.Error = ex.Message;
        }
        finally
        {
            if (restoreRunning)
            {
                Notify("恢复 Windows 更新服务…");
                try
                {
                    var start = runService("start");
                    if (!start.Ok) AppendError($"恢复更新服务失败：{start.Message}");
                    else if (queryState() != "RUNNING")
                        AppendError("未确认 Windows 更新服务已恢复运行，请在系统服务中检查 wuauserv");
                }
                catch (Exception ex) { AppendError($"恢复更新服务失败：{ex.Message}"); }
            }
        }
        return result;

        void AppendError(string error) => result.Error = string.IsNullOrEmpty(result.Error) ? error : $"{result.Error}；{error}";
        void Notify(string message)
        {
            // 状态显示回调失败不能中断服务恢复。
            try { progress?.Invoke(message); } catch (Exception) { }
        }
    }

    private static (long Freed, int Count, string? Error) CleanDownloadFiles()
    {
        long freed = 0;
        var count = 0;
        var failed = 0;
        var failedFiles = new List<string>();
        string? error = null;
        try
        {
            foreach (var file in new DirectoryInfo(DownloadFolder).EnumerateFiles("*", SearchOption.AllDirectories))
            {
                try
                {
                    var size = file.Length;
                    file.Delete();
                    freed += size;
                    count++;
                }
                catch (Exception ex)
                {
                    failed++;
                    if (failedFiles.Count < 3) failedFiles.Add($"{file.Name}：{ex.Message}");
                }
            }
        }
        catch (Exception ex) { error = ex.Message; }
        if (failed > 0) error = $"{failed} 个文件被占用或无法删除：{string.Join("；", failedFiles)}" + (error is null ? "" : $"；{error}");
        return (freed, count, error);
    }

    /// <summary>解析 sc query 的 STATE 行，返回 RUNNING / STOPPED / START_PENDING 等；查不到返回空串。</summary>
    private static string QueryServiceStatus(string name)
    {
        try
        {
            var (code, output, _) = AppManagerService
                .RunProcessAsync(Path.Combine(Environment.SystemDirectory, "sc.exe"), $"query \"{name}\"", TimeSpan.FromSeconds(2), AppManagerService.GetOemEncoding())
                .GetAwaiter()
                .GetResult();
            var states = StartupServiceManager.ParseServiceStates(code, output);
            return states?.GetValueOrDefault(name) switch
            {
                ServiceRunState.Running => "RUNNING",
                ServiceRunState.Stopped => "STOPPED",
                _ => ""
            };
        }
        catch (Exception)
        {
            // 查询失败按未知处理
        }

        return "";
    }

    public (bool Ok, string Message) RunService(string name, string verb)
    {
        if (verb is not ("stop" or "start")) return (false, "不支持的服务操作");
        if (string.IsNullOrWhiteSpace(name) || name.Any(c => c == '"' || char.IsControl(c))) return (false, "服务名称无效");
        var targetState = verb == "stop" ? "STOPPED" : "RUNNING";
        var targetText = verb == "stop" ? "已停止" : "运行中";
        if (QueryServiceStatus(name) == targetState) return (true, $"{name} 当前{targetText}");

        var (code, output, err) = AppManagerService
            .RunProcessAsync(Path.Combine(Environment.SystemDirectory, "sc.exe"), $"{verb} \"{name}\"", TimeSpan.FromSeconds(15), AppManagerService.GetOemEncoding())
            .GetAwaiter()
            .GetResult();

        if (code != 0)
        {
            if (QueryServiceStatus(name) == targetState) return (true, $"{name} 当前{targetText}");
            var message = string.IsNullOrWhiteSpace(output) ? err : output;
            return (false, string.IsNullOrWhiteSpace(message) ? $"sc.exe 退出码 {code}" : message.Trim());
        }

        // sc.exe 成功只表示请求已接受，不能把 STOP_PENDING / START_PENDING 当成完成。
        var clock = Stopwatch.StartNew();
        do
        {
            if (QueryServiceStatus(name) == targetState)
                return (true, $"已{(verb == "stop" ? "停止" : "启动")} {name}");
            Thread.Sleep(250);
        } while (clock.Elapsed < TimeSpan.FromSeconds(15));
        return (false, $"{name} 操作已请求，但在超时前未确认达到“{targetText}”状态");
    }

    /// <summary>是否存在被策略托管的更新配置（企业环境会覆盖暂停开关）。</summary>
    public string? PolicyNote()
    {
        if (Reg.Exists(RegPath.Hklm(WuPolicyKey)))
            return "检测到组策略配置（SOFTWARE\\Policies\\Microsoft\\Windows\\WindowsUpdate），部分开关可能被策略接管";
        return null;
    }

    public bool PendingReboot()
        => Reg.Exists(RegPath.Hklm(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired"))
           || Reg.Exists(RegPath.Hklm(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending"));
}
