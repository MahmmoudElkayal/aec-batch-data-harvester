using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace AEC_Batch_Data_Haravester.Reporting
{
    /// <summary>
    /// One temp-then-rename implementation for the small fixed-name files a supervisor
    /// reads while chunks are still writing them.
    /// </summary>
    internal static class AtomicTextFile
    {
        // UTF-8 without BOM: these files are read by scripts, and a BOM would become part
        // of the first character of a key or a JSON document.
        private static readonly Encoding Utf8NoBom =
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        internal static void Write(string path, string content)
        {
            string? directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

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

    /// <summary>
    /// A fixed-name file naming the drawing the engine is working on right now.
    ///
    /// It exists for one reason: when the process is killed - a crash, or the supervisor's
    /// timeout - nobody is left to say which drawing caused it. Without this, a supervisor
    /// can only report "something in this chunk died", and the next run repeats it. With
    /// it, the culprit is one <c>.fail</c> and the rest of the chunk proceeds.
    ///
    /// Best effort throughout: an unwritable marker must not fail a drawing that is
    /// otherwise fine. The supervisor falls back to the first unreported drawing.
    /// </summary>
    public sealed class CurrentDrawingMarker
    {
        private readonly string _path;

        public CurrentDrawingMarker(string statusFolder)
        {
            _path = System.IO.Path.Combine(statusFolder, Core.HarvestOptions.CurrentMarkerFileName);
        }

        public void Mark(string key)
        {
            try
            {
                // Atomic: a killed process must leave the previous key or the new key,
                // never a truncated name that blames a drawing that does not exist.
                AtomicTextFile.Write(_path, key);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Includes ArgumentException, NotSupportedException and
                // SecurityException, which the old IOException-only catch missed.
            }
        }

        public void Clear()
        {
            try
            {
                if (File.Exists(_path))
                {
                    File.Delete(_path);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
            }
        }
    }

    /// <summary>
    /// The engine's own account of a chunk, in one line. Pure string work so the numbers
    /// the acceptance gate reads can be checked without a CAD host.
    /// </summary>
    public static class BatchSummaryJson
    {
        public static string Build(int drawings, int ok, int failed, long engineMs)
        {
            double perDrawing = drawings > 0 ? (double)engineMs / drawings : 0.0;

            return "{"
                + "\"drawings\":" + drawings.ToString(CultureInfo.InvariantCulture)
                + ",\"ok\":" + ok.ToString(CultureInfo.InvariantCulture)
                + ",\"failed\":" + failed.ToString(CultureInfo.InvariantCulture)
                + ",\"engineMs\":" + engineMs.ToString(CultureInfo.InvariantCulture)
                + ",\"perDrawingMs\":" + perDrawing.ToString("0.0", CultureInfo.InvariantCulture)
                + "}";
        }

        /// <summary>
        /// Publishes the chunk summary atomically, best effort. A supervisor reading the
        /// status folder while a chunk finishes must not see a truncated document.
        /// </summary>
        public static void WriteAtomic(string path, string json)
        {
            try
            {
                AtomicTextFile.Write(path, json);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
            }
        }
    }
}
