using System.Diagnostics;
using System.IO;
using WinKit.Core;

namespace WinKit.Services;

public sealed class WindowsUpdateInfo
{
    public string Title { get; init; } = "";
    public string Kb { get; init; } = "";
    public string SizeText { get; init; } = "";
    public string SeverityText { get; init; } = "";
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
/// Windows 更新管理：只读列出最近补丁/待安装更新、暂停与恢复、清理下载缓存、重启更新服务。
/// 全部走系统接口（Microsoft.Update.Session + USO 注册表 + net/wuauserv），不下载第三方补丁。
/// </summary>
public sealed class WindowsUpdateService
{
    private const string UsoKey = @"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings";
    private const string UsoKeyHkcu = @"Software\Microsoft\WindowsUpdate\UX\Settings";
    private const string WuPolicyKey = @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate";
    private const string WuKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update";
    private const string DownloadFolder = @"C:\Windows\SoftwareDistribution\Download";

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
    public (List<WindowsUpdateInfo> Installed, string? Error) LoadInstalled(int take = 40)
    {
        var fromRegistry = LoadInstalledFromRegistry(take);
        if (fromRegistry.Count > 0) return (fromRegistry, null);

        return LoadInstalledFromCom(take);
    }

    private static List<WindowsUpdateInfo> LoadInstalledFromRegistry(int take)
    {
        var list = new List<WindowsUpdateInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Win11 的补丁登记在 CBS 包仓库里（Uninstall 里通常已经没有 KB 条目）
        const string cbs = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\Packages";
        foreach (var sub in Reg.SubKeyNames(RegPath.Hklm(cbs)))
        {
            var match = System.Text.RegularExpressions.Regex.Match(sub, @"KB\d{6,8}");
            if (!match.Success) continue;
            if (!seen.Add(match.Value)) continue;

            var path = RegPath.Hklm($@"{cbs}\{sub}");
            var state = Reg.GetInt(path, "CurrentState") ?? 0;

            // 0x70 = 已安装；其它状态（已取代/暂存）不列
            if ((state & 0x70) != 0x70) continue;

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

            // 只查本地已装历史，IsInstalled=1 是完全离线的查询
            result = ((dynamic)searcher!).Search("IsInstalled=1 and IsHidden=0");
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
        if (!Directory.Exists(DownloadFolder))
            return (0, 0, "无法访问更新下载缓存目录，未执行清理");

        return CleanCacheCore(
            () => QueryServiceStatus("wuauserv"),
            verb => RunService("wuauserv", verb),
            expected => WaitForServiceStatus("wuauserv", expected),
            () => new DirectoryInfo(DownloadFolder).EnumerateFiles("*", SearchOption.AllDirectories),
            progress);
    }

    // 将系统边界作为委托传入，fixture 可验证失败与恢复路径而不接触真实服务。
    private static (long Freed, int Count, string? Error) CleanCacheCore(
        Func<string> queryStatus,
        Func<string, (bool Ok, string Message)> changeService,
        Func<string, bool> waitForStatus,
        Func<IEnumerable<FileInfo>> enumerateFiles,
        Action<string>? progress)
    {
        long freed = 0;
        var count = 0;
        var failedCount = 0;
        var failedFiles = new List<string>();
        var errors = new List<string>();
        var wasRunning = false;
        var stopRequested = false;

        try
        {
            var initialState = queryStatus();
            if (initialState is not ("RUNNING" or "STOPPED"))
            {
                errors.Add("无法确认 Windows 更新服务原状态，未执行清理；请稍后刷新后重试");
            }
            else
            {
                wasRunning = initialState == "RUNNING";
                var canDelete = true;
                if (wasRunning)
                {
                    progress?.Invoke("停止 Windows 更新服务…");
                    stopRequested = true;
                    var (ok, message) = changeService("stop");
                    if (!ok)
                    {
                        errors.Add($"停止 Windows 更新服务失败，未删除缓存：{message}");
                        canDelete = false;
                    }
                    else if (!waitForStatus("STOPPED"))
                    {
                        errors.Add("未能确认 Windows 更新服务已停止，未删除缓存；请稍后重试");
                        canDelete = false;
                    }
                }

                if (canDelete)
                {
                    progress?.Invoke("正在清理更新下载缓存…");
                    foreach (var file in enumerateFiles())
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
                            failedCount++;
                            if (failedFiles.Count < 3) failedFiles.Add($"{file.Name}：{ex.Message}");
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            errors.Add($"缓存清理未完成：{ex.Message}");
        }
        finally
        {
            // 原先停止的服务必须保持停止；恢复失败也属于本次结果的一部分。
            if (wasRunning && stopRequested)
            {
                try
                {
                    if (queryStatus() != "RUNNING")
                    {
                        try { progress?.Invoke("恢复 Windows 更新服务原运行状态…"); }
                        catch (Exception ex) { errors.Add($"报告恢复进度失败：{ex.Message}"); }
                        var (ok, message) = changeService("start");
                        if (!ok) errors.Add($"恢复 Windows 更新服务失败：{message}；请在系统服务中检查 wuauserv");
                        else if (!waitForStatus("RUNNING"))
                            errors.Add("未能确认 Windows 更新服务已恢复运行，请在系统服务中检查 wuauserv");
                    }
                }
                catch (Exception ex)
                {
                    errors.Add($"恢复 Windows 更新服务失败：{ex.Message}；请在系统服务中检查 wuauserv");
                }
            }
        }

        if (failedCount > 0)
            errors.Add($"有 {failedCount} 个缓存文件未删除（可能被占用或无权限）：{string.Join("；", failedFiles)}");
        return (freed, count, errors.Count == 0 ? null : string.Join("\n", errors));
    }

    private static bool WaitForServiceStatus(string name, string expected)
    {
        var timer = Stopwatch.StartNew();
        do
        {
            if (QueryServiceStatus(name) == expected) return true;
            Thread.Sleep(200);
        } while (timer.Elapsed < TimeSpan.FromSeconds(15));
        return false;
    }

    /// <summary>解析 sc query 的 STATE 行，返回 RUNNING / STOPPED / START_PENDING 等；查不到返回空串。</summary>
    private static string QueryServiceStatus(string name)
    {
        try
        {
            var (code, output, _) = AppManagerService
                .RunProcessAsync("sc.exe", $"query \"{name}\"", TimeSpan.FromSeconds(10), AppManagerService.GetOemEncoding())
                .GetAwaiter()
                .GetResult();
            if (code != 0) return "";

            foreach (var line in output.Split('\n'))
            {
                var trimmed = line.Trim();
                if (!trimmed.StartsWith("STATE", StringComparison.OrdinalIgnoreCase)) continue;

                var idx = trimmed.IndexOf(':');
                if (idx < 0) continue;

                var parts = trimmed[(idx + 1)..].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2) return parts[1].ToUpperInvariant();
            }
        }
        catch (Exception)
        {
            // 查询失败按未知处理
        }

        return "";
    }

    public (bool Ok, string Message) RunService(string name, string verb)
    {
        // 走统一的 RunProcessAsync：OEM 代码页解码、超时杀掉进程、避免
        // ReadToEnd 阻塞在 WaitForExit 之后这些细节它都已经处理好了。
        var (code, output, err) = AppManagerService
            .RunProcessAsync("sc.exe", $"{verb} \"{name}\"", TimeSpan.FromSeconds(15), AppManagerService.GetOemEncoding())
            .GetAwaiter()
            .GetResult();

        if (code == 0) return (true, $"已{(verb == "stop" ? "停止" : "启动")} {name}");

        var message = string.IsNullOrWhiteSpace(output) ? err : output;
        return (false, string.IsNullOrWhiteSpace(message) ? $"sc.exe 退出码 {code}" : message.Trim());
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
