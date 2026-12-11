using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using AEC_Batch_Data_Haravester.Core;

namespace AEC_Batch_Data_Haravester.Output
{
    /// <summary>
    /// Writes one drawing's rows to its own files, temp-then-rename.
    ///
    /// Three properties come from that one decision:
    ///  - a crash mid-drawing leaves .tmp files, never a half-written .csv that a merge
    ///    would happily publish as real data;
    ///  - a re-run replaces the drawing's files instead of appending to them, so the same
    ///    batch run twice produces the same bytes;
    ///  - drawings can be processed in any order, or in parallel later, because no two
    ///    write to the same target.
    ///
    /// Both the entity file and the attribute file are always written (the attribute header
    /// alone is a valid empty table). Optional side files (<c>.tables.csv</c>,
    /// <c>.xdata.csv</c>, <c>.metadata.csv</c>, <c>.metadata.json</c>) use the same
    /// temp-then-rename protocol and stale copies are removed when a re-run produces none.
    /// </summary>
    public sealed class CsvRowSink : IRowSink
    {
        // Large enough that a normal drawing's few hundred rows are one write. The default
        // 1 KiB buffer meant thousands of small writes per file.
        private const int BufferSize = 65536;

        private readonly HarvestOptions _options;
        private readonly CsvFormatter _formatter;
        private readonly AttributeCsvFormatter _attributeFormatter;
        private readonly TableCellCsvFormatter _tableCellFormatter;
        private readonly CustomDataCsvFormatter _customDataFormatter;
        private readonly MetadataCsvFormatter _metadataFormatter;
        private readonly Encoding _encoding;
        private readonly string _tempPath;
        private readonly string _attributeTempPath;
        private readonly string _tableTempPath;
        private readonly string _customDataTempPath;
        private readonly string _metadataCsvTempPath;
        private readonly string _metadataJsonTempPath;
        private readonly StreamWriter _writer;
        private readonly StreamWriter _attributeWriter;
        private StreamWriter? _tableWriter;
        private StreamWriter? _customDataWriter;
        private DrawingMetadata? _metadata;
        private bool _completed;

        public CsvRowSink(
            HarvestOptions options, CsvFormatter formatter, AttributeCsvFormatter attributeFormatter)
        {
            _options = options;
            _formatter = formatter;
            _attributeFormatter = attributeFormatter;
            _tableCellFormatter = new TableCellCsvFormatter(options.ExcelSafe);
            _customDataFormatter = new CustomDataCsvFormatter(options.ExcelSafe);
            _metadataFormatter = new MetadataCsvFormatter(options.ExcelSafe);

            // No BOM by default, so the file opens cleanly in parsers. Windows Excel reads
            // BOM-less UTF-8 as ANSI, so AEC_HARVEST_UTF8_BOM=1 is the opt-in for that.
            _encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: options.Utf8Bom);

            Directory.CreateDirectory(options.RowsFolder);

            string stem = System.IO.Path.Combine(options.RowsFolder, options.Key);
            Path = stem + ".csv";
            AttributePath = stem + ".attributes.csv";
            TablePath = stem + ".tables.csv";
            CustomDataPath = stem + ".xdata.csv";
            MetadataCsvPath = stem + ".metadata.csv";
            MetadataJsonPath = stem + ".metadata.json";

            _tempPath = Path + ".tmp";
            _attributeTempPath = AttributePath + ".tmp";
            _tableTempPath = TablePath + ".tmp";
            _customDataTempPath = CustomDataPath + ".tmp";
            _metadataCsvTempPath = MetadataCsvPath + ".tmp";
            _metadataJsonTempPath = MetadataJsonPath + ".tmp";

            StreamWriter? writer = null;
            StreamWriter? attributeWriter = null;
            StreamWriter? customDataWriter = null;
            try
            {
                writer = Open(_tempPath);
                attributeWriter = Open(_attributeTempPath);

                writer.WriteLine(_formatter.Header);
                attributeWriter.WriteLine(_attributeFormatter.Header);

                if (options.EmitCustomData)
                {
                    customDataWriter = Open(_customDataTempPath);
                    customDataWriter.WriteLine(_customDataFormatter.Header);
                }
            }
            catch
            {
                TryDispose(writer);
                TryDispose(attributeWriter);
                TryDispose(customDataWriter);
                DeleteAllTempFiles();
                throw;
            }

            _writer = writer;
            _attributeWriter = attributeWriter;
            _customDataWriter = customDataWriter;
        }

        /// <summary>The published entity path. It does not exist until <see cref="Complete"/>.</summary>
        public string Path { get; }

        /// <summary>The published attribute path. It does not exist until <see cref="Complete"/>.</summary>
        public string AttributePath { get; }

        public string TablePath { get; }

        public string CustomDataPath { get; }

        public string MetadataCsvPath { get; }

