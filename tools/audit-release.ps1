#requires -Version 5.1
<#
.SYNOPSIS
    Audits a Tushonka-Stutter-Begone release DLL for debug/profiling leakage.

.DESCRIPTION
    Decompiles the DLL with ilspycmd and fails (exit code 1) if the build contains profiler or
    diagnostic types, diagnostic hooks, Telemetry bridge code, event-log/file output, unexpected log
    calls, extra config binds, or diagnostic strings. Also scans the raw binary (UTF-8 and UTF-16LE).

    Release logging allowed: the single loaded LogInfo line plus the bounded compatibility-fallback
    LogWarning call in CompatGuard (silent unless an unknown Harmony owner triggers a fold).

    Requires ilspycmd (pass -IlSpyCmd, set $env:ILSPYCMD, or have ilspycmd on PATH).

.EXAMPLE
    powershell -File tools\audit-release.ps1 -Dll ..\build-release\TushonkaStutterBegone.dll -ExpectedVersion 2.9.3
#>
param(
    [Parameter(Mandatory = $true)]
    [string]$Dll,
    [string]$ExpectedVersion = "",
    [string]$IlSpyCmd = "",
    [switch]$KeepTemp
)

$ErrorActionPreference = 'Stop'
$failures = New-Object 'System.Collections.Generic.List[string]'
$checks = 0

function Check([bool]$ok, [string]$name, [string]$detail = "") {
    $script:checks++
    if ($ok) {
        if ($detail) { Write-Host ("[PASS] {0}: {1}" -f $name, $detail) }
        else { Write-Host ("[PASS] {0}" -f $name) }
    }
    else {
        $script:failures.Add($name + $(if ($detail) { " ($detail)" } else { "" })) | Out-Null
        if ($detail) { Write-Host ("[FAIL] {0}: {1}" -f $name, $detail) -ForegroundColor Red }
        else { Write-Host ("[FAIL] {0}" -f $name) -ForegroundColor Red }
    }
}

if (-not (Test-Path -LiteralPath $Dll)) {
    Write-Error "DLL not found: $Dll"
    exit 2
}
$dllPath = (Resolve-Path -LiteralPath $Dll).Path

if (-not $IlSpyCmd) { $IlSpyCmd = $env:ILSPYCMD }
if (-not $IlSpyCmd) {
    $cmd = Get-Command ilspycmd -ErrorAction SilentlyContinue
    if ($cmd) { $IlSpyCmd = $cmd.Source }
}
if (-not $IlSpyCmd -or -not (Test-Path -LiteralPath $IlSpyCmd)) {
    Write-Error "ilspycmd not found. Pass -IlSpyCmd <path>, set ILSPYCMD, or add ilspycmd to PATH."
    exit 2
}

$dllBytes = [System.IO.File]::ReadAllBytes($dllPath)
$sha256 = [System.Security.Cryptography.SHA256]::Create()
try { $hash = ($sha256.ComputeHash($dllBytes) | ForEach-Object { $_.ToString("X2") }) -join "" }
finally { $sha256.Dispose() }

Write-Host "Tushonka-Stutter-Begone release audit"
Write-Host ("DLL:    {0}" -f $dllPath)
Write-Host ("Size:   {0} bytes" -f $dllBytes.Length)
Write-Host ("SHA256: {0}" -f $hash)
Write-Host ""

