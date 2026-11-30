using System.Runtime.CompilerServices;

namespace WinKit.Core;

/// <summary>宿主按实例配置的系统写入安全门。即时绑定及异步预检后必须在真正写入前复查。</summary>
public static class MutationGuard
{
    private sealed class Policy
    {
        public Func<bool> CanWrite { get; set; } = static () => true;
    }

    private static readonly ConditionalWeakTable<object, Policy> Policies = new();

    public static void Attach(object owner, Func<bool> canWrite)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(canWrite);
        Policies.GetOrCreateValue(owner).CanWrite = canWrite;
    }

    // 未挂到主窗口的独立 VM 保留原有行为；生产 VM 由 MainViewModel 在向视图发布前配置。
    public static bool CanWrite(object owner)
        => !Policies.TryGetValue(owner, out var policy) || policy.CanWrite();
}
