using System;
using System.Collections.Generic;
using System.Globalization;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using AEC_Batch_Data_Haravester.Core;
using AcException = Autodesk.AutoCAD.Runtime.Exception;

namespace AEC_Batch_Data_Haravester.Extraction
{
    /// <summary>
    /// Extracts AutoCAD <see cref="Table"/> entities as a summary entity row (plus bounding
    /// area) paired with long-format non-empty cell rows in <c>&lt;key&gt;.tables.csv</c>.
    /// </summary>
    public sealed class TableExtractor : IEntityExtractor
    {
        private const int MaxLabelLength = 64;

        public RXClass TargetClass => RXClass.GetClass(typeof(Table));

        public EntityExtraction Extract(Entity entity, HarvestContext context)
        {
            var table = (Table)entity;
            string handle = table.Handle.ToString();
            int rowCount = ReadRowCount(table);
            int colCount = ReadColumnCount(table);

            List<HarvestTableCellRow> cells = ReadCells(table, context, handle, rowCount, colCount);
            Point3d position = context.TransformPoint(table.Position);

            var row = new HarvestRow(
                Drawing: context.Drawing,
                Space: context.Space,
                EntityType: EntityKind.Table.ToString(),
                Name: BuildName(table, cells, rowCount, colCount),
                BlockDefinition: string.Empty,
                Layer: table.Layer,
                Handle: handle,
                X: position.X,
                Y: position.Y,
                Z: position.Z,
                Length: null,
                Area: TryArea(table, context),
                Unit: context.Unit,
                UnitCode: context.UnitCode);

            return new EntityExtraction(
                new[] { row },
                Array.Empty<HarvestAttributeRow>(),
                cells);
        }

        private static int ReadRowCount(Table table)
        {
            try
            {
                return table.Rows?.Count ?? 0;
            }
            catch (AcException)
            {
                return 0;
            }
        }

        private static int ReadColumnCount(Table table)
        {
            try
            {
                return table.Columns?.Count ?? 0;
            }
            catch (AcException)
            {
                return 0;
            }
        }

        private static List<HarvestTableCellRow> ReadCells(
            Table table, HarvestContext context, string handle, int rowCount, int colCount)
        {
            var cells = new List<HarvestTableCellRow>();
            if (rowCount <= 0 || colCount <= 0)
            {
                return cells;
            }

            for (int r = 0; r < rowCount; r++)
            {
                for (int c = 0; c < colCount; c++)
                {
                    try
                    {
                        Cell cell = table.Cells[r, c];
                        bool isMerged = cell.IsMerged == true;
                        if (isMerged)
                        {
                            CellRange? range = cell.GetMergeRange();
                            if (range is not null && (range.TopRow != r || range.LeftColumn != c))
                            {
                                continue;
                            }
                        }

                        string text = ReadCellText(cell);
                        if (string.IsNullOrWhiteSpace(text))
                        {
                            continue;
                        }

                        cells.Add(new HarvestTableCellRow(
                            Drawing: context.Drawing,
                            EntityHandle: handle,
                            Container: string.Empty,
                            Row: r,
                            Column: c,
                            Text: text,
                            IsMerged: isMerged));
                    }
                    catch (AcException)
                    {
                    }
                }
            }

            return cells;
        }

        private static string ReadCellText(Cell cell)
        {
            try
            {
                string? formatted = cell.GetTextString(FormatOption.IgnoreMtextFormat);
                if (!string.IsNullOrEmpty(formatted))
                {
                    return TextValue.SingleLine(formatted).Trim();
                }
            }
            catch (AcException)
            {
            }

            return TextValue.SingleLine(cell.TextString).Trim();
        }

        private static string BuildName(
            Table table, IReadOnlyList<HarvestTableCellRow> cells, int rowCount, int colCount)
        {
            string label = cells.Count > 0 ? cells[0].Text : ReadStyleName(table);
            if (label.Length > MaxLabelLength)
            {
                label = label.Substring(0, MaxLabelLength);
            }

            string dims = string.Format(
                CultureInfo.InvariantCulture, "({0}x{1})", rowCount, colCount);

            return string.IsNullOrEmpty(label) ? dims : label + " " + dims;
        }

        private static string ReadStyleName(Table table)
        {
            try
            {
                return TextValue.SingleLine(table.TableStyleName).Trim();
            }
            catch (AcException)
            {
                return string.Empty;
            }
        }

        private static double? TryArea(Table table, HarvestContext context)
        {
            try
            {
                double area = table.Width * table.Height;
                if (!double.IsFinite(area) || area <= 0.0)
                {
                    return null;
                }

                double scaled = context.ScaleArea(area, table.Normal);
                return double.IsFinite(scaled) && scaled > 0.0 ? scaled : (double?)null;
            }
            catch (AcException)
            {
                return null;
            }
        }
    }
}
