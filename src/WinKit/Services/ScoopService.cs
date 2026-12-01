using System.IO;
using System.Text.Json;
using System.Text;
using System.Text.RegularExpressions;

namespace WinKit.Services;

public sealed class ScoopPackage
{
    public string Name { get; init; } = "";
    public string Version { get; init; } = "";
    public string LatestVersion { get; init; } = "";
    public string Bucket { get; init; } = "";
    public string InstallPath { get; init; } = "";
    public bool IsGlobal { get; init; }
    public string Root { get; init; } = "";

    /// <summary>读不到已装版本时不报“可升级”，否则界面会出现「未知 → 26.06」这种假升级。</summary>
    public bool HasUpdate => !string.IsNullOrWhiteSpace(Version)
                             && Version != "版本未知"
                             && !string.IsNullOrWhiteSpace(LatestVersion)
                             && !VersionsEqual(Version, LatestVersion);

    public string VersionText => HasUpdate ? $"{Version} → {LatestVersion}" : Version;
    public string SourceText => IsGlobal ? $"scoop（全局 {Bucket}）" : $"scoop（{Bucket}）";

    internal static bool VersionsEqual(string a, string b)
        => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Scoop 包管理集成：直接读本地目录，不依赖 scoop 命令。
/// 已装版本来自 apps\&lt;name&gt;\current\manifest.json，可升级版本来自 buckets\&lt;bucket&gt;\bucket\&lt;name&gt;.json。
/// 只有真正执行升级时才调用 scoop.exe（需要网络）。
/// </summary>
public sealed class ScoopService
{
    internal sealed record ScoopRoot(string Path, bool IsGlobal);
    private readonly IReadOnlyList<ScoopRoot> _roots;
    private readonly Func<string, string> _readManifestText;
    private readonly PackageCommandRunner _run;
    public string? Root => _roots.FirstOrDefault()?.Path;
    public bool IsInstalled => _roots.Count > 0;

    public ScoopService() : this((IEnumerable<string>?)null) { }
    public ScoopService(IEnumerable<string>? roots) : this(roots, File.ReadAllText) { }
    internal ScoopService(IEnumerable<string>? roots, Func<string, string> readManifestText)
        : this(roots?.Select(root => new ScoopRoot(root, IsDefaultGlobalRoot(root))) ?? DefaultRoots(), readManifestText) { }

    internal ScoopService(IEnumerable<ScoopRoot> roots, Func<string, string> readManifestText, PackageCommandRunner? run = null)
    {
        _readManifestText = readManifestText;
        _run = run ?? ((exe, args, timeout) => AppManagerService.RunProcessAsync(exe, args, timeout));
        _roots = roots.Where(r => !string.IsNullOrWhiteSpace(r.Path))
            .Select(r => r with { Path = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(r.Path)) })
            .Where(r => Directory.Exists(System.IO.Path.Combine(r.Path, "apps")))
            .DistinctBy(r => r.Path, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static IEnumerable<ScoopRoot> DefaultRoots()
    {
        var user = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "scoop");
        var global = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "scoop");
        var customUser = Environment.GetEnvironmentVariable("SCOOP");
        var customGlobal = Environment.GetEnvironmentVariable("SCOOP_GLOBAL");
        if (!string.IsNullOrWhiteSpace(customUser)) yield return new(customUser, false);
        if (!string.IsNullOrWhiteSpace(customGlobal)) yield return new(customGlobal, true);
        yield return new(user, false); yield return new(global, true);
    }

    private static bool IsDefaultGlobalRoot(string root)
        => Path.GetFullPath(root).Equals(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "scoop"), StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SCOOP_GLOBAL")) && Path.GetFullPath(root).Equals(Path.GetFullPath(Environment.GetEnvironmentVariable("SCOOP_GLOBAL")!), StringComparison.OrdinalIgnoreCase));

