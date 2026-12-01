using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;
using WinKit.Core;

namespace WinKit.Services;

public sealed class StartupEntryItem : ObservableObject
{
    private bool _isEnabled = true;

    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Publisher { get; init; } = "";
    public string Command { get; init; } = "";
    public string ExecutablePath { get; init; } = "";
    public string LocationTitle { get; init; } = "";
    public HiveKind Hive { get; init; }
    public string SubKey { get; init; } = "";
    public string ApprovedSubKey { get; init; } = "";
    public string ValueName { get; init; } = "";
    public bool IsStartupFolder { get; init; }
    public string ShortcutPath { get; init; } = "";
    public bool FileExists { get; init; } = true;
    public bool IsMicrosoft { get; init; }

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (value == _isEnabled) return;
            _isEnabled = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StatusText));
            ToggleRequested?.Invoke(this, value);
        }
    }

    public Action<StartupEntryItem, bool>? ToggleRequested { get; set; }

    public string StatusText => !FileExists
        ? "文件不存在（失效）"
        : IsEnabled ? "已启用" : "已禁用";

    public string CopyablePath => IsStartupFolder ? ShortcutPath : RegPath.Of(Hive, SubKey).FullPath;

    public bool HasExecutable => !string.IsNullOrWhiteSpace(ExecutablePath) && File.Exists(ExecutablePath);

    public string SearchBlob => $"{Name} {Publisher} {Command} {LocationTitle}".ToLowerInvariant();
}

public enum ServiceRunState { Unknown, Stopped, StartPending, StopPending, Running, ContinuePending, PausePending, Paused }

public sealed class WinServiceItem : ObservableObject
{
    private int _startType;
    private ServiceRunState _state;

    public string ServiceName { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string Description { get; init; } = "";
    public string ImagePath { get; init; } = "";
    public string ExecutablePath { get; init; } = "";
    public string Publisher { get; init; } = "";
    public bool IsMicrosoft { get; init; }
    public string SubKey => $@"SYSTEM\CurrentControlSet\Services\{ServiceName}";
    public string RegistryPath => $@"HKEY_LOCAL_MACHINE\{SubKey}";

    public int StartType
    {
        get => _startType;
        set
        {
            if (Set(ref _startType, value))
                OnPropertyChanged(nameof(StartTypeText));
        }
    }

    public ServiceRunState State
    {
        get => _state;
        set
        {
            if (!Set(ref _state, value)) return;
            OnPropertyChanged(nameof(IsRunning));
            OnPropertyChanged(nameof(StateText));
            OnPropertyChanged(nameof(RunToggleText));
            OnPropertyChanged(nameof(CanToggle));
        }
    }

    public bool IsRunning { get => State == ServiceRunState.Running; set => State = value ? ServiceRunState.Running : ServiceRunState.Stopped; }
    public bool CanToggle => State is ServiceRunState.Running or ServiceRunState.Stopped;

    public string StartTypeText => StartType switch
    {
        2 => "自动",
        3 => "手动",
        4 => "禁用",
        _ => $"其他({StartType})"
    };

    public string StateText => State switch
    {
        ServiceRunState.Running => "正在运行",
        ServiceRunState.Stopped => "已停止",
        ServiceRunState.StartPending => "正在启动",
        ServiceRunState.StopPending => "正在停止",
        ServiceRunState.Paused => "已暂停",
        ServiceRunState.ContinuePending => "正在继续",
        ServiceRunState.PausePending => "正在暂停",
        _ => "状态未知"
    };

    public string RunToggleText => CanToggle ? IsRunning ? "停止" : "启动" : "状态未就绪";

    public string SearchBlob => $"{ServiceName} {DisplayName} {Publisher} {ImagePath} {Description}".ToLowerInvariant();
}

public sealed class ScheduledTaskItem : ObservableObject
{
    private bool _isEnabled;
    private string _stateText = "";

