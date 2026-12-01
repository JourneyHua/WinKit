using System.IO;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
namespace WinKit.Core
{
    public enum HiveKind { CurrentUser, LocalMachine }
    public readonly record struct RegPath(HiveKind Hive, string SubKey)
    {
        public string FullPath => Hive + "\\" + SubKey;
        public static RegPath Hkcu(string s) => new(HiveKind.CurrentUser, s);
        public static RegPath Hklm(string s) => new(HiveKind.LocalMachine, s);
        public static RegPath Of(HiveKind h, string s) => new(h,s);
    }
    public sealed class FixtureKey : IDisposable
    {
        public Dictionary<string, object> Values = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, FixtureKey> Children = new(StringComparer.OrdinalIgnoreCase);
        public bool Denied;
        public object? GetValue(string n, object? fallback = null, RegistryValueOptions options = RegistryValueOptions.None) => Values.GetValueOrDefault(n, fallback!);
        public string[] GetValueNames() => Values.Keys.ToArray();
        public string[] GetSubKeyNames() => Children.Keys.ToArray();
        public RegistryValueKind GetValueKind(string n) => RegistryValueKind.String;
        public void SetValue(string n, object v, RegistryValueKind k) => throw new InvalidOperationException("Unexpected write");
        public void DeleteValue(string n, bool b = false) => throw new InvalidOperationException("Unexpected write");
        public void Dispose() { }
    }
    public static class Reg
    {
        public enum OpenStatus { Ok, NotFound, Denied }
        public static Dictionary<HiveKind, FixtureKey> Roots = new();
        public static List<string> Opens = new();
        public static Action<RegPath>? ReadHook;
        public static void Reset() { Roots.Clear(); Opens.Clear(); ReadHook = null; }
        public static FixtureKey Seed(HiveKind h, string path, string? name = null, object? value = null)
        {
            if(!Roots.TryGetValue(h,out var k)) Roots[h]=k=new();
            foreach(var p in path.Split('\\', StringSplitOptions.RemoveEmptyEntries))
            { if(!k.Children.TryGetValue(p,out var c)) k.Children[p]=c=new(); k=c; }
            if(value is not null) k.Values[name ?? ""]=value;
            return k;
        }
        public static (FixtureKey? Key, OpenStatus Status) TryOpen(RegPath p, bool writable)
        {
            if(writable) throw new InvalidOperationException("Unexpected write");
            Opens.Add(p.FullPath);
            ReadHook?.Invoke(p);
            if(!Roots.TryGetValue(p.Hive,out var k)) return (null,OpenStatus.NotFound);
            foreach(var s in p.SubKey.Split('\\', StringSplitOptions.RemoveEmptyEntries))
            { if(k.Denied) return (null,OpenStatus.Denied); if(!k.Children.TryGetValue(s,out k)) return (null,OpenStatus.NotFound); }
            return k.Denied ? (null,OpenStatus.Denied) : (k,OpenStatus.Ok);
        }
        public static FixtureKey? Open(RegPath p, bool w) => TryOpen(p,w).Key;
        public static string[] SubKeyNames(RegPath p) => Open(p,false)?.GetSubKeyNames() ?? [];
        public static string[] ValueNames(RegPath p) => Open(p,false)?.GetValueNames() ?? [];
        public static string? GetString(RegPath p, string n = "", bool expand = true) => Open(p,false)?.GetValue(n) as string;
        public static int? GetInt(RegPath p, string n) => Open(p,false)?.GetValue(n) as int?;
        public static bool Exists(RegPath p) => Open(p,false) is not null;
        public static bool HasValue(RegPath p,string n) => Open(p,false)?.Values.ContainsKey(n) == true;
        public static void SetDword(RegPath p,string n,int v) => throw new InvalidOperationException("Unexpected write");
        public static void SetInt(RegPath p,string n,int v) => throw new InvalidOperationException("Unexpected write");
        public static void SetString(RegPath p,string n,string v) => throw new InvalidOperationException("Unexpected write");
        public static void DeleteValue(RegPath p,string n) => throw new InvalidOperationException("Unexpected write");
        public static void DeleteTree(RegPath p) => throw new InvalidOperationException("Unexpected write");
        public static void DeleteTreeOrThrow(RegPath p) => throw new InvalidOperationException("Unexpected write");
    }
    public sealed class ChangeJournal
    {
        public int Writes;
        public void Record(string title, IEnumerable<(HiveKind,string)> keys, Action action, IEnumerable<string>? files=null, Action? validateBeforeWrite=null, IEnumerable<SystemSettingSnapshot>? systemSettings=null)
        { validateBeforeWrite?.Invoke(); Writes++; throw new InvalidOperationException("Mutation crossed fixture boundary"); }
        public Task RecordAsync(string t,IEnumerable<(HiveKind,string)> k,Func<Task> a,IEnumerable<string>? f=null, IEnumerable<SystemSettingSnapshot>? systemSettings=null) => throw new InvalidOperationException("Mutation crossed fixture boundary");
    }
    public sealed class SnapshotKey { public string Hive {get;set;} = "HKCU"; public string SubKey {get;set;} = ""; public bool Existed {get;set;} public string State {get;set;} = ""; }
    public static class SnapshotEngine
    {
        public static SnapshotKey Capture(HiveKind h,string p,int budget=256)
        { var k=Reg.Open(RegPath.Of(h,p),false); return new(){Hive=h == HiveKind.LocalMachine ? "HKLM" : "HKCU",SubKey=p,Existed=k is not null,State=k is null ? "" : JsonSerializer.Serialize(k, new JsonSerializerOptions{IncludeFields=true})}; }
        public static void Validate(SnapshotKey s) { }
        public static void Restore(SnapshotKey s) => throw new InvalidOperationException("Unexpected restore");
    }
    public static class Native
    {
        public static bool OpenResult;
        public static string? LastTarget;
        public static bool OpenPath(string? p,string? a=null,string? w=null) {LastTarget=p;return OpenResult;}
        public static bool OpenInRegedit(string? p) => throw new InvalidOperationException("Unexpected GUI");
        public static bool RevealInExplorer(string? p) => throw new InvalidOperationException("Unexpected GUI");
        public static string? RequireAdmin(string p) => "Fixture refuses elevation";
        public static string ResolveIndirectString(string? p) => p ?? "";
        public static void NotifyAssociationsChanged() => throw new InvalidOperationException("Unexpected shell notification");
    }
    public static class Shortcuts
    {
        public static void WithShell(Action<Func<string, string>> parseBatch) => throw new InvalidOperationException("Unexpected shortcut read");
        public static string ResolveLinkTarget(string p) => throw new InvalidOperationException("Unexpected shortcut read");
        public static bool? IsTargetMissing(string p) => throw new InvalidOperationException("Unexpected shortcut read");
        public static string? GetKnownFolderPath(Guid id) => throw new InvalidOperationException("Unexpected known-folder read");
    }
    public static class MutationGuard {public static bool CanWrite(object o)=>false;}
}
namespace WinKit.Services
{
    using WinKit.Core;
    public static class AppManagerService
    {
        public static Func<string,string,TimeSpan,Task<(int,string,string?)>> Runner = (_,_,_) => throw new InvalidOperationException("Unexpected process");
        public static Task<(int ExitCode,string StdOut,string? StdErr)> RunProcessAsync(string e,string a,TimeSpan t,Encoding? encoding=null)=>Runner(e,a,t);
        public static Encoding GetOemEncoding() => Encoding.UTF8;
    }
    public sealed class ContextMenuService
    {
        public ContextMenuService(ChangeJournal j) {}
        public List<MenuEntry> Load(int k)=>[];
        public static string ExtractExecutable(string c) {var s=c.Trim(); return s.StartsWith('"') ? s.Split('"')[1] : s.Split(' ')[0];}
        public static string CleanDisplayName(string c)=>c;
        public static string? ResolveClsidName(string c)=>"Same title";
        public static string? ResolveClsidModule(string c)=>null;
        public static (HiveKind,string) ParseHivePath(string s)=>(HiveKind.CurrentUser,s);
    }
    public sealed class MenuDomain {public static MenuDomain[] All=[];public int Kind;public string Title="";public string Description="";}
    public sealed class MenuEntry {public bool IsSystem;}
    public static class TaskbarService {public static string PinnedFolder => throw new InvalidOperationException("Unexpected pinned-folder read");}
    public sealed class EnvironmentService {public static void BroadcastChange() { }}
    public sealed class UninstallService {public List<UninstallEntry> LoadAll()=>[];}
    public sealed class UninstallEntry {public string RegistryPath="",DisplayText="",InstallLocation="",UninstallString="";}
}
namespace WinKit.ViewModels {public interface IModule {void Refresh();}}
namespace WinKit.Views {public static class ChoiceDialog {public static string? Pick(System.Windows.Window w,string t,string d,string[] o)=>null;}}