$tmp = Join-Path ([System.IO.Path]::GetTempPath()) ("tsb-audit-" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $tmp | Out-Null
try {
    & $IlSpyCmd -p -o $tmp $dllPath 2>$null | Out-Null
    if ($LASTEXITCODE -ne 0) {
        Write-Error "ilspycmd failed with exit code $LASTEXITCODE"
        exit 2
    }

    $csFiles = @(Get-ChildItem -LiteralPath $tmp -Recurse -Filter *.cs)
    $text = (($csFiles | ForEach-Object { Get-Content -Raw -Encoding UTF8 -LiteralPath $_.FullName }) -join "`n")
    $lines = $text -split "`r?`n"

    # 1. Types
    $allowed = @('Plugin', 'ModRuntime', 'Patches', 'ContainersPoolRuntime', 'DynamicMapsCompat',
                 'HealthyInventoryCompat', 'LiveGearPreviewCompat', 'HudKeepAliveRuntime', 'CompatGuard',
                 'KeycardPouchCompat', 'LootRadiusCompat', 'HookRegistry', 'CompatRegistry', 'UIFixesCompat',
                 'QuestScreenOptimizationCompat', 'FieldTerminalCompat',
                 'TsbFeature', 'FoldPolicy', 'QuietFrameGate')
    $typeFiles = @($csFiles | Where-Object { $_.Name -ne 'AssemblyInfo.cs' } | ForEach-Object { $_.BaseName } | Sort-Object -Unique)
    $extraTypes = @($typeFiles | Where-Object { $allowed -notcontains $_ })
    $missingTypes = @($allowed | Where-Object { $typeFiles -notcontains $_ })
    Check ($extraTypes.Count -eq 0) "types: no unexpected types" ($(if ($extraTypes.Count) { "unexpected: " + ($extraTypes -join ", ") } else { $typeFiles -join ", " }))
    Check ($missingTypes.Count -eq 0) "types: all expected types present" ($(if ($missingTypes.Count) { "missing: " + ($missingTypes -join ", ") } else { "$($allowed.Count) types" }))

    $forbiddenTypes = @('ProfilerRuntime', 'EventLogWriter', 'class Diag', 'ProfileStatus',
                        'TelemetryBridge', 'BuildTelemetrySnapshot', 'OdtTelemetry', 'ODT-Telemetry', 'TelemetryBus', 'tsb-log',
                        'HideoutShootingRangeStatusPostfix', 'OnShootingRangeStatus',
                        'LogDiagReportOnce', 'LogLoadedPlugins', 'InitDiagnosticSimulation', 'SimulatedOwnerPrefix',
                        'LogDiagTriggers', 'DescribeForeignPatches', 'SimulateUnknownPatch', 'tsb.diag.simulation')
    $typeHits = @($forbiddenTypes | Where-Object { $text.Contains($_) })
    Check ($typeHits.Count -eq 0) "types: no profiler/diagnostic types or hooks" ($typeHits -join ", ")

    # 2. Logging / file output: only the loaded LogInfo line and the bounded compatibility warning call
    $logMatches = [regex]::Matches($text, '(?<![\w])(?:[A-Za-z_]\w*\.Log(?:Info|Warning|Error|Debug|Message|Fatal)?|(?:[A-Za-z_]\w*\.)?(?:Console|Debug|File)\.\w+|FileStream|StreamWriter)\s*\(')
    $logLines = @()
    foreach ($m in $logMatches) {
        $ln = ($text.Substring(0, $m.Index) -split "`n").Count
        $logLines += ("L{0}: {1}" -f $ln, $lines[$ln - 1].Trim())
    }
    Check ($logMatches.Count -eq 2) "logging: exactly two log/file/console calls (loaded + compatibility fallback)" ("count=$($logMatches.Count) $(if ($logLines.Count) { '| ' + ($logLines -join ' | ') })")
    $ioMatches = [regex]::Matches($text, '(?<![\w])(?:(?:[A-Za-z_]\w*\.)?(?:Console|Debug|File)\.\w+|FileStream|StreamWriter)\s*\(')
    Check ($ioMatches.Count -eq 0) "logging: no file/console/debug output" ("count=$($ioMatches.Count)")
    $infoHits = @($logLines | Where-Object { $_ -match '\.LogInfo\(' })
    $warnHits = @($logLines | Where-Object { $_ -match '\.LogWarning\(' })
    Check ($logLines.Count -eq 2 -and $infoHits.Count -eq 1 -and $warnHits.Count -eq 1) "logging: one loaded LogInfo + one compatibility LogWarning" ("info=$($infoHits.Count) warning=$($warnHits.Count)")
    Check ($text.Contains('" loaded."')) "logging: release loaded message present"
    Check ($text.Contains('"compatibility fallback: unknown Harmony owner ')) "logging: compatibility fallback warning message present"

    # 3. Config binds
    $binds = @([regex]::Matches($text, 'Config\.Bind(?:<[^>]+>)?\(\s*"([^"]+)"\s*,\s*"([^"]+)"') | ForEach-Object { $_.Groups[1].Value + "/" + $_.Groups[2].Value } | Sort-Object)
    $expectedBinds = @('Compatibility/AutoFallback', 'General/DeferredBudgetMs', 'General/Enabled', 'General/Prewarm')
    Check ((($binds -join ",") -eq ($expectedBinds -join ","))) "config: exactly the 4 binds (3 General + Compatibility/AutoFallback)" ($binds -join ", ")
    $forbiddenBinds = @($text.Contains('"Profiling"'), $text.Contains('"Diagnostic"'))
    Check (-not ($forbiddenBinds -contains $true)) "config: no Profiling or Diagnostic section bind"

    # 4. Version
    $verMatches = [regex]::Matches($text, 'PluginVersion\s*=\s*"([^"]+)"')
    $pluginVersion = if ($verMatches.Count -ge 1) { $verMatches[0].Groups[1].Value } else { "" }
    $infoMatches = [regex]::Matches($text, 'AssemblyInformationalVersion\("([^"]+)"\)')
    $infoVersion = if ($infoMatches.Count -ge 1) { $infoMatches[0].Groups[1].Value } else { "" }
    Check ($pluginVersion -ne "" -and $pluginVersion -notmatch '-(dev|diag)$') "version: release PluginVersion" "PluginVersion=$pluginVersion InformationalVersion=$infoVersion"
    Check ($infoVersion -eq $pluginVersion) "version: assembly version matches PluginVersion" "$infoVersion vs $pluginVersion"
    if ($ExpectedVersion) {
        Check ($pluginVersion -eq $ExpectedVersion) "version: matches expected $ExpectedVersion" $pluginVersion
    }

    # 5. Diagnostic phrase scan (decompiled text)
    $phrases = @('world ending', 'raid UI reset', 'corpse UI reset', 'stale corpse', 'defer:', 'keep-alive:',
                 'prewarm:', 'prebuild:', 'compat:', 'lootradius: ', 'nearby panel rebuilt', 'nearby panel closed',
                 'tsb-log', 'TelemetryBridge', 'ODT-Telemetry',
                 'timing:', 'events-', 'show enter', 'hide enter',
                 'non-raid controller', 'frame_stutter', 'jsonl',
                 'harmony shared target', 'harmony conflict report', 'keep-alive hook set',
                 'state sweep', '[Tushonka-Stutter-Begone]', 'Event log',
                 'loaded plugins', 'harmony neighbor', 'auto-fallback', 'SimulateUnknownPatch',
                 'tsb.diag.simulation', 'world start skipped')
    $phraseHits = @($phrases | Where-Object { $text.Contains($_) })
    Check ($phraseHits.Count -eq 0) "strings: no diagnostic phrases in decompiled text" ($phraseHits -join ", ")

    # 6. 'Diag' must only appear as part of System.Diagnostics
    $diagHits = @($lines | Where-Object { $_.Contains('Diag') -and -not $_.Contains('System.Diagnostics') -and -not $_.Contains('using System.Diagnostics') })
    Check ($diagHits.Count -eq 0) "strings: Diag only in System.Diagnostics references" ($(if ($diagHits.Count) { ($diagHits | Select-Object -First 3) -join " / " } else { "none" }))

    # 7. Raw binary scan (UTF-8 and UTF-16LE)
    $latin1 = [System.Text.Encoding]::GetEncoding(28591)
    $haystack = $latin1.GetString($dllBytes)
    $binaryPhrases = New-Object 'System.Collections.Generic.List[string]'
    foreach ($p in @('Event log', 'events-', 'jsonl', 'Profiling', 'Profiler', 'ProfilerRuntime', 'EventLogWriter',
                     'frame_stutter', 'profile_status', 'timing:', 'keep-alive:', 'prebuild:', 'compat:',
                     'lootradius: ', 'nearby panel rebuilt', 'nearby panel closed', 'tsb-log', 'TelemetryBridge', 'ODT-Telemetry',
                     'world ending', 'raid UI reset', 'corpse UI reset', 'defer:', 'stale corpse', 'show enter',
                     'hide enter', 'non-raid controller', 'OnShootingRangeStatus', 'harmony conflict report',
                     'harmony shared target', 'keep-alive hook set', 'state sweep', '[Tushonka-Stutter-Begone]',
                     'loaded plugins', 'harmony neighbor', 'auto-fallback', 'SimulateUnknownPatch',
                     'tsb.diag.simulation', 'world start skipped')) {
        $binaryPhrases.Add($p)
    }
    if ($pluginVersion) {
        $binaryPhrases.Add($pluginVersion + '-dev')
        $binaryPhrases.Add($pluginVersion + '-diag')
    }
    $binHits = New-Object 'System.Collections.Generic.List[string]'
    foreach ($p in $binaryPhrases) {
        $u8 = $latin1.GetString([System.Text.Encoding]::UTF8.GetBytes($p))
        $u16 = $latin1.GetString([System.Text.Encoding]::Unicode.GetBytes($p))
        if ($haystack.IndexOf($u8, [System.StringComparison]::Ordinal) -ge 0 -or
            $haystack.IndexOf($u16, [System.StringComparison]::Ordinal) -ge 0) {
            $binHits.Add($p) | Out-Null
        }
    }
    Check ($binHits.Count -eq 0) "binary: no diagnostic/profiling strings (UTF-8 + UTF-16LE)" ($binHits -join ", ")
}
finally {
    if ($KeepTemp) { Write-Host "Temp decompile kept at $tmp" }
    elseif (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue }
}

Write-Host ""
if ($failures.Count -eq 0) {
    Write-Host ("RESULT: PASS ({0} checks)  size={1} sha256={2}" -f $checks, $dllBytes.Length, $hash) -ForegroundColor Green
    exit 0
}
else {
    Write-Host ("RESULT: FAIL ({0} of {1} checks failed)" -f $failures.Count, $checks) -ForegroundColor Red
    foreach ($f in $failures) { Write-Host ("  - " + $f) }
    exit 1
}
