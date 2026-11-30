using System.IO;
using System.Reflection;
using System.Text.Json;
using WinKit.Core;
using WinKit.ViewModels;

namespace IntegrationProbe;

internal static class BackupReadFixture
{
    public static void Verify(Action<bool, string> check, Action<Task> wait, string fixtureRoot)
    {
        var storage = Path.Combine(fixtureRoot, "backup-listing");
        File.WriteAllText(storage, "directory I/O failure fixture");
        var vm = new BackupViewModel(new ChangeJournal(storage), _ => { });
        void Refresh() => wait((Task)typeof(BackupViewModel).GetMethod("RefreshAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(vm, null)!);
        Refresh();
        check(vm.Backups.Count == 0 && vm.HasError && vm.ErrorText.Contains("读取不完整"), "backup UI distinguishes unreadable storage from an empty directory");
        File.Delete(storage); Directory.CreateDirectory(storage);
        File.WriteAllText(Path.Combine(storage, "valid.json"), JsonSerializer.Serialize(new OperationSnapshot { Title = "valid recovery fixture" }));
        File.WriteAllText(Path.Combine(storage, "damaged.json"), "{");
        Refresh();
        check(vm.Backups.Count == 2 && vm.Backups.Any(b => b.Title == "valid recovery fixture"), "one damaged backup leaves the valid recovery entry visible");
        check(vm.HasError && vm.ErrorText.Contains("damaged.json") && vm.ErrorText.Contains("保留 2"), "backup UI names the damaged file and retained row count");
        File.Delete(Path.Combine(storage, "damaged.json"));
        Refresh();
        check(vm.Backups.Count == 1 && !vm.HasError, "successful backup refresh clears the stale read error");
    }
}
