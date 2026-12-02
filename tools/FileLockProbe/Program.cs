using System.IO;
using System.Windows;
using WinKit.Services;
using WinKit.ViewModels;

if (args.Length == 1 && string.Equals(args[0], "--native", StringComparison.OrdinalIgnoreCase))
{
    NativeFixtures.Run();
    return;
}

var passed = 0;
Run("directory traversal stops at reparse points and deletes only selected descendants", TestReparseBoundary);
Run("root reparse point is deleted as a link without visiting its target", TestReparseRoot);
Run("partial deletion reports failures and every unremoved item", TestPartialFailure);
Run("successful disposition still reports a name that remains", TestDeleteNameRemains);
Run("snapshot identity changes prevent deletion", TestIdentityRevalidation);
Run("out of scope entries make the preview non-mutable", TestScopeBoundary);
Run("volume roots are blocked", TestVolumeRootGuard);
Run("protected aliases are blocked while a selected link remains unlinkable", TestResolvedAliasGuards);
Run("directory lock queries are explicitly skipped", TestDirectoryQueryCoverage);
Run("PID reuse and path changes fail identity validation", TestProcessIdentity);
Run("graceful and force operations remain distinct single process actions", TestProcessActionSeparation);
Run("ViewModel force-No never kills and still attempts confirmed deletion", TestViewModelForceNoDeletes);
Run("protected-file unlock remains read-only and never deletes", TestProtectedFileUnlock);
Console.WriteLine("PASS: " + passed + " isolated file-lock probe cases");

void Run(string name, Action test)
{
    test();
    passed++;
    Console.WriteLine("PASS: " + name);
}

void TestReparseBoundary()
{
    var fs = new FakeFileSystem();
    var root = FixturePath("reparse-tree");
    var ordinary = Path.Combine(root, "ordinary.txt");
    var link = Path.Combine(root, "linked-folder");
    var outside = Path.Combine(Path.GetTempPath(), "WinKitFileLockProbeOutside", "payload.txt");
    fs.Add(root, FileAttributes.Directory, children: [ordinary, link]);
    fs.Add(ordinary, FileAttributes.Normal);
    fs.Add(link, FileAttributes.Directory | FileAttributes.ReparsePoint, children: [outside]);
    fs.Add(outside, FileAttributes.Normal);

    var service = NewFileOperations(fs);
    var preview = service.Inspect(root);
    Check(preview.CanMutate, "the fixture preview should be complete and mutable");
    Check(preview.Entries.Count == 3, "the link itself should be included but its target child excluded");
    Check(!preview.Entries.Any(entry => SamePath(entry.Path, outside)), "the target child must not enter the scope");
    Check(!fs.EnumeratedDirectories.Any(path => SamePath(path, link)), "the reparse directory must not be traversed");

    var result = service.Delete(preview);
    Check(result.Completed, "all selected fixture nodes should be removed");
    Check(fs.DeletedPaths.Count == 3, "only the root, ordinary child, and link itself should be deleted");
    Check(fs.Exists(outside), "the target outside the selected directory must remain");
}

void TestReparseRoot()
{
    var fs = new FakeFileSystem();
    var link = FixturePath("root-link");
    var outside = Path.Combine(Path.GetTempPath(), "WinKitFileLockProbeOutside", "root-target.txt");
    fs.Add(link, FileAttributes.Directory | FileAttributes.ReparsePoint, children: [outside]);
    fs.Add(outside, FileAttributes.Normal);

    var service = NewFileOperations(fs);
    var preview = service.Inspect(link);
    Check(preview.CanMutate && preview.Entries.Count == 1, "a selected directory link is a one-entry scope");
    Check(fs.EnumeratedDirectories.Count == 0, "a root link must not be enumerated");
    var result = service.Delete(preview);
    Check(result.Completed && !fs.Exists(link), "the selected link itself should be removed");
    Check(fs.Exists(outside), "the root link target must remain");
}

