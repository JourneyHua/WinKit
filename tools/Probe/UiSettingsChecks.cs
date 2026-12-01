using System.IO;
using WinKit.Services;

namespace WinKitProbe;

internal static class UiSettingsChecks
{
    internal static int Run()
    {
        var root = Path.Combine(Path.GetTempPath(), "WinKit-UiSettings-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(root, "ui.json");
        var failures = 0;
        void Check(string name, bool passed)
        {
            Console.WriteLine($"{(passed ? "PASS" : "FAIL")} {name}");
            if (!passed) failures++;
        }
        try
        {
            Directory.CreateDirectory(root);
            var defaults = new UiSettings();
            Check("missing configuration uses defaults", UiSettingsService.Load(path).WindowWidth == defaults.WindowWidth);
            File.WriteAllText(path, "{broken");
            Check("malformed configuration uses defaults", UiSettingsService.Load(path).WindowHeight == defaults.WindowHeight);
            const string damaged = """
                {"Theme":999,"Density":-1,"WindowWidth":"Infinity","WindowHeight":-8,
                 "WindowLeft":"-Infinity","WindowTop":"NaN","LastModuleKey":null,
                 "CollapsedGroups":null,"ExpandedGroups":null,"KeepInTrayOnClose":true}
                """;
            File.WriteAllText(path, damaged);
            var loaded = UiSettingsService.Load(path);
            Check("invalid enum values fall back", loaded.Theme == defaults.Theme && loaded.Density == defaults.Density);
            Check("invalid dimensions cannot reach WPF", loaded.WindowWidth == defaults.WindowWidth && loaded.WindowHeight == defaults.WindowHeight);
            Check("invalid coordinates use automatic placement", double.IsNaN(loaded.WindowLeft) && double.IsNaN(loaded.WindowTop));
            Check("null navigation settings are usable", loaded.LastModuleKey == "overview" && loaded.CollapsedGroups.Count == 0 && loaded.ExpandedGroups.Count == 0);
            Check("valid fields survive correction of damaged preferences", loaded.KeepInTrayOnClose);
            Check("loading does not overwrite configuration", File.ReadAllText(path) == damaged);
            File.WriteAllText(path, """
                {"Theme":2,"Density":1,"WindowWidth":1440,"WindowHeight":900,
                 "WindowLeft":-1200,"WindowTop":25,"LastModuleKey":"env",
                 "KeepInTrayOnClose":true,"StartInTrayOnWindowsStartup":true,
                 "CollapsedGroups":["系统设置"],"ExpandedGroups":["文件与磁盘"]}
                """);
            loaded = UiSettingsService.Load(path);
            Check("valid preferences are preserved", loaded.Theme == AppTheme.Dark && loaded.Density == TableDensity.Comfortable
                && loaded.WindowWidth == 1440 && loaded.WindowHeight == 900 && loaded.WindowLeft == -1200 && loaded.WindowTop == 25
                && loaded.LastModuleKey == "env" && loaded.KeepInTrayOnClose && loaded.StartInTrayOnWindowsStartup
                && loaded.CollapsedGroups.SequenceEqual(["系统设置"]) && loaded.ExpandedGroups.SequenceEqual(["文件与磁盘"]));
            Check("valid preferences round trip", UiSettingsService.TrySave(loaded, out _, path)
                && UiSettingsService.Load(path).CollapsedGroups.SequenceEqual(loaded.CollapsedGroups));
        }
        catch (Exception ex)
        {
            Console.WriteLine(ex);
            failures++;
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
            catch (Exception ex) { Console.WriteLine("Fixture cleanup failed: " + ex.Message); failures++; }
        }
        Console.WriteLine($"UI settings regression: failures={failures}");
        return failures == 0 ? 0 : 1;
    }
}
