# test-coverage.ps1 - Phase 5 acceptance
#
# Phase 5 is about coverage: the harvester must see every entity in the plan's census,
# carry block attributes in a separate long-format file, and prove paper space is scanned.
# Those are different claims, so they get independent checks:
#
#   1. row counts match the census exactly, per drawing and per entity type
#   2. 219 attribute rows for 144 block references, including the probe values
#   3. every attribute handle resolves in the entity file (the join actually works)
#   4. paper space, nested blocks, xrefs and area - proved with a fixture, because the
#      sample corpus has none of them and a zero-row assertion would pass even if the
#      code ignored them
#   5. the status file tells the truth: it names the output schema, counts an unsupported
#      3DFACE by class, and carries a constant attribute read from the block definition
#   6. dimensions, merged tables, JSON/NDJSON, drawing metadata, XData/Xrecord, declarative
#      config filters, real dynamic blocks, and the .NET CLI produce parity with golden output
#
# A source-level check proves the plan's "one class + one registration line"
# property by matching every EntityKind to exactly one extractor and every extractor to
# the registry. It also proves the engine and the supervisor agree on the schema number,
# because a stale literal in either one turns resume into silent data corruption.
#
# Usage:
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools\test-coverage.ps1
#
# Exit codes: 0 = every property held, 1 = at least one did not.
# Leaves the repository in a clean, freshly harvested state.

[CmdletBinding()]
param(
    [string] $Root
)

$ErrorActionPreference = 'Stop'

if (-not $Root) { $Root = Split-Path -Parent $PSScriptRoot }

$bat       = Join-Path $Root 'RunPipeline.bat'
$inputDir  = Join-Path $Root 'Input_DWGs'
$outputDir = Join-Path $Root 'Output'
$csv       = Join-Path $outputDir 'Extracted_BOM.csv'
$attrCsv   = Join-Path $outputDir 'Extracted_Attributes.csv'
$console   = 'C:\Program Files\Autodesk\AutoCAD 2026\accoreconsole.exe'

$script:failures = 0

# The supervisor and merge refuse .ok files written under another schema, so their literals
# and the engine's constant must agree. All three are read from source rather than restated
# here: a stale copy in this script would happily certify a drift it caused.
$schemaSource = [System.IO.File]::ReadAllText((Join-Path $Root 'AEC_Batch_Data_Haravester.Core\Core\HarvestSchema.cs'))
$SchemaVersion = [int][regex]::Match($schemaSource, 'const\s+int\s+Version\s*=\s*(\d+)').Groups[1].Value
$supervisorSource = [System.IO.File]::ReadAllText((Join-Path $Root 'tools\run-harvest-batch.ps1'))
$supervisorVersion = [int][regex]::Match($supervisorSource, '\$SchemaVersion\s*=\s*(\d+)').Groups[1].Value
$mergeSource = [System.IO.File]::ReadAllText((Join-Path $Root 'tools\merge-rows.ps1'))
$mergeVersion = [int][regex]::Match($mergeSource, '\$SchemaVersion\s*=\s*(\d+)').Groups[1].Value

function Check([bool] $condition, [string] $what) {
    if ($condition) {
        Write-Host "    ok    $what" -ForegroundColor Green
    } else {
        Write-Host "    FAIL  $what" -ForegroundColor Red
        $script:failures++
    }
}

