param(
    [string] $InputPath = (Join-Path $PSScriptRoot 'artifacts/script-syntax-input.json'),
    [string] $SummaryPath = (Join-Path $PSScriptRoot 'artifacts/powershell-ast-summary.json')
)
# Parse captured production text only. Never invoke the captured scripts or their commands.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$captured = Get-Content -LiteralPath $InputPath -Raw | ConvertFrom-Json
$scripts = @{}
foreach ($property in $captured.PSObject.Properties) { $scripts[$property.Name] = [string]$property.Value }
$results = [System.Collections.Generic.List[object]]::new()
$assertions = 0
$required = @('add-ip', 'add-ip-with-management', 'recover-ip', 'expiry', 'inspect-ip', 'inspect-own-ip', 'inspect-service', 'apply-service-Stopped', 'apply-service-Running', 'recover-service-Stopped', 'recover-service-Running', 'inspect-frp')
foreach ($name in $required) {
    $assertions++
    if (!$scripts.ContainsKey($name)) { throw "Missing production script capture: $name" }
}
foreach ($name in @($scripts.Keys | Sort-Object)) {
    $inputs = [ordered]@{ $name = [string]$scripts[$name] }
    # The scheduled action contains a UTF-16LE encoded expiry body. Parse that body separately.
    $encoded = [regex]::Matches([string]$scripts[$name], '-EncodedCommand ([A-Za-z0-9+/=]+)')
    for ($index = 0; $index -lt $encoded.Count; $index++) {
        $inputs["$name/encoded-$index"] = [Text.Encoding]::Unicode.GetString([Convert]::FromBase64String($encoded[$index].Groups[1].Value))
    }
    foreach ($entry in $inputs.GetEnumerator()) {
        $tokens = $null; $parseErrors = $null
        $ast = [System.Management.Automation.Language.Parser]::ParseInput([string]$entry.Value, [ref]$tokens, [ref]$parseErrors)
        $messages = @($parseErrors | ForEach-Object { '{0}:{1}: {2}' -f $_.Extent.StartLineNumber, $_.Extent.StartColumnNumber, $_.Message })
        $assertions++
        if ($messages.Count -gt 0) { throw ("AST parse failed for {0}: {1}" -f $entry.Key, ($messages -join ' | ')) }
        $commands = @($ast.FindAll({ param($node) $node -is [System.Management.Automation.Language.CommandAst] }, $true))
        foreach ($command in $commands) {
            $commandName = $command.GetCommandName()
            $assertions++
            if ($commandName -in @('Stop-Process', 'Restart-Computer', 'Stop-Computer', 'Invoke-Expression')) { throw "Unexpected host-wide command in $($entry.Key): $commandName" }
            if ($commandName -in @('Stop-Service', 'Start-Service', 'Restart-Service')) {
                $forced = @($command.CommandElements | Where-Object { $_ -is [System.Management.Automation.Language.CommandParameterAst] -and $_.ParameterName -eq 'Force' })
                $assertions++
                if ($forced.Count -gt 0) { throw "Forced service action in $($entry.Key)" }
            }
        }
        $results.Add([ordered]@{ name = [string]$entry.Key; passed = $true; parseErrors = $messages.Count; commandsInspected = $commands.Count })
        Write-Output ('PASS AST {0}; errors={1}; commands={2}' -f $entry.Key, $messages.Count, $commands.Count)
    }
}
$summary = [ordered]@{
    mode = 'static-ast-only; captured commands never executed'
    generatedAt = [DateTimeOffset]::UtcNow.ToString('O')
    scriptsCaptured = $scripts.Count
    parsedBodies = $results.Count
    assertions = $assertions
    warningCount = 0
    errorCount = 0
    results = @($results.ToArray())
}
$summary | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $SummaryPath -Encoding utf8
Write-Output ('RESULT AST {0} bodies parsed; {1} assertions; 0 warnings; 0 errors; no captured command execution' -f $results.Count, $assertions)
