using System.Collections.ObjectModel;
using System.Windows;
using WinKit.Core;
using WinKit.Services;

namespace WinKit.ViewModels;

public sealed class NetworkViewModel : ObservableObject, IModule
{
    private readonly NetworkDiagnosticService _service = new();
    private readonly Action<string> _status;
    private readonly Action<bool>? _setBusy;
    private readonly Func<bool> _canMutate;
    private bool _isBusy;
    private string _summary = "点击「刷新」检测网络";
    private WifiInfo _wifi = new() { State = "尚未检测" };
    private ProxyInfo _proxy = new();

    public NetworkViewModel(Action<string> status, Action<bool>? setBusy = null, Func<bool>? canMutate = null)
    {
        _status = status;
        _setBusy = setBusy;
        _canMutate = canMutate ?? (() => true);

        Adapters = new ObservableCollection<NetworkAdapterInfo>();
        Pings = new ObservableCollection<PingResult>();
        TcpResults = new ObservableCollection<TcpResult>();
        DnsResults = new ObservableCollection<DnsResult>();

        RefreshCommand = new RelayCommand(() => _ = RefreshAsync(), () => !IsBusy);
        FlushDnsCommand = new RelayCommand(() => _ = RunRepairAsync("刷新 DNS 缓存", "ipconfig.exe", "/flushdns"), () => CanRepair);
        ResetWinsockCommand = new RelayCommand(ResetWinsock, () => CanRepair);
        ResetTcpCommand = new RelayCommand(ResetTcp, () => CanRepair);
        OpenNetworkSettingsCommand = new RelayCommand(() => Open("ms-settings:network"));
        OpenLocationSettingsCommand = new RelayCommand(() => Open("ms-settings:privacy-location"));
        OpenHostsCommand = new RelayCommand(OpenHosts);
        CopyDnsCommand = new RelayCommand(CopyDns, () => Adapters.Any(HasDns));
        Adapters.CollectionChanged += (_, _) => CopyDnsCommand.RaiseCanExecuteChanged();
    }

    public ObservableCollection<NetworkAdapterInfo> Adapters { get; }
    public ObservableCollection<PingResult> Pings { get; }
    public ObservableCollection<TcpResult> TcpResults { get; }
    public ObservableCollection<DnsResult> DnsResults { get; }

