using System;
using System.Globalization;
using AEC_Batch_Data_Haravester.Core;

namespace AEC_Batch_Data_Haravester.Output
{
    /// <summary>
    /// Long-format CSV formatter for entity <c>XData</c> and
    /// <c>ExtensionDictionary</c> <c>Xrecord</c> entries.
    /// </summary>
    public sealed class CustomDataCsvFormatter
    {
        private readonly bool _excelSafe;

        private static readonly (string Header, Func<HarvestCustomDataRow, string> Get, bool Text)[] Columns =
        {
            ("Drawing",      r => r.Drawing,                                         true),
            ("EntityHandle", r => r.EntityHandle,                                    true),
            ("Container",    r => r.Container,                                       true),
            ("Source",       r => r.Source,                                          true),
            ("AppOrDict",    r => r.AppOrDict,                                       true),
            ("Index",        r => r.Index.ToString(CultureInfo.InvariantCulture),    false),
            ("DxfCode",      r => r.DxfCode.ToString(CultureInfo.InvariantCulture),  false),
            ("Value",        r => r.Value,                                           true)
        };

        public CustomDataCsvFormatter(bool excelSafe = false)
        {
            _excelSafe = excelSafe;
            Header = CsvFormatter.JoinHeaders(Columns);
        }

        public string Header { get; }

        public string Row(HarvestCustomDataRow row)
        {
            return CsvFormatter.FormatRow(row, Columns, _excelSafe);
        }

        public static string[] ColumnNames()
        {
            return CsvFormatter.ExtractColumnNames(Columns);
        }
    }
}
