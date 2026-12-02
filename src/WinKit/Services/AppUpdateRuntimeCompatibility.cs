using System.IO;
using System.Globalization;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;

namespace WinKit.Services;

/// <summary>Read-only preflight for the release's net10.0, x64 WindowsDesktop framework dependency.</summary>
internal static class AppUpdateRuntimeCompatibility
{
    internal const string InstallationGuidance = "更新需要 x64 .NET 10 Windows Desktop Runtime（桌面运行时）。当前程序和版本已保留，不会自动安装运行时。请从 https://dotnet.microsoft.com/zh-cn/download/dotnet/10.0 的 Windows / .NET Desktop Runtime 下载并手动安装 x64 版本，然后重试更新；若设置了 DOTNET_ROOT_X64、DOTNET_ROOT 或 DOTNET_ROLL_FORWARD，请确认它们指向并允许此运行时。";

    internal static void EnsureAvailable(string executablePath)
    {
        try
        {
            if (OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64
                // Default apphost search must not select an unrelated app-local hostfxr.
                && !File.Exists(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(executablePath))!, "hostfxr.dll"))
                && IsSupportedRollForward(Environment.GetEnvironmentVariable("DOTNET_ROLL_FORWARD"),
                    Environment.GetEnvironmentVariable("DOTNET_ROLL_FORWARD_TO_PRERELEASE")))
            {
                var root = ResolveRoot(Environment.GetEnvironmentVariable, RegisteredRoot,
                    Path.Combine(Environment.GetEnvironmentVariable("ProgramFiles")
                        ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet"));
                if (root is not null && IsCompatibleRoot(root)) return;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or System.Security.SecurityException) { }
        throw new AppUpdateRuntimeMissingException();
    }

    internal static bool IsSupportedRollForward(string? policy, string? prerelease) =>
        (string.IsNullOrEmpty(policy) || policy.Equals("LatestPatch", StringComparison.OrdinalIgnoreCase)
            || policy.Equals("Minor", StringComparison.OrdinalIgnoreCase))
        && (string.IsNullOrEmpty(prerelease) || prerelease == "0");

    // Mirrors x64 apphost precedence, not dotnet.exe/PATH and not the current process's loaded runtime.
    // Once an existing environment root or a registered root wins, never fall back to another installation.
    internal static string? ResolveRoot(Func<string, string?> environment, Func<string?> registeredRoot, string defaultRoot)
    {
        foreach (var variable in new[] { "DOTNET_ROOT_X64", "DOTNET_ROOT" })
        {
            var value = environment(variable);
            if (!string.IsNullOrEmpty(value) && Directory.Exists(value)) return Path.GetFullPath(value);
        }
        var registered = registeredRoot();
        return !string.IsNullOrEmpty(registered) ? Path.GetFullPath(registered)
            : Directory.Exists(defaultRoot) ? Path.GetFullPath(defaultRoot) : null;
    }

    private static string? RegisteredRoot()
    {
        if (!OperatingSystem.IsWindows()) return null;
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
        using var key = machine.OpenSubKey(@"SOFTWARE\dotnet\Setup\InstalledVersions\x64", writable: false);
        return key?.GetValue("InstallLocation", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
    }

    internal static bool IsCompatibleRoot(string root)
    {
        try
        {
            var fxrRoot = Path.Combine(root, "host", "fxr");
            if (!Directory.Exists(fxrRoot)) return false;
            var fxr = Directory.GetDirectories(fxrRoot)
                .Select(path => (Path: path, Version: HostVersion(path)))
                .Where(item => item.Version is not null)
                .OrderByDescending(item => item.Path, Comparer<string>.Create(CompareHostVersions)).FirstOrDefault();
            if (fxr.Version is null || fxr.Version.Major < 10 || !IsNativeX64(Path.Combine(fxr.Path, "hostfxr.dll"))) return false;
            var core = SelectFramework(root, "Microsoft.NETCore.App");
            var desktop = SelectFramework(root, "Microsoft.WindowsDesktop.App");
            return core.Version is not null && desktop.Version is not null
                && HasFramework(core.Path, "Microsoft.NETCore.App", core: true)
                && HasFramework(desktop.Path, "Microsoft.WindowsDesktop.App", core: false)
                && SatisfiesDesktopDependency(desktop.Path, core.Version);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or BadImageFormatException or JsonException or InvalidOperationException or System.Security.SecurityException)
        { return false; }
    }

    private static Version? StableVersion(string path) => AppUpdateVersion.TryParse(Path.GetFileName(path), out var version, out var prerelease)
        && !prerelease && AppUpdateVersion.StableText(version) == Path.GetFileName(path) ? version : null;

    private static Version? HostVersion(string path) => AppUpdateVersion.TryParse(Path.GetFileName(path), out var version, out _)
        ? version : null;

    private static int CompareHostVersions(string left, string right)
    {
        var comparison = HostVersion(left)!.CompareTo(HostVersion(right));
        if (comparison != 0) return comparison;
        var first = Path.GetFileName(left).Split('+')[0].Split('-', 2);
        var second = Path.GetFileName(right).Split('+')[0].Split('-', 2);
        if (first.Length == 1 || second.Length == 1) return second.Length.CompareTo(first.Length);
        var a = first[1].Split('.'); var b = second[1].Split('.');
        for (var index = 0; index < Math.Min(a.Length, b.Length); index++)
        {
            var numericA = uint.TryParse(a[index], NumberStyles.None, CultureInfo.InvariantCulture, out var valueA);
            var numericB = uint.TryParse(b[index], NumberStyles.None, CultureInfo.InvariantCulture, out var valueB);
            comparison = numericA && numericB ? valueA.CompareTo(valueB)
                : numericA != numericB ? numericA ? -1 : 1 : 0;
            if (comparison == 0) comparison = string.CompareOrdinal(a[index], b[index]);
            if (comparison != 0) return comparison;
        }
        return a.Length.CompareTo(b.Length);
    }

    private static (string Path, Version? Version) SelectFramework(string root, string name)
    {
        var shared = Path.Combine(root, "shared", name);
        if (!Directory.Exists(shared)) return ("", null);
        return Directory.GetDirectories(shared).Select(path => (Path: path, Version: StableVersion(path)))
            .Where(item => item.Version is { Major: 10, Minor: 0 }).OrderByDescending(item => item.Version).FirstOrDefault();
    }

    private static bool SatisfiesDesktopDependency(string desktop, Version core)
    {
        // WindowsDesktop 10.0.x can itself require a newer Core patch than the app's baseline.
        using var config = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(desktop, "Microsoft.WindowsDesktop.App.runtimeconfig.json")));
        if (!config.RootElement.TryGetProperty("runtimeOptions", out var options)
            || !options.TryGetProperty("framework", out var framework)
            || !framework.TryGetProperty("name", out var name) || name.GetString() != "Microsoft.NETCore.App"
            || !framework.TryGetProperty("version", out var value) || value.ValueKind != JsonValueKind.String
            || !Version.TryParse(value.GetString(), out var required)
            || required.Major != 10 || required.Minor != 0 || required.Build < 0 || required.Revision >= 0
            || core < required) return false;
        return !options.TryGetProperty("rollForward", out var policy)
            || policy.ValueKind == JsonValueKind.String && policy.GetString() == "LatestPatch";
    }

