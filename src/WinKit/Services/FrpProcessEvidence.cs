using System.IO;
using System.Text;

namespace WinKit.Services;

/// <summary>Accepts only an unambiguous explicit config option; never guesses a default path or process working directory.</summary>
public static class FrpProcessEvidence
{
    public static bool TryGetExplicitConfigPath(string commandLine, string executablePath, out string configPath)
    {
        configPath = "";
        if (commandLine.Length > 16 * 1024 || !IsLocalAbsoluteFile(executablePath)
            || !Path.GetFileName(executablePath).Equals("frpc.exe", StringComparison.OrdinalIgnoreCase)) return false;
        var args = TokenizeWindows(commandLine);
        if (args is null || args.Count is < 2 or > 3
            || !Path.GetFileName(args[0]).Equals("frpc.exe", StringComparison.OrdinalIgnoreCase)) return false;
        if (Path.IsPathFullyQualified(args[0]) && !Path.GetFullPath(args[0]).Equals(Path.GetFullPath(executablePath), StringComparison.OrdinalIgnoreCase)) return false;
        string candidate;
        if (args.Count == 3 && args[1] is "-c" or "--config") candidate = args[2];
        else if (args.Count == 2 && args[1].StartsWith("--config=", StringComparison.Ordinal)) candidate = args[1][9..];
        else return false; // Other flags/subcommands can override mappings or refer to a different runtime.
        if (!IsLocalAbsoluteFile(candidate)) return false;
        var extension = Path.GetExtension(candidate);
        if (!extension.Equals(".ini", StringComparison.OrdinalIgnoreCase)
            && !extension.Equals(".toml", StringComparison.OrdinalIgnoreCase)) return false;
        try { configPath = Path.GetFullPath(candidate); return true; }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    internal static bool IsLocalAbsoluteFile(string path)
    {
        // UNC/device paths can initiate remote reads. Only drive-rooted local paths are eligible.
        if (path.Length is < 4 or > 2048 || !char.IsAsciiLetter(path[0]) || path[1] != ':'
            || path[2] != '\\' && path[2] != '/' || path.AsSpan(2).Contains(':')
            || path.Any(char.IsControl) || path.Contains('%') || path.Contains('$')
            || path.Contains('*') || path.Contains('?')) return false;
        return Path.IsPathFullyQualified(path);
    }

    private static List<string>? TokenizeWindows(string commandLine)
    {
        var args = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        var started = false;
        for (var index = 0; index < commandLine.Length; index++)
        {
            var character = commandLine[index];
            if (character == '\\')
            {
                var start = index;
                while (index < commandLine.Length && commandLine[index] == '\\') index++;
                var count = index - start;
                if (index < commandLine.Length && commandLine[index] == '"')
                {
                    current.Append('\\', count / 2);
                    if (count % 2 == 0) quoted = !quoted;
                    else current.Append('"');
                }
                else
                {
                    current.Append('\\', count);
                    index--;
                }
                started = true;
            }
            else if (character == '"') { quoted = !quoted; started = true; }
            else if (char.IsWhiteSpace(character) && !quoted)
            {
                if (!started) continue;
                args.Add(current.ToString());
                if (args.Count > 8) return null;
                current.Clear();
                started = false;
            }
            else { current.Append(character); started = true; }
        }
        if (quoted) return null;
        if (started) args.Add(current.ToString());
        return args;
    }
}
