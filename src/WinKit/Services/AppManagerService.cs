using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using WinKit.Core;

namespace WinKit.Services;

public enum AppSourceKind
{
    Desktop,
    Store,
    Scoop
}

public sealed class InstalledAppItem : ObservableObject
{
    private string _version = "";
    private string _latestVersion = "";
    private string _wingetId = "";

    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Publisher { get; init; } = "";
    public AppSourceKind Kind { get; init; }
    public string InstallLocation { get; init; } = "";
    public string UninstallString { get; init; } = "";
    public string PackageFullName { get; init; } = "";
    public string RegistryPath { get; init; } = "";
    public HiveKind Hive { get; init; }
    public string SubKey { get; init; } = "";
    public long SizeBytes { get; init; }
    public string SizeText { get; init; } = "—";
    public string InstallDate { get; init; } = "";

    public string InstallDateFormatted =>
        InstallDate.Length == 8 && InstallDate.All(char.IsDigit)
            ? $"{InstallDate[..4]}-{InstallDate[4..6]}-{InstallDate[6..8]}"
            : string.IsNullOrWhiteSpace(InstallDate) ? "—" : InstallDate;

    public string KindText => Kind switch
    {
        AppSourceKind.Desktop => "桌面软件",
        AppSourceKind.Store => "商店/打包",
        AppSourceKind.Scoop => "Scoop 包",
        _ => "未知"
    };

    /// <summary>Scoop 包名（scoop update/uninstall 用），非 Scoop 应用为空。</summary>
    public string ScoopName { get; init; } = "";
    public bool ScoopIsGlobal { get; init; }
    public string ScoopRoot { get; init; } = "";

    public string Version
    {
        get => _version;
        set
        {
            if (Set(ref _version, value)) OnPropertyChanged(nameof(VersionText));
        }
    }

    public string LatestVersion
    {
        get => _latestVersion;
        set
        {
            if (Set(ref _latestVersion, value))
            {
                OnPropertyChanged(nameof(HasUpdate));
                OnPropertyChanged(nameof(VersionText));
                OnPropertyChanged(nameof(StatusText));
            }
        }
    }

    public string WingetId
    {
        get => _wingetId;
        set => Set(ref _wingetId, value);
    }

    public bool HasUpdate => !string.IsNullOrWhiteSpace(_latestVersion);

    public bool HasLocation => !string.IsNullOrWhiteSpace(InstallLocation) && Directory.Exists(InstallLocation);

    public string VersionText => HasUpdate
        ? $"{(string.IsNullOrWhiteSpace(_version) ? "未知" : _version)} → {_latestVersion}"
        : string.IsNullOrWhiteSpace(_version) ? "—" : _version;

    public string StatusText => HasUpdate ? "可更新" : "已安装";

    public string CopyablePath => !string.IsNullOrWhiteSpace(InstallLocation)
        ? InstallLocation
        : !string.IsNullOrWhiteSpace(RegistryPath)
            ? RegistryPath
            : PackageFullName;

    public string SearchBlob =>
        $"{Name} {Publisher} {Version} {InstallLocation} {PackageFullName} {WingetId}".ToLowerInvariant();
}

public sealed class WingetUpgradeEntry
{
    public string Name { get; init; } = "";
    public string Id { get; init; } = "";
    public string CurrentVersion { get; init; } = "";
    public string AvailableVersion { get; init; } = "";
}

public sealed class AppResidualReport
{
    public string AppName { get; init; } = "";
    public string InstallLocation { get; init; } = "";
    public bool FolderStillExists { get; init; }
    public List<(HiveKind Hive, string SubKey, string Description)> RegistryResiduals { get; init; } = new();

    internal Dictionary<(HiveKind Hive, string SubKey), AppResidualEvidence> RemovalEvidence { get; init; } = new();

    public bool HasAny => FolderStillExists || RegistryResiduals.Count > 0;
}

internal sealed record AppResidualEvidence(string Fingerprint, string ValueName, string SourceValue, bool IsModule);

internal delegate Task<(int ExitCode, string StdOut, string? StdErr)> PackageCommandRunner(
    string executable, IReadOnlyList<string> arguments, TimeSpan timeout);

