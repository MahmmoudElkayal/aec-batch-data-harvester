using System;
using System.Collections;
using System.Collections.Generic;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using AEC_Batch_Data_Haravester.Core;
using AcException = Autodesk.AutoCAD.Runtime.Exception;

namespace AEC_Batch_Data_Haravester.Extraction
{
    /// <summary>
    /// Reads drawing-level properties, bounding extents, layers, layouts, text styles,
    /// and dimension styles from a read-only transaction.
    /// </summary>
    internal static class DrawingMetadataReader
    {
        private const double UnsetExtentThreshold = 1e19;

        public static DrawingMetadata Read(
            Database db, Transaction tr, string drawingName, string filePath)
        {
            string unit = db.Insunits.ToString();
            int unitCode = (int)db.Insunits;
            string dwgVersion = ReadDwgVersion(db);

            string title = string.Empty;
            string subject = string.Empty;
            string author = string.Empty;
            string keywords = string.Empty;
            string comments = string.Empty;
            string lastSavedBy = string.Empty;
            string revisionNumber = string.Empty;
            string hyperlinkBase = string.Empty;
            var customProps = new SortedDictionary<string, string>(StringComparer.Ordinal);

            try
            {
                DatabaseSummaryInfo info = db.SummaryInfo;
                title = info.Title ?? string.Empty;
                subject = info.Subject ?? string.Empty;
                author = info.Author ?? string.Empty;
                keywords = info.Keywords ?? string.Empty;
                comments = info.Comments ?? string.Empty;
                lastSavedBy = info.LastSavedBy ?? string.Empty;
                revisionNumber = info.RevisionNumber ?? string.Empty;
                hyperlinkBase = info.HyperlinkBase ?? string.Empty;

                IDictionaryEnumerator? enumerator = info.CustomProperties;
                if (enumerator is not null)
                {
                    while (enumerator.MoveNext())
                    {
                        string? key = enumerator.Key?.ToString();
                        if (!string.IsNullOrEmpty(key))
                        {
                            customProps[key!] = enumerator.Value?.ToString() ?? string.Empty;
                        }
                    }
                }
            }
            catch (AcException)
            {
            }

            (double? minX, double? minY, double? minZ, double? maxX, double? maxY, double? maxZ) =
                ReadExtents(db);

            return new DrawingMetadata(
                Drawing: drawingName,
                FilePath: filePath,
                Unit: unit,
                UnitCode: unitCode,
                DwgVersion: dwgVersion,
                Title: title,
                Subject: subject,
                Author: author,
                Keywords: keywords,
                Comments: comments,
                LastSavedBy: lastSavedBy,
                RevisionNumber: revisionNumber,
                HyperlinkBase: hyperlinkBase,
                ExtMinX: minX,
                ExtMinY: minY,
                ExtMinZ: minZ,
                ExtMaxX: maxX,
                ExtMaxY: maxY,
                ExtMaxZ: maxZ,
                CustomProperties: customProps,
                Layers: ReadLayers(db, tr),
                Layouts: ReadLayouts(db, tr),
                TextStyles: ReadSymbolNames(db.TextStyleTableId, tr),
                DimStyles: ReadSymbolNames(db.DimStyleTableId, tr));
        }

        private static string ReadDwgVersion(Database db)
        {
            try
            {
                return db.OriginalFileVersion.ToString();
            }
            catch (AcException)
            {
                return string.Empty;
            }
        }

        private static (double?, double?, double?, double?, double?, double?) ReadExtents(Database db)
        {
            try
            {
                Point3d min = db.Extmin;
                Point3d max = db.Extmax;
                if (!double.IsFinite(min.X) || !double.IsFinite(min.Y) || !double.IsFinite(min.Z)
                    || !double.IsFinite(max.X) || !double.IsFinite(max.Y) || !double.IsFinite(max.Z)
                    || min.X > max.X || min.Y > max.Y || min.Z > max.Z
                    || Math.Abs(min.X) >= UnsetExtentThreshold || Math.Abs(max.X) >= UnsetExtentThreshold)
                {
                    return (null, null, null, null, null, null);
                }

                return (min.X, min.Y, min.Z, max.X, max.Y, max.Z);
            }
            catch (AcException)
            {
                return (null, null, null, null, null, null);
            }
        }

