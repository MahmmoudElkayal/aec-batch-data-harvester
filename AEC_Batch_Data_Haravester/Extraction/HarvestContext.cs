using System;
using System.Collections.Generic;
using System.Text;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using AcException = Autodesk.AutoCAD.Runtime.Exception;

namespace AEC_Batch_Data_Haravester.Extraction
{
    /// <summary>
    /// Everything an extractor needs about the drawing it is reading. The transaction is
    /// here because resolving a block reference's definition is a database read; nothing
    /// in this type is written.
    ///
    /// It also owns the per-space cache of constant block attributes, because that lookup
    /// belongs to the transaction, not to the block extractor: a layout can place the same
    /// door block forty times, and its constant attribute inventory should be read once,
    /// not forty times.
    ///
    /// The transform and container chain are what make nested traversal honest. A child
    /// context is created for each block insertion, so a point read from a block definition
    /// is reported in drawing coordinates and carries the path that led to it. The
    /// top-level context has the identity transform and an empty chain, which is why every
    /// pre-nesting row is unchanged.
    /// </summary>
    public sealed class HarvestContext
    {
        private readonly Dictionary<ObjectId, ConstantAttribute[]> _constantAttributes;
        private readonly BlockContainer[] _containers;

        public HarvestContext(
            Transaction transaction, string drawing, string space, string unit, int unitCode)
            : this(
                transaction, drawing, space, unit, unitCode,
                Matrix3d.Identity, Array.Empty<BlockContainer>(), isXref: false,
                effectiveParentLayer: string.Empty,
                new Dictionary<ObjectId, ConstantAttribute[]>())
        {
        }

        private HarvestContext(
            Transaction transaction,
            string drawing,
            string space,
            string unit,
            int unitCode,
            Matrix3d transform,
            BlockContainer[] containers,
            bool isXref,
            string effectiveParentLayer,
            Dictionary<ObjectId, ConstantAttribute[]> constantAttributes)
        {
            Transaction = transaction;
            Drawing = drawing;
            Space = space;
            Unit = unit;
            UnitCode = unitCode;
            Transform = transform;
            _containers = containers;
            IsXref = isXref;
            EffectiveParentLayer = effectiveParentLayer;
            _constantAttributes = constantAttributes;
            Container = BuildContainer(containers);
            IsUniformScale = containers.Length == 0 || CheckUniformScale(transform);
        }

        public Transaction Transaction { get; }

        public string Drawing { get; }

        /// <summary>"Model" today; "Paper" arrives with paper-space support.</summary>
        public string Space { get; }

        public string Unit { get; }

        public int UnitCode { get; }

        /// <summary>
        /// Maps the coordinate system of the block currently being read to the drawing's
        /// world coordinate system. Identity at the top level. Points read from a nested
        /// block must be passed through <see cref="TransformPoint"/> before they are
        /// written, or they would be reported in the block's private microspace.
        /// </summary>
        public Matrix3d Transform { get; }

        /// <summary>The block references that contain the current entity, outermost first.</summary>
        public string Container { get; }

        /// <summary>How many block references contain the current entity. 0 = top level.</summary>
        public int Depth => _containers.Length;

        /// <summary>True when the entity is inside, or is itself, an external reference.</summary>
        public bool IsXref { get; }

        /// <summary>
        /// Effective layer of the innermost enclosing block reference, after resolving layer
        /// "0" inheritance along the ancestor chain. Empty at the top level.
        /// </summary>
        public string EffectiveParentLayer { get; }

        /// <summary>
        /// True when <see cref="Transform"/> scales all three orthogonal axes equally (allowing
        /// rotation, translation, and mirror reflections). Non-uniform or sheared block scales
        /// need true geometric measurement instead of scalar length multiplication.
        /// </summary>
        public bool IsUniformScale { get; }

        /// <summary>
        /// Maps a nested entity's layer to its effective drawing layer. In AutoCAD, geometry
        /// authored on layer "0" inside a block inherits the insertion's layer (recursively
        /// up the block chain); entities on any named layer keep their own layer.
        /// </summary>
        public string ResolveLayer(string entityLayer)
        {
            if (Depth > 0
                && string.Equals(entityLayer, "0", StringComparison.Ordinal)
                && EffectiveParentLayer.Length > 0)
            {
                return EffectiveParentLayer;
            }

            return entityLayer;
        }

