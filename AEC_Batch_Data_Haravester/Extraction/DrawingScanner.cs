using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using AEC_Batch_Data_Haravester.Core;
using AEC_Batch_Data_Haravester.Output;
using AcException = Autodesk.AutoCAD.Runtime.Exception;

namespace AEC_Batch_Data_Haravester.Extraction
{
    /// <summary>
    /// Walks every layout space and writes one row per supported entity. Read-only
    /// transaction: nothing is opened ForWrite, nothing is committed back.
    ///
    /// Model space first, then each paper layout in block-table order. Paper space is
    /// where title blocks and view labels live on production drawings; the sample corpus
    /// has only viewports there, which is why enabling it changes no row count on the
    /// samples but is still tested with a synthetic drawing.
    ///
    /// Nested blocks are opt-in (<c>AEC_HARVEST_NESTED=1</c>). When enabled, the scanner
    /// descends into a block reference's definition and reports the geometry it contains,
    /// with the insertion transform applied and the ancestor chain recorded. The default
    /// is off because it multiplies rows on any drawing with block geometry, and because
    /// the same inner definition object is reached once per placement.
    ///
    /// Failure policy, applied per entity: a proxy or corrupt object is skipped and
    /// counted, because that is the one place where "keep harvesting" is the right
    /// recovery. Anything else propagates to the command boundary and fails the drawing.
    ///
    /// Each entity's entity rows and attribute rows are buffered before they reach the
    /// sink, so an extractor that throws half way through cannot publish a partial result.
    /// </summary>
    public sealed class DrawingScanner
    {
        private const string ModelSpaceLabel = "Model";
        private const string PaperSpaceLabel = "Paper";

        /// <summary>
        /// How deep a nested block chain may go before the walk stops. A block can legally
        /// contain itself, directly or through a cycle, so depth alone cannot make the
        /// walk terminate; it is the second guard behind the per-path visited set. Eight
        /// levels is far past any real drawing and cheap even for a pathological one.
        /// </summary>
        private const int MaxBlockDepth = 8;

        private readonly ExtractorRegistry _registry;
        private readonly IModelSpaceResolver _resolver;
        private readonly bool _includeNestedBlocks;
        private readonly HarvestFilter _filter;
        private readonly bool _emitMetadata;
        private readonly bool _emitCustomData;

        public DrawingScanner(
            ExtractorRegistry registry,
            IModelSpaceResolver resolver,
            bool includeNestedBlocks = false,
            HarvestFilter? filter = null,
            bool emitMetadata = false,
            bool emitCustomData = false)
        {
            _registry = registry;
            _resolver = resolver;
            _includeNestedBlocks = includeNestedBlocks;
            _filter = filter ?? HarvestFilter.All;
            _emitMetadata = emitMetadata;
            _emitCustomData = emitCustomData;
        }

