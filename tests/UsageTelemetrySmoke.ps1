#Requires -Version 5.1
param([string]$OutputSubDir = "bin\Release")
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$dll = [Reflection.Assembly]::LoadFrom((Join-Path $root "$OutputSubDir\SolidWorksAcpAddin.dll"))
$logger = $dll.GetType('SolidWorksAcpAddin.Acp.UsageTelemetryLogger', $true)
$static = [Reflection.BindingFlags]'Static,NonPublic'
$instance = [Reflection.BindingFlags]'Instance,NonPublic'
$turnType = $logger.GetNestedType('Turn', 'NonPublic')
$dir = Join-Path $root ('bin\usage-smoke-' + [guid]::NewGuid().ToString('N'))
$path = Join-Path $dir 'usage-ops.jsonl'
$previous = Join-Path $dir 'usage-ops.prev.jsonl'
if ($logger.GetMethod('ResolveDirectory', $static).Invoke($null, @()) -ne (Join-Path $root 'logs')) {
    throw 'Wrong repository log path'
}
$logger.GetField('directory', $static).SetValue($null, $dir)
try {
    [void][IO.Directory]::CreateDirectory($dir)
    [IO.File]::WriteAllBytes($path, (New-Object byte[] (2MB + 1)))
    $turn = [Activator]::CreateInstance($turnType, $instance, $null, @('session', '测试 sk-test1234567890'), $null)
    $update = $turnType.GetMethod('Update', $instance)
    foreach ($n in 1..6) {
        $command = switch ($n) {
            1 { 'powershell -Command New-Object -ComObject SldWorks.Application ghp_secret' }
            2 { 'powershell -Command Get-Date' }
            default { 'sw-cli.exe status' }
        }
        $msg = [SolidWorksAcpAddin.Acp.JsonHelper]::DeserializeObject('{"sessionUpdate":"tool_call","title":"exec_command"}')
        $msg['toolCallId'] = [string]$n
        $msg['rawInput'] = $command
        $update.Invoke($turn, @($msg))
        $done = [SolidWorksAcpAddin.Acp.JsonHelper]::DeserializeObject('{"sessionUpdate":"tool_call_update","status":"completed"}')
        $done['toolCallId'] = [string]$n
        $update.Invoke($turn, @($done))
    }
    $turnType.GetMethod('End', $instance).Invoke($turn, @( $null ))
    foreach ($n in 1..2) {
        $logger.GetMethod('Pipe', $static).Invoke($null, @('status', 'AIzaABC', 'Bearer abc', [long]2))
    }
    if (!$logger.GetField('tail', $static).GetValue($null).Wait(10000)) { throw 'Writer timeout' }
    $bytes = [IO.File]::ReadAllBytes($path)
    $raw = [Text.UTF8Encoding]::new($false, $true).GetString($bytes)
    if ($bytes[0] -ne 123 -or $raw -match 'sk-test1234567890|ghp_secret|AIzaABC|Bearer abc') { throw 'BOM or leaked secret' }
    $rows = @($raw.TrimEnd().Split([char]10) | ForEach-Object { ConvertFrom-Json $_ })
    if ($rows.Count -ne 16 -or $rows[0].promptSummary -ne '测试 [REDACTED]' -or
        $rows[0].version -ne '1.0.7.0' -or !$rows[2].isAdhocCode -or $rows[2].adhocReason -ne 'com_script_inline' -or
        $rows[4].adhocReason -ne 'raw_script_exec' -or $rows[6].isAdhocCode -or
        $rows[-3].toolCallCountInTurn -ne 6 -or $rows[-3].adhocReason -ne 'multi_step_burst' -or
        $rows[-2].isAdhocCode -or $rows[-1].adhocReason -ne 'retry_after_error' -or
        (Get-Item $previous).Length -ne (2MB + 1)) { throw 'Unexpected telemetry' }
    'PASS: UTF-8 JSONL, redaction, rotation, ACP tools, burst and pipe retries'
} finally {
    [IO.File]::Delete($path)
    [IO.File]::Delete($previous)
    if ([IO.Directory]::Exists($dir)) { [IO.Directory]::Delete($dir) }
}
