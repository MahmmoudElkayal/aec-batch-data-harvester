using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AEC_Batch_Data_Haravester.Core;
using AEC_Batch_Data_Haravester.Reporting;

namespace AEC_Batch_Data_Haravester.Cli
{
    internal sealed class RunOptions
    {
        public string Root { get; set; } = Directory.GetCurrentDirectory();
        public string? Manifest { get; set; }
        public string? Script { get; set; }
        public string? ConsolePath { get; set; }
        public string? DllPath { get; set; }
        public string? ConfigPath { get; set; }
        public int TimeoutSeconds { get; set; } = 300;
        public int ChunkSize { get; set; } = 50;
        public int Parallel { get; set; } = 1;
        public bool Recurse { get; set; }
        public bool Fresh { get; set; } = true;
        public bool Trusted { get; set; }
        public bool Nested { get; set; }
        public bool ExcelSafe { get; set; }
        public bool Utf8Bom { get; set; }
        public bool Json { get; set; }
        public bool Metadata { get; set; }
        public bool XData { get; set; }
        public bool SkipMerge { get; set; }
    }

    /// <summary>
    /// Native .NET 10 batch orchestrator matching <c>RunPipeline.bat</c> +
    /// <c>tools\run-harvest-batch.ps1</c>: exclusive run lock, chunked Core Console execution,
    /// parallel workers, timeout tree-kill and survivor retry re-queue, and atomic merging.
    /// </summary>
    internal static class BatchSupervisor
    {
        private const int MaxParallel = 16;
        private const int MaxTimeoutRetries = 2;

