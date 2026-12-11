using System;
using System.IO;
using System.Text;

namespace AEC_Batch_Data_Haravester.Core
{
    /// <summary>
    /// The environment-resolved settings that are the same for every drawing in a chunk:
    /// where output goes, and which opt-in switches are on.
    ///
    /// Resolved once per chunk process rather than once per drawing. The old code read the
    /// environment for every drawing, so a value that changed mid-run could produce rows
    /// under one rule and a status file under another - and every drawing paid for the
    /// lookups.
    /// </summary>
    public sealed record HarvestProcessSettings(
        string OutputFolder,
        bool ExcelSafe,
        bool Utf8Bom,
        bool IncludeNestedBlocks,
        bool EmitJson = false,
        bool EmitMetadata = false,
        bool EmitCustomData = false,
        HarvestFilter? Filter = null);

    /// <summary>
    /// Everything one harvest run needs, resolved from the environment exactly once.
    ///
    /// The old code resolved the output folder twice - once when appending rows, once when
    /// writing the status file - so the two could disagree if the environment changed
    /// between them, and neither was injectable in a test.
    /// </summary>
    public sealed class HarvestOptions
    {
        public const string OutputFolderVariable = "AEC_HARVEST_OUTPUT";
        public const string RootFolderVariable = "AEC_HARVEST_ROOT";
        public const string KeyVariable = "AEC_HARVEST_KEY";

        /// <summary>
        /// Opt-in Excel formula guard. Off by default because it alters real values: the
        /// measured corpus uses "+", "-" and "@" as legal leading characters of layer
        /// names, so prefixing them with an apostrophe changes what the drawing says.
        /// </summary>
        public const string ExcelSafeVariable = "AEC_HARVEST_EXCEL_SAFE";

        /// <summary>
        /// Opt-in UTF-8 BOM. Windows Excel reads BOM-less UTF-8 as the local ANSI code
        /// page, so a file with non-ASCII text can look wrong; parsers do not need it.
        /// </summary>
        public const string Utf8BomVariable = "AEC_HARVEST_UTF8_BOM";

        /// <summary>Set by the supervisor to the chunk manifest the engine should process.</summary>
        public const string BatchManifestVariable = "AEC_HARVEST_BATCH";

        /// <summary>
        /// Set by the supervisor to the id of this chunk process. It suffixes the
        /// fixed-name files a supervisor reads - the current-drawing marker, the chunk
        /// summary and the chunk-level diagnostic - so two chunks running at once cannot
        /// overwrite each other's. Blank in a single-chunk run, which keeps the historical
        /// names.
        /// </summary>
        public const string ChunkIdVariable = "AEC_HARVEST_CHUNK_ID";

        /// <summary>
        /// Opt-in nested block traversal. Off by default because it multiplies rows on a
        /// drawing whose blocks contain geometry, and because an inner definition object
        /// is reached once per placement. On for exactly "1", like every other switch.
        /// </summary>
        public const string NestedBlocksVariable = "AEC_HARVEST_NESTED";

        /// <summary>Opt-in structured per-drawing JSON output (and merged NDJSON).</summary>
        public const string JsonVariable = "AEC_HARVEST_JSON";

        /// <summary>Opt-in drawing summary info, layers, styles and layouts export.</summary>
        public const string MetadataVariable = "AEC_HARVEST_METADATA";

        /// <summary>Opt-in XData and ExtensionDictionary Xrecord extraction.</summary>
        public const string XDataVariable = "AEC_HARVEST_XDATA";

        /// <summary>Path to a JSON configuration file (<see cref="HarvestConfig"/>).</summary>
        public const string ConfigVariable = "AEC_HARVEST_CONFIG";

        public const string OutputFileName = "Extracted_BOM.csv";
        public const string StatusFolderName = "_status";
        public const string RowsFolderName = "_rows";

        /// <summary>
        /// Where a failure that has no key to name itself is explained. Fixed name, so the
        /// supervisor can look for exactly one file; no key can collide with it because
        /// every key ends in -&lt;8 hex&gt;. A chunk id suffixes it, for the same reason it
        /// suffixes the marker: concurrent chunks must not overwrite the explanation.
        /// </summary>
        public static string DiagnosticFileName => "_harvest" + ChunkIdSuffix + ".error.txt";

