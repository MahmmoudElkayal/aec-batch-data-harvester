# merge-rows.ps1 - the merged CSVs from the per-drawing files
#
# Phase 3 of the hardening work, extended in Phase 5 for the attribute file.
# Every drawing writes two standalone files:
#
#   Output\_rows\<key>.csv              one row per entity
#   Output\_rows\<key>.attributes.csv   one row per block attribute
#
# and this pass concatenates each family in key order into
#
#   Output\Extracted_BOM.csv
#   Output\Extracted_Attributes.csv
#
# Only published .csv files are read. A .tmp means the drawing was still being written
# when something died, so it is not data yet and the merge must not publish it.
#
# Only drawings that reported .ok are merged. A row file without its verdict is the
# signature of a process killed between publishing rows and publishing the verdict;
# merging it would publish a drawing the batch considers failed.
#
# Deterministic: sorted keys, header from the first file only, CRLF, UTF-8 without BOM
# unless AEC_HARVEST_UTF8_BOM=1, which names the same opt-in the plugin uses.
# Running it twice on the same _rows folder produces identical bytes.
#
# Usage:
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools\merge-rows.ps1 -Root .
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools\merge-rows.ps1 -SelfTest
#
# Exit codes: 0 = merged (or nothing to merge), 1 = failed.

[CmdletBinding()]
param(
    [string] $Root,
    [string] $Manifest,
    [int] $SchemaVersion = 6,
    [switch] $SelfTest
)

$ErrorActionPreference = 'Stop'

function Move-FileForce([string] $source, [string] $destination) {
    if ([System.IO.File]::Exists($destination)) {
        [System.IO.File]::Replace($source, $destination, [NullString]::Value)
    }
    else {
        [System.IO.File]::Move($source, $destination)
    }
}

