using System;
using System.Collections.Generic;
using AEC_Batch_Data_Haravester.Core;

namespace AEC_Batch_Data_Haravester.Output
{
    /// <summary>
    /// Fans one extraction stream out to multiple <see cref="IRowSink"/> implementations
    /// (such as CSV plus JSON), preserving atomic disposal on failure.
    /// </summary>
    public sealed class CompositeRowSink : IRowSink
    {
        private readonly IRowSink _primary;
        private readonly IRowSink[] _sinks;
        private bool _completed;

        public CompositeRowSink(IRowSink primary, params IRowSink[] secondary)
        {
            _primary = primary ?? throw new ArgumentNullException(nameof(primary));
            _sinks = new IRowSink[1 + secondary.Length];
            _sinks[0] = primary;
            for (int i = 0; i < secondary.Length; i++)
            {
                _sinks[i + 1] = secondary[i] ?? throw new ArgumentNullException(nameof(secondary));
            }
        }

        public string Path => _primary.Path;

        public string AttributePath => _primary.AttributePath;

        public void Write(IReadOnlyList<HarvestRow> rows)
        {
            foreach (IRowSink sink in _sinks)
            {
                sink.Write(rows);
            }
        }

        public void WriteAttributes(IReadOnlyList<HarvestAttributeRow> rows)
        {
            foreach (IRowSink sink in _sinks)
            {
                sink.WriteAttributes(rows);
            }
        }

        public void WriteTableCells(IReadOnlyList<HarvestTableCellRow> rows)
        {
            foreach (IRowSink sink in _sinks)
            {
                sink.WriteTableCells(rows);
            }
        }

        public void WriteCustomData(IReadOnlyList<HarvestCustomDataRow> rows)
        {
            foreach (IRowSink sink in _sinks)
            {
                sink.WriteCustomData(rows);
            }
        }

        public void WriteMetadata(DrawingMetadata metadata)
        {
            foreach (IRowSink sink in _sinks)
            {
                sink.WriteMetadata(metadata);
            }
        }

        public void SetSummary(HarvestResult result)
        {
            foreach (IRowSink sink in _sinks)
            {
                sink.SetSummary(result);
            }
        }

        public void Complete()
        {
            if (_completed)
            {
                return;
            }

            foreach (IRowSink sink in _sinks)
            {
                sink.Complete();
            }

            _completed = true;
        }

        public void Dispose()
        {
            if (_completed)
            {
                return;
            }

            foreach (IRowSink sink in _sinks)
            {
                try
                {
                    sink.Dispose();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                }
            }
        }
    }
}
