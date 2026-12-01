using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using WinKit.Core;

namespace WinKit.Services;

public sealed class NetworkAdapterInfo
{
    public string Name { get; init; } = "";
    public string TypeText { get; init; } = "";
    public string StatusText { get; init; } = "";
    public string Ipv4Text { get; init; } = "";
    public string GatewayText { get; init; } = "";
    public string DnsText { get; init; } = "";
    public bool IsUp { get; init; }
}

public sealed class PingResult
{
    public string Target { get; init; } = "";
    public string Label { get; init; } = "";
    public int Sent { get; init; }
    public int Received { get; init; }
    public long MinMs { get; init; }
    public long AvgMs { get; init; }
    public long MaxMs { get; init; }
    public string LossText => Sent == 0 ? "" : $"{Sent - Received}/{Sent} 丢包";
    public string LatencyText => Received == 0 ? "无响应" : $"{AvgMs} ms（{MinMs}~{MaxMs}）";
    public string Level => Received == 0 ? "bad" : AvgMs > 150 ? "warn" : "ok";
}

public sealed class TcpResult
{
    public string Label { get; init; } = "";
    public string Target { get; init; } = "";
    public int Port { get; init; }
    public bool Ok { get; init; }
    public long ElapsedMs { get; init; }
    public string ResultText => Ok ? $"{ElapsedMs} ms" : "连接失败";
    public string Level => !Ok ? "bad" : ElapsedMs > 800 ? "warn" : "ok";
}

public sealed class DnsResult
{
    public string Domain { get; init; } = "";
    public string Addresses { get; init; } = "";
    public long ElapsedMs { get; init; }
    public bool Ok { get; init; }
    public string ResultText => Ok ? $"{ElapsedMs} ms" : "解析失败";
    public string Level => !Ok ? "bad" : ElapsedMs > 500 ? "warn" : "ok";
}

public sealed class WifiInfo
{
    public string Ssid { get; init; } = "";
    public string State { get; init; } = "";
    public string Signal { get; init; } = "";
    public string RadioType { get; init; } = "";
    public string Channel { get; init; } = "";
    public string ReceiveRate { get; init; } = "";
    public string TransmitRate { get; init; } = "";
    public bool Connected { get; init; }
    public bool LocationPermissionRequired { get; init; }
}

public sealed class ProxyInfo
{
    public bool Enabled { get; init; }
    public string Server { get; init; } = "";
    public string AutoConfigUrl { get; init; } = "";
    public string Bypass { get; init; } = "";
    public string StatusText => Enabled ? "已启用" : "未启用";
}

/// <summary>
/// 网络诊断：网卡/DNS/网关、延迟与丢包、DNS 解析耗时、Wi-Fi 信号、系统代理。
/// 本模块会主动发包：Ping、TCP 443 连通性检查与 DNS 解析。
/// </summary>
public sealed class NetworkDiagnosticService
{
    private const string InternetSettings = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";

    private static readonly string[] FilterDriverMarkers =
    {
        "-QoS Packet Scheduler", "-WFP ", "-Native WiFi Filter", "-Virtual WiFi Filter",
        "-Hyper-V Virtual Switch Extension", "-Microsoft Kernel Debug Network Adapter"
    };

    public List<NetworkAdapterInfo> LoadAdapters()
    {
        var list = new List<NetworkAdapterInfo>();

        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            if (nic.OperationalStatus == OperationalStatus.NotPresent) continue;

            // 过滤驱动会以“网卡名-QoS Packet Scheduler-0000”这种伪接口出现在枚举里，没有地址也没有网关
            if (FilterDriverMarkers.Any(m => nic.Name.Contains(m, StringComparison.OrdinalIgnoreCase))) continue;

            var props = nic.GetIPProperties();
            var ipv4 = props.UnicastAddresses
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                .Select(a => a.Address.ToString())
                .ToList();

            var gateways = props.GatewayAddresses
                .Where(g => g.Address.AddressFamily == AddressFamily.InterNetwork)
                .Select(g => g.Address.ToString())
                .ToList();

            var dns = props.DnsAddresses
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork)
                .Select(a => a.ToString())
                .ToList();