    /// <summary>枚举本机 scoop 已安装包，并和本地 bucket 清单比对出可升级版本。</summary>
    public List<ScoopPackage> Load()
    {
        var packages = new List<ScoopPackage>();
        foreach (var root in _roots)
        {
        var appsDir = Path.Combine(root.Path, "apps");
        if (!Directory.Exists(appsDir)) continue;

        var bucketsDir = Path.Combine(root.Path, "buckets");
        var bucketDirs = Directory.Exists(bucketsDir) ? Directory.GetDirectories(bucketsDir) : Array.Empty<string>();

        foreach (var appDir in Directory.GetDirectories(appsDir))
        {
            var name = Path.GetFileName(appDir);
            var currentDir = Path.Combine(appDir, "current");
            if (!Directory.Exists(currentDir)) continue;

            var (version, bucket) = ReadManifest(currentDir);

            // scoop 自身是自举安装的，没有清单文件；读不到版本时如实标注，不猜
            if (string.IsNullOrWhiteSpace(version)) version = "版本未知";

            // bucket 清单里找不到时按当前版本处理（不虚报可升级）
            var info = FindLatestVersion(root.Path, name, bucket, bucketDirs);
            var latestVersion = info.Version ?? version;
            var bucketName = !string.IsNullOrWhiteSpace(info.Bucket) ? info.Bucket! : bucket;

            packages.Add(new ScoopPackage
            {
                Name = name,
                Version = version,
                LatestVersion = latestVersion,
                Bucket = string.IsNullOrWhiteSpace(bucketName) ? "?" : bucketName,
                InstallPath = currentDir,
                IsGlobal = root.IsGlobal,
                Root = root.Path
            });
        }

        }
        return packages
            .OrderByDescending(p => p.HasUpdate)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private (string Version, string Bucket) ReadManifest(string currentDir)
    {
        // 两种文件名并存：老包是 manifest.json，新包（7zip/git/go/nodejs 等）是 scoop-manifest.json。
        // 只认前者会让十几个包的版本读成空，进而误报“可升级到空版本”。
        foreach (var fileName in new[] { "scoop-manifest.json", "manifest.json" })
        {
            var path = Path.Combine(currentDir, fileName);
            if (!File.Exists(path)) continue;

            try
            {
                using var doc = JsonDocument.Parse(_readManifestText(path));
                var root = doc.RootElement;

                var version = root.TryGetProperty("version", out var v) ? v.GetString() ?? "" : "";

                // bucket 字段常常是空的，退回读 scoop-install.json 或从安装路径推断
                var bucket = root.TryGetProperty("bucket", out var b) ? b.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(bucket))
                    bucket = ReadInstallBucket(currentDir);

                return (version, bucket);
            }
            catch (Exception)
            {
                // 换下一个文件名再试
            }
        }

        return ("", "");
    }

    /// <summary>scoop-install.json 记录了真正来源的 bucket（比清单里的 bucket 字段可靠）。</summary>
    private string ReadInstallBucket(string currentDir)
    {
        var installFile = Path.Combine(currentDir, "scoop-install.json");
        if (!File.Exists(installFile)) return "";

        try
        {
            using var doc = JsonDocument.Parse(_readManifestText(installFile));
            return doc.RootElement.TryGetProperty("bucket", out var b) ? b.GetString() ?? "" : "";
        }
        catch (Exception)
        {
            return "";
        }
    }