        public string MetadataJsonPath { get; }

        public void Write(IReadOnlyList<HarvestRow> rows)
        {
            foreach (HarvestRow row in rows)
            {
                _writer.WriteLine(_formatter.Row(row));
            }
        }

        public void WriteAttributes(IReadOnlyList<HarvestAttributeRow> rows)
        {
            foreach (HarvestAttributeRow row in rows)
            {
                _attributeWriter.WriteLine(_attributeFormatter.Row(row));
            }
        }

        public void WriteTableCells(IReadOnlyList<HarvestTableCellRow> rows)
        {
            if (rows.Count == 0)
            {
                return;
            }

            if (_tableWriter is null)
            {
                _tableWriter = Open(_tableTempPath);
                _tableWriter.WriteLine(_tableCellFormatter.Header);
            }

            foreach (HarvestTableCellRow row in rows)
            {
                _tableWriter.WriteLine(_tableCellFormatter.Row(row));
            }
        }

        public void WriteCustomData(IReadOnlyList<HarvestCustomDataRow> rows)
        {
            if (!_options.EmitCustomData || rows.Count == 0)
            {
                return;
            }

            if (_customDataWriter is null)
            {
                _customDataWriter = Open(_customDataTempPath);
                _customDataWriter.WriteLine(_customDataFormatter.Header);
            }

            foreach (HarvestCustomDataRow row in rows)
            {
                _customDataWriter.WriteLine(_customDataFormatter.Row(row));
            }
        }

        public void WriteMetadata(DrawingMetadata metadata)
        {
            if (_options.EmitMetadata)
            {
                _metadata = metadata;
            }
        }

        public void Complete()
        {
            // Idempotent: a caller that completes twice must not fail on temp files that
            // have already been moved.
            if (_completed)
            {
                return;
            }

            _writer.Dispose();
            _attributeWriter.Dispose();
            _tableWriter?.Dispose();
            _customDataWriter?.Dispose();

            var published = new List<string>(6);
            try
            {
                File.Move(_tempPath, Path, overwrite: true);
                published.Add(Path);

                File.Move(_attributeTempPath, AttributePath, overwrite: true);
                published.Add(AttributePath);

                if (_tableWriter is not null)
                {
                    File.Move(_tableTempPath, TablePath, overwrite: true);
                    published.Add(TablePath);
                }
                else
                {
                    TryDeleteFile(TablePath);
                }

                if (_customDataWriter is not null)
                {
                    File.Move(_customDataTempPath, CustomDataPath, overwrite: true);
                    published.Add(CustomDataPath);
                }
                else
                {
                    TryDeleteFile(CustomDataPath);
                }

                if (_options.EmitMetadata && _metadata is not null)
                {
                    using (StreamWriter metaWriter = Open(_metadataCsvTempPath))
                    {
                        metaWriter.WriteLine(_metadataFormatter.Header);
                        metaWriter.WriteLine(_metadataFormatter.Row(_metadata));
                    }

                    File.Move(_metadataCsvTempPath, MetadataCsvPath, overwrite: true);
                    published.Add(MetadataCsvPath);

                    File.WriteAllText(
                        _metadataJsonTempPath,
                        MetadataJsonWriter.SerializeStandalone(_metadata),
                        new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                    File.Move(_metadataJsonTempPath, MetadataJsonPath, overwrite: true);
                    published.Add(MetadataJsonPath);
                }
                else
                {
                    TryDeleteFile(MetadataCsvPath);
                    TryDeleteFile(MetadataJsonPath);
                }

                if (!_options.EmitJson)
                {
                    TryDeleteFile(System.IO.Path.Combine(_options.RowsFolder, _options.Key + ".json"));
                }
            }
            catch
            {
                // Never leave half-published output from a partial move sequence.
                foreach (string target in published)
                {
                    TryDeleteFile(target);
                }

                DeleteAllTempFiles();
                throw;
            }

            _completed = true;
        }

        public void Dispose()
        {
            if (_completed)
            {
                return;
            }

            TryDispose(_writer);
            TryDispose(_attributeWriter);
            TryDispose(_tableWriter);
            TryDispose(_customDataWriter);
            DeleteAllTempFiles();
        }

        private StreamWriter Open(string path)
        {
            return new StreamWriter(
                path, append: false, encoding: _encoding, bufferSize: BufferSize);
        }

        private void DeleteAllTempFiles()
        {
            TryDeleteFile(_tempPath);
            TryDeleteFile(_attributeTempPath);
            TryDeleteFile(_tableTempPath);
            TryDeleteFile(_customDataTempPath);
            TryDeleteFile(_metadataCsvTempPath);
            TryDeleteFile(_metadataJsonTempPath);
        }

        private static void TryDispose(StreamWriter? writer)
        {
            try
            {
                writer?.Dispose();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
            }
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
            }
        }
    }
}
