<#
.SYNOPSIS
    Runs one test project in several processes at once, the tests spread so the shards end together.

.DESCRIPTION
    The Larva and Antril test assemblies run one test at a time (the native runtime and Console.Out are process-global), so
    one process uses one core. Separate processes have none of that sharing: this script builds the project once, lists its
    tests, gives each shard a share of them (longest first, by the durations the last run measured; evenly the first time)
    and runs the shards side by side, each with its own LARVA_CONFIG (LARVA_TEST_SHARD) and its own LARVA_DATA folder, kept
    between runs so the runtimes it caches are compiled once per shard.

    The durations are kept in <temp>/larva-tests/timings-<project>.json. The exit code is 0 when every shard passed.

.EXAMPLE
    tools/test-sharded.ps1 ../Antril/tests/Antril.Tests -Shards 6
.EXAMPLE
    tools/test-sharded.ps1 tests/Larva.Tests -Shards 4 -Configuration Debug
#>
param(
    [Parameter(Mandatory = $true)][string]$Project,
    [int]$Shards = 6,
    [string]$Configuration = 'Debug',
    [switch]$NoBuild,
    # Where the shards' reports and output go (default: <temp>/larva-tests/results-<project>).
    [string]$Results,
    # The file of the durations measured (default: <temp>/larva-tests/timings-<project>.json): CI keeps it between runs.
    [string]$Timings
)
$ErrorActionPreference = 'Stop'

$projectDir = (Resolve-Path $Project).Path
$name = Split-Path $projectDir -Leaf
$exe = [IO.Path]::Combine($projectDir, 'bin', $Configuration, 'net10.0', $(if ($env:OS -eq 'Windows_NT') { "$name.exe" } else { $name }))

if (-not $NoBuild) {
    Write-Host "build: $name ($Configuration)"
    & dotnet build $projectDir -c $Configuration -v quiet -nologo | Out-Null
    if ($LASTEXITCODE -ne 0) { & dotnet build $projectDir -c $Configuration -nologo; exit 1 }
}

# Every test method, by its full name (Namespace.Class.Method); a theory's cases (`Method(x: 1)`) run with their method.
$tests = @(& $exe --list-tests | ForEach-Object { ($_.Trim() -replace '\(.*$', '') } | Where-Object { $_ -match '^[\w.]+\.[\w]+$' } | Sort-Object -Unique)
if ($tests.Count -eq 0) { Write-Error "no tests listed by $exe"; exit 1 }

$root = Join-Path ([IO.Path]::GetTempPath()) 'larva-tests'
New-Item -ItemType Directory -Force $root | Out-Null
$timingsFile = if ($Timings) { $Timings } else { Join-Path $root "timings-$name.json" }
$measured = @{}
if (Test-Path $timingsFile) {
    (Get-Content $timingsFile -Raw | ConvertFrom-Json).PSObject.Properties | ForEach-Object { $measured[$_.Name] = [double]$_.Value }
}
# A test never measured counts as the median of the measured ones (10 s before any measure).
$known = @($measured.Values | Sort-Object)
$default = if ($known.Count -gt 0) { $known[[int]($known.Count / 2)] } else { 10.0 }

# Longest first, each to the shard with the least time so far.
$Shards = [Math]::Max(1, [Math]::Min($Shards, $tests.Count))
$loads = New-Object double[] $Shards
$assigned = @(for ($i = 0; $i -lt $Shards; $i++) { , (New-Object System.Collections.Generic.List[string]) })
foreach ($test in ($tests | Sort-Object { if ($measured.ContainsKey($_)) { -$measured[$_] } else { -$default } })) {
    $least = 0
    for ($i = 1; $i -lt $Shards; $i++) { if ($loads[$i] -lt $loads[$least]) { $least = $i } }
    $assigned[$least].Add($test)
    $loads[$least] += $(if ($measured.ContainsKey($test)) { $measured[$test] } else { $default })
}

$results = if ($Results) { $Results } else { Join-Path $root "results-$name" }
if (Test-Path $results) { Remove-Item -Recurse -Force $results }
New-Item -ItemType Directory -Force $results | Out-Null

