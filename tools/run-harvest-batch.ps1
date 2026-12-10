# run-harvest-batch.ps1 - process supervision for the batch engine
#
# Phase 4 of the hardening work. The engine (HarvestBatch) harvests a chunk of
# drawings in one accoreconsole session, each opened as a side database, and isolates
# every drawing's failure itself. What it cannot do is survive its own death - an access
# violation, a stack overflow, or a drawing that never returns. That is this script's job:
#
#   * one process per chunk, not per drawing          -> the startup cost is paid once
#   * up to AEC_HARVEST_PARALLEL chunks at once        -> wall time follows cores, not just I/O
#   * a wall-clock timeout, then the tree is killed    -> a hung drawing cannot stall a batch
#   * the in-flight drawing is marked .fail            -> never .ok, never silently skipped
#   * drawings that already reported are never re-run  -> resume is cheap
#   * anything left unreported after a normal exit is marked .fail, not retried forever
#
# Concurrency is why the chunk id below exists: the engine has always written one
# _current.txt marker and one _batch.json summary per process. Two chunks writing those
# names would overwrite each other's blame marker and summary, so each child now gets
# AEC_HARVEST_CHUNK_ID and writes _current-<id>.txt / _batch-<id>.json instead. This
# supervisor writes the combined _batch.json once every chunk has finished.
#
# RunPipeline.bat remains the supervisor of the run (flags, manifest, merge, exit code);
# this is the process supervisor for the engine. Every verdict it writes is a .fail: only
# the plugin writes .ok, and only after the row file has been published.
#
# Usage:
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools\run-harvest-batch.ps1 `
#       -Root . -Manifest Output\manifest.txt -Script Scripts\HarvestBatch.scr `
#       -Console "C:\...\accoreconsole.exe" [-TimeoutSeconds 300] [-ChunkSize 50] [-Parallel 1]
#
# Exit codes: 0 = every drawing reported .ok, 2 = at least one failed, 1 = nothing could run.

[CmdletBinding()]
param(
    [string] $Root,
    [string] $Manifest,
    [string] $Script,
    [string] $Console,
    [int] $TimeoutSeconds = 300,
    [int] $ChunkSize = 50,
    [int] $Parallel = 0
)

$ErrorActionPreference = 'Stop'

if (-not $Root) { $Root = Split-Path -Parent $PSScriptRoot }
$Root = [System.IO.Path]::GetFullPath($Root)

if ($TimeoutSeconds -lt 0) {
    Write-Host "[FATAL] TimeoutSeconds must be >= 0 (got $TimeoutSeconds)."
    exit 1
}
if ($ChunkSize -lt 1) {
    Write-Host "[FATAL] ChunkSize must be >= 1 (got $ChunkSize)."
    exit 1
}
if ($Parallel -lt 0) {
    Write-Host "[FATAL] Parallel must be >= 0 (got $Parallel)."
    exit 1
}

$outputDir = Join-Path $Root 'Output'
$rowsDir   = Join-Path $outputDir '_rows'
$statusDir = Join-Path $outputDir '_status'
$logsDir   = Join-Path $Root 'Logs'
$summary   = Join-Path $statusDir '_batch.json'

# The output contract this supervisor is willing to trust, in step with
# HarvestSchema.Version (AEC_Batch_Data_Haravester.Core\Core\HarvestSchema.cs).
# tools\test-coverage.ps1 and CI fail if the two drift apart.
$SchemaVersion = 5

if (-not $Manifest) { $Manifest = Join-Path $outputDir 'manifest.txt' }
if (-not $Script)   { $Script   = Join-Path $Root 'Scripts\HarvestBatch.scr' }

foreach ($path in @($Manifest, $Script)) {
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
        Write-Host "[FATAL] Missing: $path"
        exit 1
    }
}
if (-not $Console) {
    $Console = 'C:\Program Files\Autodesk\AutoCAD 2026\accoreconsole.exe'
}
if (-not (Test-Path -LiteralPath $Console -PathType Leaf)) {
    Write-Host "[FATAL] accoreconsole.exe not found at $Console"
    exit 1
}

