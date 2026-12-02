using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace WinKit.Services;

public sealed record FileOperationEntry(
    string Path,
    string Identity,
    string ResolvedPath,
    FileAttributes Attributes,
    int Depth)
{
    public bool IsDirectory => (Attributes & FileAttributes.Directory) != 0;
    public bool IsReparsePoint => (Attributes & FileAttributes.ReparsePoint) != 0;
}

public sealed class FileOperationPreview
{
    internal FileOperationPreview(string targetPath, FileOperationEntry? root,
        IReadOnlyList<FileOperationEntry> entries, IReadOnlyList<string> issues, string? mutationBlockReason)
    {
        TargetPath = targetPath;
        Root = root;
        Entries = entries;
        Issues = issues;
        MutationBlockReason = mutationBlockReason;
    }

    public string TargetPath { get; }
    public FileOperationEntry? Root { get; }
    public IReadOnlyList<FileOperationEntry> Entries { get; }
    public IReadOnlyList<string> Issues { get; }
    public string? MutationBlockReason { get; }
    public bool IsComplete => Root is not null && Issues.Count == 0;
    public bool CanMutate => IsComplete && string.IsNullOrWhiteSpace(MutationBlockReason);
    public bool IsDirectory => Root?.IsDirectory == true;
    public bool IsReparsePoint => Root?.IsReparsePoint == true;
    public int FileCount => Entries.Count(entry => !entry.IsDirectory);
    public int DirectoryCount => Entries.Count(entry => entry.IsDirectory);
    public int ReparsePointCount => Entries.Count(entry => entry.IsReparsePoint);

    public string ScopeText => !IsDirectory
        ? $"单个文件或链接：{TargetPath}"
        : IsReparsePoint
            ? $"所选目录链接本身：{TargetPath}；不会读取或删除其目标。"
            : $"文件夹及全部后代：{TargetPath}；{FileCount:N0} 个文件/文件链接、{DirectoryCount:N0} 个目录/目录链接。链接仅按链接本身处理，不进入目标。";
}

public sealed record FileOperationFailure(string Path, string Reason);

public sealed record FileOperationResult(
    bool Completed,
    bool Cancelled,
    IReadOnlyList<FileOperationFailure> Failures,
    IReadOnlyList<string> UnremovedPaths)
{
    public string Summary => Cancelled
        ? $"操作已取消，尚有 {UnremovedPaths.Count:N0} 项未删除。"
        : Completed
            ? "目标已删除。"
            : $"部分删除未完成：{Failures.Count:N0} 项失败，{UnremovedPaths.Count:N0} 项仍未删除。";
}

/// <summary>Plans and deletes a path without ever recursing through a reparse point.</summary>
public sealed class FileOperationService
{
    private readonly IFileOperationFileSystem _fileSystem;
    private readonly string[] _protectedTrees;
    private readonly string[] _protectedContainers;
    private readonly string? _selfPath;