public sealed class AppManagerService
{
    private static readonly string[] InfraMarkers =
    {
        "WinAppRuntime", "DDLM", "VCLibs", "UI.Xaml", "NET.Native",
        "WindowsAppRuntime", "WinUI", "DesktopAppRuntime", "DirectXRuntime",
        "Advertising.Xaml", "Services.Store.Engagement", "StorePurchaseApp"
    };

    private static readonly string[] SystemPackagePrefixes =
    {
        "MicrosoftWindows.", "Microsoft.Windows.", "Microsoft.UI.",
        "Microsoft.NET.", "Microsoft.VCLibs", "Windows.CBSPreview",
        "Microsoft.AAD.", "Microsoft.AccountsControl", "Microsoft.AsyncTextService",
        "Microsoft.BioEnrollment", "Microsoft.CredDialogHost", "Microsoft.ECApp",
        "Microsoft.LockApp", "Microsoft.Win32WebViewHost", "Microsoft.XboxGameCallableUI"
    };

    private readonly ChangeJournal _journal;
    private static readonly RegistryCleanupSafety CleanupSafety = new();
    private readonly InstalledSoftwareSnapshotCache _snapshot;
    private readonly bool _refreshSnapshotOnRead;
    private readonly Func<List<ScoopPackage>> _readScoopPackages;
    private readonly PackageCommandRunner _runPackage;

    public AppManagerService(ChangeJournal journal) : this(journal, new InstalledSoftwareSnapshotCache())
        => _refreshSnapshotOnRead = true;

    public AppManagerService(ChangeJournal journal, InstalledSoftwareSnapshotCache snapshot)
        : this(journal, snapshot, () => new ScoopService().Load()) { }

    internal AppManagerService(ChangeJournal journal, InstalledSoftwareSnapshotCache snapshot,
        Func<List<ScoopPackage>> readScoopPackages, PackageCommandRunner? runPackage = null)
    {
        _journal = journal;
        _snapshot = snapshot;
        _readScoopPackages = readScoopPackages;
        _runPackage = runPackage ?? ((exe, args, timeout) => RunProcessAsync(exe, args, timeout));
    }

    public List<InstalledAppItem> LoadAll()
    {
        if (_refreshSnapshotOnRead) _snapshot.Invalidate();
        var list = new List<InstalledAppItem>();
        var seenDesktop = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in _snapshot.GetUninstallEntries())
        {
            if (string.IsNullOrWhiteSpace(entry.UninstallString) || entry.IsSystemComponent
                || !string.IsNullOrWhiteSpace(entry.ParentKeyName)) continue;
            if (!seenDesktop.Add($"{entry.Name}|{entry.Version}")) continue;

            var location = entry.InstallLocation;
            if (string.IsNullOrWhiteSpace(location))
            {
                var exe = ContextMenuService.ExtractExecutable(entry.UninstallString);
                if (!string.IsNullOrWhiteSpace(exe) && !exe.EndsWith("msiexec.exe", StringComparison.OrdinalIgnoreCase))
                {
                    try { location = Path.GetDirectoryName(exe) ?? ""; }
                    catch (Exception) { location = ""; }
                }
            }
            var path = RegPath.Of(entry.Hive, entry.SubKey);
            list.Add(new InstalledAppItem
            {
                Id = $"desktop:{entry.Hive}:{entry.SubKey}",
                Name = entry.Name,
                Publisher = string.IsNullOrWhiteSpace(entry.Publisher) ? "未知" : entry.Publisher,
                Version = entry.Version,
                Kind = AppSourceKind.Desktop,
                InstallLocation = location,
                UninstallString = entry.UninstallString,
                RegistryPath = path.FullPath,
                Hive = entry.Hive,
                SubKey = entry.SubKey,
                SizeBytes = entry.SizeBytes,
                SizeText = entry.SizeBytes > 0 ? ThisPcService.FormatSize(entry.SizeBytes) : "—",
                InstallDate = entry.InstallDate
            });
        }

