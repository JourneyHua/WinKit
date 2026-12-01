#Requires -Version 7.4
# Dot-source this helper. It only launches the explicitly supplied executable.

function Get-BoundedProcessIdentity {
    param([Parameter(Mandatory)][Diagnostics.Process]$Process)
    try {
        $Process.Refresh()
        if ($Process.HasExited) { return $null }
        # MainModule can be unavailable before the native loader has initialized.
        $imagePath = $Process.MainModule.FileName
        if ([string]::IsNullOrWhiteSpace($imagePath)) { return $null }
        return [pscustomobject]@{
            ProcessId = $Process.Id
            StartTimeUtcTicks = $Process.StartTime.ToUniversalTime().Ticks
            ExecutablePath = $imagePath
        }
    } catch {
        # A process can exit between HasExited and the image/start-time queries.
        $Process.Refresh()
        if ($Process.HasExited) { return $null }
        throw
    }
}

function Test-BoundedProcessIdentity {
    param($Expected, $Actual)
    return $null -ne $Expected -and $null -ne $Actual -and
        $Expected.ProcessId -gt 0 -and $Expected.ProcessId -eq $Actual.ProcessId -and
        $Expected.StartTimeUtcTicks -gt 0 -and $Expected.StartTimeUtcTicks -eq $Actual.StartTimeUtcTicks -and
        -not [string]::IsNullOrWhiteSpace($Expected.ExecutablePath) -and
        [string]::Equals($Expected.ExecutablePath, $Actual.ExecutablePath, [StringComparison]::OrdinalIgnoreCase)
}

function Invoke-BoundedProcess {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$FilePath,
        [string[]]$ArgumentList = @(),
        [hashtable]$Environment = @{},
        [ValidateRange(1, 600)][int]$TimeoutSeconds = 90,
        [Parameter(Mandatory)][string]$ReportPath
    )

    $expectedPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($FilePath)
    $reportPathFull = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ReportPath)
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($reportPathFull))
    $report = [ordered]@{
        SchemaVersion = 1; ExecutablePath = $expectedPath; TimeoutSeconds = $TimeoutSeconds
        ProcessId = $null; Identity = $null; IdentityVerified = $false; ExitCode = $null
        TimedOut = $false; ElapsedMilliseconds = 0; Cleanup = 'NotNeeded'; Error = $null
        StandardOutputPath = $reportPathFull + '.stdout.log'
        StandardErrorPath = $reportPathFull + '.stderr.log'
    }
    $process = $null
    $launchedIdentity = $null
    $ownedHandle = $null
    $failure = $null
    $elapsed = [Diagnostics.Stopwatch]::StartNew()
    try {
        $start = @{
            FilePath = $expectedPath; Environment = $Environment; PassThru = $true
            RedirectStandardOutput = $report.StandardOutputPath
            RedirectStandardError = $report.StandardErrorPath
        }
        if ($ArgumentList.Count -gt 0) { $start.ArgumentList = $ArgumentList }
        # Do not use -Wait: GUI error dialogs and hung motion runs need a deadline.
        $process = Start-Process @start
        $report.ProcessId = $process.Id
        # Keep the original process handle alive, so cleanup never targets a newly looked-up PID.
        $ownedHandle = $process.SafeHandle
        while (-not $process.HasExited) {
            if (-not $report.IdentityVerified) {
                $launchedIdentity = Get-BoundedProcessIdentity -Process $process
                if ($null -ne $launchedIdentity) {
                    $report.Identity = $launchedIdentity
                    if (-not [string]::Equals($expectedPath, $launchedIdentity.ExecutablePath, [StringComparison]::OrdinalIgnoreCase)) {
                        throw 'Launched process image did not match the requested executable; cleanup refused.'
                    }
                    $report.IdentityVerified = $true
                }
            }
            $remaining = $TimeoutSeconds * 1000 - $elapsed.ElapsedMilliseconds
            if ($remaining -le 0) {
                $report.TimedOut = $true
                throw "Process exceeded the $TimeoutSeconds-second deadline: $expectedPath"
            }
            [void]$process.WaitForExit([int][Math]::Min(100, $remaining))
        }
        $report.ExitCode = $process.ExitCode
        if ($process.ExitCode -ne 0) { throw "Process exited with code $($process.ExitCode): $expectedPath" }
    }
    catch { $failure = $_; $report.Error = $_.Exception.Message }
    finally {
        if ($null -ne $process) {
            try {
                $process.Refresh()
                if (-not $process.HasExited) {
                    $actual = Get-BoundedProcessIdentity -Process $process
                    if ($report.IdentityVerified -and $null -ne $ownedHandle -and
                        -not $ownedHandle.IsClosed -and -not $ownedHandle.IsInvalid -and
                        (Test-BoundedProcessIdentity -Expected $launchedIdentity -Actual $actual)) {
                        $process.Kill($false)
                        $report.Cleanup = if ($process.WaitForExit(5000)) { 'TerminatedOwnedProcess' } else { 'OwnedProcessDidNotExit' }
                    } else { $report.Cleanup = 'RefusedIdentityMismatch' }
                }
                if ($process.HasExited) { $report.ExitCode = $process.ExitCode }
            } catch { $report.Cleanup = 'Failed: ' + $_.Exception.Message }
            $process.Dispose()
        }
        $elapsed.Stop()
        $report.ElapsedMilliseconds = $elapsed.ElapsedMilliseconds
        $report | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $reportPathFull -Encoding utf8
    }
    if ($null -ne $failure) { throw $failure }
    return [pscustomobject]$report
}
