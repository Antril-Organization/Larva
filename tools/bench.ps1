<#
.SYNOPSIS
    Measures how long each phase of `larva build` takes on a large program, and compares it with a baseline.

.DESCRIPTION
    Generates a large Antril program (classes in chains of three with virtual methods, loops, calls and fields, plus
    top-level functions: the shape of Antril's frontend speed test), builds it with `larva build --timings` several times
    and keeps each phase's best time (the machine's noise is large next to one run).

    Times taken on different machines, or on one machine under different loads, cannot be compared as they are. So the
    script also times a fixed piece of .NET work (strings, a dictionary, a sort: what a compiler spends its time on) and
    compares each phase relative to it: a phase is slower when its time divided by the calibration's grew, not when the
    runner was slower.

    -Out writes the measures as JSON. -Baseline compares them with an earlier file: a phase whose relative time grew past
    -Tolerance (and by more than -MinMs) is a regression, and the exit code is 1. The comparison is also written as a
    Markdown table to $env:GITHUB_STEP_SUMMARY when it is set.

    larva runs with its own LARVA_CONFIG and LARVA_DATA under <temp>/larva-bench (unless they are set), so the machine's
    settings and caches are not read or written.

.EXAMPLE
    tools/bench.ps1 -Larva Larva.Cli/bin/Debug/net10.0/larva.exe -Out bench.json
.EXAMPLE
    tools/bench.ps1 -Larva Larva.Cli/bin/Debug/net10.0/larva.exe -Out bench.json -Baseline last/bench.json
#>
param(
    # The larva executable (or larva.dll, run with dotnet).
    [Parameter(Mandatory = $true)][string]$Larva,
    [string]$Out,
    [string]$Baseline,
    # Files of the program: 50 classes of 8 methods each, about 3,900 lines per file.
    [int]$Files = 20,
    [int]$Runs = 5,
    # How much slower, relative to the calibration, a phase may get before it is a regression.
    [double]$Tolerance = 1.4,
    # Phases shorter than this (in the baseline) and growths smaller than this are not compared: their noise is too large.
    [int]$MinMs = 100
)
$ErrorActionPreference = 'Stop'

$root = Join-Path ([IO.Path]::GetTempPath()) 'larva-bench'
$project = Join-Path $root 'program'
Remove-Item -Recurse -Force $project -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $project | Out-Null
if (-not $env:LARVA_CONFIG) { $env:LARVA_CONFIG = Join-Path $root 'config.json' }
if (-not $env:LARVA_DATA) { $env:LARVA_DATA = Join-Path $root 'data' }

# ── The program ──
$lines = 0
for ($f = 0; $f -lt $Files; $f++) {
    $text = New-Object System.Text.StringBuilder
    [void]$text.Append("into namespace Big.N$f`n{`n")
    for ($c = 0; $c -lt 50; $c++) {
        $isRoot = $c % 3 -eq 0
        $base = if ($isRoot) { '' } else { " : C$($c - 1)" }
        [void]$text.Append("    public $(if ($isRoot) { 'base class' } else { 'class' }) C$c$base`n    {`n        public:`n")
        [void]$text.Append("            i32 value$c = $c;`n")
        if ($isRoot) { [void]$text.Append("            Area() : i32;`n") }
        else { [void]$text.Append("            override Area() : i32 => value$c * 2;`n") }
        for ($m = 0; $m -lt 8; $m++) {
            [void]$text.Append("            M$m(i32 x) : i32`n            {`n")
            [void]$text.Append("                i32 acc = value$c;`n")
            [void]$text.Append("                loop (i32 k = 0; k < x; k++)`n                {`n")
            [void]$text.Append("                    if (k % 3 == 0)`n                        continue;`n")
            [void]$text.Append("                    acc += k * $($m + 1) + Area();`n")
            [void]$text.Append("                }`n")
            [void]$text.Append("                return acc > 1000 ? 1000 : acc + Helper$f(x, $m);`n            }`n")
        }
        [void]$text.Append("    }`n")
    }
    [void]$text.Append("    Helper$f(i32 a, i32 b) : i32`n    {`n        i32 s = 0;`n        loop (i32 i = 0..a)`n            s += i * b;`n        return s;`n    }`n")
    [void]$text.Append("}`n")
    $source = $text.ToString()
    $lines += ($source.ToCharArray() | Where-Object { $_ -eq "`n" }).Count
    [IO.File]::WriteAllText((Join-Path $project "big$f.ant"), $source)
}
[IO.File]::WriteAllText((Join-Path $project 'main.ant'), "into namespace Big`n{`n    Main() : i32 => new N0.C1().M0(10) > 0 ? 0 : 1;`n}`n")
$lines += 4

# ── The calibration: fixed .NET work, timed in this process ──
Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
public static class LarvaBenchCalibration
{
    public static double Run()
    {
        var watch = Stopwatch.StartNew();
        var map = new Dictionary<string, int>();
        var names = new List<string>();
        var text = new StringBuilder();
        for (int i = 0; i < 300000; i++)
        {
            string name = "name" + (i * 7919 % 300007).ToString("x");
            map[name] = i;
            names.Add(name);
            if (i % 16 == 0) text.Append(name).Append(';');
        }
        names.Sort(StringComparer.Ordinal);
        long sum = 0;
        foreach (string name in names) sum += map[name];
        sum += text.ToString().Split(';').Length;
        if (sum == 42) Console.WriteLine(sum);
        return watch.Elapsed.TotalMilliseconds;
    }
}
'@

