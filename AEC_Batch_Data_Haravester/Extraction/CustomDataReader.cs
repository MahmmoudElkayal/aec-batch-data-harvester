using System;
using System.Collections.Generic;
using System.Globalization;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using AEC_Batch_Data_Haravester.Core;
using AcException = Autodesk.AutoCAD.Runtime.Exception;

namespace AEC_Batch_Data_Haravester.Extraction
{
    /// <summary>
    /// Reads entity <c>XData</c> (<c>ResultBuffer</c>) and
    /// <c>ExtensionDictionary</c> <c>Xrecord</c> entries when <c>AEC_HARVEST_XDATA=1</c>.
    /// </summary>
    internal static class CustomDataReader
    {
        private const int MaxDictionaryDepth = 3;

        public static IReadOnlyList<HarvestCustomDataRow> Read(Entity entity, HarvestContext context)
        {
            var rows = new List<HarvestCustomDataRow>();
            string handle = entity.Handle.ToString();

            ReadXData(entity, context.Drawing, handle, rows);

            try
            {
                ObjectId dictId = entity.ExtensionDictionary;
                if (!dictId.IsNull && !dictId.IsErased)
                {
                    var visited = new HashSet<ObjectId>();
                    ReadDictionary(
                        dictId, context.Transaction, context.Drawing, handle,
                        prefix: string.Empty, depth: 0, visited, rows);
                }
            }
            catch (AcException)
            {
            }

            return rows;
        }

        private static void ReadXData(
            Entity entity, string drawing, string handle, List<HarvestCustomDataRow> rows)
        {
            try
            {
                using ResultBuffer? xdata = entity.XData;
                if (xdata is null)
                {
                    return;
                }

                string appName = "(default)";
                int index = 0;

                foreach (TypedValue tv in xdata)
                {
                    if (tv.TypeCode == (int)DxfCode.ExtendedDataRegAppName)
                    {
                        appName = TextValue.SingleLine(tv.Value?.ToString() ?? string.Empty);
                        index = 0;
                        continue;
                    }

                    rows.Add(new HarvestCustomDataRow(
                        Drawing: drawing,
                        EntityHandle: handle,
                        Container: string.Empty,
                        Source: "XData",
                        AppOrDict: appName,
                        Index: index++,
                        DxfCode: tv.TypeCode,
                        Value: FormatTypedValue(tv)));
                }
            }
            catch (AcException)
            {
            }
        }

        private static void ReadDictionary(
            ObjectId dictId,
            Transaction tr,
            string drawing,
            string handle,
            string prefix,
            int depth,
            HashSet<ObjectId> visited,
            List<HarvestCustomDataRow> rows)
        {
            if (depth >= MaxDictionaryDepth || !visited.Add(dictId))
            {
                return;
            }

            try
            {
                if (tr.GetObject(dictId, OpenMode.ForRead) is not DBDictionary dict)
                {
                    return;
                }

                foreach (DBDictionaryEntry entry in dict)
                {
                    if (entry.Value.IsNull || entry.Value.IsErased)
                    {
                        continue;
                    }

                    string path = string.IsNullOrEmpty(prefix)
                        ? entry.Key
                        : prefix + "/" + entry.Key;

                    try
                    {
                        DBObject? obj = tr.GetObject(entry.Value, OpenMode.ForRead);
                        if (obj is Xrecord xrec)
                        {
                            using ResultBuffer? data = xrec.Data;
                            if (data is null)
                            {
                                continue;
                            }

                            int index = 0;
                            foreach (TypedValue tv in data)
                            {
                                rows.Add(new HarvestCustomDataRow(
                                    Drawing: drawing,
                                    EntityHandle: handle,
                                    Container: string.Empty,
                                    Source: "Xrecord",
                                    AppOrDict: path,
                                    Index: index++,
                                    DxfCode: tv.TypeCode,
                                    Value: FormatTypedValue(tv)));
                            }
                        }
                        else if (obj is DBDictionary)
                        {
                            ReadDictionary(
                                entry.Value, tr, drawing, handle,
                                path, depth + 1, visited, rows);
                        }
                    }
                    catch (AcException)
                    {
                    }
                }
            }
            catch (AcException)
            {
            }
        }

        private static string FormatTypedValue(TypedValue tv)
        {
            object? val = tv.Value;
            if (val is null)
            {
                return string.Empty;
            }

            return val switch
            {
                Point3d p3 => string.Format(
                    CultureInfo.InvariantCulture, "{0:0.###},{1:0.###},{2:0.###}", p3.X, p3.Y, p3.Z),
                Point2d p2 => string.Format(
                    CultureInfo.InvariantCulture, "{0:0.###},{1:0.###}", p2.X, p2.Y),
                double d => double.IsFinite(d)
                    ? d.ToString("0.###", CultureInfo.InvariantCulture)
                    : string.Empty,
                float f => float.IsFinite(f)
                    ? f.ToString("0.###", CultureInfo.InvariantCulture)
                    : string.Empty,
                byte[] bytes => BitConverter.ToString(bytes).Replace("-", string.Empty),
                IFormattable formattable => TextValue.SingleLine(
                    formattable.ToString(null, CultureInfo.InvariantCulture)),
                _ => TextValue.SingleLine(val.ToString())
            };
        }
    }
}
