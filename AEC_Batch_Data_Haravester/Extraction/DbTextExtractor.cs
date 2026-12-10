using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using AEC_Batch_Data_Haravester.Core;

namespace AEC_Batch_Data_Haravester.Extraction
{
    /// <summary>
    /// Single-line text. The text itself goes in the Name column - it is the only free
    /// text column, and a row whose content is invisible would add a count without adding
    /// data. Position is the insertion point.
    /// </summary>
    public sealed class DbTextExtractor : IEntityExtractor
    {
        public RXClass TargetClass => RXClass.GetClass(typeof(DBText));

        public EntityExtraction Extract(Entity entity, HarvestContext context)
        {
            var text = (DBText)entity;
            Point3d anchor = UsesAlignmentPoint(text) ? text.AlignmentPoint : text.Position;
            Point3d position = context.TransformPoint(anchor);

            return EntityExtraction.FromRow(new HarvestRow(
                Drawing: context.Drawing,
                Space: context.Space,
                EntityType: EntityKind.DBText.ToString(),
                Name: TextValue.SingleLine(text.TextString),
                BlockDefinition: string.Empty,
                Layer: text.Layer,
                Handle: text.Handle.ToString(),
                X: position.X,
                Y: position.Y,
                Z: position.Z,
                Length: null,
                Area: null,
                Unit: context.Unit,
                UnitCode: context.UnitCode));
        }

        private static bool UsesAlignmentPoint(DBText text)
        {
            // For centered/right/middle-aligned DBText, Position can remain (0,0,0) while
            // AlignmentPoint carries the placement coordinate; Left/Align/Fit anchor at Position.
            return (text.HorizontalMode != TextHorizontalMode.TextLeft
                    && text.HorizontalMode != TextHorizontalMode.TextAlign
                    && text.HorizontalMode != TextHorizontalMode.TextFit)
                || text.VerticalMode != TextVerticalMode.TextBase;
        }
    }
}