    public string FullPath => $"{TaskPath}{TaskName}";
    public string TaskPath { get; init; } = "";
    public string TaskName { get; init; } = "";
    public string Author { get; init; } = "";
    public string Command { get; init; } = "";
    public bool IsMicrosoft { get; init; }

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (Set(ref _isEnabled, value))
                OnPropertyChanged(nameof(ToggleButtonText));
        }
    }

    public string StateText
    {
        get => _stateText;
        set => Set(ref _stateText, value);
    }

    public string ToggleButtonText => IsEnabled ? "禁用" : "启用";

    public string SearchBlob => $"{TaskPath} {TaskName} {Author} {Command}".ToLowerInvariant();
}

public sealed class StartupServiceManager
{
    private readonly ChangeJournal _journal;

    private readonly Func<string, string, TimeSpan, Task<(int Code, string Output, string? Error)>> _runProcess;
    private readonly Func<TimeSpan, Task> _delay;
    public string ServiceQueryError { get; private set; } = "";

    public StartupServiceManager(ChangeJournal journal)
        : this(journal, (exe, args, timeout) => AppManagerService.RunProcessAsync(exe, args, timeout, AppManagerService.GetOemEncoding()), Task.Delay) { }

    internal StartupServiceManager(ChangeJournal journal,
        Func<string, string, TimeSpan, Task<(int Code, string Output, string? Error)>> runProcess, Func<TimeSpan, Task> delay)
    {
        _journal = journal;
        _runProcess = runProcess;
        _delay = delay;
    }

    public List<StartupEntryItem> LoadStartupEntries() => LoadStartupEntriesCore(null);

    /// <summary>严格覆盖读取：保留已读条目，并报告不可读来源；正常缺失来源不算错误。</summary>
    public List<StartupEntryItem> LoadStartupEntries(out List<string> errors)
    {
        errors = new List<string>();
        return LoadStartupEntriesCore(errors);
    }

