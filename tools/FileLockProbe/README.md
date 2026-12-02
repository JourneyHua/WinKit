# FileLockProbe

A package-free, source-linked .NET 10 Windows/WPF probe for the file/folder lock and permanent deletion safety seams. It compiles the service and ViewModel sources directly without changing the application project.

Run the default 13 in-memory cases from the repository root:

```text
dotnet run --project tools/FileLockProbe/FileLockProbe.csproj -c Release
```

The default mode uses fake filesystem, process actions, confirmations and delay seams. It does not create, delete, close or kill real user resources. Coverage includes recursive scope and reparse boundaries, protected resolved aliases, profile-container policy, directory-query coverage, partial and pending deletion, stale identity and PID reuse, critical/self guards, graceful versus forced actions, and actual ViewModel flows. The protected-file unlock case verifies that a stable protected target can be unlocked with one graceful close, zero force/delete calls, and successful refresh; protected-directory ordinary descendants remain visible and scannable while deletion is refused. The existing delete flow verifies that declining the separate force prompt never kills and still attempts only the previously confirmed deletion.

The optional native mode exercises the actual Windows filesystem backend and must be requested explicitly:

```text
dotnet run --project tools/FileLockProbe/FileLockProbe.csproj -c Release -- --native
```

Native mode creates only its own `tools/FileLockProbe/.temp/native-<GUID>/` fixture. That directory is ignored by the repository. It uses no process actions and makes no ACL, ownership, TEMP, system-permission or boot-deletion changes. Its eight cases cover ordinary recursive deletion, sharing conflicts and partial results, a real junction to another directory within the same unique fixture, replacement identity, cancellation, and three deterministic rename attempts through the final-disposition callback. Each rename is attempted once: the selected object, its parent, or an ancestor is moved toward an outside-of-selection directory within the fixture. The production handle pins must reject the attempt; deletion must finish at the original scope and the outside sentinel must remain unchanged. No timing loop or process termination is used.

A `finally` block removes only that GUID fixture with explicit per-item cleanup that unlinks reparse nodes without traversing their targets. The shared `.temp` base and any other fixture directories are retained. The native root and cleanup outcome are printed; a failed assertion exits nonzero. Native execution requires Windows and a filesystem supporting junctions. Build and execution are separate validation steps; documentation alone does not establish a passing run.
