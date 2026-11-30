namespace WinKit.Services.Development;

/// <summary>Explicit product catalog; an entry does not imply an install/uninstall API exists.</summary>
public static class DevelopmentCatalog
{
    private static ManagedToolDefinition T(string id, string name, ManagedToolKind kind, string[] commands, string url,
        string winget = "", string[]? args = null, string notes = "", string[]? known = null)
        => new(id, name, kind, "开发语言与工具链", commands, args ?? ["--version"], url, winget, Notes: notes, KnownPaths: known);
    public static IReadOnlyList<ManagedToolDefinition> GetAll() => Array.AsReadOnly(new[]
    {
        T("python", "Python / CPython", ManagedToolKind.Runtime, ["python3", "python"], "https://www.python.org/downloads/", "Python.Python.3.13", notes: "只检测所见解释器，不代表所有并存版本；Windows Store 别名不算安装。", known: [@"%LOCALAPPDATA%\Programs\Python\Python313\python.exe", @"%LOCALAPPDATA%\Programs\Python\Python312\python.exe"]),
        T("uv", "uv", ManagedToolKind.PackageManager, ["uv"], "https://docs.astral.sh/uv/", "astral-sh.uv", known: [@"%USERPROFILE%\.local\bin\uv.exe", @"%USERPROFILE%\.cargo\bin\uv.exe"]),
        T("conda", "Conda", ManagedToolKind.PackageManager, ["conda"], "https://docs.conda.io/", known: [@"%USERPROFILE%\miniconda3\Scripts\conda.exe", @"%USERPROFILE%\anaconda3\Scripts\conda.exe"]),
        T("mamba", "Mamba / Micromamba", ManagedToolKind.PackageManager, ["micromamba", "mamba"], "https://mamba.readthedocs.io/"),
        T("pyenv", "pyenv / pyenv-win", ManagedToolKind.PackageManager, ["pyenv"], "https://github.com/pyenv-win/pyenv-win"),
        T("pip", "pip", ManagedToolKind.PackageManager, ["pip3", "pip"], "https://pip.pypa.io/", notes: "与解释器绑定；不通过全局 pip 覆盖系统 Python。"),
        T("pipx", "pipx", ManagedToolKind.PackageManager, ["pipx"], "https://pipx.pypa.io/"),
        T("node", "Node.js", ManagedToolKind.Runtime, ["node"], "https://nodejs.org/", "OpenJS.NodeJS.LTS", known: [@"%ProgramFiles%/nodejs/node.exe"]),
        T("npm", "npm", ManagedToolKind.PackageManager, ["npm"], "https://docs.npmjs.com/"),
        T("pnpm", "pnpm", ManagedToolKind.PackageManager, ["pnpm"], "https://pnpm.io/", "pnpm.pnpm"),
        T("yarn", "Yarn", ManagedToolKind.PackageManager, ["yarn"], "https://yarnpkg.com/", notes: "项目 Corepack 版本与全局 Yarn 分开。"),
        T("fnm", "fnm", ManagedToolKind.PackageManager, ["fnm"], "https://github.com/Schniz/fnm", "Schniz.fnm"),
        T("nvm", "nvm", ManagedToolKind.PackageManager, ["nvm"], "https://github.com/coreybutler/nvm-windows", "CoreyButler.NVMforWindows"),
        T("volta", "Volta", ManagedToolKind.PackageManager, ["volta"], "https://volta.sh/", "Volta.Volta"),
        T("bun", "Bun", ManagedToolKind.Runtime, ["bun"], "https://bun.sh/", "Oven-sh.Bun", known: [@"%USERPROFILE%\.bun\bin\bun.exe"]),
        T("deno", "Deno", ManagedToolKind.Runtime, ["deno"], "https://deno.com/", "DenoLand.Deno", known: [@"%USERPROFILE%\.deno\bin\deno.exe"]),
        T("java", "Java runtime", ManagedToolKind.Runtime, ["java"], "https://adoptium.net/", args: ["-version"]),
        T("jdk", "Java JDK (javac)", ManagedToolKind.Sdk, ["javac"], "https://adoptium.net/", "EclipseAdoptium.Temurin.21.JDK", ["-version"], known: [@"%JAVA_HOME%\bin\javac.exe"]),
        T("maven", "Apache Maven", ManagedToolKind.Toolchain, ["mvn"], "https://maven.apache.org/", "Apache.Maven", ["-version"]),
        T("gradle", "Gradle", ManagedToolKind.Toolchain, ["gradle"], "https://gradle.org/", "Gradle.Gradle"),
        T("dotnet", ".NET SDK", ManagedToolKind.Sdk, ["dotnet"], "https://dotnet.microsoft.com/download", "Microsoft.DotNet.SDK.10", ["--list-sdks"], known: [@"%ProgramFiles%\dotnet\dotnet.exe"]),
        T("dotnet-runtime", ".NET runtimes", ManagedToolKind.Runtime, ["dotnet"], "https://dotnet.microsoft.com/download", args: ["--list-runtimes"]),
        T("go", "Go", ManagedToolKind.Sdk, ["go"], "https://go.dev/dl/", "GoLang.Go", ["version"], known: [@"%ProgramFiles%\Go\bin\go.exe"]),
        T("rust", "Rust compiler", ManagedToolKind.Toolchain, ["rustc"], "https://www.rust-lang.org/tools/install", known: [@"%USERPROFILE%\.cargo\bin\rustc.exe"]),
        T("cargo", "Cargo", ManagedToolKind.PackageManager, ["cargo"], "https://doc.rust-lang.org/cargo/", known: [@"%USERPROFILE%\.cargo\bin\cargo.exe"]),
        T("rustup", "rustup", ManagedToolKind.PackageManager, ["rustup"], "https://rust-lang.github.io/rustup/", "Rustlang.Rustup", known: [@"%USERPROFILE%\.cargo\bin\rustup.exe"]),
        T("msvc", "MSVC C/C++", ManagedToolKind.Toolchain, ["cl"], "https://visualstudio.microsoft.com/visual-cpp-build-tools/", args: [], notes: "仅开发者命令环境可见；卸载组件必须交由 Visual Studio Installer。"),
        T("clang", "LLVM / Clang", ManagedToolKind.Toolchain, ["clang"], "https://llvm.org/", "LLVM.LLVM"),
        T("gcc", "GCC / MinGW", ManagedToolKind.Toolchain, ["gcc"], "https://gcc.gnu.org/"),
        T("cmake", "CMake", ManagedToolKind.Toolchain, ["cmake"], "https://cmake.org/", "Kitware.CMake"),
        T("ninja", "Ninja", ManagedToolKind.Toolchain, ["ninja"], "https://ninja-build.org/", "Ninja-build.Ninja"),
        T("vcpkg", "vcpkg", ManagedToolKind.PackageManager, ["vcpkg"], "https://vcpkg.io/", args: ["version"]),
        T("conan", "Conan", ManagedToolKind.PackageManager, ["conan"], "https://conan.io/"),
        T("php", "PHP", ManagedToolKind.Runtime, ["php"], "https://www.php.net/", "PHP.PHP.8.4"),
        T("composer", "Composer", ManagedToolKind.PackageManager, ["composer"], "https://getcomposer.org/", "Composer.Composer"),
        T("ruby", "Ruby", ManagedToolKind.Runtime, ["ruby"], "https://www.ruby-lang.org/"),
        T("gem", "RubyGems", ManagedToolKind.PackageManager, ["gem"], "https://rubygems.org/"),
        T("r", "R", ManagedToolKind.Runtime, ["R", "Rscript"], "https://www.r-project.org/", "RProject.R"),
        T("julia", "Julia", ManagedToolKind.Runtime, ["julia"], "https://julialang.org/", "Julialang.Julia"),
        T("juliaup", "juliaup", ManagedToolKind.PackageManager, ["juliaup"], "https://github.com/JuliaLang/juliaup", "JuliaLang.Juliaup"),
        T("dart", "Dart", ManagedToolKind.Sdk, ["dart"], "https://dart.dev/", "Google.DartSDK"),
        T("flutter", "Flutter", ManagedToolKind.Sdk, ["flutter"], "https://flutter.dev/", notes: "初次版本命令可能初始化缓存；本模块仅发现路径，不运行 flutter --version。"),
        T("lua", "Lua", ManagedToolKind.Runtime, ["lua", "lua54", "lua5.4"], "https://www.lua.org/", args: ["-v"]),
        T("luarocks", "LuaRocks", ManagedToolKind.PackageManager, ["luarocks"], "https://luarocks.org/"),
        T("perl", "Perl", ManagedToolKind.Runtime, ["perl"], "https://www.perl.org/", "StrawberryPerl.StrawberryPerl", ["-v"]),
        T("zig", "Zig", ManagedToolKind.Toolchain, ["zig"], "https://ziglang.org/", "zig.zig", ["version"]),
        T("git", "Git", ManagedToolKind.Toolchain, ["git"], "https://git-scm.com/", "Git.Git"),
        T("winget", "WinGet", ManagedToolKind.PackageManager, ["winget"], "https://learn.microsoft.com/windows/package-manager/winget/"),
        T("scoop", "Scoop", ManagedToolKind.PackageManager, ["scoop"], "https://scoop.sh/"),
        T("choco", "Chocolatey", ManagedToolKind.PackageManager, ["choco"], "https://chocolatey.org/"),
        T("code", "Visual Studio Code CLI", ManagedToolKind.Cli, ["code"], "https://code.visualstudio.com/", "Microsoft.VisualStudioCode"),
        T("venv", "Python venv / 项目虚拟环境", ManagedToolKind.VirtualEnvironment, [], "https://docs.python.org/3/library/venv.html", notes: "只在用户明确指定的项目目录检测 pyvenv.cfg；不递归全盘扫描或全局卸载。")
    });
}

