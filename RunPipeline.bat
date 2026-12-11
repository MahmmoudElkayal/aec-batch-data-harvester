@echo off
setlocal EnableExtensions

REM ===========================================================================
REM  RunPipeline.bat  -  batch DWG data harvest
REM
REM  Loads AEC_Batch_Data_Haravester.dll into one AutoCAD Core Console process and
REM  runs the HarvestBatch command, which opens each drawing in Input_DWGs as a side
REM  database. Startup is paid once per chunk, not once per drawing.
REM
REM  Each drawing writes its own file, Output\_rows\<key>.csv, temp-then-rename.
REM  The merged Output\Extracted_BOM.csv is built from those files at the end.
REM  The supervisor owns the key (tools\build-manifest.ps1) and the plugin uses
REM  it verbatim, so both halves agree on which files belong to which drawing.
REM
REM  A drawing that throws is a .fail and the chunk continues. A drawing that hangs
REM  is killed at AEC_HARVEST_TIMEOUT and marked .fail. A killed process resumes:
REM  finished drawings are skipped, not redone.
REM
REM  Usage (flags can be combined):
REM     RunPipeline.bat              harvest every DWG directly in Input_DWGs
REM     RunPipeline.bat /r           ... including sub-folders
REM     RunPipeline.bat /append      keep finished results, harvest only what is missing
REM     RunPipeline.bat /new         rebuild the DLL first
REM     RunPipeline.bat /q           do not pause at the end
REM
REM  Exit codes: 0 = every drawing succeeded, 2 = at least one failed, 1 = aborted.
REM ===========================================================================

set "ROOT=%~dp0"
if "%ROOT:~-1%"=="\" set "ROOT=%ROOT:~0,-1%"

set "PROJECT=%ROOT%\AEC_Batch_Data_Haravester"
set "SOLUTION=%ROOT%\AEC_Batch_Data_Haravester.slnx"
set "INPUT=%ROOT%\Input_DWGs"
set "OUTPUT=%ROOT%\Output"
set "LOGS=%ROOT%\Logs"
set "SCRIPTS=%ROOT%\Scripts"
set "SCRIPT=%SCRIPTS%\HarvestBatch.scr"
set "CSV=%OUTPUT%\Extracted_BOM.csv"
set "ATTRCSV=%OUTPUT%\Extracted_Attributes.csv"
set "TABLECSV=%OUTPUT%\Extracted_Tables.csv"
set "METACSV=%OUTPUT%\Extracted_Metadata.csv"
set "XDATACSV=%OUTPUT%\Extracted_XData.csv"
set "NDJSON=%OUTPUT%\Extracted_BOM.ndjson"
set "MANIFEST=%OUTPUT%\manifest.txt"
set "ROWS=%OUTPUT%\_rows"
set "STATUSDIR=%OUTPUT%\_status"
set "DLLNAME=AEC_Batch_Data_Haravester.dll"

REM Per-chunk wall-clock limit. A drawing that never returns must not stall the batch;
REM the supervisor kills the process and marks that drawing .fail. Override from the
REM environment for a folder of unusually large drawings.
if not defined AEC_HARVEST_TIMEOUT set "AEC_HARVEST_TIMEOUT=300"
REM Drawings per Core Console process. One process amortises ~1.6 s of AutoCAD startup
REM across the chunk; the chunk size bounds how much a hard crash can cost.
if not defined AEC_HARVEST_CHUNK set "AEC_HARVEST_CHUNK=50"
REM Chunk processes running at once. Each one is a full AutoCAD instance, so this is 1 by
REM default; raise it only where there is memory to spare and many drawings to harvest.
if not defined AEC_HARVEST_PARALLEL set "AEC_HARVEST_PARALLEL=1"

title AEC Batch Data Harvester

REM ---------------------------------------------------------------- arguments
set "RECURSE="
set "RECURSE_ARG="
set "FRESH=1"
set "BUILD="
set "NOPAUSE="
set "SHOW_USAGE="
set "BAD_ARG="
for %%A in (%*) do (
    set "ARG_OK="
    if /i "%%~A"=="/r"      (set "RECURSE=/s" & set "RECURSE_ARG=-Recurse" & set "ARG_OK=1")
    if /i "%%~A"=="/append" (set "FRESH=" & set "ARG_OK=1")
    if /i "%%~A"=="/new"    (set "BUILD=1" & set "ARG_OK=1")
    if /i "%%~A"=="/q"      (set "NOPAUSE=1" & set "ARG_OK=1")
    if /i "%%~A"=="/?"      (set "SHOW_USAGE=1" & set "ARG_OK=1")
    if /i "%%~A"=="-h"      (set "SHOW_USAGE=1" & set "ARG_OK=1")
    if /i "%%~A"=="--help"  (set "SHOW_USAGE=1" & set "ARG_OK=1")
    if not defined ARG_OK if not defined BAD_ARG set "BAD_ARG=%%~A"
)
if defined SHOW_USAGE goto :usage
if defined BAD_ARG (
    echo [FATAL] Unknown argument: "%BAD_ARG%"
    goto :fail
)