void TestPartialFailure()
{
    var fs = new FakeFileSystem();
    var root = FixturePath("partial-delete");
    var child = Path.Combine(root, "blocked.txt");
    fs.Add(root, FileAttributes.Directory, children: [child]);
    fs.Add(child, FileAttributes.Normal);
    fs.FailDeletes.Add(Key(child));

    var service = NewFileOperations(fs);
    var result = service.Delete(service.Inspect(root));
    Check(!result.Completed && !result.Cancelled, "a failed item must make the result partial");
    Check(result.Failures.Count >= 1, "the delete failure must be reported");
    Check(result.UnremovedPaths.Any(path => SamePath(path, child)), "the child must be reported unremoved");
    Check(result.UnremovedPaths.Any(path => SamePath(path, root)), "the non-empty root must be reported unremoved");
}

void TestDeleteNameRemains()
{
    var fs = new FakeFileSystem();
    var file = FixturePath("delete-name-remains.bin");
    fs.Add(file, FileAttributes.Normal);
    fs.RetainDeletes.Add(Key(file));

    var result = NewFileOperations(fs).Delete(NewFileOperations(fs).Inspect(file));
    Check(!result.Completed && result.Failures.Count == 0,
        "a successful delete disposition with a still-present name must not report completion");
    Check(result.UnremovedPaths.Any(path => SamePath(path, file)),
        "a still-present target name must be reported even when the disposition call succeeded");
}

void TestIdentityRevalidation()
{
    var fs = new FakeFileSystem();
    var root = FixturePath("identity-change");
    var child = Path.Combine(root, "item.bin");
    fs.Add(root, FileAttributes.Directory, children: [child]);
    var childNode = fs.Add(child, FileAttributes.Normal);
    var service = NewFileOperations(fs);
    var preview = service.Inspect(root);
    childNode.Identity = "replacement-file-identity";

    Check(!service.MatchesCurrent(preview), "changed file identity must invalidate the snapshot");
    var result = service.Delete(preview);
    Check(!result.Completed && fs.DeletedPaths.Count == 0, "stale scope must be rejected before deleting any entry");
    Check(fs.Exists(root) && fs.Exists(child), "fixture data must remain after stale-snapshot rejection");
}

void TestScopeBoundary()
{
    var fs = new FakeFileSystem();
    var root = FixturePath("scope-boundary");
    var outside = Path.Combine(Path.GetTempPath(), "WinKitFileLockProbeOutside", "escape.bin");
    fs.Add(root, FileAttributes.Directory, children: [outside]);
    fs.Add(outside, FileAttributes.Normal);

    var service = NewFileOperations(fs);
    var preview = service.Inspect(root);
    Check(!preview.CanMutate && preview.Issues.Count > 0, "an enumerated child outside the selected tree must invalidate mutation");
    var result = service.Delete(preview);
    Check(!result.Completed && fs.DeletedPaths.Count == 0, "out of scope entries must never be deleted");
    Check(fs.Exists(outside), "out of scope fixture must remain");
}

void TestVolumeRootGuard()
{
    var fs = new FakeFileSystem();
    var volume = Path.GetPathRoot(Path.GetTempPath())!;
    fs.Add(volume, FileAttributes.Directory);
    var preview = NewFileOperations(fs).Inspect(volume);
    Check(!preview.CanMutate && preview.MutationBlockReason is not null, "volume root must be blocked");
}