function Invoke-Larva([string[]]$arguments) {
    if ($Larva -like '*.dll') { $output = & dotnet $Larva @arguments 2>&1 } else { $output = & $Larva @arguments 2>&1 }
    $code = $LASTEXITCODE
    $text = ($output | ForEach-Object { "$_" }) -join "`n"
    if ($code -ne 0) { throw "larva $($arguments -join ' ') failed ($code):`n$text" }
    return $text
}

$exe = Join-Path $root ('bench' + $(if ($env:OS -eq 'Windows_NT') { '.exe' } else { '' }))
$sources = @(Get-ChildItem $project -Filter *.ant | ForEach-Object FullName)
# Once before measuring: the core library is compiled and cached on the first build.
Invoke-Larva (@('build') + $sources + @('--release', '-o', $exe)) | Out-Null

$best = [ordered]@{}
$calibration = [double]::MaxValue
for ($run = 0; $run -lt $Runs; $run++) {
    # Several at each build: one is short enough for the machine's noise to fall on all of them, and a calibration that came
    # out slow makes every later measure look slower.
    for ($c = 0; $c -lt 5; $c++) { $calibration = [Math]::Min($calibration, [LarvaBenchCalibration]::Run()) }
    $text = Invoke-Larva (@('build') + $sources + @('--release', '-o', $exe, '--timings'))
    $line = ($text -split "`n" | Where-Object { $_ -like 'timings: *' } | Select-Object -Last 1)
    if (-not $line) { throw "larva build printed no timings:`n$text" }
    foreach ($match in [regex]::Matches($line.Substring(9), '\s*(?:total|([^,;]+?)) (\d+) ms')) {
        $phase = if ($match.Groups[1].Success) { $match.Groups[1].Value.Trim() } else { 'total' }
        $ms = [double]$match.Groups[2].Value
        if (-not $best.Contains($phase) -or $ms -lt $best[$phase]) { $best[$phase] = $ms }
    }
}

$result = [ordered]@{
    os = $(if ($env:OS -eq 'Windows_NT') { 'windows' } elseif ($IsMacOS) { 'macos' } else { 'linux' })
    lines = $lines
    runs = $Runs
    calibration = [Math]::Round($calibration, 1)
    phases = $best
}
Write-Host ("{0:N0} lines, best of {1} builds; calibration {2:N0} ms" -f $lines, $Runs, $calibration)
foreach ($phase in $best.Keys) { Write-Host ("  {0,-34} {1,8:N0} ms" -f $phase, $best[$phase]) }
if ($Out) {
    New-Item -ItemType Directory -Force (Split-Path ([IO.Path]::GetFullPath($Out)) -Parent) | Out-Null
    $result | ConvertTo-Json -Depth 4 | Set-Content $Out -Encoding utf8
}

# ── The comparison ──
if (-not $Baseline) { exit 0 }
if (-not (Test-Path $Baseline)) { Write-Host "no baseline at ${Baseline}: nothing to compare with"; exit 0 }
$before = Get-Content $Baseline -Raw | ConvertFrom-Json
if ($before.lines -ne $lines) { Write-Host "the baseline measured a program of $($before.lines) lines, not ${lines}: not compared"; exit 0 }
$scale = $calibration / [double]$before.calibration
$rows = @()
$regressions = @()
foreach ($phase in $best.Keys) {
    $old = $before.phases.$phase
    if ($null -eq $old) { continue }
    $old = [double]$old
    $expected = $old * $scale # the baseline's time on this machine as it ran now
    $ratio = if ($expected -gt 0) { $best[$phase] / $expected } else { 1 }
    $compared = $old -ge $MinMs
    $slower = $compared -and $ratio -gt $Tolerance -and ($best[$phase] - $expected) -gt $MinMs
    if ($slower) { $regressions += $phase }
    $rows += [pscustomobject]@{ Phase = $phase; Before = $old; Now = $best[$phase]; Ratio = $ratio; Compared = $compared; Slower = $slower }
}
Write-Host ("against the baseline (calibration {0:N0} ms then, {1:N0} ms now: x{2:N2}):" -f $before.calibration, $calibration, $scale)
foreach ($row in $rows) {
    $mark = if ($row.Slower) { 'SLOWER' } elseif (-not $row.Compared) { '(short)' } else { '' }
    Write-Host ("  {0,-34} {1,8:N0} -> {2,8:N0} ms  x{3:N2} {4}" -f $row.Phase, $row.Before, $row.Now, $row.Ratio, $mark)
}
if ($env:GITHUB_STEP_SUMMARY) {
    $md = @("### Build phases, against the last measure of prod", '',
        "$('{0:N0}' -f $lines) lines, best of $Runs builds. Times relative to a fixed calibration (x$('{0:N2}' -f $scale) this runner against the baseline's); a phase is slower past x$Tolerance.", '',
        '| Phase | Before (ms) | Now (ms) | Relative | |', '|---|---:|---:|---:|---|')
    foreach ($row in $rows) {
        $mark = if ($row.Slower) { 'slower' } elseif (-not $row.Compared) { 'too short to compare' } else { '' }
        $md += "| $($row.Phase) | $('{0:N0}' -f $row.Before) | $('{0:N0}' -f $row.Now) | x$('{0:N2}' -f $row.Ratio) | $mark |"
    }
    $md -join "`n" | Add-Content $env:GITHUB_STEP_SUMMARY -Encoding utf8
}
if ($regressions) { Write-Host "slower than the baseline: $($regressions -join ', ')"; exit 1 }
exit 0