REM Validate numeric environment overrides without interpolating them into cmd syntax.
powershell -NoProfile -Command "$ErrorActionPreference='Stop'; function chk([string]$n,[int]$min){ $v=[Environment]::GetEnvironmentVariable($n); if ($v -notmatch '^\d+$' -or [int64]$v -lt $min -or [int64]$v -gt [int]::MaxValue) { Write-Host ('[FATAL] {0} must be an integer at least {1} (got ''{2}'').' -f $n, $min, $v); exit 1 } }; chk 'AEC_HARVEST_TIMEOUT' 0; chk 'AEC_HARVEST_CHUNK' 1; chk 'AEC_HARVEST_PARALLEL' 1"
if errorlevel 1 goto :fail

REM ------------------------------------------------------- locate Core Console
set "CONSOLE=C:\Program Files\Autodesk\AutoCAD 2026\accoreconsole.exe"
if not exist "%CONSOLE%" (
    set "CONSOLE="
    for /f "delims=" %%C in ('where /r "C:\Program Files\Autodesk" accoreconsole.exe 2^>nul') do (
        if not defined CONSOLE set "CONSOLE=%%C"
    )
)
if not defined CONSOLE (
    echo [FATAL] accoreconsole.exe not found.
    echo         Expected: C:\Program Files\Autodesk\AutoCAD 2026\accoreconsole.exe
    goto :fail
)

if not exist "%INPUT%" (
    echo [FATAL] Input folder missing: "%INPUT%"
    goto :fail
)

if not exist "%OUTPUT%" mkdir "%OUTPUT%"
if not exist "%LOGS%"   mkdir "%LOGS%"
if not exist "%SCRIPTS%" mkdir "%SCRIPTS%"

REM ----------------------------------------------------------- optional rebuild
if defined BUILD (
    echo [1/4] Building %SOLUTION% ...
    dotnet build "%SOLUTION%" -v q --nologo > "%LOGS%\build.log" 2>&1
    if errorlevel 1 (
        echo [FATAL] Build failed. See "%LOGS%\build.log"
        goto :fail
    )
    echo       Build OK.
)

REM --------------------------------------------------------------- find the DLL
set "DLL="
if exist "%PROJECT%\bin" (
    set "AEC_HARVEST_BIN_DIR=%PROJECT%\bin"
    for /f "delims=" %%D in ('powershell -NoProfile -Command "$p=$env:AEC_HARVEST_BIN_DIR; $n='%DLLNAME%'; if (Test-Path -LiteralPath $p) { Get-ChildItem -LiteralPath $p -Filter $n -Recurse -File | Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1 -ExpandProperty FullName }"') do (
        if not defined DLL set "DLL=%%D"
    )
    set "AEC_HARVEST_BIN_DIR="
)
if not defined DLL (
    echo [FATAL] %DLLNAME% not found under "%PROJECT%\bin".
    echo         Build the solution first, or run:  RunPipeline.bat /new
    goto :fail
)

REM --------------------------------------------- regenerate the .scr for this DLL
REM Keeping the script generated means the NETLOAD path can never go stale, and writing
REM UTF-8 via PowerShell preserves non-ASCII paths.
REM NOTE: no trailing blank line. A blank line is an ENTER at the Command prompt,
REM which repeats the previous command (HarvestBatch would run twice).
set "AEC_HARVEST_SCRIPT_DLL=%DLL%"
set "AEC_HARVEST_SCRIPT_OUT=%SCRIPT%"
powershell -NoProfile -Command "$ErrorActionPreference='Stop'; $dll=$env:AEC_HARVEST_SCRIPT_DLL; $out=$env:AEC_HARVEST_SCRIPT_OUT; $trusted=($env:AEC_HARVEST_TRUSTED -and $env:AEC_HARVEST_TRUSTED.Trim() -eq '1'); $q=[char]34; $lines=New-Object System.Collections.ArrayList; [void]$lines.Add('; AUTO-GENERATED by RunPipeline.bat - do not edit.'); if (-not $trusted) { [void]$lines.Add('SECURELOAD 0') }; [void]$lines.Add('NETLOAD ' + $q + $dll + $q); if (-not $trusted) { [void]$lines.Add('SECURELOAD 1') }; [void]$lines.Add('HarvestBatch'); [System.IO.File]::WriteAllText($out, (($lines -join [Environment]::NewLine) + [Environment]::NewLine), (New-Object System.Text.UTF8Encoding($false)))"
set "AEC_HARVEST_SCRIPT_DLL="
set "AEC_HARVEST_SCRIPT_OUT="
if errorlevel 1 (
    echo [FATAL] Could not generate Core Console script: "%SCRIPT%"
    goto :fail
)