Write-Host ("{0} tests in {1} shards (expected {2:N0} s each, at most)" -f $tests.Count, $Shards, ($loads | Measure-Object -Maximum).Maximum)
$started = Get-Date
$processes = for ($i = 0; $i -lt $Shards; $i++) {
    $data = Join-Path $root "data-shard$i"
    New-Item -ItemType Directory -Force $data | Out-Null
    $arguments = @('--results-directory', $results, '--report-xunit-junit', '--report-xunit-junit-filename', "shard$i.xml", '--progress', 'off')
    foreach ($test in $assigned[$i]) { $arguments += @('--filter-method', $test) }
    $env:LARVA_TEST_SHARD = "$i"
    $env:LARVA_DATA = $data
    $process = Start-Process -FilePath $exe -ArgumentList $arguments -NoNewWindow -PassThru `
        -RedirectStandardOutput (Join-Path $results "shard$i.out.txt") -RedirectStandardError (Join-Path $results "shard$i.err.txt")
    $null = $process.Handle # kept, so ExitCode is there once it ends
    $process
}
Remove-Item Env:LARVA_TEST_SHARD, Env:LARVA_DATA -ErrorAction SilentlyContinue
$processes | Wait-Process

# What each test took and whether it passed, from the shards' JUnit reports.
$failed = New-Object System.Collections.Generic.List[string]
$passed = 0; $skipped = 0
for ($i = 0; $i -lt $Shards; $i++) {
    $report = Join-Path $results "shard$i.xml"
    if (-not (Test-Path $report)) {
        $failed.Add("shard $i wrote no report (exit $($processes[$i].ExitCode)); see $(Join-Path $results "shard$i.out.txt")")
        continue
    }
    foreach ($case in ([xml](Get-Content $report -Raw)).SelectNodes('//testcase')) {
        $full = if ($case.name -like "$($case.classname).*") { $case.name } else { "$($case.classname).$($case.name)" }
        $full = $full -replace '\(.*$', ''
        $measured[$full] = [double]$case.time
        if ($case.SelectSingleNode('failure|error')) { $failed.Add($full) }
        elseif ($case.SelectSingleNode('skipped')) { $skipped++ }
        else { $passed++ }
    }
}
New-Item -ItemType Directory -Force (Split-Path $timingsFile -Parent) | Out-Null
$measured | ConvertTo-Json | Set-Content $timingsFile -Encoding utf8

# A test that failed beside the other shards runs again alone: one that measures speed (lines per second, a margin in
# milliseconds) can fail only because the machine was busy. It passes then, and is named as sensitive to load; one that
# fails alone too is a failure.
$alone = New-Object System.Collections.Generic.List[string]
$methods = @($failed | Where-Object { $_ -notlike 'shard * wrote no report*' } | Sort-Object -Unique)
$lost = @($failed | Where-Object { $_ -like 'shard * wrote no report*' })
$failed = New-Object System.Collections.Generic.List[string]
foreach ($f in $lost) { $failed.Add($f) }
$k = 0
foreach ($test in $methods) {
    # Twice at most: a check of speed close to its limit (498,412 lines/s against 500,000 on a CI runner) can miss once more.
    $ok = $false
    for ($attempt = 0; $attempt -lt 2 -and -not $ok; $attempt++) {
        $report = "again$k.xml"
        $env:LARVA_DATA = Join-Path $root 'data-shard0'
        $null = Start-Process -FilePath $exe -ArgumentList @('--results-directory', $results, '--report-xunit-junit', '--report-xunit-junit-filename', $report,
            '--progress', 'off', '--filter-method', $test) -NoNewWindow -PassThru -Wait `
            -RedirectStandardOutput (Join-Path $results "again$k.out.txt") -RedirectStandardError (Join-Path $results "again$k.err.txt")
        Remove-Item Env:LARVA_DATA -ErrorAction SilentlyContinue
        $path = Join-Path $results $report
        $ok = (Test-Path $path) -and -not ([xml](Get-Content $path -Raw)).SelectSingleNode('//testcase[failure or error]')
        $k++
    }
    if ($ok) { $alone.Add($test); $passed++ } else { $failed.Add($test) }
}

$elapsed = (Get-Date) - $started
Write-Host ("{0}: {1} passed, {2} failed, {3} skipped in {4:mm\:ss} (reports in {5})" -f $name, $passed, $failed.Count, $skipped, $elapsed, $results)
foreach ($f in $alone) { Write-Host "  passed when run alone (it failed beside the other shards): $f" }
foreach ($f in $failed) { Write-Host "  failed: $f" }
if ($failed.Count -gt 0) { exit 1 }
exit 0
