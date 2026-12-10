using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace AEC_Batch_Data_Haravester.Reporting
{
    /// <summary>
    /// One fixed-name file explaining a failure that belongs to no single drawing.
    ///
    /// Core Console discards managed stdout and stderr when they are redirected - measured:
    /// a run with no harvest key produced 0 bytes on both - so a message written only to
    /// the console is a message nobody will ever read. The supervisor sees that the status
    /// files are missing, reports "the drawing probably did not open", and sends someone to
    /// inspect a perfectly good DWG. This file is what makes that diagnosis truthful.
    ///
    /// Entries are appended with a timestamp. Overwriting would let a second failure - a
    /// later chunk's, or the same process retrying - erase the first explanation, which is
    /// usually the one that identifies the cause.
    ///
    /// Best effort: it runs while unwinding an existing failure, and must never replace it.
    /// </summary>
    public static class DiagnosticFile
    {
        // UTF-8 without BOM: this is a log, and a BOM would appear as a stray character
        // before the first timestamp.
        private static readonly Encoding Utf8NoBom =
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        /// <summary>Appends one timestamped entry to a named status folder.</summary>
        public static void Write(string statusFolder, string message, string? detail = null)
        {
            try
            {
                Directory.CreateDirectory(statusFolder);

                var sb = new StringBuilder(160);
                sb.Append('[')
                  .Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))
                  .Append("] ")
                  .Append(message);

                if (!string.IsNullOrEmpty(detail))
                {
                    sb.Append(Environment.NewLine).Append(detail);
                }

                sb.AppendLine();

                File.AppendAllText(
                    Path.Combine(statusFolder, Core.HarvestOptions.DiagnosticFileName),
                    sb.ToString(),
                    Utf8NoBom);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
            }
        }

        /// <summary>Appends one timestamped entry to the environment's status folder.</summary>
        public static void Write(string message, string? detail = null)
        {
            string statusFolder = Path.Combine(
                Core.HarvestOptions.ResolveOutputFolder(),
                Core.HarvestOptions.StatusFolderName);

            Write(statusFolder, message, detail);
        }
    }
}
