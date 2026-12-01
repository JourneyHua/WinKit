#Requires -Version 7.4
[CmdletBinding()]
param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot 'dist/variants'),
    [switch]$SkipMotionSmoke,
    [ValidateRange(1, 600)][int]$MotionSmokeTimeoutSeconds = 90
)

$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'Building and launching these variants requires Windows.' }
. (Join-Path $PSScriptRoot 'tools/StartupProbe/Invoke-BoundedProcess.ps1')

$projectPath = Join-Path $PSScriptRoot 'src/WinKit/WinKit.csproj'
[xml]$project = Get-Content -LiteralPath $projectPath -Raw
$version = $project.SelectSingleNode('/Project/PropertyGroup/Version').InnerText
if ($version -notmatch '^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$') { throw 'Invalid WinKit version.' }

$dotnet = Join-Path $env:USERPROFILE 'dotnet-sdk/dotnet.exe'
if (-not (Test-Path -LiteralPath $dotnet -PathType Leaf)) { $dotnet = 'dotnet' }
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$variants = @(
    @{ Name = 'compressed'; SelfContained = 'true'; Compress = 'true' }
    @{ Name = 'framework-dependent'; SelfContained = 'false'; Compress = 'false' }
)
foreach ($variant in $variants) {
    $variant.FileName = "WinKit-v$version-win-x64-$($variant.Name).exe"
    $variant.Destination = Join-Path $output $variant.FileName
    if (Test-Path -LiteralPath $variant.Destination) { throw "Already exists: $($variant.Destination). Choose a fresh output directory." }
}

$scratch = Join-Path $output ('.build-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($scratch)
try {
    foreach ($variant in $variants) {
        $publish = Join-Path $scratch $variant.Name
        & $dotnet publish $projectPath -c Release -r win-x64 -m:1 -t:Rebuild --nologo `
            --self-contained $variant.SelfContained -p:PublishSingleFile=true `
            "-p:IncludeNativeLibrariesForSelfExtract=$($variant.SelfContained)" `
            "-p:EnableCompressionInSingleFile=$($variant.Compress)" `
            -p:DebugType=embedded -p:PublishTrimmed=false -p:PublishAot=false -o $publish
        if ($LASTEXITCODE -ne 0) { throw "Publishing $($variant.Name) failed ($LASTEXITCODE)." }

        $files = @(Get-ChildItem -LiteralPath $publish -Recurse -File)
        if ($files.Count -ne 1 -or $files[0].Name -cne 'WinKit.exe') { throw 'Expected exactly one WinKit.exe.' }
        $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($files[0].FullName)
        if ($info.ProductVersion -cne $version -or $info.FileVersion -cne "$version.0") { throw 'Unexpected EXE version.' }

        # Test the actual delivery name. Motion smoke does not treat this EXE as the canonical updater asset.
        $variant.Staged = Join-Path $scratch $variant.FileName
        [IO.File]::Move($files[0].FullName, $variant.Staged)
        & (Join-Path $PSScriptRoot 'tools/StartupProbe/Set-ArtifactIntegrity.ps1') -ExecutablePath $variant.Staged
        $startupReport = Join-Path $output "$($variant.Name)-startup.json"
        & (Join-Path $PSScriptRoot 'tools/StartupProbe/Invoke-StartupProbe.ps1') -ExecutablePath $variant.Staged -ExpectedVersion $version -ExpectedProcessIntegrity Medium -ReportPath $startupReport
        if ($LASTEXITCODE -ne 0) { throw "Ordinary startup for $($variant.Name) failed." }
        # CI validates motion through an isolated layout-only fixture; every delivered variant still passes ordinary startup.
        if (-not $SkipMotionSmoke) {
            # Keep the report and streams outside scratch, including on a failed or timed-out run.
            $smoke = Join-Path $output ("$($variant.Name)-smoke-" + [guid]::NewGuid().ToString('N'))
            [void][IO.Directory]::CreateDirectory($smoke)
            $environment = @{ DOTNET_DISABLE_GUI_ERRORS = '1' }
            if ($variant.SelfContained -eq 'true') {
                # If the supposedly self-contained app consults a machine runtime, the empty root prevents fallback.
                $emptyRuntime = Join-Path $scratch 'empty-dotnet'
                [void][IO.Directory]::CreateDirectory($emptyRuntime)
                $environment.DOTNET_ROOT_X64 = $emptyRuntime
                $environment.DOTNET_ROOT = $emptyRuntime
            }
            Write-Output "Motion smoke diagnostics: $smoke"
            $log = Join-Path $smoke 'motion.log'
            try {
                Invoke-BoundedProcess -FilePath $variant.Staged -ArgumentList '--motion-smoke', "`"$smoke`"" `
                    -Environment $environment -TimeoutSeconds $MotionSmokeTimeoutSeconds -ReportPath (Join-Path $smoke 'process.json') | Out-Null
                if (-not (Test-Path -LiteralPath $log) -or
                    (Get-Content -LiteralPath $log -Raw) -notmatch 'ux-motion: .*result=OK') {
                    throw "Motion smoke for $($variant.Name) failed; diagnostics: $smoke"
                }
            }
            finally {
                if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log -ErrorAction Continue }
            }
        }
    }

    foreach ($variant in $variants) {
        [IO.File]::Move($variant.Staged, $variant.Destination)
        $file = Get-Item -LiteralPath $variant.Destination
        $hash = Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256
        '{0}: {1} bytes, SHA-256 {2}' -f $file.FullName, $file.Length, $hash.Hash.ToLowerInvariant()
    }
}
finally {
    Remove-Item -LiteralPath $scratch -Recurse -Force -ErrorAction Continue -ErrorVariable cleanupErrors
    if ($cleanupErrors) { Write-Warning "Could not fully remove scratch directory '$scratch': $($cleanupErrors -join '; ')" -WarningAction Continue }
}
