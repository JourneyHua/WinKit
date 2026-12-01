#Requires -Version 5.1
<#
.SYNOPSIS
Inventories local output by default; deletes only explicitly selected, untracked binary copies.
.DESCRIPTION
Run from any directory. Paths are relative to this repository. Stop builds/probes first and
confirm each selected copy is reproducible or has a retained identical source. This script
never infers that an old file is disposable. It does not delete directories or change ACLs.
#>
[CmdletBinding()]
param(
    [string[]]$Path = @(),
    [switch]$Apply,
    [string]$Reason,
    [string]$ManifestPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..')).TrimEnd([char]92, [char]47)
$prefix = $root + [IO.Path]::DirectorySeparatorChar
# --show-prefix is empty exactly at the work-tree root; unlike --show-toplevel it carries no
# non-ASCII path text that a non-UTF-8 console code page would decode differently.
$gitPrefix = @(& git -C $root rev-parse --show-prefix)
if ($LASTEXITCODE -ne 0 -or $gitPrefix.Count -ne 1 -or $gitPrefix[0] -ne '') {
    throw 'The script must be inside the WinKit repository root.'
}

function Resolve-WorkspacePath([string]$Value) {
    if ([string]::IsNullOrWhiteSpace($Value) -or [Management.Automation.WildcardPattern]::ContainsWildcardCharacters($Value)) {
        throw "An exact, nonempty path is required: $Value"
    }
    $full = if ([IO.Path]::IsPathRooted($Value)) { [IO.Path]::GetFullPath($Value) }
            else { [IO.Path]::GetFullPath((Join-Path $root $Value)) }
    if (-not $full.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Path is outside the repository, or is its root: $Value"
    }
    $relative = $full.Substring($prefix.Length).Replace([char]92, [char]47)
    if ($relative.Contains(':')) { throw "Named streams are not supported: $Value" }
    [pscustomobject]@{ Full = $full; Relative = $relative }
}

function Assert-NoReparse([string]$Full) {
    for ($cursor = $Full; $cursor; $cursor = [IO.Path]::GetDirectoryName($cursor)) {
        if (-not (Test-Path -LiteralPath $cursor)) { continue }
        $item = Get-Item -LiteralPath $cursor -Force
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Reparse points are not followed: $cursor"
        }
    }
}

function Get-DeletionEntry([string]$Value) {
    $resolved = Resolve-WorkspacePath $Value
    $relative = $resolved.Relative
    # Release packages, update fixtures, recovery patches and cleanup receipts stay protected.
    if ($relative -ne '-m' -and $relative -notmatch '^(dist|[.]workbuddy)/') {
        throw "Only selected local output files can be removed: $relative"
    }
    if ($relative -match '^[.]workbuddy/(audit-integration|workspace-cleanup)(/|$)' -or
        $relative -match '^dist/[^/]+[.](exe|zip)$' -or
        $relative -match '^dist/(variants[^/]*|release-variants[^/]*|WinKit-upgrade)(/|$)' -or
        $relative -match '(^|/)(bin|obj|[.]git|[.]agents)(/|$)') {
        throw "Protected output or evidence: $relative"
    }
    Assert-NoReparse $resolved.Full
    $item = Get-Item -LiteralPath $resolved.Full -Force
    if ($item.PSIsContainer) { throw "Directories cannot be deleted: $relative" }
    if ($item.Attributes -band ([IO.FileAttributes]::ReadOnly -bor [IO.FileAttributes]::Encrypted)) {
        throw "Read-only or encrypted files cannot be deleted: $relative"
    }
    if ($relative -eq '-m') {
        if ($item.Length -ne 0) { throw 'The root -m file is no longer empty; keep it for review.' }
    } elseif ($item.Extension -notin @('.exe', '.dll', '.pdb')) {
        throw "Only explicit binary copies are eligible; reports and source stay: $relative"
    }
    $tracked = @(& git --literal-pathspecs -C $root ls-files -- $relative)
    if ($LASTEXITCODE -ne 0) { throw "Git tracking check failed: $relative" }
    if ($tracked.Count) { throw "Tracked files cannot be deleted: $relative" }
    & git -C $root check-ignore -q -- $relative
    $ignoreExit = $LASTEXITCODE
    if ($ignoreExit -notin @(0, 1)) { throw "Git ignore check failed: $relative" }
    if ($relative -ne '-m' -and $ignoreExit -ne 0) { throw "Output must be ignored by Git: $relative" }
    [pscustomobject]@{
        Path = $relative
        AbsolutePath = $resolved.Full
        Bytes = [long]$item.Length
        SHA256 = (Get-FileHash -LiteralPath $resolved.Full -Algorithm SHA256).Hash.ToLowerInvariant()
        LastWriteUtc = $item.LastWriteTimeUtc.ToString('o')
        GitState = if ($ignoreExit -eq 0) { 'ignored-untracked' } else { 'untracked-empty-file' }
        Reason = $Reason
        State = 'planned'
    }
}