REM The assembly reads these; nothing about output location is hardcoded in C#.
set "AEC_HARVEST_OUTPUT=%OUTPUT%"
set "AEC_HARVEST_ROOT=%ROOT%"

REM Build and validate the manifest before wiping prior fresh-mode outputs so a
REM manifest error leaves previous results intact.
powershell -NoProfile -ExecutionPolicy Bypass -File "%ROOT%\tools\build-manifest.ps1" -Root "%ROOT%" -Destination "%MANIFEST%" %RECURSE_ARG%
if errorlevel 1 (
    echo [FATAL] Could not build the manifest.
    goto :fail
)

REM A fresh run replaces results; /append keeps the per-drawing files *and* their verdicts,
REM which is what makes a resume possible: a drawing whose .ok, .csv and .attributes.csv
REM all survive is known finished and is not harvested again. A .fail is retried, because
REM /append is also the "carry on after a crash" mode.
if defined FRESH if exist "%CSV%" del /q "%CSV%"
if defined FRESH if exist "%ATTRCSV%" del /q "%ATTRCSV%"
if defined FRESH if exist "%TABLECSV%" del /q "%TABLECSV%"
if defined FRESH if exist "%METACSV%" del /q "%METACSV%"
if defined FRESH if exist "%XDATACSV%" del /q "%XDATACSV%"
if defined FRESH if exist "%NDJSON%" del /q "%NDJSON%"
if defined FRESH if exist "%ROWS%" rd /s /q "%ROWS%"
if defined FRESH if exist "%STATUSDIR%" rd /s /q "%STATUSDIR%"

REM ------------------------------------------------------------- reset counters
set /a TOTAL=0
set /a OK=0
set /a FAILED=0
set /a NORESULT=0

echo.
echo Console : %CONSOLE%
echo Assembly: %DLL%
echo Input   : %INPUT%%RECURSE%
echo Output  : %CSV%
echo Attributes: %ATTRCSV%
echo Rows    : %ROWS%
if defined FRESH (echo Mode    : fresh - per-drawing files reset) else (echo Mode    : append - finished drawings are kept, not re-harvested)
echo Timeout : %AEC_HARVEST_TIMEOUT% s per chunk, %AEC_HARVEST_CHUNK% drawings per process, %AEC_HARVEST_PARALLEL% at once
echo ---------------------------------------------------------------------------

REM ---------------------------------------------------------------- the engine
REM One process harvests a chunk of drawings as side databases. The helper owns the
REM process boundary: timeout, kill, and the .fail for a drawing that was in flight.
set "BATCHRC=0"
powershell -NoProfile -ExecutionPolicy Bypass -File "%ROOT%\tools\run-harvest-batch.ps1" ^
    -Root "%ROOT%" -Manifest "%MANIFEST%" -Script "%SCRIPT%" -Console "%CONSOLE%" ^
    -TimeoutSeconds %AEC_HARVEST_TIMEOUT% -ChunkSize %AEC_HARVEST_CHUNK% -Parallel %AEC_HARVEST_PARALLEL%
set "BATCHRC=%ERRORLEVEL%"
if "%BATCHRC%"=="1" (
    echo [FATAL] Batch supervisor aborted.
    goto :fail
)

REM Counts come from the manifest-scoped status summary written by the supervisor.
set "TOTAL=0"
set "OK=0"
set "FAILED=0"
set "AEC_HARVEST_COUNT_MANIFEST=%MANIFEST%"
set "AEC_HARVEST_COUNT_BATCH=%STATUSDIR%\_batch.json"
for /f "tokens=1,2,3" %%A in ('powershell -NoProfile -Command "$m=$env:AEC_HARVEST_COUNT_MANIFEST; $s=$env:AEC_HARVEST_COUNT_BATCH; $lines=@([IO.File]::ReadAllLines($m)|Where-Object{$_.Trim().Length -gt 0 -and -not $_.Trim().StartsWith('#')}); $t=$lines.Count; $ok=0; $fail=$t; if (Test-Path -LiteralPath $s -PathType Leaf) { try { $j=Get-Content -LiteralPath $s -Raw|ConvertFrom-Json; $ok=[int]$j.ok; $fail=$t-$ok } catch {} } elseif ($t -eq 0) { $fail=0 }; Write-Output ($t.ToString() + ' ' + $ok.ToString() + ' ' + $fail.ToString())"') do (
    set "TOTAL=%%A"
    set "OK=%%B"
    set "FAILED=%%C"
)
set "AEC_HARVEST_COUNT_MANIFEST="
set "AEC_HARVEST_COUNT_BATCH="