        /// <summary>
        /// The context for an entity inside a block definition.
        ///
        /// <paramref name="blockTransform"/> maps the definition's microspace (MCS) to the
        /// coordinate system of its owner. Because <c>Point3d.TransformBy</c> applies a
        /// column-vector product (M x P), composing child-then-parent is
        /// <c>parent * child</c>; the reversed order would rotate about the wrong origin.
        /// The constant-attribute cache is shared, not copied: the same definition is
        /// already cached by the layout's read.
        /// </summary>
        public HarvestContext EnterBlock(Matrix3d blockTransform, BlockContainer container)
        {
            var containers = new BlockContainer[_containers.Length + 1];
            Array.Copy(_containers, containers, _containers.Length);
            containers[_containers.Length] = container;

            string effectiveLayer = ResolveLayer(container.Layer);

            return new HarvestContext(
                Transaction,
                Drawing,
                Space,
                Unit,
                UnitCode,
                Transform * blockTransform,
                containers,
                IsXref || container.IsXref,
                effectiveLayer,
                _constantAttributes);
        }

        /// <summary>Map a point from the current block's space into drawing coordinates.</summary>
        public Point3d TransformPoint(Point3d point) => point.TransformBy(Transform);

        /// <summary>
        /// The scalar scale of the current transform. Uniformly scaled blocks are exact;
        /// a non-uniformly scaled block has no single length scale, and
        /// <see cref="Matrix3d.GetScale"/> returns the largest axis scale, which is the
        /// conservative choice (never under-reports the extent).
        /// </summary>
        public double Scale => Transform.GetScale();

        /// <summary>Apply <see cref="Scale"/> to a length measured in block space.</summary>
        public double ScaleLength(double length) => length * Scale;

        /// <summary>
        /// How much a planar area on the XY plane grows under <see cref="Transform"/>.
        /// </summary>
        public double AreaScale => AreaScaleForNormal(Vector3d.ZAxis);

        /// <summary>
        /// How much a planar area on the plane perpendicular to <paramref name="normal"/> grows
        /// under <see cref="Transform"/>: the magnitude of the cross product of the transformed
        /// plane unit vectors. Exact for any affine block transform, including non-uniform
        /// scales and 3D orientations.
        /// </summary>
        public double AreaScaleForNormal(Vector3d normal)
        {
            if (Depth == 0)
            {
                return 1.0;
            }

            Vector3d unitNormal = normal.IsZeroLength() ? Vector3d.ZAxis : normal.GetNormal();
            Matrix3d planeToWorld = Matrix3d.PlaneToWorld(unitNormal);
            Vector3d u = Vector3d.XAxis.TransformBy(planeToWorld);
            Vector3d v = Vector3d.YAxis.TransformBy(planeToWorld);

            Point3d origin = TransformPoint(Point3d.Origin);
            Point3d alongU = TransformPoint(Point3d.Origin + u);
            Point3d alongV = TransformPoint(Point3d.Origin + v);

            var lu = new Vector3d(alongU.X - origin.X, alongU.Y - origin.Y, alongU.Z - origin.Z);
            var lv = new Vector3d(alongV.X - origin.X, alongV.Y - origin.Y, alongV.Z - origin.Z);

            return lu.CrossProduct(lv).Length;
        }

        /// <summary>Apply <see cref="AreaScale"/> to an area measured in block space.</summary>
        public double ScaleArea(double area) => area * AreaScale;

        /// <summary>Apply <see cref="AreaScaleForNormal"/> to an area on <paramref name="normal"/>.</summary>
        public double ScaleArea(double area, Vector3d normal) => area * AreaScaleForNormal(normal);