    /// <summary>只读已安装包的同名清单；已知来源时不从别的 bucket 借用版本。</summary>
    private (string? Version, string? Bucket) FindLatestVersion(
        string root, string name, string bucket, IEnumerable<string> bucketDirs)
    {
        if (!string.IsNullOrWhiteSpace(bucket)
            && (bucket is "." or ".." || bucket.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            return (null, null);

        var candidates = string.IsNullOrWhiteSpace(bucket)
            ? bucketDirs
            : new[] { Path.Combine(root, "buckets", bucket) };
        foreach (var bucketDir in candidates)
        {
            var file = Path.Combine(bucketDir, "bucket", name + ".json");
            if (!File.Exists(file)) continue;
            try
            {
                using var doc = JsonDocument.Parse(_readManifestText(file));
                var version = doc.RootElement.TryGetProperty("version", out var value) ? value.GetString() : null;
                if (!string.IsNullOrWhiteSpace(version)) return (version, Path.GetFileName(bucketDir));
            }
            catch (Exception)
            {
                // 损坏的目标清单不应妨碍枚举其它已装包。
            }
        }
        return (null, null);
    }

    internal static string CleanPowerShellOutput(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        if (!text.TrimStart().StartsWith("#< CLIXML", StringComparison.Ordinal)) return text;
        try
        {
            var xml = text[(text.IndexOf("#< CLIXML", StringComparison.Ordinal) + 9)..].Trim();
            using var reader = System.Xml.XmlReader.Create(new StringReader(xml), new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null });
            var document = System.Xml.Linq.XDocument.Load(reader);
            return string.Join(Environment.NewLine, document.Descendants().Where(e => e.Name.LocalName == "S" && (string?)e.Attribute("S") is "Error" or "Warning" or "Information")
                .Select(e => Regex.Replace(e.Value, "_x([0-9a-fA-F]{4})_", m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString()))).Trim();
        }
        catch (System.Xml.XmlException) { return "PowerShell 错误输出格式无法解析，请检查 Scoop 与脚本执行策略。"; }
    }

    /// <summary>仅对所选根目录与作用域的一个包执行动作，不经 cmd.exe 拼接。</summary>
    public async Task<(bool Ok, string Message)> RunPackageAsync(string root, string package, bool isGlobal, string verb, TimeSpan? timeout = null)
    {
        try
        {
            var selected = _roots.SingleOrDefault(r => r.Path.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), StringComparison.OrdinalIgnoreCase) && r.IsGlobal == isGlobal);
            if (selected is null) return (false, "所选 Scoop 根目录或作用域已变化，请重新检测。");
            if (verb is not ("update" or "uninstall" or "cleanup") || !Regex.IsMatch(package, "^[a-zA-Z0-9][a-zA-Z0-9._-]*$"))
                return (false, "Scoop 动作或包名无效。");
            if (!Directory.Exists(Path.Combine(selected.Path, "apps", package, "current")))
                return (false, "所选根目录中未找到该包，请重新检测。");
            var commandRoot = new[] { selected }.Concat(_roots.Where(r => !r.IsGlobal))
                .FirstOrDefault(r => File.Exists(Path.Combine(r.Path, "apps", "scoop", "current", "bin", "scoop.ps1")));
            if (commandRoot is null) return (false, "未找到所选安装使用的 scoop.ps1；未执行动作。");
            // PowerShell 把 ' 与 ‘ ’ ‚ ‛ 都当作单引号，单引号字符串里这几种字符都要成对写。
            static string Quote(string value) => "'" + value.Replace("'", "''").Replace("\u2018", "\u2018\u2018").Replace("\u2019", "\u2019\u2019").Replace("\u201A", "\u201A\u201A").Replace("\u201B", "\u201B\u201B") + "'";
            var scriptPath = Path.Combine(commandRoot.Path, "apps", "scoop", "current", "bin", "scoop.ps1");
            var userRoot = isGlobal ? commandRoot.Path : selected.Path;
            var globalRoot = isGlobal ? selected.Path : _roots.FirstOrDefault(r => r.IsGlobal)?.Path
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "scoop");
            var script = $"$ErrorActionPreference='Stop'; [Console]::OutputEncoding=[Text.Encoding]::UTF8; $OutputEncoding=[Console]::OutputEncoding; $env:SCOOP={Quote(userRoot)}; $env:SCOOP_GLOBAL={Quote(globalRoot)}; & {Quote(scriptPath)} {Quote(verb)} {Quote(package)}{(isGlobal ? " '--global'" : "")}; if (-not $?) {{ exit 1 }}; exit 0";
            var args = new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) };
            var (code, output, error) = await _run("powershell.exe", args, timeout ?? TimeSpan.FromMinutes(5)).ConfigureAwait(false);
            var text = string.Join("\n", new[] { CleanPowerShellOutput(output), CleanPowerShellOutput(error) }.Where(t => !string.IsNullOrWhiteSpace(t))).Trim();
            return code == 0 ? (true, text.Length == 0 ? "命令已完成，请刷新核验。" : text)
                : (false, $"Scoop 返回失败（错误码 {code}）：{text}");
        }
        catch (Exception ex) { return (false, $"Scoop 操作未执行：{ex.Message}"); }
    }
}
