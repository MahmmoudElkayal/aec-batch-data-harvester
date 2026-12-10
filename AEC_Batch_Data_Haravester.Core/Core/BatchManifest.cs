using System;
using System.Collections.Generic;
using System.IO;

namespace AEC_Batch_Data_Haravester.Core
{
    /// <summary>One drawing in a batch: the supervisor's key, and where the DWG is.</summary>
    public sealed record BatchEntry(string Key, string Path);

    /// <summary>
    /// Parses the supervisor's manifest. The format is one line per drawing,
    /// <c>key|full path</c>, which is the same shape tools\build-manifest.ps1 writes.
    ///
    /// Both halves validate. A malformed line that reached this point means the two sides
    /// disagree about the format, and guessing would produce a status file under a name the
    /// supervisor will never look for - a silent failure, which is the one thing this
    /// pipeline must not do.
    ///
    /// Two lines may not name the same drawing either. Two keys for one file would harvest
    /// it twice under two names, and the merged CSV would contain duplicate rows that no
    /// count reconciles.
    /// </summary>
    public static class BatchManifest
    {
        public static IReadOnlyList<BatchEntry> ReadFile(string manifestPath)
        {
            string[] lines = File.ReadAllLines(manifestPath);
            return Parse(lines);
        }

        public static IReadOnlyList<BatchEntry> Parse(IEnumerable<string> lines)
        {
            var entries = new List<BatchEntry>();
            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int lineNumber = 0;

            foreach (string raw in lines)
            {
                lineNumber++;

                // Strip a UTF-8 BOM if Parse is called directly with lines read by someone
                // other than ReadFile (File.ReadAllLines already removes it). Without this
                // the first key would carry an invisible character and never match.
                string withoutBom =
                    raw.Length > 0 && raw[0] == '\uFEFF' ? raw.Substring(1) : raw;

                string line = withoutBom.Trim();
                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal))
                {
                    continue;
                }

                int separator = line.IndexOf('|');
                if (separator <= 0 || separator == line.Length - 1)
                {
                    throw new FormatException(
                        "manifest line " + lineNumber + " is not 'key|path': " + line);
                }

                string key = line.Substring(0, separator).Trim();
                string path = line.Substring(separator + 1).Trim();

                if (!HarvestKey.TryValidate(key, out string normalizedKey, out string? error))
                {
                    // The key becomes a file name; anything else would put status files
                    // somewhere nobody looks.
                    throw new FormatException(
                        "manifest line " + lineNumber + " has an unusable key: " + key
                        + " (" + error + ")");
                }

                if (!seenKeys.Add(normalizedKey))
                {
                    throw new FormatException(
                        "manifest line " + lineNumber + " repeats the key: " + normalizedKey);
                }

                if (!seenPaths.Add(NormalizeListingPath(path)))
                {
                    throw new FormatException(
                        "manifest line " + lineNumber + " repeats the drawing path: " + path);
                }

                entries.Add(new BatchEntry(normalizedKey, path));
            }

            return entries;
        }

        /// <summary>
        /// A full path for comparison, or the raw text when the platform cannot make one.
        /// The fallback keeps this a duplicate check rather than a path validator: an
        /// unusable path must fail later, where opening it produces a reportable error.
        /// </summary>
        private static string NormalizeListingPath(string path)
        {
            try
            {
                return Path.GetFullPath(path);
            }
            catch (Exception ex) when (
                ex is ArgumentException
                || ex is NotSupportedException
                || ex is PathTooLongException
                || ex is System.Security.SecurityException)
            {
                return path;
            }
        }
    }
}