void TestResolvedAliasGuards()
{
    var protectedRoot = FixturePath("protected-resolved-root");
    var protectedAlias = FixturePath("alias-to-protected-root");
    var fs = new FakeFileSystem();
    fs.Add(protectedAlias, FileAttributes.Directory, resolvedPath: protectedRoot);
    var protectedPreview = NewFileOperations(fs, protectedTrees: [protectedRoot]).Inspect(protectedAlias);
    Check(!protectedPreview.CanMutate && protectedPreview.IsComplete && fs.EnumeratedDirectories.Count == 1,
        "a protected alias must remain a complete read-only scope and be fully inspected");

    var userContainer = FixturePath("protected-user-container");
    var userAlias = FixturePath("alias-to-user-container");
    fs.Add(userAlias, FileAttributes.Directory, resolvedPath: userContainer);
    var containerService = NewFileOperations(fs, protectedContainers: [userContainer]);
    Check(!containerService.Inspect(userAlias).CanMutate, "an alias resolving to the user container itself must be blocked");
    fs.Add(userContainer, FileAttributes.Directory);
    Check(!containerService.Inspect(userContainer).CanMutate, "the user container itself must be blocked");
    var ancestor = Path.GetDirectoryName(userContainer)!;
    fs.Add(ancestor, FileAttributes.Directory);
    Check(!containerService.Inspect(ancestor).CanMutate, "an ancestor containing the user container must be blocked");
    var ordinaryChild = Path.Combine(userContainer, "ordinary-child.txt");
    fs.Add(ordinaryChild, FileAttributes.Normal);
    Check(containerService.Inspect(ordinaryChild).CanMutate, "an ordinary child inside the user container must remain mutable");
    var childAlias = FixturePath("alias-to-user-child");
    fs.Add(childAlias, FileAttributes.Normal, resolvedPath: ordinaryChild);
    Check(containerService.Inspect(childAlias).CanMutate, "an alias to an ordinary user child follows the same child policy");

    var link = FixturePath("link-to-protected-tree");
    fs.Add(link, FileAttributes.Directory | FileAttributes.ReparsePoint,
        resolvedPath: link, children: [Path.Combine(protectedRoot, "never-enumerate.txt")]);
    var linkPreview = NewFileOperations(fs, protectedTrees: [protectedRoot]).Inspect(link);
    Check(linkPreview.CanMutate && linkPreview.Entries.Count == 1,
        "selecting a reparse point into a protected tree should permit unlinking that link itself");
    Check(!fs.EnumeratedDirectories.Any(path => SamePath(path, link)), "selected link targets must never be enumerated");
}

void TestDirectoryQueryCoverage()
{
    var fs = new FakeFileSystem();
    var root = FixturePath("directory-query-coverage");
    var child = Path.Combine(root, "item.bin");
    var link = Path.Combine(root, "linked-directory");
    fs.Add(root, FileAttributes.Directory, children: [child, link]);
    fs.Add(child, FileAttributes.Normal);
    fs.Add(link, FileAttributes.Directory | FileAttributes.ReparsePoint);

    var queried = new List<string>();
    var operations = NewFileOperations(fs);
    var service = new FileLockService(operations, new FakeProcessActions(), path =>
    {
        queried.Add(path);
        return ([], null);
    });
    var scan = service.ScanTarget(service.InspectTarget(root));
    Check(scan.IsComplete, "skipped directory handles must not mark regular file queries incomplete");
    Check(scan.HasLimitedDirectoryCoverage && scan.SkippedDirectories.Any(path => SamePath(path, root)),
        "directory-handle coverage must remain explicit");
    Check(queried.Count == 1 && SamePath(queried[0], child),
        "Restart Manager must receive ordinary file resources only");
    Check(scan.SkippedReparsePoints.Any(path => SamePath(path, link)),
        "lock scans must skip reparse targets");
}

void TestProcessIdentity()
{
    var executable = Path.Combine(Path.GetTempPath(), "isolated-process.exe");
    var expected = new ProcessTargetIdentity(34567, 1000000, executable);
    var same = expected.Validate(new ProcessTargetIdentity(34567, 1000000, executable));
    var reusedPid = expected.Validate(new ProcessTargetIdentity(34567, 1000001, executable));
    var changedPath = expected.Validate(new ProcessTargetIdentity(34567, 1000000, Path.Combine(Path.GetTempPath(), "other.exe")));
    Check(same.Ok, "matching PID, start time, and path should validate");
    Check(!reusedPid.Ok, "PID reuse with a different start time must fail");
    Check(!changedPath.Ok, "a changed executable path must fail");
    Check(FileLockService.IsVerifiedNonCriticalIdentity(expected, expected, false), "known ordinary identity should pass the pure guard");
    Check(!FileLockService.IsVerifiedNonCriticalIdentity(expected, expected, true), "critical identity must fail the pure guard");
    Check(!FileLockService.IsVerifiedNonCriticalIdentity(expected with { ProcessId = Environment.ProcessId }, expected with { ProcessId = Environment.ProcessId }, false), "the probe process must fail the self-process guard");
}

