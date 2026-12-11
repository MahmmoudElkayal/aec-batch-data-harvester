using System;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using AEC_Batch_Data_Haravester.Core;
using AcException = Autodesk.AutoCAD.Runtime.Exception;

namespace AEC_Batch_Data_Haravester.Extraction
{
    /// <summary>
    /// Extracts AutoCAD <see cref="Dimension"/> entities across linear, aligned, radial,
    /// diametric, ordinate, and angular dimension subtypes.
    /// </summary>
    public sealed class DimensionExtractor : IEntityExtractor
    {
        public RXClass TargetClass => RXClass.GetClass(typeof(Dimension));

        public EntityExtraction Extract(Entity entity, HarvestContext context)
        {
            var dimension = (Dimension)entity;
            Point3d? anchor = Anchor(dimension, context);

            return EntityExtraction.FromRow(new HarvestRow(
                Drawing: context.Drawing,
                Space: context.Space,
                EntityType: EntityKind.Dimension.ToString(),
                Name: ReadName(dimension),
                BlockDefinition: string.Empty,
                Layer: dimension.Layer,
                Handle: dimension.Handle.ToString(),
                X: anchor?.X,
                Y: anchor?.Y,
                Z: anchor?.Z,
                Length: Measure(dimension, context),
                Area: null,
                Unit: context.Unit,
                UnitCode: context.UnitCode));
        }

        private static string ReadName(Dimension dimension)
        {
            try
            {
                string overrideText = TextValue.SingleLine(dimension.DimensionText).Trim();
                if (!string.IsNullOrEmpty(overrideText)
                    && !string.Equals(overrideText, "<>", StringComparison.Ordinal))
                {
                    return overrideText;
                }
            }
            catch (AcException)
            {
            }

            try
            {
                return TextValue.SingleLine(dimension.DimensionStyleName);
            }
            catch (AcException)
            {
                return string.Empty;
            }
        }

        private static Point3d? Anchor(Dimension dimension, HarvestContext context)
        {
            try
            {
                return context.TransformPoint(dimension.TextPosition);
            }
            catch (AcException)
            {
                return null;
            }
        }

        private static double? Measure(Dimension dimension, HarvestContext context)
        {
            try
            {
                double measurement = dimension.Measurement;
                if (!double.IsFinite(measurement))
                {
                    return null;
                }

                if (dimension is LineAngularDimension2 || dimension is Point3AngularDimension)
                {
                    return measurement * (180.0 / Math.PI);
                }

                return context.Depth > 0 ? context.ScaleLength(measurement) : measurement;
            }
            catch (AcException)
            {
                return null;
            }
        }
    }
}
