using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text.Json;
using WinKit.Services;

namespace WinKit.UpdateInstallerProbe;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length != 2 || args[0] != "--fixture")
        {
            Console.Error.WriteLine("Usage: dotnet run --project tools/UpdateInstallerProbe/UpdateInstallerProbe.csproj -- --fixture <published framework-dependent single-file WinKit.exe>");
            return 2;
        }
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("This probe requires Windows for actual pinned handles, rename and reparse-point semantics.");
            return 2;
        }
        var failures = 0;
        string? root = null;
        try
        {
            var fixture = await Fixture.LoadAsync(args[1]);
            root = Path.Combine(Path.GetTempPath(), "WinKit-UpdateInstallerProbe-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            Console.WriteLine($"Read-only fixture {fixture.Version}; {fixture.Size:N0} bytes. No fixture is executed.");
            var cases = new (string Name, Func<Task> Run)[]
            {
                ("null handshake fields are rejected as malformed messages", HandshakeNullFieldsAsync),
                ("busy and successful-replacement restart notices keep their meaning", RestartNoticesAsync),
                ("helper sweeps remove only idle owned images and reject links", () => HelperCleanupAsync(root)),
                ("recovery paths are normalized, bounded and isolated", () => RecoveryPathsAsync(root)),
                ("renamed handles retain exact path and file identity", () => RenameIdentityAsync(root)),
                ("successful FDD original-path replacement and complete cleanup", () => SuccessAsync(root, fixture)),
                ("runtime roots and roll-forward follow x64 host selection", () => RuntimePolicyAsync(root)),
                ("runtime files reject corruption, wrong architecture and unresolved Core patch", () => RuntimeFilesAsync(root)),
                ("missing runtime refuses Prepare and preserves original", () => MissingRuntimeAsync(root, fixture, afterPrepare: false)),
                ("runtime removed after Prepare refuses Apply and preserves original", () => MissingRuntimeAsync(root, fixture, afterPrepare: true)),
                ("prepared handles prevent target, staging and ancestor mutation", () => PinsAsync(root, fixture)),
                ("Dispose without Apply preserves original and cleans protection", () => AbandonAsync(root, fixture)),
                ("cancelled Prepare preserves the original", () => CancelPrepareAsync(root, fixture)),
                ("cancelled Apply preserves the original", () => CancelApplyAsync(root, fixture)),
                ("wrong original hash rejects before replacement", () => WrongOldHashAsync(root, fixture)),
                ("tampered package rejects without replacing original", () => TamperedPackageAsync(root, fixture)),
                ("trusted digest cannot bypass candidate version validation", () => WrongVersionAsync(root, fixture)),
                ("locked original fails safely", () => LockedTargetAsync(root, fixture)),
                ("locked package fails safely", () => LockedPackageAsync(root, fixture)),
                ("late destination lock retains original and recovery protection", () => LockedApplyAsync(root, fixture)),
                ("hard-linked original is rejected without changing either name", () => HardLinkedTargetAsync(root, fixture)),
                ("hard-linked package is rejected without changing source", () => HardLinkedPackageAsync(root, fixture)),
                ("reparse ancestor of original is rejected", () => JunctionTargetAsync(root, fixture)),
                ("reparse ancestor of package is rejected", () => JunctionPackageAsync(root, fixture))
            };
            foreach (var (name, run) in cases)
            {
                var before = Assert.Count;
                try
                {
                    await run();
                    Console.WriteLine($"PASS {name} ({Assert.Count - before} assertions)");
                }
                catch (Exception ex)
                {
                    failures++;
                    Console.Error.WriteLine("FAIL " + name + Environment.NewLine + ex);
                    WriteFailureDetails(ex);
                }
            }
            Assert.Equal(fixture.Hash, await Fixture.HashAsync(fixture.Path), "The caller's original fixture remains unchanged");
            Console.WriteLine($"UpdateInstallerProbe: {cases.Length - failures}/{cases.Length} groups passed; {Assert.Count} assertions evaluated.");
        }
        catch (Exception ex)
        {
            failures++;
            Console.Error.WriteLine("Probe setup/final verification failed: " + ex);
        }
        finally
        {
            if (root is not null)
            {
                try { Directory.Delete(root, recursive: true); }
                catch (Exception ex) { failures++; Console.Error.WriteLine("Owned temporary-root cleanup failed: " + ex); }
            }
        }
        return failures == 0 ? 0 : 1;
    }

    private static void WriteFailureDetails(Exception error)
    {
        foreach (System.Collections.DictionaryEntry entry in error.Data)
            Console.Error.WriteLine($"  {entry.Key}: {entry.Value}");
        if (error is AggregateException aggregate)
            foreach (var inner in aggregate.InnerExceptions) WriteFailureDetails(inner);
        else if (error.InnerException is not null) WriteFailureDetails(error.InnerException);
    }

    private static async Task HandshakeNullFieldsAsync()
    {
        foreach (var field in new[] { "Kind", "Capability", "Target", "OriginalHash", "PackagePath", "VersionText", "Code", "TransactionId", "RecoveryPaths" })
        {
            using var server = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.None);
            using var writer = new AnonymousPipeClientStream(PipeDirection.Out, server.ClientSafePipeHandle);
            var capability = AppUpdateInstallerPipe.Secret();
            using var reader = new AppUpdateInstallerPipe(server, capability);
            var body = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?>
            {
                ["Capability"] = capability, [field] = null
            });
            var header = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(header, body.Length);
            await writer.WriteAsync(header);
            await writer.WriteAsync(body);
            await writer.FlushAsync();
            await Assert.ThrowsAsync<InvalidDataException>(() => reader.ReadAsync(CancellationToken.None));
        }
    }

    private static async Task RestartNoticesAsync()
    {
        var busy = new AppUpdateInstallerNative.FileInUseException();
        Assert.Equal("busy", AppUpdateInstaller.CodeFor(busy), "Instance occupancy has a typed busy code");
        Assert.Equal("runtime-missing", AppUpdateInstaller.CodeFor(new AppUpdateRuntimeMissingException()), "Runtime refusal has a typed code");
        Assert.Equal("runtime-missing", AppUpdateInstaller.RestartCode(false, "runtime-missing"), "The retained original preserves runtime refusal");
        Assert.True(AppUpdateInstaller.TryReadRestartNotice([AppUpdateInstaller.ResultSwitch, "failed", "1.18.0", "runtime-missing"], out var missingNotice)
            && missingNotice is { Updated: false } && missingNotice.Message.Contains("x64 .NET 10", StringComparison.Ordinal)
            && missingNotice.Message.Contains("手动安装", StringComparison.Ordinal), "Runtime refusal explains manual installation and retained version.");
        Assert.Equal("busy", AppUpdateInstaller.RestartCode(false, "busy"), "Restarting the old image preserves busy");
        Assert.Equal("restart-failed", AppUpdateInstaller.RestartCode(true, "restart-failed"), "A new image retry preserves restart failure");
        Assert.True(AppUpdateInstaller.TryReadRestartNotice([AppUpdateInstaller.ResultSwitch, "failed", "1.17.0", "busy"], out var busyNotice) &&
            busyNotice is { Updated: false } && busyNotice.Message.Contains("退出", StringComparison.Ordinal), "Busy restart feedback tells the user to close the other instance.");
        Assert.True(AppUpdateInstaller.TryReadRestartNotice([AppUpdateInstaller.ResultSwitch, "updated", "1.17.0", "restart-failed"], out var updatedNotice) &&
            updatedNotice is { Updated: true } && updatedNotice.Message.Contains("已更新", StringComparison.Ordinal), "A replaced image remains updated when automatic reopening failed.");
        Assert.True(!AppUpdateInstaller.TryReadRestartNotice([AppUpdateInstaller.ResultSwitch, "failed", "1.17.0", "restart-failed"], out _), "A failed replacement cannot claim a restart-only failure.");
        using var server = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.None);
        using var writer = new AnonymousPipeClientStream(PipeDirection.Out, server.ClientSafePipeHandle);
        var capability = AppUpdateInstallerPipe.Secret();
        using var reader = new AppUpdateInstallerPipe(server, capability);
        using var sender = new AppUpdateInstallerPipe(writer, capability);
        await sender.SendAsync(new() { Kind = "error", Code = "busy" }, CancellationToken.None);
        await Assert.ThrowsAsync<AppUpdateInstallerNative.FileInUseException>(() => reader.ExpectAsync("ready", CancellationToken.None));
        await sender.SendAsync(new() { Kind = "error", Code = "runtime-missing" }, CancellationToken.None);
        await Assert.ThrowsAsync<AppUpdateRuntimeMissingException>(() => reader.ExpectAsync("ready", CancellationToken.None));
    }

    private static async Task HelperCleanupAsync(string root)
    {
        var directory = Path.Combine(root, "helper-cleanup");
        Directory.CreateDirectory(directory);
        string Helper() => Path.Combine(directory, "WinKit-update-" + Guid.NewGuid().ToString("N") + ".exe");
        var idle = Helper(); var locked = Helper(); var linked = Helper();
        var unknown = Path.Combine(directory, "WinKit-update-user.exe");
        var source = Path.Combine(root, "helper-source.txt");
        foreach (var path in new[] { idle, locked, unknown, source }) await File.WriteAllTextAsync(path, "isolated helper fixture");
        NativeLinks.HardLink(linked, source);
        using (var pin = AppUpdateInstallerNative.OpenReadPinned(locked))
        {
            AppUpdateInstaller.CleanupHelpers(directory);
            Assert.True(!File.Exists(idle), "An idle generated helper is reclaimed.");
            Assert.True(File.Exists(locked) && File.Exists(linked) && File.Exists(unknown), "Running/shared, hard-linked and unknown files remain untouched.");
        }
        AppUpdateInstaller.CleanupHelpers(directory);
        Assert.True(!File.Exists(locked), "A released helper is reclaimed by the next sweep.");
        var throughLink = Helper();
        await File.WriteAllTextAsync(throughLink, "keep through junction");
        var alias = Path.Combine(root, "helpers-junction");
        NativeLinks.CreateJunction(alias, directory);
        try
        {
            AppUpdateInstaller.CleanupHelpers(alias);
            Assert.True(File.Exists(throughLink), "A cleanup path through a junction is rejected.");
        }
        finally { Directory.Delete(alias); }
        Assert.Equal("isolated helper fixture", await File.ReadAllTextAsync(source), "Hard-link source bytes remain unchanged");
    }

    private static async Task RecoveryPathsAsync(string root)
    {
        var target = Path.Combine(root, "WinKit.exe");
        var id = Guid.NewGuid().ToString("N");
        var allowed = AppUpdateInstallerTransaction.ProtectionPathsFor(target, id);
        var message = new AppUpdateInstallerMessage { TransactionId = id, RecoveryPaths = allowed };
        var result = AppUpdateInstaller.ValidateRecoveryPaths(message, target, id);
        Assert.True(result.SequenceEqual(allowed), "Both derived protection paths are accepted");
        result[0] = "changed";
        Assert.Equal(allowed[0], message.RecoveryPaths[0], "Validated paths never alias the wire array");
        Assert.Equal(0, AppUpdateInstaller.ValidateRecoveryPaths(message with { RecoveryPaths = [] }, target, id).Length, "Empty recovery paths are valid");
        var alias = Path.Combine(root, ".", Path.GetFileName(allowed[0]));
        Assert.Equal(allowed[0], AppUpdateInstaller.ValidateRecoveryPaths(message with { RecoveryPaths = [alias] }, target, id)[0], "A single canonical alias is normalized");
        async Task RejectAsync(AppUpdateInstallerMessage input) => await Assert.ThrowsAsync<InvalidDataException>(() =>
        { AppUpdateInstaller.ValidateRecoveryPaths(input, target, id); return Task.CompletedTask; });
        await RejectAsync(message with { RecoveryPaths = [allowed[0], alias] });
        await RejectAsync(message with { RecoveryPaths = [allowed[0], allowed[0].ToUpperInvariant()] });
        await RejectAsync(message with { TransactionId = Guid.NewGuid().ToString("N") });
        await RejectAsync(message with { RecoveryPaths = [Path.Combine(root, "other", Path.GetFileName(allowed[0]))] });
        await RejectAsync(message with { RecoveryPaths = [allowed[0] + ".new"] });
        await RejectAsync(message with { RecoveryPaths = AppUpdateInstallerTransaction.ProtectionPathsFor(target, Guid.NewGuid().ToString("N")) });
        await RejectAsync(message with { RecoveryPaths = [.. allowed, allowed[0]] });
        await RejectAsync(message with { RecoveryPaths = null! });
    }

    private static async Task RenameIdentityAsync(string root)
    {
        var directory = Path.Combine(root, "rename-identity");
        Directory.CreateDirectory(directory);
        var stage = Path.Combine(directory, ".winkit-update-" + Guid.NewGuid().ToString("N") + ".new");
        var target = Path.Combine(directory, "WinKit renamed 中文.exe");
        using var pins = new AppUpdateInstallerNative.DirectoryPins(stage);
        using var staged = AppUpdateInstallerNative.CreateNewPinned(stage);
        await staged.WriteAsync(new byte[] { 1, 2, 3, 4 });
        staged.Flush(true);
        var identity = AppUpdateInstallerNative.Inspect(staged, stage);
        for (var i = 0; i < 128; i++)
        {
            var destination = i % 2 == 0 ? target : stage;
            AppUpdateInstallerNative.RenamePinned(staged, destination);
            Assert.Equal(identity, AppUpdateInstallerNative.Inspect(staged, destination), "Renaming retains the exact file and its expected path");
            Assert.True(File.Exists(destination), "Renaming creates the expected destination entry");
            Assert.True(!File.Exists(string.Equals(destination, target, StringComparison.Ordinal) ? stage : target),
                "Renaming removes the prior directory entry instead of leaving an alias");
        }
        AppUpdateInstallerNative.DeletePinned(staged);
    }

    private static async Task SuccessAsync(string root, Fixture fixture)
    {
        using var w = new World(root, fixture);
        using (var transaction = await w.PrepareAsync())
        {
            await w.AssertOriginalAsync();
            Assert.Equal(2, w.TemporaryFiles().Length, "Ready must retain stage and temporary original protection");
            await transaction.ApplyAsync(0, CancellationToken.None);
            Assert.True(File.Exists(w.Target), "Replacement retains the caller's original path and renamed filename.");
            await Assert.ThrowsAsync<InvalidOperationException>(() => transaction.ApplyAsync(0, CancellationToken.None));
        }
        Assert.Equal(fixture.Hash, await Fixture.HashAsync(w.Target), "The original pathname now contains the entire candidate bundle");
        Assert.Equal(fixture.Size, new FileInfo(w.Target).Length, "Installed size is exact");
        Assert.Equal(fixture.Hash, await Fixture.HashAsync(w.Package), "Applying must not alter or consume the downloaded package");
        Assert.Equal(1, Directory.EnumerateFiles(w.AppDirectory).Count(), "No DLL, runtime, backup or stage is left beside the single EXE");
        w.AssertClean();
    }

    private static Task RuntimePolicyAsync(string root)
    {
        var environmentRoot = Path.Combine(root, "runtime-env-x64");
        var genericRoot = Path.Combine(root, "runtime-env-generic");
        var registeredRoot = Path.Combine(root, "runtime-registered");
        var defaultRoot = Path.Combine(root, "runtime-default");
        foreach (var directory in new[] { environmentRoot, genericRoot, registeredRoot, defaultRoot }) Directory.CreateDirectory(directory);
        string? EnvironmentRoot(string name) => name == "DOTNET_ROOT_X64" ? environmentRoot : name == "DOTNET_ROOT" ? genericRoot : null;
        Assert.Equal(environmentRoot, AppUpdateRuntimeCompatibility.ResolveRoot(EnvironmentRoot, () => registeredRoot, defaultRoot), "x64 environment root wins");
        Assert.True(!AppUpdateRuntimeCompatibility.IsCompatibleRoot(environmentRoot), "An existing but empty winning root is incompatible, never merged with another root.");
        Directory.Delete(environmentRoot);
        Assert.Equal(genericRoot, AppUpdateRuntimeCompatibility.ResolveRoot(EnvironmentRoot, () => registeredRoot, defaultRoot), "A missing x64 root allows generic DOTNET_ROOT");
        Directory.Delete(genericRoot);
        Assert.Equal(registeredRoot, AppUpdateRuntimeCompatibility.ResolveRoot(EnvironmentRoot, () => registeredRoot, defaultRoot), "Registered x64 installation precedes default");
        Directory.Delete(registeredRoot);
        Assert.Equal(registeredRoot, AppUpdateRuntimeCompatibility.ResolveRoot(EnvironmentRoot, () => registeredRoot, defaultRoot), "An invalid registered installation does not fall back");
        Assert.Equal(defaultRoot, AppUpdateRuntimeCompatibility.ResolveRoot(_ => null, () => null, defaultRoot), "Default is used only without higher-priority roots");
        Assert.True(AppUpdateRuntimeCompatibility.IsSupportedRollForward(null, null)
            && AppUpdateRuntimeCompatibility.IsSupportedRollForward("LatestPatch", "0")
            && AppUpdateRuntimeCompatibility.IsSupportedRollForward("Minor", null), "Stable normal patch policies are accepted.");
        foreach (var policy in new[] { "Disable", "Major", "LatestMajor", "LatestMinor", "invalid" })
            Assert.True(!AppUpdateRuntimeCompatibility.IsSupportedRollForward(policy, null), "An unsupported environment policy cannot produce a readiness claim: " + policy);
        Assert.True(!AppUpdateRuntimeCompatibility.IsSupportedRollForward(null, "1"), "Preview runtime selection is not claimed compatible.");
        return Task.CompletedTask;
    }

    private static async Task RuntimeFilesAsync(string root)
    {
        // Read installed runtime files, copy only the inspected set into an owned disposable tree.
        // Never alter an environment variable, registered installation or original runtime file.
        var sourceCore = System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory();
        var installed = Path.GetFullPath(Path.Combine(sourceCore, "..", "..", ".."));
        string LatestStable(string directory, bool framework) => Directory.GetDirectories(directory)
            .Select(item => (Path: item, Version: Version.TryParse(Path.GetFileName(item), out var version) ? version : null))
            .Where(item => item.Version is not null && item.Version.Build >= 0 && item.Version.Revision < 0
                && (!framework || item.Version is { Major: 10, Minor: 0 }))
            .OrderByDescending(item => item.Version).First().Path;
        var sourceDesktop = LatestStable(Path.Combine(installed, "shared", "Microsoft.WindowsDesktop.App"), framework: true);
        var sourceHost = LatestStable(Path.Combine(installed, "host", "fxr"), framework: false);
        var copy = Path.Combine(root, "isolated-runtime-files");
        var core = Path.Combine(copy, "shared", "Microsoft.NETCore.App", Path.GetFileName(Path.TrimEndingDirectorySeparator(sourceCore)));
        var desktop = Path.Combine(copy, "shared", "Microsoft.WindowsDesktop.App", Path.GetFileName(sourceDesktop));
        var host = Path.Combine(copy, "host", "fxr", Path.GetFileName(sourceHost));
        void CopySet(string source, string destination, params string[] names)
        {
            Directory.CreateDirectory(destination);
            foreach (var name in names) File.Copy(Path.Combine(source, name), Path.Combine(destination, name));
        }
        CopySet(sourceCore, core, "Microsoft.NETCore.App.deps.json", "coreclr.dll", "clrjit.dll", "hostpolicy.dll", "System.Private.CoreLib.dll");
        CopySet(sourceDesktop, desktop, "Microsoft.WindowsDesktop.App.deps.json", "Microsoft.WindowsDesktop.App.runtimeconfig.json",
            "PresentationNative_cor3.dll", "wpfgfx_cor3.dll", "PresentationFramework.dll", "PresentationCore.dll", "WindowsBase.dll");
        CopySet(sourceHost, host, "hostfxr.dll");
        Assert.True(AppUpdateRuntimeCompatibility.IsCompatibleRoot(copy), "The inspected files from a valid x64 .NET10 Desktop installation are compatible.");
        var nextHostMajor = Version.Parse(Path.GetFileName(sourceHost)).Major + 1;
        var previewTwo = Path.Combine(copy, "host", "fxr", nextHostMajor + ".0.0-preview.2");
        var previewTen = Path.Combine(copy, "host", "fxr", nextHostMajor + ".0.0-preview.10");
        CopySet(sourceHost, previewTwo, "hostfxr.dll");
        Directory.CreateDirectory(previewTen);
        await File.WriteAllBytesAsync(Path.Combine(previewTen, "hostfxr.dll"), [0, 1, 2, 3]);
        Assert.True(!AppUpdateRuntimeCompatibility.IsCompatibleRoot(copy), "hostfxr preview.10 outranks preview.2 numerically; a corrupt winning host cannot fall back.");
        File.Copy(Path.Combine(sourceHost, "hostfxr.dll"), Path.Combine(previewTen, "hostfxr.dll"), overwrite: true);
        Assert.True(AppUpdateRuntimeCompatibility.IsCompatibleRoot(copy), "A valid winning preview host can resolve the required stable frameworks.");
        var invalidHost = Path.Combine(copy, "host", "fxr", (nextHostMajor + 1) + ".0.0-01");
        Directory.CreateDirectory(invalidHost);
        await File.WriteAllBytesAsync(Path.Combine(invalidHost, "hostfxr.dll"), [0, 1, 2, 3]);
        Assert.True(AppUpdateRuntimeCompatibility.IsCompatibleRoot(copy), "Invalid SemVer directories are ignored by hostfxr resolution.");
        var managed = Path.Combine(desktop, "PresentationCore.dll");
        File.Move(managed, managed + ".held");
        Assert.True(!AppUpdateRuntimeCompatibility.IsCompatibleRoot(copy), "Missing Desktop files cannot satisfy readiness.");
        File.Move(managed + ".held", managed);
        var native = Path.Combine(core, "coreclr.dll");
        var originalNative = await File.ReadAllBytesAsync(native);
        var wrongArchitecture = (byte[])originalNative.Clone();
        var peOffset = BinaryPrimitives.ReadInt32LittleEndian(wrongArchitecture.AsSpan(0x3c, 4));
        BinaryPrimitives.WriteUInt16LittleEndian(wrongArchitecture.AsSpan(peOffset + 4, 2), 0xAA64);
        await File.WriteAllBytesAsync(native, wrongArchitecture);
        Assert.True(!AppUpdateRuntimeCompatibility.IsCompatibleRoot(copy), "ARM64 runtime DLLs cannot satisfy the x64 apphost.");
        await File.WriteAllBytesAsync(native, [0, 1, 2, 3]);
        Assert.True(!AppUpdateRuntimeCompatibility.IsCompatibleRoot(copy), "Corrupted runtime DLLs cannot satisfy readiness.");
        await File.WriteAllBytesAsync(native, originalNative);
        var config = Path.Combine(desktop, "Microsoft.WindowsDesktop.App.runtimeconfig.json");
        var originalConfig = await File.ReadAllTextAsync(config);
        await File.WriteAllTextAsync(config, "{\"runtimeOptions\":{\"framework\":{\"name\":\"Microsoft.NETCore.App\",\"version\":\"10.0.999\"}}}");
        Assert.True(!AppUpdateRuntimeCompatibility.IsCompatibleRoot(copy), "Desktop cannot claim readiness when its required Core patch is absent.");
        await File.WriteAllTextAsync(config, originalConfig);
        var wrongRuntime = Path.Combine(Path.GetDirectoryName(desktop)!, "11.0.0");
        Directory.Move(desktop, wrongRuntime);
        Assert.True(!AppUpdateRuntimeCompatibility.IsCompatibleRoot(copy), "A .NET11 desktop runtime is not a .NET10 substitute.");
        Directory.Move(wrongRuntime, desktop);
        Assert.True(AppUpdateRuntimeCompatibility.IsCompatibleRoot(copy), "Restoring the isolated compatible runtime permits readiness again.");
    }

    private static async Task MissingRuntimeAsync(string root, Fixture fixture, bool afterPrepare)
    {
        using var w = new World(root, fixture);
        var available = afterPrepare;
        var checks = 0;
        void CheckRuntime()
        {
            checks++;
            if (!available) throw new AppUpdateRuntimeMissingException();
            AppUpdateRuntimeCompatibility.EnsureAvailable(w.Target);
        }
        if (afterPrepare)
        {
            using (var transaction = await w.PrepareAsync(runtimeCheck: CheckRuntime))
            {
                Assert.Equal(1, checks, "Prepare performs a runtime compatibility check");
                available = false;
                await Assert.ThrowsAsync<AppUpdateRuntimeMissingException>(() => transaction.ApplyAsync(0, CancellationToken.None));
                Assert.True(File.Exists(w.Target), "Runtime refusal leaves the original path present while its exact handle is protected.");
            }
            Assert.Equal(2, checks, "Apply rechecks immediately before the first replacement rename");
        }
        else
            await Assert.ThrowsAsync<AppUpdateRuntimeMissingException>(async () => { using var unexpected = await w.PrepareAsync(runtimeCheck: CheckRuntime); });
        await w.AssertOriginalAsync();
        Assert.Equal(fixture.Hash, await Fixture.HashAsync(w.Package), "Runtime refusal retains the verified candidate for retry");
        w.AssertClean();
    }

    private static async Task PinsAsync(string root, Fixture fixture)
    {
        using var w = new World(root, fixture);
        using (var transaction = await w.PrepareAsync())
        {
            await w.AssertOriginalAsync();
            var temporary = w.TemporaryFiles();
            Assert.Equal(2, temporary.Length, "Prepare creates two temporary protected objects");
            Assert.Blocked(() => { using var file = new FileStream(w.Target, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete); });
            Assert.Blocked(() => File.Delete(w.Target));
            foreach (var path in temporary)
            {
                Assert.Blocked(() => { using var file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete); });
                Assert.Blocked(() => File.Delete(path));
            }
            Assert.Blocked(() => Directory.Move(w.AppDirectory, w.AppDirectory + "-renamed"));
        }
        await w.AssertOriginalAsync();
        w.AssertClean();
    }

    private static async Task AbandonAsync(string root, Fixture fixture)
    {
        using var w = new World(root, fixture);
        var transaction = await w.PrepareAsync();
        Assert.Equal(2, w.TemporaryFiles().Length, "Prepared transaction has temporary protection");
        transaction.Dispose();
        transaction.Dispose();
        await w.AssertOriginalAsync();
        w.AssertClean();
        await Assert.ThrowsAsync<InvalidOperationException>(() => transaction.ApplyAsync(0, CancellationToken.None));
    }

    private static async Task CancelPrepareAsync(string root, Fixture fixture)
    {
        using var w = new World(root, fixture);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => { using var unexpected = await w.PrepareAsync(cancellation.Token); });
        await w.AssertOriginalAsync();
        w.AssertClean();
    }

    private static async Task CancelApplyAsync(string root, Fixture fixture)
    {
        using var w = new World(root, fixture);
        using (var transaction = await w.PrepareAsync())
        {
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => transaction.ApplyAsync(0, cancellation.Token));
            await w.AssertOriginalAsync();
        }
        await w.AssertOriginalAsync();
        w.AssertClean();
    }

    private static async Task WrongOldHashAsync(string root, Fixture fixture)
    {
        using var w = new World(root, fixture);
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
        { using var unexpected = await w.PrepareAsync(oldHash: new string('0', 64)); });
        await w.AssertOriginalAsync();
        w.AssertClean();
    }

    private static async Task TamperedPackageAsync(string root, Fixture fixture)
    {
        using var w = new World(root, fixture);
        using (var file = new FileStream(w.Package, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            file.Position = file.Length - 1;
            var last = file.ReadByte();
            file.Position--;
            file.WriteByte((byte)(last ^ 0x5a));
        }
        Assert.Equal(fixture.Size, new FileInfo(w.Package).Length, "Tampered package keeps the trusted byte length");
        await Assert.ThrowsAsync<InvalidDataException>(async () => { using var unexpected = await w.PrepareAsync(); });
        await w.AssertOriginalAsync();
        w.AssertClean();
    }

    private static async Task WrongVersionAsync(string root, Fixture fixture)
    {
        using var w = new World(root, fixture);
        var candidate = new Version(fixture.Version.Major, fixture.Version.Minor, fixture.Version.Build + 1);
        var trusted = fixture.Release(candidate);
        Assert.Equal(fixture.Hash, trusted.Sha256, "Wrong-version payload still has the correctly trusted digest");
        await Assert.ThrowsAsync<InvalidDataException>(async () => { using var unexpected = await w.PrepareAsync(release: trusted); });
        await w.AssertOriginalAsync();
        w.AssertClean();
    }

    private static async Task LockedTargetAsync(string root, Fixture fixture)
    {
        using var w = new World(root, fixture);
        using (var locked = new FileStream(w.Target, FileMode.Open, FileAccess.Read, FileShare.None))
            await Assert.RejectedAsync(async () => { using var unexpected = await w.PrepareAsync(); });
        await w.AssertOriginalAsync();
        w.AssertClean();
    }

    private static async Task LockedPackageAsync(string root, Fixture fixture)
    {
        using var w = new World(root, fixture);
        using (var locked = new FileStream(w.Package, FileMode.Open, FileAccess.Read, FileShare.None))
            await Assert.RejectedAsync(async () => { using var unexpected = await w.PrepareAsync(); });
        await w.AssertOriginalAsync();
        Assert.Equal(fixture.Hash, await Fixture.HashAsync(w.Package), "Locked package remains intact");
        w.AssertClean();
    }

    private static async Task LockedApplyAsync(string root, Fixture fixture)
    {
        using var w = new World(root, fixture);
        using (var transaction = await w.PrepareAsync())
        using (var noDeleteShare = new FileStream(w.Target, FileMode.Open, FileAccess.Read, FileShare.Read))
            await Assert.RejectedAsync(() => transaction.ApplyAsync(0, CancellationToken.None));
        await w.AssertOriginalAsync();
        var protection = w.TemporaryFiles();
        Assert.True(protection.All(path => Path.GetExtension(path) == ".original"), "A failed late pin must not leave a ready stage or displaced old pathname.");
        Assert.True(protection.Length <= 1, "Only this failed transaction's temporary recovery protection may remain.");
        foreach (var path in protection)
            Assert.Equal(w.OldHash, await Fixture.HashAsync(path), "Retained recovery protection has the exact original bytes");
    }

    private static async Task HardLinkedTargetAsync(string root, Fixture fixture)
    {
        using var w = new World(root, fixture);
        var alias = Path.Combine(w.Root, "old-hardlink.exe");
        NativeLinks.HardLink(alias, w.Target);
        await Assert.ThrowsAsync<InvalidDataException>(async () => { using var unexpected = await w.PrepareAsync(); });
        await w.AssertOriginalAsync();
        Assert.Equal(w.OldHash, await Fixture.HashAsync(alias), "Rejecting the old hard link preserves both directory entries");
        w.AssertClean();
    }

    private static async Task HardLinkedPackageAsync(string root, Fixture fixture)
    {
        using var w = new World(root, fixture);
        var alias = Path.Combine(w.Root, "package-hardlink.exe");
        NativeLinks.HardLink(alias, w.Package);
        await Assert.ThrowsAsync<InvalidDataException>(async () => { using var unexpected = await w.PrepareAsync(); });
        await w.AssertOriginalAsync();
        Assert.Equal(fixture.Hash, await Fixture.HashAsync(w.Package), "Hard-linked package remains unchanged");
        Assert.Equal(fixture.Hash, await Fixture.HashAsync(alias), "The package's other directory entry remains unchanged");
        w.AssertClean();
    }

    private static async Task JunctionTargetAsync(string root, Fixture fixture)
    {
        using var w = new World(root, fixture);
        var alias = w.JunctionTo(w.AppDirectory);
        Assert.True((File.GetAttributes(alias) & FileAttributes.ReparsePoint) != 0, "Fixture must be an actual Windows reparse point.");
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
        { using var unexpected = await w.PrepareAsync(target: Path.Combine(alias, Path.GetFileName(w.Target))); });
        await w.AssertOriginalAsync();
        w.AssertClean();
    }

    private static async Task JunctionPackageAsync(string root, Fixture fixture)
    {
        using var w = new World(root, fixture);
        var alias = w.JunctionTo(w.PackageDirectory);
        Assert.True((File.GetAttributes(alias) & FileAttributes.ReparsePoint) != 0, "Fixture must be an actual Windows reparse point.");
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
        { using var unexpected = await w.PrepareAsync(package: Path.Combine(alias, Path.GetFileName(w.Package))); });
        await w.AssertOriginalAsync();
        Assert.Equal(fixture.Hash, await Fixture.HashAsync(w.Package), "Rejected reparse path leaves the actual package intact");
        w.AssertClean();
    }
}
