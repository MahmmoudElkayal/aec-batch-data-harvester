# test-failure-paths.ps1 - prove the pipeline fails loudly when it should
#
# Phase 1 of the hardening work. The defects being guarded against all shared one shape:
# the pipeline reported success when it had not succeeded.
#
# Three modes, each expected to be detected by RunPipeline.bat rather than by a human
# reading a log:
#   1. a DWG that cannot be opened  -> .fail naming the drawing, exit 2
#   2. an output CSV that cannot be written -> .fail + stack trace, exit 2
#   3. a clean run afterwards -> .ok for every drawing, exit 0
#
# Usage:
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools\test-failure-paths.ps1
#
# Exit codes: 0 = every mode behaved, 1 = at least one did not.
# The script mutates Input_DWGs (a temporary truncated copy) and Output, then restores them.

[CmdletBinding()]
param(
    [string] $Root
)

$ErrorActionPreference = 'Stop'

if (-not $Root) { $Root = Split-Path -Parent $PSScriptRoot }

$inputDir  = Join-Path $Root 'Input_DWGs'
$outputDir = Join-Path $Root 'Output'
$statusDir = Join-Path $outputDir '_status'
$csvPath   = Join-Path $outputDir 'Extracted_BOM.csv'
$bat       = Join-Path $Root 'RunPipeline.bat'

$script:failures = 0

# Mode 2 replaces _rows with a file to make writes fail. If a previous run was killed
# before its cleanup, that stand-in is still there and every drawing would fail for the
# wrong reason. Put the tree back before measuring anything.
$rowsPath = Join-Path $outputDir '_rows'
if (Test-Path $rowsPath -PathType Leaf) { Remove-Item $rowsPath -Force }

function Check([bool] $condition, [string] $what) {
    if ($condition) {
        Write-Host "    ok    $what" -ForegroundColor Green
    } else {
        Write-Host "    FAIL  $what" -ForegroundColor Red
        $script:failures++
    }
}

