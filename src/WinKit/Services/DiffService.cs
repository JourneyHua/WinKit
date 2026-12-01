using System.IO;
using System.Security.Cryptography;

namespace WinKit.Services;

public enum DiffKind
{
    OnlyLeft,
    OnlyRight,
    ContentDiffers,
    NewerLeft,
    NewerRight,
    Same,
    Unknown,
    // 兼容已有调用方；读取失败也是“未能比较”，不能作为相同或不同的证据。
    Unreadable = Unknown
}

public sealed class DiffEntry
{
    public string RelativePath { get; init; } = "";
    public DiffKind Kind { get; init; }
    public long? LeftSize { get; init; }
    public long? RightSize { get; init; }
    public DateTime LeftTime { get; init; }
    public DateTime RightTime { get; init; }
    public bool IsFolder { get; init; }
    public string Detail { get; init; } = "";

    public string KindText => Kind switch
    {
        DiffKind.OnlyLeft => "仅左侧",
        DiffKind.OnlyRight => "仅右侧",
        DiffKind.ContentDiffers => "内容不同",
        DiffKind.NewerLeft => "左侧较新",
        DiffKind.NewerRight => "右侧较新",
        DiffKind.Unknown => "未能比较",
        _ => "相同"
    };

    public string LeftSizeText => LeftSize is { } size ? IsFolder ? "目录" : ThisPcService.FormatSize(size) : "—";
    public string RightSizeText => RightSize is { } size ? IsFolder ? "目录" : ThisPcService.FormatSize(size) : "—";
    public string LeftTimeText => LeftTime == default ? "" : LeftTime.ToString("yyyy-MM-dd HH:mm");
    public string RightTimeText => RightTime == default ? "" : RightTime.ToString("yyyy-MM-dd HH:mm");

    /// <summary>
    /// 合并列：原先「左侧大小 + 右侧大小 + 左侧时间 + 右侧时间」占 4 列共 440px，
    /// 把「相对路径」挤到 142px（而操作列 230px 比路径还宽）。
    /// </summary>
    public string LeftDetail => Combine(LeftSizeText, LeftTimeText);
    public string RightDetail => Combine(RightSizeText, RightTimeText);

    private static string Combine(string size, string time)
    {
        if (string.IsNullOrWhiteSpace(time)) return size;
        if (size is "—" or "") return time;
        return $"{size} · {time}";
    }
}

/// <summary>目录/文件的统一描述：FileInfo.Length 对目录会抛异常，必须自己区分。</summary>
internal sealed class ScanEntry
{
    public string FullPath { get; init; } = "";
    public long Length { get; init; }
    public DateTime LastWriteTime { get; init; }
    public bool IsDirectory { get; init; }
}

public sealed class DiffScanCoverage
{
    public int Scanned { get; internal set; }
    public int Skipped { get; internal set; }
    public int Failed { get; internal set; }
    public bool Finished { get; internal set; }
    public bool Complete => Finished && Skipped == 0 && Failed == 0;
    public string Text => $"已扫 {Scanned} · 跳过 {Skipped} · 失败 {Failed}" + (Finished ? "" : " · 未完成");
}

public sealed record DiffComparisonResult(List<DiffEntry> Entries, string? Error,
    DiffScanCoverage LeftCoverage, DiffScanCoverage RightCoverage)
{
    public bool Complete => Error is null && LeftCoverage.Complete && RightCoverage.Complete;
    public string CoverageText => $"左侧：{LeftCoverage.Text}；右侧：{RightCoverage.Text}";
}

/// <summary>
/// 文件/文件夹对比。
/// 默认按「大小 + 最后写入时间」快速比较（不读内容，几万个文件也很快）；
/// 开关打开后对大小相同的文件都算 SHA-256（不论时间是否相同），确认内容是否真的相同。
/// </summary>
public sealed class DiffService
{
    public (List<DiffEntry> Entries, string? Error) Compare(
        string left, string right, bool recursive = true, bool compareHash = false,
        Action<string>? progress = null, CancellationToken token = default)
    {
        var result = CompareDetailed(left, right, recursive, compareHash, progress, token);
        return (result.Entries, result.Error);
    }

