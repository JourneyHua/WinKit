# EnvironmentProbe

Regression checks for environment discovery, package provenance, managed plans, target/path registration and redacted configuration backup. Package actions use fake runners; WinRM checks substitute local PowerShell functions and make no remote connections. No software installation, removal, service control or system configuration is performed. The WPF smoke test renders fake data using the production view and theme and writes `environment-view-smoke.png` in the probe output directory.

Build from the repository root with `dotnet build tools/EnvironmentProbe/EnvironmentProbe.csproj -c Release --nologo`, then use the system host: `dotnet tools/EnvironmentProbe/bin/Release/net10.0-windows/EnvironmentProbe.dll`. Use process-scoped fixture TEMP only when isolating a reported default-environment failure; retain that failure and report the distinction.

Corrupt-metadata fixtures reject null lists/items/fields and duplicate identities, verify original bytes remain unchanged, and check the explicit discovery error row. Backup fixtures confirm the dialog accepts a new destination and rejects existing files/directories, while the service retains FileMode.CreateNew to prevent race overwrites. All configuration reads/writes use dedicated fixture files.