function Get-InventoryEntry($Item) {
    $files = 0L
    $bytes = 0L
    $links = 0L
    $queue = New-Object 'Collections.Generic.Stack[IO.FileSystemInfo]'
    $queue.Push($Item)
    while ($queue.Count) {
        $current = $queue.Pop()
        if ($current.Attributes -band [IO.FileAttributes]::ReparsePoint) { $links++; continue }
        if ($current.Attributes -band [IO.FileAttributes]::Directory) {
            foreach ($child in Get-ChildItem -LiteralPath $current.FullName -Force) { $queue.Push($child) }
        } else { $files++; $bytes += $current.Length }
    }
    [pscustomobject]@{
        Path = $Item.FullName.Substring($prefix.Length).Replace([char]92, [char]47)
        Files = $files
        Bytes = $bytes
        SkippedReparsePoints = $links
        Disposition = 'retain-until-reviewed'
    }
}

if ($Apply -and (-not $Path.Count -or [string]::IsNullOrWhiteSpace($Reason) -or [string]::IsNullOrWhiteSpace($ManifestPath))) {
    throw '-Apply requires exact -Path entries, a reviewed -Reason and a new -ManifestPath.'
}
if (-not $Apply -and $ManifestPath) { throw '-ManifestPath is used only with -Apply; preview writes nothing.' }

if (-not $Path.Count) {
    $inventory = @(foreach ($name in @('dist', 'publish', '.workbuddy', '-m', 'debug.log')) {
        $full = Join-Path $root $name
        if (-not (Test-Path -LiteralPath $full)) { continue }
        Assert-NoReparse $full
        $item = Get-Item -LiteralPath $full -Force
        if ($item.PSIsContainer) {
            foreach ($child in Get-ChildItem -LiteralPath $full -Force) { Get-InventoryEntry $child }
        } else { Get-InventoryEntry $item }
    })
    [pscustomobject]@{ Mode = 'inventory'; Repository = $root; Entries = $inventory } | ConvertTo-Json -Depth 6
    return
}

# Validate the entire selection before creating the receipt or deleting any file.
$entries = @($Path | ForEach-Object { Get-DeletionEntry $_ })
if (@($entries.Path | Sort-Object -Unique).Count -ne $entries.Count) { throw 'Duplicate paths in selection.' }
$receipt = [pscustomobject]@{
    SchemaVersion = 1
    Mode = if ($Apply) { 'apply' } else { 'preview' }
    Repository = $root
    CreatedUtc = [DateTime]::UtcNow.ToString('o')
    FreedBytes = 0L
    Entries = $entries
}
if (-not $Apply) { $receipt | ConvertTo-Json -Depth 6; return }

$manifest = Resolve-WorkspacePath $ManifestPath
if ($manifest.Relative -notmatch '^[.]workbuddy/workspace-cleanup/[^/]+[.]json$') {
    throw 'Write receipts to a new .workbuddy/workspace-cleanup/<name>.json file.'
}
Assert-NoReparse $manifest.Full
if (Test-Path -LiteralPath $manifest.Full) { throw "Receipt already exists: $($manifest.Full)" }
[void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($manifest.Full))
Assert-NoReparse $manifest.Full
$encoding = New-Object Text.UTF8Encoding($false)
$stream = [IO.File]::Open($manifest.Full, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::Read)
$writer = New-Object IO.StreamWriter($stream, $encoding)
try { $writer.Write(($receipt | ConvertTo-Json -Depth 6)); $writer.Flush(); $stream.Flush($true) }
finally { $writer.Dispose() }

try {
    foreach ($entry in $entries) {
        # Recheck the exact absolute target, every ancestor, Git state and bytes immediately before removal.
        $current = Get-DeletionEntry $entry.AbsolutePath
        if ($current.SHA256 -cne $entry.SHA256 -or $current.Bytes -ne $entry.Bytes -or $current.LastWriteUtc -cne $entry.LastWriteUtc) {
            throw "Selected file changed after preflight: $($entry.AbsolutePath)"
        }
        Remove-Item -LiteralPath $entry.AbsolutePath -ErrorAction Stop
        $entry.State = 'deleted'
        $receipt.FreedBytes += $entry.Bytes
        [IO.File]::WriteAllText($manifest.Full, ($receipt | ConvertTo-Json -Depth 6), $encoding)
    }
} finally {
    [IO.File]::WriteAllText($manifest.Full, ($receipt | ConvertTo-Json -Depth 6), $encoding)
}
$receipt | ConvertTo-Json -Depth 6