    public DiffComparisonResult CompareDetailed(
        string left,
        string right,
        bool recursive = true,
        bool compareHash = false,
        Action<string>? progress = null,
        CancellationToken token = default)
    {
        var entries = new List<DiffEntry>();
        var leftCoverage = new DiffScanCoverage();
        var rightCoverage = new DiffScanCoverage();
        DiffComparisonResult Result(string? error) => new(entries, error, leftCoverage, rightCoverage);
        try
        {
            token.ThrowIfCancellationRequested();
            var leftIsFile = File.Exists(left);
            var rightIsFile = File.Exists(right);
            if (!leftIsFile && !Directory.Exists(left))
            {
                leftCoverage.Failed++; leftCoverage.Finished = true;
                return Result($"左侧路径不存在或无法访问：{left}");
            }
            if (!rightIsFile && !Directory.Exists(right))
            {
                rightCoverage.Failed++; rightCoverage.Finished = true;
                return Result($"右侧路径不存在或无法访问：{right}");
            }

            if (leftIsFile || rightIsFile)
            {
                if (!leftIsFile || !rightIsFile)
                    return Result("两个路径必须都是文件或都是文件夹");
                progress?.Invoke("正在对比文件…");
                if ((File.GetAttributes(left) & FileAttributes.ReparsePoint) != 0) leftCoverage.Skipped++;
                if ((File.GetAttributes(right) & FileAttributes.ReparsePoint) != 0) rightCoverage.Skipped++;
                if (leftCoverage.Skipped + rightCoverage.Skipped > 0)
                {
                    entries.Add(new DiffEntry { RelativePath = Path.GetFileName(left), Kind = DiffKind.Unknown,
                        Detail = "所选文件包含链接，未读取其目标；请直接选择目标文件后重试。" });
                    leftCoverage.Finished = rightCoverage.Finished = true;
                    return Result("链接文件未比较，结果不完整");
                }
                leftCoverage.Scanned++;
                rightCoverage.Scanned++;
                var pair = ComparePair(ToEntry(new FileInfo(left)), ToEntry(new FileInfo(right)),
                    Path.GetFileName(left), compareHash, token);
                entries.Add(pair);
                if (pair.Kind == DiffKind.Unknown) { leftCoverage.Failed++; rightCoverage.Failed++; }
                leftCoverage.Finished = rightCoverage.Finished = true;
            }
            else
            {
                var leftMap = WalkDirectory(left, recursive, progress, token, entries, "左侧", leftCoverage);
                var rightMap = WalkDirectory(right, recursive, progress, token, entries, "右侧", rightCoverage);
                var allKeys = leftMap.Keys.Union(rightMap.Keys, StringComparer.OrdinalIgnoreCase)
                    .OrderBy(k => k, StringComparer.OrdinalIgnoreCase);
                var hashComparisons = 0;
                foreach (var key in allKeys)
                {
                    token.ThrowIfCancellationRequested();
                    var inLeft = leftMap.TryGetValue(key, out var l);
                    var inRight = rightMap.TryGetValue(key, out var r);
                    if (inLeft && inRight)
                    {
                        if (compareHash && !l!.IsDirectory && !r!.IsDirectory && ++hashComparisons % 2000 == 1)
                            progress?.Invoke($"正在校验内容（第 {hashComparisons} 项）：{key}");
                        var pair = ComparePair(l!, r!, key, compareHash, token);
                        entries.Add(pair);
                        if (pair.Kind == DiffKind.Unknown) { leftCoverage.Failed++; rightCoverage.Failed++; }
                        continue;
                    }

                    // 对侧遍历不完整时，缺少一条记录不能作为“不存在”的证据。
                    var missingSideComplete = inLeft ? rightCoverage.Complete : leftCoverage.Complete;
                    entries.Add(new DiffEntry
                    {
                        RelativePath = key,
                        Kind = !missingSideComplete ? DiffKind.Unknown : inLeft ? DiffKind.OnlyLeft : DiffKind.OnlyRight,
                        Detail = missingSideComplete ? "" : $"{(inLeft ? "右侧" : "左侧")}扫描不完整，无法确认是否存在；请排除读取问题后重新对比。",
                        LeftSize = l?.Length,
                        RightSize = r?.Length,
                        LeftTime = l?.LastWriteTime ?? default,
                        RightTime = r?.LastWriteTime ?? default,
                        IsFolder = (l ?? r)!.IsDirectory
                    });
                }
            }
            token.ThrowIfCancellationRequested();
            var unknown = entries.Count(e => e.Kind == DiffKind.Unknown);
            return Result(unknown == 0 ? null : $"{unknown} 项未能比较，结果不完整；请查看“未能比较”行的说明后重试。");
        }
        catch (OperationCanceledException)
        {
            return Result("已取消对比");
        }
        catch (Exception ex)
        {
            if (!leftCoverage.Finished) leftCoverage.Failed++;
            if (!rightCoverage.Finished) rightCoverage.Failed++;
            return Result(ex.Message);
        }
    }

