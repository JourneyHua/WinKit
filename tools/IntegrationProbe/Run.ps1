param(
    [string]$Dotnet = "",
    [string]$AssemblyDir = "",
    [string]$OutputDir = ""
)

$ErrorActionPreference = "Stop"
$repositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot "../..")).Path
if (-not $AssemblyDir) { $AssemblyDir = Join-Path $repositoryRoot "src/WinKit/bin/Release/net10.0-windows" }
if (-not $OutputDir) { $OutputDir = Join-Path $PSScriptRoot "artifacts" }
$AssemblyDir = (Resolve-Path $AssemblyDir).Path
if (-not (Test-Path (Join-Path $AssemblyDir "WinKit.dll"))) { throw "Build the Release WinKit.dll before running this probe." }
if (-not $Dotnet) {
    $userSdk = Join-Path $env:USERPROFILE "dotnet-sdk/dotnet.exe"
    $Dotnet = if (Test-Path -LiteralPath $userSdk) { $userSdk } else { (Get-Command dotnet -ErrorAction Stop).Source }
}
$Dotnet = (Resolve-Path -LiteralPath $Dotnet).Path

# Keep the current Windows identity and paths; isolate only probe scratch data.
$env:DOTNET_ROOT = Split-Path $Dotnet
$env:TEMP = Join-Path $PSScriptRoot ".temp"
$env:TMP = $env:TEMP
$env:DOTNET_CLI_HOME = Join-Path $PSScriptRoot ".dotnet-home"
$env:NUGET_PACKAGES = Join-Path $PSScriptRoot ".nuget/packages"
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = "false"
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = "1"
New-Item -ItemType Directory -Force $env:TEMP | Out-Null

# Reference only the prebuilt binary. No ProjectReference and no main-project build.
& $Dotnet build (Join-Path $PSScriptRoot "IntegrationProbe.csproj") -c Release --nologo "-p:WinKitAssemblyDir=$AssemblyDir"
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
& $Dotnet (Join-Path $PSScriptRoot "bin/Release/net10.0-windows/IntegrationProbe.dll") --assembly-dir $AssemblyDir --output-dir $OutputDir
exit $LASTEXITCODE
