# AEC Batch Data Harvester

[![ci](https://github.com/MahmmoudElkayal/aec-batch-data-harvester/actions/workflows/ci.yml/badge.svg)](https://github.com/MahmmoudElkayal/aec-batch-data-harvester/actions/workflows/ci.yml)

Headless batch data extraction for AutoCAD 2026 drawings. Point it at a folder of DWGs and
get two CSVs: one row per entity (blocks, polylines, lines, arcs, circles, text, solids) and
one row per block attribute. No AutoCAD window, no dialogs, and no modification of the
source files.

Built as an AutoCAD 2026 managed .NET plug-in that runs both inside the desktop product
(`NETLOAD` + `Extract_BOM`) and inside **AutoCAD Core Console** (`accoreconsole.exe`), which
is what makes unattended batch processing possible.

> **Release 1.0.0 (Schema 6).** Verified against the sample corpus (**6,748 entity rows and 219 attribute rows, 0 duplicates, 39–77 ms/drawing**), extended with `Dimension` and `Table` extractors (+ `Extracted_Tables.csv`), opt-in JSON/NDJSON (`AEC_HARVEST_JSON=1`), drawing metadata (`AEC_HARVEST_METADATA=1`), `XData`/`ExtensionDictionary` `Xrecord` extraction (`AEC_HARVEST_XDATA=1`), declarative config filtering (`AEC_HARVEST_CONFIG`), Autoloader `.bundle` packaging ([docs/packaging.md](docs/packaging.md)), and the native `.NET 10` CLI (`aec-harvest`). AEC vertical objects require that vertical's managed assemblies and are reported as explained proxies when absent.

---

## What it does

| | |
|---|---|
| **Reads** | DWG files without opening them in the AutoCAD UI |
| **Finds** | block references (`MInsertBlock` expanded, attributes & constants), `Table` (+ long-format cells), `Dimension`, `Polyline`, `Line`, `Arc`, `Circle`, `DBText`, `MText`, `Solid`, `Hatch`, generic `Curve` fallbacks, plus opt-in nested blocks/xrefs, drawing metadata, and `XData`/`Xrecord` custom data |
| **Writes** | `Extracted_BOM.csv` + `Extracted_Attributes.csv` (default), `Extracted_Tables.csv` (when tables exist), and opt-in `Extracted_Metadata.csv`, `Extracted_XData.csv`, `Extracted_BOM.ndjson` — RFC 4180, UTF-8 without BOM |
| **Never writes** | to the drawings themselves (`/readonly` + read-only transactions) |
| **Reports** | per-drawing success/failure, row and attribute counts, plus a per-drawing log |
| **Resumes** | `/append` skips drawings that already have rows *and* a verdict, and retries failures |

## Requirements

| Component | Version |
|---|---|
| AutoCAD | 2026 **Update 1.2+** (release 25.1, .NET 10). Verified on `25.1.179.0.0` |
| .NET SDK | 10.0 (to build) |
| OS | Windows x64 |
| Optional | ObjectARX 2026 SDK — not required; the three reference DLLs are taken from the AutoCAD install folder |

AutoCAD 2026 through 2026 Update 1.1 runs on .NET 8, not .NET 10. If you must support those
builds, multi-target `net8.0-windows;net10.0-windows`.

## Quick start

```bat
:: 1. build
dotnet build AEC_Batch_Data_Haravester.slnx

:: 2. drop DWGs into Input_DWGs\

:: 3. run
RunPipeline.bat
:: or use the native .NET 10 CLI orchestrator:
dotnet run --project AEC_Batch_Data_Haravester.Cli -c Release -- run --root . --parallel 2 --json --metadata --xdata
```

Results land in `Output\Extracted_BOM.csv` and `Output\Extracted_Attributes.csv` (plus `Extracted_Tables.csv` and opt-in `Extracted_BOM.ndjson`, `Extracted_Metadata.csv`, `Extracted_XData.csv`).

### Runner flags

```bat
RunPipeline.bat              :: harvest everything directly in Input_DWGs
RunPipeline.bat /r           :: ... including sub-folders
RunPipeline.bat /append      :: resume: keep finished drawings, retry failures
RunPipeline.bat /new         :: rebuild the DLL first
RunPipeline.bat /q           :: do not pause at the end
```

`/append` is a resume, not an append-to-one-file: finished per-drawing results stay, and
only drawings without a complete result are harvested again. The merged CSV is always
rebuilt from the per-drawing files, so it never contains a drawing twice.

### Environment switches

| Variable | Effect |
|---|---|
| `AEC_HARVEST_CHUNK` | drawings per Core Console process (default 50) |
| `AEC_HARVEST_TIMEOUT` | seconds per chunk before the process is killed (default 300) |
| `AEC_HARVEST_PARALLEL` | chunk processes running at once (default 1, cap 16). Each chunk is a full AutoCAD process |
| `AEC_HARVEST_NESTED=1` | descend into nested block definitions (and resolve xrefs), transforming coordinates and lengths into drawing space and recording `Container`/`Depth`/`IsXref`. Off by default |
| `AEC_HARVEST_JSON=1` | emit per-drawing single-line JSON (`Output\_rows\<key>.json`) and merged `Output\Extracted_BOM.ndjson` |
| `AEC_HARVEST_METADATA=1` | emit `DrawingMetadata` summary CSV and JSON (`Extracted_Metadata.csv` / `.metadata.json`) |
| `AEC_HARVEST_XDATA=1` | emit entity `XData` and `ExtensionDictionary` `Xrecord` entries (`Extracted_XData.csv`) |
| `AEC_HARVEST_CONFIG` | path to a declarative `harvest.config.json` (see [harvest.config.example.json](harvest.config.example.json)); env vars still take precedence |
| `AEC_HARVEST_TRUSTED=1` | omit `SECURELOAD 0`/`1` when deployed via `.bundle` under `TRUSTEDPATHS` (see [docs/packaging.md](docs/packaging.md)) |
| `AEC_HARVEST_EXCEL_SAFE=1` | prefix text starting with `= + - @` (ignoring leading whitespace) or a leading tab with `'` so Excel does not treat it as a formula. Text columns only; numeric columns are untouched. Off by default because it changes real layer names |
| `AEC_HARVEST_UTF8_BOM=1` | write a UTF-8 BOM (plugin and merge CSVs) so Windows Excel decodes non-ASCII text correctly. Off by default because parsers do not want one |

These switches are on only for the exact value `1`; `true` is treated as off, so a typo cannot
silently rewrite output.

The runner auto-detects the newest `Debug`/`Release` build, regenerates the Core Console
script so the `NETLOAD` path can never go stale, logs every drawing to `Logs\`, and prints a
processed / succeeded / failed summary.

### Running a single drawing by hand

```bat
"C:\Program Files\Autodesk\AutoCAD 2026\accoreconsole.exe" ^
    /i "Input_DWGs\MyDrawing.dwg" ^
    /s "Scripts\HarvestBatch.scr" ^
    /readonly  < nul
```

## Output schema

### `Output\Extracted_BOM.csv` — one row per entity

| Column | Meaning |
|---|---|
| `Drawing` | source DWG file name |
| `Space` | `Model` or `Paper` |
| `EntityType` | `Block`, `Polyline`, `Line`, `Arc`, `Circle`, `DBText`, `MText`, `Solid`, `Hatch`, `Dimension`, `Table`, or a fallback curve named after its DXF type (`Ellipse`, `Spline`, `Ray`, `Xline`, `Polyline`, …) |
| `Name` | block name; text content (`DBText`/`MText`); dimension override or style (`Dimension`); content summary (`Table`) |
| `BlockDefinition` | resolved definition name (blocks only; dynamic blocks resolve through `DynamicBlockTableRecord`) |
| `Layer` | object layer |
| `Handle` | DWG handle, for traceability back to the drawing |
| `Container` | block path that contains the row, `Name@Handle > Name@Handle`; blank at the top level |
| `Depth` | number of block references above the row; `0` at the top level |
| `IsXref` | `1` when the row is, or is inside, an external reference |
| `X` `Y` `Z` | insertion point / centre / start point, per type, in drawing coordinates |
| `Length` | curve length (polyline, line, arc, circle, fallback curves); blank where it has no meaning |
| `Area` | enclosed area for a closed polyline, circle, closed curve or hatch; blank for open geometry |
| `Unit` `UnitCode` | drawing `INSUNITS`, on every row |

```csv
Drawing,Space,EntityType,Name,BlockDefinition,Layer,Handle,Container,Depth,IsXref,X,Y,Z,Length,Area,Unit,UnitCode
Assembly Sample.dwg,Model,Line,,,0,A47,,0,0,90.927,60.400,0.000,89.927,,Undefined,0
Floor Plan Sample.dwg,Model,Polyline,,,E-B-MULL,3A,,0,0,,,,14.500,11.250,Inches,1
Floor Plan Sample.dwg,Model,Block,DR-36,DR-36,E-F-DOOR,6C,,0,0,2827.000,1911.000,0.000,,,Inches,1
```

`Area` is the drawing's square unit (the square of `Unit`). It is filled only where the CAD
engine defines one: a closed LWPOLYLINE, a circle, a closed curve such as a full ellipse or
closed spline, and a HATCH. An open polyline is a route, not an enclosure, so its cell stays
blank rather than becoming `0.000`.

### Curves and hatches the named extractors do not cover

One fallback extractor is registered on `Curve`, so 2D/3D polylines, ellipses, splines, rays,
xlines and helices are harvested without an extractor each. The registry walks from the
entity's class upward and stops at the first match, which is why `Line`, `Arc`, `Circle` and
LWPOLYLINE keep their specific rows. A ray or xline has no finite length and no area; those
cells stay blank while the row still records the object and its layer.

`Container`, `Depth` and `IsXref` describe where a row came from. They stay blank/`0` unless
nested traversal is on, so a default run's rows are unchanged by the column addition.

### Nested blocks and xrefs (opt-in)

Set `AEC_HARVEST_NESTED=1` to descend into block definitions. Every entity inside a
definition is reported with the insertion transform applied, so its point is a drawing
coordinate rather than a coordinate in the block's private space; lengths are scaled with the
transform as well. The ancestor chain is recorded, and the handle in it makes two placements of
the same inner definition distinguishable:

```csv
Drawing,Space,EntityType,Name,BlockDefinition,Layer,Handle,Container,Depth,IsXref,X,Y,Z,Length,Area,Unit,UnitCode
Plan.dwg,Model,Line,,,0,B21,Door@2A > Hinge@3B,2,0,101.500,99.000,0.000,4.000,,Millimeters,4
```

The switch is off by default because recursion multiplies rows on any drawing whose blocks
contain geometry, and because the same definition object is reached once per placement. A
self-referencing block cannot make the walk run forever: each path carries a visited set, and
the chain stops at eight levels.

Xrefs are marked even when traversal is off: `IsXref` comes from
`BlockTableRecord.IsFromExternalReference`, so the block row says it came from another file.
With `AEC_HARVEST_NESTED=1` the runner also calls `Database.ResolveXrefs`, because a side
database opened with `ReadDwgFile` has the xref record but none of its contents. If the xref
file is missing the resolution is skipped and the block row is still reported; the geometry is
simply unavailable. A row inside an xref carries `IsXref=1` and the xref in its `Container`.

### `Output\Extracted_Attributes.csv` — one row per block attribute

| Column | Meaning |
|---|---|
| `Drawing` | source DWG file name |
| `EntityHandle` | handle of the owning block reference — joins to `Extracted_BOM.csv` |
| `Container` | block path of the owning reference, same format as the entity file |
| `Tag` | attribute tag, verbatim (a tag of `#` occurs in the corpus) |
| `Value` | attribute text |
| `IsConstant` | `1` or `0`; constant values are read from the block definition |

```csv
Drawing,EntityHandle,Container,Tag,Value,IsConstant
Assembly Sample.dwg,12F5,,3,CE003902,0
```

Text and attribute values are written on one physical line: a raw newline is rendered as the
two characters `\n`, so the row count in the file, the status file and the supervisor agree.

Each drawing also gets `Output\_status\<key>.ok` or `.fail` containing a one-line JSON
verdict — this is what the runner uses for pass/fail, because Core Console's exit code is not
reliable. The status key is `Stem-<8 hex of SHA256(lower-cased relative path)>` with
`Stem` truncated to 40 characters (and a leading `#` prefixed with `_` so it cannot look
like a manifest comment), so two `Plan.dwg` files in different folders cannot collide. The
verdict also carries `schema` and `tool`, and `/append` refuses a verdict whose `schema`
differs from the engine's: a drawing extracted under older rules is re-run, never merged
with new rows under a silent assumption.

### Coverage — what was *not* extracted

The CSV contains only what the registry knows how to read. The status file says what it does
not:

```json
"unsupported":{"VIEWPORT":2},"unsupportedTotal":2
```

`VIEWPORT`, `ACAD_PROXY_ENTITY`, and any unmapped class are counted by DXF name, and the runner prints corpus-wide totals as `Skipped : VIEWPORT=8`. The sample corpus currently reports eight viewports and nothing else.

A proxy is different from a class the harvester has not implemented: it is an object whose
defining application is missing (an AEC vertical, a third-party add-on), so its geometry and
property data do not exist in the process at all. When the census sees one, the runner adds a
separate line naming the cause and both fixes:

```
Skipped : ACAD_PROXY_ENTITY=12
Proxies : 12 object(s) arrived as ACAD_PROXY_ENTITY.
          AEC verticals (Architecture, MEP, Civil 3D) store objects in their own
          classes. Without that vertical installed here, AutoCAD cannot read them:
          no geometry, no property sets, no schedules. Harvest the drawing where
          the vertical is installed, or export it to plain AutoCAD objects first.
```

## How it works

```
RunPipeline.bat                         supervisor
   ├─ build-manifest.ps1                key|path, one line per drawing
   ├─ up to AEC_HARVEST_PARALLEL chunk processes at once
   │    └─ for each chunk of AEC_HARVEST_CHUNK drawings
   │         └─ accoreconsole.exe /s <generated .scr> /l en-US  (stdin closed immediately; side DBs opened read-only)
   │              └─ HarvestBatch     (one process, many side databases)
   │                   ├─ read the chunk manifest
   │                   ├─ for each drawing: open as a side database
   │                   │    ├─ read-only Transaction
   │                   │    ├─ model space, then every paper layout
   │                   │    ├─ registry → extractor → entity rows + attribute rows
   │                   │    └─ temp-then-rename both per-drawing files
   │                   └─ write .ok only after the files exist
   ├─ kill a chunk on AEC_HARVEST_TIMEOUT; mark its in-flight drawing .fail
   ├─ combine the per-chunk _batch-<id>.json into _batch.json
   └─ merge-rows.ps1                    only drawings with .ok, sorted, byte-identical
```

Chunking exists because AutoCAD startup costs ~1.6 s while the work is ~40–80 ms per drawing:
opening side databases inside one session amortises the startup. The process boundary stays
as the isolation layer, so a crash costs at most one chunk, and the per-drawing results
already published are not lost. Parallel chunks are the same idea one level up: the three-
drawing corpus takes 6.9 s serially and 2.8 s with three chunks, because the cost is startup
and the drawings do not share state.

Two chunks cannot share the fixed-name files that describe a process. Each child is given
`AEC_HARVEST_CHUNK_ID` and writes `_status\_current-<id>.txt`, `_status\_batch-<id>.json`
and `_status\_harvest-<id>.error.txt`; the supervisor reads the marker matching the chunk it
killed and writes the combined `_batch.json`. Per-drawing outputs were already keyed by the
drawing, so they needed no change.

## Design notes (things that are easy to get wrong)

These were found by testing, not by reading the docs:

1. **A trailing blank line in a `.scr` repeats the last command.** A bare `Enter` at the
   `Command:` prompt re-runs the previous command, so the harvest command executed **twice**
   per drawing — exactly 2× the rows. The script must end without a blank line, and Core
   Console must be given `stdin` from `NUL` so it does not wait for input forever.
2. **Core Console swallows managed `Console.WriteLine`.** Its own banner reads
   `StdOutConsoleMode: processed-output: disabled`, and writes from .NET never reach the log.
   Hence the status files.
3. **`SECURELOAD` blocks `NETLOAD`** from any folder not in `TRUSTEDPATHS`. Set `SECURELOAD 0`
   in the script for development; for production put the DLL in a trusted path instead.
4. **Read-only guarantee** — manual single-drawing Core Console runs use `/readonly`, and the
   batch engine opens every side database with `FileShare.Read`, `CloseInput(true)`, and
   read-only transactions (`OpenMode.ForRead` everywhere).
5. **Never reference `AcMgd.dll`** in code that must run in Core Console, and always set
   `Copy Local = false` on `accoremgd` / `acdbmgd` or AutoCAD crashes on load.
6. **A side-database drawing has no `Document`.** Layout enumeration goes through the
   `BlockTable` (`IsLayout`), not `LayoutManager`, which is why paper space works in a batch.
7. **One bad drawing must be one `.fail`.** The engine catches per drawing; the supervisor
   kills a hung chunk and blames the drawing named in that chunk's `_status\_current-<id>.txt`,
   then resume runs only what did not report.
8. **A constant attribute is not on the block reference.** AutoCAD creates no `Attribute`
   for it — the definition is used for every insertion (bit 2 of DXF group 70). Reading only
   `BlockReference.AttributeCollection` drops every constant value; the definition's
   `AttributeDefinition`s with `Constant = true` must be read too.
9. **`MText.Text`, not `MText.Contents`.** `Contents` carries the formatting codes; `Text`
   is documented as "the contents with formatting removed".
10. **The engine learns its output folder from the environment, not from `-Root`.** The
    supervisor computes `-Root\Output` itself, so it must also pass `AEC_HARVEST_ROOT` and
    `AEC_HARVEST_OUTPUT` into the Core Console process. Without that, the engine falls back
    to a folder beside the plug-in DLL and the supervisor waits forever for status files
    that were written somewhere else - every drawing reported as "no status file" even
    though each one had been harvested.

## Repository layout

```
AEC_Batch_Data_Haravester.slnx          solution
AEC_Batch_Data_Haravester.Core/         the AutoCAD-free half (net10.0, no Autodesk reference)
    Core/                               rows, config, options, manifest, timeout verdict
    Output/                             CSV schemas, JSON/NDJSON sink, composite atomic sinks
    Reporting/                          status JSON, per-drawing files, batch summary
AEC_Batch_Data_Haravester.Cli/          native .NET 10 CLI orchestrator (`aec-harvest`)
AEC_Batch_Data_Haravester/              the plug-in (net10.0-windows)
    Commands/                           Extract_BOM and HarvestBatch entry points
    Extraction/                         scanner, extractors, metadata/XData readers (AutoCAD only)
packaging/                              Autoloader PackageContents.xml
harvest.config.example.json             declarative config & filter template
RunPipeline.bat                         supervisor (entry point)
Scripts/HarvestBatch.scr                Core Console script (auto-generated)
Input_DWGs/                             drop drawings here        (git-ignored)
Output/                                 CSVs/NDJSON, _rows, _status (git-ignored)
Logs/                                   per-chunk logs            (git-ignored)
dist/                                   packaged .bundle          (git-ignored)
tests/Harvest.Checks/                   dependency-free unit checks (70 checks)
tests/Harvest.FixtureBuilder/           test-only fixture generator command (AutoCAD only)
tests/golden/                           frozen output baseline
tools/                                  manifest, batch supervisor, merge, bundle, golden/tests
.github/workflows/ci.yml                builds core, checks, CLI, bundle & golden gates on CI
docs/packaging.md                       Autoloader .bundle, TRUSTEDPATHS & signing guide
docs/autocad-2026/                      study of the ObjectARX 2026 documentation set, plus
                                        harvest-api-research.md (sources behind each gap)
```

`docs/autocad-2026/README.md` is a full map of the AutoCAD 2026 / ObjectARX documentation:
45,844 pages indexed, 29 managed namespaces → 18,925 reference pages, plus platform and
execution-host constraints.

## Tests

```powershell
# AutoCAD-free core checks (also runs in CI):
dotnet build tests\Harvest.Checks\Harvest.Checks.csproj -c Release --nologo
tests\Harvest.Checks\bin\Release\net10.0\Harvest.Checks.exe
tests\Harvest.Checks\bin\Release\net10.0\Harvest.Checks.exe --self-test

# Full solution build + AutoCAD Core Console end-to-end suites (requires AutoCAD 2026):
dotnet build AEC_Batch_Data_Haravester.slnx -c Release --nologo
powershell -File tools\test-batch-engine.ps1      # throughput, isolation, resume, timeout, parallel
powershell -File tools\test-batch-integrity.ps1   # determinism, keys, .ok merge gate
powershell -File tools\test-failure-paths.ps1     # unreadable DWG, unwritable output, recovery
powershell -File tools\test-coverage.ps1          # census, attributes, join, paper space, nesting, area
powershell -File tools\capture-golden.ps1 -SkipRun -Check
```

The Core checks and `.NET 10` CLI build and run without AutoCAD. CI runs `Harvest.Checks` (plus `--self-test`), builds and verifies `aec-harvest` (`--version`, `validate-config`, `check-golden`), parses every PowerShell tool under both PowerShell 7 and Windows PowerShell 5.1, runs the manifest, merge, and bundle self-tests, enforces schema and 4-way version parity, and verifies every golden baseline file byte-for-byte against `tests/golden/summary.csv`.

## Roadmap & Packaging

All core `v1.0.0` roadmap features are now shipped: `Dimension` and `Table` extractors, opt-in JSON/NDJSON, drawing metadata, `XData`/`Xrecord` extraction, declarative configuration filters, the `aec-harvest` .NET CLI, and Autoloader `.bundle` packaging ([docs/packaging.md](docs/packaging.md)).

Remaining optional items are AEC vertical SDK support (`AecBaseMgd`, an install/licensing decision rather than a core defect) and Parquet/SQL database sinks if downstream pipelines require them.

## Branches

Merged feature branches are kept permanently. `feat/*` and `fix/*` stay on `origin` after
they are merged, as the record of how each change was built; nothing prunes them and
GitHub's "automatically delete head branches" setting is off. Do not delete them.

## License

MIT — see [LICENSE](LICENSE).