function Invoke-Pipeline([string[]] $Flags = @()) {
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $argLine = ($Flags -join ' ')
        $output = & cmd /c "`"$bat`" /q $argLine" 2>&1 | Out-String
        $code = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $previous
    }
    return [pscustomobject]@{ Text = $output; Code = $code }
}

# ------------------------------------------------------------------ the census
# Corpus census, re-checked against the drawings.
$census = @{
    'Assembly Sample.dwg|Block'    = 46
    'Assembly Sample.dwg|Polyline' = 582
    'Assembly Sample.dwg|Line'     = 1305
    'Assembly Sample.dwg|Arc'      = 187
    'Assembly Sample.dwg|Circle'   = 64
    'Assembly Sample.dwg|DBText'   = 64
    'Assembly Sample.dwg|Solid'    = 58

    'Floor Plan Sample.dwg|Block'    = 437
    'Floor Plan Sample.dwg|Polyline' = 2193
    'Floor Plan Sample.dwg|Line'     = 1737
    'Floor Plan Sample.dwg|DBText'   = 2
    'Floor Plan Sample.dwg|MText'    = 53

    'House Designer.dwg|Block' = 20
}

$censusTotal = 0
foreach ($count in $census.Values) { $censusTotal += $count }

try {
    Write-Host ''
    Write-Host '[1] row counts match the census, per drawing and per type'

    $run = Invoke-Pipeline
    Check ($run.Code -eq 0) "the clean run exits 0 (was $($run.Code))"

    $rows = @(Import-Csv $csv)
    Check ($rows.Count -eq $censusTotal) "the merge has $censusTotal rows (found $($rows.Count))"

    $actual = @{}
    foreach ($group in ($rows | Group-Object { "$($_.Drawing)|$($_.EntityType)" })) {
        $actual[$group.Name] = $group.Count
    }

    foreach ($key in ($census.Keys | Sort-Object)) {
        $want = $census[$key]
        $got = 0
        if ($actual.ContainsKey($key)) { $got = $actual[$key] }
        Check ($got -eq $want) "$key = $want (found $got)"
    }

    $unexpected = @($actual.Keys | Where-Object { -not $census.ContainsKey($_) })
    Check ($unexpected.Count -eq 0) `
        ("no unexpected drawing/type combination ({0})" -f ($unexpected -join '; '))

    $paper = @($rows | Where-Object { $_.Space -ne 'Model' })
    Check ($paper.Count -eq 0) "the sample corpus still has no paper-space rows (found $($paper.Count))"

    # ------------------------------------------------------------------ 2
    Write-Host ''
    Write-Host '[2] block attributes are complete and lossless'

    $attrs = @(Import-Csv $attrCsv)
    Check ($attrs.Count -eq 219) "219 attribute rows (found $($attrs.Count))"

    $owners = @($attrs | Group-Object Drawing, EntityHandle)
    Check ($owners.Count -eq 144) "219 attributes belong to 144 block references (found $($owners.Count))"

    foreach ($value in @('CE003902', 'CH00531', 'RIVET #511 X 3/16', 'VERT CARR BRKT. ASM')) {
        $hit = @($attrs | Where-Object { $_.Value -eq $value })
        Check ($hit.Count -ge 1) "the probe value survives: $value"
    }

    $hashTag = @($attrs | Where-Object { $_.Tag -eq '#' })
    Check ($hashTag.Count -ge 1) "a tag of '#' is carried without a column named '#' (found $($hashTag.Count))"

    # ------------------------------------------------------------------ 3
    Write-Host ''
    Write-Host '[3] every attribute handle resolves in the entity file'

    $entityKeys = New-Object 'System.Collections.Generic.HashSet[string]'
    foreach ($row in $rows) { [void]$entityKeys.Add($row.Drawing + '|' + $row.Handle) }

    $unresolved = @()
    foreach ($attr in $attrs) {
        if (-not $entityKeys.Contains($attr.Drawing + '|' + $attr.EntityHandle)) {
            $unresolved += ($attr.Drawing + '|' + $attr.EntityHandle + '|' + $attr.Tag)
        }
    }
    Check ($unresolved.Count -eq 0) `
        ("no dangling attribute handle ({0} unresolved)" -f $unresolved.Count)
    if ($unresolved.Count -gt 0) {
        Write-Host ('          first: ' + $unresolved[0])
    }

    $blankTag = @($attrs | Where-Object { [string]::IsNullOrWhiteSpace($_.Tag) })
    Check ($blankTag.Count -eq 0) "every attribute has a tag (found $($blankTag.Count) blank)"

    # ------------------------------------------------------------------ 4
    Write-Host ''
    Write-Host '[4] paper space, nesting, xrefs and area are traversed'

    $source = Get-ChildItem $inputDir -Filter *.dwg -File |
        Where-Object { $_.Name -notlike 'ZZ*' } | Select-Object -First 1
    if (-not $source) {
        Check $false 'a source drawing exists to build the paper-space fixture'
    }
    else {
        $scratch = Join-Path $env:TEMP ('aec-paper-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
        New-Item -ItemType Directory -Path $scratch -Force | Out-Null
        $previousOutput = $env:AEC_HARVEST_OUTPUT
        $previousRoot = $env:AEC_HARVEST_ROOT

        try {
            $fixture = Join-Path $scratch 'Paper Probe.dwg'
            Copy-Item $source.FullName $fixture

            # A second, deliberately tiny drawing to attach as an xref: one 5-unit line
            # at the origin. Erasing the copied sample's top-level entities keeps the xref
            # cheap; its block definitions are irrelevant to this assertion.
            $xrefSource = Join-Path $scratch 'xref-source.dwg'
            Copy-Item $source.FullName $xrefSource

            $runCore = {
                param([string] $dwgPath, [string] $scriptPath, [string] $logPath)
                $stdin = Join-Path $scratch 'empty.stdin'
                [System.IO.File]::WriteAllText($stdin, '')
                $arguments = '/i "' + $dwgPath + '" /s "' + $scriptPath + '" /l en-US'
                Start-Process -FilePath $console -ArgumentList $arguments `
                    -RedirectStandardInput $stdin -RedirectStandardOutput $logPath `
                    -RedirectStandardError ($logPath + '.err') -NoNewWindow -Wait | Out-Null
            }

            $xrefScript = Join-Path $scratch 'make-xref.scr'
            $xrefLines = @(
                '(setvar "CTAB" "Model")',
                '(command "_.ERASE" "_ALL" "")',
                '(setvar "CTAB" "Layout1")',
                '(command "_.ERASE" "_ALL" "")',
                '(setvar "CTAB" "Model")',
                '(entmake (list (cons 0 "LINE") (cons 100 "AcDbEntity") (cons 100 "AcDbLine") (cons 8 "0") (cons 10 (list 0.0 0.0 0.0)) (cons 11 (list 5.0 0.0 0.0))))',
                '(command "_.QSAVE")'
            )
            [System.IO.File]::WriteAllText(
                $xrefScript, (($xrefLines -join "`r`n") + "`r`n"),
                (New-Object System.Text.UTF8Encoding($false)))

            # entmake with a 410 group places the entity in the named layout, independent
            # of what is visible in the editor. The 410 value is the current tab name.
            $editScript = Join-Path $scratch 'make.scr'
            # Ten probe objects in one drawing:
            #   TEXT    - paper space is traversed (section 4)
            #   3DFACE  - an unsupported class is counted, not silently dropped (section 6).
            #             It is deliberately not a Curve: the Curve fallback now supports
            #             rays, xlines, ellipses, splines and 2D/3D polylines.
            #   INSERT of CONSTPROBE - a constant attribute is read from the definition
            #             (section 6). Constant attributes are never copied onto the
            #             reference, so only a definition read can find this value.
            #   INSERT of NESTEDPROBE - block geometry is traversed only when nested
            #             harvesting is on, and its line/circle arrive with the insertion
            #             transform applied and a Container path (section 4b).
            #   XREF of xref-source - the block row says IsXref=1 immediately; the external
            #             line becomes visible only when nested harvesting resolves the xref
            #             (section 4c).
            #   ELLIPSE, closed LWPOLYLINE, HATCH on the AREAPROBE layer - area takeoff,
            #             which the Curve fallback and the hatch extractor supply (section 4d).
            $lines = @(
                '(setvar "CTAB" "Model")',
                '(entmake (list (cons 0 "BLOCK") (cons 2 "NESTEDPROBE") (cons 70 0) (cons 10 (list 0.0 0.0 0.0))))',
                '(entmake (list (cons 0 "LINE") (cons 100 "AcDbEntity") (cons 100 "AcDbLine") (cons 8 "0") (cons 10 (list 0.0 0.0 0.0)) (cons 11 (list 10.0 0.0 0.0))))',
                '(entmake (list (cons 0 "CIRCLE") (cons 100 "AcDbEntity") (cons 100 "AcDbCircle") (cons 8 "0") (cons 10 (list 5.0 5.0 0.0)) (cons 40 2.0)))',
                '(entmake (list (cons 0 "ENDBLK")))',
                '(entmake (list (cons 0 "INSERT") (cons 8 "0") (cons 2 "NESTEDPROBE") (cons 10 (list 100.0 100.0 0.0)) (cons 41 2.0) (cons 42 2.0) (cons 43 2.0)))',
                '(entmake (list (cons 0 "BLOCK") (cons 2 "NONUNIFORMPROBE") (cons 70 0) (cons 10 (list 0.0 0.0 0.0))))',
                '(entmake (list (cons 0 "LINE") (cons 100 "AcDbEntity") (cons 100 "AcDbLine") (cons 8 "0") (cons 10 (list 0.0 0.0 0.0)) (cons 11 (list 0.0 10.0 0.0))))',
                '(entmake (list (cons 0 "LWPOLYLINE") (cons 100 "AcDbEntity") (cons 100 "AcDbPolyline") (cons 8 "0") (cons 90 2) (cons 70 0) (cons 10 (list 1.0 0.0)) (cons 10 (list 1.0 10.0))))',
                '(entmake (list (cons 0 "CIRCLE") (cons 100 "AcDbEntity") (cons 100 "AcDbCircle") (cons 8 "0") (cons 10 (list 5.0 0.0 0.0)) (cons 40 5.0)))',
                '(entmake (list (cons 0 "ENDBLK")))',
                '(command "_.-LAYER" "_M" "AREAPROBE" "")',
                '(setvar "CLAYER" "AREAPROBE")',
                '(entmake (list (cons 0 "INSERT") (cons 8 "AREAPROBE") (cons 2 "NONUNIFORMPROBE") (cons 10 (list 400.0 100.0 0.0)) (cons 41 2.0) (cons 42 1.0) (cons 43 1.0)))',
                ('(command "_.-XREF" "_A" "' + ($xrefSource -replace '\\', '/') + '" (list 200.0 200.0 0.0) 1.0 1.0 0.0)'),
                '(entmake (list (cons 0 "ELLIPSE") (cons 100 "AcDbEntity") (cons 100 "AcDbEllipse") (cons 8 "AREAPROBE") (cons 10 (list 300.0 100.0 0.0)) (cons 11 (list 10.0 0.0 0.0)) (cons 40 0.5) (cons 41 0.0) (cons 42 (* 2.0 pi))))',
                '(entmake (list (cons 0 "LWPOLYLINE") (cons 100 "AcDbEntity") (cons 100 "AcDbPolyline") (cons 8 "AREAPROBE") (cons 90 4) (cons 70 1) (cons 10 (list 300.0 300.0)) (cons 10 (list 310.0 300.0)) (cons 10 (list 310.0 310.0)) (cons 10 (list 300.0 310.0))))',
                '(setq areaprobe (entlast))',
                '(command "_.-HATCH" "_S" areaprobe "" "")',
                '(setvar "CTAB" "Layout1")',
                '(entmake (list (cons 0 "TEXT") (cons 8 "0") (cons 10 (list 5.0 5.0 0.0)) (cons 40 0.25) (cons 1 "PAPER-SPACE-PROBE") (cons 410 (getvar "CTAB"))))',
                '(entmake (list (cons 0 "TEXT") (cons 8 "0") (cons 10 (list 15.0 5.0 0.0)) (cons 40 0.25) (cons 1 "=1+1") (cons 410 (getvar "CTAB"))))',
                '(entmake (list (cons 0 "3DFACE") (cons 100 "AcDbEntity") (cons 100 "AcDbFace") (cons 8 "0") (cons 10 (list 0.0 0.0 0.0)) (cons 11 (list 1.0 0.0 0.0)) (cons 12 (list 1.0 1.0 0.0)) (cons 13 (list 0.0 1.0 0.0)) (cons 410 (getvar "CTAB"))))',
                '(entmake (list (cons 0 "BLOCK") (cons 2 "CONSTPROBE") (cons 70 0) (cons 10 (list 0.0 0.0 0.0))))',
                '(entmake (list (cons 0 "ATTDEF") (cons 8 "0") (cons 10 (list 0.0 0.0 0.0)) (cons 40 0.25) (cons 1 "CONST-VALUE") (cons 2 "CTAG") (cons 3 "constant probe") (cons 70 2)))',
                '(entmake (list (cons 0 "ENDBLK")))',
                '(entmake (list (cons 0 "INSERT") (cons 8 "0") (cons 2 "CONSTPROBE") (cons 10 (list 10.0 10.0 0.0)) (cons 410 (getvar "CTAB"))))'
            )
            $fixtureBuilder = Get-ChildItem -LiteralPath (Join-Path $Root 'tests\Harvest.FixtureBuilder\bin') `
                -Filter 'Harvest.FixtureBuilder.dll' -Recurse -File -ErrorAction SilentlyContinue |
                Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
            Check ($null -ne $fixtureBuilder) 'Harvest.FixtureBuilder.dll built for fixture synthesis'
            if ($fixtureBuilder) {
                $lines += @(
                    'SECURELOAD 0',
                    ('NETLOAD "' + $fixtureBuilder.FullName + '"'),
                    'SECURELOAD 1',
                    'BuildHarvestFixture'
                )
            }
            $lines += '(command "_.QSAVE")'
            [System.IO.File]::WriteAllText(
                $editScript, (($lines -join "`r`n") + "`r`n"),
                (New-Object System.Text.UTF8Encoding($false)))

            $editLog = Join-Path $scratch 'edit.log'

            $previousEap = $ErrorActionPreference
            $ErrorActionPreference = 'Continue'
            try {
                & $runCore $xrefSource $xrefScript (Join-Path $scratch 'xref.log')
                & $runCore $fixture $editScript $editLog
            }
            finally {
                $ErrorActionPreference = $previousEap
            }

            # Harvest the fixture through the same supervisor the pipeline uses, with its
            # own output tree so the real Output\ is untouched.
            $probeOutput = Join-Path $scratch 'Output'
            New-Item -ItemType Directory -Path $probeOutput -Force | Out-Null
            $manifest = Join-Path $probeOutput 'manifest.txt'
            [System.IO.File]::WriteAllText(
                $manifest,
                "Paper Probe-11223344|$fixture`r`n",
                (New-Object System.Text.UTF8Encoding($false)))

            $env:AEC_HARVEST_OUTPUT = $probeOutput
            $env:AEC_HARVEST_ROOT = $scratch

            $probeScript = Join-Path $Root 'Scripts\HarvestBatch.scr'
            $out = & powershell -NoProfile -ExecutionPolicy Bypass -File `
                (Join-Path $Root 'tools\run-harvest-batch.ps1') `
                -Root $scratch -Manifest $manifest -Script $probeScript `
                -Console $console 2>&1 | Out-String
            $probeCode = $LASTEXITCODE

            Check ($probeCode -eq 0) "the fixture is harvested (exit was $probeCode)"

            $probeRows = Join-Path $probeOutput '_rows\Paper Probe-11223344.csv'
            $found = @()
            if (Test-Path $probeRows) {
                $found = @(Import-Csv $probeRows |
                    Where-Object { $_.Space -eq 'Paper' -and $_.Name -eq 'PAPER-SPACE-PROBE' })
            }

            Check ($found.Count -eq 1) `
                ("the paper-space text is one row with Space=Paper (found {0})" -f $found.Count)
            if ($found.Count -eq 1) {
                Check ($found[0].EntityType -eq 'DBText') `
                    ("and the extractor ran on it (type {0})" -f $found[0].EntityType)
            }

            # ---------------------------------------------- 6 and 7 status truth
            # The .ok file is the only place a reader can learn what was NOT harvested, so
            # the fixture asks the two questions a clean CSV cannot answer: did the status
            # name the schema, and did it count the 3DFACE the registry cannot extract?
            $verdictPath = Join-Path $probeOutput '_status\Paper Probe-11223344.ok'
            $verdict = $null
            if (Test-Path $verdictPath) {
                try { $verdict = [System.IO.File]::ReadAllText($verdictPath) | ConvertFrom-Json } catch { }
            }

            $verdictSchema = $null
            if ($verdict) { $verdictSchema = $verdict.schema }
            Check ($null -ne $verdictSchema -and [int]$verdictSchema -eq $SchemaVersion) `
                ("the verdict names the schema the engine wrote ({0}, expected {1})" -f $verdictSchema, $SchemaVersion)

            $faceCount = 0
            if ($verdict -and $verdict.unsupported) { $faceCount = [int]$verdict.unsupported.'3DFACE' }
            Check ($faceCount -eq 1) ("an unsupported 3DFACE is counted by class (found {0})" -f $faceCount)

            $probeAttrs = Join-Path $probeOutput '_rows\Paper Probe-11223344.attributes.csv'
            $constant = @()
            if (Test-Path $probeAttrs) {
                $constant = @(Import-Csv $probeAttrs |
                    Where-Object { $_.Tag -eq 'CTAG' -and $_.Value -eq 'CONST-VALUE' -and $_.IsConstant -eq '1' })
            }
            Check ($constant.Count -eq 1) `
                ("a constant attribute is read from the definition (found {0})" -f $constant.Count)

            # ------------------------------------------------ 4b nested traversal
            # The default run must not grow rows because a block contains geometry:
            # recursion is opt-in and off unless AEC_HARVEST_NESTED is exactly "1".
            $fixtureRows = @(Import-Csv $probeRows)
            $nestedParent = @($fixtureRows |
                Where-Object { $_.EntityType -eq 'Block' -and $_.Name -eq 'NESTEDPROBE' })
            Check ($nestedParent.Count -eq 1) `
                ("the nested probe block is placed once (found {0})" -f $nestedParent.Count)

            $unexpectedNested = @($fixtureRows | Where-Object { $_.Container -like 'NESTEDPROBE@*' })
            Check ($unexpectedNested.Count -eq 0) `
                ("nested rows stay out of a default run (found {0})" -f $unexpectedNested.Count)

            # ---------------------------------------------- 4c xref marking
            # Attaching an xref creates a block reference whose definition is external.
            # The row can say so without opening the other file, and its children must
            # stay out of a default run just like local block geometry.
            $xrefBlock = @($fixtureRows |
                Where-Object { $_.EntityType -eq 'Block' -and $_.Name -eq 'xref-source' })
            Check ($xrefBlock.Count -eq 1) `
                ("the xref is one block row (found {0})" -f $xrefBlock.Count)
            if ($xrefBlock.Count -eq 1) {
                Check ($xrefBlock[0].IsXref -eq '1') `
                    ("the xref row is marked IsXref=1 (found {0})" -f $xrefBlock[0].IsXref)
                Check ($xrefBlock[0].Depth -eq '0') `
                    ("the xref attachment itself is depth 0 (found {0})" -f $xrefBlock[0].Depth)
                Check ($xrefBlock[0].X -eq '200.000' -and $xrefBlock[0].Y -eq '200.000') `
                    ("the xref insertion point is reported ({0},{1})" -f $xrefBlock[0].X, $xrefBlock[0].Y)
            }

            $xrefDefaultChildren = @($fixtureRows | Where-Object { $_.Container -like 'xref-source@*' })
            Check ($xrefDefaultChildren.Count -eq 0) `
                ("xref contents stay out of a default run (found {0})" -f $xrefDefaultChildren.Count)

            # The second harvest sets the opt-in switch and must report the block's line
            # and circle, transformed into drawing coordinates and labelled with the
            # placement that contains them. The default results are already loaded above,
            # so the same output tree is cleared and re-harvested in place.
            Remove-Item (Join-Path $probeOutput '_rows') -Recurse -Force -ErrorAction SilentlyContinue
            Remove-Item (Join-Path $probeOutput '_status') -Recurse -Force -ErrorAction SilentlyContinue

            $env:AEC_HARVEST_NESTED = '1'
            try {
                $nestedOut = & powershell -NoProfile -ExecutionPolicy Bypass -File `
                    (Join-Path $Root 'tools\run-harvest-batch.ps1') `
                    -Root $scratch -Manifest $manifest -Script $probeScript `
                    -Console $console 2>&1 | Out-String
                $nestedCode = $LASTEXITCODE
            }
            finally {
                Remove-Item Env:AEC_HARVEST_NESTED -ErrorAction SilentlyContinue
            }

            Check ($nestedCode -eq 0) "the nested fixture is harvested (exit was $nestedCode)"

            $nestedRows = @()
            if (Test-Path $probeRows) { $nestedRows = @(Import-Csv $probeRows) }

            $expectedContainer = ''
            if ($nestedParent.Count -eq 1) {
                $expectedContainer = 'NESTEDPROBE@' + $nestedParent[0].Handle
            }

            $nestedLines = @()
            $nestedCircles = @()
            if ($expectedContainer) {
                $nestedLines = @($nestedRows | Where-Object {
                    $_.EntityType -eq 'Line' -and $_.Container -eq $expectedContainer -and $_.Depth -eq '1' })
                $nestedCircles = @($nestedRows | Where-Object {
                    $_.EntityType -eq 'Circle' -and $_.Container -eq $expectedContainer -and $_.Depth -eq '1' })
            }

            Check ($nestedLines.Count -eq 1) `
                ("the block's line is harvested once (found {0})" -f $nestedLines.Count)
            Check ($nestedCircles.Count -eq 1) `
                ("the block's circle is harvested once (found {0})" -f $nestedCircles.Count)

            if ($nestedLines.Count -eq 1) {
                $nestedLine = $nestedLines[0]
                Check ($nestedLine.X -eq '100.000' -and $nestedLine.Y -eq '100.000') `
                    ("the insertion transform moved the line to 100,100 ({0},{1})" -f $nestedLine.X, $nestedLine.Y)
                Check ($nestedLine.Length -eq '20.000') `
                    ("the block scale of 2 doubled the line length ({0})" -f $nestedLine.Length)
                Check ($nestedLine.IsXref -eq '0') `
                    ("a local block is not marked as an xref (found {0})" -f $nestedLine.IsXref)
            }

            if ($nestedCircles.Count -eq 1) {
                $nestedCircle = $nestedCircles[0]
                Check ($nestedCircle.X -eq '110.000' -and $nestedCircle.Y -eq '110.000') `
                    ("the circle centre is transformed ({0},{1})" -f $nestedCircle.X, $nestedCircle.Y)
                $circumference = 0.0
                [void][double]::TryParse(
                    $nestedCircle.Length,
                    [System.Globalization.NumberStyles]::Float,
                    [System.Globalization.CultureInfo]::InvariantCulture,
                    [ref]$circumference)
                Check ([Math]::Abs($circumference - 25.133) -lt 0.002) `
                    ("the circle circumference is scaled ({0})" -f $nestedCircle.Length)
                $circleArea = 0.0
                [void][double]::TryParse(
                    $nestedCircle.Area,
                    [System.Globalization.NumberStyles]::Float,
                    [System.Globalization.CultureInfo]::InvariantCulture,
                    [ref]$circleArea)
                Check ([Math]::Abs($circleArea - 50.265) -lt 0.01) `
                    ("the circle area is scaled pi*4^2 ({0})" -f $nestedCircle.Area)
            }

            # Non-uniform scale (X=2, Y=1) and layer-0 inheritance from AREAPROBE insertion
            $nonUniformParent = @($fixtureRows |
                Where-Object { $_.EntityType -eq 'Block' -and $_.Name -eq 'NONUNIFORMPROBE' })
            Check ($nonUniformParent.Count -eq 1) `
                ("the non-uniform probe block is placed once (found {0})" -f $nonUniformParent.Count)

            $nonUniformPrefix = if ($nonUniformParent.Count -eq 1) {
                'NONUNIFORMPROBE@' + $nonUniformParent[0].Handle
            } else { '' }

            $nuLine = @($nestedRows | Where-Object {
                $nonUniformPrefix -and $_.Container -eq $nonUniformPrefix -and $_.EntityType -eq 'Line' })
            $nuPoly = @($nestedRows | Where-Object {
                $nonUniformPrefix -and $_.Container -eq $nonUniformPrefix -and $_.EntityType -eq 'Polyline' })
            $nuCircle = @($nestedRows | Where-Object {
                $nonUniformPrefix -and $_.Container -eq $nonUniformPrefix -and $_.EntityType -eq 'Circle' })

            Check ($nuLine.Count -eq 1 -and $nuLine[0].Layer -eq 'AREAPROBE' -and $nuLine[0].Length -eq '10.000') `
                "non-uniform nested vertical line inherits AREAPROBE layer and keeps true length 10.000"
            Check ($nuPoly.Count -eq 1 -and $nuPoly[0].Layer -eq 'AREAPROBE' -and $nuPoly[0].Length -eq '10.000') `
                "non-uniform nested vertical polyline inherits AREAPROBE layer and keeps true length 10.000"

            if ($nuCircle.Count -eq 1) {
                $nuCircLen = 0.0
                $nuCircArea = 0.0
                [void][double]::TryParse($nuCircle[0].Length, [System.Globalization.NumberStyles]::Float, [System.Globalization.CultureInfo]::InvariantCulture, [ref]$nuCircLen)
                [void][double]::TryParse($nuCircle[0].Area, [System.Globalization.NumberStyles]::Float, [System.Globalization.CultureInfo]::InvariantCulture, [ref]$nuCircArea)
                Check ([Math]::Abs($nuCircLen - 48.442) -lt 0.05) `
                    ("non-uniform circle (r=5, X=2, Y=1) measures true ellipse perimeter ~48.442 (got {0})" -f $nuCircle[0].Length)
                Check ([Math]::Abs($nuCircArea - 157.080) -lt 0.02) `
                    ("non-uniform circle area scales as pi*10*5 ~157.080 (got {0})" -f $nuCircle[0].Area)
            } else {
                Check $false "non-uniform nested circle was harvested (found $($nuCircle.Count))"
            }

            # Verify AEC_HARVEST_EXCEL_SAFE=1 flows end-to-end into the produced CSV
            Remove-Item -LiteralPath (Join-Path $probeOutput '_rows') -Recurse -Force -ErrorAction SilentlyContinue
            Remove-Item -LiteralPath (Join-Path $probeOutput '_status') -Recurse -Force -ErrorAction SilentlyContinue
            $prevExcelSafe = $env:AEC_HARVEST_EXCEL_SAFE
            $env:AEC_HARVEST_EXCEL_SAFE = '1'
            try {
                & powershell -NoProfile -ExecutionPolicy Bypass -File `
                    (Join-Path $Root 'tools\run-harvest-batch.ps1') `
                    -Root $scratch -Manifest $manifest -Script $probeScript `
                    -Console $console 2>&1 | Out-Null
                $safeCode = $LASTEXITCODE
            }
            finally {
                if ($null -eq $prevExcelSafe) { Remove-Item Env:AEC_HARVEST_EXCEL_SAFE -ErrorAction SilentlyContinue }
                else { $env:AEC_HARVEST_EXCEL_SAFE = $prevExcelSafe }
            }
            Check ($safeCode -eq 0) "excel-safe fixture harvest exits 0 (was $safeCode)"
            $guardedRows = @(if (Test-Path -LiteralPath $probeRows) { Import-Csv -LiteralPath $probeRows })
            $guardedText = @($guardedRows | Where-Object { $_.Space -eq 'Paper' -and $_.EntityType -eq 'DBText' -and $_.Name -eq "'=1+1" })
            Check ($guardedText.Count -eq 1) "AEC_HARVEST_EXCEL_SAFE=1 prefixes '=1+1' in Paper DBText"

            # ---------------------------------------------- 4c xref traversal
            # The external drawing's line is not in this database until the xrefs are
            # resolved, which only the nested run does. Once resolved it must arrive with
            # the xref's insertion transform, the xref in its Container, and IsXref=1.
            $xrefContainer = ''
            if ($xrefBlock.Count -eq 1) {
                $xrefContainer = 'xref-source@' + $xrefBlock[0].Handle
            }

            $xrefNestedLines = @()
            if ($xrefContainer) {
                $xrefNestedLines = @($nestedRows | Where-Object {
                    $_.EntityType -eq 'Line' -and $_.Container -eq $xrefContainer -and $_.Depth -eq '1' })
            }

            Check ($xrefNestedLines.Count -eq 1) `
                ("the xref's line is harvested once when resolved (found {0})" -f $xrefNestedLines.Count)
            if ($xrefNestedLines.Count -eq 1) {
                $xrefLine = $xrefNestedLines[0]
                Check ($xrefLine.IsXref -eq '1') `
                    ("xref children are marked IsXref=1 (found {0})" -f $xrefLine.IsXref)
                Check ($xrefLine.X -eq '200.000' -and $xrefLine.Y -eq '200.000') `
                    ("the xref insertion transform moved the line ({0},{1})" -f $xrefLine.X, $xrefLine.Y)
                Check ($xrefLine.Length -eq '5.000') `
                    ("the xref line keeps its own length ({0})" -f $xrefLine.Length)
            }

            # ---------------------------------------------- 4d area takeoff
            # The fallback curve extractor has to produce a real number, not just a row:
            # a full ellipse with semi-axes 10 and 5 has area pi*10*5 = 157.0796.
            $areaRows = @($fixtureRows | Where-Object { $_.Layer -eq 'AREAPROBE' })
            $areaEllipse = @($areaRows | Where-Object { $_.EntityType -eq 'Ellipse' })
            $areaSquare = @($areaRows | Where-Object { $_.EntityType -eq 'Polyline' })
            $areaHatch = @($areaRows | Where-Object { $_.EntityType -eq 'Hatch' })

            Check ($areaEllipse.Count -eq 1) `
                ("the fallback curve extractor reports the ellipse (found {0})" -f $areaEllipse.Count)
            Check ($areaSquare.Count -eq 1) `
                ("the closed polyline is one row (found {0})" -f $areaSquare.Count)
            Check ($areaHatch.Count -eq 1) `
                ("the hatch is one row (found {0})" -f $areaHatch.Count)

            if ($areaEllipse.Count -eq 1) {
                $ellipseArea = 0.0
                [void][double]::TryParse(
                    $areaEllipse[0].Area,
                    [System.Globalization.NumberStyles]::Float,
                    [System.Globalization.CultureInfo]::InvariantCulture,
                    [ref]$ellipseArea)
                Check ([Math]::Abs($ellipseArea - 157.080) -lt 0.002) `
                    ("the ellipse area is pi*10*5 ({0})" -f $areaEllipse[0].Area)
            }

            if ($areaSquare.Count -eq 1) {
                Check ($areaSquare[0].Area -eq '100.000') `
                    ("a closed 10x10 polyline has area 100 ({0})" -f $areaSquare[0].Area)
                Check ($areaSquare[0].Length -eq '40.000') `
                    ("and its perimeter is still 40 ({0})" -f $areaSquare[0].Length)
            }

            if ($areaHatch.Count -eq 1) {
                Check ($areaHatch[0].Area -eq '100.000') `
                    ("the hatch over the 10x10 square has area 100 ({0})" -f $areaHatch[0].Area)
                Check ($areaHatch[0].Length -eq '') `
                    ("a hatch has no length ({0})" -f $areaHatch[0].Length)
            }

            # ---------------------------------------------- 4e dimensions & tables
            $dimRows = @($fixtureRows | Where-Object { $_.Layer -eq 'AREAPROBE' -and $_.EntityType -eq 'Dimension' })
            $dimAligned = @($dimRows | Where-Object { $_.Name -eq '25 TYP' -and $_.Length -eq '25.000' })
            $dimRotated = @($dimRows | Where-Object { $_.Length -eq '15.000' -and -not [string]::IsNullOrWhiteSpace($_.Name) })
            Check ($dimAligned.Count -eq 1) ("aligned dimension override and measurement 25.000 harvested (found $($dimAligned.Count))")
            Check ($dimRotated.Count -eq 1) ("rotated dimension style name and measurement 15.000 harvested (found $($dimRotated.Count))")

            $tableRows = @($fixtureRows | Where-Object { $_.Layer -eq 'AREAPROBE' -and $_.EntityType -eq 'Table' })
            Check ($tableRows.Count -eq 1) ("table entity row is harvested (found $($tableRows.Count))")
            $probeTables = Join-Path $probeOutput '_rows\Paper Probe-11223344.tables.csv'
            Check (Test-Path -LiteralPath $probeTables -PathType Leaf) 'per-drawing .tables.csv created'
            if ($tableRows.Count -eq 1 -and (Test-Path -LiteralPath $probeTables -PathType Leaf)) {
                $tArea = 0.0
                [void][double]::TryParse($tableRows[0].Area, [System.Globalization.NumberStyles]::Float, [System.Globalization.CultureInfo]::InvariantCulture, [ref]$tArea)
                Check ($tableRows[0].Name -like '*BOM SCHEDULE*(3x2)*') ("table name summarizes content & size ($($tableRows[0].Name))")
                Check ($tArea -gt 0.0) ("table bounding area is positive ($($tableRows[0].Area))")

                $cells = @(Import-Csv -LiteralPath $probeTables)
                Check ($cells.Count -eq 5) ("merged header spans (0,0)-(0,1) yielding 5 unique non-empty cells (found $($cells.Count))")
                $hdrCell = @($cells | Where-Object { $_.Row -eq '0' -and $_.Column -eq '0' -and $_.Text -eq 'BOM SCHEDULE' -and $_.IsMerged -eq '1' })
                $doorCell = @($cells | Where-Object { $_.Row -eq '2' -and $_.Column -eq '0' -and $_.Text -eq 'DOOR' })
                $qtyCell = @($cells | Where-Object { $_.Row -eq '2' -and $_.Column -eq '1' -and $_.Text -eq '4' })
                Check ($hdrCell.Count -eq 1 -and $doorCell.Count -eq 1 -and $qtyCell.Count -eq 1) 'table cell coordinates and text survived intact'
            }

            $tableAnonNested = @($nestedRows | Where-Object { $_.Container -match '(^| > )\*T' })
            Check ($tableAnonNested.Count -eq 0) ("nested traversal never descends into Table *T graphics (found $($tableAnonNested.Count))")

            # ---------------------------------------------- 4f JSON, metadata & XData
            Remove-Item -LiteralPath (Join-Path $probeOutput '_rows') -Recurse -Force -ErrorAction SilentlyContinue
            Remove-Item -LiteralPath (Join-Path $probeOutput '_status') -Recurse -Force -ErrorAction SilentlyContinue
            $prevJson = $env:AEC_HARVEST_JSON
            $prevMeta = $env:AEC_HARVEST_METADATA
            $prevXData = $env:AEC_HARVEST_XDATA
            $env:AEC_HARVEST_JSON = '1'
            $env:AEC_HARVEST_METADATA = '1'
            $env:AEC_HARVEST_XDATA = '1'
            try {
                & powershell -NoProfile -ExecutionPolicy Bypass -File `
                    (Join-Path $Root 'tools\run-harvest-batch.ps1') `
                    -Root $scratch -Manifest $manifest -Script $probeScript `
                    -Console $console 2>&1 | Out-Null
                $optCode = $LASTEXITCODE
            }
            finally {
                if ($null -eq $prevJson) { Remove-Item Env:AEC_HARVEST_JSON -ErrorAction SilentlyContinue } else { $env:AEC_HARVEST_JSON = $prevJson }
                if ($null -eq $prevMeta) { Remove-Item Env:AEC_HARVEST_METADATA -ErrorAction SilentlyContinue } else { $env:AEC_HARVEST_METADATA = $prevMeta }
                if ($null -eq $prevXData) { Remove-Item Env:AEC_HARVEST_XDATA -ErrorAction SilentlyContinue } else { $env:AEC_HARVEST_XDATA = $prevXData }
            }
            Check ($optCode -eq 0) "opt-in JSON/metadata/xdata fixture harvest exits 0 (was $optCode)"

            $probeJsonPath = Join-Path $probeOutput '_rows\Paper Probe-11223344.json'
            $probeMetaCsv = Join-Path $probeOutput '_rows\Paper Probe-11223344.metadata.csv'
            $probeMetaJson = Join-Path $probeOutput '_rows\Paper Probe-11223344.metadata.json'
            $probeXDataCsv = Join-Path $probeOutput '_rows\Paper Probe-11223344.xdata.csv'

            Check (Test-Path -LiteralPath $probeJsonPath -PathType Leaf) 'per-drawing .json written'
            Check ((Test-Path -LiteralPath $probeMetaCsv -PathType Leaf) -and (Test-Path -LiteralPath $probeMetaJson -PathType Leaf)) 'metadata CSV and JSON written'
            Check (Test-Path -LiteralPath $probeXDataCsv -PathType Leaf) 'xdata CSV written'

            if (Test-Path -LiteralPath $probeJsonPath -PathType Leaf) {
                $doc = [System.IO.File]::ReadAllText($probeJsonPath) | ConvertFrom-Json
                Check ([int]$doc.schema -eq $SchemaVersion) ("JSON schema matches $SchemaVersion")
                Check ($doc.metadata.title -eq 'Coverage Fixture' -and $doc.metadata.author -eq 'Harvest Test') 'JSON carries DatabaseSummaryInfo Title and Author'
                Check ($doc.metadata.customProperties.ProjectCode -eq 'AEC-2026') 'JSON carries summary CustomProperties'
                $layerNames = @($doc.metadata.layers | ForEach-Object { $_.name })
                Check (($layerNames -contains 'AREAPROBE') -and ($layerNames -contains 'XDATAPROBE')) 'JSON metadata lists AREAPROBE and XDATAPROBE layers'
                Check (@($doc.metadata.layouts) -contains 'Layout1') 'JSON metadata lists Layout1'
            }

            if (Test-Path -LiteralPath $probeXDataCsv -PathType Leaf) {
                $xdRows = @(Import-Csv -LiteralPath $probeXDataCsv)
                $xdHit = @($xdRows | Where-Object { $_.Source -eq 'XData' -and $_.AppOrDict -eq 'AEC_TEST_APP' -and $_.Value -eq 'XD-PROBE' })
                $xrHit = @($xdRows | Where-Object { $_.Source -eq 'Xrecord' -and $_.AppOrDict -eq 'AEC_META' -and $_.Value -eq 'XR-PROBE' })
                Check ($xdHit.Count -eq 1) ("XData RegApp AEC_TEST_APP extracted (found $($xdHit.Count))")
                Check ($xrHit.Count -eq 1) ("ExtensionDictionary Xrecord AEC_META extracted (found $($xrHit.Count))")
            }

            # ---------------------------------------------- 4g config filtering
            Remove-Item -LiteralPath (Join-Path $probeOutput '_rows') -Recurse -Force -ErrorAction SilentlyContinue
            Remove-Item -LiteralPath (Join-Path $probeOutput '_status') -Recurse -Force -ErrorAction SilentlyContinue
            $cfgPath = Join-Path $scratch 'filter.config.json'
            [System.IO.File]::WriteAllText(
                $cfgPath,
                '{"includeEntityTypes":["Line"],"includeLayers":["XDATAPROBE"],"includePaperSpace":false}',
                (New-Object System.Text.UTF8Encoding($false)))
            $prevCfg = $env:AEC_HARVEST_CONFIG
            $env:AEC_HARVEST_CONFIG = $cfgPath
            try {
                & powershell -NoProfile -ExecutionPolicy Bypass -File `
                    (Join-Path $Root 'tools\run-harvest-batch.ps1') `
                    -Root $scratch -Manifest $manifest -Script $probeScript `
                    -Console $console 2>&1 | Out-Null
                $cfgCode = $LASTEXITCODE
            }
            finally {
                if ($null -eq $prevCfg) { Remove-Item Env:AEC_HARVEST_CONFIG -ErrorAction SilentlyContinue } else { $env:AEC_HARVEST_CONFIG = $prevCfg }
            }
            Check ($cfgCode -eq 0) "config-filtered fixture harvest exits 0 (was $cfgCode)"
            $filteredRows = @(if (Test-Path -LiteralPath $probeRows -PathType Leaf) { Import-Csv -LiteralPath $probeRows })
            Check ($filteredRows.Count -eq 1 -and $filteredRows[0].EntityType -eq 'Line' -and $filteredRows[0].Layer -eq 'XDATAPROBE') `
                ("config filter kept only Line on XDATAPROBE in Model space (found $($filteredRows.Count))")

            if ($found.Count -eq 0 -or $nestedLines.Count -eq 0 -or $xrefNestedLines.Count -eq 0 `
                -or $areaHatch.Count -eq 0) {
                Write-Host '          supervisor output:'
                foreach ($line in ($out -split "`r?`n")) {
                    if ($line.Trim()) { Write-Host ('            ' + $line) }
                }
            }
        }
        finally {
            $env:AEC_HARVEST_OUTPUT = $previousOutput
            $env:AEC_HARVEST_ROOT = $previousRoot
            Remove-Item $scratch -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    # ------------------------------------------------------------------ 5
    Write-Host ''
    Write-Host '[5] adding an entity type is one class plus one registration line'

    $kindSource = [System.IO.File]::ReadAllText(
        (Join-Path $Root 'AEC_Batch_Data_Haravester.Core\Core\EntityKind.cs'))
    $enumBody = [regex]::Match($kindSource, 'enum\s+EntityKind\s*\{([^}]*)\}').Groups[1].Value
    $kinds = @([regex]::Matches($enumBody, '(?m)^\s*([A-Za-z][A-Za-z0-9_]*)\s*,?\s*$') |
        ForEach-Object { $_.Groups[1].Value } |
        Where-Object { $_ -ne 'EntityKind' })

    Check ($kinds.Count -gt 0) "the enum lists entity kinds (found $($kinds.Count))"

    $extractorDir = Join-Path $Root 'AEC_Batch_Data_Haravester\Extraction'
    $classes = @{}
    foreach ($file in Get-ChildItem $extractorDir -Filter *Extractor.cs -File) {
        if ($file.Name -eq 'IEntityExtractor.cs') { continue }
        $text = [System.IO.File]::ReadAllText($file.FullName)
        $class = [regex]::Match($text, 'class\s+([A-Za-z0-9_]+)\s*:\s*IEntityExtractor')
        $kind = [regex]::Match($text, 'EntityKind\.([A-Za-z0-9_]+)')
        if ($class.Success -and $kind.Success) {
            $classes[$kind.Groups[1].Value] = $class.Groups[1].Value
        }
    }

    foreach ($kind in $kinds) {
        Check ($classes.ContainsKey($kind)) "EntityKind.$kind has one extractor class"
    }

    $registry = [System.IO.File]::ReadAllText((Join-Path $extractorDir 'ExtractorRegistry.cs'))
    foreach ($class in ($classes.Values | Sort-Object)) {
        Check ($registry -match ('new\s+' + [regex]::Escape($class) + '\s*\(\s*\)')) `
            "$class is registered in CreateDefault"
    }

    Check ($classes.Count -eq $kinds.Count) `
        ("every extractor maps to its own EntityKind ($($classes.Count) of $($kinds.Count))")

    Check ($SchemaVersion -eq $supervisorVersion) `
        ("the supervisor trusts schema {0} and the engine writes {1}" -f $supervisorVersion, $SchemaVersion)
    Check ($SchemaVersion -eq $mergeVersion) `
        ("the merge trusts schema {0} and the engine writes {1}" -f $mergeVersion, $SchemaVersion)

    # ------------------------------------------------------------------ 6
    Write-Host ''
    Write-Host '[6] dynamic blocks and .NET CLI end-to-end parity'

    $dynFixture = Join-Path $Root 'tests\fixtures\dynamic-block.dwg'
    if (-not (Test-Path -LiteralPath $dynFixture -PathType Leaf)) {
        $dynFixture = 'C:\Program Files\Autodesk\AutoCAD 2026\Sample\en-us\Dynamic Blocks\Architectural - Metric.dwg'
    }

    if (Test-Path -LiteralPath $dynFixture -PathType Leaf) {
        $dynRoot = Join-Path $env:TEMP ('aec-dyn-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
        New-Item -ItemType Directory -Path (Join-Path $dynRoot 'Output') -Force | Out-Null
        $prevNested6 = $env:AEC_HARVEST_NESTED
        $prevOut6 = $env:AEC_HARVEST_OUTPUT
        $prevRoot6 = $env:AEC_HARVEST_ROOT
        try {
            $dynManifest = Join-Path $dynRoot 'Output\manifest.txt'
            [System.IO.File]::WriteAllText($dynManifest, "DynProbe-11223344|$dynFixture`r`n", (New-Object System.Text.UTF8Encoding($false)))
            $env:AEC_HARVEST_NESTED = '1'
            $env:AEC_HARVEST_OUTPUT = Join-Path $dynRoot 'Output'
            $env:AEC_HARVEST_ROOT = $dynRoot

            & powershell -NoProfile -ExecutionPolicy Bypass -File `
                (Join-Path $Root 'tools\run-harvest-batch.ps1') `
                -Root $dynRoot -Manifest $dynManifest -Script (Join-Path $Root 'Scripts\HarvestBatch.scr') `
                -Console $console 2>&1 | Out-Null
            Check ($LASTEXITCODE -eq 0) "dynamic block harvest exited 0 (was $LASTEXITCODE)"

            $dynOkPath = Join-Path $dynRoot 'Output\_status\DynProbe-11223344.ok'
            $dynCsvPath = Join-Path $dynRoot 'Output\_rows\DynProbe-11223344.csv'
            if ((Test-Path -LiteralPath $dynOkPath -PathType Leaf) -and (Test-Path -LiteralPath $dynCsvPath -PathType Leaf)) {
                $dynVerdict = [System.IO.File]::ReadAllText($dynOkPath) | ConvertFrom-Json
                $dynRows = @(Import-Csv -LiteralPath $dynCsvPath)
                $dynBlocks = @($dynRows | Where-Object { $_.EntityType -eq 'Block' })
                $dynAnon = @($dynBlocks | Where-Object { $_.BlockDefinition -match '^\*U\d+$' })
                $dynNested = @($dynRows | Where-Object { [int]$_.Depth -ge 1 })
                $dynDims = @($dynRows | Where-Object { $_.EntityType -eq 'Dimension' })
                $dimUnsupported = $false
                if ($dynVerdict.unsupported -and $dynVerdict.unsupported.PSObject.Properties.Name -contains 'DIMENSION') {
                    $dimUnsupported = $true
                }

                Check ([int]$dynVerdict.schema -eq $SchemaVersion) "dynamic block verdict carries schema $SchemaVersion"
                Check ($dynBlocks.Count -gt 0 -and $dynAnon.Count -eq 0) ("dynamic block definitions resolve to authored names (blocks=$($dynBlocks.Count), anon=$($dynAnon.Count))")
                Check ($dynNested.Count -gt 0) ("evaluated *U dynamic block geometry is traversed (nested=$($dynNested.Count))")
                Check ($dynDims.Count -ge 16 -and -not $dimUnsupported) ("Architectural - Metric Dimensions harvested (found $($dynDims.Count), unsupported=$dimUnsupported)")
            } else {
                Check $false 'dynamic block harvest produced .ok and .csv'
            }
        }
        finally {
            if ($null -eq $prevNested6) { Remove-Item Env:AEC_HARVEST_NESTED -ErrorAction SilentlyContinue } else { $env:AEC_HARVEST_NESTED = $prevNested6 }
            if ($null -eq $prevOut6) { Remove-Item Env:AEC_HARVEST_OUTPUT -ErrorAction SilentlyContinue } else { $env:AEC_HARVEST_OUTPUT = $prevOut6 }
            if ($null -eq $prevRoot6) { Remove-Item Env:AEC_HARVEST_ROOT -ErrorAction SilentlyContinue } else { $env:AEC_HARVEST_ROOT = $prevRoot6 }
            Remove-Item -LiteralPath $dynRoot -Recurse -Force -ErrorAction SilentlyContinue
        }
    } else {
        Write-Host '    skip  no dynamic-block DWG available'
    }

    $cliExe = Join-Path $Root 'AEC_Batch_Data_Haravester.Cli\bin\Release\net10.0\aec-harvest.exe'
    if (-not (Test-Path -LiteralPath $cliExe -PathType Leaf)) {
        $cliExe = Join-Path $Root 'AEC_Batch_Data_Haravester.Cli\bin\Debug\net10.0\aec-harvest.exe'
    }
    Check (Test-Path -LiteralPath $cliExe -PathType Leaf) 'aec-harvest.exe CLI is built'
    if (Test-Path -LiteralPath $cliExe -PathType Leaf) {
        $cliRoot = Join-Path $env:TEMP ('aec-cli-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
        New-Item -ItemType Directory -Path (Join-Path $cliRoot 'Input_DWGs') -Force | Out-Null
        $pluginNewest = Get-ChildItem -LiteralPath (Join-Path $Root 'AEC_Batch_Data_Haravester\bin') `
            -Filter 'AEC_Batch_Data_Haravester.dll' -Recurse -File |
            Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
        try {
            foreach ($dwgFile in @(Get-ChildItem -LiteralPath $inputDir -Filter '*.dwg' -File | Where-Object { $_.Name -notlike 'ZZ*' })) {
                Copy-Item -LiteralPath $dwgFile.FullName -Destination (Join-Path $cliRoot ('Input_DWGs\' + $dwgFile.Name))
            }
            $prevOutCli = $env:AEC_HARVEST_OUTPUT
            $prevRootCli = $env:AEC_HARVEST_ROOT
            Remove-Item Env:AEC_HARVEST_OUTPUT, Env:AEC_HARVEST_ROOT -ErrorAction SilentlyContinue
            try {
                & $cliExe run --root $cliRoot --dll $pluginNewest.FullName --console $console | Out-Null
                $cliRunCode = $LASTEXITCODE
            }
            finally {
                if ($null -ne $prevOutCli) { $env:AEC_HARVEST_OUTPUT = $prevOutCli }
                if ($null -ne $prevRootCli) { $env:AEC_HARVEST_ROOT = $prevRootCli }
            }
            Check ($cliRunCode -eq 0) "aec-harvest run exits 0 on sample corpus (was $cliRunCode)"

            & $cliExe check-golden --root $cliRoot --golden (Join-Path $Root 'tests\golden') --compare-output | Out-Null
            Check ($LASTEXITCODE -eq 0) "aec-harvest check-golden --compare-output matches golden baseline (exit $LASTEXITCODE)"
        }
        finally {
            Remove-Item -LiteralPath $cliRoot -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}
finally {
    Remove-Item Env:AEC_HARVEST_OUTPUT -ErrorAction SilentlyContinue
    Remove-Item Env:AEC_HARVEST_ROOT -ErrorAction SilentlyContinue
}

Write-Host ''
if ($script:failures -gt 0) {
    Write-Host "[FAIL] $script:failures check(s) failed." -ForegroundColor Red
    exit 1
}

Write-Host '[OK] Every coverage and schema property held.' -ForegroundColor Green
exit 0
