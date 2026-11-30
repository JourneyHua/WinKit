using System.IO;
using System.Text.Json;

namespace WinKit.Services.Development;

public sealed record RegisteredToolPath(string TargetId, string ToolId, string Path);
/// <summary>User-selected finite paths only, never a recursive disk scan.</summary>
public sealed class DevelopmentPathRegistry
{
    private readonly string _path;
    public DevelopmentPathRegistry(string? path = null) => _path = path ?? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinKit", "environment-paths.json");
    public IReadOnlyList<RegisteredToolPath> Load()
    {
        if (!File.Exists(_path)) return [];
        if (new FileInfo(_path).Length > 256 * 1024) throw new InvalidDataException("路径登记文件过大。");
        var items = JsonSerializer.Deserialize<List<RegisteredToolPath>>(File.ReadAllText(_path)) ?? [];
        foreach (var item in items) Validate(item);
        if (items.Count > 128) throw new InvalidDataException("最多登记 128 个路径。");
        return items;
    }
    public void Save(IEnumerable<RegisteredToolPath> paths)
    {
        var items = paths.ToArray();
        if (items.Length > 128) throw new ArgumentException("最多登记 128 个路径。");
        foreach (var item in items) Validate(item);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(_path))!);
        var temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(items, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, _path, true);
    }
    public static void Validate(RegisteredToolPath item)
    {
        if (string.IsNullOrWhiteSpace(item.TargetId) || item.TargetId.Length > 256 || string.IsNullOrWhiteSpace(item.ToolId) || item.ToolId.Length > 80 || string.IsNullOrWhiteSpace(item.Path) || item.Path.Length > 2048 || item.Path.Any(char.IsControl))
            throw new ArgumentException("登记需要目标、目录中的工具 ID 和绝对路径；venv 填项目根目录。");
        if (item.Path.StartsWith("//", StringComparison.Ordinal) || !(item.Path.StartsWith('/') || item.Path.Length > 2 && char.IsLetter(item.Path[0]) && item.Path[1] == ':' && (item.Path[2] == '\\' || item.Path[2] == '/')))
            throw new ArgumentException("请填写目标系统的绝对本地路径；不接受 UNC 网络路径或相对路径。");
    }
}
