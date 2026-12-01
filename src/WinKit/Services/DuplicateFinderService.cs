using System.IO;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using WinKit.Core;

namespace WinKit.Services;

public sealed class DuplicateFile
{
    public string FullPath { get; init; } = "";
    public long Size { get; init; }
    public DateTime Modified { get; init; }
    public string? PhysicalIdentity { get; init; }
    public uint? HardLinkCount { get; init; }
    public string SizeText => ThisPcService.FormatSize(Size);
    public string ModifiedText => Modified == default ? "" : Modified.ToString("yyyy-MM-dd HH:mm");
    public string Folder => Path.GetDirectoryName(FullPath) ?? "";
}

public sealed class DuplicateGroup : ObservableObject
{
    private bool _isExpanded;

    public string Hash { get; init; } = "";
    public long Size { get; init; }
    public List<DuplicateFile> Files { get; init; } = new();

    public bool IsExpanded
    {
        get => _isExpanded;
        set => Set(ref _isExpanded, value);
    }

    public int Count => Files.Count;

    /// <summary>保留排序首份后的逻辑体积估计；额外硬链接或身份未知的文件不计入。实际磁盘释放还受压缩/稀疏文件影响。</summary>
    public long WastedBytes => Files.Skip(1)
        .Where(file => file.PhysicalIdentity is not null && file.HardLinkCount == 1)
        .Sum(file => file.Size);

    public string SizeText => ThisPcService.FormatSize(Size);
    public string WastedText => $"逻辑估计 {ThisPcService.FormatSize(WastedBytes)}";
    public string CountText => $"{Files.Count} 份";
}

public sealed record DuplicateCleanupResult(IReadOnlyList<string> MovedPaths, IReadOnlyList<string> Failures)
{
    public bool Ok => MovedPaths.Count > 0 && Failures.Count == 0;
    public string Message => Failures.Count == 0
        ? $"已将 {MovedPaths.Count} 个文件移入回收站"
        : $"已移入回收站 {MovedPaths.Count} 个，{Failures.Count} 项未处理，请查看原因";
}

/// <summary>
/// 重复文件检测：三级过滤（大小 → 头部 64KB → 全文件 SHA-256），
/// 只有最终哈希相同的才算重复，不做“同名即重复”这种误判。
/// </summary>
public sealed class DuplicateFinderService
{
    private const int HeadBytes = 64 * 1024;