        // 保留应用列表原来的筛选；同一份原始快照仍可供运行库和工具库使用。
        var seenNames = new HashSet<string>(list.Select(app => app.Name), StringComparer.OrdinalIgnoreCase);
        foreach (var package in _snapshot.GetStorePackages())
        {
            var pkg = package.PackageFullName;
            if (IsSystemOrInfraPackage(pkg)) continue;
            var parts = pkg.Split('_');
            var familyPrefix = parts.Length > 0 ? parts[0] : pkg;
            var version = parts.Length > 1 ? parts[1] : "";
            var rawDisplay = package.DisplayName;
            var display = Native.ResolveIndirectString(rawDisplay);
            if (string.IsNullOrWhiteSpace(display))
            {
                display = !string.IsNullOrWhiteSpace(rawDisplay)
                          && !rawDisplay.StartsWith('@')
                          && !rawDisplay.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase)
                    ? rawDisplay.Trim()
                    : HumanizePackageName(familyPrefix);
            }
            if (string.IsNullOrWhiteSpace(display)
                || !seenNames.Add(display)) continue;
            var pkgPath = RegPath.Of(package.Hive, package.SubKey);
            list.Add(new InstalledAppItem
            {
                Id = $"store:{pkg}",
                Name = display,
                Publisher = GuessStorePublisher(familyPrefix),
                Version = version,
                Kind = AppSourceKind.Store,
                InstallLocation = package.InstallLocation,
                PackageFullName = pkg,
                RegistryPath = pkgPath.FullPath,
                Hive = package.Hive,
                SubKey = package.SubKey,
                SizeText = "打包应用"
            });
        }

        // Scoop 包：直接读本地目录，已装版本 vs 本地 bucket 清单（离线，不跑 scoop 命令）
        try
        {
            foreach (var pkg in _readScoopPackages())
            {
                list.Add(new InstalledAppItem
                {
                    Id = $"scoop:{pkg.Root}:{pkg.IsGlobal}:{pkg.Name}",
                    Name = pkg.Name,
                    Publisher = pkg.Bucket,
                    Version = pkg.Version,
                    LatestVersion = pkg.HasUpdate ? pkg.LatestVersion : "",
                    Kind = AppSourceKind.Scoop,
                    ScoopName = pkg.Name,
                    ScoopIsGlobal = pkg.IsGlobal,
                    ScoopRoot = pkg.Root,
                    InstallLocation = pkg.InstallPath,
                    SizeText = "Scoop 包"
                });
            }
        }
        catch (Exception)
        {
            // Scoop 未安装或目录异常时不影响其它来源
        }

        return list
            .OrderBy(a => a.Kind == AppSourceKind.Desktop ? 0 : a.Kind == AppSourceKind.Scoop ? 1 : 2)
            .ThenBy(a => a.Name, StringComparer.CurrentCulture)
            .ToList();
    }

    private static bool IsSystemOrInfraPackage(string package)
    {
        foreach (var marker in InfraMarkers)
            if (package.Contains(marker, StringComparison.OrdinalIgnoreCase)) return true;

        foreach (var prefix in SystemPackagePrefixes)
            if (package.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;

        return false;
    }

    private static string HumanizePackageName(string familyName)
    {
        var segs = familyName.Split('.');
        var meaningful = segs
            .Where(s => s.Any(char.IsLetter) && !s.Equals("Microsoft", StringComparison.OrdinalIgnoreCase))
            .ToList();
        return meaningful.Count > 0 ? meaningful[^1] : familyName;
    }

    private static string GuessStorePublisher(string familyName)
    {
        if (familyName.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase)) return "Microsoft";
        var first = familyName.Split('.')[0];
        return string.IsNullOrWhiteSpace(first) ? "Microsoft Store" : first;
    }

    /// <summary>
    /// 调用 winget upgrade 获取本机可升级的软件列表，并写回匹配到的 InstalledAppItem（未在本地列表中匹配到的 winget 可升级项也会自动补充）。
    /// </summary>
    public async Task<(int MatchedCount, List<WingetUpgradeEntry> RawUpgrades, string? Error)> CheckUpdatesAsync(
        List<InstalledAppItem> apps)
    {
        var (exitCode, output, error) = await _runPackage(
            "winget",
            ["upgrade", "--source", "winget", "--include-unknown", "--accept-source-agreements", "--disable-interactivity"],
            TimeSpan.FromSeconds(60));

        // APPINSTALLER_CLI_ERROR_UPDATE_NOT_APPLICABLE is the documented empty-upgrade result.
        const int noApplicableUpgrade = unchecked((int)0x8A15002B);
        if (exitCode != 0 && exitCode != noApplicableUpgrade)
            return (0, [], $"winget 检查失败（错误码 {exitCode}）：{ExtractLastMeaningfulLine(output, error)}；保留上次结果。");
        if (exitCode == 0 && !HasWingetTable(output))
            return (0, [], "winget 输出不完整或格式未知；保留上次结果。");

        var upgrades = exitCode == noApplicableUpgrade ? new List<WingetUpgradeEntry>() : ParseWingetUpgradeTable(output);
        if (exitCode == 0 && upgrades.Count == 0 && HasWingetDataRows(output))
            return (0, [], "winget 包表包含无法解析的行；保留上次结果。");
        apps.RemoveAll(a => a.Id.StartsWith("winget:", StringComparison.OrdinalIgnoreCase));
        foreach (var app in apps)
        {
            if (app.Kind != AppSourceKind.Scoop) { app.LatestVersion = ""; app.WingetId = ""; }
        }

        var matched = 0;
        foreach (var up in upgrades)
        {
            var target = MatchApp(apps, up);
            if (target is not null)
            {
                target.WingetId = up.Id;
                target.LatestVersion = up.AvailableVersion;
                matched++;
            }
            else
            {
                var pub = up.Id.Contains('.') ? up.Id.Split('.')[0] : "winget";
                apps.Add(new InstalledAppItem
                {
                    Id = $"winget:{up.Id}",
                    Name = up.Name,
                    Publisher = pub,
                    Version = up.CurrentVersion,
                    LatestVersion = up.AvailableVersion,
                    WingetId = up.Id,
                    Kind = AppSourceKind.Desktop,
                    InstallLocation = $"winget 包 ({up.Id})",
                    SizeText = "—"
                });
                matched++;
            }
        }

        // Scoop：用本地 bucket 清单比对版本（离线，不调用 scoop.exe；先 scoop update 才能拿到最新清单）
        try
        {
            foreach (var pkg in _readScoopPackages().Where(p => p.HasUpdate))
            {
                var target = apps.FirstOrDefault(a =>
                    a.Kind == AppSourceKind.Scoop
                    && a.ScoopName.Equals(pkg.Name, StringComparison.OrdinalIgnoreCase)
                    && a.ScoopIsGlobal == pkg.IsGlobal
                    && a.ScoopRoot.Equals(pkg.Root, StringComparison.OrdinalIgnoreCase));

                if (target is null) continue;

                target.LatestVersion = pkg.LatestVersion;
                matched++;
            }
        }
        catch (Exception)
        {
            // Scoop 读取失败不影响 winget 结果
        }

        return (matched, upgrades, null);
    }

    internal static InstalledAppItem? MatchApp(IReadOnlyList<InstalledAppItem> apps, WingetUpgradeEntry up)
        // Display names and AppX prefixes do not establish a package-manager identity.
        // Unverified inventory entries remain separate from a source-bound winget result.
        => apps.FirstOrDefault(a => a.Id.Equals("winget:" + up.Id, StringComparison.OrdinalIgnoreCase));

    private static bool HasWingetTable(string output)
    {
        var lines = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var separator = Array.FindIndex(lines, line => line.TrimStart().StartsWith("---", StringComparison.Ordinal) && line.Trim().Length >= 20);
        if (separator <= 0) return false;
        var header = lines[separator - 1];
        return (header.Contains("Name", StringComparison.OrdinalIgnoreCase) || header.Contains("名称", StringComparison.Ordinal))
            && (header.Contains("Id", StringComparison.OrdinalIgnoreCase) || header.Contains("标识", StringComparison.Ordinal));
    }

    private static bool HasWingetDataRows(string output)
    {
        var lines = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(line => line.Trim()).ToArray();
        var separator = Array.FindIndex(lines, line => line.StartsWith("---", StringComparison.Ordinal) && line.Length >= 20);
        if (separator < 0) return false;
        return lines.Skip(separator + 1).Any(line => !line.StartsWith("---", StringComparison.Ordinal)
            && !line.EndsWith("upgrades available.", StringComparison.OrdinalIgnoreCase)
            && !line.Contains("个可用升级", StringComparison.Ordinal)
            && !line.Contains("包具有无法确定的版本号"));
    }

    public static List<WingetUpgradeEntry> ParseWingetUpgradeTable(string rawOutput)
    {
        var result = new List<WingetUpgradeEntry>();
        if (string.IsNullOrWhiteSpace(rawOutput)) return result;

        var lines = rawOutput
            .Split(new[] { "\r\n", "\n" }, StringSplitOptions.None)
            .Select(l => l.TrimEnd())
            .ToList();

        var sepIndex = lines.FindIndex(l => l.StartsWith("---", StringComparison.Ordinal) && l.Length >= 20);
        if (sepIndex <= 0) return result;

        for (var i = sepIndex + 1; i < lines.Count; i++)
        {
            var line = lines[i].Trim();
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (line.EndsWith("upgrades available.", StringComparison.OrdinalIgnoreCase)
                || line.Contains("个可用升级")
                || line.Contains("包具有无法确定的版本号")
                || line.StartsWith("---", StringComparison.Ordinal))
            {
                continue;
            }

            var tokens = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length < 4) continue;

            var idx = tokens.Length - 1;
            if (tokens[idx].Equals("msstore", StringComparison.OrdinalIgnoreCase)) continue;
            if (tokens[idx].Equals("winget", StringComparison.OrdinalIgnoreCase)
                || tokens[idx].Equals("msstore", StringComparison.OrdinalIgnoreCase))
            {
                idx--;
            }

            if (idx < 3) continue;
            var availVer = tokens[idx--];
            var currentVer = tokens[idx--];
            if (idx >= 2 && tokens[idx] == "<")
            {
                currentVer = "< " + currentVer;
                idx--;
            }

            var id = tokens[idx--];
            var name = string.Join(" ", tokens.Take(idx + 1)).Trim();

            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(availVer)) continue;
            if (currentVer.Equals(availVer, StringComparison.OrdinalIgnoreCase)) continue;

            result.Add(new WingetUpgradeEntry
            {
                Name = name,
                Id = id,
                CurrentVersion = currentVer,
                AvailableVersion = availVer
            });
        }

        return result;
    }

    public async Task<(bool Success, string Message)> UpgradeAppAsync(
        InstalledAppItem app,
        Action<string>? progress = null)
    {
        // Scoop 包走 scoop update，不能交给 winget
        if (app.Kind == AppSourceKind.Scoop)
        {
            var name = string.IsNullOrWhiteSpace(app.ScoopName) ? app.Name : app.ScoopName;

            // 不指定 App 的 scoop update 会顺带更新 bucket 清单；这里只更新目标包，
            // 用 scoop update <name> 即可（scoop 自己会刷新 bucket）
            progress?.Invoke($"正在通过 scoop 更新「{app.Name}」→ {app.LatestVersion}…");
            var (ok, message) = await new ScoopService().RunPackageAsync(app.ScoopRoot, name, app.ScoopIsGlobal, "update", TimeSpan.FromMinutes(10));

            if (!ok) return (false, $"scoop 更新「{app.Name}」失败：{message}");

            return (true, $"「{app.Name}」已更新至 {app.LatestVersion}");
        }

        if (string.IsNullOrWhiteSpace(app.WingetId) || !app.Id.Equals("winget:" + app.WingetId, StringComparison.OrdinalIgnoreCase))
            return (false, "缺少已核验的 winget 包标识，请先检查更新并选中独立的 winget 包条目。");
        progress?.Invoke($"正在后台更新「{app.Name}」→ {app.LatestVersion}…");
        var args = WingetArguments("upgrade", app.WingetId);
        var (code, output, err) = await _runPackage("winget", args, TimeSpan.FromMinutes(10));
        return code == 0
            ? (true, $"「{app.Name}」更新命令已完成；刷新后核验实际版本")
            : (false, $"更新「{app.Name}」未完成（错误码 {code}）：{ExtractLastMeaningfulLine(output, err)}");
    }

    internal static CleanupPathState UninstallCompletion(Reg.OpenStatus registry, CleanupPathState executable)
        => registry == Reg.OpenStatus.Denied || executable == CleanupPathState.Unknown ? CleanupPathState.Unknown
            : registry == Reg.OpenStatus.NotFound || executable == CleanupPathState.Missing ? CleanupPathState.Missing : CleanupPathState.Exists;

    internal static CleanupPathState InspectUninstallCompletion(InstalledAppItem app)
    {
        var (key, status) = Reg.TryOpen(RegPath.Of(app.Hive, app.SubKey), false);
        key?.Dispose();
        var exe = ContextMenuService.ExtractExecutable(app.UninstallString);
        var check = string.IsNullOrWhiteSpace(exe) || exe.EndsWith("msiexec.exe", StringComparison.OrdinalIgnoreCase)
            ? CleanupPathState.Exists : CleanupSafety.InspectCommand(app.UninstallString).State;
        return UninstallCompletion(status, check);
    }

    public async Task<(bool Success, string Message)> UninstallStoreAppAsync(InstalledAppItem app)
    {
        if (string.IsNullOrWhiteSpace(app.PackageFullName))
            return (false, "缺少包全名，无法卸载");

        var escaped = app.PackageFullName.Replace("'", "''");
        var args = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"Remove-AppxPackage -Package '{escaped}' -ErrorAction Stop\"";
        var (code, _, err) = await RunProcessAsync("powershell.exe", args, TimeSpan.FromMinutes(3));

        return code == 0
            ? (true, $"已卸载商店/打包应用：{app.Name}")
            : (false, string.IsNullOrWhiteSpace(err) ? $"卸载失败（退出码 {code}）" : err.Trim());
    }

    /// <summary>
    /// 扫描指定应用的卸载残留（失效的 Uninstall 项、指向该软件目录且文件已不存在的 CLSID、以及残余安装目录）。
    /// </summary>
    public AppResidualReport ScanResiduals(InstalledAppItem app)
    {
        var regResiduals = new List<(HiveKind Hive, string SubKey, string Description)>();
        var evidence = new Dictionary<(HiveKind Hive, string SubKey), AppResidualEvidence>();

        void AddResidual(HiveKind hive, string subKey, string description, string valueName, string source, bool isModule)
        {
            var fingerprint = CaptureResidualFingerprint(hive, subKey);
            if (fingerprint is null) return;
            regResiduals.Add((hive, subKey, description));
            evidence[(hive, subKey)] = new(fingerprint, valueName, source, isModule);
        }

        if (app.Kind == AppSourceKind.Desktop && !string.IsNullOrWhiteSpace(app.SubKey))
        {
            var regPath = RegPath.Of(app.Hive, app.SubKey);
            if (Reg.Exists(regPath))
            {
                var command = Reg.GetString(regPath, "UninstallString", expand: false);
                if (command is not null && CleanupSafety.InspectCommand(command).State == CleanupPathState.Missing)
                    AddResidual(app.Hive, app.SubKey, $"失效的卸载注册项：{regPath.FullPath}", "UninstallString", command, false);
            }
        }

        var folderExists = false;
        var normLoc = NormalizeLocation(app.InstallLocation);
        if (normLoc.Length > 3)
        {
            try
            {
                if (Directory.Exists(app.InstallLocation))
                    folderExists = Directory.EnumerateFileSystemEntries(app.InstallLocation).Any();
            }
            catch (Exception)
            {
                folderExists = false;
            }

            // 查找指向该安装目录且 DLL/EXE 已被删掉的残留 CLSID
            foreach (var hive in new[] { HiveKind.CurrentUser, HiveKind.LocalMachine })
            {
                var scanned = 0;
                foreach (var clsid in Reg.SubKeyNames(RegPath.Of(hive, @"Software\Classes\CLSID")))
                {
                    if (++scanned > 8000) break;
                    foreach (var server in new[] { "InprocServer32", "LocalServer32" })
                    {
                        var sub = $@"Software\Classes\CLSID\{clsid}\{server}";
                        var raw = Reg.GetString(RegPath.Of(hive, sub), "", expand: false);
                        if (string.IsNullOrWhiteSpace(raw)) continue;

                        var isModule = server == "InprocServer32";
                        var check = CleanupSafety.InspectCommand(raw, isModule);
                        if (check.State != CleanupPathState.Missing || !CleanupSafety.IsWithinDirectory(check.Path, app.InstallLocation)) continue;

                        AddResidual(hive, sub, $"残留 COM 服务器 {clsid}\\{server}（文件已不存在：{check.Path}）", "", raw, isModule);
                    }
                }
            }
        }

        return new AppResidualReport
        {
            AppName = app.Name,
            InstallLocation = app.InstallLocation,
            FolderStillExists = folderExists,
            RegistryResiduals = regResiduals,
            RemovalEvidence = evidence
        };
    }

    public int CleanRegistryResiduals(AppResidualReport report)
    {
        if (report.RegistryResiduals.Count == 0) return 0;

        var tracked = report.RegistryResiduals
            .Select(r => (r.Hive, r.SubKey))
            .Distinct()
            .ToArray();

        void ValidateAll()
        {
            foreach (var (hive, subKey) in tracked)
            {
                if (!report.RemovalEvidence.TryGetValue((hive, subKey), out var evidence))
                    throw new InvalidOperationException("残留清单缺少失效证据，请重新扫描后再试。");
                var current = Reg.GetString(RegPath.Of(hive, subKey), evidence.ValueName, expand: false);
                var check = CleanupSafety.InspectCommand(current, evidence.IsModule);
                if (!string.Equals(current, evidence.SourceValue, StringComparison.Ordinal)
                    || !RegistryCleanupSafety.EvidenceStillMatches(evidence.Fingerprint, CaptureResidualFingerprint(hive, subKey), check.State)
                    || (evidence.ValueName.Length == 0 && !CleanupSafety.IsWithinDirectory(check.Path, report.InstallLocation)))
                    throw new InvalidOperationException("扫描后登记或文件状态已变化，已停止清理。请重新扫描残留后再试。");
            }
        }

        ValidateAll();
        _journal.Record($"清理「{report.AppName}」卸载残留（{tracked.Length} 项）", tracked, () =>
        {
            foreach (var (hive, subKey) in tracked) Reg.DeleteTreeOrThrow(RegPath.Of(hive, subKey));
        }, validateBeforeWrite: ValidateAll);

        Native.NotifyAssociationsChanged();
        return tracked.Length;
    }

    private static string? CaptureResidualFingerprint(HiveKind hive, string subKey)
    {
        try
        {
            var snapshot = SnapshotEngine.Capture(hive, subKey, budget: 256);
            if (!snapshot.Existed) return null;
            SnapshotEngine.Validate(snapshot);
            return JsonSerializer.Serialize(snapshot);
        }
        catch { return null; }
    }

    internal static bool IsPathInDirectory(string path, string directory)
        => CleanupSafety.IsWithinDirectory(path, directory);

    private static string NormalizeLocation(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        return path.Trim().Trim('"').Replace('/', '\\').TrimEnd('\\').ToLowerInvariant();
    }

    private static string ExtractLastMeaningfulLine(string stdout, string? stderr)
    {
        var combined = $"{stdout}\n{stderr}";
        var line = combined
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .LastOrDefault(l => l.Length > 2 && !l.All(c => c is '-' or '\\' or '|' or '/'));
        return string.IsNullOrWhiteSpace(line) ? "请检查网络或安装包状态" : line;
    }

    /// <summary>
    /// 原生控制台工具（pnputil / sc / netsh / chcp 输出）在中文 Windows 上按 OEM 代码页输出，
    /// 用 UTF-8 解码会把中文提示变成替换字符，导致“正在使用”这类判定永远不命中。
    /// </summary>
    public static Encoding GetOemEncoding()
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(System.Globalization.CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
        }
        catch (Exception)
        {
            return Encoding.Default;
        }
    }

    internal static string[] WingetArguments(string verb, string id, bool force = false)
    {
        if (verb is not ("install" or "upgrade") || string.IsNullOrWhiteSpace(id) || id.StartsWith('-') || id.Any(char.IsControl))
            throw new ArgumentException("winget 动作或包标识无效。");
        return [verb, "--id", id, "--exact", "--source", "winget", "--accept-package-agreements", "--accept-source-agreements", "--disable-interactivity", .. (force ? new[] { "--force" } : Array.Empty<string>())];
    }

    internal const int ProcessOutputLimit = 256 * 1024;

    public static Task<(int ExitCode, string StdOut, string? StdErr)> RunProcessAsync(
        string fileName, string arguments, TimeSpan timeout, Encoding? encoding = null)
        => RunProcessCoreAsync(CreateStartInfo(fileName, encoding, arguments), timeout);

    public static Task<(int ExitCode, string StdOut, string? StdErr)> RunProcessAsync(
        string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, Encoding? encoding = null)
    {
        var start = CreateStartInfo(fileName, encoding);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        return RunProcessCoreAsync(start, timeout);
    }

    private static ProcessStartInfo CreateStartInfo(string fileName, Encoding? encoding, string arguments = "")
        => new(ResolveSystemTool(fileName)) { Arguments = arguments, UseShellExecute = false, RedirectStandardOutput = true,
            RedirectStandardError = true, CreateNoWindow = true,
            StandardOutputEncoding = encoding ?? Encoding.UTF8, StandardErrorEncoding = encoding ?? Encoding.UTF8 };

    /// <summary>
    /// 只写了文件名的系统工具（sc.exe、schtasks.exe、powershell.exe 等）改用系统目录里的绝对路径启动：
    /// UseShellExecute=false 时 CreateProcess 会先在 WinKit 所在目录和当前目录里找同名程序，提权运行时可被同目录文件冒充。
    /// 系统目录里没有的名字（winget 执行别名、scoop、node 等）保持原样。
    /// </summary>
    internal static string ResolveSystemTool(string fileName)
    {
        if (string.IsNullOrEmpty(fileName) || fileName.IndexOfAny(['\\', '/', ':', '"']) >= 0) return fileName;
        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var candidate = fileName.Equals("powershell.exe", StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(system, "WindowsPowerShell", "v1.0", "powershell.exe")
            : Path.Combine(system, fileName);
        return File.Exists(candidate) ? candidate : fileName;
    }

    private static async Task<(int ExitCode, string StdOut, string? StdErr)> RunProcessCoreAsync(ProcessStartInfo start, TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero) return (-1, "", "命令执行预算无效");
        var clock = Stopwatch.StartNew();
        // Cleanup and inherited output pipes share the caller's total time budget.
        var cleanupReserve = TimeSpan.FromMilliseconds(Math.Min(500, timeout.TotalMilliseconds / 10));
        using var deadline = new CancellationTokenSource(timeout - cleanupReserve);
        using var process = new Process { StartInfo = start };
        var stdout = new BoundedOutput(); var stderr = new BoundedOutput();
        Task? completion = null;
        try
        {
            if (!process.Start()) return (-1, "", "命令未启动");
            completion = Task.WhenAll(process.WaitForExitAsync(deadline.Token),
                stdout.ReadAsync(process.StandardOutput, deadline), stderr.ReadAsync(process.StandardError, deadline));
            await completion.ConfigureAwait(false);
            if (stdout.Truncated || stderr.Truncated) return (-1, stdout.Text, "命令输出超过上限，结果不完整");
            return (process.ExitCode, stdout.Text, stderr.Text);
        }
        catch (Exception ex)
        {
            deadline.Cancel();
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            // Close local pipe ends when an orphan inherited a writer handle.
            try { process.StandardOutput.Dispose(); } catch { }
            try { process.StandardError.Dispose(); } catch { }
            var remaining = timeout - clock.Elapsed;
            if (remaining > TimeSpan.Zero)
            {
                try
                {
                    var stopped = process.WaitForExitAsync();
                    await (completion is null ? stopped : Task.WhenAll(stopped, completion)).WaitAsync(remaining).ConfigureAwait(false);
                }
                catch { }
            }
            if (completion is not null) _ = completion.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
            var reason = stdout.Truncated || stderr.Truncated ? "命令输出超过上限，结果不完整"
                : ex is OperationCanceledException ? "命令执行或输出读取超时" : ex.Message;
            return (-1, stdout.Text, reason);
        }
    }

    private sealed class BoundedOutput
    {
        private readonly StringBuilder _text = new();
        private readonly object _gate = new();
        internal bool Truncated { get; private set; }
        internal string Text { get { lock (_gate) return _text.ToString(); } }
        internal async Task ReadAsync(StreamReader reader, CancellationTokenSource deadline)
        {
            var buffer = new char[4096]; int read;
            while ((read = await reader.ReadAsync(buffer.AsMemory(), deadline.Token).ConfigureAwait(false)) != 0)
            {
                lock (_gate)
                {
                    var keep = Math.Min(read, ProcessOutputLimit - _text.Length);
                    if (keep > 0) _text.Append(buffer, 0, keep);
                    if (keep < read) Truncated = true;
                }
                if (Truncated) { deadline.Cancel(); return; }
            }
        }
    }
}