void TestProcessActionSeparation()
{
    var actions = new FakeProcessActions();
    var service = new FileLockService(NewFileOperations(new FakeFileSystem()), actions);
    var locker = new FileLocker
    {
        ProcessId = 34567,
        ProcessName = "fixture-app",
        ExecutablePath = Path.Combine(Path.GetTempPath(), "fixture-app.exe"),
        StartTimeUtcTicks = 1000000,
        CanGracefullyClose = true,
        CanKill = true
    };

    var graceful = service.RequestGracefulClose(locker);
    Check(graceful.Ok && actions.Calls.SequenceEqual(["graceful"]), "unlock dispatch must request graceful close only");
    var forced = service.ForceTerminate(locker);
    Check(forced.Ok && actions.Calls.SequenceEqual(["graceful", "force"]), "force dispatch must be a separate explicit single-process action");
    Check(!actions.LastForceWasTree, "force action contract must not target a process tree");
}

void TestViewModelForceNoDeletes()
{
    var fs = new FakeFileSystem();
    var file = FixturePath("view-model-delete");
    fs.Add(file, FileAttributes.Normal);
    var locker = new FileLocker
    {
        ProcessId = 34567,
        ProcessName = "fixture-app",
        ExecutablePath = Path.Combine(Path.GetTempPath(), "fixture-app.exe"),
        StartTimeUtcTicks = 1000000,
        CanGracefullyClose = true,
        CanKill = true,
        LockedPaths = [file]
    };
    var service = new FakeViewService(NewFileOperations(fs), locker);
    var confirmations = new List<string>();
    var viewModel = new FileLockViewModel(_ => { }, _ => { }, service,
        (message, caption, _, _, _) =>
        {
            confirmations.Add(caption + "\n" + message);
            return caption == "强制删除" ? MessageBoxResult.Yes : MessageBoxResult.No;
        }, (_, _) => Task.CompletedTask, () => true);

    viewModel.PathText = file;
    viewModel.ScanCommand.Execute(null);
    WaitForIdle(viewModel);
    Check(viewModel.CanChangeTarget && viewModel.HasCurrentResults, "fixture scan should populate the exact target");

    viewModel.DeleteCommand.Execute(null);
    WaitForIdle(viewModel);
    Check(confirmations.Count == 2 && confirmations[0].StartsWith("强制删除", StringComparison.Ordinal)
        && confirmations[1].StartsWith("单独确认结束占用进程", StringComparison.Ordinal),
        "permanent deletion and force termination must use separate confirmations");
    Check(service.GracefulCalls == 1 && service.ForceCalls == 0,
        "declining the force prompt must never kill and must retain the graceful request");
    Check(!fs.Exists(file) && viewModel.ResultText.Contains("已永久删除", StringComparison.Ordinal),
        "the separately confirmed exact-scope deletion should still be attempted");
}