    public (List<DuplicateGroup> Groups, string? Error) Find(
        IEnumerable<string> roots,
        long minSize = 1024,
        bool includeHidden = false,
        Action<string>? progress = null,
        CancellationToken token = default)
    {
        var groups = new List<DuplicateGroup>();
        var identityUnavailable = 0;

        var validRoots = roots
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(NormalizePath)
            .OfType<string>()
            .Where(r => Directory.Exists(r) || File.Exists(r))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (validRoots.Count == 0) return (groups, "请至少选择一个存在的扫描目录");

        try
        {
            var bySize = new Dictionary<long, List<string>>();
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var root in validRoots)
            {
                foreach (var file in Enumerate(root, includeHidden, token))
                {
                    token.ThrowIfCancellationRequested();

                    var path = NormalizePath(file.FullName);
                    if (path is null || !seenPaths.Add(path)) continue;

                    long size;
                    try { size = file.Length; } catch (Exception) { continue; }
                    if (size < minSize) continue;

                    if (!bySize.TryGetValue(size, out var list))
                    {
                        list = new List<string>();
                        bySize[size] = list;
                    }

                    list.Add(path);
                }
            }

            // 大小唯一的文件不可能重复：只为同大小的候选打开文件读取卷/文件 ID，不必逐个打开目录里的每个文件。
            var identities = new Dictionary<string, FileIdentity?>(StringComparer.OrdinalIgnoreCase);
            var candidates = new List<(long Size, List<string> Paths)>();
            foreach (var (size, sameSize) in bySize)
            {
                if (sameSize.Count < 2) continue;

                // 相同卷/文件 ID 的路径只是同一物理文件的别名，不是独立副本；分组只在同一大小内进行，组内去重即可。
                var seenIdentities = new HashSet<string>(StringComparer.Ordinal);
                var distinct = new List<string>();
                foreach (var path in sameSize)
                {
                    token.ThrowIfCancellationRequested();
                    var identity = ReadIdentity(path);
                    if (identity is null) { identityUnavailable++; continue; }
                    if (!seenIdentities.Add(identity.Key)) continue;
                    identities[path] = identity;
                    distinct.Add(path);
                }

                if (distinct.Count > 1) candidates.Add((size, distinct));
            }

            var totalCandidates = candidates.Sum(c => c.Paths.Count);
            progress?.Invoke($"按大小筛选出 {candidates.Count} 组 / {totalCandidates} 个候选文件，开始校验内容…");

            var processed = 0;
            foreach (var (size, paths) in candidates)
            {
                token.ThrowIfCancellationRequested();

                // 第二级：头部 64KB 相同的才可能重复
                var byHead = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (var path in paths)
                {
                    token.ThrowIfCancellationRequested();
                    var head = HashHead(path);
                    if (head is null) continue;

                    if (!byHead.TryGetValue(head, out var list))
                    {
                        list = new List<string>();
                        byHead[head] = list;
                    }

                    list.Add(path);
                }

                foreach (var group in byHead.Values.Where(v => v.Count > 1))
                {
                    token.ThrowIfCancellationRequested();

                    // 第三级：整文件 SHA-256
                    var byFull = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                    foreach (var path in group)
                    {
                        token.ThrowIfCancellationRequested();
                        // 身份和完整内容来自同一只禁止写入/替换的句柄；扫描后被替换的路径不参与分组。
                        var verified = HashVerified(path, size, identities[path], token);
                        if (verified is null) continue;
                        var (full, identity) = verified.Value;
                        identities[path] = identity;

                        if (!byFull.TryGetValue(full, out var list))
                        {
                            list = new List<string>();
                            byFull[full] = list;
                        }

                        list.Add(path);
                    }

                    foreach (var (hash, files) in byFull)
                    {
                        if (files.Count < 2) continue;

                        var groupFiles = new List<DuplicateFile>();
                        foreach (var path in files.Distinct(StringComparer.OrdinalIgnoreCase)
                                     .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                        {
                            DateTime modified = default;
                            try { modified = File.GetLastWriteTime(path); } catch (Exception) { }

                            groupFiles.Add(new DuplicateFile
                            {
                                FullPath = path,
                                Size = size,
                                Modified = modified,
                                PhysicalIdentity = identities[path]?.Key,
                                HardLinkCount = identities[path]?.LinkCount
                            });
                        }

                        if (groupFiles.Count > 1)
                            groups.Add(new DuplicateGroup { Hash = hash, Size = size, Files = groupFiles });
                    }

                    processed++;
                    if (processed % 20 == 0) progress?.Invoke($"已校验 {processed} 组…");
                }
            }

            token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            return (SortBySavings(groups), "已取消扫描");
        }
        catch (Exception ex)
        {
            return (SortBySavings(groups), ex.Message);
        }

        return (SortBySavings(groups), identityUnavailable == 0 ? null : $"{identityUnavailable} 个文件无法确认卷/文件 ID，未计入独立副本与体积估计");
    }

    // 取消或出错时返回的部分结果也按可省空间排序，与完整结果一致。
    private static List<DuplicateGroup> SortBySavings(List<DuplicateGroup> groups) => groups
        .OrderByDescending(g => g.WastedBytes)
        .ThenByDescending(g => g.Size)
        .ToList();

