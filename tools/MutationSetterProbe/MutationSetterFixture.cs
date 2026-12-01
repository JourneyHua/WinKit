using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using WinKit.Core;
using WinKit.Services;
using WinKit.ViewModels;

namespace IntegrationProbe;

// Uninitialized VMs deliberately have NO service instances: no constructors, registry, network,
// process launcher, or real repair can run. Only guarded entry points and supplied fake delegates run.
internal static class MutationSetterFixture
{
    private static Action<bool, string> _check = null!;
    private static readonly BindingFlags PrivateInstance = BindingFlags.NonPublic | BindingFlags.Instance;

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
        _check(true, description);
    }

    private static T Bare<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    private static void SetField(object owner, string field, object? value)
        => owner.GetType().GetField(field, PrivateInstance)!.SetValue(owner, value);
    private static object? Invoke(object owner, string method, params object[] args)
        => owner.GetType().GetMethod(method, PrivateInstance)!.Invoke(owner, args);
    private static void Pump() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);

    private static CheckBox Bind(object source, string property)
    {
        var control = new CheckBox();
        control.SetBinding(CheckBox.IsCheckedProperty, new Binding(property)
        {
            Source = source, Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
        });
        control.GetBindingExpression(CheckBox.IsCheckedProperty)!.UpdateTarget();
        return control;
    }

    private static void Attempt(CheckBox control, bool value)
    {
        control.SetCurrentValue(CheckBox.IsCheckedProperty, (bool?)value);
        Pump();
    }

    public static void Verify(Action<bool, string> check)
    {
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
            throw new InvalidOperationException("The real WPF binding fixture requires an STA thread.");
        _check = check;
        try
        {
            VerifyContextBindings();
            VerifyThisPcBindings();
            // Host integration can already have a DispatcherSynchronizationContext. The driver
            // tests only use supplied delegates and must never await that blocked UI context.
            Task.Run(VerifyDriverGate).GetAwaiter().GetResult();
        }
        finally { _check = null!; }
    }

    private static void VerifyContextBindings()
    {
        var vm = Bare<ContextMenuViewModel>();
        MutationGuard.Attach(vm, () => false);
        foreach (var oldValue in new[] { false, true })
        {
            SetField(vm, "_useClassicMenuByDefault", oldValue);
            var control = Bind(vm, nameof(vm.UseClassicMenuByDefault));
            vm.SetError(null);
            Attempt(control, !oldValue);
            Check(vm.UseClassicMenuByDefault == oldValue && control.IsChecked == oldValue && vm.HasError,
                "Busy classic-menu setter retains source and restores actual checkbox in both directions");
        }

        foreach (var oldDisabled in new[] { false, true })
        {
            var entry = new MenuEntry { IsDisabled = oldDisabled, DisplayName = "fixture" };
            Action<MenuEntry, bool> handler = (item, value) => Invoke(vm, "OnToggleEntry", item, value);
            entry.ToggleRequested = handler;
            var control = Bind(entry, nameof(entry.IsEnabledOn));
            vm.SetError(null);
            Attempt(control, oldDisabled);
            Check(entry.IsDisabled == oldDisabled && control.IsChecked == !oldDisabled && vm.HasError,
                "Busy classic item keeps old disabled state and restores actual checkbox in both directions");
            Check(ReferenceEquals(entry.ToggleRequested, handler), "Classic-item refusal restores callback without recursion");
        }

        foreach (var oldBlocked in new[] { false, true })
        {
            var item = new NewMenuItem { IsBlocked = oldBlocked, DisplayName = "fixture" };
            Action<NewMenuItem, bool> handler = (entry, value) => Invoke(vm, "OnToggleNewMenuItem", entry, value);
            item.ToggleRequested = handler;
            var control = Bind(item, nameof(item.IsBlockedOn));
            vm.SetError(null);
            Attempt(control, !oldBlocked);
            Check(item.IsBlocked == oldBlocked && control.IsChecked == oldBlocked && vm.HasError,
                "Busy new-menu item retains source and restores actual checkbox in both directions");
            Check(ReferenceEquals(item.ToggleRequested, handler), "New-menu refusal restores callback without recursion");
        }

        // Local read loading has the same protection even when the host guard permits writes.
        MutationGuard.Attach(vm, () => true);
        SetField(vm, "_isLoading", true);
        var loadingValue = vm.UseClassicMenuByDefault;
        vm.SetError(null);
        vm.UseClassicMenuByDefault = !loadingValue;
        Check(vm.UseClassicMenuByDefault == loadingValue && vm.HasError && vm.ErrorText.Contains("其他操作"),
            "Local menu loading rejects direct setter before the absent service");
        SetField(vm, "_isLoading", false);

        // The null service is a deliberate deterministic failure boundary, before any OS code.
        foreach (var oldValue in new[] { false, true })
        {
            SetField(vm, "_useClassicMenuByDefault", oldValue);
            var control = Bind(vm, nameof(vm.UseClassicMenuByDefault));
            vm.SetError(null);
            Attempt(control, !oldValue);
            Check(vm.UseClassicMenuByDefault == oldValue && control.IsChecked == oldValue
                && vm.ErrorText.StartsWith("切换默认菜单模式失败"),
                "Failed classic-menu write retains source and restores actual checkbox");
        }

        // Simulate a service failure through the same VM rollback used by its catch handler.
        foreach (var oldDisabled in new[] { false, true })
        {
            var entry = new MenuEntry { IsDisabled = oldDisabled };
            entry.ToggleRequested = (item, attempted) => typeof(ContextMenuViewModel)
                .GetMethod("Rollback", BindingFlags.Static | BindingFlags.NonPublic, [typeof(MenuEntry), typeof(bool)])!
                .Invoke(null, [item, attempted]);
            var control = Bind(entry, nameof(entry.IsEnabledOn));
            Attempt(control, oldDisabled);
            Check(entry.IsDisabled == oldDisabled && control.IsChecked == !oldDisabled,
                "Classic-menu failure rollback uses the previous state rather than accepting attempted state");
        }

        foreach (var oldBlocked in new[] { false, true })
        {
            var item = new NewMenuItem { IsBlocked = oldBlocked };
            item.ToggleRequested = (entry, attempted) => typeof(ContextMenuViewModel)
                .GetMethod("Rollback", BindingFlags.Static | BindingFlags.NonPublic, [typeof(NewMenuItem), typeof(bool)])!
                .Invoke(null, [entry, attempted]);
            var control = Bind(item, nameof(item.IsBlockedOn));
            Attempt(control, !oldBlocked);
            Check(item.IsBlocked == oldBlocked && control.IsChecked == oldBlocked,
                "New-menu failure rollback restores the source and actual checkbox in both directions");
        }

        MutationGuard.Attach(vm, () => false);
        // Clear the shared error first so each handler must report its own refusal.
        foreach (var (method, argument) in new (string, object)[]
        {
            ("ToggleBlock", new NewMenuItem()),
            ("Delete", new MenuEntry()),
            ("Rename", new MenuEntry { CanRename = true }),
            ("Uninstall", new NewMenuItem()),
        })
        {
            vm.SetError(null);
            Invoke(vm, method, argument);
            Check(vm.HasError && vm.ErrorText.Contains("其他操作"),
                $"Direct menu {method} handler rejects before admin checks, dialogs, or service preflight");
        }
    }

    private static void VerifyThisPcBindings()
    {
        foreach (var kind in new[] { "Folder", "Node", "Drive" })
        foreach (var oldVisible in new[] { false, true })
        {
            var statuses = new List<string>();
            var vm = Bare<ThisPcViewModel>();
            SetField(vm, "_status", (Action<string>)statuses.Add);
            MutationGuard.Attach(vm, () => false);
            var item = new ThisPcItem { Id = "fixture", IsVisible = oldVisible };
            Action<ThisPcItem, bool> handler = (entry, value) => Invoke(vm, "On" + kind + "Toggled", entry, value);
            item.VisibilityRequested = handler;
            var control = Bind(item, nameof(item.IsVisible));
            Attempt(control, !oldVisible);
            Check(item.IsVisible == oldVisible && control.IsChecked == oldVisible && statuses.Count == 1,
                $"Busy ThisPc {kind} restores source, actual checkbox, and visible feedback in both directions");
            Check(ReferenceEquals(item.VisibilityRequested, handler), "ThisPc refusal detaches and restores callback without recursion");
        }

        foreach (var oldVisible in new[] { false, true })
        {
            var item = new ThisPcItem { IsVisible = oldVisible };
            item.VisibilityRequested = (entry, attempted) => typeof(ThisPcViewModel)
                .GetMethod("Rollback", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [entry, attempted]);
            var control = Bind(item, nameof(item.IsVisible));
            Attempt(control, !oldVisible);
            Check(item.IsVisible == oldVisible && control.IsChecked == oldVisible,
                "ThisPc failure rollback restores the source and actual checkbox in both directions");
        }
    }

    private static Task<int> DriverWrite(DriverManagerViewModel vm, Func<Task<int>> action)
        => (Task<int>)typeof(DriverManagerViewModel).GetMethod("RunGlobalWriteAsync", PrivateInstance)!
            .MakeGenericMethod(typeof(int)).Invoke(vm, [action])!;

    private static async Task ExpectDenied(Func<Task<int>> action)
    {
        try { await action(); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("其他系统操作")) { return; }
        throw new InvalidOperationException("Expected driver mutation refusal");
    }

    private static async Task VerifyDriverGate()
    {
        var vm = Bare<DriverManagerViewModel>();
        var busy = new List<bool>();
        var allowed = false;
        var writes = 0;
        SetField(vm, "_setBusy", (Action<bool>)busy.Add);
        MutationGuard.Attach(vm, () => allowed);
        Func<Task<int>> writer = () => { writes++; return Task.FromResult(42); };
        await ExpectDenied(() => DriverWrite(vm, writer));
        Check(writes == 0 && busy.Count == 0, "Driver write gate refuses before busy acquisition or supplied writer");

        allowed = true;
        var preflight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<int> AfterPreflight() { await preflight.Task; return await DriverWrite(vm, writer); }
        var pendingPreflight = AfterPreflight();
        allowed = false;
        preflight.SetResult();
        await ExpectDenied(() => pendingPreflight);
        Check(writes == 0 && busy.Count == 0, "Driver write gate rechecks after an awaited preflight loses authorization");

        allowed = true;
        var pending = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var write = DriverWrite(vm, () => { Check(busy.SequenceEqual([true]), "Driver acquires global busy synchronously before writer/await"); return pending.Task; });
        Check(busy.SequenceEqual([true]) && !write.IsCompleted, "Pending fake driver write retains busy ownership");
        allowed = false; // The host predicate becomes false while this operation owns the global busy.
        pending.SetResult(7);
        Check(await write == 7 && busy.SequenceEqual([true, false]), "Driver releases its own busy once even though the host predicate is now false");

        allowed = true;
        busy.Clear();
        try { await DriverWrite(vm, () => throw new IOException("fixture synchronous failure")); } catch (IOException) { }
        Check(busy.SequenceEqual([true, false]), "Synchronous fake driver failure releases busy");
        busy.Clear();
        try { await DriverWrite(vm, () => Task.FromException<int>(new IOException("fixture asynchronous failure"))); } catch (IOException) { }
        Check(busy.SequenceEqual([true, false]), "Asynchronous fake driver failure releases busy");
    }
}