        private static bool CheckUniformScale(Matrix3d transform)
        {
            Point3d origin = Point3d.Origin.TransformBy(transform);
            Point3d px = new Point3d(1.0, 0.0, 0.0).TransformBy(transform);
            Point3d py = new Point3d(0.0, 1.0, 0.0).TransformBy(transform);
            Point3d pz = new Point3d(0.0, 0.0, 1.0).TransformBy(transform);

            var ex = new Vector3d(px.X - origin.X, px.Y - origin.Y, px.Z - origin.Z);
            var ey = new Vector3d(py.X - origin.X, py.Y - origin.Y, py.Z - origin.Z);
            var ez = new Vector3d(pz.X - origin.X, pz.Y - origin.Y, pz.Z - origin.Z);

            double lx = ex.Length;
            double ly = ey.Length;
            double lz = ez.Length;
            double maxLen = Math.Max(lx, Math.Max(ly, lz));
            if (maxLen <= 1e-12)
            {
                return true;
            }

            const double tol = 1e-6;
            if (Math.Abs(lx - ly) > tol * maxLen || Math.Abs(lx - lz) > tol * maxLen)
            {
                return false;
            }

            if (Math.Abs(ex.DotProduct(ey)) > tol * lx * ly
                || Math.Abs(ex.DotProduct(ez)) > tol * lx * lz
                || Math.Abs(ey.DotProduct(ez)) > tol * ly * lz)
            {
                return false;
            }

            return true;
        }

        /// <summary>
        /// The constant attributes of a block definition, in definition order.
        ///
        /// Constant attributes are the ones AutoCAD does not copy onto the reference: the
        /// definition is used directly for every insertion (confirmed by
        /// <c>AttributeDefinition.Constant</c>: "no Attribute will be created during
        /// insertion"). Reading only <c>BlockReference.AttributeCollection</c> therefore
        /// loses every constant value in the drawing.
        ///
        /// A proxy or unreadable definition yields an empty list: a block with unreadable
        /// constants is still a block row.
        /// </summary>
        public IReadOnlyList<ConstantAttribute> ConstantAttributes(ObjectId definitionId)
        {
            if (definitionId.IsNull)
            {
                return Array.Empty<ConstantAttribute>();
            }

            if (_constantAttributes.TryGetValue(definitionId, out ConstantAttribute[]? cached))
            {
                return cached;
            }

            var found = new List<ConstantAttribute>();

            try
            {
                if (Transaction.GetObject(definitionId, OpenMode.ForRead) is BlockTableRecord definition)
                {
                    foreach (ObjectId id in definition)
                    {
                        if (id.IsErased)
                        {
                            continue;
                        }

                        try
                        {
                            if (Transaction.GetObject(id, OpenMode.ForRead) is AttributeDefinition attribute
                                && attribute.Constant)
                            {
                                found.Add(new ConstantAttribute(attribute.Tag, ReadText(attribute)));
                            }
                        }
                        catch (AcException)
                        {
                            // One unreadable definition object must not lose the others.
                        }
                    }
                }
            }
            catch (AcException)
            {
                // Dangling or proxy definition: no constants, but the block row survives.
            }

            ConstantAttribute[] result = found.ToArray();
            _constantAttributes[definitionId] = result;
            return result;
        }

        private static string ReadText(AttributeDefinition attribute)
        {
            if (attribute.IsMTextAttributeDefinition)
            {
                try
                {
                    using MText? mtext = attribute.MTextAttributeDefinition;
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

        /// <summary>
        /// Render the ancestor chain as "Name@Handle &gt; Name@Handle".
        ///
        /// The handle is part of the path on purpose: two placements of the same outer
        /// block contain the same inner definition objects, so the inner entity handles
        /// repeat. The handle makes each placement distinguishable without adding a second
        /// path column.
        /// </summary>
        private static string BuildContainer(BlockContainer[] containers)
        {
            if (containers.Length == 0)
            {
                return string.Empty;
            }

            var sb = new StringBuilder(32);
            for (int i = 0; i < containers.Length; i++)
            {
                if (i > 0)
                {
                    sb.Append(" > ");
                }

                BlockContainer container = containers[i];
                if (container.Name.Length > 0)
                {
                    sb.Append(container.Name);
                }

                if (container.Handle.Length > 0)
                {
                    if (container.Name.Length > 0)
                    {
                        sb.Append('@');
                    }

                    sb.Append(container.Handle);
                }

                if (container.Name.Length == 0 && container.Handle.Length == 0)
                {
                    sb.Append("(block)");
                }
            }

            return sb.ToString();
        }
    }

    /// <summary>
    /// One block reference on the path to an entity. <see cref="IsXref"/> marks a
    /// reference whose definition is an external drawing, so every row below it can say
    /// that it came from outside this file.
    /// </summary>
    public readonly record struct BlockContainer(
        string Name, string Handle, bool IsXref, string Layer = "");

    /// <summary>One constant attribute: the tag and the value every insertion shares.</summary>
    public readonly record struct ConstantAttribute(string Tag, string Value);
}