    private static ScanEntry ToEntry(FileInfo info)
    {
        var isDir = (info.Attributes & FileAttributes.Directory) != 0;
        return new ScanEntry
        {
            FullPath = info.FullName,
            Length = isDir ? 0 : info.Length,
            LastWriteTime = info.LastWriteTime,
            IsDirectory = isDir
        };
    }

    private static DiffEntry ComparePair(ScanEntry l, ScanEntry r, string key, bool compareHash, CancellationToken token)
    {
        if (l.IsDirectory != r.IsDirectory)
        {
            return new DiffEntry
            {
                RelativePath = key,
                Kind = DiffKind.ContentDiffers,
                LeftSize = l.Length,
                RightSize = r.Length,
                LeftTime = l.LastWriteTime,
                RightTime = r.LastWriteTime
            };
        }

        if (l.IsDirectory)
        {
            return new DiffEntry
            {
                RelativePath = key,
                Kind = DiffKind.Same,
                LeftSize = 0,
                RightSize = 0,
                LeftTime = l.LastWriteTime,
                RightTime = r.LastWriteTime,
                IsFolder = true
            };
        }

        DiffKind kind;
        var detail = "";
        if (l.Length != r.Length)
        {
            kind = DiffKind.ContentDiffers;
        }
        else if (compareHash)
        {
            var leftHash = HashFile(l.FullPath, token);
            var rightHash = HashFile(r.FullPath, token);
            if (leftHash is null || rightHash is null)
            {
                kind = DiffKind.Unknown;
                detail = $"{(leftHash is null && rightHash is null ? "两侧" : leftHash is null ? "左侧" : "右侧")}文件无法读取，尚不能确认内容；请检查访问权限或文件占用后重新对比。";
            }
            else if (leftHash != rightHash) kind = DiffKind.ContentDiffers;
            else
            {
                kind = DiffKind.Same;
                if (l.LastWriteTime != r.LastWriteTime) detail = "内容相同，修改时间不同";
            }
        }
        else if (l.LastWriteTime == r.LastWriteTime)
        {
            kind = DiffKind.Same;
        }
        else
        {
            kind = l.LastWriteTime > r.LastWriteTime ? DiffKind.NewerLeft : DiffKind.NewerRight;
        }

        return new DiffEntry
        {
            RelativePath = key,
            Kind = kind,
            Detail = detail,
            LeftSize = l.Length,
            RightSize = r.Length,
            LeftTime = l.LastWriteTime,
            RightTime = r.LastWriteTime
        };
    }

