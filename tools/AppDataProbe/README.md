# AppDataProbe

Source-linked deterministic application-data regression checks. Package actions use injected fake runners; installed-software, registry mutation, service control, installation and uninstallation are not performed. The process-budget fixture starts only this probe through the system dotnet host, writes bounded test output, and terminates its own inherited-pipe child.

From the repository root, build with `dotnet build tools/AppDataProbe/AppDataProbe.csproj -c Release --nologo`, then run the DLL through the system host: `dotnet tools/AppDataProbe/bin/Release/net10.0-windows/AppDataProbe.dll`. If an apphost/default TEMP limitation exists, preserve that result separately; a process-scoped fixture TEMP is an isolated-environment result, not proof that the default environment works.

Coverage includes shared inventory snapshots, Scoop manifests and root/scope identities, source-bound Winget identities, structured arguments, nonzero exit policies, tri-state uninstall completion, runtime architecture/version ordering, launch failures, output caps and inherited-pipe timeouts. Fixtures create unique subdirectories in this probe output directory and delete only their own fixtures.