        private static IReadOnlyList<LayerInfo> ReadLayers(Database db, Transaction tr)
        {
            var layers = new List<LayerInfo>();
            if (db.LayerTableId.IsNull || tr.GetObject(db.LayerTableId, OpenMode.ForRead) is not SymbolTable table)
            {
                return layers;
            }

            foreach (ObjectId id in table)
            {
                if (id.IsErased)
                {
                    continue;
                }

                try
                {
                    if (tr.GetObject(id, OpenMode.ForRead) is not LayerTableRecord layer)
                    {
                        continue;
                    }

                    string linetype = ReadLinetypeName(layer.LinetypeObjectId, tr);
                    string color = layer.Color?.ColorNameForDisplay
                        ?? layer.Color?.ToString()
                        ?? string.Empty;

                    layers.Add(new LayerInfo(
                        Name: layer.Name ?? string.Empty,
                        IsOff: layer.IsOff,
                        IsFrozen: layer.IsFrozen,
                        IsLocked: layer.IsLocked,
                        IsPlottable: layer.IsPlottable,
                        Color: color,
                        Linetype: linetype,
                        Description: layer.Description ?? string.Empty));
                }
                catch (AcException)
                {
                }
            }

            layers.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.Ordinal));
            return layers;
        }

        private static string ReadLinetypeName(ObjectId linetypeId, Transaction tr)
        {
            if (linetypeId.IsNull || linetypeId.IsErased)
            {
                return string.Empty;
            }

            try
            {
                return tr.GetObject(linetypeId, OpenMode.ForRead) is SymbolTableRecord lt
                    ? lt.Name ?? string.Empty
                    : string.Empty;
            }
            catch (AcException)
            {
                return string.Empty;
            }
        }

        private static IReadOnlyList<string> ReadLayouts(Database db, Transaction tr)
        {
            var items = new List<(int TabOrder, string Name)>();
            if (db.LayoutDictionaryId.IsNull
                || tr.GetObject(db.LayoutDictionaryId, OpenMode.ForRead) is not DBDictionary dict)
            {
                return Array.Empty<string>();
            }

            foreach (DBDictionaryEntry entry in dict)
            {
                if (entry.Value.IsNull || entry.Value.IsErased)
                {
                    continue;
                }

                try
                {
                    if (tr.GetObject(entry.Value, OpenMode.ForRead) is Layout layout)
                    {
                        string name = string.IsNullOrEmpty(layout.LayoutName)
                            ? entry.Key
                            : layout.LayoutName;
                        items.Add((layout.TabOrder, name));
                    }
                }
                catch (AcException)
                {
                }
            }

            items.Sort((a, b) =>
            {
                int cmp = a.TabOrder.CompareTo(b.TabOrder);
                return cmp != 0 ? cmp : string.Compare(a.Name, b.Name, StringComparison.Ordinal);
            });

            var result = new string[items.Count];
            for (int i = 0; i < items.Count; i++)
            {
                result[i] = items[i].Name;
            }

            return result;
        }

        private static IReadOnlyList<string> ReadSymbolNames(ObjectId tableId, Transaction tr)
        {
            var names = new List<string>();
            if (tableId.IsNull || tr.GetObject(tableId, OpenMode.ForRead) is not SymbolTable table)
            {
                return names;
            }

            foreach (ObjectId id in table)
            {
                if (id.IsErased)
                {
                    continue;
                }

                try
                {
                    if (tr.GetObject(id, OpenMode.ForRead) is SymbolTableRecord rec
                        && !string.IsNullOrEmpty(rec.Name))
                    {
                        names.Add(rec.Name);
                    }
                }
                catch (AcException)
                {
                }
            }

            names.Sort(StringComparer.Ordinal);
            return names;
        }
    }
}