    private static Dictionary<string, ScanEntry> WalkDirectory(
        string root, bool recursive, Action<string>? progress, CancellationToken token,
        List<DiffEntry> issues, string side, DiffScanCoverage coverage)
    {
        var map = new Dictionary<string, ScanEntry>(StringComparer.OrdinalIgnoreCase);
        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var pending = new Stack<string>();
        pending.Push(rootFull);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = false,
            AttributesToSkip = 0,
            ReturnSpecialDirectories = false
        };
        void Report(string path, string reason, bool skipped = false)
        {
            if (skipped) coverage.Skipped++; else coverage.Failed++;
            issues.Add(new DiffEntry
            {
                RelativePath = Path.GetRelativePath(rootFull, path),
                Kind = DiffKind.Unknown,
                Detail = $"{side}：{reason}；扫描不完整，请检查后重新对比。"
            });
        }
        try
        {
            if ((File.GetAttributes(rootFull) & FileAttributes.ReparsePoint) != 0)
            {
                Report(rootFull, "根目录是链接，未展开", skipped: true);
                coverage.Finished = true;
                return map;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Report(rootFull, ex.Message);
            coverage.Finished = true;
            return map;
        }
        while (pending.TryPop(out var directory))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                foreach (var info in new DirectoryInfo(directory).EnumerateFileSystemInfos("*", options))
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        var isDirectory = (info.Attributes & FileAttributes.Directory) != 0;
                        if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                        {
                            Report(info.FullName, "链接未展开，以免越出所选范围", skipped: true);
                            continue;
                        }
                        map[Path.GetRelativePath(rootFull, info.FullName)] = new ScanEntry
                        {
                            FullPath = info.FullName,
                            Length = isDirectory ? 0 : ((FileInfo)info).Length,
                            LastWriteTime = info.LastWriteTime,
                            IsDirectory = isDirectory
                        };
                        coverage.Scanned++;
                        if (recursive && isDirectory) pending.Push(info.FullName);
                        if (map.Count % 2000 == 0) progress?.Invoke($"已扫描 {map.Count} 项：{rootFull}");
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                    {
                        Report(info.FullName, ex.Message);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                Report(directory, ex.Message);
            }
        }
        coverage.Finished = true;
        progress?.Invoke($"{(coverage.Complete ? "扫描完成" : "部分扫描完成")}：{rootFull}，{coverage.Text}");
        return map;
    }

    public static string? HashFile(string path, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            // 在整个校验期间拒绝并发写入，避免把正在变化的内容判成相同。
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                64 * 1024, FileOptions.SequentialScan);
            return HashStream(stream, token);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    internal static string HashStream(Stream stream, CancellationToken token)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var read = stream.Read(buffer, 0, buffer.Length);
            token.ThrowIfCancellationRequested();
            if (read == 0) break;
            sha.AppendData(buffer, 0, read);
        }
        return Convert.ToHexString(sha.GetHashAndReset());
    }

    /// <summary>按差异类型统计，供界面汇总行使用。</summary>
    public static string Summarize(IReadOnlyList<DiffEntry> entries, bool compareHash = false)
    {
        var noDifference = compareHash ? "当前范围内未发现差异（已校验内容）" : "当前范围内大小与修改时间一致（未校验内容）";
        if (entries.Count == 0) return "当前范围内未发现文件或差异";

        var onlyLeft = entries.Count(e => e.Kind == DiffKind.OnlyLeft);
        var onlyRight = entries.Count(e => e.Kind == DiffKind.OnlyRight);
        var differs = entries.Count(e => e.Kind == DiffKind.ContentDiffers);
        var newerL = entries.Count(e => e.Kind == DiffKind.NewerLeft);
        var newerR = entries.Count(e => e.Kind == DiffKind.NewerRight);

        var parts = new List<string>();
        var unknown = entries.Count(e => e.Kind == DiffKind.Unknown);
        if (unknown > 0) parts.Add($"未能比较 {unknown}（结果不完整）");
        if (differs > 0) parts.Add($"内容不同 {differs}");
        if (onlyLeft > 0) parts.Add($"仅左侧 {onlyLeft}");
        if (onlyRight > 0) parts.Add($"仅右侧 {onlyRight}");
        if (newerL > 0) parts.Add($"左侧较新 {newerL}");
        if (newerR > 0) parts.Add($"右侧较新 {newerR}");

        return parts.Count == 0 ? noDifference : string.Join(" · ", parts);
    }
}