echo ---------------------------------------------------------------------------
echo DWGs processed : %TOTAL%
echo Succeeded      : %OK%
echo Failed         : %FAILED%

if %TOTAL%==0 (
    echo [WARN] No .dwg files found in "%INPUT%" - drop some test drawings in there.
    goto :summary
)

REM Only drawings in the manifest that reported matching schema .ok are merged.
powershell -NoProfile -ExecutionPolicy Bypass -File "%ROOT%\tools\merge-rows.ps1" -Root "%ROOT%" -Manifest "%MANIFEST%"
if errorlevel 1 (
    echo [FATAL] Merge failed.
    goto :fail
)

:summary
if exist "%CSV%" (
    for /f %%N in ('find /c /v "" ^< "%CSV%"') do echo CSV lines      : %%N
    echo CSV file       : %CSV%
) else (
    echo [WARN] No CSV was produced.
)
if exist "%ATTRCSV%" (
    for /f %%N in ('find /c /v "" ^< "%ATTRCSV%"') do echo Attribute lines: %%N
    echo Attribute file : %ATTRCSV%
)
if exist "%TABLECSV%" (
    for /f %%N in ('find /c /v "" ^< "%TABLECSV%"') do echo Table lines    : %%N
    echo Table file     : %TABLECSV%
)
if exist "%METACSV%" (
    for /f %%N in ('find /c /v "" ^< "%METACSV%"') do echo Metadata lines : %%N
    echo Metadata file  : %METACSV%
)
if exist "%XDATACSV%" (
    for /f %%N in ('find /c /v "" ^< "%XDATACSV%"') do echo XData lines    : %%N
    echo XData file     : %XDATACSV%
)
if exist "%NDJSON%" (
    for /f %%N in ('find /c /v "" ^< "%NDJSON%"') do echo NDJSON docs    : %%N
    echo NDJSON file    : %NDJSON%
)

if %FAILED% GTR 0 (
    echo [WARN] %FAILED% drawing^(s^) failed.
    echo        Per-drawing reason : "%STATUSDIR%\^<key^>.error.txt"
    echo        Batch-level reason : "%STATUSDIR%\_harvest*.error.txt"
    echo        Process log        : "%LOGS%\batch-*.log"
)

echo.
echo Done.
if not defined NOPAUSE pause

REM A non-zero exit is the only signal a caller (scheduled task, CI, another script)
REM can see. Without this, a run where every drawing failed still looks successful.
REM BATCHRC and the count come from the same status files, so they cannot disagree.
if %BATCHRC% NEQ 0 exit /b 2
if %FAILED% GTR 0 exit /b 2
exit /b 0

REM ===========================================================================
:usage
echo.
echo RunPipeline.bat  -  batch DWG data harvest
echo.
echo   /r        include sub-folders of Input_DWGs
echo   /append   keep finished per-drawing results and harvest only what is missing
echo   /new      rebuild the DLL before harvesting
echo   /q        do not pause at the end
echo.
echo   AEC_HARVEST_TIMEOUT  seconds per chunk before the process is killed (default 300)
echo   AEC_HARVEST_CHUNK    drawings per Core Console process (default 50)
echo   AEC_HARVEST_PARALLEL chunk processes at once (default 1, cap 16)
echo   AEC_HARVEST_NESTED=1       descend into nested blocks and resolved xrefs
echo                              (off by default: multiplies row counts)
echo   AEC_HARVEST_JSON=1         emit per-drawing JSON and merged Extracted_BOM.ndjson
echo   AEC_HARVEST_METADATA=1     emit drawing summary, layer, style and layout metadata
echo   AEC_HARVEST_XDATA=1        emit entity XData and ExtensionDictionary Xrecords
echo   AEC_HARVEST_CONFIG=path    path to declarative harvest.config.json filter/options
echo   AEC_HARVEST_TRUSTED=1      omit SECURELOAD 0/1 (when deployed under TRUSTEDPATHS)
echo   AEC_HARVEST_EXCEL_SAFE=1   prefix text that starts with = + - @ or a tab with an
echo                              apostrophe, so Excel does not treat it as a formula
echo                              (off by default: it changes real layer names)
echo   AEC_HARVEST_UTF8_BOM=1     write a UTF-8 BOM so Windows Excel decodes non-ASCII
echo                              text correctly (off by default: a BOM confuses parsers)
echo.
exit /b 0

:fail
echo.
echo Aborted.
if not defined NOPAUSE pause
exit /b 1