        public HarvestResult Scan(Database db, string drawingName, IRowSink sink)
        {
            string unit = db.Insunits.ToString();
            int unitCode = (int)db.Insunits;

            ObjectId modelSpaceId = _resolver.Resolve(db);
            ModelSpaceGuard.EnsureResolved(modelSpaceId.IsNull, drawingName);

            // A side database opened with ReadDwgFile does not load xref contents: the
            // xref's BlockTableRecord exists (and says IsFromExternalReference) but is
            // empty until the xrefs are resolved. Resolving only when nested traversal is
            // requested keeps the default run's cost and behaviour identical, and a
            // missing xref file must not fail the drawing - the block row is still written
            // and still says it came from outside.
            if (_includeNestedBlocks)
            {
                try
                {
                    db.ResolveXrefs(useThreadEngine: false, doNewOnly: false);
                }
                catch (AcException)
                {
                    // Unresolved xref: reported as a block row, with no children.
                }
            }

            var unsupported = new UnsupportedEntities();

            using Transaction tr = db.TransactionManager.StartTransaction();

            if (tr.GetObject(modelSpaceId, OpenMode.ForRead) is not BlockTableRecord modelSpace)
            {
                throw new InvalidOperationException(
                    "model space object is not a BlockTableRecord for '" + drawingName + "'");
            }

            SpaceTotals totals = ScanSpace(
                modelSpace, ModelSpaceLabel, tr, drawingName, unit, unitCode, sink, unsupported);

            // Every paper layout is a BlockTableRecord flagged IsLayout. Enumerating the
            // block table needs no document or LayoutManager, which matters because the
            // batch engine opens side databases that have neither.
            if (_filter.IncludePaperSpace
                && tr.GetObject(db.BlockTableId, OpenMode.ForRead) is BlockTable blockTable)
            {
                if (_includeNestedBlocks)
                {
                    RecordUnresolvedXrefs(blockTable, tr, unsupported);
                }

                foreach (ObjectId id in blockTable)
                {
                    if (id == modelSpaceId || id.IsErased)
                    {
                        continue;
                    }

                    BlockTableRecord? space;
                    try
                    {
                        space = tr.GetObject(id, OpenMode.ForRead) as BlockTableRecord;
                    }
                    catch (AcException)
                    {
                        continue;
                    }

                    if (space is null || !space.IsLayout)
                    {
                        continue;
                    }

                    totals += ScanSpace(
                        space, PaperSpaceLabel, tr, drawingName, unit, unitCode, sink, unsupported);
                }
            }
            else if (_includeNestedBlocks
                && tr.GetObject(db.BlockTableId, OpenMode.ForRead) is BlockTable skippedPaperBt)
            {
                RecordUnresolvedXrefs(skippedPaperBt, tr, unsupported);
            }

            DrawingMetadata? metadata = null;
            if (_emitMetadata)
            {
                metadata = DrawingMetadataReader.Read(db, tr, drawingName, db.Filename ?? string.Empty);
                sink.WriteMetadata(metadata);
            }

            var result = new HarvestResult(
                totals.Rows, totals.Attributes, totals.Skipped, unit, unitCode,
                unsupported.ToSortedDictionary(),
                totals.TableCells,
                totals.CustomData,
                metadata);

            sink.SetSummary(result);
            return result;
        }

        private SpaceTotals ScanSpace(
            BlockTableRecord space,
            string spaceLabel,
            Transaction tr,
            string drawingName,
            string unit,
            int unitCode,
            IRowSink sink,
            UnsupportedEntities unsupported)
        {
            var context = new HarvestContext(tr, drawingName, spaceLabel, unit, unitCode);

            // The layout itself is seeded into the path so a malformed block reference
            // that points back at model space cannot re-enter it.
            var path = new HashSet<ObjectId> { space.ObjectId };

            return ScanEntities(space, context, sink, unsupported, path);
        }