    internal static string? NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim().Trim('"')));
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static IEnumerable<FileInfo> Enumerate(string root, bool includeHidden, CancellationToken token)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(root); }
        catch (Exception) { yield break; }
        // 链接不参与内容分组，也不沿目录连接点走出用户选择的范围。
        var skip = FileAttributes.ReparsePoint | (includeHidden ? FileAttributes.None : FileAttributes.System | FileAttributes.Hidden);
        if ((attributes & skip) != 0) yield break;
        if ((attributes & FileAttributes.Directory) == 0)
        {
            yield return new FileInfo(root);
            yield break;
        }

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            ReturnSpecialDirectories = false,
            AttributesToSkip = skip
        };

        IEnumerator<FileInfo>? enumerator = null;
        try
        {
            enumerator = new DirectoryInfo(root).EnumerateFiles("*", options).GetEnumerator();
        }
        catch (Exception)
        {
            yield break;
        }

        using (enumerator)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();

                FileInfo? current;
                try
                {
                    if (!enumerator.MoveNext()) break;
                    current = enumerator.Current;
                }
                catch (Exception)
                {
                    break;
                }

                yield return current;
            }
        }
    }

    private static string? HashHead(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var buffer = new byte[(int)Math.Min(stream.Length, HeadBytes)];
            // 单次 Read 允许短读；读满预期头部，避免相同文件被分进不同候选组。
            stream.ReadExactly(buffer);
            return Convert.ToHexString(SHA1.HashData(buffer));
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static string Summarize(IReadOnlyList<DuplicateGroup> groups)
    {
        if (groups.Count == 0) return "没有发现重复文件";

        var files = groups.Sum(g => g.Count);
        var wasted = groups.Sum(g => g.WastedBytes);

        return $"发现 {groups.Count} 组内容重复，涉及 {files} 个独立文件；保留每组首份的逻辑体积估计 {ThisPcService.FormatSize(wasted)}（不计额外硬链接/身份未知项，实际磁盘释放可能更少）";
    }

    internal sealed record FileIdentity(string Key, uint LinkCount);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo
    {
        public ulong VolumeSerialNumber;
        public ulong FileIdLow;
        public ulong FileIdHigh;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HandleFileInfo
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass,
        out FileIdInfo information, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out HandleFileInfo information);

    internal static FileIdentity? ReadIdentity(string path)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return ReadIdentity(stream.SafeFileHandle);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    private static FileIdentity? ReadIdentity(SafeFileHandle handle)
    {
        // FILE_ID_INFO 保留完整 128 位 ID，不能用路径或截断 ID 猜 ReFS/NTFS 的物理身份。
        if (!GetFileInformationByHandleEx(handle, 18, out var id, (uint)Marshal.SizeOf<FileIdInfo>()) ||
            !GetFileInformationByHandle(handle, out var info) || info.NumberOfLinks == 0 ||
            (info.Attributes & (uint)(FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return null;
        return new FileIdentity($"{id.VolumeSerialNumber:X16}:{id.FileIdHigh:X16}{id.FileIdLow:X16}", info.NumberOfLinks);
    }

    internal static (string Hash, FileIdentity Identity)? HashVerified(string path, long expectedSize,
        FileIdentity? expectedIdentity, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                64 * 1024, FileOptions.SequentialScan);
            var identity = ReadIdentity(stream.SafeFileHandle);
            if (identity is null || expectedIdentity is null || identity.Key != expectedIdentity.Key || stream.Length != expectedSize) return null;
            return (DiffService.HashStream(stream, token), identity);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    public const string AutomaticRecycleUnavailableReason =
        "自动回收已关闭：系统回收接口按路径操作，无法保证回收的仍是已验证文件。请定位文件，在资源管理器中核查后手动处理。";

    public static bool CanAutomaticallyRecycle => false;

    /// <summary>公开 Shell 回收接口不能绑定已验证的句柄；在有可靠身份约束前一律拒绝自动回收。</summary>
    public static DuplicateCleanupResult MoveToRecycleBin(
        IEnumerable<string> paths, string keepPath, long expectedSize, string expectedHash)
    {
        var failures = paths.Select(path => NormalizePath(path) ?? path)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => $"未处理：{path}\n{AutomaticRecycleUnavailableReason}").ToList();
        if (failures.Count == 0) failures.Add(AutomaticRecycleUnavailableReason);
        return new DuplicateCleanupResult(Array.Empty<string>(), failures);
    }

}