void TestProtectedFileUnlock()
{
    var fs = new FakeFileSystem();
    var parent = FixturePath("protected-readonly-parent");
    var nested = Path.Combine(parent, "nested");
    var file = Path.Combine(nested, "locked.txt");
    fs.Add(parent, FileAttributes.Directory, children: [nested]);
    fs.Add(nested, FileAttributes.Directory, children: [file]);
    fs.Add(file, FileAttributes.Normal);
    var operations = NewFileOperations(fs, protectedTrees: [parent]);
    var protectedFile = operations.Inspect(file);
    Check(protectedFile.IsComplete && !protectedFile.CanMutate && operations.MatchesCurrent(protectedFile),
        "protected-file deletion policy must not invalidate its stable read-only identity");
    var protectedDirectory = operations.Inspect(parent);
    Check(protectedDirectory.IsComplete && !protectedDirectory.CanMutate && protectedDirectory.Entries.Count == 3,
        "protected directory read-only previews must include ordinary descendants");
    var queries = new List<string>();
    var queryService = new FileLockService(operations, new FakeProcessActions(), path =>
    {
        queries.Add(path);
        return ([], null);
    });
    var scan = queryService.ScanTarget(protectedDirectory);
    Check(scan.IsComplete && queries.Count == 1 && SamePath(queries[0], file),
        "regular descendant files under a protected directory must still be scanned");
    var rejectedDelete = operations.Delete(protectedDirectory);
    Check(!rejectedDelete.Completed && fs.DeletedPaths.Count == 0,
        "the complete protected preview must still refuse deletion");
    var locker = new FileLocker
    {
        ProcessId = 34567,
        ProcessName = "fixture-app",
        ExecutablePath = Path.Combine(Path.GetTempPath(), "fixture-app.exe"),
        StartTimeUtcTicks = 1000000,
        CanGracefullyClose = true,
        CanKill = true,
        LockedPaths = [file]
    };
    var service = new FakeViewService(operations, locker) { ClearLockersAfterGraceful = true };
    var confirmations = new List<string>();
    var viewModel = new FileLockViewModel(_ => { }, _ => { }, service,
        (_, caption, _, _, _) => { confirmations.Add(caption); return MessageBoxResult.Yes; },
        (_, _) => Task.CompletedTask, () => true);
    viewModel.PathText = file;
    viewModel.ScanCommand.Execute(null);
    WaitForIdle(viewModel);
    Check(viewModel.UnlockCommand.CanExecute(null) && !viewModel.DeleteCommand.CanExecute(null),
        "protected-file unlock must be enabled while delete remains disabled");
    viewModel.UnlockCommand.Execute(null);
    WaitForIdle(viewModel);
    Check(service.GracefulCalls == 1 && service.ForceCalls == 0 && service.DeleteCalls == 0,
        "protected-file unlock must request graceful close once without force or deletion");
    Check(confirmations.SequenceEqual(["解除占用"]) && viewModel.ResultText.Contains("占用已解除", StringComparison.Ordinal),
        "the real ViewModel must report successful unlock after the refreshed owner exits");
    Check(fs.Exists(file) && fs.DeletedPaths.Count == 0, "unlock must preserve the protected fixture file");
}

void WaitForIdle(FileLockViewModel viewModel)
{
    if (!SpinWait.SpinUntil(() => !viewModel.IsBusy, TimeSpan.FromSeconds(10)))
        throw new TimeoutException("ViewModel operation did not finish in the isolated fixture");
}

FileOperationService NewFileOperations(FakeFileSystem fs,
    IEnumerable<string>? protectedTrees = null, IEnumerable<string>? protectedContainers = null)
    => new(fs, protectedTrees: protectedTrees ?? [], protectedContainers: protectedContainers ?? [], selfPath: null);

string FixturePath(string suffix)
    => Path.Combine(Path.GetTempPath(), "WinKitFileLockProbe", suffix + "-" + Guid.NewGuid().ToString("N"));

string Key(string path) => Path.GetFullPath(path);
bool SamePath(string left, string right) => string.Equals(Key(left), Key(right), StringComparison.OrdinalIgnoreCase);

void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException("FAIL: " + message);
}

sealed class FakeNode(string path, FileAttributes attributes, string identity, string resolvedPath, IReadOnlyList<string> children)
{
    public string Path { get; } = path;
    public FileAttributes Attributes { get; } = attributes;
    public string Identity { get; set; } = identity;
    public string ResolvedPath { get; } = resolvedPath;
    public IReadOnlyList<string> Children { get; } = children;
    public bool Exists { get; set; } = true;
}

