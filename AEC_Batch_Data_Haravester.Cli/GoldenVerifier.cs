using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace AEC_Batch_Data_Haravester.Cli
{
    /// <summary>
    /// Verifies <c>tests\golden\summary.csv</c> byte integrity (SHA-256, UTF-8 without BOM,
    /// CRLF endings, row counts) and optionally compares <c>Output\Extracted_*.csv</c> against
    /// the golden baseline.
    /// </summary>
    internal static class GoldenVerifier
    {
        public static int Verify(string root, string? goldenDir = null, bool compareOutput = false)
        {
            string fullRoot = Path.GetFullPath(root);
            string resolvedGolden = string.IsNullOrWhiteSpace(goldenDir)
                ? Path.Combine(fullRoot, "tests", "golden")
                : Path.GetFullPath(goldenDir);
            string summaryPath = Path.Combine(resolvedGolden, "summary.csv");

            if (!File.Exists(summaryPath))
            {
                Console.Error.WriteLine("[FAIL] Missing " + summaryPath);
                return 1;
            }

            byte[] summaryBytes = File.ReadAllBytes(summaryPath);
            if (HasUtf8Bom(summaryBytes))
            {
                Console.Error.WriteLine("[FAIL] summary.csv starts with a UTF-8 BOM.");
                return 1;
            }

            List<SummaryRecord> summaryRows = ReadSummary(summaryPath);
            if (summaryRows.Count == 0)
            {
                Console.Error.WriteLine("[FAIL] summary.csv lists no drawings.");
                return 1;
            }

            int failures = 0;
            int totalEntityRows = 0;
            int totalAttrRows = 0;
            var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

            foreach (SummaryRecord entry in summaryRows)
            {
                (int rows, bool ok) entityCheck = VerifyFamily(
                    resolvedGolden, entry.File, entry.Bytes, entry.Rows, entry.Sha256, strictUtf8, ref failures);
                (int rows, bool ok) attrCheck = VerifyFamily(
                    resolvedGolden, entry.AttributeFile, entry.AttributeBytes, entry.AttributeRows,
                    entry.AttributeSha256, strictUtf8, ref failures);

                if (entityCheck.ok) totalEntityRows += entityCheck.rows;
                if (attrCheck.ok) totalAttrRows += attrCheck.rows;

                Console.WriteLine(
                    $"{entry.Drawing,-22} {entry.Rows,6} entity rows  {entry.AttributeRows,5} attribute rows  "
                    + (entityCheck.ok && attrCheck.ok ? "ok" : "FAIL"));
            }

            Console.WriteLine();
            Console.WriteLine($"golden baseline: {summaryRows.Count} drawing(s), {totalEntityRows} entity rows, {totalAttrRows} attribute rows");

            if (failures > 0)
            {
                Console.Error.WriteLine($"[FAIL] {failures} golden baseline check(s) failed.");
                return 1;
            }

            if (!compareOutput)
            {
                Console.WriteLine("[OK] every golden file matches summary.csv byte-for-byte.");
                return 0;
            }

            return CompareMergedOutput(fullRoot, resolvedGolden, summaryRows);
        }

        private static int CompareMergedOutput(
            string root, string goldenDir, List<SummaryRecord> summaryRows)
        {
            string bomPath = Path.Combine(root, "Output", "Extracted_BOM.csv");
            string attrPath = Path.Combine(root, "Output", "Extracted_Attributes.csv");

            if (!File.Exists(bomPath) || !File.Exists(attrPath))
            {
                Console.Error.WriteLine("[FAIL] Merged output CSVs not found under " + Path.Combine(root, "Output"));
                return 1;
            }

            (string Header, Dictionary<string, List<string>> Groups) entities = GroupByDrawing(bomPath);
            (string Header, Dictionary<string, List<string>> Groups) attrs = GroupByDrawing(attrPath);

            int drifted = 0;
            foreach (SummaryRecord expected in summaryRows)
            {
                if (!entities.Groups.TryGetValue(expected.Drawing, out List<string>? entityRows))
                {
                    Console.Error.WriteLine("  MISSING " + expected.Drawing);
                    drifted++;
                    continue;
                }

                attrs.Groups.TryGetValue(expected.Drawing, out List<string>? attrRows);
                byte[] actualEntityBytes = BuildCsvBytes(entities.Header, entityRows);
                byte[] actualAttrBytes = BuildCsvBytes(attrs.Header, attrRows);

                byte[] goldenEntityBytes = File.ReadAllBytes(Path.Combine(goldenDir, expected.File));
                byte[] goldenAttrBytes = File.ReadAllBytes(Path.Combine(goldenDir, expected.AttributeFile));

                if (!actualEntityBytes.AsSpan().SequenceEqual(goldenEntityBytes)
                    || !actualAttrBytes.AsSpan().SequenceEqual(goldenAttrBytes))
                {
                    Console.Error.WriteLine("  CHANGED " + expected.Drawing);
                    drifted++;
                }
            }

            foreach (string drawing in entities.Groups.Keys)
            {
                bool known = false;
                foreach (SummaryRecord s in summaryRows)
                {
                    if (string.Equals(s.Drawing, drawing, StringComparison.Ordinal))
                    {
                        known = true;
                        break;
                    }
                }

                if (!known)
                {
                    Console.Error.WriteLine("  EXTRA   " + drawing);
                    drifted++;
                }
            }

            if (drifted > 0)
            {
                Console.Error.WriteLine($"[DRIFT] {drifted} drawing(s) differed from golden baseline.");
                return 2;
            }

            Console.WriteLine("[OK] Output matches the baseline byte-for-byte.");
            return 0;
        }

        private static (int Rows, bool Ok) VerifyFamily(
            string goldenDir, string fileName, long expectedBytes, int expectedRows,
            string expectedHash, Encoding strictUtf8, ref int failures)
        {
            if (string.IsNullOrWhiteSpace(fileName))
            {
                failures++;
                return (0, false);
            }

            string path = Path.Combine(goldenDir, fileName);
            if (!File.Exists(path))
            {
                Console.Error.WriteLine("[FAIL] Missing golden file: " + fileName);
                failures++;
                return (0, false);
            }

            byte[] bytes = File.ReadAllBytes(path);
            if (bytes.Length != expectedBytes)
            {
                Console.Error.WriteLine($"[FAIL] {fileName}: {bytes.Length} bytes, summary expects {expectedBytes}");
                failures++;
                return (0, false);
            }

            string sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            if (!string.Equals(sha, expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                Console.Error.WriteLine($"[FAIL] {fileName}: SHA-256 {sha}, summary expects {expectedHash}");
                failures++;
                return (0, false);
            }

            if (HasUtf8Bom(bytes))
            {
                Console.Error.WriteLine($"[FAIL] {fileName}: starts with UTF-8 BOM");
                failures++;
                return (0, false);
            }

            string text;
            try
            {
                text = strictUtf8.GetString(bytes);
            }
            catch (DecoderFallbackException ex)
            {
                Console.Error.WriteLine($"[FAIL] {fileName}: invalid UTF-8 ({ex.Message})");
                failures++;
                return (0, false);
            }

            if (text.Length == 0 || !text.EndsWith("\r\n", StringComparison.Ordinal))
            {
                Console.Error.WriteLine($"[FAIL] {fileName}: missing trailing CRLF");
                failures++;
                return (0, false);
            }

            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == '\n' && (i == 0 || text[i - 1] != '\r'))
                {
                    Console.Error.WriteLine($"[FAIL] {fileName}: bare LF detected");
                    failures++;
                    return (0, false);
                }
            }

            string[] lines = text.Substring(0, text.Length - 2).Split("\r\n");
            int dataRows = lines.Length - 1;
            if (dataRows != expectedRows)
            {
                Console.Error.WriteLine($"[FAIL] {fileName}: {dataRows} data row(s), summary expects {expectedRows}");
                failures++;
                return (0, false);
            }

            return (dataRows, true);
        }

        private static bool HasUtf8Bom(byte[] bytes)
        {
            return bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        }

        private static (string Header, Dictionary<string, List<string>> Groups) GroupByDrawing(string path)
        {
            string[] lines = File.ReadAllLines(path);
            string header = lines.Length > 0 ? lines[0] : string.Empty;
            var groups = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            for (int i = 1; i < lines.Length; i++)
            {
                if (string.IsNullOrWhiteSpace(lines[i]))
                {
                    continue;
                }

                string drawing = ReadCsvFields(lines[i])[0];
                if (!groups.TryGetValue(drawing, out List<string>? list))
                {
                    list = new List<string>();
                    groups[drawing] = list;
                }

                list.Add(lines[i]);
            }

            return (header, groups);
        }

        private static byte[] BuildCsvBytes(string header, List<string>? rows)
        {
            var sb = new StringBuilder(header.Length + ((rows?.Count ?? 0) * 64));
            sb.Append(header).Append("\r\n");
            if (rows is not null)
            {
                foreach (string row in rows)
                {
                    sb.Append(row).Append("\r\n");
                }
            }

            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(sb.ToString());
        }

        private static List<SummaryRecord> ReadSummary(string summaryPath)
        {
            string[] lines = File.ReadAllLines(summaryPath);
            var list = new List<SummaryRecord>();
            for (int i = 1; i < lines.Length; i++)
            {
                if (string.IsNullOrWhiteSpace(lines[i]))
                {
                    continue;
                }

                List<string> f = ReadCsvFields(lines[i]);
                if (f.Count < 9)
                {
                    continue;
                }

                list.Add(new SummaryRecord(
                    f[0],
                    int.Parse(f[1], CultureInfo.InvariantCulture),
                    long.Parse(f[2], CultureInfo.InvariantCulture),
                    f[3],
                    f[4],
                    int.Parse(f[5], CultureInfo.InvariantCulture),
                    long.Parse(f[6], CultureInfo.InvariantCulture),
                    f[7],
                    f[8]));
            }

            return list;
        }

        private static List<string> ReadCsvFields(string line)
        {
            var fields = new List<string>();
            int i = 0;
            while (i <= line.Length)
            {
                if (i == line.Length)
                {
                    fields.Add(string.Empty);
                    break;
                }

                if (line[i] == '"')
                {
                    i++;
                    var sb = new StringBuilder();
                    while (i < line.Length)
                    {
                        if (line[i] == '"')
                        {
                            if (i + 1 < line.Length && line[i + 1] == '"')
                            {
                                sb.Append('"');
                                i += 2;
                                continue;
                            }

                            i++;
                            break;
                        }

                        sb.Append(line[i++]);
                    }

                    fields.Add(sb.ToString());
                    if (i < line.Length && line[i] == ',')
                    {
                        i++;
                        continue;
                    }

                    break;
                }

                int comma = line.IndexOf(',', i);
                if (comma < 0)
                {
                    fields.Add(line.Substring(i));
                    break;
                }

                fields.Add(line.Substring(i, comma - i));
                i = comma + 1;
            }

            return fields;
        }

        private sealed record SummaryRecord(
            string Drawing,
            int Rows,
            long Bytes,
            string Sha256,
            string File,
            int AttributeRows,
            long AttributeBytes,
            string AttributeSha256,
            string AttributeFile);
    }
}
