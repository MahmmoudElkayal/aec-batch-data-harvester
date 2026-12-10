using System.Collections.Generic;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using AEC_Batch_Data_Haravester.Core;
using AcException = Autodesk.AutoCAD.Runtime.Exception;

namespace AEC_Batch_Data_Haravester.Extraction
{
    /// <summary>
    /// Placed block (mechanical equipment, furniture, doors, ...), plus the attributes it
    /// carries. One block reference is one entity row and N attribute rows, in two files.
    /// An <see cref="MInsertBlock"/> array expands to one row per grid placement.
    ///
    /// An unreadable attribute loses that attribute, never the block: the block row is the
    /// join target, and a missing tag is visibly missing whereas a missing block is
    /// invisible.
    /// </summary>
    public sealed class BlockExtractor : IEntityExtractor
    {
        public RXClass TargetClass => RXClass.GetClass(typeof(BlockReference));

        public EntityExtraction Extract(Entity entity, HarvestContext context)
        {
            var block = (BlockReference)entity;
            string handle = block.Handle.ToString();
            BlockTableRecord? definition = BlockInfo.Definition(context.Transaction, block);
            string blockDefinition = BlockInfo.Name(definition);
            bool isXref = BlockInfo.IsExternalReference(definition);

            IReadOnlyList<HarvestAttributeRow> attributes = AllAttributes(block, context, handle);

            if (block is MInsertBlock minsert
                && minsert.Rows >= 1 && minsert.Columns >= 1
                && (minsert.Rows > 1 || minsert.Columns > 1))
            {
                IReadOnlyList<Matrix3d> placements = InstanceTransforms(block);
                var rows = new HarvestRow[placements.Count];
                for (int i = 0; i < placements.Count; i++)
                {
                    Point3d position = context.TransformPoint(Point3d.Origin.TransformBy(placements[i]));
                    rows[i] = BuildRow(
                        context, block, blockDefinition, handle, position, isXref);
                }

                return new EntityExtraction(rows, attributes);
            }

            // A nested insertion's Position is in its owner block's microspace, so it is
            // mapped through the context transform. At the top level that transform is
            // identity and the value is exactly what it always was.
            Point3d singlePosition = context.TransformPoint(block.Position);
            return new EntityExtraction(
                new[] { BuildRow(context, block, blockDefinition, handle, singlePosition, isXref) },
                attributes);
        }

        /// <summary>
        /// Placement transforms in owner space: one for a normal block reference, or
        /// <c>Rows * Columns</c> for an <see cref="MInsertBlock"/> array.
        /// </summary>
        internal static IReadOnlyList<Matrix3d> InstanceTransforms(BlockReference block)
        {
            try
            {
                if (block is MInsertBlock minsert
                    && minsert.Rows >= 1 && minsert.Columns >= 1
                    && (minsert.Rows > 1 || minsert.Columns > 1))
                {
                    Vector3d normal = minsert.Normal.IsZeroLength()
                        ? Vector3d.ZAxis
                        : minsert.Normal.GetNormal();
                    Matrix3d planeToWorld = Matrix3d.PlaneToWorld(normal);
                    Vector3d colDir = Vector3d.XAxis.RotateBy(minsert.Rotation, Vector3d.ZAxis)
                        .TransformBy(planeToWorld);
                    Vector3d rowDir = Vector3d.YAxis.RotateBy(minsert.Rotation, Vector3d.ZAxis)
                        .TransformBy(planeToWorld);
                    Matrix3d baseTransform = minsert.BlockTransform;

                    var transforms = new List<Matrix3d>(minsert.Rows * minsert.Columns);
                    for (int r = 0; r < minsert.Rows; r++)
                    {
                        Vector3d rowOffset = rowDir * (r * minsert.RowSpacing);
                        for (int c = 0; c < minsert.Columns; c++)
                        {
                            Vector3d colOffset = colDir * (c * minsert.ColumnSpacing);
                            transforms.Add(
                                Matrix3d.Displacement(colOffset + rowOffset) * baseTransform);
                        }
                    }

                    return transforms;
                }

                return new[] { block.BlockTransform };
            }
            catch (AcException)
            {
                return System.Array.Empty<Matrix3d>();
            }
        }

        private static HarvestRow BuildRow(
            HarvestContext context,
            BlockReference block,
            string blockDefinition,
            string handle,
            Point3d position,
            bool isXref)
        {
            return new HarvestRow(
                Drawing: context.Drawing,
                Space: context.Space,
                EntityType: EntityKind.Block.ToString(),
                Name: block.Name,
                BlockDefinition: blockDefinition,
                Layer: block.Layer,
                Handle: handle,
                X: position.X,
                Y: position.Y,
                Z: position.Z,
                Length: null,
                Area: null,
                Unit: context.Unit,
                UnitCode: context.UnitCode,
                IsXref: isXref);
        }

        /// <summary>
        /// The reference's own attributes plus the definition's constant ones.
        ///
        /// Constant attributes never appear in <c>AttributeCollection</c> - AutoCAD reuses
        /// the definition instead of creating a copy - so a reader that only walks the
        /// collection reports <c>IsConstant: 0</c> forever and silently drops the values.
        /// Both sets join to the block row by handle; the tag says which kind it was.
        /// </summary>
        private static IReadOnlyList<HarvestAttributeRow> AllAttributes(
            BlockReference block, HarvestContext context, string handle)
        {
            List<HarvestAttributeRow> rows = Attributes(block, context, handle);

            ObjectId definitionId = BlockInfo.GeometryDefinitionId(block);
            if (definitionId.IsNull)
            {
                definitionId = BlockInfo.DefinitionId(block);
            }

            foreach (ConstantAttribute constant in context.ConstantAttributes(definitionId))
            {
                rows.Add(new HarvestAttributeRow(
                    Drawing: context.Drawing,
                    EntityHandle: handle,
                    Tag: constant.Tag,
                    Value: TextValue.SingleLine(constant.Value),
                    IsConstant: true));
            }

            return rows;
        }

        private static List<HarvestAttributeRow> Attributes(
            BlockReference block, HarvestContext context, string handle)
        {
            var rows = new List<HarvestAttributeRow>();

            // Constant attributes live on the block definition, not on the reference, so
            // this collection holds the referenced (variable) ones. The flag is still read
            // from the object rather than assumed, because the corpus has no constant
            // attribute to generalise from.
            foreach (ObjectId id in block.AttributeCollection)
            {
                if (id.IsErased)
                {
                    continue;
                }

                try
                {
                    if (context.Transaction.GetObject(id, OpenMode.ForRead)
                        is not AttributeReference attribute)
                    {
                        continue;
                    }

                    rows.Add(new HarvestAttributeRow(
                        Drawing: context.Drawing,
                        EntityHandle: handle,
                        Tag: attribute.Tag,
                        Value: TextValue.SingleLine(ReadText(attribute)),
                        IsConstant: attribute.IsConstant));
                }
                catch (AcException)
                {
                    // A proxy or erased attribute: skip it, keep the block and the rest.
                }
            }

            return rows;
        }

        private static string ReadText(AttributeReference attribute)
        {
            if (attribute.IsMTextAttribute)
            {
                try
                {
                    using MText? mtext = attribute.MTextAttribute;
                    if (mtext is not null)
                    {
                        return mtext.Text;
                    }
                }
                catch (AcException)
                {
                }
            }

            return attribute.TextString;
        }
    }
}
