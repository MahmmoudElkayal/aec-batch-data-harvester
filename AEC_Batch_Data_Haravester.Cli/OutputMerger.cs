using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using AEC_Batch_Data_Haravester.Core;

namespace AEC_Batch_Data_Haravester.Cli
{
    /// <summary>
    /// Manifest-scoped, schema-verified atomic aggregator for per-drawing CSV and JSON outputs.
    /// Produces <c>Extracted_BOM.csv</c>, <c>Extracted_Attributes.csv</c>, and optional
    /// <c>Extracted_Tables.csv</c>, <c>Extracted_Metadata.csv</c>, <c>Extracted_XData.csv</c>,
    /// and <c>Extracted_BOM.ndjson</c>.
    /// </summary>
    internal static class OutputMerger
    {
        private static readonly string[] OptionalCsvSuffixes =
        {
            ".attributes.csv",
            ".tables.csv",
            ".metadata.csv",
            ".xdata.csv"
        };

        public static int Merge(
            string root, string? manifestPath, int schemaVersion = HarvestSchema.Version, bool? utf8BomOverride = null)
        {
            string fullRoot = Path.GetFullPath(root);
            string outputDir = Path.Combine(fullRoot, "Output");
            string rowsDir = Path.Combine(outputDir, HarvestOptions.RowsFolderName);
            string statusDir = Path.Combine(outputDir, HarvestOptions.StatusFolderName);

            string? resolvedManifest = manifestPath;
            if (string.IsNullOrWhiteSpace(resolvedManifest))
            {
                string defaultManifest = Path.Combine(outputDir, "manifest.txt");
                if (File.Exists(defaultManifest))
                {
                    resolvedManifest = defaultManifest;
                }
            }

            if (!Directory.Exists(rowsDir))
            {
                Console.WriteLine("[WARN] No _rows folder at " + rowsDir + " - nothing to merge.");
                return 0;
            }

            HashSet<string>? allowedKeys = null;
            if (!string.IsNullOrWhiteSpace(resolvedManifest))
            {
                if (!File.Exists(resolvedManifest))
                {
                    Console.Error.WriteLine("[FAIL] Manifest not found: " + resolvedManifest);
                    return 1;
                }

                allowedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (BatchEntry entry in BatchManifest.ReadFile(resolvedManifest))
                {
                    allowedKeys.Add(entry.Key);
                }
            }

            bool emitBom = utf8BomOverride
                ?? string.Equals(
                    Environment.GetEnvironmentVariable(HarvestOptions.Utf8BomVariable)?.Trim(),
                    "1",
                    StringComparison.Ordinal);
            Encoding utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: emitBom);

            FileInfo[] allFiles = new DirectoryInfo(rowsDir).GetFiles();
            Array.Sort(allFiles, (a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));

            var entities = new List<FileInfo>();
            var attributes = new List<FileInfo>();
            var tables = new List<FileInfo>();
            var metadata = new List<FileInfo>();
            var xdata = new List<FileInfo>();
            var jsonDocs = new List<FileInfo>();
            int totalCandidates = 0;

            foreach (FileInfo file in allFiles)
            {
                string name = file.Name;
                bool isJson = name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                    && !name.EndsWith(".metadata.json", StringComparison.OrdinalIgnoreCase);
                bool isCsv = name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase);
                if (!isCsv && !isJson)
                {
                    continue;
                }

                totalCandidates++;
                string key = ExtractKey(name);
                if (!IsReportedOk(key, statusDir, allowedKeys, schemaVersion))
                {
                    continue;
                }

                if (isJson)
                {
                    jsonDocs.Add(file);
                }
                else if (name.EndsWith(".attributes.csv", StringComparison.OrdinalIgnoreCase))
                {
                    attributes.Add(file);
                }
                else if (name.EndsWith(".tables.csv", StringComparison.OrdinalIgnoreCase))
                {
                    tables.Add(file);
                }
                else if (name.EndsWith(".metadata.csv", StringComparison.OrdinalIgnoreCase))
                {
                    metadata.Add(file);
                }
                else if (name.EndsWith(".xdata.csv", StringComparison.OrdinalIgnoreCase))
                {
                    xdata.Add(file);
                }
                else
                {
                    entities.Add(file);
                }
            }

            int accepted = entities.Count + attributes.Count + tables.Count + metadata.Count + xdata.Count + jsonDocs.Count;
            int excluded = totalCandidates - accepted;
            if (excluded > 0)
            {
                Console.WriteLine(
                    $"[WARN] {excluded} row file(s) excluded (no matching schema-{schemaVersion} .ok, failed, or absent from manifest).");
            }

            if (entities.Count == 0)
            {
                Console.WriteLine("[WARN] No completed drawings to merge.");
                return 0;
            }

