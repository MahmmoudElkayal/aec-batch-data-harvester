using System;
using System.Globalization;
using AEC_Batch_Data_Haravester.Core;

namespace AEC_Batch_Data_Haravester.Output
{
    /// <summary>One-row-per-drawing CSV formatter for drawing summary metadata.</summary>
    public sealed class MetadataCsvFormatter
    {
        private readonly bool _excelSafe;

        private static readonly (string Header, Func<DrawingMetadata, string> Get, bool Text)[] Columns =
        {
            ("Drawing",        m => m.Drawing,                                                      true),
            ("Unit",           m => m.Unit,                                                         true),
            ("UnitCode",       m => m.UnitCode.ToString(CultureInfo.InvariantCulture),              false),
            ("DwgVersion",     m => m.DwgVersion,                                                   true),
            ("Title",          m => m.Title,                                                        true),
            ("Subject",        m => m.Subject,                                                      true),
            ("Author",         m => m.Author,                                                       true),
            ("LastSavedBy",    m => m.LastSavedBy,                                                  true),
            ("RevisionNumber", m => m.RevisionNumber,                                               true),
            ("LayerCount",     m => m.Layers.Count.ToString(CultureInfo.InvariantCulture),          false),
            ("LayoutCount",    m => m.Layouts.Count.ToString(CultureInfo.InvariantCulture),         false),
            ("TextStyleCount", m => m.TextStyles.Count.ToString(CultureInfo.InvariantCulture),      false),
            ("DimStyleCount",  m => m.DimStyles.Count.ToString(CultureInfo.InvariantCulture),       false),
            ("ExtMinX",        m => CsvFormatter.Number(m.ExtMinX),                                 false),
            ("ExtMinY",        m => CsvFormatter.Number(m.ExtMinY),                                 false),
            ("ExtMaxX",        m => CsvFormatter.Number(m.ExtMaxX),                                 false),
            ("ExtMaxY",        m => CsvFormatter.Number(m.ExtMaxY),                                 false)
        };

        public MetadataCsvFormatter(bool excelSafe = false)
        {
            _excelSafe = excelSafe;
            Header = CsvFormatter.JoinHeaders(Columns);
        }

        public string Header { get; }

        public string Row(DrawingMetadata metadata)
        {
            return CsvFormatter.FormatRow(metadata, Columns, _excelSafe);
        }

        public static string[] ColumnNames()
        {
            return CsvFormatter.ExtractColumnNames(Columns);
        }
    }
}
