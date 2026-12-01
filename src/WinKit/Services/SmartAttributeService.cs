using System.IO;
using System.Text.Json;

namespace WinKit.Services;

/// <summary>一条 SMART 属性。值都是 0~255 的归一化分数，低才是坏；原始值(raw)是厂商定义的计数，看它才知道到底发生了多少次。</summary>
public sealed class SmartAttributeItem
{
    public int Id { get; init; }
    public string Name { get; init; } = "";
    public int Value { get; init; }
    public int Worst { get; init; }
    public int Threshold { get; init; }
    public string RawText { get; init; } = "";
    public string Level { get; init; } = "ok";

    public string LevelText => Level switch
    {
        "bad" => "临界",
        "warn" => "注意",
        "unknown" => "含义未知",
        _ => "正常"
    };
}

/// <summary>一块物理磁盘的 SMART 明细。Attributes 为空时 Error 会说清原因（多半是控制器不透传）。</summary>
public sealed class SmartDiskItem
{
    public int Index { get; init; }
    public string Model { get; init; } = "";
    public string PredictText { get; init; } = "不可用";
    public List<SmartAttributeItem> Attributes { get; init; } = new();
    public string? Error { get; init; }

    public string DisplayName => $"{Model}（磁盘 {Index}）";

    public string SummaryText => Attributes.Count == 0
        ? "没有可读的 SMART 属性"
        : $"{Attributes.Count} 条属性，其中 {Attributes.Count(a => a.Level is "warn" or "bad")} 条需要注意，{Attributes.Count(a => a.Level == "unknown")} 条含义未映射";
}

/// <summary>
/// 读 SMART 原始属性表。
///
/// 走 root\wmi 的 MSStorageDriver_FailurePredictData/Thresholds：Windows 把控制器透传上来的
/// 512 字节原样丢在这里，需要自己按 ATA 的属性块格式解析（从偏移 2 开始，每 12 字节一条）。
/// 这条路只有管理员能用，且只对 ATA/AHCI 直连盘有效——USB 外置盘、RAID 卡后面的盘、
/// 虚拟盘和使用 NVMe 协议的盘基本都读不到，那就是「不支持」，不是程序出错。
/// </summary>
public sealed class SmartAttributeService
{

    /// <summary>导出目录：和体检报告分开，免得「导出 CSV」混进 Markdown 报告里。</summary>
    public static string ExportDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinKit", "Exports");

    /// <summary>
    /// 把「读不到」翻译成人话。WMI 的失败信息有三种长相：真的抛在 stderr 里、
    /// 被 SilentlyContinue 吞掉只剩空数组、或者干脆退出码非零。三种都要落到一句用户能懂的提示上。
    /// </summary>
    private static string ExplainFailure(int code, string? err)
    {
        var detail = err?.Trim() ?? "";
        if (detail.Contains("Access is denied", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("拒绝访问", StringComparison.Ordinal)
            || detail.Contains("Access denied", StringComparison.OrdinalIgnoreCase))
        {
            return "读取 SMART 原始属性需要管理员权限：请以管理员身份运行 WinKit";
        }

        if (detail.Length == 0 || code == 0)
        {
            return "没有读到任何物理磁盘的 SMART 数据：多半是权限不足（WMI 存储类被挡），"
                + "请以管理员身份运行 WinKit；也可能是这台机器的存储控制器不提供该接口";
        }

        return $"powershell 退出码 {code}：{detail}";
    }

    public async Task<(List<SmartDiskItem> Disks, string? Error)> LoadAsync()
    {
        var (code, output, err) = await SmartQueryService.Shared.ReadAsync().ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(output))
            return (new List<SmartDiskItem>(), ExplainFailure(code, err));

        var (disks, error) = ParseDisks(output);
        return (disks, error ?? (code != 0 || !string.IsNullOrWhiteSpace(err) ? ExplainFailure(code, err) : null));
    }