    public RelayCommand RefreshCommand { get; }
    public RelayCommand FlushDnsCommand { get; }
    public RelayCommand ResetWinsockCommand { get; }
    public RelayCommand ResetTcpCommand { get; }
    public RelayCommand OpenNetworkSettingsCommand { get; }
    public RelayCommand OpenLocationSettingsCommand { get; }
    public RelayCommand OpenHostsCommand { get; }
    public RelayCommand CopyDnsCommand { get; }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!Set(ref _isBusy, value)) return;
            RefreshCommand.RaiseCanExecuteChanged();
            FlushDnsCommand.RaiseCanExecuteChanged();
            ResetWinsockCommand.RaiseCanExecuteChanged();
            ResetTcpCommand.RaiseCanExecuteChanged();
            OnPropertyChanged(nameof(EmptyStateText));
        }
    }

    public string EmptyStateText => IsBusy ? "正在检测…" : "暂无数据，请点击「刷新」检测";

    public string SummaryText
    {
        get => _summary;
        private set => Set(ref _summary, value);
    }

    public WifiInfo Wifi
    {
        get => _wifi;
        private set => Set(ref _wifi, value);
    }

    public ProxyInfo Proxy
    {
        get => _proxy;
        private set => Set(ref _proxy, value);
    }

    public void Refresh() => _ = RefreshAsync();

    private async Task RefreshAsync()
    {
        if (IsBusy) return;
        IsBusy = true;

        try
        {
            SetError(null);
            SummaryText = "正在检测网络…";
            _status(SummaryText);
            Adapters.Clear();
            Pings.Clear();
            TcpResults.Clear();
            DnsResults.Clear();

            // 本地 Wi-Fi/代理读取与主动检测独立；每组目标由服务并行执行。
            var wifiTask = Task.Run(() => _service.LoadWifi());
            var proxyTask = Task.Run(() => _service.LoadProxy());
            var adapters = await Task.Run(() => _service.LoadAdapters());
            foreach (var adapter in adapters) Adapters.Add(adapter);

            var gateway = adapters
                .Where(a => a.IsUp)
                .Select(a => a.GatewayText)
                .FirstOrDefault(g => !string.IsNullOrWhiteSpace(g) && g != "—");

            var targets = new List<(string Label, string Host)>();
            if (!string.IsNullOrWhiteSpace(gateway))
                targets.Add(("网关", gateway!.Split(',')[0].Trim()));
            targets.Add(("阿里 DNS", "223.5.5.5"));
            targets.Add(("Google DNS", "8.8.8.8"));

            var pingTask = _service.PingAsync(targets);
            // DNS 先于使用同域名的 TCP 检测，避免本轮 TCP 预热 DNS 缓存；系统已有缓存仍然有效。
            var dnsTask = _service.DnsBenchmarkAsync(new[] { "www.baidu.com", "www.microsoft.com", "github.com" });
            var dns = await dnsTask;
            foreach (var item in dns) DnsResults.Add(item);

            // ICMP 与 DNS/TCP 链并发；TCP 自身仍保留各目标 3 秒预算。
            var tcpTask = _service.TcpCheckAsync(new[]
            {
                ("百度 443", "www.baidu.com", 443),
                ("微软 443", "www.microsoft.com", 443),
                ("GitHub 443", "github.com", 443)
            });
            await Task.WhenAll(pingTask, tcpTask, wifiTask, proxyTask);
            var pings = await pingTask;
            var tcp = await tcpTask;
            Wifi = await wifiTask;
            Proxy = await proxyTask;
            foreach (var ping in pings) Pings.Add(ping);
            foreach (var item in tcp) TcpResults.Add(item);

            var upCount = adapters.Count(a => a.IsUp);
            var badPing = pings.Count(p => p.Received == 0);
            var badTcp = tcp.Count(t => !t.Ok);
            var slowDns = dns.Count(d => !d.Ok || d.ElapsedMs > 500);

            SummaryText = $"{upCount} 个网卡已连接 · " +
                          (badTcp == 0 ? "外网连通正常" : $"{badTcp}/{tcp.Count} 个站点连不上") +
                          (badPing == 0 ? " · ICMP 正常" : " · ICMP 被拦截或无响应") +
                          (slowDns == 0 ? " · DNS 解析正常" : $" · {slowDns} 个域名解析慢或失败");

            _status("网络诊断完成");
        }
        catch (Exception ex)
        {
            SummaryText = "网络诊断未完成，请重试";
            SetError($"网络诊断失败：{ex.Message}");
            _status(ErrorText);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanRepair => !IsBusy && _canMutate();

    private async Task RunRepairAsync(string title, string fileName, params string[] args)
    {
        if (!CanRepair) return;
        IsBusy = true;

        try
        {
            _setBusy?.Invoke(true);
            SetError(null);
            _status($"正在执行：{title}…（最多 30 秒）");
            var (ok, message) = await _service.RunAsync(fileName, args);
            _status(message);
            if (!ok) SetError(message);
        }
        catch (Exception ex)
        {
            _status($"{title} 失败：{ex.Message}");
            SetError(ex.Message);
        }
        finally
        {
            try { _setBusy?.Invoke(false); }
            finally { IsBusy = false; }
        }
    }

    private void ResetWinsock()
    {
        if (!CanRepair) return;
        var confirm = ConfirmRepair(
            "将执行 netsh winsock reset 重置 Winsock 目录。\n\n" +
            "这会移除第三方 LSP（部分 VPN/杀毒的网络组件），需要重启电脑才完全生效。确定继续吗？",
            "重置 Winsock");

        if (confirm != MessageBoxResult.OK) return;

        _ = RunRepairAsync("重置 Winsock", "netsh.exe", "winsock", "reset");
    }

    private void ResetTcp()
    {
        if (!CanRepair) return;
        var confirm = ConfirmRepair(
            "将执行 netsh int ip reset 重置 TCP/IP 协议栈。\n\n" +
            "需要重启电脑才完全生效。确定继续吗？",
            "重置 TCP/IP");

        if (confirm != MessageBoxResult.OK) return;

        _ = RunRepairAsync("重置 TCP/IP", "netsh.exe", "int", "ip", "reset");
    }

    private static MessageBoxResult ConfirmRepair(string message, string title)
        => Application.Current?.MainWindow is { } owner
            ? MessageBox.Show(owner, message, title, MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel)
            : MessageBox.Show(message, title, MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);

    private void OpenHosts()
    {
        var hostsPath = System.IO.Path.Combine(Environment.SystemDirectory, "drivers", "etc", "hosts");
        var notepadPath = System.IO.Path.Combine(Environment.SystemDirectory, "notepad.exe");
        if (!Native.OpenPath(notepadPath, $"\"{hostsPath}\""))
        {
            SetError("无法用记事本打开 hosts 文件。");
            _status(ErrorText);
            return;
        }
        SetError("");
        _status("已请求用记事本打开 hosts 文件");
    }

    private static bool HasDns(NetworkAdapterInfo adapter)
        => adapter.IsUp && !string.IsNullOrWhiteSpace(adapter.DnsText) && adapter.DnsText != "—";

    private void CopyDns()
    {
        var text = string.Join("\n", Adapters
            .Where(HasDns)
            .Select(a => $"{a.Name}：{a.DnsText}"));

        if (string.IsNullOrWhiteSpace(text)) return;

        try
        {
            Clipboard.SetText(text);
            SetError("");
            _status("已复制 DNS 服务器列表");
        }
        catch (Exception ex)
        {
            SetError("复制失败：" + ex.Message);
        }
    }

    private void Open(string target)
    {
        if (!Native.OpenPath(target))
        {
            SetError($"无法打开：{target}");
            _status(ErrorText);
            return;
        }
        SetError("");
        _status(target == "ms-settings:privacy-location" ? "已打开位置设置" : "已打开网络设置");
    }

    private string _errorText = "";

    /// <summary>页面级错误：失败时统一由 ErrorBar 展示，不再只靠底部状态栏一行灰字。</summary>
    public string ErrorText
    {
        get => _errorText;
        private set
        {
            if (Set(ref _errorText, value)) OnPropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(_errorText);

    public void SetError(string? message) => ErrorText = message ?? "";
}
