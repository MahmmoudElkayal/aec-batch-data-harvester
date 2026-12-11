using System;
using System.Globalization;
using AEC_Batch_Data_Haravester.Core;

namespace AEC_Batch_Data_Haravester.Cli
{
    public static class Program
    {
        public static int Main(string[] args)
        {
            if (args.Length == 0 || HasFlag(args, "-h", "--help", "/?"))
            {
                PrintHelp();
                return 0;
            }

            if (HasFlag(args, "--version", "-v"))
            {
                Console.WriteLine($"aec-harvest {HarvestSchema.ToolVersion} (schema {HarvestSchema.Version})");
                return 0;
            }

            string command = args[0].ToLowerInvariant();
            string[] rest = args.Length > 1 ? args[1..] : Array.Empty<string>();

            try
            {
                return command switch
                {
                    "manifest" => RunManifest(rest),
                    "merge" => RunMerge(rest),
                    "check-golden" => RunCheckGolden(rest),
                    "validate-config" => RunValidateConfig(rest),
                    "run" => RunBatch(rest),
                    _ => UnknownCommand(args[0])
                };
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Console.Error.WriteLine("[FATAL] " + ex.Message);
                return 1;
            }
        }

        private static int RunManifest(string[] args)
        {
            string root = GetValue(args, "--root") ?? ".";
            string? destination = GetValue(args, "--destination");
            bool recurse = HasFlag(args, "--recurse", "-r");
            return ManifestBuilder.Build(root, destination, recurse);
        }

        private static int RunMerge(string[] args)
        {
            string root = GetValue(args, "--root") ?? ".";
            string? manifest = GetValue(args, "--manifest");
            bool? bom = HasFlag(args, "--bom") ? true : null;
            return OutputMerger.Merge(root, manifest, HarvestSchema.Version, bom);
        }

        private static int RunCheckGolden(string[] args)
        {
            string root = GetValue(args, "--root") ?? ".";
            string? golden = GetValue(args, "--golden");
            bool compareOutput = HasFlag(args, "--compare-output");
            return GoldenVerifier.Verify(root, golden, compareOutput);
        }

        private static int RunValidateConfig(string[] args)
        {
            if (args.Length == 0 || args[0].StartsWith("-", StringComparison.Ordinal))
            {
                Console.Error.WriteLine("Usage: aec-harvest validate-config <config.json>");
                return 1;
            }

            HarvestConfig config = HarvestConfig.LoadFile(args[0]);
            _ = HarvestFilter.FromConfig(config);
            Console.WriteLine(
                $"Config OK: {config.IncludeEntityTypes.Length} include types, "
                + $"{config.ExcludeEntityTypes.Length} exclude types, "
                + $"{config.IncludeLayers.Length} include layers, "
                + $"{config.ExcludeLayers.Length} exclude layers, "
                + $"paperSpace={config.IncludePaperSpace}");
            return 0;
        }

        private static int RunBatch(string[] args)
        {
            var opts = new RunOptions
            {
                Root = GetValue(args, "--root") ?? ".",
                Manifest = GetValue(args, "--manifest"),
                Script = GetValue(args, "--script"),
                ConsolePath = GetValue(args, "--console"),
                DllPath = GetValue(args, "--dll"),
                ConfigPath = GetValue(args, "--config"),
                TimeoutSeconds = GetInt(args, "--timeout", 300),
                ChunkSize = GetInt(args, "--chunk", 50),
                Parallel = GetInt(args, "--parallel", 1),
                Recurse = HasFlag(args, "--recurse", "-r"),
                Fresh = !HasFlag(args, "--append"),
                Trusted = HasFlag(args, "--trusted"),
                Nested = HasFlag(args, "--nested"),
                ExcelSafe = HasFlag(args, "--excel-safe"),
                Utf8Bom = HasFlag(args, "--bom"),
                Json = HasFlag(args, "--json"),
                Metadata = HasFlag(args, "--metadata"),
                XData = HasFlag(args, "--xdata"),
                SkipMerge = HasFlag(args, "--skip-merge")
            };

            return BatchSupervisor.Run(opts);
        }

        private static int UnknownCommand(string command)
        {
            Console.Error.WriteLine("[FATAL] Unknown command: " + command);
            PrintHelp();
            return 1;
        }

        private static bool HasFlag(string[] args, params string[] names)
        {
            foreach (string arg in args)
            {
                foreach (string name in names)
                {
                    if (string.Equals(arg, name, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static string? GetValue(string[] args, string name)
        {
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                {
                    return args[i + 1];
                }
            }

            return null;
        }

        private static int GetInt(string[] args, string name, int fallback)
        {
            string? raw = GetValue(args, name);
            if (raw is null)
            {
                return fallback;
            }

            if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
            {
                throw new ArgumentException($"Option '{name}' must be an integer (got '{raw}').");
            }

            return value;
        }

        private static void PrintHelp()
        {
            Console.WriteLine(
                $"aec-harvest {HarvestSchema.ToolVersion} (schema {HarvestSchema.Version}) - AutoCAD batch harvester CLI\n\n"
                + "Commands:\n"
                + "  run              Harvest DWGs via accoreconsole chunks and merge outputs\n"
                + "  manifest         Discover DWGs in Input_DWGs and write Output\\manifest.txt\n"
                + "  merge            Merge verified Output\\_rows files into Output\\Extracted_*\n"
                + "  check-golden     Verify tests\\golden\\summary.csv (or --compare-output vs Output\\)\n"
                + "  validate-config  Validate a harvest.config.json file\n\n"
                + "Common options:\n"
                + "  --root <dir>     Workspace root (default .)\n"
                + "  --recurse | -r   Recurse into Input_DWGs subfolders\n"
                + "  --append         Resume an interrupted batch without wiping Output\\\n"
                + "  --parallel <n>   Concurrent Core Console processes (1..16, default 1)\n"
                + "  --chunk <n>      Drawings per Core Console process (default 50)\n"
                + "  --timeout <s>    Seconds per chunk before tree-kill (default 300)\n"
                + "  --config <path>  Path to harvest.config.json\n"
                + "  --nested         Traverse nested blocks and resolved xrefs\n"
                + "  --json           Emit per-drawing JSON and merged Extracted_BOM.ndjson\n"
                + "  --metadata       Emit drawing summary info, layers, styles and layouts\n"
                + "  --xdata          Emit entity XData and ExtensionDictionary Xrecords\n"
                + "  --excel-safe     Prefix formula-leading CSV text fields\n"
                + "  --bom            Write UTF-8 BOM on merged CSV files\n"
                + "  --trusted        Omit SECURELOAD toggling (for TRUSTEDPATHS / signed bundles)");
        }
    }
}