        public static int Run(RunOptions options)
        {
            if (options.TimeoutSeconds < 0)
            {
                Console.Error.WriteLine("[FATAL] Timeout must be at least 0 seconds.");
                return 1;
            }

            if (options.ChunkSize < 1)
            {
                Console.Error.WriteLine("[FATAL] Chunk size must be at least 1.");
                return 1;
            }

            int parallel = Math.Clamp(options.Parallel, 1, MaxParallel);
            if (!string.IsNullOrWhiteSpace(options.ConfigPath))
            {
                // Validate early so broken JSON fails before wiping Output\.
                _ = HarvestConfig.LoadFile(options.ConfigPath);
            }

            string root = Path.GetFullPath(options.Root);
            string outputDir = Path.Combine(root, "Output");
            string rowsDir = Path.Combine(outputDir, HarvestOptions.RowsFolderName);
            string statusDir = Path.Combine(outputDir, HarvestOptions.StatusFolderName);
            string logsDir = Path.Combine(root, "Logs");
            string scriptsDir = Path.Combine(root, "Scripts");

            string? consolePath = ResolveConsole(options.ConsolePath);
            if (consolePath is null)
            {
                Console.Error.WriteLine("[FATAL] accoreconsole.exe not found.");
                return 1;
            }

            string? dllPath = ResolvePluginDll(root, options.DllPath);
            if (dllPath is null)
            {
                Console.Error.WriteLine("[FATAL] AEC_Batch_Data_Haravester.dll not found.");
                return 1;
            }

            string manifestPath = string.IsNullOrWhiteSpace(options.Manifest)
                ? Path.Combine(outputDir, "manifest.txt")
                : Path.GetFullPath(options.Manifest);

            Directory.CreateDirectory(outputDir);
            Directory.CreateDirectory(logsDir);
            Directory.CreateDirectory(scriptsDir);

            if (ManifestBuilder.Build(root, manifestPath, options.Recurse) != 0)
            {
                return 1;
            }

            IReadOnlyList<BatchEntry> entries;
            try
            {
                entries = BatchManifest.ReadFile(manifestPath);
            }
            catch (Exception ex) when (ex is IOException || ex is FormatException)
            {
                Console.Error.WriteLine("[FATAL] " + ex.Message);
                return 1;
            }

            if (entries.Count == 0)
            {
                Console.WriteLine("[WARN] No .dwg files found in manifest - nothing to harvest.");
                return 0;
            }

            string scriptPath = string.IsNullOrWhiteSpace(options.Script)
                ? Path.Combine(scriptsDir, "HarvestBatch.scr")
                : Path.GetFullPath(options.Script);
            WriteLoaderScript(scriptPath, dllPath, options.Trusted);

            if (options.Fresh)
            {
                CleanDirectory(rowsDir);
                CleanDirectory(statusDir);
                foreach (string merged in new[]
                {
                    "Extracted_BOM.csv", "Extracted_Attributes.csv", "Extracted_Tables.csv",
                    "Extracted_Metadata.csv", "Extracted_XData.csv", "Extracted_BOM.ndjson"
                })
                {
                    DeleteFileQuiet(Path.Combine(outputDir, merged));
                }
            }

            Directory.CreateDirectory(rowsDir);
            Directory.CreateDirectory(statusDir);

            string lockPath = Path.Combine(outputDir, ".run.lock");
            FileStream? runLock;
            try
            {
                runLock = new FileStream(
                    lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                byte[] pidBytes = Encoding.ASCII.GetBytes(Environment.ProcessId + "\r\n");
                runLock.SetLength(0);
                runLock.Write(pidBytes, 0, pidBytes.Length);
                runLock.Flush();
            }
            catch (IOException)
            {
                Console.Error.WriteLine($"[FATAL] Another harvest run is already active for '{root}'.");
                return 1;
            }

            try
            {
                CleanStaleChunkFiles(statusDir);

                var attempted = new HashSet<string>(StringComparer.Ordinal);
                var retries = new Dictionary<string, int>(StringComparer.Ordinal);
                var running = new List<ChunkSlot>();
                long totalEngineMs = 0;
                int totalDrawingsMeasured = 0;
                int chunkNumber = 0;

                try
                {
                    while (true)
                    {
                        while (running.Count < parallel)
                        {
                            var pending = entries
                                .Where(e => !attempted.Contains(e.Key) && !IsComplete(e.Key, rowsDir, statusDir))
                                .Take(options.ChunkSize)
                                .ToList();
                            if (pending.Count == 0)
                            {
                                break;
                            }

                            foreach (BatchEntry e in pending)
                            {
                                attempted.Add(e.Key);
                            }

                            chunkNumber++;
                            string id = chunkNumber.ToString("D3", CultureInfo.InvariantCulture);
                            string chunkFile = Path.Combine(outputDir, $"chunk-{id}.txt");
                            string logPath = Path.Combine(logsDir, $"batch-{id}.log");
                            AtomicTextFile.Write(
                                chunkFile,
                                string.Join("\r\n", pending.Select(p => p.Key + "|" + p.Path)) + "\r\n");

                            Console.WriteLine($"[chunk {chunkNumber}] {pending.Count} drawing(s)");
                            running.Add(StartChunk(
                                id, chunkNumber, pending, chunkFile, logPath,
                                root, outputDir, scriptPath, consolePath, options));
                        }

                        if (running.Count == 0)
                        {
                            break;
                        }

                        DateTime now = DateTime.UtcNow;
                        var expiring = running
                            .Where(s => !s.Process.HasExited && (now - s.StartedUtc).TotalSeconds >= options.TimeoutSeconds)
                            .ToList();

                        foreach (ChunkSlot slot in expiring)
                        {
                            slot.TimedOut = true;
                            try
                            {
                                if (!slot.Process.HasExited)
                                {
                                    slot.Process.Kill(entireProcessTree: true);
                                }
                            }
                            catch (Exception ex) when (ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception)
                            {
                            }
                        }

                        ChunkSlot? finished = running.FirstOrDefault(s => s.Process.HasExited || s.TimedOut);
                        if (finished is null)
                        {
                            Thread.Sleep(100);
                            continue;
                        }

                        running.Remove(finished);
                        CompleteChunk(
                            finished, options.TimeoutSeconds, statusDir, rowsDir,
                            attempted, retries, ref totalEngineMs, ref totalDrawingsMeasured);
                    }
                }
                finally
                {
                    foreach (ChunkSlot slot in running)
                    {
                        try
                        {
                            if (!slot.Process.HasExited)
                            {
                                slot.Process.Kill(entireProcessTree: true);
                            }
                        }
                        catch
                        {
                        }

                        DrainSlotLogs(slot);
                        slot.Process.Dispose();
                        DeleteFileQuiet(slot.ChunkFile);
                    }
                }

                int okCount = entries.Count(e => IsComplete(e.Key, rowsDir, statusDir));
                int failCount = entries.Count(e => File.Exists(Path.Combine(statusDir, e.Key + ".fail")));
                int unreported = entries.Count - okCount - failCount;

                double perDrawing = totalDrawingsMeasured > 0
                    ? (double)totalEngineMs / totalDrawingsMeasured
                    : 0.0;
                string combinedJson = string.Format(
                    CultureInfo.InvariantCulture,
                    "{{\"drawings\":{0},\"ok\":{1},\"failed\":{2},\"engineMs\":{3},\"perDrawingMs\":{4:0.0},\"parallel\":{5},\"chunks\":{6}}}",
                    entries.Count, okCount, failCount, totalEngineMs, perDrawing, parallel, chunkNumber);
                BatchSummaryJson.WriteAtomic(Path.Combine(statusDir, "_batch.json"), combinedJson);

                PrintUnsupportedSummary(entries, statusDir, totalDrawingsMeasured, totalEngineMs);

                if (!options.SkipMerge)
                {
                    bool? bomOverride = options.Utf8Bom ? true : null;
                    if (OutputMerger.Merge(root, manifestPath, HarvestSchema.Version, bomOverride) != 0)
                    {
                        return 1;
                    }
                }

                return (unreported > 0 || failCount > 0) ? 2 : 0;
            }
            finally
            {
                runLock.Dispose();
                DeleteFileQuiet(lockPath);
            }
        }

        private static ChunkSlot StartChunk(
            string id, int number, List<BatchEntry> chunk, string chunkFile, string logPath,
            string root, string outputDir, string scriptPath, string consolePath, RunOptions options)
        {
            var psi = new ProcessStartInfo
            {
                FileName = consolePath,
                Arguments = $"/s \"{scriptPath}\" /l en-US",
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            psi.Environment[HarvestOptions.BatchManifestVariable] = chunkFile;
            psi.Environment[HarvestOptions.ChunkIdVariable] = id;
            psi.Environment[HarvestOptions.RootFolderVariable] = root;
            psi.Environment[HarvestOptions.OutputFolderVariable] = outputDir;

            if (!string.IsNullOrWhiteSpace(options.ConfigPath))
            {
                psi.Environment[HarvestOptions.ConfigVariable] = Path.GetFullPath(options.ConfigPath);
            }

            SetSwitchIfEnabled(psi, HarvestOptions.NestedBlocksVariable, options.Nested);
            SetSwitchIfEnabled(psi, HarvestOptions.ExcelSafeVariable, options.ExcelSafe);
            SetSwitchIfEnabled(psi, HarvestOptions.Utf8BomVariable, options.Utf8Bom);
            SetSwitchIfEnabled(psi, HarvestOptions.JsonVariable, options.Json);
            SetSwitchIfEnabled(psi, HarvestOptions.MetadataVariable, options.Metadata);
            SetSwitchIfEnabled(psi, HarvestOptions.XDataVariable, options.XData);

            var process = new Process { StartInfo = psi };
            process.Start();
            process.StandardInput.Close();

            FileStream logStream = File.Create(logPath);
            FileStream errStream = File.Create(logPath + ".err");

            return new ChunkSlot(
                id,
                number,
                chunk,
                chunkFile,
                logPath,
                process,
                process.StandardOutput.BaseStream.CopyToAsync(logStream),
                process.StandardError.BaseStream.CopyToAsync(errStream),
                logStream,
                errStream,
                DateTime.UtcNow);
        }

        private static void SetSwitchIfEnabled(ProcessStartInfo psi, string variable, bool enabled)
        {
            if (enabled)
            {
                psi.Environment[variable] = "1";
            }
        }

        private static void CompleteChunk(
            ChunkSlot slot, int timeoutSeconds, string statusDir, string rowsDir,
            HashSet<string> attempted, Dictionary<string, int> retries,
            ref long totalEngineMs, ref int totalDrawingsMeasured)
        {
            try
            {
                slot.Process.WaitForExit(5000);
                DrainSlotLogs(slot);
                double wallSeconds = (DateTime.UtcNow - slot.StartedUtc).TotalSeconds;

                if (slot.TimedOut)
                {
                    string markerPath = Path.Combine(statusDir, $"_current-{slot.Id}.txt");
                    string? inFlight = null;
                    if (File.Exists(markerPath))
                    {
                        inFlight = File.ReadAllText(markerPath).Trim();
                        DeleteFileQuiet(markerPath);
                    }

                    string? culprit = TimeoutVerdict.Choose(
                        inFlight, slot.Chunk, key => IsReported(key, statusDir));

                    if (culprit is not null)
                    {
                        BatchEntry entry = slot.Chunk.First(e => string.Equals(e.Key, culprit, StringComparison.Ordinal));
                        WriteFail(
                            culprit, Path.GetFileName(entry.Path), statusDir,
                            $"timed out after {timeoutSeconds} s (killed by the supervisor)",
                            "No status file was written. Increase AEC_HARVEST_TIMEOUT if it is merely slow.");
                    }

                    foreach (BatchEntry entry in slot.Chunk)
                    {
                        if (string.Equals(entry.Key, culprit, StringComparison.Ordinal) || IsReported(entry.Key, statusDir))
                        {
                            continue;
                        }

                        retries.TryGetValue(entry.Key, out int count);
                        if (count < MaxTimeoutRetries)
                        {
                            retries[entry.Key] = count + 1;
                            attempted.Remove(entry.Key);
                        }
                        else
                        {
                            WriteFail(
                                entry.Key, Path.GetFileName(entry.Path), statusDir,
                                "aborted after sibling timeout (retry limit reached)",
                                "Re-queuing the drawing twice after sibling timeouts did not reach completion.");
                        }
                    }

                    foreach (BatchEntry entry in slot.Chunk)
                    {
                        foreach (string suffix in new[] { ".csv.tmp", ".attributes.csv.tmp", ".tables.csv.tmp", ".xdata.csv.tmp", ".json.tmp" })
                        {
                            DeleteFileQuiet(Path.Combine(rowsDir, entry.Key + suffix));
                        }
                    }
                }
                else
                {
                    foreach (BatchEntry entry in slot.Chunk)
                    {
                        if (IsReported(entry.Key, statusDir))
                        {
                            continue;
                        }

                        WriteFail(
                            entry.Key, Path.GetFileName(entry.Path), statusDir,
                            "the engine produced no status file for this drawing",
                            "The chunk process exited without reporting this drawing. See " + slot.LogPath);
                    }
                }

                ReadEngineStats(Path.Combine(statusDir, $"_batch-{slot.Id}.json"), out int docs, out long ms);
                totalDrawingsMeasured += docs;
                totalEngineMs += ms;

                foreach (BatchEntry entry in slot.Chunk)
                {
                    if (File.Exists(Path.Combine(statusDir, entry.Key + ".ok")))
                    {
                        string rowsPath = Path.Combine(statusDir, entry.Key + ".rows");
                        string rows = File.Exists(rowsPath) ? File.ReadAllText(rowsPath).Trim() : string.Empty;
                        Console.WriteLine(string.IsNullOrEmpty(rows)
                            ? $"  OK    - {entry.Key}"
                            : $"  OK    - {rows} rows  {entry.Key}");
                    }
                }

                Console.WriteLine($"          chunk {slot.Id} wall time {wallSeconds:0.0} s");
            }
            finally
            {
                slot.Process.Dispose();
                DeleteFileQuiet(slot.ChunkFile);
            }
        }

        private static void WriteFail(
            string key, string drawingName, string statusDir, string message, string detail)
        {
            string payload = StatusJson.Build(
                success: false, drawingName, message, elapsedMs: 0, rows: 0, attributes: 0, skipped: 0,
                unsupported: null, unitName: null, unitCode: null);

            DeleteFileQuiet(Path.Combine(statusDir, key + ".ok"));
            DeleteFileQuiet(Path.Combine(statusDir, key + ".rows"));
            AtomicTextFile.Write(Path.Combine(statusDir, key + ".error.txt"), detail);
            AtomicTextFile.Write(Path.Combine(statusDir, key + ".fail"), payload);
            Console.WriteLine("  FAIL  - " + message);
        }

        private static void PrintUnsupportedSummary(
            IReadOnlyList<BatchEntry> entries, string statusDir, int measured, long engineMs)
        {
            var totals = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (BatchEntry entry in entries)
            {
                string okPath = Path.Combine(statusDir, entry.Key + ".ok");
                if (!File.Exists(okPath))
                {
                    continue;
                }

                try
                {
                    using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(okPath));
                    if (doc.RootElement.TryGetProperty("unsupported", out JsonElement obj)
                        && obj.ValueKind == JsonValueKind.Object)
                    {
                        foreach (JsonProperty prop in obj.EnumerateObject())
                        {
                            if (prop.Value.TryGetInt32(out int count))
                            {
                                totals.TryGetValue(prop.Name, out int prev);
                                totals[prop.Name] = prev + count;
                            }
                        }
                    }
                }
                catch
                {
                }
            }

            Console.WriteLine();
            Console.WriteLine($"Engine  : {measured} drawing(s), {engineMs} ms of engine time");
            if (measured > 0)
            {
                Console.WriteLine($"Per dwg : {(double)engineMs / measured:0.0} ms (engine only, excludes process start)");
            }

            if (totals.Count > 0)
            {
                string rendered = string.Join(", ", totals
                    .OrderByDescending(kv => kv.Value)
                    .Take(8)
                    .Select(kv => $"{kv.Key}={kv.Value}"));
                Console.WriteLine("Skipped : " + rendered);

                if (totals.TryGetValue("ACAD_PROXY_ENTITY", out int proxies))
                {
                    Console.WriteLine($"Proxies : {proxies} object(s) arrived as ACAD_PROXY_ENTITY (AEC vertical assemblies unavailable).");
                }
            }
        }

        private static bool IsReported(string key, string statusDir)
        {
            return File.Exists(Path.Combine(statusDir, key + ".ok"))
                || File.Exists(Path.Combine(statusDir, key + ".fail"));
        }

        private static bool IsComplete(string key, string rowsDir, string statusDir)
        {
            if (File.Exists(Path.Combine(statusDir, key + ".fail"))
                || !File.Exists(Path.Combine(rowsDir, key + ".csv"))
                || !File.Exists(Path.Combine(rowsDir, key + ".attributes.csv")))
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
                return doc.RootElement.TryGetProperty("schema", out JsonElement el)
                    && el.TryGetInt32(out int s)
                    && s == HarvestSchema.Version;
            }
            catch
            {
                return false;
            }
        }

