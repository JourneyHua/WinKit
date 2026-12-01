#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [ValidateSet("self-contained", "framework-dependent")]
    [string]$PackageKind = "self-contained"
)

$ErrorActionPreference = 'Stop'
$repositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot "../..")).Path
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
if (Test-Path -LiteralPath $output) { throw "Use a fresh text-smoke output directory." }
$source = Join-Path $output "source"
$sourceRevision = git -C $repositoryRoot rev-parse HEAD
if ($LASTEXITCODE -ne 0) { throw "Cannot resolve the product source revision." }
$files = @(git -C $repositoryRoot ls-files -- src/WinKit)
if ($LASTEXITCODE -ne 0 -or $files.Count -eq 0) { throw "Cannot enumerate tracked product sources." }
foreach ($file in $files) {
    $destination = Join-Path $source $file
    New-Item -ItemType Directory -Force (Split-Path $destination) | Out-Null
    Copy-Item -LiteralPath (Join-Path $repositoryRoot $file) -Destination $destination
}
$appPath = Join-Path $source "src/WinKit/App.xaml.cs"
$body = [IO.File]::ReadAllText($appPath)
$pattern = '(?s)(    private static void Capture\(Window window, string outputDir, string name, StringBuilder log, string marker = "OK"\)\r?\n    \{).*?(\r?\n    \}\r?\n\}\s*)$'
$matches = [regex]::Matches($body, $pattern)
if ($matches.Count -ne 1) { throw "Expected one final Capture helper; no source was patched." }
$replacement = @'

        var target = (FrameworkElement)window.Content;
        if (!double.IsFinite(target.ActualWidth) || !double.IsFinite(target.ActualHeight)
            || target.ActualWidth < 1 || target.ActualHeight < 1)
            throw new InvalidOperationException("Smoke content has invalid arranged dimensions");
        var width = Math.Max(1, (int)target.ActualWidth);
        var height = Math.Max(1, (int)target.ActualHeight);
        log.AppendLine($"{marker} {name} -> layout-only ({width}x{height})");
'@
$match = $matches[0]
$body = $body.Substring(0, $match.Index) + $match.Groups[1].Value + $replacement + $match.Groups[2].Value
$updateUiMode = "self-contained-ready"
if ($PackageKind -eq "framework-dependent") {
    $updateInvocation = '            RunUpdateUiChecks(outputDir, log);'
    if ([regex]::Matches($body, [regex]::Escape($updateInvocation)).Count -ne 1) {
        throw "Expected one update UI smoke invocation; no fixture was published."
    }
    $body = $body.Replace($updateInvocation,
        '            RunUpdateUiChecks(outputDir, log, expectFrameworkDependentRejection: true);')
    $updateUiMode = "framework-dependent-rejected"
}
[IO.File]::WriteAllText($appPath, $body, [Text.UTF8Encoding]::new($false))
$published = Join-Path $output "publish"
$dotnet = Join-Path $env:USERPROFILE "dotnet-sdk/dotnet.exe"
if (-not (Test-Path -LiteralPath $dotnet)) { $dotnet = "dotnet" }
$selfContained = ($PackageKind -eq "self-contained").ToString().ToLowerInvariant()
& $dotnet publish (Join-Path $source "src/WinKit/WinKit.csproj") -c Release -r win-x64 --self-contained $selfContained -m:1 -t:Rebuild --nologo `
    -p:PublishSingleFile=true "-p:IncludeNativeLibrariesForSelfExtract=$selfContained" -p:DebugType=embedded -p:PublishTrimmed=false -p:PublishAot=false -o $published | Out-Host
if ($LASTEXITCODE -ne 0) { throw "Publishing the isolated layout-only smoke fixture failed." }
$executable = Join-Path $published "WinKit.exe"
& (Join-Path $repositoryRoot "tools/StartupProbe/Set-ArtifactIntegrity.ps1") -ExecutablePath $executable | Out-Host
$evidence = [ordered]@{
    productSourceRevision = $sourceRevision
    captureMode = "layout-only"
    packageKind = $PackageKind
    updateUiMode = $updateUiMode
    isolatedFixture = $true
    modifiedSourceAreas = if ($PackageKind -eq "framework-dependent") { @("App.Capture", "App.UpdateUiInvocation") } else { @("App.Capture") }
    fixtureSha256 = (Get-FileHash -LiteralPath $executable -Algorithm SHA256).Hash.ToLowerInvariant()
    releaseBinaryModified = $false
}
[IO.File]::WriteAllText((Join-Path $output "fixture.json"), ($evidence | ConvertTo-Json), [Text.UTF8Encoding]::new($false))
Write-Output $executable
