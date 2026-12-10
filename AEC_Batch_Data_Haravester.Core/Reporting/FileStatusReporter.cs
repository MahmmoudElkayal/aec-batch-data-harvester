using System;
using System.Globalization;
using System.IO;
using System.Text;
using AEC_Batch_Data_Haravester.Core;

namespace AEC_Batch_Data_Haravester.Reporting
{
    /// <summary>
    /// Records the outcome three ways:
    ///  1. a line on stdout (best effort - Core Console with redirected output drops writes
    ///     from managed code, so this is a convenience only);
    ///  2. an authoritative one-line JSON status file under &lt;output&gt;\_status\, which
    ///     is what RunPipeline.bat checks to decide pass/fail;
    ///  3. on failure, the full exception text in &lt;key&gt;.error.txt, because the status
    ///     line must stay short enough to echo.
    /// Never throws: reporting must not mask the real result.
    ///
    /// Every write is temp-then-rename. A supervisor or a parallel chunk can read these
    /// files at any moment, and a reader that catches a half-written file sees a corrupt
    /// status, which is indistinguishable from a failure.
    /// </summary>
    public sealed class FileStatusReporter : IStatusReporter
    {
        // Markers used on the console. Do not rename casually.
        public const string DoneMarker = "[AEC] DONE";
        public const string FailMarker = "[AEC] FAIL";

        // UTF-8 without BOM: the files are read by scripts, and a BOM would become part of
        // the first JSON character or the first row count.
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        private readonly HarvestOptions _options;

        public FileStatusReporter(HarvestOptions options)
        {
            _options = options;
        }

        public void Success(
            string drawingName, string message, long elapsedMs,
            int rows, int attributes, int skipped,
            System.Collections.Generic.IReadOnlyDictionary<string, int>? unsupported,
            string? unitName, int? unitCode)
        {
            WriteConsole(DoneMarker + " " + message);

            Publish(
                success: true,
                drawingName,
                message,
                detail: null,
                elapsedMs,
                rows,
                attributes,
                skipped,
                unsupported,
                unitName,
                unitCode);
        }

        public void Failure(string drawingName, string message, string? detail, long elapsedMs)
        {
            WriteConsole(FailMarker + " " + message);

            Publish(
                success: false,
                drawingName,
                message,
                detail,
                elapsedMs,
                rows: 0,
                attributes: 0,
                skipped: 0,
                unsupported: null,
                unitName: null,
                unitCode: null);
        }

        /// <summary>
        /// Removes this drawing's four status files, best effort. The batch runner calls it
        /// before re-harvesting a drawing so a stale <c>.ok</c> from an earlier run cannot
        /// outlive the attempt that is about to replace it.
        /// </summary>
        public void Clear()
        {
            try
            {
                string stem = _options.Key;
                string statusFolder = _options.StatusFolder;

                TryDelete(System.IO.Path.Combine(statusFolder, stem + ".ok"));
                TryDelete(System.IO.Path.Combine(statusFolder, stem + ".fail"));
                TryDelete(System.IO.Path.Combine(statusFolder, stem + ".rows"));
                TryDelete(System.IO.Path.Combine(statusFolder, stem + ".error.txt"));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Never throws: clearing is housekeeping, not the result.
            }
        }

        /// <summary>
        /// Writes a file by writing a sibling temp and renaming it into place, so a reader
        /// sees either the previous content or the new content, never a truncated file.
        /// </summary>
        internal static void WriteAllTextAtomic(string path, string content)
        {
            string directory = System.IO.Path.GetDirectoryName(path) ?? Directory.GetCurrentDirectory();
            Directory.CreateDirectory(directory);

            string tempPath = path + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";
            try
            {
                File.WriteAllText(tempPath, content, Utf8NoBom);
                File.Move(tempPath, path, overwrite: true);
            }
            catch
            {
                TryDelete(tempPath);
                throw;
            }
        }

        private void Publish(
            bool success,
            string drawingName,
            string message,
            string? detail,
            long elapsedMs,
            int rows,
            int attributes,
            int skipped,
            System.Collections.Generic.IReadOnlyDictionary<string, int>? unsupported,
            string? unitName,
            int? unitCode)
        {
            try
            {
                Directory.CreateDirectory(_options.StatusFolder);

                string stem = _options.Key;
                string okPath = System.IO.Path.Combine(_options.StatusFolder, stem + ".ok");
                string failPath = System.IO.Path.Combine(_options.StatusFolder, stem + ".fail");
                string rowsPath = System.IO.Path.Combine(_options.StatusFolder, stem + ".rows");
                string errorPath = System.IO.Path.Combine(_options.StatusFolder, stem + ".error.txt");

                string json = StatusJson.Build(
                    success, drawingName, message, elapsedMs, rows, attributes, skipped,
                    unsupported, unitName, unitCode);

                if (success)
                {
                    // .rows first, .ok last. The .ok is the promise; it must never exist
                    // before everything it promises does. The count is written atomically
                    // for the same reason the verdict is.
                    WriteAllTextAtomic(rowsPath, rows.ToString(CultureInfo.InvariantCulture));
                    WriteAllTextAtomic(okPath, json);

                    // A re-run must not leave the previous verdict lying next to the new one.
                    TryDelete(failPath);
                    TryDelete(errorPath);
                }
                else
                {
                    TryDelete(okPath);
                    TryDelete(rowsPath);

                    if (!string.IsNullOrEmpty(detail))
                    {
                        WriteAllTextAtomic(errorPath, detail);
                    }
                    else
                    {
                        TryDelete(errorPath);
                    }

                    WriteAllTextAtomic(failPath, json);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Never throws: reporting must not mask the real result. A failed report
                // leaves the drawing unreported, which the supervisor already handles.
            }
        }

        private static void WriteConsole(string line)
        {
            try
            {
                Console.WriteLine(line);
                Console.Out.Flush();
            }
            catch (IOException)
            {
                // No usable stdout (desktop AutoCAD). Nothing to do.
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
            }
        }
    }
}
