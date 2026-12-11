using System;
using System.Globalization;
using AEC_Batch_Data_Haravester.Core;

namespace AEC_Batch_Data_Haravester.Output
{
    /// <summary>
    /// Long-format CSV formatter for AutoCAD <c>Table</c> cells
    /// (<c>Row</c>/<c>Column</c> joined cleanly without inflating the entity schema).
    /// </summary>
    public sealed class TableCellCsvFormatter
    {
        private readonly bool _excelSafe;

        private static readonly (string Header, Func<HarvestTableCellRow, string> Get, bool Text)[] Columns =
        {
            ("Drawing",      r => r.Drawing,                                        true),
            ("EntityHandle", r => r.EntityHandle,                                   true),
            ("Container",    r => r.Container,                                      true),
            ("Row",          r => r.Row.ToString(CultureInfo.InvariantCulture),     false),
            ("Column",       r => r.Column.ToString(CultureInfo.InvariantCulture),  false),
            ("Text",         r => r.Text,                                           true),
            ("IsMerged",     r => r.IsMerged ? "1" : "0",                           false)
        };

        public TableCellCsvFormatter(bool excelSafe = false)
        {
            _excelSafe = excelSafe;
            Header = CsvFormatter.JoinHeaders(Columns);
        }

        public string Header { get; }

        public string Row(HarvestTableCellRow row)
        {
            return CsvFormatter.FormatRow(row, Columns, _excelSafe);
        }

        public static string[] ColumnNames()
        {
            return CsvFormatter.ExtractColumnNames(Columns);
        }
    }
}