function Invoke-Pipeline {
    # The batch writes real errors to stderr, and with ErrorActionPreference = Stop a
    # native command's stderr becomes a terminating error. That is the very thing under
    # test here, so capture it instead of trusting it not to throw.
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'

    try {
        $output = & cmd /c "`"$bat`" /q" 2>&1 | Out-String
        $code = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $previous
    }

    return [pscustomobject]@{ Text = $output; Code = $code }
}

function Show-StatusFiles {
    if (-not (Test-Path $statusDir)) {
        Write-Host '    (no _status folder)'
        return
    }
    Get-ChildItem $statusDir | Sort-Object Name | ForEach-Object { Write-Host "    $($_.Name)" }
}

if (-not (Test-Path $bat)) { Write-Host "[FAIL] RunPipeline.bat not found at $bat"; exit 1 }
if (-not (Test-Path $inputDir)) { Write-Host "[FAIL] no Input_DWGs at $inputDir"; exit 1 }

# A real drawing is needed as the source of a deliberately unreadable one.
$source = Get-ChildItem $inputDir -Filter *.dwg -File | Select-Object -First 1
if (-not $source) { Write-Host "[FAIL] Input_DWGs contains no DWG to copy"; exit 1 }

# ---------------------------------------------------------------------------
# 1. A DWG that cannot be opened. In the batch engine this is a per-drawing
#    failure: the .fail names the drawing, the other drawings are unaffected,
#    and no row file is published for it.
# ---------------------------------------------------------------------------
Write-Host ''
Write-Host '[1] truncated DWG - cannot be opened'

$broken = Join-Path $inputDir 'ZZ Truncated.dwg'
$bytes = [System.IO.File]::ReadAllBytes($source.FullName)
[System.IO.File]::WriteAllBytes($broken, $bytes[0..4095])
Write-Host (("    wrote {0} bytes from '{1}'") -f 4096, $source.Name)

try {
    $run = Invoke-Pipeline
    $tail = $run.Text -split "`r?`n"

    Check ($run.Code -eq 2) "exit code is 2 (was $($run.Code))"
    Check (($tail | Where-Object { $_ -match 'FAIL' }).Count -gt 0) `
        'the batch reports a failure for the unreadable drawing'

    $truncatedFail = @(Get-ChildItem $statusDir -Filter 'ZZ Truncated-*.fail' -File -ErrorAction SilentlyContinue)
    Check ($truncatedFail.Count -eq 1) "it wrote one .fail (found $($truncatedFail.Count))"

    $truncatedOther = @(Get-ChildItem $statusDir -Filter 'ZZ Truncated-*' -File -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -notmatch '\.(fail|error\.txt)$' })
    Check ($truncatedOther.Count -eq 0) `
        'it wrote no .ok and no row count - the failure is not dressed up as success'

    $truncatedRows = @(Get-ChildItem $rowsDir -Filter 'ZZ Truncated-*.csv' -File -ErrorAction SilentlyContinue)
    Check ($truncatedRows.Count -eq 0) 'it published no row file'

    $expectedGood = @(Get-ChildItem -LiteralPath $inputDir -Filter '*.dwg' -File |
        Where-Object { $_.Name -ne 'ZZ Truncated.dwg' }).Count
    $goodDone = @(Get-ChildItem -LiteralPath $statusDir -Filter '*.ok' -File -ErrorAction SilentlyContinue)
    Check ($goodDone.Count -eq $expectedGood) "all $expectedGood good drawings still completed (found $($goodDone.Count))"
}
finally {
    Remove-Item $broken -Force -ErrorAction SilentlyContinue
}

# ---------------------------------------------------------------------------
# 2. A row folder that cannot be created. Phase 3 writes one file per drawing
#    inside Output\_rows, so an unusable _rows is a total write failure: every
#    drawing must report it, and none may claim success.
# ---------------------------------------------------------------------------
Write-Host ''
Write-Host '[2] unusable _rows folder - extraction cannot write'

$rowsPath = Join-Path $outputDir '_rows'
$rowsWasFile = $false
try {
    # A file where the folder must be: Directory.CreateDirectory then fails, which is
    # exactly what a permission problem or a dead drive looks like to the sink.
    if (Test-Path $rowsPath) { Remove-Item $rowsPath -Recurse -Force }
    Set-Content -Path $rowsPath -Value 'not a folder' -Encoding ASCII
    $rowsWasFile = $true

    $run = Invoke-Pipeline
    $tail = $run.Text -split "`r?`n"

    Check ($run.Code -eq 2) "exit code is 2 (was $($run.Code))"
    Check (($tail | Where-Object { $_ -match 'FAIL' }).Count -gt 0) `
        'the batch reports failures rather than silence'

    $fails = @(Get-ChildItem $statusDir -Filter *.fail -ErrorAction SilentlyContinue)
    $oks = @(Get-ChildItem $statusDir -Filter *.ok -ErrorAction SilentlyContinue)
    $drawings = @(Get-ChildItem $inputDir -Filter *.dwg -File)

    Check ($fails.Count -eq $drawings.Count) "every drawing wrote a .fail ($($fails.Count) of $($drawings.Count))"
    Check ($oks.Count -eq 0) 'no .ok was written when nothing could be stored'

    if ($fails.Count -gt 0) {
        $errorFile = [System.IO.Path]::ChangeExtension($fails[0].FullName, '.error.txt')
        $hasDetail = (Test-Path $errorFile) -and ((Get-Item $errorFile).Length -gt 0)

        Check $hasDetail 'the full exception text is kept in .error.txt'
        if ($hasDetail) {
            $firstLine = (Get-Content $errorFile -TotalCount 1)
            Check ($firstLine -match 'Exception|Error') "the detail looks like an exception: $firstLine"
        }

        $json = Get-Content $fails[0].FullName -Raw
        Check ($json -match '"ok":false') 'the .fail payload is valid one-line JSON with ok:false'
        Check ($json -notmatch '[\r\n]') 'the .fail payload is a single line'
    }
}
finally {
    # Removing the stand-in file is the whole recovery: the next run recreates the folder.
    if ($rowsWasFile -and (Test-Path $rowsPath)) { Remove-Item $rowsPath -Force }
}

# ---------------------------------------------------------------------------
# 3. A clean run must recover completely: no leftover verdicts from mode 2.
# ---------------------------------------------------------------------------
Write-Host ''
Write-Host '[3] clean run - recovery'

$run = Invoke-Pipeline
$tail = $run.Text -split "`r?`n"

Check ($run.Code -eq 0) "exit code is 0 (was $($run.Code))"

$drawings = @(Get-ChildItem $inputDir -Filter *.dwg -File)
$oks = @(Get-ChildItem $statusDir -Filter *.ok -ErrorAction SilentlyContinue)
$fails = @(Get-ChildItem $statusDir -Filter *.fail -ErrorAction SilentlyContinue)

Check ($oks.Count -eq $drawings.Count) "every drawing has a .ok ($($oks.Count) of $($drawings.Count))"
Check ($fails.Count -eq 0) 'no .fail file remains from the previous run'

$staleErrors = @(Get-ChildItem $statusDir -Filter *.error.txt -ErrorAction SilentlyContinue)
Check ($staleErrors.Count -eq 0) 'no stale .error.txt remains'

if ($oks.Count -gt 0) {
    $rowsFile = [System.IO.Path]::ChangeExtension($oks[0].FullName, '.rows')
    $rows = if (Test-Path $rowsFile) { (Get-Content $rowsFile -Raw).Trim() } else { '' }
    Check ($rows -match '^\d+$') "the row count file is digits only ('$rows')"
}

Write-Host ''
Show-StatusFiles

Write-Host ''
if ($script:failures -gt 0) {
    Write-Host "[FAIL] $script:failures check(s) failed." -ForegroundColor Red
    exit 1
}

Write-Host '[OK] Every failure mode was detected, and the clean run recovered.' -ForegroundColor Green
exit 0