foreach ($dir in @($outputDir, $rowsDir, $statusDir, $logsDir)) {
    if (-not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
}

# Exclusive per-root run lock: two overlapping invocations against one root would delete
# each other's markers and overwrite chunk-001.txt. An OS file handle is released by
# Windows immediately if the supervisor itself is killed.
$lockPath = Join-Path $outputDir '.run.lock'
$runLock = $null
try {
    $runLock = [System.IO.File]::Open(
        $lockPath,
        [System.IO.FileMode]::OpenOrCreate,
        [System.IO.FileAccess]::ReadWrite,
        [System.IO.FileShare]::None)
    $pidBytes = [System.Text.Encoding]::ASCII.GetBytes("$PID`r`n")
    $runLock.SetLength(0)
    $runLock.Write($pidBytes, 0, $pidBytes.Length)
    $runLock.Flush()
}
catch [System.IO.IOException] {
    Write-Host "[FATAL] Another harvest run is already active for '$Root' ($lockPath is locked)."
    exit 1
}

try {

# ------------------------------------------------------------------ concurrency
# Parallel chunks are opt-in. Each Core Console instance is a full AutoCAD process, so
# the useful range is small and bounded; -Parallel wins over the environment when given.
if ($Parallel -eq 0) {
    $Parallel = 1
    $configured = $env:AEC_HARVEST_PARALLEL
    if ($configured) {
        $parsed = 0
        if ([int]::TryParse($configured.Trim(), [ref]$parsed) -and $parsed -gt 0) {
            $Parallel = $parsed
        }
        else {
            Write-Host "[WARN] AEC_HARVEST_PARALLEL='$configured' is not a positive integer; using 1."
        }
    }
}
if ($Parallel -gt 16) {
    Write-Host "[WARN] AEC_HARVEST_PARALLEL=$Parallel exceeds the cap of 16; using 16."
    $Parallel = 16
}

$utf8NoBom = New-Object System.Text.UTF8Encoding($false)

# A marker or per-chunk summary left by an earlier run names a drawing this run has not
# started. The ids restart at 001, so a stale file is indistinguishable from a fresh one;
# remove them before the first chunk rather than let a timeout read someone else's blame.
if (Test-Path -LiteralPath $statusDir -PathType Container) {
    Get-ChildItem -LiteralPath $statusDir -Filter '_current*.txt' -File -ErrorAction SilentlyContinue |
        ForEach-Object { Remove-Item -LiteralPath $_.FullName -Force -ErrorAction SilentlyContinue }
    Get-ChildItem -LiteralPath $statusDir -Filter '_batch-*.json' -File -ErrorAction SilentlyContinue |
        ForEach-Object { Remove-Item -LiteralPath $_.FullName -Force -ErrorAction SilentlyContinue }
}
if (Test-Path -LiteralPath $summary) {
    Remove-Item -LiteralPath $summary -Force -ErrorAction SilentlyContinue
}

# ------------------------------------------------------------------ helpers
function Move-FileForce([string] $source, [string] $destination) {
    if ([System.IO.File]::Exists($destination)) {
        [System.IO.File]::Replace($source, $destination, [NullString]::Value)
    }
    else {
        [System.IO.File]::Move($source, $destination)
    }
}

function Write-TextAtomic([string] $path, [string] $content) {
    $temp = $path + '.' + [guid]::NewGuid().ToString('N').Substring(0, 8) + '.tmp'
    try {
        [System.IO.File]::WriteAllText($temp, $content, $utf8NoBom)
        Move-FileForce $temp $path
    }
    finally {
        if ([System.IO.File]::Exists($temp)) {
            Remove-Item -LiteralPath $temp -Force -ErrorAction SilentlyContinue
        }
    }
}

function Write-TextBestEffort([string] $path, [string] $content) {
    try {
        Write-TextAtomic $path $content
        return $true
    }
    catch {
        return $false
    }
}

function ConvertTo-JsonString([string] $value) {
    if ($null -eq $value) { return '' }
    $sb = New-Object System.Text.StringBuilder($value.Length + 8)
    foreach ($c in $value.ToCharArray()) {
        $code = [int]$c
        switch ($code) {
            34 { [void]$sb.Append('\"'); break }
            92 { [void]$sb.Append('\\'); break }
            8  { [void]$sb.Append('\b'); break }
            12 { [void]$sb.Append('\f'); break }
            10 { [void]$sb.Append('\n'); break }
            13 { [void]$sb.Append('\r'); break }
            9  { [void]$sb.Append('\t'); break }
            default {
                if ($code -lt 32) {
                    [void]$sb.Append('\u' + $code.ToString('x4', [System.Globalization.CultureInfo]::InvariantCulture))
                } else {
                    [void]$sb.Append($c)
                }
            }
        }
    }
    return $sb.ToString()
}

# ------------------------------------------------------------------ manifest
function Test-ValidHarvestKey([string] $key) {
    if ([string]::IsNullOrWhiteSpace($key)) { return $false }
    if ($key.Length -gt 120) { return $false }
    if ($key -eq '.' -or $key -eq '..') { return $false }
    if ($key.EndsWith('.') -or $key.EndsWith(' ')) { return $false }
    if ($key -match '[\\/:*?"<>|\x00-\x1F]') { return $false }

    $dot = $key.IndexOf('.')
    $baseName = if ($dot -lt 0) { $key } else { $key.Substring(0, $dot) }
    $reserved = @('CON','PRN','AUX','NUL','COM1','COM2','COM3','COM4','COM5','COM6','COM7','COM8','COM9',
                  'LPT1','LPT2','LPT3','LPT4','LPT5','LPT6','LPT7','LPT8','LPT9')
    if ($reserved -contains $baseName.ToUpperInvariant()) { return $false }
    return $true
}

function Read-Entries([string] $path) {
    $entries = New-Object System.Collections.ArrayList
    $seenKeys = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    $seenPaths = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    $lineNumber = 0

    foreach ($line in [System.IO.File]::ReadAllLines($path)) {
        $lineNumber++
        if ($line.Length -gt 0 -and $line[0] -eq [char]0xFEFF) { $line = $line.Substring(1) }
        $text = $line.Trim()
        if ($text.Length -eq 0 -or $text.StartsWith('#', [System.StringComparison]::Ordinal)) { continue }

        $parts = $text -split '\|', 2
        if ($parts.Count -ne 2 -or $parts[0].Trim().Length -eq 0 -or $parts[1].Trim().Length -eq 0) {
            throw "manifest line $lineNumber is not 'key|path': $line"
        }

        $key = $parts[0].Trim()
        $dwgPath = $parts[1].Trim()

        # The key becomes <key>.csv, <key>.ok and <key>.fail. Anything that is not a
        # single path component would write outside _status, so refuse the whole manifest
        # rather than create files nobody will look for.
        if (-not (Test-ValidHarvestKey $key)) {
            throw "manifest key is not usable as a file name: '$key'"
        }

        if (-not $seenKeys.Add($key)) {
            throw "manifest line $lineNumber repeats the key: '$key'"
        }

        $normPath = $dwgPath
        try { $normPath = [System.IO.Path]::GetFullPath($dwgPath) } catch { }
        if (-not $seenPaths.Add($normPath)) {
            throw "manifest line $lineNumber repeats the drawing path: '$dwgPath'"
        }

        [void]$entries.Add([pscustomobject]@{ Key = $key; Path = $dwgPath })
    }
    return $entries
}

try {
    $entries = @(Read-Entries $Manifest)
}
catch {
    Write-Host "[FATAL] $($_.Exception.Message)"
    exit 1
}

if ($entries.Count -eq 0) {
    Write-Host '[WARN] The manifest is empty - nothing to harvest.'
    exit 0
}

# ------------------------------------------------------------------ verdicts
function Test-Reported([string] $key) {
    # A drawing has reported exactly when the plugin wrote .ok or .fail. A row file with
    # no verdict is not a result: the status file is the contract.
    return (Test-Path -LiteralPath (Join-Path $statusDir ($key + '.ok')) -PathType Leaf) -or
           (Test-Path -LiteralPath (Join-Path $statusDir ($key + '.fail')) -PathType Leaf)
}

function Read-Verdict([string] $key, [string] $extension) {
    $path = Join-Path $statusDir ($key + $extension)
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { return $null }
    try { return ([System.IO.File]::ReadAllText($path) | ConvertFrom-Json) } catch { return $null }
}

function Test-Complete([string] $key) {
    # Both files are part of one drawing's output: entity rows, attribute rows, and the
    # verdict. A resume must not treat a drawing from before Phase 5, a kill between
    # the two publishes, or a drawing with a coexisting .fail as finished.
    if (Test-Path -LiteralPath (Join-Path $statusDir ($key + '.fail')) -PathType Leaf) { return $false }
    if (-not (Test-Path -LiteralPath (Join-Path $rowsDir ($key + '.csv')) -PathType Leaf)) { return $false }
    if (-not (Test-Path -LiteralPath (Join-Path $rowsDir ($key + '.attributes.csv')) -PathType Leaf)) { return $false }

    # The verdict must also come from this schema. An .ok written by an older engine
    # describes a different CSV, and merging it would put two extraction rules in one
    # file with nothing to say which row came from which.
    $verdict = Read-Verdict $key '.ok'
    return ($null -ne $verdict) -and ([int]$verdict.schema -eq $SchemaVersion)
}

function Write-Fail([string] $key, [string] $drawing, [string] $message, [string] $detail) {
    # Same shape as the plugin's status file, because the supervisor and any later reader
    # must not care which side wrote it.
    $payload = '{"ok":false,"schema":' + $SchemaVersion +
               ',"tool":"supervisor","drawing":"' + (ConvertTo-JsonString $drawing) +
               '","rows":0,"attrs":0,"skipped":0,"unsupported":{},"unsupportedTotal":0,"ms":0,"message":"' +
               (ConvertTo-JsonString $message) + '"}'

    # A .fail must never sit beside a stale .ok or .rows, whatever left it there.
    foreach ($staleExt in @('.ok', '.rows')) {
        $stale = Join-Path $statusDir ($key + $staleExt)
        if (Test-Path -LiteralPath $stale) {
            Remove-Item -LiteralPath $stale -Force -ErrorAction SilentlyContinue
        }
    }

    $null = Write-TextBestEffort (Join-Path $statusDir ($key + '.fail')) $payload
    if ($detail) {
        $null = Write-TextBestEffort (Join-Path $statusDir ($key + '.error.txt')) $detail
    }

    Write-Host "  FAIL  - $message"
}

function Get-EngineStats([string] $summaryPath) {
    if (-not (Test-Path -LiteralPath $summaryPath -PathType Leaf)) { return [pscustomobject]@{ Drawings = 0; EngineMs = 0 } }
    try {
        $data = Get-Content -LiteralPath $summaryPath -Raw | ConvertFrom-Json
    }
    catch {
        return [pscustomobject]@{ Drawings = 0; EngineMs = 0 }
    }
    return [pscustomobject]@{ Drawings = [int]$data.drawings; EngineMs = [int]$data.engineMs }
}

# ------------------------------------------------------------------ chunk process
function Start-ChunkProcess([string] $id, [int] $number, [object[]] $chunk,
    [string] $chunkFile, [string] $log) {
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $Console
    $psi.Arguments = '/s "' + $Script + '" /l en-US'
    $psi.UseShellExecute = $false
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.CreateNoWindow = $true

    # Start-Process cannot set a per-process environment in Windows PowerShell 5.1, and
    # two chunks must not share one manifest, one blame marker or one summary file.
    $psi.EnvironmentVariables['AEC_HARVEST_BATCH'] = $chunkFile
    $psi.EnvironmentVariables['AEC_HARVEST_CHUNK_ID'] = $id

    # The engine resolves where to write from the environment, so a relocated -Root has to
    # cross the process boundary. RunPipeline.bat exported these for the root it owns; a
    # direct call to this script with -Root had no such export, and every drawing landed in
    # the plug-in's bin\...\Output while the supervisor waited for files that never came.
    $psi.EnvironmentVariables['AEC_HARVEST_ROOT'] = $Root
    $psi.EnvironmentVariables['AEC_HARVEST_OUTPUT'] = $outputDir

    $process = New-Object System.Diagnostics.Process
    $process.StartInfo = $psi
    [void]$process.Start()

    # EOF is what tells Core Console to leave its input loop.
    $process.StandardInput.Close()

    # Copy the pipes as bytes, not decoded text: Core Console writes UTF-16LE on a
    # redirected handle, and the log on disk should stay exactly what it wrote.
    $logStream = [System.IO.File]::Create($log)
    $errorStream = [System.IO.File]::Create($log + '.err')

    return [pscustomobject]@{
        Id          = $id
        Number      = $number
        Chunk       = $chunk
        ChunkFile   = $chunkFile
        Process     = $process
        StdOut      = $process.StandardOutput.BaseStream.CopyToAsync($logStream)
        StdErr      = $process.StandardError.BaseStream.CopyToAsync($errorStream)
        LogStream   = $logStream
        ErrorStream = $errorStream
        Log         = $log
        Started     = Get-Date
        TimedOut    = $false
        KillRunner  = $null
    }
}

function Save-ChunkLog($slot) {
    # Wait for both pipes to hit EOF, then close the files. A failure here is cosmetic:
    # the status files, not the log, decide the run.
    $tasks = [System.Threading.Tasks.Task[]]@($slot.StdOut, $slot.StdErr)
    $drained = $false
    try { $drained = [System.Threading.Tasks.Task]::WaitAll($tasks, 15000) } catch { }

    if ($drained) {
        foreach ($stream in @($slot.LogStream, $slot.ErrorStream)) {
            try { $stream.Dispose() } catch { }
        }
    }
    else {
        foreach ($stream in @($slot.LogStream, $slot.ErrorStream)) {
            try { $stream.Flush() } catch { }
            try { $stream.Dispose() } catch { }
        }
    }

    if ((Test-Path -LiteralPath $slot.Log -PathType Leaf) -and (Get-Item -LiteralPath $slot.Log).Length -eq 0) {
        Remove-Item -LiteralPath $slot.Log -Force -ErrorAction SilentlyContinue
    }
    $errLog = $slot.Log + '.err'
    if ((Test-Path -LiteralPath $errLog -PathType Leaf) -and (Get-Item -LiteralPath $errLog).Length -eq 0) {
        Remove-Item -LiteralPath $errLog -Force -ErrorAction SilentlyContinue
    }
}

function Start-Quiet([string] $commandLine) {
    # PowerShell 5.1 turns a native command's stderr into an ErrorRecord as soon as its
    # stdout is redirected, and $ErrorActionPreference = 'Stop' makes that fatal. A child
    # cmd process that redirects its own output keeps the call silent and non-throwing.
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $env:ComSpec
    $psi.Arguments = '/d /c "' + $commandLine + '"'
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true

    try {
        return [System.Diagnostics.Process]::Start($psi)
    }
    catch {
        return $null
    }
}

function Wait-Quiet($runner) {
    if ($null -eq $runner) { return }
    try {
        $runner.WaitForExit(20000) | Out-Null
        if (-not $runner.HasExited) { $runner.Kill() }
    }
    catch {
    }
    finally {
        try { $runner.Dispose() } catch { }
    }
}

function Stop-ChunkTree($process) {
    # taskkill terminates the process and the Core Console workers it started. A child
    # that is already exiting makes taskkill report an error; that is why this call is
    # wrapped: a failed kill must not abort the supervisor before it records the verdict.
    Wait-Quiet (Start-Quiet ('taskkill /T /F /PID ' + $process.Id + ' >nul 2>&1'))
    if (-not $process.WaitForExit(5000)) {
        # taskkill can lose a race with a process that is already terminating; the .NET
        # kill is the fallback so nothing survives to publish a verdict after we decided
        # this chunk failed.
        try { $process.Kill() } catch { }
        $process.WaitForExit(5000) | Out-Null
    }
}

function Complete-Chunk($slot) {
    $chunk = $slot.Chunk
    $id = $slot.Id
    $logPath = $slot.Log

    try {
        if ($slot.TimedOut) {
            # The loop already killed the tree as soon as the deadline passed, so that
            # one chunk's cleanup cannot give another chunk time to publish a verdict
            # after it was overruled. Here we only record what that means.
            $slot.Process.WaitForExit(5000) | Out-Null
        }

        Save-ChunkLog $slot
        $wall = ((Get-Date) - $slot.Started).TotalSeconds

        if ($slot.TimedOut) {
            # Only this chunk's marker may blame a drawing: another chunk's marker names
            # a key that is not in this chunk, and reading it would be worse than no marker.
            $markerPath = Join-Path $statusDir ('_current-' + $id + '.txt')
            $inFlight = $null
            if (Test-Path -LiteralPath $markerPath -PathType Leaf) {
                $inFlight = ([System.IO.File]::ReadAllText($markerPath)).Trim()
                Remove-Item -LiteralPath $markerPath -Force -ErrorAction SilentlyContinue
            }

            $culprit = $null
            if ($inFlight -and ($chunk | Where-Object { $_.Key -eq $inFlight }) -and
                -not (Test-Reported $inFlight)) {
                $culprit = $inFlight
            }
            else {
                $first = $chunk | Where-Object { -not (Test-Reported $_.Key) } | Select-Object -First 1
                if ($first) { $culprit = $first.Key }
            }

            if ($culprit) {
                $entry = $chunk | Where-Object { $_.Key -eq $culprit } | Select-Object -First 1
                $reason = "timed out after $TimeoutSeconds s (killed by the supervisor)"
                Write-Fail $culprit ([System.IO.Path]::GetFileName($entry.Path)) $reason `
                    ("No status file was written. The process was still working on this drawing " +
                     "when it was killed, so the drawing is treated as failed. Increase " +
                     "AEC_HARVEST_TIMEOUT if it is merely slow.")
            }
            else {
                # Everything in the chunk had already reported; the death cost nothing.
                Write-Host '  (the process died after finishing every drawing in the chunk)'
            }

            # Re-queue any other unreported survivors in the killed chunk (up to 2 retries)
            # so one hung drawing does not leave siblings behind with no verdict at all.
            foreach ($entry in $chunk) {
                if ($entry.Key -eq $culprit) { continue }
                if (Test-Reported $entry.Key) { continue }

                $count = 0
                if ($script:retries.ContainsKey($entry.Key)) { $count = [int]$script:retries[$entry.Key] }
                if ($count -lt 2) {
                    $script:retries[$entry.Key] = $count + 1
                    $script:attempted.Remove($entry.Key)
                }
                else {
                    Write-Fail $entry.Key ([System.IO.Path]::GetFileName($entry.Path)) `
                        'aborted after sibling timeout (retry limit reached)' `
                        ("This chunk was killed after a sibling drawing timed out, and re-queuing " +
                         "the drawing twice did not reach completion.")
                }
            }

            # Partial files from the killed process are not data - but only this chunk's.
            # Another chunk may be publishing its own files right now.
            foreach ($entry in $chunk) {
                Remove-Item -LiteralPath (Join-Path $rowsDir ($entry.Key + '.csv.tmp')) `
                    -Force -ErrorAction SilentlyContinue
                Remove-Item -LiteralPath (Join-Path $rowsDir ($entry.Key + '.attributes.csv.tmp')) `
                    -Force -ErrorAction SilentlyContinue
            }
        }
        else {
            # Normal exit. Anything in this chunk still without a verdict never reached the
            # command (a .NET exception in the manifest, a failed NETLOAD). Mark it now, or
            # the loop would retry it forever.
            foreach ($entry in $chunk) {
                if (Test-Reported $entry.Key) { continue }

                Write-Fail $entry.Key ([System.IO.Path]::GetFileName($entry.Path)) `
                    'the engine produced no status file for this drawing' `
                    ("The chunk process exited without reporting this drawing. The reason is in " +
                     $logPath + ' and in _status\_harvest*.error.txt.')
            }
        }

        $stats = Get-EngineStats (Join-Path $statusDir ('_batch-' + $id + '.json'))
        $script:totalEngineMs += $stats.EngineMs
        $script:totalDrawingsMeasured += $stats.Drawings

        # Per-drawing lines, so the console still reads like the old one-per-process run.
        foreach ($entry in $chunk) {
            if (Test-Path -LiteralPath (Join-Path $statusDir ($entry.Key + '.ok')) -PathType Leaf) {
                $rows = ''
                $rowsFile = Join-Path $statusDir ($entry.Key + '.rows')
                if (Test-Path -LiteralPath $rowsFile -PathType Leaf) { $rows = ([System.IO.File]::ReadAllText($rowsFile)).Trim() }
                if ($rows) {
                    Write-Host ("  OK    - {0} rows  {1}" -f $rows, $entry.Key)
                } else {
                    Write-Host ("  OK    - {0}" -f $entry.Key)
                }
            }
            elseif (Test-Path -LiteralPath (Join-Path $statusDir ($entry.Key + '.fail')) -PathType Leaf) {
                # Write-Fail already printed the reason; the key is in it.
            }
        }

        Write-Host ("          chunk {0} wall time {1:0.0} s" -f $id, $wall)
    }
    finally {
        try { $slot.Process.Dispose() } catch { }
        if (Test-Path -LiteralPath $slot.ChunkFile) {
            Remove-Item -LiteralPath $slot.ChunkFile -Force -ErrorAction SilentlyContinue
        }
    }
}

# ------------------------------------------------------------------ the loop
# Slot-based rather than a straight loop: Fill starts as many chunks as -Parallel allows,
# then the loop waits for any one of them to exit or time out and handles it. With
# -Parallel 1 this is the old sequential behaviour, one chunk at a time.
$script:attempted = @{}
$script:retries = @{}
$script:totalEngineMs = 0
$script:totalDrawingsMeasured = 0
$chunkNumber = 0
$running = New-Object System.Collections.ArrayList

try {
    while ($true) {
        while ($running.Count -lt $Parallel) {
            $pending = @($entries | Where-Object {
                (-not $script:attempted.ContainsKey($_.Key)) -and (-not (Test-Complete $_.Key))
            })

            if ($pending.Count -eq 0) { break }

            $chunk = @($pending | Select-Object -First $ChunkSize)
            foreach ($entry in $chunk) { $script:attempted[$entry.Key] = $true }

            $chunkNumber++
            $id = '{0:D3}' -f $chunkNumber
            $chunkFile = Join-Path $outputDir ('chunk-{0}.txt' -f $id)
            $lines = @($chunk | ForEach-Object { $_.Key + '|' + $_.Path })
            Write-TextAtomic $chunkFile (($lines -join "`r`n") + "`r`n")

            Write-Host ("[chunk {0}] {1} drawing(s)" -f $chunkNumber, $chunk.Count)

            $log = Join-Path $logsDir ('batch-{0:D3}.log' -f $chunkNumber)
            $started = Start-ChunkProcess $id $chunkNumber $chunk $chunkFile $log
            [void]$running.Add($started)
        }

        if ($running.Count -eq 0) { break }

        # Deadlines first, and every expired chunk's kill is launched before any of them
        # is waited on. Handling one chunk otherwise gives a neighbour time to finish and
        # publish a verdict after the supervisor has already overruled it.
        $expiring = @($running | Where-Object {
            (-not $_.Process.HasExited) -and
            (((Get-Date) - $_.Started).TotalSeconds -ge $TimeoutSeconds)
        })
        foreach ($slot in $expiring) {
            $slot.TimedOut = $true
            $slot.KillRunner = Start-Quiet ('taskkill /T /F /PID ' + $slot.Process.Id + ' >nul 2>&1')
        }
        foreach ($slot in $expiring) {
            Wait-Quiet $slot.KillRunner
            if (-not $slot.Process.WaitForExit(5000)) {
                try { $slot.Process.Kill() } catch { }
                $slot.Process.WaitForExit(5000) | Out-Null
            }
        }

        $finished = $null
        foreach ($slot in @($running)) {
            if ($slot.Process.HasExited -or $slot.TimedOut) {
                $finished = $slot
                break
            }
        }

        if (-not $finished) {
            Start-Sleep -Milliseconds 100
            continue
        }

        [void]$running.Remove($finished)
        Complete-Chunk $finished
    }
}
finally {
    foreach ($slot in @($running)) {
        if (-not $slot.Process.HasExited) {
            Stop-ChunkTree $slot.Process
        }
        Save-ChunkLog $slot
        $slot.Process.Dispose()
        if (Test-Path -LiteralPath $slot.ChunkFile) {
            Remove-Item -LiteralPath $slot.ChunkFile -Force -ErrorAction SilentlyContinue
        }
    }
}

# ------------------------------------------------------------------ verdict
$okCount = @($entries | Where-Object { Test-Complete $_.Key }).Count
$failCount = @($entries | Where-Object { Test-Path -LiteralPath (Join-Path $statusDir ($_.Key + '.fail')) -PathType Leaf }).Count
$unreported = $entries.Count - $okCount - $failCount

# The engine writes one summary per chunk (_batch-<id>.json), because concurrent chunks
# cannot share a file. This is the combined view and the one a caller should read: it is
# written after every chunk has finished, and it exists even when a chunk was killed.
$combinedPerDrawing = 0.0
if ($totalDrawingsMeasured -gt 0) {
    $combinedPerDrawing = [double]$totalEngineMs / $totalDrawingsMeasured
}
$combined = [string]::Format(
    [System.Globalization.CultureInfo]::InvariantCulture,
    '{{"drawings":{0},"ok":{1},"failed":{2},"engineMs":{3},"perDrawingMs":{4:0.0},' +
    '"parallel":{5},"chunks":{6}}}',
    $entries.Count, $okCount, $failCount, $totalEngineMs, $combinedPerDrawing,
    $Parallel, $chunkNumber)
$null = Write-TextBestEffort $summary $combined

# ------------------------------------------------------- unsupported census
# Sums the classes the engine could not read across every completed drawing. A corpus
# that is mostly hatches, dimensions or proxies would otherwise look exactly like a
# clean corpus: same exit code, same shape of CSV, fewer rows and no explanation.
$unsupportedTotals = @{}
foreach ($entry in $entries) {
    $verdict = Read-Verdict $entry.Key '.ok'
    if ($null -eq $verdict -or $null -eq $verdict.unsupported) { continue }
    foreach ($property in $verdict.unsupported.PSObject.Properties) {
        $unsupportedTotals[$property.Name] = [int]$unsupportedTotals[$property.Name] + [int]$property.Value
    }
}

Write-Host ''
Write-Host ("Engine  : {0} drawing(s), {1} ms of engine time" -f $totalDrawingsMeasured, $totalEngineMs)
if ($totalDrawingsMeasured -gt 0) {
    $perDrawing = [double]$totalEngineMs / $totalDrawingsMeasured
    Write-Host ("Per dwg : {0:0.0} ms (engine only, excludes process start)" -f $perDrawing)
}
if ($unsupportedTotals.Count -gt 0) {
    $top = $unsupportedTotals.GetEnumerator() |
        Sort-Object -Property Value -Descending | Select-Object -First 8
    $rendered = ($top | ForEach-Object { '{0}={1}' -f $_.Key, $_.Value }) -join ', '
    Write-Host ("Skipped : {0}" -f $rendered)

    # A proxy is not "a class we chose not to extract": it is an object whose defining
    # application is absent, so its geometry and property data do not exist in this
    # process at all. That has a different fix, and naming it here is the difference
    # between "the harvester is incomplete" and "install the vertical".
    if ($unsupportedTotals.ContainsKey('ACAD_PROXY_ENTITY')) {
        Write-Host ("Proxies : {0} object(s) arrived as ACAD_PROXY_ENTITY." -f $unsupportedTotals['ACAD_PROXY_ENTITY'])
        Write-Host '          AEC verticals (Architecture, MEP, Civil 3D) store objects in their own'
        Write-Host '          classes. Without that vertical installed here, AutoCAD cannot read them:'
        Write-Host '          no geometry, no property sets, no schedules. Harvest the drawing where'
        Write-Host '          the vertical is installed, or export it to plain AutoCAD objects first.'
    }
}

if ($unreported -gt 0) {
    # Should be impossible: every path above writes a verdict. If it happens, say so
    # rather than let a drawing vanish from the count.
    Write-Host ("[FAIL] {0} drawing(s) have no verdict at all." -f $unreported)
    exit 2
}

# Only a .ok is success. A .fail is a failure even if the process exited 0.
if ($failCount -gt 0) {
    exit 2
}
exit 0
}
finally {
    if ($null -ne $runLock) {
        try { $runLock.Dispose() } catch { }
        try {
            if ([System.IO.File]::Exists($lockPath)) { [System.IO.File]::Delete($lockPath) }
        } catch { }
    }
}