# ------------------------------------------------------------------ self-test
if ($SelfTest) {
    $failures = 0

    function Assert([bool] $condition, [string] $what) {
        if ($condition) {
            Write-Host "  ok    $what"
        } else {
            Write-Host "  FAIL  $what" -ForegroundColor Red
            $script:failures++
        }
    }

    $scratch = Join-Path $env:TEMP ('aec-merge-test-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
    $selfScript = $PSCommandPath

    try {
        $outDir = Join-Path $scratch 'Output'
        $rDir = Join-Path $outDir '_rows'
        $sDir = Join-Path $outDir '_status'
        [void][System.IO.Directory]::CreateDirectory($rDir)
        [void][System.IO.Directory]::CreateDirectory($sDir)

        $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
        $mFile = Join-Path $outDir 'manifest.txt'
        [System.IO.File]::WriteAllText($mFile,
            "B-11111111|C:\In\B.dwg`r`nPlan[1]-22222222|C:\In\Plan[1].dwg`r`n", $utf8NoBom)

        # Valid completed pair + tables + json (and a stray .metadata.json that must stay out of NDJSON)
        [System.IO.File]::WriteAllText((Join-Path $rDir 'B-11111111.csv'), "Drawing,Val`r`nB.dwg,2`r`n", $utf8NoBom)
        [System.IO.File]::WriteAllText((Join-Path $rDir 'B-11111111.attributes.csv'), "Drawing,Tag`r`nB.dwg,T2`r`n", $utf8NoBom)
        [System.IO.File]::WriteAllText((Join-Path $rDir 'B-11111111.tables.csv'), "Drawing,Text`r`nB.dwg,CellB`r`n", $utf8NoBom)
        [System.IO.File]::WriteAllText((Join-Path $rDir 'B-11111111.json'), '{"drawing":"B.dwg"}', $utf8NoBom)
        [System.IO.File]::WriteAllText((Join-Path $rDir 'B-11111111.metadata.json'), '{"drawing":"B.dwg"}', $utf8NoBom)
        [System.IO.File]::WriteAllText((Join-Path $sDir 'B-11111111.ok'), ('{"ok":true,"schema":' + $SchemaVersion + '}'), $utf8NoBom)

        [System.IO.File]::WriteAllText((Join-Path $rDir 'Plan[1]-22222222.csv'), "Drawing,Val`r`nPlan[1].dwg,1`r`n", $utf8NoBom)
        [System.IO.File]::WriteAllText((Join-Path $rDir 'Plan[1]-22222222.attributes.csv'), "Drawing,Tag`r`nPlan[1].dwg,T1`r`n", $utf8NoBom)
        [System.IO.File]::WriteAllText((Join-Path $rDir 'Plan[1]-22222222.json'), '{"drawing":"Plan[1].dwg"}', $utf8NoBom)
        [System.IO.File]::WriteAllText((Join-Path $sDir 'Plan[1]-22222222.ok'), ('{"ok":true,"schema":' + $SchemaVersion + '}'), $utf8NoBom)

        # 1. Temp file (must never merge)
        [System.IO.File]::WriteAllText((Join-Path $rDir 'Tmp-33333333.csv.tmp'), "Drawing,Val`r`nTmp.dwg,9`r`n", $utf8NoBom)
        # 2. Row file without .ok (must never merge)
        [System.IO.File]::WriteAllText((Join-Path $rDir 'NoOk-44444444.csv'), "Drawing,Val`r`nNoOk.dwg,9`r`n", $utf8NoBom)
        # 3. Wrong schema .ok (must never merge)
        [System.IO.File]::WriteAllText((Join-Path $rDir 'OldSchema-55555555.csv'), "Drawing,Val`r`nOld.dwg,9`r`n", $utf8NoBom)
        [System.IO.File]::WriteAllText((Join-Path $sDir 'OldSchema-55555555.ok'), '{"ok":true,"schema":4}', $utf8NoBom)
        # 4. Coexisting .ok and .fail (must never merge)
        [System.IO.File]::WriteAllText((Join-Path $rDir 'Both-66666666.csv'), "Drawing,Val`r`nBoth.dwg,9`r`n", $utf8NoBom)
        [System.IO.File]::WriteAllText((Join-Path $sDir 'Both-66666666.ok'), ('{"ok":true,"schema":' + $SchemaVersion + '}'), $utf8NoBom)
        [System.IO.File]::WriteAllText((Join-Path $sDir 'Both-66666666.fail'), '{"ok":false}', $utf8NoBom)
        # 5. Stale .ok absent from manifest (must be excluded)
        [System.IO.File]::WriteAllText((Join-Path $rDir 'Deleted-77777777.csv'), "Drawing,Val`r`nDeleted.dwg,9`r`n", $utf8NoBom)
        [System.IO.File]::WriteAllText((Join-Path $sDir 'Deleted-77777777.ok'), ('{"ok":true,"schema":' + $SchemaVersion + '}'), $utf8NoBom)

        $out1 = & powershell -NoProfile -ExecutionPolicy Bypass -File $selfScript -Root $scratch -Manifest $mFile -SchemaVersion $SchemaVersion 2>&1 | Out-String
        Assert ($LASTEXITCODE -eq 0) "clean merge exits 0 (was $LASTEXITCODE)"

        $bomFile = Join-Path $outDir 'Extracted_BOM.csv'
        $mergedLines = @([System.IO.File]::ReadAllLines($bomFile))
        Assert ($mergedLines.Count -eq 3) "only 2 manifest-listed valid files merged (lines=$($mergedLines.Count))"
        Assert ($mergedLines[1] -eq 'B.dwg,2' -and $mergedLines[2] -eq 'Plan[1].dwg,1') `
            'ordinal sort order and bracket key Plan[1] merged'

        $tablesFile = Join-Path $outDir 'Extracted_Tables.csv'
        $ndjsonFile = Join-Path $outDir 'Extracted_BOM.ndjson'
        Assert (Test-Path -LiteralPath $tablesFile -PathType Leaf) 'Extracted_Tables.csv merged when .tables.csv present'
        $ndjsonLines = @([System.IO.File]::ReadAllLines($ndjsonFile))
        Assert ($ndjsonLines.Count -eq 2 -and $ndjsonLines[0] -eq '{"drawing":"B.dwg"}' -and $ndjsonLines[1] -eq '{"drawing":"Plan[1].dwg"}') `
            'Extracted_BOM.ndjson includes .json docs in ordinal order and excludes .metadata.json'

        $hash1 = (Get-FileHash -LiteralPath $bomFile -Algorithm SHA256).Hash
        & powershell -NoProfile -ExecutionPolicy Bypass -File $selfScript -Root $scratch -Manifest $mFile -SchemaVersion $SchemaVersion | Out-Null
        Assert ($LASTEXITCODE -eq 0) "second merge exits 0 (was $LASTEXITCODE)"
        $hash2 = (Get-FileHash -LiteralPath $bomFile -Algorithm SHA256).Hash
        Assert ($hash1 -eq $hash2) 'running merge twice produces identical SHA-256 bytes'

        # Header mismatch must fail AND keep prior target untouched (atomic!)
        [System.IO.File]::WriteAllText($mFile,
            "B-11111111|C:\In\B.dwg`r`nMismatch-88888888|C:\In\M.dwg`r`n", $utf8NoBom)
        [System.IO.File]::WriteAllText((Join-Path $rDir 'Mismatch-88888888.csv'), "Different,Header`r`nM.dwg,9`r`n", $utf8NoBom)
        [System.IO.File]::WriteAllText((Join-Path $sDir 'Mismatch-88888888.ok'), ('{"ok":true,"schema":' + $SchemaVersion + '}'), $utf8NoBom)

        $prevEap = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        & powershell -NoProfile -ExecutionPolicy Bypass -File $selfScript -Root $scratch -Manifest $mFile -SchemaVersion $SchemaVersion 2>&1 | Out-Null
        $badCode = $LASTEXITCODE
        $ErrorActionPreference = $prevEap

        Assert ($badCode -eq 1) "header mismatch exits 1 (was $badCode)"
        $hashAfterFail = (Get-FileHash -LiteralPath $bomFile -Algorithm SHA256).Hash
        Assert ($hashAfterFail -eq $hash1) 'failed merge leaves prior Extracted_BOM.csv untouched'
    }
    finally {
        Remove-Item -LiteralPath $scratch -Recurse -Force -ErrorAction SilentlyContinue
    }

    Write-Host ''
    if ($failures -gt 0) { Write-Host "[FAIL] $failures merge rule(s) broken"; exit 1 }
    Write-Host '[OK] merge rules hold'
    exit 0
}

if (-not $Root) { $Root = Split-Path -Parent $PSScriptRoot }
$Root = [System.IO.Path]::GetFullPath($Root)

$rowsDir = Join-Path $Root 'Output\_rows'
$statusDir = Join-Path $Root 'Output\_status'
$entityTarget    = Join-Path $Root 'Output\Extracted_BOM.csv'
$attributeTarget = Join-Path $Root 'Output\Extracted_Attributes.csv'
$tableTarget     = Join-Path $Root 'Output\Extracted_Tables.csv'
$metadataTarget  = Join-Path $Root 'Output\Extracted_Metadata.csv'
$xdataTarget     = Join-Path $Root 'Output\Extracted_XData.csv'
$ndjsonTarget    = Join-Path $Root 'Output\Extracted_BOM.ndjson'
if (-not $Manifest) {
    $defaultManifest = Join-Path $Root 'Output\manifest.txt'
    if (Test-Path -LiteralPath $defaultManifest -PathType Leaf) { $Manifest = $defaultManifest }
}

if (-not (Test-Path -LiteralPath $rowsDir -PathType Container)) {
    Write-Host "[WARN] No _rows folder at $rowsDir - nothing to merge."
    exit 0
}

# BOM is opt-in for the same reason it is opt-in in the engine: Windows Excel reads
# BOM-less UTF-8 as the local ANSI code page, but parsers do not want a BOM in the
# first field. The merge must agree with the plugin, or the first header field of the
# merged file would differ from the one in every per-drawing file.
$emitBom = ("$env:AEC_HARVEST_UTF8_BOM".Trim() -eq '1')
$utf8 = New-Object System.Text.UTF8Encoding($emitBom)

$allowedKeys = $null
if ($Manifest) {
    if (-not (Test-Path -LiteralPath $Manifest -PathType Leaf)) {
        Write-Host "[FAIL] Manifest not found: $Manifest"
        exit 1
    }

    $allowedKeys = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($line in [System.IO.File]::ReadAllLines($Manifest)) {
        $text = $line.Trim()
        if ($text.Length -eq 0 -or $text.StartsWith('#', [System.StringComparison]::Ordinal)) { continue }
        $parts = $text -split '\|', 2
        if ($parts.Count -eq 2 -and $parts[0].Trim().Length -gt 0) {
            [void]$allowedKeys.Add($parts[0].Trim())
        }
    }
}

# ---------------------------------------------------------------- file families
function Get-Key([System.IO.FileInfo] $file) {
    foreach ($suffix in @('.attributes.csv', '.tables.csv', '.metadata.csv', '.xdata.csv')) {
        if ($file.Name.EndsWith($suffix, [System.StringComparison]::OrdinalIgnoreCase)) {
            return $file.Name.Substring(0, $file.Name.Length - $suffix.Length)
        }
    }
    return [System.IO.Path]::GetFileNameWithoutExtension($file.Name)
}

function Get-Reported([System.IO.FileInfo] $file) {
    $key = Get-Key $file
    if ($null -ne $allowedKeys -and (-not $allowedKeys.Contains($key))) {
        return $false
    }

    $failPath = Join-Path $statusDir ($key + '.fail')
    if (Test-Path -LiteralPath $failPath) {
        return $false
    }

    $okPath = Join-Path $statusDir ($key + '.ok')
    if (-not (Test-Path -LiteralPath $okPath -PathType Leaf)) {
        return $false
    }

    try {
        $verdict = [System.IO.File]::ReadAllText($okPath) | ConvertFrom-Json
        return ($null -ne $verdict) -and ([int]$verdict.schema -eq $SchemaVersion)
    }
    catch {
        return $false
    }
}

$allCandidates = @(Get-ChildItem -LiteralPath $rowsDir -File | Where-Object {
    $_.Name.EndsWith('.csv', [System.StringComparison]::OrdinalIgnoreCase) -or
    ($_.Name.EndsWith('.json', [System.StringComparison]::OrdinalIgnoreCase) -and
     -not $_.Name.EndsWith('.metadata.json', [System.StringComparison]::OrdinalIgnoreCase))
})
[System.Array]::Sort($allCandidates, [System.Comparison[System.IO.FileInfo]]{
    param($x, $y)
    [System.StringComparer]::OrdinalIgnoreCase.Compare($x.Name, $y.Name)
})

$allCsv = @($allCandidates | Where-Object { $_.Name.EndsWith('.csv', [System.StringComparison]::OrdinalIgnoreCase) })
$reported = @($allCandidates | Where-Object { Get-Reported $_ })

$entityFiles = @($reported | Where-Object {
    $_.Name.EndsWith('.csv', [System.StringComparison]::OrdinalIgnoreCase) -and
    -not $_.Name.EndsWith('.attributes.csv', [System.StringComparison]::OrdinalIgnoreCase) -and
    -not $_.Name.EndsWith('.tables.csv', [System.StringComparison]::OrdinalIgnoreCase) -and
    -not $_.Name.EndsWith('.metadata.csv', [System.StringComparison]::OrdinalIgnoreCase) -and
    -not $_.Name.EndsWith('.xdata.csv', [System.StringComparison]::OrdinalIgnoreCase)
})
$attributeFiles = @($reported | Where-Object { $_.Name.EndsWith('.attributes.csv', [System.StringComparison]::OrdinalIgnoreCase) })
$tableFiles     = @($reported | Where-Object { $_.Name.EndsWith('.tables.csv', [System.StringComparison]::OrdinalIgnoreCase) })
$metadataFiles  = @($reported | Where-Object { $_.Name.EndsWith('.metadata.csv', [System.StringComparison]::OrdinalIgnoreCase) })
$xdataFiles     = @($reported | Where-Object { $_.Name.EndsWith('.xdata.csv', [System.StringComparison]::OrdinalIgnoreCase) })
$jsonFiles      = @($reported | Where-Object { $_.Name.EndsWith('.json', [System.StringComparison]::OrdinalIgnoreCase) })

$skipped = $allCandidates.Count - $reported.Count
if ($skipped -gt 0) {
    Write-Host ("[WARN] {0} output file(s) excluded (no matching schema-{1} .ok, failed, or absent from manifest)." -f $skipped, $SchemaVersion)
}

if ($entityFiles.Count -eq 0) {
    Write-Host '[WARN] No completed drawings to merge.'
    exit 0
}

# ---------------------------------------------------------------- merge one family
function Merge-Family([System.IO.FileInfo[]] $files, [string] $target, [string] $label) {
    $tempTarget = $target + '.' + [guid]::NewGuid().ToString('N').Substring(0, 8) + '.tmp'
    $writer = New-Object System.IO.StreamWriter($tempTarget, $false, $utf8, 65536)
    $rows = 0
    $header = $null
    $mismatched = 0

    try {
        try {
            foreach ($file in $files) {
                $lines = [System.IO.File]::ReadAllLines($file.FullName)
                if ($lines.Count -eq 0) { continue }

                if ($null -eq $header) {
                    $header = $lines[0]
                    $writer.WriteLine($header)
                }
                elseif ($lines[0] -ne $header) {
                    # Two files with different headers would merge into nonsense. Say so loudly.
                    Write-Host ("[FAIL] {0} header differs in {1}" -f $label, $file.Name)
                    $mismatched++
                    continue
                }

                for ($i = 1; $i -lt $lines.Count; $i++) {
                    if ($lines[$i].Length -eq 0) { continue }
                    $writer.WriteLine($lines[$i])
                    $rows++
                }
            }
        }
        finally {
            $writer.Dispose()
        }

        if ($mismatched -eq 0) {
            Move-FileForce $tempTarget $target
            Write-Host ("{0,-9}: {1} file(s), {2} row(s) -> {3}" -f $label, $files.Count, $rows, $target)
        }
    }
    finally {
        if ([System.IO.File]::Exists($tempTarget)) {
            Remove-Item -LiteralPath $tempTarget -Force -ErrorAction SilentlyContinue
        }
    }

    return $mismatched
}

$mismatched = Merge-Family $entityFiles $entityTarget 'Merged'

function Merge-Optional([System.IO.FileInfo[]] $files, [string] $target, [string] $label, [string] $warnWhenEmpty) {
    if ($files.Count -eq 0) {
        if (Test-Path -LiteralPath $target) {
            Remove-Item -LiteralPath $target -Force -ErrorAction SilentlyContinue
        }
        if ($warnWhenEmpty) { Write-Host $warnWhenEmpty }
        return 0
    }
    return (Merge-Family $files $target $label)
}

$mismatched += Merge-Optional $attributeFiles $attributeTarget 'Attrs' '[WARN] No attribute files to merge.'
$mismatched += Merge-Optional $tableFiles     $tableTarget     'Tables' ''
$mismatched += Merge-Optional $metadataFiles  $metadataTarget  'Metadata' ''
$mismatched += Merge-Optional $xdataFiles     $xdataTarget     'XData' ''

if ($jsonFiles.Count -eq 0) {
    if (Test-Path -LiteralPath $ndjsonTarget) {
        Remove-Item -LiteralPath $ndjsonTarget -Force -ErrorAction SilentlyContinue
    }
}
else {
    $utf8NoBomNdjson = New-Object System.Text.UTF8Encoding($false)
    $tempNdjson = $ndjsonTarget + '.' + [guid]::NewGuid().ToString('N').Substring(0, 8) + '.tmp'
    $ndWriter = New-Object System.IO.StreamWriter($tempNdjson, $false, $utf8NoBomNdjson, 65536)
    $docCount = 0
    try {
        try {
            foreach ($file in $jsonFiles) {
                $doc = [System.IO.File]::ReadAllText($file.FullName).Trim()
                if ($doc.Length -eq 0) { continue }
                $ndWriter.WriteLine($doc)
                $docCount++
            }
        }
        finally {
            $ndWriter.Dispose()
        }
        Move-FileForce $tempNdjson $ndjsonTarget
        Write-Host ("{0,-9}: {1} file(s), {2} doc(s) -> {3}" -f 'NDJSON', $jsonFiles.Count, $docCount, $ndjsonTarget)
    }
    finally {
        if ([System.IO.File]::Exists($tempNdjson)) {
            Remove-Item -LiteralPath $tempNdjson -Force -ErrorAction SilentlyContinue
        }
    }
}

if ($mismatched -gt 0) {
    Write-Host "[FAIL] $mismatched file(s) had a different header."
    exit 1
}

exit 0