        private SpaceTotals ScanEntities(
            BlockTableRecord container,
            HarvestContext context,
            IRowSink sink,
            UnsupportedEntities unsupported,
            HashSet<ObjectId> path)
        {
            var rowBuffer = new List<HarvestRow>(1);
            var filteredRows = new List<HarvestRow>(1);
            var attributeBuffer = new List<HarvestAttributeRow>(0);
            var tableCellBuffer = new List<HarvestTableCellRow>(0);
            var customDataBuffer = new List<HarvestCustomDataRow>(0);

            int written = 0;
            int attributes = 0;
            int tableCells = 0;
            int customDataCount = 0;
            int skipped = 0;

            foreach (ObjectId id in container)
            {
                if (id.IsErased)
                {
                    continue;
                }

                // Resolve the class before opening the object. RXClass is metadata: it
                // costs nothing to ask, while GetObject opens the object, reads its
                // common data and - for a proxy - may fail. On a drawing full of hatches
                // or dimensions, every unsupported entity used to pay that read for no
                // result. The registry is consulted first so only supported classes are
                // opened at all - and every class it does not know is counted, because
                // otherwise "nothing here" and "nothing we can read" look identical.
                RXClass entityClass;
                try
                {
                    entityClass = id.ObjectClass;
                }
                catch (AcException)
                {
                    unsupported.Add(UnsupportedEntities.UnresolvedClass);
                    continue;
                }

                IEntityExtractor? extractor;
                try
                {
                    extractor = _registry.Resolve(entityClass);
                }
                catch (AcException)
                {
                    // An object whose class cannot even be resolved is not readable.
                    unsupported.Add(ClassKey(entityClass));
                    continue;
                }

                if (extractor is null)
                {
                    unsupported.Add(ClassKey(entityClass));
                    continue;
                }

                Entity? entity;
                try
                {
                    entity = context.Transaction.GetObject(id, OpenMode.ForRead) as Entity;
                }
                catch (AcException)
                {
                    skipped++;
                    continue;
                }
                catch (System.Exception ex) when (ex is not OutOfMemoryException)
                {
                    skipped++;
                    unsupported.Add("(error:" + ex.GetType().Name + ")");
                    continue;
                }

                if (entity is null)
                {
                    continue;
                }

                // An AttributeDefinition is the definition of an attribute, not visible
                // text. Inside a block definition it would otherwise match the DBText
                // extractor and publish a row per tag. The reference's AttributeReference
                // rows are the visible values, and they are handled by BlockExtractor.
                if (_includeNestedBlocks && context.Depth > 0 && entity is AttributeDefinition)
                {
                    continue;
                }

                rowBuffer.Clear();
                filteredRows.Clear();
                attributeBuffer.Clear();
                tableCellBuffer.Clear();
                customDataBuffer.Clear();

                try
                {
                    EntityExtraction extraction = extractor.Extract(entity, context);
                    rowBuffer.AddRange(extraction.Rows);
                    attributeBuffer.AddRange(extraction.Attributes);
                    tableCellBuffer.AddRange(extraction.TableCells);
                }
                catch (AcException)
                {
                    // An entity the extractor cannot read is one lost row set, not a lost
                    // drawing. Counted, never silent.
                    skipped++;
                    continue;
                }
                catch (System.Exception ex) when (ex is not OutOfMemoryException)
                {
                    skipped++;
                    unsupported.Add("(error:" + ex.GetType().Name + ")");
                    continue;
                }

                Stamp(rowBuffer, attributeBuffer, tableCellBuffer, context);

                foreach (HarvestRow row in rowBuffer)
                {
                    if (_filter.Matches(row))
                    {
                        filteredRows.Add(row);
                    }
                }

                if (filteredRows.Count > 0)
                {
                    sink.Write(filteredRows);
                    written += filteredRows.Count;

                    if (attributeBuffer.Count > 0)
                    {
                        sink.WriteAttributes(attributeBuffer);
                        attributes += attributeBuffer.Count;
                    }

                    if (tableCellBuffer.Count > 0)
                    {
                        sink.WriteTableCells(tableCellBuffer);
                        tableCells += tableCellBuffer.Count;
                    }

                    if (_emitCustomData)
                    {
                        IReadOnlyList<HarvestCustomDataRow> custom = CustomDataReader.Read(entity, context);
                        if (custom.Count > 0)
                        {
                            for (int i = 0; i < custom.Count; i++)
                            {
                                customDataBuffer.Add(custom[i] with { Container = context.Container });
                            }

                            sink.WriteCustomData(customDataBuffer);
                            customDataCount += customDataBuffer.Count;
                        }
                    }
                }

                // Never traverse Table's anonymous *T... graphics block: Table is already
                // extracted by TableExtractor.
                if (_includeNestedBlocks && entity is BlockReference block && entity is not Table)
                {
                    foreach (Matrix3d instanceTransform in BlockExtractor.InstanceTransforms(block))
                    {
                        SpaceTotals nested = ScanBlockDefinition(
                            block, instanceTransform, context, sink, unsupported, path);

                        written += nested.Rows;
                        attributes += nested.Attributes;
                        tableCells += nested.TableCells;
                        customDataCount += nested.CustomData;
                        skipped += nested.Skipped;
                    }
                }
            }

            return new SpaceTotals(written, attributes, tableCells, customDataCount, skipped);
        }

