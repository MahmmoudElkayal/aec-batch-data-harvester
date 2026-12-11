# Tests

Three layers, all runnable offline. None needs a NuGet feed.

| Folder | What it is | Needs AutoCAD |
|---|---|---|
| `golden/` | The pipeline's output frozen as a baseline; every phase is diffed against it | Yes, to re-capture |
| `Harvest.Checks/` | A console program that checks the pure logic and the CSV/JSON format | No |
| `../tools/test-*.ps1` | End-to-end suites that drive the real pipeline through Core Console | Yes |

---

## `golden/` - behaviour

The reference output of the real pipeline: one entity CSV and one attribute CSV per drawing.
See [golden/README.md](golden/README.md) for what the files are and when they may change.

```powershell
# harvest, then split both merged CSVs into one file per drawing
powershell -NoProfile -ExecutionPolicy Bypass -File tools\capture-golden.ps1

# compare only, write nothing; exit 2 means the output drifted
powershell -NoProfile -ExecutionPolicy Bypass -File tools\capture-golden.ps1 -Check
```

A behaviour-preserving change must leave these files byte-identical. A change that is
*supposed* to alter the output ends by re-capturing them, after the diff has been read.
See [golden/README.md](golden/README.md) for the re-capture history (most recently schema 5).

---

## `Harvest.Checks/` - format and policy

A plain console program, not a test framework: `dotnet restore` for xunit/mstest hangs on
this machine, and a harness that cannot run is worse than none. It references the pure
Core library (`AEC_Batch_Data_Haravester.Core`) and reaches its `internal` members, so the
checks run on any platform without an AutoCAD installation.

```powershell
dotnet build tests\Harvest.Checks\Harvest.Checks.csproj -c Release
tests\Harvest.Checks\bin\Release\net10.0\Harvest.Checks.exe
```

Exit code `0` = every check passed, `1` = at least one failed. Each failure prints what was
expected and what happened. 70 checks today.

What it covers:

| Area | Checks |
|---|---|
| Model space guard | an unresolved id throws and names the drawing; a resolved one does not throw |
| Status JSON | parses; success carries rows/attrs/skipped/ms/units/unitCode/schema/tool/unsupported; failure omits the units; null strings escape safely; a hostile drawing name survives; the payload is one line |
| Unsupported census | counts accumulate by class, merge across layouts, never drop blanks, and publish read-only dictionaries |
| CSV escaping | plain values unquoted, comma/quote/newline quoted, quotes doubled, empty stays empty; row formatters flatten raw line breaks across text columns |
| Numbers | invariant culture, three decimals, `NaN`/`Infinity` render empty and `-0.0` normalizes |
| Excel guard | prefixes `= + - @` and tab (even after leading whitespace), is off by default, and never touches a numeric column |
| Environment switches | on only for the exact value `1`; `"true"` stays off; process settings parsed once |
| Status keys | read verbatim; a missing or blank key throws; unusable, traversal, control-char and reserved device names rejected centrally; `HarvestKey.Compute` matches `build-manifest.ps1` cross-platform |
| Batch manifest | `key\|path` parsing, UTF-8 BOM strip, duplicate key & duplicate path rejection, reserved/control-char/path-component rules |
| Timeout verdict | marker selects the blamed drawing; a reported drawing is never blamed |
| Batch summary | counts and per-drawing engine time parse; an empty chunk has no divide by zero |
| Parallel chunk files | chunk id suffixes verdict/marker/summary files and sanitises/caps long ids |
| Config and filter | `HarvestConfig.Parse`/`LoadFile` JSONC parsing and error handling; `HarvestFilter` case-insensitive type/layer/paper-space filtering; env-var override precedence |
| Schema & formatters | header names unique and non-blank across entities, attributes, tables (`TableCellCsvFormatter`), custom data (`CustomDataCsvFormatter`), and metadata (`MetadataCsvFormatter`); schema 6 / version `1.0.0` |
| Sink and status files | `ExcelSafe` flows through `CsvRowSink`; `JsonRowSink` & `CompositeRowSink` emit single-line BOM-less UTF-8 JSON with `NaN` as `null` and clean stale optional files; `Complete()` is idempotent; incomplete sink disposes temp files cleanly; `FileStatusReporter` writes `.rows` before `.ok`, cleans stale verdicts on `Failure`, and `Clear` removes all |

The schema checks are the point of the folder: a column added to the header but not to the
row (or the reverse) is a silent schema break that no drawing will complain about.

### Proving the runner can fail

```powershell
tests\Harvest.Checks\bin\Release\net10.0\Harvest.Checks.exe --self-test
```

Runs one deliberately failing check and confirms it is reported. Without this, "70 passed"
could equally mean the checks never ran.

---

## End-to-end suites

All of these run the real `RunPipeline.bat`, leave the tree in a clean freshly-harvested
state, and exit non-zero on the first failed assertion.

| Script | Property |
|---|---|
| `tools/test-batch-engine.ps1` | many drawings per process; golden parity; `.fail` isolation; resume re-runs nothing finished; a timed-out chunk is killed and blamed on the right drawing; recovery restores the baseline |
| `tools/test-batch-integrity.ps1` | two identical runs produce identical bytes; two `Plan.dwg` files stay separate; reserved names are refused; keys are stable when a drawing is added; a killed run publishes nothing partial; a row file without `.ok` is not merged - asserted directly for both file families |
| `tools/test-failure-paths.ps1` | a truncated DWG is one `.fail` with the full trace; an unwritable output folder fails every drawing and says why; the clean run recovers with no stale failure files |
| `tools/test-coverage.ps1` | row counts match the census per drawing and type; 219 attributes on 144 references; attribute handle resolution; paper space, non-uniform scale, `Circle` `Area`, layer-0 inheritance, `Dimension`, `Table`, JSON/metadata/XData, declarative config filter, dynamic blocks, `aec-harvest` CLI golden parity; every `EntityKind` has one extractor and one registration |
| `tools/build-manifest.ps1 -SelfTest` | key generation/escaping (`#`-prefix and illegal characters), determinism across `-Root .` vs absolute paths, duplicate filename disambiguation, reparse-point safety |
| `tools/merge-rows.ps1 -SelfTest` | manifest-scoped merging, `.tables.csv` and `.json` -> `Extracted_BOM.ndjson` merging, unreferenced `_rows` exclusion, CRLF output without BOM, header mismatch atomicity |
| `tools/build-bundle.ps1 -SelfTest` | `.bundle` packaging layout, `PackageContents.xml` validation, version parity, and rejection of Autodesk SDK assemblies |

They are intentionally sequential: they share `Output\` and `Input_DWGs\`.