    public FileOperationService()
        : this(new PhysicalFileOperationFileSystem(), GetProtectedTrees(),
            [Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)], Environment.ProcessPath)
    {
    }

    internal FileOperationService(IFileOperationFileSystem fileSystem,
        IEnumerable<string>? protectedTrees = null, IEnumerable<string>? protectedContainers = null, string? selfPath = null)
    {
        _fileSystem = fileSystem;
        _protectedTrees = NormalizeRoots(protectedTrees);
        _protectedContainers = NormalizeRoots(protectedContainers);
        _selfPath = NormalizeOptional(selfPath);
    }

    public FileOperationPreview Inspect(string path, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path))
            return new FileOperationPreview("", null, [], ["请先选择或输入文件或文件夹路径。"], "请先选择目标。");

        string target;
        try { target = NormalizePath(_fileSystem.GetFullPath(path.Trim().Trim('"'))); }
        catch (Exception ex)
        {
            return new FileOperationPreview(path, null, [], [$"路径无效：{ex.Message}"], "路径无效。");
        }

        var entries = new List<FileOperationEntry>();
        var issues = new List<string>();
        FileOperationEntry? root = null;
        string? blockReason;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            root = CaptureEntry(target, 0);
            entries.Add(root);
            blockReason = GetMutationBlockReason(target, root);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            issues.Add($"无法读取目标 {target}：{ex.Message}");
            return new FileOperationPreview(target, null, entries, issues, GetMutationBlockReason(target));
        }

        if (root.IsDirectory && !root.IsReparsePoint)
        {
            var pending = new Stack<FileOperationEntry>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var parent = pending.Pop();
                IReadOnlyList<string> children;
                try
                {
                    if (!SameEntry(parent, CaptureEntry(parent.Path, parent.Depth)))
                    {
                        issues.Add($"目录身份发生变化，已停止遍历：{parent.Path}");
                        continue;
                    }
                    children = _fileSystem.EnumerateEntries(parent.Path);
                    if (!SameEntry(parent, CaptureEntry(parent.Path, parent.Depth)))
                    {
                        issues.Add($"遍历期间目录身份发生变化，已停止遍历：{parent.Path}");
                        continue;
                    }
                }
                catch (Exception ex)
                {
                    issues.Add($"无法枚举 {parent.Path}：{ex.Message}");
                    continue;
                }

                foreach (var childPath in children.OrderBy(child => child, StringComparer.OrdinalIgnoreCase))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string child;
                    try { child = NormalizePath(_fileSystem.GetFullPath(childPath)); }
                    catch (Exception ex)
                    {
                        issues.Add($"无法规范化目录项 {childPath}：{ex.Message}");
                        continue;
                    }
                    if (!IsStrictlyWithin(child, target))
                    {
                        issues.Add($"目录项超出所选范围，已停止该分支：{child}");
                        continue;
                    }

                    try
                    {
                        var entry = CaptureEntry(child, parent.Depth + 1);
                        if (!IsWithinOrSame(entry.ResolvedPath, root.ResolvedPath))
                            throw new IOException($"目录项的实际路径超出所选范围：{entry.ResolvedPath}");
                        entries.Add(entry);
                        if (entry.IsDirectory && !entry.IsReparsePoint) pending.Push(entry);
                    }
                    catch (Exception ex)
                    {
                        issues.Add($"无法读取目录项 {child}：{ex.Message}");
                    }
                }
            }
        }

        return new FileOperationPreview(target, root, entries.OrderBy(entry => entry.Depth)
            .ThenBy(entry => entry.Path, StringComparer.OrdinalIgnoreCase).ToArray(), issues.ToArray(), blockReason);
    }

    public bool MatchesCurrent(FileOperationPreview expected, CancellationToken cancellationToken = default)
    {
        if (!expected.IsComplete) return false;
        var current = Inspect(expected.TargetPath, cancellationToken);
        return SameSnapshot(expected, current);
    }

    public FileOperationResult Delete(FileOperationPreview expected, CancellationToken cancellationToken = default)
    {
        if (!expected.CanMutate)
            return FailedBeforeMutation(expected, expected.MutationBlockReason ??
                (expected.Issues.Count > 0 ? string.Join("\n", expected.Issues) : "目标范围不完整，拒绝删除。"));

        FileOperationPreview current;
        try { current = Inspect(expected.TargetPath, cancellationToken); }
        catch (OperationCanceledException) { return CancelledBeforeMutation(expected); }
        if (!current.CanMutate || !SameSnapshot(expected, current))
            return FailedBeforeMutation(expected, "确认后目标或目录范围发生变化，已拒绝删除；请重新查询并确认。" +
                (current.Issues.Count == 0 ? "" : "\n" + string.Join("\n", current.Issues)));

        var failures = new List<FileOperationFailure>();
        var ordered = expected.Entries.OrderByDescending(entry => entry.Depth)
            .ThenBy(entry => entry.IsDirectory ? 1 : 0)
            .ThenBy(entry => entry.Path, StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var entry in ordered)
        {
            if (cancellationToken.IsCancellationRequested) break;
            if (!IsWithinOrSame(entry.Path, expected.TargetPath))
            {
                failures.Add(new(entry.Path, "目录项超出已确认范围，拒绝删除。"));
                continue;
            }

            try
            {
                var now = CaptureEntry(entry.Path, entry.Depth);
                if (!SameEntry(entry, now))
                {
                    failures.Add(new(entry.Path, "目标身份或类型已变化，拒绝删除。"));
                    continue;
                }
                _fileSystem.Delete(entry.Path, now.Attributes, entry.Identity,
                    expected.Root!.ResolvedPath, string.Equals(entry.Path, expected.TargetPath, StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception ex)
            {
                failures.Add(new(entry.Path, ex.Message));
            }
        }

        var unremoved = new List<string>();
        foreach (var entry in ordered)
        {
            if (StillExists(entry.Path)) unremoved.Add(entry.Path);
        }
        var cancelled = cancellationToken.IsCancellationRequested;
        if (cancelled)
            failures.Add(new(expected.TargetPath, "用户取消了删除；已完成的删除无法自动撤销。"));
        var completed = !cancelled && unremoved.Count == 0 && failures.Count == 0;
        return new FileOperationResult(completed, cancelled, failures, unremoved);
    }

    internal static bool SameSnapshot(FileOperationPreview left, FileOperationPreview right)
    {
        if (!string.Equals(left.TargetPath, right.TargetPath, StringComparison.OrdinalIgnoreCase)
            || left.Entries.Count != right.Entries.Count || !left.IsComplete || !right.IsComplete) return false;
        var rightByPath = right.Entries.ToDictionary(entry => entry.Path, StringComparer.OrdinalIgnoreCase);
        return left.Entries.All(entry => rightByPath.TryGetValue(entry.Path, out var candidate) && SameEntry(entry, candidate));
    }

    private FileOperationEntry CaptureEntry(string path, int depth)
    {
        var attributes = _fileSystem.GetAttributes(path);
        var identity = _fileSystem.GetStableIdentity(path, attributes);
        if (string.IsNullOrWhiteSpace(identity)) throw new IOException("文件系统未提供可验证的文件身份。");
        var resolvedPath = NormalizePath(_fileSystem.GetResolvedPath(path, attributes));
        return new FileOperationEntry(path, identity, resolvedPath, attributes, depth);
    }

    private bool StillExists(string path)
    {
        try { _ = _fileSystem.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch { return true; }
    }

    private FileOperationResult FailedBeforeMutation(FileOperationPreview expected, string reason)
        => new(false, false, [new(expected.TargetPath, reason)], expected.Entries.Select(entry => entry.Path).ToArray());

    private FileOperationResult CancelledBeforeMutation(FileOperationPreview expected)
        => new(false, true, [], expected.Entries.Select(entry => entry.Path).ToArray());

    private string? GetMutationBlockReason(string path, FileOperationEntry? targetRoot = null)
    {
        var policyPaths = targetRoot is { IsReparsePoint: false }
            ? new[] { path, targetRoot.ResolvedPath }
            : [path];
        foreach (var candidate in policyPaths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (candidate.StartsWith(@"\\.\", StringComparison.OrdinalIgnoreCase)
                || candidate.StartsWith(@"\\?\GLOBALROOT\", StringComparison.OrdinalIgnoreCase))
                return "设备命名空间目标不允许删除。";

            var volumeRoot = NormalizeOptional(_fileSystem.GetPathRoot(candidate));
            if (volumeRoot is not null && string.Equals(candidate, volumeRoot, StringComparison.OrdinalIgnoreCase))
                return "禁止删除卷根目录。";

            foreach (var protectedTree in _protectedTrees)
            {
                if (IsWithinOrSame(candidate, protectedTree) || IsWithinOrSame(protectedTree, candidate))
                    return $"目标位于系统或应用关键目录范围内：{protectedTree}";
            }
            foreach (var protectedContainer in _protectedContainers)
            {
                if (IsWithinOrSame(protectedContainer, candidate))
                    return $"禁止删除包含当前用户配置的目录：{protectedContainer}";
            }
            if (_selfPath is not null && IsWithinOrSame(_selfPath, candidate))
                return "目标包含 WinKit 当前程序，禁止删除。";
        }
        return null;
    }

    private static bool SameEntry(FileOperationEntry left, FileOperationEntry right)
        => string.Equals(left.Path, right.Path, StringComparison.OrdinalIgnoreCase)
            && string.Equals(left.Identity, right.Identity, StringComparison.Ordinal)
            && string.Equals(left.ResolvedPath, right.ResolvedPath, StringComparison.OrdinalIgnoreCase)
            && left.IsDirectory == right.IsDirectory
            && left.IsReparsePoint == right.IsReparsePoint;

    private static bool IsStrictlyWithin(string path, string parent)
        => !string.Equals(path, parent, StringComparison.OrdinalIgnoreCase) && IsWithinOrSame(path, parent);

    private static bool IsWithinOrSame(string path, string parent)
    {
        if (string.Equals(path, parent, StringComparison.OrdinalIgnoreCase)) return true;
        var prefix = parent.EndsWith(Path.DirectorySeparatorChar) || parent.EndsWith(Path.AltDirectorySeparatorChar)
            ? parent : parent + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizePath(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full);
        return string.Equals(full, root, StringComparison.OrdinalIgnoreCase)
            ? full : Path.TrimEndingDirectorySeparator(full);
    }

    private static string? NormalizeOptional(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try { return NormalizePath(path); }
        catch { return null; }
    }

    private static string[] NormalizeRoots(IEnumerable<string>? paths)
        => paths?.Select(NormalizeOptional).Where(path => path is not null).Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray() ?? [];

    private static IEnumerable<string> GetProtectedTrees()
    {
        yield return Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.System);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFilesX86);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
    }
}

internal interface IFileOperationFileSystem
{
    string GetFullPath(string path);
    string? GetPathRoot(string path);
    FileAttributes GetAttributes(string path);
    IReadOnlyList<string> EnumerateEntries(string directory);
    string GetStableIdentity(string path, FileAttributes attributes);
    string GetResolvedPath(string path, FileAttributes attributes);
    void Delete(string path, FileAttributes attributes, string expectedIdentity, string expectedRootResolvedPath, bool isRoot);
}

internal sealed class PhysicalFileOperationFileSystem(Action<string>? beforeDisposition = null) : IFileOperationFileSystem
{
    private const uint DeleteAccess = 0x00010000;
    private const uint FileReadAttributes = 0x80;
    private const uint OpenExisting = 3;
    private const int FileDispositionInfoClass = 4;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;

    public string GetFullPath(string path) => Path.GetFullPath(path);
    public string? GetPathRoot(string path) => Path.GetPathRoot(path);
    public FileAttributes GetAttributes(string path) => File.GetAttributes(path);
    public IReadOnlyList<string> EnumerateEntries(string directory) => Directory.EnumerateFileSystemEntries(directory).ToArray();

    public string GetStableIdentity(string path, FileAttributes attributes)
    {
        using var handle = OpenPath(path, attributes, FileReadAttributes);
        return GetStableIdentity(handle);
    }

    public string GetResolvedPath(string path, FileAttributes attributes)
    {
        using var handle = OpenPath(path, attributes, FileReadAttributes);
        return GetResolvedPath(handle);
    }

    public void Delete(string path, FileAttributes attributes, string expectedIdentity, string expectedRootResolvedPath, bool isRoot)
    {
        // Open and mark the exact file object for deletion through one handle.
        // OPEN_REPARSE_POINT means a symlink/junction is unlinked, never followed.
        using var handle = OpenPath(path, attributes, DeleteAccess | FileReadAttributes, FileShare.ReadWrite);
        var resolvedBeforePins = GetResolvedPath(handle);
        using var parents = new DirectoryPins(resolvedBeforePins);
        var currentIdentity = GetStableIdentity(handle);
        if (!string.Equals(expectedIdentity, currentIdentity, StringComparison.Ordinal))
            throw new IOException("目标身份在删除时发生变化，已拒绝删除。");
        var currentResolvedPath = NormalizeFinalPath(GetResolvedPath(handle));
        if (!SamePath(currentResolvedPath, resolvedBeforePins))
            throw new IOException("固定父目录期间目标实际路径发生变化，已拒绝删除。");
        if (isRoot
            ? !string.Equals(currentResolvedPath, expectedRootResolvedPath, StringComparison.OrdinalIgnoreCase)
            : !IsPathWithinOrSame(currentResolvedPath, expectedRootResolvedPath))
            throw new IOException("目标的实际路径已超出所选范围，已拒绝删除。");

        beforeDisposition?.Invoke(path);
        var disposition = new FileDispositionInfo { DeleteFile = true };
        if (!SetFileInformationByHandle(handle, FileDispositionInfoClass, ref disposition, sizeof(byte)))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法删除目标项。");
        // Commit the delete while every ancestor is still pinned.
        handle.Dispose();
    }

    private sealed class DirectoryPins : IDisposable
    {
        private readonly List<SafeFileHandle> _handles = [];

        internal DirectoryPins(string resolvedPath)
        {
            var paths = new Stack<string>();
            for (var parent = Path.GetDirectoryName(resolvedPath); !string.IsNullOrEmpty(parent);
                parent = Path.GetDirectoryName(parent))
                paths.Push(parent);
            try
            {
                while (paths.TryPop(out var path))
                {
                    var handle = OpenPath(path, FileAttributes.Directory, FileReadAttributes, FileShare.ReadWrite);
                    _handles.Add(handle);
                    if (!GetFileInformationByHandle(handle, out var info))
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "无法固定目标的父目录。");
                    if ((info.FileAttributes & FileAttributes.Directory) == 0
                        || (info.FileAttributes & FileAttributes.ReparsePoint) != 0
                        || !SamePath(GetResolvedPath(handle), path))
                        throw new IOException("固定父目录期间路径发生变化或出现链接，已拒绝删除。");
                }
            }
            catch { Dispose(); throw; }
        }

        public void Dispose()
        {
            for (var index = _handles.Count - 1; index >= 0; index--) _handles[index].Dispose();
            _handles.Clear();
        }
    }

    private static bool SamePath(string left, string right) =>
        string.Equals(Path.TrimEndingDirectorySeparator(left), Path.TrimEndingDirectorySeparator(right),
            StringComparison.OrdinalIgnoreCase);

    private static SafeFileHandle OpenPath(string path, FileAttributes attributes, uint desiredAccess,
        FileShare share = FileShare.ReadWrite | FileShare.Delete)
    {
        var flags = FileFlagOpenReparsePoint | ((attributes & FileAttributes.Directory) != 0 ? FileFlagBackupSemantics : 0);
        var handle = CreateFile(path, desiredAccess, share,
            IntPtr.Zero, OpenExisting, flags, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new Win32Exception(error, "无法打开目标以核验文件身份。");
        }
        return handle;
    }

    private static string GetStableIdentity(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法读取目标文件身份。");
        return $"{info.VolumeSerialNumber:X8}:{info.FileIndexHigh:X8}{info.FileIndexLow:X8}";
    }

    private static string GetResolvedPath(SafeFileHandle handle)
    {
        var buffer = new StringBuilder(512);
        var length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
        if (length == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "无法核验目标的实际路径。");
        if (length >= buffer.Capacity)
        {
            buffer = new StringBuilder(checked((int)length + 1));
            length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
            if (length == 0 || length >= buffer.Capacity)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法核验目标的实际路径。");
        }
        return NormalizeFinalPath(buffer.ToString());
    }

    private static string NormalizeFinalPath(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) path = @"\\" + path[8..];
        else if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = path[4..];
        return Path.GetFullPath(path);
    }

    private static bool IsPathWithinOrSame(string path, string parent)
    {
        if (string.Equals(path, parent, StringComparison.OrdinalIgnoreCase)) return true;
        var prefix = parent.EndsWith(Path.DirectorySeparatorChar) || parent.EndsWith(Path.AltDirectorySeparatorChar)
            ? parent : parent + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string fileName, uint desiredAccess, FileShare shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation information);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int fileInformationClass,
        ref FileDispositionInfo fileInformation, uint bufferSize);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint pathLength, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileDispositionInfo
    {
        [MarshalAs(UnmanagedType.U1)]
        public bool DeleteFile;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public FileAttributes FileAttributes;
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
}