        /// <summary>
        /// Walk one block reference's definition, depth-first.
        ///
        /// The visited set is the path, not a global set: the same definition is legitimately
        /// reached once per placement, and a global set would report only the first. The
        /// depth cap is the second line of defence for a definition that reaches itself.
        /// </summary>
        private SpaceTotals ScanBlockDefinition(
            BlockReference block,
            Matrix3d blockTransform,
            HarvestContext parent,
            IRowSink sink,
            UnsupportedEntities unsupported,
            HashSet<ObjectId> path)
        {
            if (parent.Depth >= MaxBlockDepth)
            {
                unsupported.Add("(nested-depth-limit)");
                return default;
            }

            // Walk the evaluated geometry definition (anonymous *U... for dynamic blocks)
            // while naming the container from the authored dynamic block definition when known.
            ObjectId geometryId = BlockInfo.GeometryDefinitionId(block);
            if (geometryId.IsNull)
            {
                geometryId = BlockInfo.DefinitionId(block);
            }

            if (geometryId.IsNull || path.Contains(geometryId))
            {
                return default;
            }

            BlockTableRecord? definition;
            try
            {
                definition = parent.Transaction.GetObject(geometryId, OpenMode.ForRead)
                    as BlockTableRecord;
            }
            catch (AcException)
            {
                // Dangling or unreadable definition: the block row is already written,
                // and there is nothing below it to report.
                return default;
            }

            if (definition is null)
            {
                return default;
            }

            BlockTableRecord? reportedDefinition = BlockInfo.Definition(parent.Transaction, block);
            string containerName = BlockInfo.Name(reportedDefinition ?? definition);
            bool isXref = BlockInfo.IsExternalReference(reportedDefinition ?? definition);
            string insertionLayer = parent.ResolveLayer(block.Layer);

            HarvestContext child = parent.EnterBlock(
                blockTransform,
                new BlockContainer(
                    containerName,
                    block.Handle.ToString(),
                    isXref,
                    insertionLayer));

            path.Add(geometryId);
            try
            {
                return ScanEntities(definition, child, sink, unsupported, path);
            }
            finally
            {
                path.Remove(geometryId);
            }
        }

        /// <summary>
        /// Copy the context's provenance and resolved layer onto every row an extractor
        /// produced. Doing it here rather than in each extractor keeps that knowledge in
        /// one place and means no extractor can forget it.
        /// </summary>
        private static void Stamp(
            List<HarvestRow> rows,
            List<HarvestAttributeRow> attributes,
            List<HarvestTableCellRow> tableCells,
            HarvestContext context)
        {
            for (int i = 0; i < rows.Count; i++)
            {
                HarvestRow row = rows[i];
                rows[i] = row with
                {
                    Layer = context.ResolveLayer(row.Layer),
                    Container = context.Container,
                    Depth = context.Depth,
                    IsXref = row.IsXref || context.IsXref
                };
            }

            for (int i = 0; i < attributes.Count; i++)
            {
                attributes[i] = attributes[i] with { Container = context.Container };
            }

            for (int i = 0; i < tableCells.Count; i++)
            {
                tableCells[i] = tableCells[i] with { Container = context.Container };
            }
        }

        private static void RecordUnresolvedXrefs(
            BlockTable blockTable, Transaction tr, UnsupportedEntities unsupported)
        {
            foreach (ObjectId id in blockTable)
            {
                if (id.IsErased)
                {
                    continue;
                }

                try
                {
                    if (tr.GetObject(id, OpenMode.ForRead) is BlockTableRecord btr
                        && btr.IsFromExternalReference
                        && btr.XrefStatus != XrefStatus.Resolved)
                    {
                        unsupported.Add("(xref-unresolved)");
                    }
                }
                catch (AcException)
                {
                }
            }
        }

        /// <summary>
        /// The name a person would use for the entity: the DXF name ("HATCH", "DIMENSION",
        /// "ACAD_PROXY_ENTITY"), falling back to the .NET class name for classes that do
        /// not publish one. DXF names are stable across releases and match the entity list
        /// in the drawing, which is what makes the census actionable.
        /// </summary>
        private static string ClassKey(RXClass entityClass)
        {
            try
            {
                string? dxf = entityClass.DxfName;
                return string.IsNullOrWhiteSpace(dxf) ? entityClass.Name : dxf!;
            }
            catch (AcException)
            {
                return UnsupportedEntities.UnresolvedClass;
            }
        }

        private readonly struct SpaceTotals
        {
            public SpaceTotals(int rows, int attributes, int tableCells, int customData, int skipped)
            {
                Rows = rows;
                Attributes = attributes;
                TableCells = tableCells;
                CustomData = customData;
                Skipped = skipped;
            }

            public int Rows { get; }

            public int Attributes { get; }

            public int TableCells { get; }

            public int CustomData { get; }

            public int Skipped { get; }

            public static SpaceTotals operator +(SpaceTotals a, SpaceTotals b)
            {
                return new SpaceTotals(
                    a.Rows + b.Rows,
                    a.Attributes + b.Attributes,
                    a.TableCells + b.TableCells,
                    a.CustomData + b.CustomData,
                    a.Skipped + b.Skipped);
            }
        }
    }
}