        private static void WriteLoaderScript(string scriptPath, string dllPath, bool trusted)
        {
            var sb = new StringBuilder();
            sb.Append("; AUTO-GENERATED by aec-harvest CLI - do not edit.\r\n");
            if (!trusted)
            {
                sb.Append("SECURELOAD 0\r\n");
            }

            sb.Append("NETLOAD \"").Append(dllPath).Append("\"\r\n");
            if (!trusted)
            {
                sb.Append("SECURELOAD 1\r\n");
            }

            sb.Append("HarvestBatch\r\n");
            AtomicTextFile.Write(scriptPath, sb.ToString());
        }

        private static string? ResolveConsole(string? requested)
        {
            if (!string.IsNullOrWhiteSpace(requested))
            {
                string p = Path.GetFullPath(requested);
                return File.Exists(p) ? p : null;
            }

            const string defaultConsole = @"C:\Program Files\Autodesk\AutoCAD 2026\accoreconsole.exe";
            if (File.Exists(defaultConsole))
            {
                return defaultConsole;
            }

            const string autodeskDir = @"C:\Program Files\Autodesk";
            if (Directory.Exists(autodeskDir))
            {
                return Directory
                    .EnumerateFiles(autodeskDir, "accoreconsole.exe", SearchOption.AllDirectories)
                    .FirstOrDefault();
            }

            return null;
        }

