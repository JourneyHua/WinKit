#Requires -Version 5.1
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..')).TrimEnd([char]92, [char]47)
$script = Join-Path $root 'tools/Clean-Workspace.ps1'
$id = [guid]::NewGuid().ToString('N')
$fixture = Join-Path $root ('.workbuddy/cleanup-probe-' + $id)
$relative = '.workbuddy/cleanup-probe-' + $id
$manifest = '.workbuddy/workspace-cleanup/probe-' + $id + '.json'
$checks = 0
$junction = Join-Path $fixture 'linked'

function Check([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw "FAIL: $Message" }
    $script:checks++
    Write-Output "PASS: $Message"
}
function Reject([scriptblock]$Action, [string]$Expected, [string]$Message) {
    $failure = $null
    try { & $Action | Out-Null } catch { $failure = $_.Exception.Message }
    Check ($null -ne $failure -and $failure -like $Expected) $Message
}

if (Test-Path -LiteralPath $fixture) { throw 'Fixture unexpectedly exists.' }
[void][IO.Directory]::CreateDirectory($fixture)
[IO.File]::WriteAllText((Join-Path $fixture 'copy.dll'), 'isolated rebuildable fixture')
[IO.File]::WriteAllText((Join-Path $fixture 'keep.log'), 'keep this evidence')
[IO.File]::WriteAllText((Join-Path $fixture 'source.cs'), 'keep this source')
$initial = (Get-FileHash -LiteralPath (Join-Path $fixture 'copy.dll')).Hash
try {
    $inventory = (& $script | ConvertFrom-Json)
    Check ($inventory.Mode -eq 'inventory' -and (Test-Path -LiteralPath (Join-Path $fixture 'copy.dll'))) 'default inventory changes no selected file'
    $preview = (& $script -Path ($relative + '/copy.dll') | ConvertFrom-Json)
    Check ($preview.Mode -eq 'preview' -and $preview.FreedBytes -eq 0 -and $preview.Entries[0].SHA256 -eq $initial.ToLowerInvariant()) 'preview records exact hash without deleting'
    Check (-not (Test-Path -LiteralPath (Join-Path $root $manifest))) 'preview creates no receipt'
    Reject { & $script -Apply -Path ($relative + '/copy.dll') } '*requires exact*' 'apply requires reason and receipt'
    Reject { & $script -Path '../outside.dll' } '*outside the repository*' 'parent traversal cannot escape repository'
    Reject { & $script -Path $root } '*its root*' 'repository root cannot be selected'
    Reject { & $script -Path ($relative + '/*.dll') } '*exact, nonempty*' 'wildcards cannot broaden selection'
    Reject { & $script -Path $relative } '*Directories cannot*' 'directories cannot be removed'
    Reject { & $script -Path ($relative + '/keep.log') } '*reports and source stay*' 'logs remain protected'
    Reject { & $script -Path ($relative + '/source.cs') } '*reports and source stay*' 'source remains protected'
    Reject { & $script -Path 'README.md' } '*Only selected local output*' 'tracked source is outside cleanup scope'
    Reject { & $script -Path '.workbuddy/audit-integration/fixture.dll' } '*Protected output*' 'integration evidence is protected even by explicit selection'
    Reject { & $script -Path 'publish/update-candidate/WinKit.exe' } '*Only selected local output*' 'publish/update candidates stay protected'
    Reject { & $script -Path 'dist/WinKit-v0.0.0-win-x64.exe' } '*Protected output*' 'top-level release packages stay protected'
    Reject { & $script -Path 'dist/variants/fixture.exe' } '*Protected output*' 'variant packages stay protected'
    Reject { & $script -Path ($relative + '/copy.dll:stream') } '*Named streams*' 'named streams cannot be selected'
    Reject { & $script -Path ($relative + '/copy.dll'),($relative + '/copy.dll') } '*Duplicate paths*' 'duplicate paths are rejected'
    Reject { & $script -Apply -Path ($relative + '/copy.dll') -Reason fixture -ManifestPath 'README.md' } '*Write receipts to a new*' 'receipt cannot overwrite source'
    Reject { & $script -Apply -Path ($relative + '/copy.dll'),($relative + '/keep.log') -Reason fixture -ManifestPath $manifest } '*reports and source stay*' 'invalid later selection rejects the whole preflight'
    Check ((Get-FileHash -LiteralPath (Join-Path $fixture 'copy.dll')).Hash -eq $initial) 'preflight failures preserve the valid candidate'

    # A directory junction does not require symlink privilege; no ACL changes are made.
    [void](New-Item -ItemType Junction -Path $junction -Target $fixture)
    Reject { & $script -Path ($relative + '/linked/copy.dll') } '*Reparse points*' 'linked ancestors cannot redirect deletion'
    [IO.Directory]::Delete($junction)
    $result = (& $script -Apply -Path ($relative + '/copy.dll') -Reason 'isolated cleanup probe fixture' -ManifestPath $manifest | ConvertFrom-Json)
    Check (-not (Test-Path -LiteralPath (Join-Path $fixture 'copy.dll'))) 'apply removes only the reviewed binary fixture'
    Check ((Test-Path -LiteralPath (Join-Path $fixture 'keep.log')) -and (Test-Path -LiteralPath (Join-Path $fixture 'source.cs'))) 'apply preserves neighboring evidence and source'
    $receipt = Get-Content -LiteralPath (Join-Path $root $manifest) -Raw | ConvertFrom-Json
    Check ($receipt.Entries.Count -eq 1 -and $receipt.Entries[0].State -eq 'deleted' -and $receipt.FreedBytes -eq $result.FreedBytes -and $receipt.FreedBytes -gt 0) 'durable receipt records deleted state and exact logical bytes'
    [IO.File]::WriteAllText((Join-Path $fixture 'next.dll'), 'next fixture')
    Reject { & $script -Apply -Path ($relative + '/next.dll') -Reason fixture -ManifestPath $manifest } '*Receipt already exists*' 'an existing receipt cannot be overwritten'
    Check (Test-Path -LiteralPath (Join-Path $fixture 'next.dll')) 'receipt failure preserves the next candidate'
    'WORKSPACE_CLEANUP_PROBE_OK checks={0} receipt={1}' -f $checks,$manifest
} finally {
    # Delete only this newly created fixture, after checking the exact absolute target and links.
    if ([IO.Path]::GetFullPath($fixture) -ne (Join-Path $root ('.workbuddy/cleanup-probe-' + $id))) { throw 'Unexpected fixture path.' }
    if (Test-Path -LiteralPath $junction) { [IO.Directory]::Delete($junction) }
    $linked = @(Get-ChildItem -LiteralPath $fixture -Recurse -Force | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint })
    if ($linked.Count) { throw 'Unexpected link in fixture; preserve it for inspection.' }
    Remove-Item -LiteralPath $fixture -Recurse -Force
}
