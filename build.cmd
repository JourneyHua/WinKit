@echo off
setlocal
cd /d "%~dp0"

set "DOTNET=%USERPROFILE%\dotnet-sdk\dotnet.exe"
if not exist "%DOTNET%" set "DOTNET=dotnet"

echo [1/2] Publish win-x64 framework-dependent single EXE...
"%DOTNET%" publish src\WinKit\WinKit.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=false -p:DebugType=embedded -p:PublishTrimmed=false -p:PublishAot=false -o dist\.publish-win-x64 --nologo || goto :fail

echo [2/2] Verify single EXE and generate update metadata...
powershell -NoProfile -ExecutionPolicy Bypass -Command "$ErrorActionPreference='Stop'; [xml]$project=Get-Content -LiteralPath 'src\WinKit\WinKit.csproj' -Raw; $version=$project.SelectSingleNode('/Project/PropertyGroup/Version').InnerText; if ($version -notmatch '^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$') { throw 'Invalid release version' }; $publishDir=Join-Path $PWD 'dist\.publish-win-x64'; $files=@(Get-ChildItem -LiteralPath $publishDir -Recurse -File); if ($files.Count -ne 1 -or $files[0].Name -cne 'WinKit.exe') { throw 'Publish output must contain only WinKit.exe' }; $fileName='WinKit-v'+$version+'-win-x64.exe'; $asset=Join-Path $PWD ('dist\'+$fileName); Copy-Item -LiteralPath $files[0].FullName -Destination $asset -Force; & 'tools\StartupProbe\Set-ArtifactIntegrity.ps1' -ExecutablePath $asset; & 'tools\StartupProbe\Invoke-StartupProbe.ps1' -ExecutablePath $asset -ExpectedVersion $version -ExpectedProcessIntegrity Medium -ReportPath (Join-Path $PWD ('dist\WinKit-v'+$version+'-startup.json')); if ($LASTEXITCODE -ne 0) { throw 'Ordinary startup failed' }; $file=Get-Item -LiteralPath $asset; $metadata=[ordered]@{schemaVersion=1;version=$version;rid='win-x64';fileName=$fileName;sha256=(Get-FileHash -LiteralPath $asset -Algorithm SHA256).Hash.ToLowerInvariant();size=[long]$file.Length}; $metadataPath=Join-Path $PWD ('dist\WinKit-v'+$version+'-win-x64.update.json'); [IO.File]::WriteAllText($metadataPath, ($metadata | ConvertTo-Json), (New-Object Text.UTF8Encoding($false))); Remove-Item -LiteralPath $publishDir -Recurse -Force; Write-Host $asset; Write-Host $metadataPath" || goto :fail
echo Done. The EXE requires the .NET 10 Desktop Runtime (Windows x64).
goto :eof

:fail
echo Build failed. Check the errors above.
exit /b 1
