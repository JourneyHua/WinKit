namespace WinKit.ViewModels;
// Test-only contracts: production contracts live beside MainViewModel, which is outside this linked probe.
public interface IModule { void Refresh(); }
public interface IModuleActivation { void OnActivated(); void OnDeactivated(); }