    internal static (List<SmartDiskItem> Disks, string? Error) ParseDisks(string output)
    {
        try
        {
            using var document = JsonDocument.Parse(output);
            var root = document.RootElement;
            var statusRows = Enumerate(root, "smart").ToList();
            var dataRows = Enumerate(root, "data").ToList();
            var thresholdRows = Enumerate(root, "thresholds").ToList();
            var devices = Enumerate(root, "devices").ToList();
            var disks = new List<SmartDiskItem>();
            foreach (var disk in devices)
            {
                var index = ReadInt(disk, "index");
                var model = ReadString(disk, "model");
                var pnp = ReadString(disk, "pnp").Trim();
                // 同一 PNP 被多个设备占用时，不把同一组属性或预测位分给不同磁盘。
                if (devices.Count(d => ReadString(d, "pnp").Trim().Equals(pnp, StringComparison.OrdinalIgnoreCase)) != 1) pnp = "";
                var instance = MatchInstance(pnp, dataRows.Select(d => ReadString(d, "inst")));
                var thresholdInstance = MatchInstance(pnp, thresholdRows.Select(d => ReadString(d, "inst")));
                var block = instance is null ? Array.Empty<byte>() : DecodeBase64(ReadString(dataRows.Single(d =>
                    ReadString(d, "inst").Equals(instance, StringComparison.OrdinalIgnoreCase)), "bytes"));
                var limit = thresholdInstance is null || !string.Equals(instance, thresholdInstance, StringComparison.OrdinalIgnoreCase)
                    ? null : DecodeBase64(ReadString(thresholdRows.Single(d =>
                        ReadString(d, "inst").Equals(thresholdInstance, StringComparison.OrdinalIgnoreCase)), "bytes"));
                var attributes = Parse(block, limit);
                var statusInstance = MatchInstance(pnp, statusRows.Select(d => ReadString(d, "instance")));
                var prediction = statusInstance is null ? null : ReadNullableBool(statusRows.Single(d =>
                    ReadString(d, "instance").Equals(statusInstance, StringComparison.OrdinalIgnoreCase)), "predict");
                disks.Add(new SmartDiskItem
                {
                    Index = index,
                    Model = string.IsNullOrWhiteSpace(model) ? $"磁盘 {index}" : model.Trim(),
                    PredictText = prediction switch { true => "预测将故障", false => "未预测故障", _ => "不可用" },
                    Attributes = attributes,
                    Error = attributes.Count > 0 ? null : "这块盘的控制器没有透传 SMART 原始数据（USB 外置、RAID、虚拟盘和 NVMe 常见），只能看「磁盘健康」页的汇总结论"
                });
            }
            if (disks.Count == 0) return (new List<SmartDiskItem>(), "未能读取物理磁盘；请刷新重试，必要时使用厂商工具核实。");
            return (disks.OrderBy(d => d.Index).ToList(), null);
        }
        catch (Exception ex)
        {
            return (new List<SmartDiskItem>(), $"解析 SMART 数据失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 按 ATA 的属性块格式解析：偏移 0~1 是版本号，之后每 12 字节一条属性——
    /// [0] 属性 ID、[1..2] 状态标志、[3] 当前值、[4] 最差值、[5..10] 原始值(小端)、[11] 保留。
    /// 阈值块结构相同，就阈值放在 [1]。ID 为 0 的是填充，跳过。
    /// </summary>
    public static List<SmartAttributeItem> Parse(byte[] data, byte[]? thresholds)
    {
        var limits = new Dictionary<int, int>();
        if (thresholds is { Length: > 13 })
        {
            for (var offset = 2; offset + 12 <= Math.Min(thresholds.Length, 362); offset += 12)
            {
                var id = thresholds[offset];
                if (id == 0) continue;
                limits[id] = thresholds[offset + 1];
            }
        }

        var result = new List<SmartAttributeItem>();
        if (data.Length < 14) return result;

        // ATA 表只有 30 个属性槽；512 字节的余下部分是离线状态、能力和校验和。
        for (var offset = 2; offset + 12 <= Math.Min(data.Length, 362); offset += 12)
        {
            var id = data[offset];
            if (id == 0) continue;

            var value = data[offset + 3];
            var worst = data[offset + 4];

            // 原始值是 6 字节小端：偏移 +5 的那个字节是最低位，所以按位左移拼起来
            long raw = 0;
            for (var i = 0; i < 6; i++) raw |= (long)data[offset + 5 + i] << (8 * i);

            var threshold = limits.TryGetValue(id, out var limit) ? limit : 0;
            result.Add(new SmartAttributeItem
            {
                Id = id,
                Name = NameOf(id),
                Value = value,
                Worst = worst,
                Threshold = threshold,
                RawText = FormatRaw(id, raw, data[offset + 5]),
                Level = LevelOf(id, value, threshold, raw)
            });
        }

        return result;
    }

    private static string LevelOf(int id, int value, int threshold, long raw)
    {
        // 归一化值跌破阈值是「厂家自己说该换了」
        if (threshold > 0 && value <= threshold) return value <= Math.Max(1, threshold / 2) ? "bad" : "warn";

        // 这几项原始值不为 0 就代表已经发生过坏道/不可纠正错误，哪怕归一化值还很高也值得看一眼
        return id switch
        {
            5 or 197 or 198 when raw > 0 => "warn",
            187 or 199 when raw > 0 => "warn",
            173 or 177 or 231 or 233 => "unknown",
            _ => "ok"
        };
    }

    private static string FormatRaw(int id, long raw, byte lowByte) => id switch
    {
        9 => $"{raw & 0xFFFFFFFF} 小时",
        194 or 190 => $"{lowByte} °C",
        5 or 197 or 198 or 199 or 187 => $"{raw} 个",
        173 or 177 or 231 or 233 => $"{raw}（厂商定义；寿命含义未知）",
        _ => raw.ToString()
    };

    private static string NameOf(int id) => id switch
    {
        1 => "底层读取错误率",
        2 => "吞吐性能",
        3 => "主轴起转时间",
        4 => "启停次数",
        5 => "重映射扇区数",
        7 => "寻道错误率",
        8 => "寻道时间性能",
        9 => "通电时间",
        10 => "主轴重试次数",
        12 => "通电次数",
        13 => "软读取错误率",
        22 => "氦气液位",
        184 => "端到端错误",
        187 => "报告不可纠正错误",
        188 => "超时命令数",
        190 => "气流温度",
        191 => "冲击错误率",
        192 => "紧急断电次数",
        193 => "磁头加载卸载次数",
        194 => "温度",
        196 => "重分配事件数",
        197 => "当前待映射扇区",
        198 => "脱机不可纠正扇区",
        199 => "UDMA CRC 错误",
        173 or 177 or 231 or 233 => $"厂商属性 {id}（未映射）",
        241 => "主机写入总量",
        242 => "主机读取总量",
        _ => $"属性 {id}"
    };

    internal static string? MatchInstance(string pnp, IEnumerable<string> instances)
        => SmartQueryService.MatchInstance(pnp, instances);

    private static byte[] DecodeBase64(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return Array.Empty<byte>();

        try
        {
            return Convert.FromBase64String(text);
        }
        catch (FormatException)
        {
            return Array.Empty<byte>();
        }
    }

    private static IEnumerable<JsonElement> Enumerate(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value)) yield break;

        switch (value.ValueKind)
        {
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray()) yield return item;
                break;
            // ConvertTo-Json 遇到单元素数组会退化成一个对象，这里吃掉这个坑
            case JsonValueKind.Object:
                yield return value;
                break;
        }
    }

    private static string ReadString(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    private static int ReadInt(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : -1;

    private static bool? ReadNullableBool(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };
    }
}
