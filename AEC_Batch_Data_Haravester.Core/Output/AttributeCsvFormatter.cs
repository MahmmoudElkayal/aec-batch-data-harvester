using System;
using System.Linq;
using System.Text;
using AEC_Batch_Data_Haravester.Core;

namespace AEC_Batch_Data_Haravester.Output
{
    /// <summary>
    /// The attribute file's schema, in one place - same rule as <see cref="CsvFormatter"/>:
    /// the header and the values come from the same column list, so they cannot drift.
    ///
    /// Long format (one row per attribute) rather than extra columns on the entity row,
    /// because an attribute tag may itself be "#": a wide schema would need a column named
    /// "#" and would change with every batch.
    ///
    /// Every column is text, including <c>IsConstant</c> (1 or 0), so the Excel guard
    /// applies to all of them. That is safe: an attribute value is data, never a number
    /// the pipeline later does arithmetic on.
    /// </summary>
    public sealed class AttributeCsvFormatter
    {
        private readonly bool _excelSafe;

        private static readonly (string Header, Func<HarvestAttributeRow, string> Get, bool Text)[] Columns =
        {
            ("Drawing",      r => r.Drawing,                  true),
            ("EntityHandle", r => r.EntityHandle,             true),
            ("Container",    r => r.Container,                true),
            ("Tag",          r => r.Tag,                      true),
            ("Value",        r => r.Value,                    true),
            ("IsConstant",   r => r.IsConstant ? "1" : "0",   true)
        };

        public AttributeCsvFormatter(bool excelSafe = false)
        {
            _excelSafe = excelSafe;
            Header = CsvFormatter.JoinHeaders(Columns);
        }

        public string Header { get; }

        public string Row(HarvestAttributeRow row)
        {
            return CsvFormatter.FormatRow(row, Columns, _excelSafe);
        }

        /// <summary>Column names, for tests and documentation.</summary>
        public static string[] ColumnNames()
        {
            return CsvFormatter.ExtractColumnNames(Columns);
        }
    }
}