        /// <summary>
        /// The drawing the engine is working on, so a killed process can be blamed on one
        /// drawing instead of the whole chunk. Fixed name, same collision argument, plus the
        /// chunk id so each concurrent chunk has its own marker.
        /// </summary>
        public static string CurrentMarkerFileName => "_current" + ChunkIdSuffix + ".txt";

        /// <summary>
        /// What the engine did, in one JSON object: counts and engine time. Read by the
        /// supervisor's summary and by the Phase 4 acceptance check. Per chunk when parallel
        /// chunks run; the supervisor writes the combined <c>_batch.json</c>.
        /// </summary>
        public static string BatchSummaryFileName => "_batch" + ChunkIdSuffix + ".json";

        /// <summary>
        /// <c>-&lt;id&gt;</c> when the supervisor set a chunk id, otherwise empty. Only
        /// characters that are safe in a file name survive, because the id is spliced into
        /// three of them. The safe part is capped so a pathological id cannot push a file
        /// name past the platform limit.
        /// </summary>
        public static string ChunkIdSuffix
        {
            get
            {
                string? id = Environment.GetEnvironmentVariable(ChunkIdVariable);
                if (string.IsNullOrWhiteSpace(id))
                {
                    return string.Empty;
                }

                var safe = new StringBuilder();
                foreach (char c in id!.Trim())
                {
                    if (safe.Length == 32)
                    {
                        break;
                    }

                    if (char.IsLetterOrDigit(c) || c == '-' || c == '_')
                    {
                        safe.Append(c);
                    }
                }

                return safe.Length == 0 ? string.Empty : "-" + safe;
            }
        }

        private HarvestOptions(
            string outputFolder,
            string key,
            bool excelSafe,
            bool utf8Bom,
            bool nestedBlocks,
            bool emitJson,
            bool emitMetadata,
            bool emitCustomData,
            HarvestFilter filter)
        {
            OutputFolder = outputFolder;
            Key = key;
            ExcelSafe = excelSafe;
            Utf8Bom = utf8Bom;
            IncludeNestedBlocks = nestedBlocks;
            EmitJson = emitJson;
            EmitMetadata = emitMetadata;
            EmitCustomData = emitCustomData;
            Filter = filter;
        }

        /// <summary>Where rows and status files go. Never empty.</summary>
        public string OutputFolder { get; }

        /// <summary>
        /// The name stem shared by this drawing's status file and its row file, supplied by
        /// the batch supervisor in <see cref="KeyVariable"/>.
        ///
        /// The plugin never derives it. Deriving it here and again in the BAT was two
        /// implementations of one rule that agreed by luck; the supervisor now owns it, so
        /// there is one answer to "which files belong to this drawing".
        /// </summary>
        public string Key { get; }

        /// <summary>Prefix a text field that starts with = + - @ or a tab, for Excel.</summary>
        public bool ExcelSafe { get; }

        /// <summary>Write a UTF-8 BOM at the start of each CSV file.</summary>
        public bool Utf8Bom { get; }

        /// <summary>Descend into block definitions and report the geometry they contain.</summary>
        public bool IncludeNestedBlocks { get; }

        /// <summary>Write structured JSON alongside CSV.</summary>
        public bool EmitJson { get; }

        /// <summary>Write drawing-level metadata CSV and JSON files.</summary>
        public bool EmitMetadata { get; }

        /// <summary>Extract entity XData and ExtensionDictionary Xrecords.</summary>
        public bool EmitCustomData { get; }

        /// <summary>Declarative entity/layer/space filter applied during scan.</summary>
        public HarvestFilter Filter { get; }

        public string StatusFolder => Path.Combine(OutputFolder, StatusFolderName);

        public string RowsFolder => Path.Combine(OutputFolder, RowsFolderName);

        /// <summary>
        /// Reads the environment, or throws. A missing key fails the drawing: falling back
        /// to the drawing name would silently reintroduce collisions between two folders
        /// holding the same file name, which is the whole reason the key exists.
        /// </summary>
        public static HarvestOptions FromEnvironment()
        {
            string? key = Environment.GetEnvironmentVariable(KeyVariable);
            if (string.IsNullOrWhiteSpace(key))
            {
                throw new InvalidOperationException(
                    KeyVariable + " is not set. The batch supervisor owns the status key, "
                    + "and the plugin will not invent one from the drawing name.");
            }

            return FromKey(key!, ResolveProcessSettings());
        }