            int mismatches = 0;
            mismatches += MergeCsvFamily(entities, Path.Combine(outputDir, HarvestOptions.OutputFileName), "Merged", utf8);
            mismatches += MergeOptionalCsvFamily(attributes, Path.Combine(outputDir, "Extracted_Attributes.csv"), "Attrs", utf8);
            mismatches += MergeOptionalCsvFamily(tables, Path.Combine(outputDir, "Extracted_Tables.csv"), "Tables", utf8);
            mismatches += MergeOptionalCsvFamily(metadata, Path.Combine(outputDir, "Extracted_Metadata.csv"), "Metadata", utf8);
            mismatches += MergeOptionalCsvFamily(xdata, Path.Combine(outputDir, "Extracted_XData.csv"), "XData", utf8);
            MergeNdjsonFamily(jsonDocs, Path.Combine(outputDir, "Extracted_BOM.ndjson"));

            if (mismatches > 0)
            {
                Console.Error.WriteLine($"[FAIL] {mismatches} file(s) had a different header.");
                return 1;
            }

            return 0;
        }

        internal static string ExtractKey(string fileName)
        {
            foreach (string suffix in OptionalCsvSuffixes)
            {
                if (fileName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    return fileName.Substring(0, fileName.Length - suffix.Length);
                }
            }

            return Path.GetFileNameWithoutExtension(fileName);
        }

        private static bool IsReportedOk(
            string key, string statusDir, HashSet<string>? allowedKeys, int schemaVersion)
        {
            if (allowedKeys is not null && !allowedKeys.Contains(key))
            {
                return false;
            }

            if (File.Exists(Path.Combine(statusDir, key + ".fail")))
            {
                return false;
            }

            string okPath = Path.Combine(statusDir, key + ".ok");
            if (!File.Exists(okPath))
            {
                return false;
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(okPath));
                return doc.RootElement.TryGetProperty("schema", out JsonElement schemaEl)
                    && schemaEl.ValueKind == JsonValueKind.Number
                    && schemaEl.TryGetInt32(out int foundSchema)
                    && foundSchema == schemaVersion;
            }
            catch (Exception ex) when (ex is IOException || ex is JsonException)
            {
                return false;
            }
        }

        private static int MergeOptionalCsvFamily(
            List<FileInfo> files, string target, string label, Encoding utf8)
        {
            if (files.Count == 0)
            {
                DeleteIfExists(target);
                return 0;
            }

            return MergeCsvFamily(files, target, label, utf8);
        }

        private static int MergeCsvFamily(
            List<FileInfo> files, string target, string label, Encoding utf8)
        {
            string temp = target + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";
            string? header = null;
            int rows = 0;
            int mismatched = 0;

            try
            {
                using (var writer = new StreamWriter(temp, append: false, encoding: utf8, bufferSize: 65536))
                {
                    writer.NewLine = "\r\n";
                    foreach (FileInfo file in files)
                    {
                        string[] lines = File.ReadAllLines(file.FullName);
                        if (lines.Length == 0)
                        {
                            continue;
                        }

                        if (header is null)
                        {
                            header = lines[0];
                            writer.WriteLine(header);
                        }
                        else if (!string.Equals(lines[0], header, StringComparison.Ordinal))
                        {
                            Console.Error.WriteLine($"[FAIL] {label} header differs in {file.Name}");
                            mismatched++;
                            continue;
                        }

                        for (int i = 1; i < lines.Length; i++)
                        {
                            if (lines[i].Length == 0)
                            {
                                continue;
                            }

                            writer.WriteLine(lines[i]);
                            rows++;
                        }
                    }
                }

                if (mismatched == 0)
                {
                    File.Move(temp, target, overwrite: true);
                    Console.WriteLine($"{label,-9}: {files.Count} file(s), {rows} row(s) -> {target}");
                }
            }
            finally
            {
                DeleteIfExists(temp);
            }

            return mismatched;
        }

        private static void MergeNdjsonFamily(List<FileInfo> files, string target)
        {
            if (files.Count == 0)
            {
                DeleteIfExists(target);
                return;
            }

            string temp = target + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";
            Encoding utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            int docs = 0;
            try
            {
                using (var writer = new StreamWriter(temp, append: false, encoding: utf8NoBom, bufferSize: 65536))
                {
                    writer.NewLine = "\r\n";
                    foreach (FileInfo file in files)
                    {
                        string json = File.ReadAllText(file.FullName).Trim();
                        if (json.Length == 0)
                        {
                            continue;
                        }

                        writer.WriteLine(json);
                        docs++;
                    }
                }

                File.Move(temp, target, overwrite: true);
                Console.WriteLine($"{"NDJSON",-9}: {files.Count} file(s), {docs} doc(s) -> {target}");
            }
            finally
            {
                DeleteIfExists(temp);
            }
        }

        private static void DeleteIfExists(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (IOException)
            {
            }
        }
    }
}
