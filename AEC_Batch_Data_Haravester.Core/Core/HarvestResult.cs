using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace AEC_Batch_Data_Haravester.Core
{
    /// <summary>
    /// What one drawing produced. Units travel with the result because the drawing is
    /// disposed by the time the status file is written, so they cannot be read later.
    ///
    /// Entity and attribute rows are counted separately: they go to different files, and
    /// the supervisor's row count is the entity count that the merge must reproduce. An
    /// attribute count that silently equalled the entity count would hide a broken join.
    ///
    /// <see cref="Unsupported"/> is the honesty counter: by class, what the drawing
    /// contained and the registry did not cover. It is data, not a warning, so it travels
    /// with the result instead of being written to a log nobody reads. It is exposed as a
    /// read-only, ordinal-sorted dictionary so a consumer cannot mutate a finished result
    /// and so two runs that saw the same classes report them in the same order.
    /// </summary>
    public sealed record HarvestResult
    {
        public HarvestResult(
            int rowsWritten,
            int attributesWritten,
            int skipped,
            string unit = "",
            int unitCode = 0,
            IReadOnlyDictionary<string, int>? unsupported = null,
            int tableCellsWritten = 0,
            int customDataWritten = 0,
            DrawingMetadata? metadata = null)
        {
            RowsWritten = rowsWritten;
            AttributesWritten = attributesWritten;
            Skipped = skipped;
            Unit = unit ?? string.Empty;
            UnitCode = unitCode;
            Unsupported = Freeze(unsupported);
            TableCellsWritten = tableCellsWritten;
            CustomDataWritten = customDataWritten;
            Metadata = metadata;
        }

        public int RowsWritten { get; }

        public int AttributesWritten { get; }

        public int Skipped { get; }

        public string Unit { get; }

        public int UnitCode { get; }

        public IReadOnlyDictionary<string, int>? Unsupported { get; }

        public int TableCellsWritten { get; }

        public int CustomDataWritten { get; }

        public DrawingMetadata? Metadata { get; }

        public int UnsupportedTotal
        {
            get
            {
                if (Unsupported is null)
                {
                    return 0;
                }

                int total = 0;
                foreach (int count in Unsupported.Values)
                {
                    total += count;
                }

                return total;
            }
        }

        /// <summary>
        /// A read-only copy in ordinal order, even if a caller handed us a mutable
        /// dictionary whose order came from insertion.
        /// </summary>
        private static IReadOnlyDictionary<string, int>? Freeze(
            IReadOnlyDictionary<string, int>? unsupported)
        {
            if (unsupported is null)
            {
                return null;
            }

            if (unsupported is ReadOnlyDictionary<string, int>)
            {
                return unsupported;
            }

            var sorted = new SortedDictionary<string, int>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, int> pair in unsupported)
            {
                sorted[pair.Key] = pair.Value;
            }

            return new ReadOnlyDictionary<string, int>(sorted);
        }
    }
}
