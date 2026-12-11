using System.Collections.Generic;

namespace AEC_Batch_Data_Haravester.Core
{
    /// <summary>Inventory record for one layer table entry in a drawing.</summary>
    public sealed record LayerInfo(
        string Name,
        bool IsOff,
        bool IsFrozen,
        bool IsLocked,
        bool IsPlottable,
        string Color,
        string Linetype,
        string Description);

    /// <summary>
    /// Drawing-level properties and symbol inventories captured when
    /// <c>AEC_HARVEST_METADATA=1</c> or <c>AEC_HARVEST_JSON=1</c>.
    /// </summary>
    public sealed record DrawingMetadata(
        string Drawing,
        string FilePath,
        string Unit,
        int UnitCode,
        string DwgVersion,
        string Title,
        string Subject,
        string Author,
        string Keywords,
        string Comments,
        string LastSavedBy,
        string RevisionNumber,
        string HyperlinkBase,
        double? ExtMinX,
        double? ExtMinY,
        double? ExtMinZ,
        double? ExtMaxX,
        double? ExtMaxY,
        double? ExtMaxZ,
        IReadOnlyDictionary<string, string> CustomProperties,
        IReadOnlyList<LayerInfo> Layers,
        IReadOnlyList<string> Layouts,
        IReadOnlyList<string> TextStyles,
        IReadOnlyList<string> DimStyles);
}
