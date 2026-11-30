namespace WinKit.Services.Development;

/// <summary>Only identities with retained upstream evidence enable changes. Other catalog entries remain detection-only.</summary>
public static class DevelopmentPackageEvidence
{
    public sealed record Evidence(string Manager, string Package, string Url, string Note);
    public static IReadOnlyList<Evidence> Sources { get; } = Array.AsReadOnly(new[]
    {
        new Evidence("npm", "@anthropic-ai/claude-code", "https://code.claude.com/docs/en/setup", "厂商安装文档；原生安装不可由 npm 卸载"),
        new Evidence("npm", "@openai/codex", "https://github.com/openai/codex", "官方仓库安装说明"),
        new Evidence("npm", "@google/gemini-cli", "https://github.com/google-gemini/gemini-cli", "官方仓库安装说明"),
        new Evidence("npm", "@opencode/cli", "https://opencode.ai/docs/", "官方明确 Windows package managers are not supported；仅 POSIX/WSL"),
        new Evidence("npm", "@qwen-code/qwen-code", "https://github.com/QwenLM/qwen-code", "官方仓库安装说明"),
        new Evidence("npm", "@ampcode/cli", "https://ampcode.com/news/npm-package-changes", "官方包名变更；旧 @sourcegraph/amp 只识别"),
        new Evidence("npm", "@ampcode/cli", "https://ampcode.com/docs/markdown/cli", "当前 CLI 文档支持 macOS/Linux/Windows through WSL；本机 Windows 包管理禁用"),
        new Evidence("npm", "@github/copilot", "https://github.com/github/copilot-cli", "官方仓库安装说明"),
        new Evidence("uv", "aider-chat", "https://aider.chat/docs/install.html", "官方 uv 独立工具环境；Python 3.12 + pip"),
        new Evidence("code", "RooVeterinaryInc.roo-cline", "https://github.com/RooCodeInc/Roo-Code/blob/main/src/package.json", "官方仓库 publisher + name；默认 VS Code profile"),
        new Evidence("code", "Continue.continue", "https://github.com/continuedev/continue/blob/main/extensions/vscode/package.json", "官方仓库 publisher + name；默认 VS Code profile"),
        Winget("Python.Python.3.13", "p/Python/Python/3/13/3.13.9"),
        Winget("OpenJS.NodeJS.LTS", "o/OpenJS/NodeJS/LTS/26.13.1"),
        Winget("Microsoft.DotNet.SDK.10", "m/Microsoft/DotNet/SDK/10/10.0.404"),
        Winget("Git.Git", "g/Git/Git/2.56.1"),
        Winget("GoLang.Go", "g/GoLang/Go/1.27.4"),
        Winget("Rustlang.Rustup", "r/Rustlang/Rustup/1.29.3"),
        Winget("Kitware.CMake", "k/Kitware/CMake/4.4.4"),
        Winget("LLVM.LLVM", "l/LLVM/LLVM/23.1.6"),
        Winget("astral-sh.uv", "a/astral-sh/uv/0.10.0"),
        Winget("Anysphere.Cursor", "a/Anysphere/Cursor/0.36.2"),
        Winget("Codeium.Windsurf", "c/Codeium/Windsurf/2.3.9"),
        Winget("Anthropic.Claude", "a/Anthropic/Claude/0.14.10")
    });
    private static Evidence Winget(string id, string path) => new("winget", id,
        "https://github.com/microsoft/winget-pkgs/blob/master/manifests/" + path + "/" + id + ".yaml",
        "Microsoft 社区清单包 ID 已核验；不等于厂商支持或版本推荐，安装前由 WinGet 再查询");
    public static bool Supports(ManagedToolDefinition d, string manager, EnvironmentPlatform platform) =>
        !(d.Id is "opencode" or "amp" && platform == EnvironmentPlatform.Windows) &&
        Sources.Any(e => e.Manager == manager && e.Package.Equals(Package(d, manager), StringComparison.OrdinalIgnoreCase)) &&
        (manager != "winget" || platform == EnvironmentPlatform.Windows);
    public static string Package(ManagedToolDefinition d, string manager) => manager switch
    { "npm" => d.NpmPackage, "uv" => d.UvPackage, "winget" => d.WingetId, "code" => d.ExtensionId, _ => "" };
    public static string Describe(ManagedToolDefinition d)
    {
        var evidence = Sources.Where(e => e.Package.Length > 0 && e.Package.Equals(Package(d, e.Manager), StringComparison.OrdinalIgnoreCase)).ToArray();
        return evidence.Length == 0 ? "仅检测：管理包标识/平台支持未核验，禁用变更；请查官网" :
            string.Join("\n", evidence.Select(e => e.Manager + " · " + e.Package + " · " + e.Note + "\n" + e.Url));
    }
}
