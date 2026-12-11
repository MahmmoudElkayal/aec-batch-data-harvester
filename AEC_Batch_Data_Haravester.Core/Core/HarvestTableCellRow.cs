namespace AEC_Batch_Data_Haravester.Core
{
    /// <summary>
    /// One extracted cell from an AutoCAD <c>Table</c> entity, emitted to
    /// <c>&lt;key&gt;.tables.csv</c> / <c>Extracted_Tables.csv</c> (and JSON when enabled).
    /// Links back to the owning table row via <see cref="EntityHandle"/> and
    /// <see cref="Container"/>.
    /// </summary>
    public sealed record HarvestTableCellRow(
        string Drawing,
        string EntityHandle,
        string Container,
        int Row,
        int Column,
        string Text,
        bool IsMerged);
}