    private static bool HasFramework(string directory, string name, bool core)
    {
        if (!File.Exists(Path.Combine(directory, name + ".deps.json"))) return false;
        return core
            ? IsNativeX64(Path.Combine(directory, "coreclr.dll"))
                && IsNativeX64(Path.Combine(directory, "clrjit.dll"))
                && IsNativeX64(Path.Combine(directory, "hostpolicy.dll"))
                && IsAssembly(Path.Combine(directory, "System.Private.CoreLib.dll"), "System.Private.CoreLib")
            : IsNativeX64(Path.Combine(directory, "PresentationNative_cor3.dll"))
                && IsNativeX64(Path.Combine(directory, "wpfgfx_cor3.dll"))
                && IsAssembly(Path.Combine(directory, "PresentationFramework.dll"), "PresentationFramework")
                && IsAssembly(Path.Combine(directory, "PresentationCore.dll"), "PresentationCore")
                && IsAssembly(Path.Combine(directory, "WindowsBase.dll"), "WindowsBase");
    }

    private static bool IsNativeX64(string path)
    {
        using var file = File.OpenRead(path);
        using var pe = new PEReader(file);
        return pe.PEHeaders.CoffHeader.Machine == Machine.Amd64
            && pe.PEHeaders.PEHeader?.Magic == PEMagic.PE32Plus && pe.PEHeaders.IsDll;
    }

    private static bool IsAssembly(string path, string name)
    {
        using var file = File.OpenRead(path);
        using var pe = new PEReader(file);
        if (!pe.HasMetadata) return false;
        var metadata = pe.GetMetadataReader();
        if (!metadata.IsAssembly) return false;
        var definition = metadata.GetAssemblyDefinition();
        return metadata.GetString(definition.Name) == name && definition.Version.Major == 10;
    }
}

internal sealed class AppUpdateRuntimeMissingException : IOException
{
    internal AppUpdateRuntimeMissingException() : base(AppUpdateRuntimeCompatibility.InstallationGuidance) { }
}
