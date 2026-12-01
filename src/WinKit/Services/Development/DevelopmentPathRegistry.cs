using System.IO;
using System.Text.Json;

namespace WinKit.Services.Development;

public sealed record RegisteredToolPath(string TargetId, string ToolId, string Path);
/// <summary>User-selected finite paths only, never a recursive disk scan.</summary>
public sealed class DevelopmentPathRegistry
{
    private readonly string _path;
    private static readonly JsonSerializerOptions IndentedJsonOptions = new() { WriteIndented = true };
    public DevelopmentPathRegistry(string? path = null) => _path = path ?? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinKit", "environment-paths.json");
    public IReadOnlyList<RegisteredToolPath> Load()
    {
        List<RegisteredToolPath> items;
        try
        {
            using var file = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length > 256 * 1024) throw new InvalidDataException("路径登记文件过大。");
            items = JsonSerializer.Deserialize<List<RegisteredToolPath>>(file) ?? throw new InvalidDataException("路径登记文件必须是列表，不能为 null；未覆盖原文件。");
        }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
        if (items.Count > 128) throw new InvalidDataException("最多登记 128 个路径。");
        foreach (var item in items) Validate(item);
        ValidateUnique(items);
        return items;
    }
    public void Save(IEnumerable<RegisteredToolPath> paths)
    {
        var items = paths.ToArray();
        if (items.Length > 128) throw new ArgumentException("最多登记 128 个路径。");
        foreach (var item in items) Validate(item);
        ValidateUnique(items);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(_path))!);
        var temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(items, IndentedJsonOptions));
        File.Move(temp, _path, true);
    }
    private static void ValidateUnique(IEnumerable<RegisteredToolPath> items)
    {
        if (items.GroupBy(p => (p.TargetId, Tool: p.ToolId.ToUpperInvariant())).Any(g => g.Count() > 1))
            throw new InvalidDataException("同一目标与工具的路径登记重复；未覆盖原文件。");
    }
    public static void Validate(RegisteredToolPath item)
    {
        if (item is null) throw new InvalidDataException("路径登记包含 null 项；未覆盖原文件。");
        if (string.IsNullOrWhiteSpace(item.TargetId) || item.TargetId.Length > 256 || item.TargetId.Any(char.IsControl) || string.IsNullOrWhiteSpace(item.ToolId) || item.ToolId.Length > 80 || item.ToolId.Any(char.IsControl) || string.IsNullOrWhiteSpace(item.Path) || item.Path.Length > 2048 || item.Path.Any(char.IsControl))
            throw new ArgumentException("登记需要目标、目录中的工具 ID 和绝对路径；venv 填项目根目录。");
        if (item.Path.StartsWith("//", StringComparison.Ordinal) || !(item.Path.StartsWith('/') || item.Path.Length > 2 && char.IsLetter(item.Path[0]) && item.Path[1] == ':' && (item.Path[2] == '\\' || item.Path[2] == '/')))
            throw new ArgumentException("请填写目标系统的绝对本地路径；不接受 UNC 网络路径或相对路径。");
    }
}