public static class AgentCatalog
{
    private static ManagedToolDefinition A(string id, string name, string[] commands, string url, string npm = "", string winget = "", string uv = "", ManagedToolKind kind = ManagedToolKind.Cli, string extension = "", string notes = "", string[]? legacy = null)
        => new(id, name, kind, "AI Agent", commands, ["--version"], url, winget, npm, uv, extension, notes, LegacyNpmPackages: legacy);
    public static IReadOnlyList<ManagedToolDefinition> GetAll() => Array.AsReadOnly(new[]
    {
        A("claude", "Claude Code", ["claude"], "https://code.claude.com/docs/en/setup", "@anthropic-ai/claude-code", notes: "区分原生安装与 npm 安装；不自动删除 ~/.claude。"),
        A("codex", "OpenAI Codex CLI", ["codex"], "https://github.com/openai/codex", "@openai/codex"),
        A("gemini", "Gemini CLI", ["gemini"], "https://github.com/google-gemini/gemini-cli", "@google/gemini-cli"),
        A("opencode", "OpenCode", ["opencode"], "https://opencode.ai/docs/", "@opencode/cli", notes: "官方当前包为 @opencode/cli；旧 opencode-ai 只识别，不静默迁移；官方不支持本机 Windows 包管理。", legacy: ["opencode-ai"]),
        A("qwen", "Qwen Code", ["qwen"], "https://github.com/QwenLM/qwen-code", "@qwen-code/qwen-code"),
        A("aider", "Aider", ["aider"], "https://aider.chat/docs/install.html", uv: "aider-chat"),
        A("goose", "Goose", ["goose"], "https://block.github.io/goose/"),
        A("amp", "Amp", ["amp"], "https://ampcode.com/news/npm-package-changes", "@ampcode/cli", notes: "旧 @sourcegraph/amp 只识别；新安装使用官方当前包；当前 CLI 平台文档明确 Windows through WSL，本机 Windows 仅检测。", legacy: ["@sourcegraph/amp"]),
        A("copilot-cli", "GitHub Copilot CLI", ["copilot"], "https://docs.github.com/copilot/how-tos/use-copilot-agents/use-copilot-cli", "@github/copilot"),
        A("cursor", "Cursor", ["cursor"], "https://cursor.com/", winget: "Anysphere.Cursor", kind: ManagedToolKind.Desktop),
        A("cursor-agent", "Cursor Agent CLI", ["cursor-agent"], "https://cursor.com/docs/cli/overview", notes: "agent 通用名称只代表路径证据，来源仍需确认。"),
        A("windsurf", "Windsurf", ["windsurf"], "https://windsurf.com/", winget: "Codeium.Windsurf", kind: ManagedToolKind.Desktop),
        A("claude-desktop", "Claude Desktop", [], "https://claude.ai/download", winget: "Anthropic.Claude", kind: ManagedToolKind.Desktop),
        A("cline", "Cline (VS Code 扩展)", [], "https://github.com/cline/cline", kind: ManagedToolKind.Extension, extension: "saoudrizwan.claude-dev"),
        A("roo", "Roo Code (VS Code 扩展)", [], "https://github.com/RooCodeInc/Roo-Code", kind: ManagedToolKind.Extension, extension: "RooVeterinaryInc.roo-cline"),
        A("continue", "Continue (VS Code 扩展)", [], "https://docs.continue.dev/", kind: ManagedToolKind.Extension, extension: "Continue.continue"),
        A("copilot-extension", "GitHub Copilot (VS Code 扩展)", [], "https://docs.github.com/copilot", kind: ManagedToolKind.Extension, extension: "GitHub.copilot"),
        A("gemini-extension", "Gemini Code Assist (VS Code 扩展)", [], "https://developers.google.com/gemini-code-assist", kind: ManagedToolKind.Extension, extension: "Google.geminicodeassist")
    });
}
