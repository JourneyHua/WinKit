using System.IO;
using WinKit.Core;
using WinKit.Services;

static partial class Program
{
    private static void UninstallRegistryFixtures()
    {
        var audit = new RegistryAuditService(new ChangeJournal());
        const string run = @"Software\Microsoft\Windows\CurrentVersion\Run";
        Reg.Reset();
        Reg.Seed(Cu, run, "binary", new byte[] { 1, 2 });
        Reg.Seed(Cu, run, "dword", 1);
        var startup = audit.Load(RegistryCategory.Startup).Items;
        Check("P1-61 binary startup value has type", startup.Single(i => i.Name == "binary").Detail.Contains("二进制数据"));
        Check("P1-61 numeric startup value has type", startup.Single(i => i.Name == "dword").Detail.Contains("32 位数值"));
        Check("P1-61 nontext startup values stay unconfirmed", startup.All(i => i.IsUncertain && !i.CanRemove));

        Reg.Reset();
        Reg.Seed(Cu, Classes + @"\.fixture", "", "Fixture.Bad");
        Reg.Seed(Cu, Classes + @"\Fixture.Bad\shell\open\command", "", "\"unterminated");
        var assoc = audit.Load(RegistryCategory.FileAssoc).Items.Single();
        Check("P1-13 unresolved association keeps raw command", assoc.Detail.Contains("\"unterminated") && assoc.IsUncertain);

        var path = new RegistryItem { EntryText = @"C:\fixture", RemovalSource = @" C:\fixture ;C:\FIXTURE;C:\other" };
        Check("P1-12 PATH preview counts case-insensitive duplicates", RegistryAuditService.CountPathSegments(path) == 2);
        Check("P1-12 PATH preview keeps other segments", !RegistryAuditService.RemovesWholePathValue(path));
        Check("P1-12 PATH preview detects whole-value removal", RegistryAuditService.RemovesWholePathValue(new() { EntryText = @"C:\fixture", RemovalSource = @"C:\fixture; C:\FIXTURE " }));
        Check("P1-12 PATH empty separators match actual rewrite", !RegistryAuditService.RemovesWholePathValue(new() { EntryText = @"C:\fixture", RemovalSource = @"C:\fixture;;" }));
        Check("P1-12 PATH whitespace is retained by rewrite", !RegistryAuditService.RemovesWholePathValue(new() { EntryText = @"C:\fixture", RemovalSource = @"C:\fixture; " }));
        Check("P1-56 summary row has no registry path", new RegistryItem { KeyPath = "summary only" } is { HasRegistryPath: false, CopyablePath.Length: 0 });
        var statuses = new[] { new RegistryItem(), new RegistryItem { IsUncertain = true }, new RegistryItem { IsInvalid = true } };
        Check("P1-56 distinct status ordering", statuses.OrderBy(i => i.StatusOrder).Select(i => i.StatusText).SequenceEqual(new[] { "可疑", "未确认", "正常" }));

        Reg.Reset();
        var missing = Path.Combine(Path.GetTempPath(), "WinKit-uninstall-missing-" + Guid.NewGuid().ToString("N") + ".dll");
        Reg.Seed(Lm, Classes + @"\WOW6432Node\CLSID\{fixture32}\InprocServer32", "", missing);
        var wow = audit.Load(RegistryCategory.InvalidClsid).Items.Single();
        Check("P1-61 32-bit CLSID scanned and labelled", wow.SubKey.Contains("WOW6432Node") && wow.Detail.Contains("32 位"));
        Check("P1-61 missing 32-bit fixture outside Windows removable", wow.CanRemove && wow.RemovalFingerprint is not null);
        var systemMissing = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "WinKit-fixture-missing.dll");
        Reg.Reset();
        Reg.Seed(Lm, Classes + @"\WOW6432Node\CLSID\{system32}\InprocServer32", "", systemMissing);
        Check("P1-61 32-bit system redirection stays conservative", audit.Load(RegistryCategory.InvalidClsid).Items.Single() is { IsUncertain: true, CanRemove: false });

        ResidualRegistryFixtures();
    }

    private static ResidualScanRequest RegistryRequest(bool services = false, bool startup = false, bool associations = false) => new()
    {
        PathFragments = [@"C:\Fixture\App"], IncludeDirectories = false, IncludeShortcuts = false,
        IncludeTasks = false, IncludeServices = services, IncludeStartup = startup, IncludeAssociations = associations
    };

    private static void ResidualRegistryFixtures()
    {
        Reg.Reset();
        var keys = new[]
        {
            (Cu, @"Software\Microsoft\Windows\CurrentVersion\Run"),
            (Cu, @"Software\Microsoft\Windows\CurrentVersion\RunOnce"),
            (Lm, @"Software\Microsoft\Windows\CurrentVersion\Run"),
            (Lm, @"Software\Microsoft\Windows\CurrentVersion\RunOnce"),
            (Lm, @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run"),
            (Lm, @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\RunOnce")
        };
        foreach (var (hive, subKey) in keys) Reg.Seed(hive, subKey, "Fixture", @"C:\Fixture\App\start.exe");
        Reg.Seed(Lm, @"SYSTEM\CurrentControlSet\Services\Fixture", "ImagePath", @"\??\C:\Fixture\App\driver.sys");
        var scanner = new ResidualScanService();
        var result = scanner.Scan(RegistryRequest(services: true, startup: true));
        Check("P1-53 residual scan includes six Run/RunOnce keys", result.Items.Count(i => i.Kind == ResidualKind.Startup) == 6);
        Check("P1-61 NT device prefix retains service path match", result.Items.Count(i => i.Kind == ResidualKind.Service) == 1);
        Check("P1-58 registry residual view tooltip", result.Items.All(i => i.OpenToolTip.Contains("注册表编辑器")));
        Check("P1-58 file residual view tooltip", new ResidualItem { Kind = ResidualKind.Shortcut }.OpenToolTip.Contains("资源管理器"));
        Check("P1-58 scheduled task view tooltip", new ResidualItem { Kind = ResidualKind.ScheduledTask }.OpenToolTip.Contains("任务计划程序"));
        Check("P1-61 target path prefix still enforces boundaries", !ResidualScanService.ReferencesTargetPath(@"\??\C:\Fixture\Application\app.exe", [@"C:\Fixture\App"]));

        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel(); Reg.Reset();
            var stopped = false;
            try { scanner.Scan(RegistryRequest(), token: cancelled.Token); } catch (OperationCanceledException) { stopped = true; }
            Check("P1-54 pre-cancelled scan performs no registry reads", stopped && Reg.Opens.Count == 0);
        }
        foreach (var stage in new[] { "services", "startup", "associations" })
        {
            Reg.Reset();
            Reg.Seed(Lm, @"SYSTEM\CurrentControlSet\Services\Fixture", "ImagePath", @"C:\Fixture\App\service.exe");
            Reg.Seed(Cu, keys[0].Item2, "Fixture", @"C:\Fixture\App\start.exe");
            Reg.Seed(Cu, @"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\.fixture\UserChoice", "ProgId", "Fixture");
            using var cancel = new CancellationTokenSource();
            Reg.ReadHook = _ => cancel.Cancel();
            var stopped = false;
            try { scanner.Scan(RegistryRequest(stage == "services", stage == "startup", stage == "associations"), token: cancel.Token); }
            catch (OperationCanceledException) { stopped = true; }
            Check("P1-54 cancellation interrupts " + stage + " enumeration", stopped && Reg.Opens.Count == 1);
        }
        Reg.Reset();
    }
}