        /// <summary>
        /// One drawing in a batch: the key comes from the manifest line rather than the
        /// environment, because one process now harvests many drawings.
        /// </summary>
        public static HarvestOptions FromKey(string key)
        {
            return FromKey(key, ResolveProcessSettings());
        }

        /// <summary>
        /// One drawing, with the chunk-wide settings already resolved. The key is trimmed
        /// and validated by <see cref="HarvestKey"/>; an unusable key throws rather than
        /// producing a status file under a name the supervisor will never look for.
        /// </summary>
        public static HarvestOptions FromKey(string key, HarvestProcessSettings settings)
        {
            ArgumentNullException.ThrowIfNull(settings);

            if (!HarvestKey.TryValidate(key, out string normalizedKey, out string? error))
            {
                throw new InvalidOperationException(
                    "unusable harvest key '" + key + "': " + error);
            }

            return new HarvestOptions(
                settings.OutputFolder,
                normalizedKey,
                settings.ExcelSafe,
                settings.Utf8Bom,
                settings.IncludeNestedBlocks,
                settings.EmitJson,
                settings.EmitMetadata,
                settings.EmitCustomData,
                settings.Filter ?? HarvestFilter.All);
        }

        /// <summary>
        /// Reads the chunk-wide switches once. <see cref="BatchRunner"/> calls this per
        /// chunk process, so every drawing in a chunk is formatted and placed identically.
        /// Explicit environment variables override matching defaults from <see cref="ConfigVariable"/>.
        /// </summary>
        public static HarvestProcessSettings ResolveProcessSettings()
        {
            string? configPath = Environment.GetEnvironmentVariable(ConfigVariable);
            HarvestConfig? config = string.IsNullOrWhiteSpace(configPath)
                ? null
                : HarvestConfig.LoadFile(configPath!);

            return new HarvestProcessSettings(
                ResolveOutputFolder(),
                ResolveSwitch(ExcelSafeVariable, config?.ExcelSafe),
                ResolveSwitch(Utf8BomVariable, config?.Utf8Bom),
                ResolveSwitch(NestedBlocksVariable, config?.Nested),
                ResolveSwitch(JsonVariable, config?.Json),
                ResolveSwitch(MetadataVariable, config?.Metadata),
                ResolveSwitch(XDataVariable, config?.XData),
                HarvestFilter.FromConfig(config));
        }

        /// <summary>
        /// A switch is on only for the value "1" (when explicitly set in the environment),
        /// or when enabled by the loaded config if unset in the environment.
        /// </summary>
        private static bool ResolveSwitch(string variable, bool? configDefault)
        {
            string? raw = Environment.GetEnvironmentVariable(variable);
            if (raw is not null)
            {
                return string.Equals(raw.Trim(), "1", StringComparison.Ordinal);
            }

            return configDefault == true;
        }

        /// <summary>
        /// AEC_HARVEST_OUTPUT wins; then AEC_HARVEST_ROOT\Output;
        /// otherwise an Output folder beside the loaded assembly.
        ///
        /// The result is trimmed and made absolute here, once, so a relative value cannot
        /// mean two different folders depending on the process's current directory at the
        /// moment each caller reads it.
        /// </summary>
        public static string ResolveOutputFolder()
        {
            string? fromEnvironment = Environment.GetEnvironmentVariable(OutputFolderVariable)?.Trim();
            if (!string.IsNullOrWhiteSpace(fromEnvironment))
            {
                return Path.GetFullPath(fromEnvironment);
            }

            string? root = Environment.GetEnvironmentVariable(RootFolderVariable)?.Trim();
            if (!string.IsNullOrWhiteSpace(root))
            {
                return Path.GetFullPath(Path.Combine(root, "Output"));
            }

            string assemblyDirectory =
                Path.GetDirectoryName(typeof(HarvestOptions).Assembly.Location)
                ?? Directory.GetCurrentDirectory();

            return Path.GetFullPath(Path.Combine(assemblyDirectory, "Output"));
        }
    }
}
