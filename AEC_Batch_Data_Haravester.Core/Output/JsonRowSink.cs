using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using AEC_Batch_Data_Haravester.Core;

namespace AEC_Batch_Data_Haravester.Output
{
    /// <summary>
    /// Writes one drawing's complete harvested dataset atomically as a single-line UTF-8
    /// JSON document (<c>&lt;key&gt;.json</c>), suitable both for standalone inspection
    /// and line-delimited NDJSON aggregation (<c>Extracted_BOM.ndjson</c>).
    /// </summary>
    public sealed class JsonRowSink : IRowSink
    {
        private readonly HarvestOptions _options;
        private readonly string _tempPath;
        private readonly List<HarvestRow> _rows = new();
        private readonly List<HarvestAttributeRow> _attributes = new();
        private readonly List<HarvestTableCellRow> _tableCells = new();
        private readonly List<HarvestCustomDataRow> _customData = new();
        private DrawingMetadata? _metadata;
        private HarvestResult? _summary;
        private bool _completed;

        public JsonRowSink(HarvestOptions options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            Directory.CreateDirectory(options.RowsFolder);

            string stem = System.IO.Path.Combine(options.RowsFolder, options.Key);
            Path = stem + ".json";
            AttributePath = Path;
            _tempPath = Path + ".tmp";
        }

        public string Path { get; }

        public string AttributePath { get; }

        public void Write(IReadOnlyList<HarvestRow> rows)
        {
            if (rows.Count > 0)
            {
                _rows.AddRange(rows);
            }
        }

        public void WriteAttributes(IReadOnlyList<HarvestAttributeRow> rows)
        {
            if (rows.Count > 0)
            {
                _attributes.AddRange(rows);
            }
        }

        public void WriteTableCells(IReadOnlyList<HarvestTableCellRow> rows)
        {
            if (rows.Count > 0)
            {
                _tableCells.AddRange(rows);
            }
        }

        public void WriteCustomData(IReadOnlyList<HarvestCustomDataRow> rows)
        {
            if (rows.Count > 0)
            {
                _customData.AddRange(rows);
            }
        }

        public void WriteMetadata(DrawingMetadata metadata)
        {
            _metadata = metadata;
        }

        public void SetSummary(HarvestResult result)
        {
            _summary = result;
        }

        public void Complete()
        {
            if (_completed)
            {
                return;
            }

            try
            {
                using (var stream = new FileStream(
                    _tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
                using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false }))
                {
                    WriteDocument(writer);
                }

                File.Move(_tempPath, Path, overwrite: true);
            }
            catch
            {
                TryDeleteTemp();
                throw;
            }

            _completed = true;
        }

        public void Dispose()
        {
            if (!_completed)
            {
                TryDeleteTemp();
            }
        }

        private void WriteDocument(Utf8JsonWriter writer)
        {
            string drawing = _metadata?.Drawing
                ?? (_rows.Count > 0 ? _rows[0].Drawing : string.Empty);
            string unit = _summary?.Unit
                ?? _metadata?.Unit
                ?? (_rows.Count > 0 ? _rows[0].Unit : string.Empty);
            int unitCode = _summary?.UnitCode
                ?? _metadata?.UnitCode
                ?? (_rows.Count > 0 ? _rows[0].UnitCode : 0);

            writer.WriteStartObject();
            writer.WriteNumber("schema", HarvestSchema.Version);
            writer.WriteString("tool", HarvestSchema.ToolVersion);
            writer.WriteString("drawing", drawing);
            writer.WriteString("unit", unit);
            writer.WriteNumber("unitCode", unitCode);
            writer.WriteNumber("rowsWritten", _summary?.RowsWritten ?? _rows.Count);
            writer.WriteNumber("attributesWritten", _summary?.AttributesWritten ?? _attributes.Count);
            writer.WriteNumber("tableCellsWritten", _summary?.TableCellsWritten ?? _tableCells.Count);
            writer.WriteNumber("customDataWritten", _summary?.CustomDataWritten ?? _customData.Count);
            writer.WriteNumber("skipped", _summary?.Skipped ?? 0);

            writer.WriteStartObject("unsupported");
            if (_summary?.Unsupported is not null)
            {
                foreach (KeyValuePair<string, int> pair in _summary.Unsupported)
                {
                    writer.WriteNumber(pair.Key, pair.Value);
                }
            }

            writer.WriteEndObject();

            writer.WriteStartArray("entities");
            foreach (HarvestRow row in _rows)
            {
                writer.WriteStartObject();
                writer.WriteString("drawing", row.Drawing);
                writer.WriteString("space", row.Space);
                writer.WriteString("entityType", row.EntityType);
                writer.WriteString("name", row.Name);
                writer.WriteString("blockDefinition", row.BlockDefinition);
                writer.WriteString("layer", row.Layer);
                writer.WriteString("handle", row.Handle);
                writer.WriteString("container", row.Container);
                writer.WriteNumber("depth", row.Depth);
                writer.WriteBoolean("isXref", row.IsXref);
                MetadataJsonWriter.WriteNullableNumber(writer, "x", row.X);
                MetadataJsonWriter.WriteNullableNumber(writer, "y", row.Y);
                MetadataJsonWriter.WriteNullableNumber(writer, "z", row.Z);
                MetadataJsonWriter.WriteNullableNumber(writer, "length", row.Length);
                MetadataJsonWriter.WriteNullableNumber(writer, "area", row.Area);
                writer.WriteString("unit", row.Unit);
                writer.WriteNumber("unitCode", row.UnitCode);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();

            writer.WriteStartArray("attributes");
            foreach (HarvestAttributeRow attr in _attributes)
            {
                writer.WriteStartObject();
                writer.WriteString("drawing", attr.Drawing);
                writer.WriteString("entityHandle", attr.EntityHandle);
                writer.WriteString("container", attr.Container);
                writer.WriteString("tag", attr.Tag);
                writer.WriteString("value", attr.Value);
                writer.WriteBoolean("isConstant", attr.IsConstant);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();

            writer.WriteStartArray("tableCells");
            foreach (HarvestTableCellRow cell in _tableCells)
            {
                writer.WriteStartObject();
                writer.WriteString("drawing", cell.Drawing);
                writer.WriteString("entityHandle", cell.EntityHandle);
                writer.WriteString("container", cell.Container);
                writer.WriteNumber("row", cell.Row);
                writer.WriteNumber("column", cell.Column);
                writer.WriteString("text", cell.Text);
                writer.WriteBoolean("isMerged", cell.IsMerged);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();

            writer.WriteStartArray("customData");
            foreach (HarvestCustomDataRow custom in _customData)
            {
                writer.WriteStartObject();
                writer.WriteString("drawing", custom.Drawing);
                writer.WriteString("entityHandle", custom.EntityHandle);
                writer.WriteString("container", custom.Container);
                writer.WriteString("source", custom.Source);
                writer.WriteString("appOrDict", custom.AppOrDict);
                writer.WriteNumber("index", custom.Index);
                writer.WriteNumber("dxfCode", custom.DxfCode);
                writer.WriteString("value", custom.Value);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();

            if (_metadata is not null)
            {
                writer.WritePropertyName("metadata");
                MetadataJsonWriter.WriteMetadataObject(writer, _metadata);
            }
            else
            {
                writer.WriteNull("metadata");
            }

            writer.WriteEndObject();
        }

        private void TryDeleteTemp()
        {
            try
            {
                if (File.Exists(_tempPath))
                {
                    File.Delete(_tempPath);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
            }
        }
    }
}
