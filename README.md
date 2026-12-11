# AEC Batch Data Harvester

[![ci](https://github.com/MahmmoudElkayal/aec-batch-data-harvester/actions/workflows/ci.yml/badge.svg)](https://github.com/MahmmoudElkayal/aec-batch-data-harvester/actions/workflows/ci.yml)

Headless batch data extraction for AutoCAD 2026 drawings. Point it at a folder of DWGs and
get structured CSVs and optional JSON/NDJSON: by default, `Extracted_BOM.csv` (covering 12
entity kinds: `Block`, `Polyline`, `Line`, `Arc`, `Circle`, `DBText`, `MText`, `Solid`,
`Hatch`, `Dimension`, `Table`, and generic fallback `Curve`s) and `Extracted_Attributes.csv`
(one row per block attribute), plus `Extracted_Tables.csv` automatically when tables are
present, and opt-in `Extracted_Metadata.csv`, `Extracted_XData.csv`, and
`Extracted_BOM.ndjson`. No AutoCAD window, no dialogs, and no modification of the source
files.

Built as an AutoCAD 2026 managed .NET 10 plug-in that runs both inside the desktop product
(`NETLOAD` + `Extract_BOM`) and inside **AutoCAD Core Console** (`accoreconsole.exe`),
driven by either `RunPipeline.bat` or the native `.NET 10` CLI (`aec-harvest`).

> **Release 1.0.0 (Schema 6).** Preserves the byte-identical 3-drawing golden baseline (**6,748 entity rows and 219 attribute rows, 0 duplicates, 39–77 ms/drawing**), extended with `Dimension` and `Table` extractors (+ `Extracted_Tables.csv`), opt-in JSON/NDJSON (`AEC_HARVEST_JSON=1`), drawing metadata (`AEC_HARVEST_METADATA=1`), `XData`/`ExtensionDictionary` `Xrecord` extraction (`AEC_HARVEST_XDATA=1`), declarative config filtering (`AEC_HARVEST_CONFIG`), Autoloader `.bundle` packaging ([docs/packaging.md](docs/packaging.md)), and the native `.NET 10` CLI (`aec-harvest`). AEC vertical objects require that vertical's managed assemblies and are reported as explained proxies when absent.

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

### Native .NET 10 CLI (`aec-harvest`)

`AEC_Batch_Data_Haravester.Cli` builds `aec-harvest.exe`, which provides a pure `.NET 10` orchestrator and validation CLI alongside `RunPipeline.bat`:

| Command | Purpose | Needs AutoCAD |
|---|---|---|
| `aec-harvest run` | Harvest DWGs via `accoreconsole.exe` chunks and merge outputs | Yes |
| `aec-harvest manifest` | Discover DWGs in `Input_DWGs` and write `Output\manifest.txt` | No |
| `aec-harvest merge` | Merge verified schema-6 `Output\_rows` files into `Output\Extracted_*` | No |
| `aec-harvest check-golden` | Verify `tests\golden\summary.csv` hashes (or `--compare-output` vs `Output\`) | No |
| `aec-harvest validate-config <path>` | Parse and validate a `harvest.config.json` filter/options file | No |
| `aec-harvest --version` | Print `aec-harvest 1.0.0 (schema 6)` | No |

Common `run` flags: `--root <dir>`, `--recurse` (`-r`), `--append`, `--parallel <1..16>`, `--chunk <n>`, `--timeout <s>`, `--config <path>`, `--nested`, `--json`, `--metadata`, `--xdata`, `--excel-safe`, `--bom`, `--trusted`, `--console <path>`, `--dll <path>`, `--manifest <path>`, `--script <path>`, and `--skip-merge`.

```powershell
# Harvest recursively with 4 parallel chunks and emit JSON, metadata, and XData:
dotnet run --project AEC_Batch_Data_Haravester.Cli -c Release -- `
  run --root . -r --parallel 4 --json --metadata --xdata

# Harvest using a declarative config and verify against the golden baseline:
aec-harvest run --root . --config harvest.config.example.json --trusted
aec-harvest check-golden --compare-output
```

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

### Declarative configuration (`harvest.config.json`)

Set `AEC_HARVEST_CONFIG=<path>` (or pass `--config <path>` to `aec-harvest run`) to filter entities/layers and set default switches in JSONC (comments and trailing commas allowed). See [harvest.config.example.json](harvest.config.example.json):

```jsonc
{
  "includeEntityTypes": [],   // e.g. ["Block", "Dimension", "Table"]
  "excludeEntityTypes": [],   // case-insensitive EntityType names
  "includeLayers": [],        // whitelist of layer names
  "excludeLayers": [],        // blacklist of layer names
  "includePaperSpace": true,  // set false to harvest Model space only
  "nested": false,
  "excelSafe": false,
  "utf8Bom": false,
  "json": false,
  "metadata": false,
  "xdata": false
}
```

Entity/layer filters and property names match case-insensitively, and explicit environment variables (`AEC_HARVEST_*=1` or `=0`) always take precedence over matching boolean defaults in the config file. Validate a config file offline before running a batch:

```powershell
aec-harvest validate-config harvest.config.example.json
```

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
| `Name` | block name; text content (`DBText`/`MText`); dimension override text or style (`Dimension`); first non-empty cell or style + `(RxC)` (`Table`) |
| `BlockDefinition` | resolved definition name (blocks only; dynamic blocks resolve through `DynamicBlockTableRecord`) |
| `Layer` | object layer |
| `Handle` | DWG handle, for traceability back to the drawing |
| `Container` | block path that contains the row, `Name@Handle > Name@Handle`; blank at the top level |
| `Depth` | number of block references above the row; `0` at the top level |
| `IsXref` | `1` when the row is, or is inside, an external reference |
| `X` `Y` `Z` | insertion point / centre / start point / `AlignmentPoint` (`DBText`) / `TextPosition` (`Dimension`) / `Position` (`Table`), in drawing coordinates |
| `Length` | curve length (`Polyline`, `Line`, `Arc`, `Circle`, fallback `Curve`s) or measured value for `Dimension` (drawing units; degrees for angular dimensions); blank where it has no meaning |
| `Area` | enclosed area for a closed polyline, circle, closed curve, or `Hatch`, plus bounding area (`Width × Height`) for `Table`; blank for open geometry |
| `Unit` `UnitCode` | drawing `INSUNITS`, on every row |

```csv
Drawing,Space,EntityType,Name,BlockDefinition,Layer,Handle,Container,Depth,IsXref,X,Y,Z,Length,Area,Unit,UnitCode
Assembly Sample.dwg,Model,Line,,,0,A47,,0,0,90.927,60.400,0.000,89.927,,Undefined,0
Floor Plan Sample.dwg,Model,Polyline,,,E-B-MULL,3A,,0,0,,,,14.500,11.250,Inches,1
Floor Plan Sample.dwg,Model,Block,DR-36,DR-36,E-F-DOOR,6C,,0,0,2827.000,1911.000,0.000,,,Inches,1
```

`Area` is the drawing's square unit (the square of `Unit`). It is filled only where the CAD
engine defines one: a closed LWPOLYLINE, a circle, a closed curve such as a full ellipse or
closed spline, and a HATCH, plus a `Table`'s bounding area (`Width × Height`). An open polyline is a route, not an enclosure, so its cell stays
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

### `Output\Extracted_Tables.csv` — one row per non-empty table cell

Emitted automatically whenever any harvested drawing contains AutoCAD `Table` entities (per-drawing `Output\_rows\<key>.tables.csv` merged into `Output\Extracted_Tables.csv`). Even with `AEC_HARVEST_NESTED=1`, `DrawingScanner` skips AutoCAD's internal `*T...` graphics block so table geometry is not duplicated.

| Column | Meaning |
|---|---|
| `Drawing` | source DWG file name |
| `EntityHandle` | handle of the owning `Table` entity — joins to `Extracted_BOM.csv` |
| `Container` | block path of the owning table (`Name@Handle > ...`); blank at the top level |
| `Row` | 0-based row index |
| `Column` | 0-based column index |
| `Text` | single-line cell text (`FormatOption.IgnoreMtextFormat`) |
| `IsMerged` | `1` when the cell is the top-left anchor of a merged range (spanned continuation cells are omitted), otherwise `0` |

### `Output\Extracted_Metadata.csv` & `_rows\<key>.metadata.json` (`AEC_HARVEST_METADATA=1` / `--metadata`)

Writes one summary row per drawing to `Output\_rows\<key>.metadata.csv` (merged into `Output\Extracted_Metadata.csv`) plus a full structured JSON document at `Output\_rows\<key>.metadata.json`:

- **CSV columns (17):** `Drawing`, `Unit`, `UnitCode`, `DwgVersion`, `Title`, `Subject`, `Author`, `LastSavedBy`, `RevisionNumber`, `LayerCount`, `LayoutCount`, `TextStyleCount`, `DimStyleCount`, `ExtMinX`, `ExtMinY`, `ExtMaxX`, `ExtMaxY`
- **Companion JSON (`<key>.metadata.json`):** includes `layers` (`name`, `isOff`, `isFrozen`, `isLocked`, `isPlottable`, `color`, `linetype`, `description`), `layouts`, `textStyles`, `dimStyles`, `customProperties`, and 3D `extMin` / `extMax` objects

### `Output\Extracted_XData.csv` (`AEC_HARVEST_XDATA=1` / `--xdata`)

Extracts entity `XData` (`ResultBuffer`) and `ExtensionDictionary` `Xrecord` entries (recursing sub-dictionaries up to depth 3) into `Output\_rows\<key>.xdata.csv` and merged `Output\Extracted_XData.csv`:

| Column | Meaning |
|---|---|
| `Drawing` | source DWG file name |
| `EntityHandle` | handle of the owning entity |
| `Container` | block path when extracted from inside a nested block or xref |
| `Source` | `XData` or `Xrecord` |
| `AppOrDict` | registered application name (`XData`) or slash-delimited dictionary/Xrecord path (`Xrecord`) |
| `Index` | 0-based value index within the buffer/record |
| `DxfCode` | numeric DXF group code |
| `Value` | formatted single-line value (`Point3d`, `Point2d`, finite numbers, hex bytes, or string) |

### `Output\Extracted_BOM.ndjson` & `_rows\<key>.json` (`AEC_HARVEST_JSON=1` / `--json`)

Writes one single-line, BOM-less UTF-8 JSON document per drawing (`Output\_rows\<key>.json`) and concatenates verified documents into `Output\Extracted_BOM.ndjson`. Each document carries:

- Drawing summary fields: `schema`, `tool`, `drawing`, `unit`, `unitCode`, `rowsWritten`, `attributesWritten`, `tableCellsWritten`, `customDataWritten`, `skipped`, `unsupported`
- Arrays / nested objects: `entities`, `attributes`, `tableCells`, `customData`, and `metadata` (`null` unless `AEC_HARVEST_METADATA=1` / `--metadata` is also enabled)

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
RunPipeline.bat  /  aec-harvest run     supervisor
   ├─ build-manifest.ps1 / ManifestBuilder   key|path, one line per drawing
   ├─ up to AEC_HARVEST_PARALLEL chunk processes at once
   │    └─ for each chunk of AEC_HARVEST_CHUNK drawings
   │         └─ accoreconsole.exe /s <generated .scr> /l en-US  (stdin closed immediately; side DBs opened read-only)
   │              └─ HarvestBatch     (one process, many side databases)
   │                   ├─ read the chunk manifest & AEC_HARVEST_CONFIG filter
   │                   ├─ for each drawing: open as a side database
   │                   │    ├─ read-only Transaction
   │                   │    ├─ model space, then every paper layout (if included)
   │                   │    ├─ registry → extractors → entities, attributes, table cells
   │                   │    ├─ optional DrawingMetadataReader & CustomDataReader
   │                   │    └─ temp-then-rename per-drawing CSVs (.tables/.metadata/.xdata) & .json
   │                   └─ write .ok only after all published files exist
   ├─ kill a chunk on AEC_HARVEST_TIMEOUT; mark in-flight .fail & retry survivors
   ├─ combine per-chunk _batch-<id>.json into _batch.json
   └─ merge-rows.ps1 / OutputMerger     only schema-6 .ok drawings → Extracted_* CSVs & .ndjson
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

## Packaging & trusted deployment

Package the plug-in as an Autodesk Autoloader `.bundle` so both AutoCAD Desktop and Core Console can discover `Extract_BOM` and `HarvestBatch` via `LoadOnCommandInvocation="True"` without disabling `SECURELOAD`:

```powershell
dotnet build AEC_Batch_Data_Haravester.slnx -c Release
powershell -NoProfile -ExecutionPolicy Bypass -File tools\build-bundle.ps1
# Optional Authenticode signing:
powershell -NoProfile -ExecutionPolicy Bypass -File tools\build-bundle.ps1 -SignCertThumbprint <SHA1_THUMBPRINT>
```

Deploy `dist\AEC_Batch_Data_Haravester.bundle` to `%ProgramData%\Autodesk\ApplicationPlugins\AEC_Batch_Data_Haravester.bundle`, add its `Contents\2026\` directory to `TRUSTEDPATHS` (or sign the DLLs), and run with `AEC_HARVEST_TRUSTED=1` or `aec-harvest run --trusted`. See [docs/packaging.md](docs/packaging.md) and [packaging/PackageContents.xml](packaging/PackageContents.xml) for details.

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

[docs/autocad-2026/README.md](docs/autocad-2026/README.md) is a full map of the AutoCAD 2026 / ObjectARX documentation:
45,844 pages indexed, 29 managed namespaces → 18,925 reference pages, plus platform and
execution-host constraints. For the full test suite breakdown and frozen baseline policy, see
[tests/README.md](tests/README.md) and [tests/golden/README.md](tests/golden/README.md).

## Tests

```powershell
# AutoCAD-free core checks, CLI checks & PowerShell self-tests (also runs in CI):
dotnet build tests\Harvest.Checks\Harvest.Checks.csproj -c Release --nologo
tests\Harvest.Checks\bin\Release\net10.0\Harvest.Checks.exe
tests\Harvest.Checks\bin\Release\net10.0\Harvest.Checks.exe --self-test

dotnet build AEC_Batch_Data_Haravester.Cli\AEC_Batch_Data_Haravester.Cli.csproj -c Release --nologo
AEC_Batch_Data_Haravester.Cli\bin\Release\net10.0\aec-harvest.exe --version
AEC_Batch_Data_Haravester.Cli\bin\Release\net10.0\aec-harvest.exe validate-config harvest.config.example.json
AEC_Batch_Data_Haravester.Cli\bin\Release\net10.0\aec-harvest.exe check-golden

powershell -NoProfile -ExecutionPolicy Bypass -File tools\build-manifest.ps1 -SelfTest
powershell -NoProfile -ExecutionPolicy Bypass -File tools\merge-rows.ps1 -SelfTest
powershell -NoProfile -ExecutionPolicy Bypass -File tools\build-bundle.ps1 -SelfTest

# Full solution build + AutoCAD Core Console end-to-end suites (requires AutoCAD 2026):
dotnet build AEC_Batch_Data_Haravester.slnx -c Release --nologo
powershell -File tools\test-batch-engine.ps1      # throughput, isolation, resume, timeout, parallel
powershell -File tools\test-batch-integrity.ps1   # determinism, keys, .ok merge gate
powershell -File tools\test-failure-paths.ps1     # unreadable DWG, unwritable output, recovery
powershell -File tools\test-coverage.ps1          # census, attributes, join, dimensions, tables, JSON/metadata/XData, filters, CLI parity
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