        private static string? ResolvePluginDll(string root, string? requested)
        {
            if (!string.IsNullOrWhiteSpace(requested))
            {
                string p = Path.GetFullPath(requested);
                return File.Exists(p) ? p : null;
            }

            var searchDirs = new[]
            {
                Path.Combine(root, "AEC_Batch_Data_Haravester", "bin"),
                Path.Combine(root, "dist", "AEC_Batch_Data_Haravester.bundle", "Contents", "2026"),
                AppContext.BaseDirectory
            };

            foreach (string dir in searchDirs)
            {
                if (!Directory.Exists(dir))
                {
                    continue;
                }

                string? newest = Directory
                    .EnumerateFiles(dir, "AEC_Batch_Data_Haravester.dll", SearchOption.AllDirectories)
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .FirstOrDefault();
                if (newest is not null)
                {
                    return Path.GetFullPath(newest);
                }
            }

            return null;
        }

        private static void CleanStaleChunkFiles(string statusDir)
        {
            if (!Directory.Exists(statusDir))
            {
                return;
            }

            foreach (string pattern in new[] { "_current*.txt", "_batch*.json" })
            {
                foreach (string file in Directory.EnumerateFiles(statusDir, pattern))
                {
                    DeleteFileQuiet(file);
                }
            }
        }

