using System.IO;
using System.Text.RegularExpressions;

namespace WinKit.Services;

internal enum CleanupPathState { Unknown, Exists, Missing }

internal readonly record struct CleanupPathCheck(CleanupPathState State, string Path = "");

/// <summary>Read-only evidence for destructive registry cleanup. Unknown is never removable.</summary>
internal sealed class RegistryCleanupSafety
{
    private readonly Func<string, bool, CleanupPathState> _probe;
    private readonly Func<string, string> _expand;
    private readonly string[] _searchDirectories;
    private static readonly Regex CommandEnd = new(@"[.](?:exe|com|cmd|bat|dll|ocx|cpl|sys|ax)(?=$| |,)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal RegistryCleanupSafety(Func<string, bool, CleanupPathState>? probe = null,
        Func<string, string>? expand = null, IEnumerable<string>? searchDirectories = null)
    {
        _probe = probe ?? ProbePath;
        _expand = expand ?? Environment.ExpandEnvironmentVariables;
        _searchDirectories = (searchDirectories ?? DefaultSearchDirectories()).Where(p => !string.IsNullOrWhiteSpace(p)).ToArray();
    }

    internal CleanupPathCheck InspectCommand(string? raw, bool isModule = false)
    {
        if (string.IsNullOrWhiteSpace(raw)) return new(CleanupPathState.Unknown);
        string command;
        try { command = _expand(raw.Trim()); }
        catch { return new(CleanupPathState.Unknown); }
        if (string.IsNullOrWhiteSpace(command) || command.Any(char.IsControl)) return new(CleanupPathState.Unknown);

        string target;
        var quoted = command.StartsWith('"');
        if (quoted)
        {
            var end = command.IndexOf('"', 1);
            if (end <= 1 || (end + 1 < command.Length && !char.IsWhiteSpace(command[end + 1]))) return new(CleanupPathState.Unknown);
            target = command[1..end];
            if (isModule && !string.IsNullOrWhiteSpace(command[(end + 1)..])) return new(CleanupPathState.Unknown);
        }
        else if (isModule)
        {
            // InprocServer32 contains a module path, not executable arguments.
            target = command;
        }
        else
        {
            var end = CommandEnd.Match(command);
            target = end.Success ? command[..(end.Index + end.Length)] : command.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[0];
        }
        if (target.Length == 0 || target.Contains('"') || target.Contains(',')) return new(CleanupPathState.Unknown);
        // Only an unresolved variable in the target itself hides the real path; placeholders such as "%1" in arguments do not.
        if (target.Contains('%')) return new(CleanupPathState.Unknown, target);
        if (IsLocalAbsolute(target))
        {
            var result = Probe(target, false);
            // A module registration is a path only; malformed suffixes must never become missing-file evidence.
            if (isModule && result.State == CleanupPathState.Missing
                && !new[] { ".dll", ".ocx", ".cpl", ".sys", ".ax" }.Contains(Path.GetExtension(target), StringComparer.OrdinalIgnoreCase))
                return new(CleanupPathState.Unknown, target);
            // Unquoted paths with spaces have ambiguous Windows executable-prefix resolution.
            if (result.State == CleanupPathState.Missing && (!Path.HasExtension(target) || (!isModule && !quoted && (command.Any(char.IsWhiteSpace) || command.Length != target.Length)))) return new(CleanupPathState.Unknown, target);
            return result;
        }
        if (target.Contains('\\') || target.Contains('/') || target.Contains(':')) return new(CleanupPathState.Unknown, target);

        var names = Path.HasExtension(target) ? new[] { target } : new[] { target + ".exe", target + ".com", target + ".cmd", target + ".bat", target + ".dll" };
        foreach (var directory in _searchDirectories)
        {
            string expanded;
            try { expanded = _expand(directory.Trim().Trim('"')); }
            catch { continue; }
            if (!IsLocalAbsolute(expanded) || expanded.Contains('%')) continue;
            foreach (var name in names)
            {
                var result = Probe(Path.Combine(expanded, name), false);
                if (result.State == CleanupPathState.Exists) return result;
            }
        }
        // App Paths, the loader and a different launch environment may resolve bare names.
        return new(CleanupPathState.Unknown, target);
    }

    internal CleanupPathCheck InspectDirectory(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return new(CleanupPathState.Unknown);
        string path;
        try { path = UnquotePath(_expand(raw.Trim())); }
        catch { return new(CleanupPathState.Unknown); }
        return path.Contains('%') || path.Any(char.IsControl) || !IsLocalAbsolute(path) ? new(CleanupPathState.Unknown, path) : Probe(path, true);
    }

    internal bool IsWithinDirectory(string path, string directory)
    {
        try
        {
            path = UnquotePath(_expand(path.Trim()));
            directory = UnquotePath(_expand(directory.Trim()));
            if (!IsLocalAbsolute(path) || !IsLocalAbsolute(directory) || path.Contains('%') || directory.Contains('%')) return false;
            path = Path.GetFullPath(path).TrimEnd('\\', '/');
            directory = Path.GetFullPath(directory).TrimEnd('\\', '/');
            return IsLocalAbsolute(path) && IsLocalAbsolute(directory) && directory.Length > 2
                && path.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    internal static bool EvidenceStillMatches(string? expectedFingerprint, string? currentFingerprint, CleanupPathState currentState) =>
        expectedFingerprint is not null && currentFingerprint is not null
        && string.Equals(expectedFingerprint, currentFingerprint, StringComparison.Ordinal)
        && currentState == CleanupPathState.Missing;

    private static string UnquotePath(string path)
    {
        if (path.Length >= 2 && path[0] == '"' && path[^1] == '"') path = path[1..^1];
        if (path.Contains('"')) throw new FormatException("Unmatched path quote.");
        return path;
    }

    private CleanupPathCheck Probe(string path, bool directory)
    {
        try { return new(_probe(path, directory), path); }
        catch { return new(CleanupPathState.Unknown, path); }
    }

    private static bool IsLocalAbsolute(string path) => path.Length >= 3 && char.IsAsciiLetter(path[0])
        && path[1] == ':' && path[2] is '\\' or '/'
        && !path.Contains('\0');

    private static CleanupPathState ProbePath(string path, bool directory)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            return attributes.HasFlag(FileAttributes.Directory) == directory ? CleanupPathState.Exists : CleanupPathState.Unknown;
        }
        catch (FileNotFoundException) { return DriveReady(path) ? CleanupPathState.Missing : CleanupPathState.Unknown; }
        catch (DirectoryNotFoundException) { return DriveReady(path) ? CleanupPathState.Missing : CleanupPathState.Unknown; }
        catch { return CleanupPathState.Unknown; }
    }

    private static bool DriveReady(string path)
    {
        try { return new DriveInfo(path[..3]).IsReady; }
        catch { return false; }
    }

    private static IEnumerable<string> DefaultSearchDirectories()
    {
        yield return Environment.SystemDirectory;
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!string.IsNullOrWhiteSpace(windows))
        {
            yield return Path.Combine(windows, "System32");
            yield return Path.Combine(windows, "SysWOW64");
            yield return windows;
        }
        foreach (var path in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';')) yield return path;
    }
}