    private static List<StartupEntryItem> LoadStartupEntriesCore(List<string>? errors)
    {
        var list = new List<StartupEntryItem>();

        var regSources = new (HiveKind Hive, string SubKey, string ApprovedSubKey, string Title)[]
        {
            (HiveKind.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Run",
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", "当前用户 Run"),
            (HiveKind.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\RunOnce",
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", "当前用户 RunOnce"),
            (HiveKind.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run",
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", "系统全局 Run (x64)"),
            (HiveKind.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run",
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32", "系统全局 Run (x86)")
        };

        foreach (var (hive, subKey, approvedSubKey, title) in regSources)
        {
            var path = RegPath.Of(hive, subKey);
            var values = errors is null
                ? Reg.ValueNames(path).Select(name => (Name: name, Command: Reg.GetString(path, name))).ToList()
                : ReadStartupSource(title, () => ReadStartupRegistryValues(hive, subKey, errors), errors);
            foreach (var (name, command) in values)
            {
                if (string.IsNullOrWhiteSpace(name)) continue;
                var cmd = (command ?? "").Trim();
                if (string.IsNullOrWhiteSpace(cmd)) continue;

                var exe = ContextMenuService.ExtractExecutable(Environment.ExpandEnvironmentVariables(cmd)) ?? "";
                var exists = !string.IsNullOrWhiteSpace(exe) && File.Exists(exe);
                var (publisher, isMs) = InspectBinaryPublisher(exe);
                var enabled = ReadStartupApprovedState(hive, approvedSubKey, name, errors);

                list.Add(new StartupEntryItem
                {
                    Id = $"reg:{hive}:{subKey}:{name}",
                    Name = name,
                    Publisher = publisher,
                    Command = cmd,
                    ExecutablePath = exe,
                    LocationTitle = title,
                    Hive = hive,
                    SubKey = subKey,
                    ApprovedSubKey = approvedSubKey,
                    ValueName = name,
                    FileExists = exists,
                    IsMicrosoft = isMs,
                    IsEnabled = enabled
                });
            }
        }

        // 读取开始菜单「启动」文件夹
        var folderSources = new (Environment.SpecialFolder Folder, HiveKind Hive, string ApprovedSubKey, string Title)[]
        {
            (Environment.SpecialFolder.Startup, HiveKind.CurrentUser,
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder", "用户启动文件夹"),
            (Environment.SpecialFolder.CommonStartup, HiveKind.LocalMachine,
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder", "系统公共启动文件夹")
        };

        foreach (var (special, hive, approvedSubKey, title) in folderSources)
        {
            try
            {
                var dir = Environment.GetFolderPath(special);
                if (string.IsNullOrWhiteSpace(dir) || (errors is null && !Directory.Exists(dir))) continue;

                foreach (var file in ReadStartupSource(title, () => Directory.EnumerateFiles(dir), errors, missingIsNormal: true))
                {
                    var fileName = Path.GetFileName(file);
                    if (fileName.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;

                    var enabled = ReadStartupApprovedState(hive, approvedSubKey, fileName, errors);
                    var (publisher, isMs) = InspectBinaryPublisher(file);

                    list.Add(new StartupEntryItem
                    {
                        Id = $"folder:{file}",
                        Name = Path.GetFileNameWithoutExtension(file),
                        Publisher = publisher,
                        Command = file,
                        ExecutablePath = file,
                        LocationTitle = title,
                        Hive = hive,
                        SubKey = approvedSubKey,
                        ApprovedSubKey = approvedSubKey,
                        ValueName = fileName,
                        IsStartupFolder = true,
                        ShortcutPath = file,
                        FileExists = File.Exists(file),
                        IsMicrosoft = isMs,
                        IsEnabled = enabled
                    });
                }
            }
            catch (DirectoryNotFoundException) { }
            catch (Exception ex) { errors?.Add($"{title}：{ex.Message}"); }
        }

        return list
            .OrderByDescending(i => !i.FileExists)
            .ThenByDescending(i => i.IsEnabled)
            .ThenBy(i => i.Name, StringComparer.CurrentCulture)
            .ToList();
    }

    private static List<T> ReadStartupSource<T>(string title, Func<IEnumerable<T>> read, List<string>? errors, bool missingIsNormal = false)
    {
        var result = new List<T>();
        try
        {
            foreach (var item in read()) result.Add(item);
        }
        catch (DirectoryNotFoundException) when (missingIsNormal) { }
        catch (FileNotFoundException) when (missingIsNormal) { }
        catch (Exception ex) { errors?.Add($"{title}：{ex.Message}"); }
        return result;
    }

    private static IEnumerable<(string Name, string? Command)> ReadStartupRegistryValues(
        HiveKind hive, string subKey, List<string> errors)
    {
        using var root = RegistryKey.OpenBaseKey(hive == HiveKind.LocalMachine ? RegistryHive.LocalMachine : RegistryHive.CurrentUser, RegistryView.Default);
        using var key = root.OpenSubKey(subKey, false);
        if (key is null) yield break; // 不存在的 Run 来源是正常状态。
        foreach (var name in key.GetValueNames())
        {
            string? command;
            try
            {
                var value = key.GetValue(name);
                if (value is not null && value is not string)
                    throw new InvalidDataException("启动命令不是字符串，无法可靠读取");
                command = value as string;
            }
            catch (Exception ex)
            {
                errors.Add($"{hive}\\{subKey}\\{name}：{ex.Message}");
                continue;
            }
            yield return (name, command);
        }
    }

    private static bool ReadStartupApprovedState(HiveKind hive, string approvedSubKey, string valueName, List<string>? errors = null)
    {
        try
        {
            using var root = hive == HiveKind.LocalMachine ? Registry.LocalMachine : Registry.CurrentUser;
            using var key = root.OpenSubKey(approvedSubKey, false);
            var value = key?.GetValue(valueName);
            if (value is byte[] bytes && bytes.Length >= 4)
            {
                // Windows Task Manager 规范：首字节偶数(0x02/0x06)表示启用，奇数(0x03/0x01)表示禁用
                return (bytes[0] & 1) == 0;
            }
            if (value is not null)
                errors?.Add($"{hive}\\{approvedSubKey}\\{valueName} 启用状态格式无效");
        }
        catch (Exception ex) { errors?.Add($"{hive}\\{approvedSubKey}\\{valueName} 启用状态：{ex.Message}"); }
        return true;
    }

    public void SetStartupEnabled(StartupEntryItem item, bool enabled)
    {
        var tracked = new[] { (item.Hive, item.ApprovedSubKey) };
        _journal.Record($"{(enabled ? "启用" : "禁用")}开机启动项：{item.Name}", tracked, () =>
        {
            using var root = item.Hive == HiveKind.LocalMachine ? Registry.LocalMachine : Registry.CurrentUser;
            using var key = root.CreateSubKey(item.ApprovedSubKey, true);
            var data = new byte[12];
            data[0] = enabled ? (byte)0x02 : (byte)0x03;
            if (!enabled)
            {
                var fileTime = BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc());
                Array.Copy(fileTime, 0, data, 4, 8);
            }
            key.SetValue(item.ValueName, data, RegistryValueKind.Binary);
        });
    }

    public void DeleteStartupItem(StartupEntryItem item)
    {
        if (item.IsStartupFolder)
        {
            _journal.Record(
                $"删除启动文件夹项：{item.Name}",
                new[] { (item.Hive, item.ApprovedSubKey) },
                () =>
                {
                    if (File.Exists(item.ShortcutPath))
                        File.Delete(item.ShortcutPath);
                    Reg.DeleteValue(RegPath.Of(item.Hive, item.ApprovedSubKey), item.ValueName);
                },
                new[] { item.ShortcutPath });
            return;
        }

        _journal.Record(
            $"删除注册表启动项：{item.Name}",
            new[] { (item.Hive, item.SubKey), (item.Hive, item.ApprovedSubKey) },
            () =>
            {
                Reg.DeleteValue(RegPath.Of(item.Hive, item.SubKey), item.ValueName);
                Reg.DeleteValue(RegPath.Of(item.Hive, item.ApprovedSubKey), item.ValueName);
            });
    }

    public async Task<List<WinServiceItem>> LoadServicesAsync()
    {
        var (code, output, error) = await _runProcess("sc.exe", "query type= service state= all bufsize= 262144", TimeSpan.FromSeconds(10));
        var states = ParseServiceStates(code, output);
        ServiceQueryError = states is null ? $"服务状态查询失败，运行状态标为未知：{ProcessDetail(code, output, error)}" : "";
        return await Task.Run(() =>
        {
            var list = new List<WinServiceItem>();
            var servicesRoot = RegPath.Hklm(@"SYSTEM\CurrentControlSet\Services");

            foreach (var svcName in Reg.SubKeyNames(servicesRoot))
            {
                var p = RegPath.Hklm($@"SYSTEM\CurrentControlSet\Services\{svcName}");
                var type = Reg.GetInt(p, "Type") ?? 0;
                // 仅保留 Win32 服务 (0x10 OwnProcess / 0x20 ShareProcess，忽略内核驱动 0x01/0x02)
                var baseType = type & 0xFF;
                if (baseType != 0x10 && baseType != 0x20) continue;

                var start = Reg.GetInt(p, "Start") ?? 3;
                if (start is < 2 or > 4) continue;

                var imagePath = (Reg.GetString(p, "ImagePath") ?? "").Trim();
                if (string.IsNullOrWhiteSpace(imagePath)) continue;

                var rawDisplay = Reg.GetString(p, "DisplayName");
                var display = Native.ResolveIndirectString(rawDisplay);
                if (string.IsNullOrWhiteSpace(display))
                {
                    display = !string.IsNullOrWhiteSpace(rawDisplay) && !rawDisplay!.StartsWith('@')
                        ? rawDisplay.Trim()
                        : svcName;
                }

                var rawDesc = Reg.GetString(p, "Description");
                var desc = Native.ResolveIndirectString(rawDesc);
                if (string.IsNullOrWhiteSpace(desc) && !string.IsNullOrWhiteSpace(rawDesc) && !rawDesc!.StartsWith('@'))
                    desc = rawDesc.Trim();

                var expandedImg = Environment.ExpandEnvironmentVariables(imagePath);
                var exe = ContextMenuService.ExtractExecutable(expandedImg) ?? "";
                var (publisher, isMs) = InspectServicePublisher(exe, expandedImg);

                list.Add(new WinServiceItem
                {
                    ServiceName = svcName,
                    DisplayName = display!,
                    Description = desc ?? "",
                    ImagePath = imagePath,
                    ExecutablePath = exe,
                    Publisher = publisher,
                    IsMicrosoft = isMs,
                    StartType = start,
                    State = states?.GetValueOrDefault(svcName) ?? ServiceRunState.Unknown
                });
            }

            return list
                .OrderByDescending(s => s.IsRunning)
                .ThenBy(s => s.DisplayName, StringComparer.CurrentCulture)
                .ToList();
        });
    }

    internal static Dictionary<string, ServiceRunState>? ParseServiceStates(int exitCode, string output)
    {
        if (exitCode != 0) return null;
        var states = new Dictionary<string, ServiceRunState>(StringComparer.OrdinalIgnoreCase);
        string? name = null;
        var stateSeen = false;
        foreach (var line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("SERVICE_NAME:", StringComparison.OrdinalIgnoreCase))
            {
                if (name is not null && !stateSeen) return null;
                var next = trimmed["SERVICE_NAME:".Length..].Trim();
                if (next.Length == 0 || states.ContainsKey(next)) return null;
                name = next;
                states.Add(name, ServiceRunState.Unknown);
                stateSeen = false;
                continue;
            }

            if (name is null) continue;
            var colon = trimmed.IndexOf(':');
            if (colon <= 0) continue;
            var field = trimmed[..colon].Trim();
            if (!field.Equals("STATE", StringComparison.OrdinalIgnoreCase)
                && field != "状态" && field != "狀態") continue;
            if (stateSeen) return null;
            var parts = trimmed[(colon + 1)..].Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2 || !int.TryParse(parts[0], out var numeric) || numeric is < 1 or > 7) return null;
            var symbol = parts[1];
            if (!ServiceStateLabelMatches(numeric, symbol)) return null;
            states[name] = (ServiceRunState)numeric;
            stateSeen = true;
        }
        if (name is null || !stateSeen || states.Count == 0 || states.Values.Any(s => s == ServiceRunState.Unknown)) return null;
        return states;
    }

    private static bool ServiceStateLabelMatches(int numeric, string symbol)
    {
        var labels = numeric switch
        {
            1 => new[] { "STOPPED", "停止", "已停止" },
            2 => new[] { "START_PENDING", "启动中", "正在启动" },
            3 => new[] { "STOP_PENDING", "停止中", "正在停止" },
            4 => new[] { "RUNNING", "运行", "正在运行" },
            5 => new[] { "CONTINUE_PENDING", "继续中", "正在继续" },
            6 => new[] { "PAUSE_PENDING", "暂停中", "正在暂停" },
            7 => new[] { "PAUSED", "已暂停", "暂停" },
            _ => Array.Empty<string>()
        };
        return labels.Any(label => string.Equals(label, symbol, StringComparison.OrdinalIgnoreCase));
    }

    private static string ProcessDetail(int code, string output, string? error)
    {
        var detail = string.IsNullOrWhiteSpace(error) ? output.Trim() : error.Trim();
        return detail.Length == 0 ? $"错误码 {code}，未取得可确认状态" : detail[..Math.Min(detail.Length, 800)];
    }

    private async Task<(ServiceRunState State, string Error)> QueryServiceStateAsync(string name, TimeSpan timeout)
    {
        try
        {
            var (code, output, error) = await _runProcess("sc.exe", $"query \"{name}\"", timeout);
            var states = ParseServiceStates(code, output);
            return states is not null && states.TryGetValue(name, out var state)
                ? (state, "") : (ServiceRunState.Unknown, ProcessDetail(code, output, error));
        }
        catch (Exception ex) { return (ServiceRunState.Unknown, ex.Message); }
    }

    public void SetServiceStartType(WinServiceItem item, int newStartType)
    {
        var typeLabel = newStartType switch { 2 => "自动", 3 => "手动", 4 => "禁用", _ => newStartType.ToString() };
        _journal.Record(
            $"设置服务「{item.DisplayName}」启动类型为：{typeLabel}",
            new[] { (HiveKind.LocalMachine, item.SubKey) },
            () =>
            {
                Reg.SetDword(RegPath.Hklm(item.SubKey), "Start", newStartType);
            });
        item.StartType = newStartType;
    }

    public async Task<(bool Success, string Message)> StartOrStopServiceAsync(WinServiceItem item, bool start)
    {
        if (string.IsNullOrWhiteSpace(item.ServiceName) || item.ServiceName.Any(c => c == '"' || char.IsControl(c)))
            return (false, "服务名称无效，未执行操作。");
        var target = start ? ServiceRunState.Running : ServiceRunState.Stopped;
        var before = await QueryServiceStateAsync(item.ServiceName, TimeSpan.FromSeconds(3));
        item.State = before.State;
        if (!item.CanToggle) return (false, $"服务状态未就绪，未执行操作：{(before.Error.Length == 0 ? "" : before.Error + "；")}{item.StateText}");
        if (item.State == target) return (true, $"已确认服务状态：{item.DisplayName}（{item.StateText}）");
        var verb = start ? "start" : "stop";
        try
        {
            var (code, output, error) = await _runProcess("sc.exe", $"{verb} \"{item.ServiceName}\"", TimeSpan.FromSeconds(25));
            if (code != 0)
            {
                item.State = (await QueryServiceStateAsync(item.ServiceName, TimeSpan.FromSeconds(3))).State;
                return (false, $"服务命令失败：{ProcessDetail(code, output, error)}");
            }
            // A successful command accepts a request; only a subsequent SCM query proves completion.
            var elapsed = Stopwatch.StartNew();
            for (var attempt = 0; attempt < 12 && elapsed.Elapsed < TimeSpan.FromSeconds(12); attempt++)
            {
                var remaining = TimeSpan.FromSeconds(12) - elapsed.Elapsed;
                var observed = await QueryServiceStateAsync(item.ServiceName, remaining < TimeSpan.FromSeconds(2) ? remaining : TimeSpan.FromSeconds(2));
                item.State = observed.State;
                if (item.State == target) return (true, $"已确认{(start ? "启动" : "停止")}服务：{item.DisplayName}");
                if (item.State == ServiceRunState.Unknown) return (false, $"命令已提交，但无法确认最终状态：{observed.Error}");
                if (attempt < 11) await _delay(TimeSpan.FromMilliseconds(250));
            }
            return (false, $"命令已提交，等待最终状态超时；当前为{item.StateText}，请重新扫描确认。");
        }
        catch (Exception ex)
        {
            item.State = ServiceRunState.Unknown;
            return (false, $"服务操作未能确认：{ex.Message}");
        }
    }

    public async Task<List<ScheduledTaskItem>> LoadScheduledTasksAsync()
    {
        const string script = """
            [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
            $tasks = Get-ScheduledTask -ErrorAction SilentlyContinue | ForEach-Object {
                $act = ''
                if ($_.Actions -and $_.Actions.Count -gt 0) {
                    $act = ($_.Actions[0].Execute + ' ' + $_.Actions[0].Arguments).Trim()
                }
                [PSCustomObject]@{
                    TaskPath = [string]$_.TaskPath
                    TaskName = [string]$_.TaskName
                    State    = [string]$_.State
                    Author   = [string]$_.Author
                    Command  = [string]$act
                }
            }
            if ($tasks) { ConvertTo-Json -InputObject @($tasks) -Compress } else { '[]' }
            """;

        var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));
        var (code, stdout, _) = await AppManagerService.RunProcessAsync(
            "powershell.exe",
            $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            TimeSpan.FromSeconds(25));

        var list = new List<ScheduledTaskItem>();
        if (code != 0 || string.IsNullOrWhiteSpace(stdout)) return list;

        try
        {
            var jsonStart = stdout.IndexOf('[');
            var jsonEnd = stdout.LastIndexOf(']');
            if (jsonStart < 0 || jsonEnd <= jsonStart) return list;

            using var doc = JsonDocument.Parse(stdout.Substring(jsonStart, jsonEnd - jsonStart + 1));
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                var path = el.TryGetProperty("TaskPath", out var p) ? p.GetString() ?? "" : "";
                var name = el.TryGetProperty("TaskName", out var n) ? n.GetString() ?? "" : "";
                var state = el.TryGetProperty("State", out var s) ? s.GetString() ?? "" : "";
                var author = el.TryGetProperty("Author", out var a) ? a.GetString() ?? "" : "";
                var cmd = el.TryGetProperty("Command", out var c) ? c.GetString() ?? "" : "";

                if (string.IsNullOrWhiteSpace(name)) continue;

                var isMs = path.StartsWith(@"\Microsoft\", StringComparison.OrdinalIgnoreCase)
                           || author.Contains("Microsoft", StringComparison.OrdinalIgnoreCase);
                var isEnabled = !state.Equals("Disabled", StringComparison.OrdinalIgnoreCase)
                                && !state.Equals("1", StringComparison.OrdinalIgnoreCase);

                list.Add(new ScheduledTaskItem
                {
                    TaskPath = path,
                    TaskName = name,
                    Author = string.IsNullOrWhiteSpace(author) ? "未知" : author,
                    Command = cmd,
                    IsMicrosoft = isMs,
                    IsEnabled = isEnabled,
                    StateText = isEnabled ? "已启用" : "已禁用"
                });
            }
        }
        catch (Exception) { }

        return list
            .OrderByDescending(t => t.IsEnabled)
            .ThenBy(t => t.TaskName, StringComparer.CurrentCulture)
            .ToList();
    }

    public Task<(bool Success, string Message)> SetTaskEnabledAsync(ScheduledTaskItem task, bool enable)
    {
        var flag = enable ? "/ENABLE" : "/DISABLE";
        return SetTaskEnabledCoreAsync(task, enable, ResolveTaskDefinitionFile(task.FullPath),
            () => AppManagerService.RunProcessAsync(
                "schtasks.exe", $"/Change /TN \"{task.FullPath}\" {flag}", TimeSpan.FromSeconds(15),
                AppManagerService.GetOemEncoding()));
    }

    private async Task<(bool Success, string Message)> SetTaskEnabledCoreAsync(
        ScheduledTaskItem task, bool enable, string? taskFile,
        Func<Task<(int Code, string Output, string? Error)>> changeTask)
    {
        if (taskFile is null)
            return (false, "已拒绝更改计划任务：无法读取任务定义文件，不能创建可用的撤销备份。请检查权限后刷新；任务未更改。");

        var title = $"{(enable ? "启用" : "禁用")}计划任务：{task.TaskName}";
        var changeStarted = false;
        try
        {
            // 保持只读句柄直至 RecordAsync 已完成捕获和持久化，防止文件在快照前消失。
            // 进入写操作回调后再释放句柄，避免挡住 schtasks 本身的写入。
            using var definition = new FileStream(taskFile, FileMode.Open, FileAccess.Read, FileShare.Read);
            using (var reader = System.Xml.XmlReader.Create(definition, new System.Xml.XmlReaderSettings
            {
                DtdProcessing = System.Xml.DtdProcessing.Prohibit,
                XmlResolver = null,
                CloseInput = false
            }))
            {
                var document = System.Xml.Linq.XDocument.Load(reader);
                if (document.Root?.Name.LocalName != "Task")
                    throw new InvalidDataException("任务定义内容无效，不能作为撤销备份");
            }

            await _journal.RecordAsync(title, Array.Empty<(HiveKind, string)>(), async () =>
            {
                definition.Dispose();
                changeStarted = true;
                var (code, output, err) = await changeTask();
                if (code != 0)
                    throw new InvalidOperationException(string.IsNullOrWhiteSpace(err)
                        ? (string.IsNullOrWhiteSpace(output) ? $"schtasks.exe 退出码 {code}" : output.Trim())
                        : err.Trim());
            }, new[] { taskFile });

            task.IsEnabled = enable;
            task.StateText = enable ? "已启用" : "已禁用";
            return (true, $"已{(enable ? "启用" : "禁用")}计划任务：{task.TaskName}（已保存撤销备份）");
        }
        catch (Exception ex)
        {
            return (false, changeStarted ? ex.Message
                : $"已拒绝更改计划任务：未能安全保存可用备份，任务未更改。{ex.Message}");
        }
    }

    /// <summary>把任务路径映射到 System32\Tasks 下的定义文件；拿不到时返回 null。</summary>
    private static string? ResolveTaskDefinitionFile(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return null;

        try
        {
            var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var file = Path.Combine(winDir, "System32", "Tasks", fullPath.TrimStart('\\'));
            return File.Exists(file) ? file : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public async Task<(bool Success, string Message)> RunTaskNowAsync(ScheduledTaskItem task)
    {
        var (code, output, err) = await AppManagerService.RunProcessAsync(
            "schtasks.exe", $"/Run /TN \"{task.FullPath}\"", TimeSpan.FromSeconds(15),
            AppManagerService.GetOemEncoding());

        return code == 0
            ? (true, $"已触发立即运行：{task.TaskName}")
            : (false, string.IsNullOrWhiteSpace(err) ? output.Trim() : err.Trim());
    }

    private static (string Publisher, bool IsMicrosoft) InspectBinaryPublisher(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            return ("未知", false);

        try
        {
            var info = FileVersionInfo.GetVersionInfo(exePath);
            var company = info.CompanyName?.Trim() ?? "";
            if (!string.IsNullOrWhiteSpace(company))
            {
                // 写明了别家公司的文件，放在 Windows 目录里也不是微软组件：
                // DriverStore 和 System32 里常有 Intel、Realtek 等厂商的服务程序。
                return (company, company.Contains("Microsoft", StringComparison.OrdinalIgnoreCase));
            }

            // 没有公司名时才参考位置；DriverStore 存放的是各厂商驱动包，不按位置算作微软。
            var name = Path.GetFileNameWithoutExtension(exePath);
            var isMs = name.Contains("Microsoft", StringComparison.OrdinalIgnoreCase)
                       || IsUnderWindowsOutsideDriverStore(exePath);
            return (name, isMs);
        }
        catch (Exception)
        {
            return ("未知", false);
        }
    }

    private static (string Publisher, bool IsMicrosoft) InspectServicePublisher(string exePath, string expandedImg)
    {
        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var system32 = Path.Combine(winDir, "System32");
        var sysWow64 = Path.Combine(winDir, "SysWOW64");

        // 只按“文件名 + 所在目录”双重判定：伪装成 svchost.exe 的第三方服务
        // （例如 C:\Users\Public\svchost.exe -k netsvcs）不能被当成微软组件，
        // 否则“仅显示第三方”过滤会把它藏起来，正好帮了恶意软件的忙。
        if (!string.IsNullOrWhiteSpace(exePath))
        {
            var inSystemDir = exePath.StartsWith(system32 + "\\", StringComparison.OrdinalIgnoreCase)
                              || exePath.StartsWith(sysWow64 + "\\", StringComparison.OrdinalIgnoreCase);

            if (inSystemDir && Path.GetFileName(exePath).Equals("svchost.exe", StringComparison.OrdinalIgnoreCase))
                return ("Microsoft Windows", true);

            // 系统目录里的其它服务程序也要看文件自身的公司名，NVIDIA、Intel、Realtek
            // 等厂商的服务就装在 System32\DriverStore 下，按位置判定会被“仅看第三方”藏起来。
            var (publisher, isMs) = InspectBinaryPublisher(exePath);
            return inSystemDir && isMs ? ("Microsoft Windows", true) : (publisher, isMs);
        }

        // 解析不出 exe 路径时（ImagePath 用变量/引号异常），退回原始 ImagePath 判定
        if (expandedImg.Contains(@"\System32\", StringComparison.OrdinalIgnoreCase)
            && expandedImg.Contains("svchost.exe", StringComparison.OrdinalIgnoreCase))
        {
            return ("Microsoft Windows", true);
        }

        return ("未知", false);
    }

    private static bool IsUnderWindowsOutsideDriverStore(string path)
    {
        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (string.IsNullOrWhiteSpace(winDir)) return false;

        var driverStore = Path.Combine(winDir, "System32", "DriverStore") + "\\";
        return path.StartsWith(winDir.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)
               && !path.StartsWith(driverStore, StringComparison.OrdinalIgnoreCase);
    }
}
