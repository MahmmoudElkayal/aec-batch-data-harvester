using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using AEC_Batch_Data_Haravester.Core;
using AEC_Batch_Data_Haravester.Reporting;

namespace AEC_Batch_Data_Haravester.Cli
{
    /// <summary>
    /// Discovers DWG files under <c>Input_DWGs</c>, computes deterministic keys via
    /// <see cref="HarvestKey.Compute"/>, and writes <c>Output\manifest.txt</c> atomically.
    /// </summary>
    internal static class ManifestBuilder
    {
        public static int Build(string root, string? destination, bool recurse)
        {
            string fullRoot = Path.GetFullPath(root);
            string inputDir = Path.GetFullPath(Path.Combine(fullRoot, "Input_DWGs"));
            string outputDir = Path.GetFullPath(Path.Combine(fullRoot, "Output"));
            string destPath = string.IsNullOrWhiteSpace(destination)
                ? Path.Combine(outputDir, "manifest.txt")
                : Path.GetFullPath(destination);

            if (!Directory.Exists(inputDir))
            {
                Console.Error.WriteLine("[FAIL] Input folder missing: " + inputDir);
                return 1;
            }

            var files = new List<FileInfo>();
            WalkDirectory(inputDir, inputDir, recurse, files);
            files.Sort((a, b) => string.Compare(a.FullName, b.FullName, StringComparison.OrdinalIgnoreCase));

            string? destDir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(destDir))
            {
                Directory.CreateDirectory(destDir);
            }

            var lines = new StringBuilder(files.Count * 64);
            var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (FileInfo file in files)
            {
                string relative = Path.GetRelativePath(inputDir, file.FullName);
                string key = HarvestKey.Compute(relative);

                if (seen.TryGetValue(key, out string? existing))
                {
                    Console.Error.WriteLine("[FAIL] Two drawings map to the same key '" + key + "':");
                    Console.Error.WriteLine("         " + existing);
                    Console.Error.WriteLine("         " + file.FullName);
                    return 1;
                }

                seen[key] = file.FullName;
                lines.Append(key).Append('|').Append(file.FullName).Append("\r\n");
            }

            AtomicTextFile.Write(destPath, lines.ToString());
            Console.WriteLine($"Manifest: {files.Count} drawing(s) -> {destPath}");
            return 0;
        }

        private static void WalkDirectory(
            string currentDir, string rootInputDir, bool recurse, List<FileInfo> found)
        {
            var dirInfo = new DirectoryInfo(currentDir);
            foreach (FileSystemInfo entry in dirInfo.EnumerateFileSystemInfos("*", SearchOption.TopDirectoryOnly))
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    Console.WriteLine("[WARN] Skipping reparse point/junction: " + entry.FullName);
                    continue;
                }

                if (entry is DirectoryInfo subDir)
                {
                    if (recurse)
                    {
                        WalkDirectory(subDir.FullName, rootInputDir, recurse, found);
                    }

                    continue;
                }

                if (entry is FileInfo file
                    && string.Equals(file.Extension, ".dwg", StringComparison.OrdinalIgnoreCase))
                {
                    found.Add(file);
                }
            }
        }
    }
}