sealed class FakeFileSystem : IFileOperationFileSystem
{
    private readonly Dictionary<string, FakeNode> _nodes = new(StringComparer.OrdinalIgnoreCase);
    public List<string> EnumeratedDirectories { get; } = [];
    public List<string> DeletedPaths { get; } = [];
    public HashSet<string> FailDeletes { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> RetainDeletes { get; } = new(StringComparer.OrdinalIgnoreCase);

    public FakeNode Add(string path, FileAttributes attributes, string? identity = null, string? resolvedPath = null, params string[] children)
    {
        var full = GetFullPath(path);
        var node = new FakeNode(full, attributes, identity ?? Guid.NewGuid().ToString("N"), GetFullPath(resolvedPath ?? full), children.Select(GetFullPath).ToArray());
        _nodes[KeyFor(full)] = node;
        return node;
    }

    public string GetFullPath(string path) => Path.GetFullPath(path);
    public string? GetPathRoot(string path) => Path.GetPathRoot(path);

    public FileAttributes GetAttributes(string path)
    {
        if (!_nodes.TryGetValue(KeyFor(path), out var node) || !node.Exists)
            throw new FileNotFoundException("Fake fixture item does not exist", path);
        return node.Attributes;
    }

    public IReadOnlyList<string> EnumerateEntries(string directory)
    {
        EnumeratedDirectories.Add(GetFullPath(directory));
        return GetNode(directory).Children;
    }

    public string GetStableIdentity(string path, FileAttributes attributes) => GetNode(path).Identity;
    public string GetResolvedPath(string path, FileAttributes attributes) => GetNode(path).ResolvedPath;

    public void Delete(string path, FileAttributes attributes, string expectedIdentity, string expectedRootResolvedPath, bool isRoot)
    {
        var node = GetNode(path);
        if (!string.Equals(node.Identity, expectedIdentity, StringComparison.Ordinal))
            throw new IOException("Fake identity changed");
        var rootResolved = GetNode(expectedRootResolvedPath).ResolvedPath;
        if (!SamePathFor(rootResolved, expectedRootResolvedPath))
            throw new IOException("Fake root identity path changed");
        if (isRoot != SamePathFor(path, expectedRootResolvedPath) && isRoot)
            throw new IOException("Fake unexpected root flag");
        if (FailDeletes.Contains(KeyFor(path))) throw new IOException("Injected fixture deletion failure");
        if ((attributes & FileAttributes.Directory) != 0 && (attributes & FileAttributes.ReparsePoint) == 0
            && node.Children.Any(child => Exists(child)))
            throw new IOException("Fake directory is not empty");
        if (!RetainDeletes.Contains(KeyFor(path))) node.Exists = false;
        DeletedPaths.Add(GetFullPath(path));
    }

    public bool Exists(string path) => _nodes.TryGetValue(KeyFor(path), out var node) && node.Exists;

    private static string KeyFor(string path) => Path.GetFullPath(path);
    private static bool SamePathFor(string left, string right)
        => string.Equals(KeyFor(left), KeyFor(right), StringComparison.OrdinalIgnoreCase);

    private FakeNode GetNode(string path)
    {
        if (!_nodes.TryGetValue(KeyFor(path), out var node) || !node.Exists)
            throw new FileNotFoundException("Fake fixture item does not exist", path);
        return node;
    }
}

sealed class FakeViewService(FileOperationService operations, FileLocker locker) : IFileLockViewService
{
    public int GracefulCalls { get; private set; }
    public int ForceCalls { get; private set; }
    public int DeleteCalls { get; private set; }
    public bool ClearLockersAfterGraceful { get; init; }
    public FileOperationPreview InspectTarget(string path, CancellationToken cancellationToken = default)
        => operations.Inspect(path, cancellationToken);
    public FileLockScanResult ScanTarget(FileOperationPreview scope, CancellationToken cancellationToken = default)
        => new(ClearLockersAfterGraceful && GracefulCalls > 0 ? [] : [locker], true, [], [], []);
    public bool TargetMatchesCurrent(FileOperationPreview scope, CancellationToken cancellationToken = default)
        => operations.MatchesCurrent(scope, cancellationToken);
    public FileOperationResult DeleteTarget(FileOperationPreview scope, CancellationToken cancellationToken = default)
    {
        DeleteCalls++;
        return operations.Delete(scope, cancellationToken);
    }
    public (bool Ok, string Message) RequestGracefulClose(FileLocker _) { GracefulCalls++; return (true, "fake graceful request"); }
    public (bool Ok, string Message) ForceTerminate(FileLocker _) { ForceCalls++; return (true, "fake single-process termination"); }
}

sealed class FakeProcessActions : IFileLockProcessActions
{
    public List<string> Calls { get; } = [];
    public bool LastForceWasTree { get; private set; }
    public bool IsVerifiedNonCritical(ProcessTargetIdentity expected) => expected.IsKnown;
    public (bool Ok, string Message) RequestGracefulClose(FileLocker locker)
    {
        Calls.Add("graceful");
        return (true, "graceful fixture request");
    }
    public (bool Ok, string Message) ForceTerminate(FileLocker locker)
    {
        Calls.Add("force");
        LastForceWasTree = false;
        return (true, "single-process fixture termination");
    }
}