        private static void ReadEngineStats(string summaryPath, out int drawings, out long engineMs)
        {
            drawings = 0;
            engineMs = 0;
            if (!File.Exists(summaryPath))
            {
                return;
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(summaryPath));
                if (doc.RootElement.TryGetProperty("drawings", out JsonElement d))
                {
                    d.TryGetInt32(out drawings);
                }

                if (doc.RootElement.TryGetProperty("engineMs", out JsonElement ms))
                {
                    ms.TryGetInt64(out engineMs);
                }
            }
            catch
            {
            }
        }

        private static void DrainSlotLogs(ChunkSlot slot)
        {
            try
            {
                Task.WaitAll(new[] { slot.StdOutTask, slot.StdErrTask }, 15000);
            }
            catch
            {
            }

            slot.LogStream.Dispose();
            slot.ErrorStream.Dispose();

            TryDeleteIfEmpty(slot.LogPath);
            TryDeleteIfEmpty(slot.LogPath + ".err");
        }

        private static void TryDeleteIfEmpty(string path)
        {
            try
            {
                if (File.Exists(path) && new FileInfo(path).Length == 0)
                {
                    File.Delete(path);
                }
            }
            catch
            {
            }
        }

        private static void CleanDirectory(string dir)
        {
            if (!Directory.Exists(dir))
            {
                return;
            }

            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        private static void DeleteFileQuiet(string path)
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

        private sealed record ChunkSlot(
            string Id,
            int Number,
            List<BatchEntry> Chunk,
            string ChunkFile,
            string LogPath,
            Process Process,
            Task StdOutTask,
            Task StdErrTask,
            FileStream LogStream,
            FileStream ErrorStream,
            DateTime StartedUtc)
        {
            public bool TimedOut { get; set; }
        }
    }
}
