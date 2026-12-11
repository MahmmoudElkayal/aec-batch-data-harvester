using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace AEC_Batch_Data_Haravester.Core
{
    /// <summary>
    /// One rule for what a batch key may be, shared by the manifest parser and by
    /// <see cref="HarvestOptions"/>.
    ///
    /// A key becomes a file name stem in three places: <c>&lt;key&gt;.csv</c>,
    /// <c>&lt;key&gt;.ok</c> and <c>&lt;key&gt;.rows</c>. Anything that is not a plain file
    /// name would put a result where the supervisor never looks, or nowhere at all, so the
    /// key is validated once, centrally, instead of being re-checked (or not) at each use.
    ///
    /// The rules are Windows' file-name rules because the pipeline runs on Windows and the
    /// same manifest must be accepted on every machine that could run it; checking only the
    /// host's rules would let a key pass on Linux and fail on Windows.
    /// </summary>
    public static class HarvestKey
    {
        /// <summary>Long enough for "0007-Drawing Name-1a2b3c4d", short enough to be safe.</summary>
        public const int MaxLength = 120;

        private static readonly HashSet<string> ReservedDeviceNames =
            new(StringComparer.OrdinalIgnoreCase)
            {
                "CON", "PRN", "AUX", "NUL",
                "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
                "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
            };

        // Checked explicitly rather than only through Path.GetInvalidFileNameChars, because
        // that list is host-dependent: on Unix it is just NUL and '/', which would let a
        // key through that Windows cannot create.
        private static readonly char[] WindowsIllegalCharacters =
            { '/', '\\', ':', '*', '?', '"', '<', '>', '|' };

        private static readonly char[] HostIllegalCharacters = Path.GetInvalidFileNameChars();

        /// <summary>
        /// Derives the deterministic, file-system-safe batch key for a drawing path relative
        /// to <c>Input_DWGs</c>, matching <c>tools\build-manifest.ps1</c>: sanitized stem
        /// (at most 40 characters) followed by <c>-</c> and the first 8 lowercase hex digits
        /// of the SHA-256 of the lower-cased normalized relative path.
        /// </summary>
        public static string Compute(string relativePath)
        {
            if (relativePath is null)
            {
                throw new ArgumentNullException(nameof(relativePath));
            }

            string normalized = relativePath.Replace('/', '\\').TrimStart('\\');
            int lastSeparator = normalized.LastIndexOf('\\');
            string leaf = lastSeparator >= 0 ? normalized.Substring(lastSeparator + 1) : normalized;

            string rawStem = Path.GetFileNameWithoutExtension(leaf) ?? string.Empty;
            var clean = new StringBuilder(rawStem.Length + 1);
            foreach (char c in rawStem)
            {
                if (c < ' '
                    || Array.IndexOf(WindowsIllegalCharacters, c) >= 0
                    || Array.IndexOf(HostIllegalCharacters, c) >= 0)
                {
                    clean.Append('_');
                }
                else
                {
                    clean.Append(c);
                }
            }

            string stem = clean.ToString().TrimEnd('.', ' ');
            if (string.IsNullOrWhiteSpace(stem))
            {
                stem = "drawing";
            }

            if (stem.StartsWith("#", StringComparison.Ordinal))
            {
                stem = "_" + stem;
            }

            if (stem.Length > 40)
            {
                stem = stem.Substring(0, 40).TrimEnd('.', ' ');
                if (string.IsNullOrWhiteSpace(stem))
                {
                    stem = "drawing";
                }
            }

            byte[] pathBytes = Encoding.UTF8.GetBytes(normalized.ToLowerInvariant());
            byte[] digest = SHA256.HashData(pathBytes);
            string hash8 = Convert.ToHexString(digest).ToLowerInvariant().Substring(0, 8);
            return stem + "-" + hash8;
        }

        /// <summary>
        /// Validates a key and returns its trimmed form. <paramref name="error"/> is null on
        /// success and a short, user-facing reason on failure. On failure
        /// <paramref name="normalizedKey"/> still carries the trimmed input, which is what
        /// callers put in their exception message.
        /// </summary>
        public static bool TryValidate(string? rawKey, out string normalizedKey, out string? error)
        {
            normalizedKey = string.Empty;
            error = null;

            if (string.IsNullOrWhiteSpace(rawKey))
            {
                error = "the key is blank";
                return false;
            }

            string key = rawKey!.Trim();
            normalizedKey = key;

            if (key.Length > MaxLength)
            {
                error = "the key is longer than " + MaxLength + " characters";
                return false;
            }

            if (key == "." || key == "..")
            {
                error = "the key may not be '.' or '..'";
                return false;
            }

            if (key.EndsWith(".", StringComparison.Ordinal)
                || key.EndsWith(" ", StringComparison.Ordinal))
            {
                // Windows silently strips these, so two distinct keys could collide on one
                // file name - the exact silent failure the key exists to prevent.
                error = "the key may not end with '.' or a space";
                return false;
            }

            foreach (char c in key)
            {
                if (c < ' '
                    || Array.IndexOf(WindowsIllegalCharacters, c) >= 0
                    || Array.IndexOf(HostIllegalCharacters, c) >= 0)
                {
                    error = "the key contains a character that is not allowed in a file name";
                    return false;
                }
            }

            int dot = key.IndexOf('.');
            string baseName = dot < 0 ? key : key.Substring(0, dot);
            if (ReservedDeviceNames.Contains(baseName))
            {
                // "NUL.txt" is not a file on Windows; it is the null device. A status file
                // written there would vanish without an error.
                error = "the key is a reserved Windows device name: " + baseName;
                return false;
            }

            return true;
        }
    }
}
