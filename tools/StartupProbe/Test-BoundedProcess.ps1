#Requires -Version 7.4
[CmdletBinding()]
param([string]$OutputDirectory = (Join-Path $PSScriptRoot ('artifacts/bounded-' + [guid]::NewGuid().ToString('N'))))
$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'This fixture requires Windows.' }
. (Join-Path $PSScriptRoot 'Invoke-BoundedProcess.ps1')
$root = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
[void][IO.Directory]::CreateDirectory($root)
$shell = Join-Path $env:SystemRoot 'System32/WindowsPowerShell/v1.0/powershell.exe'
$script:checks = 0
function Assert-Fixture([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
    $script:checks++
}
function Get-FixtureArguments([string]$Command) {
    return @('-NoProfile', '-NonInteractive', '-EncodedCommand', [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($Command)))
}
$sentinel = $null
$sentinelIdentity = $null
$sentinelHandle = $null
try {
    $sentinel = Start-Process -FilePath $shell -ArgumentList (Get-FixtureArguments 'Start-Sleep -Seconds 60') -PassThru
    $sentinelHandle = $sentinel.SafeHandle
    $sentinelStartup = [Diagnostics.Stopwatch]::StartNew()
    do {
        $sentinelIdentity = Get-BoundedProcessIdentity -Process $sentinel
        if ($null -eq $sentinelIdentity) { [void]$sentinel.WaitForExit(20) }
    } while ($null -eq $sentinelIdentity -and -not $sentinel.HasExited -and $sentinelStartup.Elapsed.TotalSeconds -lt 2)
    Assert-Fixture ($null -ne $sentinelIdentity) 'The unrelated sentinel must be running.'

    $success = Invoke-BoundedProcess -FilePath $shell -ArgumentList (Get-FixtureArguments "[Console]::Out.WriteLine('fixture-output'); [Console]::Error.WriteLine('fixture-error'); Start-Sleep -Milliseconds 200; exit 0") `
        -TimeoutSeconds 10 -ReportPath (Join-Path $root 'success.json')
    Assert-Fixture ($success.ExitCode -eq 0 -and -not $success.TimedOut) 'Normal exit must succeed.'
    Assert-Fixture ($success.ProcessId -gt 0 -and $success.IdentityVerified) 'The running process identity must be recorded.'
    Assert-Fixture ((Get-Content -LiteralPath $success.StandardOutputPath -Raw) -match 'fixture-output') 'Standard output must survive process exit.'
    Assert-Fixture ((Get-Content -LiteralPath $success.StandardErrorPath -Raw) -match 'fixture-error') 'Standard error must survive process exit.'
    Assert-Fixture ($success.Cleanup -eq 'NotNeeded') 'Normal exit needs no forced cleanup.'

    $failed = $false
    try {
        Invoke-BoundedProcess -FilePath $shell -ArgumentList (Get-FixtureArguments "[Console]::Error.WriteLine('expected-failure'); exit 7") `
            -TimeoutSeconds 10 -ReportPath (Join-Path $root 'nonzero.json') | Out-Null
    } catch { $failed = $true }
    $nonzero = Get-Content -LiteralPath (Join-Path $root 'nonzero.json') -Raw | ConvertFrom-Json
    Assert-Fixture ($failed -and $nonzero.ExitCode -eq 7 -and -not $nonzero.TimedOut) 'A nonzero exit must fail and preserve its exit code.'
    Assert-Fixture ($nonzero.Error -match 'code 7') 'Failure report must identify the nonzero exit.'
    Assert-Fixture ((Get-Content -LiteralPath $nonzero.StandardErrorPath -Raw) -match 'expected-failure') 'Nonzero failure must retain standard error.'

    $failed = $false
    $elapsed = [Diagnostics.Stopwatch]::StartNew()
    try {
        Invoke-BoundedProcess -FilePath $shell -ArgumentList (Get-FixtureArguments "[Console]::Out.WriteLine('fixture-ready'); Start-Sleep -Seconds 30") `
            -TimeoutSeconds 2 -ReportPath (Join-Path $root 'timeout.json') | Out-Null
    } catch { $failed = $true }
    $elapsed.Stop()
    $timeout = Get-Content -LiteralPath (Join-Path $root 'timeout.json') -Raw | ConvertFrom-Json
    Assert-Fixture ($failed -and $timeout.TimedOut) 'A hung fixture must fail at the deadline.'
    Assert-Fixture ($timeout.IdentityVerified -and $timeout.Cleanup -eq 'TerminatedOwnedProcess') 'Timeout cleanup must terminate the verified owned process.'
    Assert-Fixture ($elapsed.Elapsed.TotalSeconds -lt 8) 'Timeout and cleanup must stay bounded.'
    Assert-Fixture ($timeout.ExitCode -ne $null) 'Timeout report must record termination.'
    Assert-Fixture ((Get-Content -LiteralPath $timeout.StandardOutputPath -Raw) -match 'fixture-ready') 'Timeout must preserve diagnostic output.'
    Assert-Fixture (Test-BoundedProcessIdentity -Expected $sentinelIdentity -Actual (Get-BoundedProcessIdentity -Process $sentinel)) 'Cleanup must leave the unrelated sentinel alive.'

    $actual = [pscustomobject]@{ ProcessId = 15; StartTimeUtcTicks = 123; ExecutablePath = 'C:\fixture\child.exe' }
    Assert-Fixture (Test-BoundedProcessIdentity -Expected $actual -Actual $actual) 'Equal ownership fields must match.'
    foreach ($field in @('ProcessId', 'StartTimeUtcTicks', 'ExecutablePath')) {
        $other = [pscustomobject]@{ ProcessId = 15; StartTimeUtcTicks = 123; ExecutablePath = 'C:\fixture\child.exe' }
        if ($field -eq 'ExecutablePath') { $other.$field = 'C:\fixture\other.exe' } else { $other.$field++ }
        Assert-Fixture (-not (Test-BoundedProcessIdentity -Expected $actual -Actual $other)) ('Changed ownership field must be rejected: ' + $field)
    }
    Assert-Fixture (-not (Test-BoundedProcessIdentity -Expected $actual -Actual $null)) 'Missing ownership must be rejected.'
    Write-Output "BoundedProcess: 3/3 process cases and identity guards passed; $script:checks checks. Reports: $root"
}
finally {
    if ($null -ne $sentinel) {
        try {
            if ($null -ne $sentinelHandle -and -not $sentinelHandle.IsClosed -and
                (Test-BoundedProcessIdentity -Expected $sentinelIdentity -Actual (Get-BoundedProcessIdentity -Process $sentinel))) {
                $sentinel.Kill($false)
                [void]$sentinel.WaitForExit(5000)
            }
        } finally { $sentinel.Dispose() }
    }
}
