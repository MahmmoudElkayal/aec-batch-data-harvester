using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using AEC_Batch_Data_Haravester.Core;

namespace AEC_Batch_Data_Haravester.Output
{
    /// <summary>
    /// Shared reflection-free JSON serializer for <see cref="DrawingMetadata"/> and
    /// finite numbers, keeping <see cref="CsvRowSink"/> and <see cref="JsonRowSink"/>
    /// on a single serialization contract.
    /// </summary>
    internal static class MetadataJsonWriter
    {
        public static string SerializeStandalone(DrawingMetadata metadata)
        {
            using var buffer = new System.IO.MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = false }))
            {
                WriteMetadataObject(writer, metadata);
            }

            return Encoding.UTF8.GetString(buffer.ToArray());
        }

        public static void WriteMetadataObject(Utf8JsonWriter writer, DrawingMetadata metadata)
        {
            writer.WriteStartObject();
            writer.WriteString("drawing", metadata.Drawing);
            writer.WriteString("filePath", metadata.FilePath);
            writer.WriteString("unit", metadata.Unit);
            writer.WriteNumber("unitCode", metadata.UnitCode);
            writer.WriteString("dwgVersion", metadata.DwgVersion);
            writer.WriteString("title", metadata.Title);
            writer.WriteString("subject", metadata.Subject);
            writer.WriteString("author", metadata.Author);
            writer.WriteString("keywords", metadata.Keywords);
            writer.WriteString("comments", metadata.Comments);
            writer.WriteString("lastSavedBy", metadata.LastSavedBy);
            writer.WriteString("revisionNumber", metadata.RevisionNumber);
            writer.WriteString("hyperlinkBase", metadata.HyperlinkBase);

            WritePoint(writer, "extMin", metadata.ExtMinX, metadata.ExtMinY, metadata.ExtMinZ);
            WritePoint(writer, "extMax", metadata.ExtMaxX, metadata.ExtMaxY, metadata.ExtMaxZ);

            writer.WriteStartObject("customProperties");
            var sortedProps = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, string> pair in metadata.CustomProperties)
            {
                sortedProps[pair.Key] = pair.Value;
            }
            foreach (KeyValuePair<string, string> pair in sortedProps)
            {
                writer.WriteString(pair.Key, pair.Value);
            }

            writer.WriteEndObject();

            writer.WriteStartArray("layers");
            foreach (LayerInfo layer in metadata.Layers)
            {
                writer.WriteStartObject();
                writer.WriteString("name", layer.Name);
                writer.WriteBoolean("isOff", layer.IsOff);
                writer.WriteBoolean("isFrozen", layer.IsFrozen);
                writer.WriteBoolean("isLocked", layer.IsLocked);
                writer.WriteBoolean("isPlottable", layer.IsPlottable);
                writer.WriteString("color", layer.Color);
                writer.WriteString("linetype", layer.Linetype);
                writer.WriteString("description", layer.Description);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();

            WriteStringArray(writer, "layouts", metadata.Layouts);
            WriteStringArray(writer, "textStyles", metadata.TextStyles);
            WriteStringArray(writer, "dimStyles", metadata.DimStyles);
            writer.WriteEndObject();
        }

        public static void WriteNullableNumber(Utf8JsonWriter writer, string name, double? value)
        {
            if (!value.HasValue || !double.IsFinite(value.Value))
            {
                writer.WriteNull(name);
                return;
            }

            double v = value.Value == 0.0 ? 0.0 : value.Value;
            writer.WriteNumber(name, v);
        }

        private static void WritePoint(
            Utf8JsonWriter writer, string name, double? x, double? y, double? z)
        {
            if (!x.HasValue || !y.HasValue || !z.HasValue
                || !double.IsFinite(x.Value)
                || !double.IsFinite(y.Value)
                || !double.IsFinite(z.Value))
            {
                writer.WriteNull(name);
                return;
            }

            writer.WriteStartObject(name);
            WriteNullableNumber(writer, "x", x);
            WriteNullableNumber(writer, "y", y);
            WriteNullableNumber(writer, "z", z);
            writer.WriteEndObject();
        }

        private static void WriteStringArray(
            Utf8JsonWriter writer, string name, IReadOnlyList<string> items)
        {
            writer.WriteStartArray(name);
            foreach (string item in items)
            {
                writer.WriteStringValue(item);
            }

            writer.WriteEndArray();
        }
    }
}