            // 既没有 IPv4 也没有网关的条目对诊断没有意义
            if (ipv4.Count == 0 && gateways.Count == 0) continue;

            list.Add(new NetworkAdapterInfo
            {
                Name = nic.Name,
                TypeText = nic.NetworkInterfaceType switch
                {
                    NetworkInterfaceType.Wireless80211 => "无线",
                    NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet => "有线",
                    NetworkInterfaceType.Ppp => "拨号",
                    NetworkInterfaceType.Tunnel => "隧道",
                    _ => nic.NetworkInterfaceType.ToString()
                },
                StatusText = nic.OperationalStatus switch
                {
                    OperationalStatus.Up => "已连接",
                    OperationalStatus.Down => "未连接",
                    _ => nic.OperationalStatus.ToString()
                },
                Ipv4Text = ipv4.Count == 0 ? "—" : string.Join(", ", ipv4),
                GatewayText = gateways.Count == 0 ? "—" : string.Join(", ", gateways),
                DnsText = dns.Count == 0 ? "—" : string.Join(", ", dns),
                IsUp = nic.OperationalStatus == OperationalStatus.Up
            });
        }

        return list
            .OrderByDescending(a => a.IsUp)
            .ThenBy(a => a.Name, StringComparer.CurrentCulture)
            .ToList();
    }

    public async Task<List<PingResult>> PingAsync(IReadOnlyList<(string Label, string Host)> targets, int count = 4)
    {
        var tasks = targets.Select(async target =>
        {
            var (label, host) = target;
            var times = new List<long>();
            var received = 0;

            try
            {
                using var ping = new Ping();
                for (var i = 0; i < count; i++)
                {
                    try
                    {
                        var reply = await ping.SendPingAsync(host, 1500).ConfigureAwait(false);
                        if (reply.Status == IPStatus.Success)
                        {
                            received++;
                            times.Add(reply.RoundtripTime);
                        }
                    }
                    catch (Exception)
                    {
                        // 单次失败按丢包计
                    }
                }
            }
            catch (Exception)
            {
                // 目标不可达
            }

            return new PingResult
            {
                Target = host,
                Label = label,
                Sent = count,
                Received = received,
                MinMs = times.Count == 0 ? 0 : times.Min(),
                MaxMs = times.Count == 0 ? 0 : times.Max(),
                AvgMs = times.Count == 0 ? 0 : (long)times.Average()
            };
        });

        return (await Task.WhenAll(tasks).ConfigureAwait(false)).ToList();
    }

    public async Task<List<TcpResult>> TcpCheckAsync(IReadOnlyList<(string Label, string Host, int Port)> targets, int timeoutMs = 3000)
    {
        var tasks = targets.Select(async target =>
        {
            var (label, host, port) = target;
            var watch = Stopwatch.StartNew();
            var ok = false;

            try
            {
                using var client = new System.Net.Sockets.TcpClient();
                using var cts = new CancellationTokenSource(timeoutMs);
                await client.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
                ok = client.Connected;
            }
            catch (Exception)
            {
                ok = false;
            }

            watch.Stop();
            return new TcpResult
            {
                Label = label,
                Target = host,
                Port = port,
                Ok = ok,
                ElapsedMs = watch.ElapsedMilliseconds
            };
        });

        return (await Task.WhenAll(tasks).ConfigureAwait(false)).ToList();
    }

    public async Task<List<DnsResult>> DnsBenchmarkAsync(IReadOnlyList<string> domains)
    {
        var tasks = domains.Select(async domain =>
        {
            var watch = Stopwatch.StartNew();
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var addresses = await Dns.GetHostAddressesAsync(domain, timeout.Token).ConfigureAwait(false);
                watch.Stop();

                var text = string.Join(", ", addresses
                    .Where(a => a.AddressFamily == AddressFamily.InterNetwork)
                    .Select(a => a.ToString())
                    .Take(3));

                return new DnsResult
                {
                    Domain = domain,
                    Addresses = string.IsNullOrWhiteSpace(text) ? "无 IPv4 记录" : text,
                    ElapsedMs = watch.ElapsedMilliseconds,
                    Ok = true
                };
            }
            catch (Exception)
            {
                watch.Stop();
                return new DnsResult { Domain = domain, ElapsedMs = watch.ElapsedMilliseconds, Ok = false };
            }
        });

        return (await Task.WhenAll(tasks).ConfigureAwait(false)).ToList();
    }

    public WifiInfo LoadWifi()
    {
        var (code, output, error) = AppManagerService.RunProcessAsync(
            "netsh.exe", "wlan show interfaces", TimeSpan.FromSeconds(8), AppManagerService.GetOemEncoding())
            .GetAwaiter().GetResult();

        if (code != 0)
        {
            var parsed = ParseWifiOutput($"{output}\n{error}");
            if (parsed.LocationPermissionRequired) return parsed;
            // 控制台多行帮助和错误原文不作为卡片状态，避免撑坏页面。
            return new WifiInfo { State = $"Wi-Fi 详情读取失败（错误码 {code}），请稍后重试。" };
        }

        return ParseWifiOutput(output);
    }

    internal static WifiInfo ParseWifiOutput(string output)
    {
        var info = new WifiInfo();

        try
        {
            var locationDenied = output.Contains("位置权限", StringComparison.OrdinalIgnoreCase)
                || output.Contains("位置服务", StringComparison.OrdinalIgnoreCase)
                || output.Contains("位置访问", StringComparison.OrdinalIgnoreCase)
                || output.Contains("位置信息", StringComparison.OrdinalIgnoreCase)
                || output.Contains("location permission", StringComparison.OrdinalIgnoreCase)
                || output.Contains("location service", StringComparison.OrdinalIgnoreCase);
            var accessDenied = output.Contains("error 5", StringComparison.OrdinalIgnoreCase)
                || output.Contains("错误 5", StringComparison.OrdinalIgnoreCase)
                || output.Contains("错误5", StringComparison.OrdinalIgnoreCase)
                || output.Contains("access is denied", StringComparison.OrdinalIgnoreCase)
                || output.Contains("access denied", StringComparison.OrdinalIgnoreCase)
                || output.Contains("拒绝访问", StringComparison.OrdinalIgnoreCase)
                || output.Contains("requires elevation", StringComparison.OrdinalIgnoreCase);
            if (locationDenied || accessDenied)
            {
                return new WifiInfo
                {
                    State = locationDenied
                        ? "需要位置权限才能读取 Wi-Fi 详情，请检查位置设置。"
                        : "Wi-Fi 详情访问被拒，请先检查位置权限。",
                    LocationPermissionRequired = true
                };
            }

            if (string.IsNullOrWhiteSpace(output))
            {
                return new WifiInfo { State = "未检测到无线网卡" };
            }

            string? Read(string key)
            {
                foreach (var line in output.Split('\n'))
                {
                    var trimmed = line.Trim();
                    var idx = trimmed.IndexOf(':');
                    if (idx < 0 || !trimmed[..idx].Trim().Equals(key, StringComparison.OrdinalIgnoreCase)) continue;
                    return trimmed[(idx + 1)..].Trim();
                }

                return null;
            }

            var state = Read("状态") ?? Read("State") ?? "";
            var ssid = Read("SSID") ?? "";
            var signal = Read("信号") ?? Read("Signal") ?? "";
            var radio = Read("无线电类型") ?? Read("Radio type") ?? "";
            // netsh 的速率键自带单位（中文 "接收速率(Mbps)" / "传输速率 (Mbps)"，英文 "Receive rate (Mbps)"），中文信道键是 "通道"
            static string WithMbps(string? value) => string.IsNullOrWhiteSpace(value) ? "" : $"{value} Mbps";
            var channel = Read("通道") ?? Read("信道") ?? Read("Channel") ?? "";
            var receive = WithMbps(Read("接收速率(Mbps)") ?? Read("接收速率 (Mbps)") ?? Read("Receive rate (Mbps)"));
            var transmit = WithMbps(Read("传输速率 (Mbps)") ?? Read("传输速率(Mbps)") ?? Read("Transmit rate (Mbps)"));

            var connected = state.Equals("已连接", StringComparison.OrdinalIgnoreCase)
                || state.Equals("connected", StringComparison.OrdinalIgnoreCase);
            return new WifiInfo
            {
                Ssid = connected ? ssid : "",
                State = connected ? "已连接"
                    : state.Equals("disconnected", StringComparison.OrdinalIgnoreCase) ? "未连接"
                    : string.IsNullOrWhiteSpace(state) ? "未检测到无线网卡或无线服务未运行" : state,
                Signal = connected ? signal : "",
                RadioType = connected ? radio : "",
                Channel = connected ? channel : "",
                ReceiveRate = connected ? receive : "",
                TransmitRate = connected ? transmit : "",
                Connected = connected
            };
        }
        catch (Exception)
        {
            return info;
        }
    }

    public ProxyInfo LoadProxy()
    {
        var path = RegPath.Hkcu(InternetSettings);
        var enabled = (Reg.GetInt(path, "ProxyEnable") ?? 0) == 1;

        return new ProxyInfo
        {
            Enabled = enabled,
            Server = Reg.GetString(path, "ProxyServer") ?? "",
            AutoConfigUrl = Reg.GetString(path, "AutoConfigURL") ?? "",
            Bypass = Reg.GetString(path, "ProxyOverride") ?? ""
        };
    }

    /// <summary>
    /// 执行网络修复命令。两页网络入口共用此 30 秒执行预算和结果格式。
    /// RunProcessAsync 并发读两个流并在超时后杀进程，避免 UI 线程被 netsh/ipconfig 长时间占住。
    /// </summary>
    public Task<(bool Ok, string Message)> RunAsync(string fileName, params string[] args)
    {
        var arguments = string.Join(" ", args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a));
        return RunCommandAsync(fileName, arguments);
    }

    public async Task<(bool Ok, string Message)> RunCommandAsync(string fileName, string arguments)
    {
        // 仅允许这三项修复；权限、系统工具路径、执行预算与结果口径都集中在这里。
        var command = string.Join(" ", arguments.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();
        var (title, requiresAdmin) = (fileName.ToLowerInvariant(), command) switch
        {
            ("ipconfig.exe", "/flushdns") => ("刷新 DNS 缓存", false),
            ("netsh.exe", "winsock reset") => ("重置 Winsock", true),
            ("netsh.exe", "int ip reset") => ("重置 TCP/IP", true),
            _ => ("", false)
        };
        if (title.Length == 0) return (false, "不支持的网络修复命令。");
        if (requiresAdmin && Native.RequireAdmin(title) is { } adminNeeded)
            return (false, adminNeeded);

        var toolPath = System.IO.Path.Combine(Environment.SystemDirectory, fileName);
        var (code, output, err) = await AppManagerService.RunProcessAsync(
            toolPath, command, TimeSpan.FromSeconds(30), AppManagerService.GetOemEncoding()).ConfigureAwait(false);
        if (code == 0)
            return (true, requiresAdmin ? $"{title} 完成，需要重启电脑才完全生效。" : $"{title} 完成。");

        var text = string.Join("\n", new[] { output, err }.Where(t => !string.IsNullOrWhiteSpace(t))).Trim();
        if (text.Length > 2000) text = text[..2000] + "\n（输出已截断）";
        return (false, $"{title} 未完成（错误码 {code}）" + (text.Length == 0 ? "。" : $"：\n{text}"));
    }
}
