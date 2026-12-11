using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;

namespace Harvest.FixtureBuilder
{
    public sealed class FixtureCommands
    {
        [CommandMethod("BuildHarvestFixture")]
        public void BuildHarvestFixture()
        {
            Database db = HostApplicationServices.WorkingDatabase;
            if (db is null)
            {
                return;
            }

            using (Transaction tr = db.TransactionManager.StartTransaction())
            {
                EnsureLayer(db, tr, "AREAPROBE");
                EnsureLayer(db, tr, "XDATAPROBE");

                var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

                var alignedDim = new AlignedDimension(
                    new Point3d(0.0, 0.0, 0.0),
                    new Point3d(25.0, 0.0, 0.0),
                    new Point3d(12.5, 5.0, 0.0),
                    "25 TYP",
                    db.Dimstyle)
                {
                    Layer = "AREAPROBE"
                };
                ms.AppendEntity(alignedDim);
                tr.AddNewlyCreatedDBObject(alignedDim, true);

                var rotatedDim = new RotatedDimension(
                    0.0,
                    new Point3d(0.0, 10.0, 0.0),
                    new Point3d(15.0, 10.0, 0.0),
                    new Point3d(7.5, 14.0, 0.0),
                    string.Empty,
                    db.Dimstyle)
                {
                    Layer = "AREAPROBE"
                };
                ms.AppendEntity(rotatedDim);
                tr.AddNewlyCreatedDBObject(rotatedDim, true);

                var table = new Table
                {
                    TableStyle = db.Tablestyle,
                    Position = new Point3d(50.0, 50.0, 0.0),
                    Layer = "AREAPROBE"
                };
                table.SetSize(3, 2);
                for (int r = 0; r < table.Rows.Count; r++) { table.Rows[r].Height = 5.0; }
                for (int c = 0; c < table.Columns.Count; c++) { table.Columns[c].Width = 20.0; }
                table.MergeCells(CellRange.Create(table, 0, 0, 0, 1));
                table.Cells[0, 0].TextString = "BOM SCHEDULE";
                table.Cells[1, 0].TextString = "ITEM";
                table.Cells[1, 1].TextString = "QTY";
                table.Cells[2, 0].TextString = "DOOR";
                table.Cells[2, 1].TextString = "4";
                table.GenerateLayout();
                ms.AppendEntity(table);
                tr.AddNewlyCreatedDBObject(table, true);

                EnsureRegApp(db, tr, "AEC_TEST_APP");

                var probeLine = new Line(
                    new Point3d(0.0, 20.0, 0.0),
                    new Point3d(10.0, 20.0, 0.0))
                {
                    Layer = "XDATAPROBE"
                };
                ms.AppendEntity(probeLine);
                tr.AddNewlyCreatedDBObject(probeLine, true);

                using (var xdata = new ResultBuffer(
                    new TypedValue((int)DxfCode.ExtendedDataRegAppName, "AEC_TEST_APP"),
                    new TypedValue((int)DxfCode.ExtendedDataAsciiString, "XD-PROBE"),
                    new TypedValue((int)DxfCode.ExtendedDataReal, 99.5)))
                {
                    probeLine.XData = xdata;
                }

                probeLine.CreateExtensionDictionary();
                var extDict = (DBDictionary)tr.GetObject(probeLine.ExtensionDictionary, OpenMode.ForWrite);
                var xrec = new Xrecord
                {
                    Data = new ResultBuffer(
                        new TypedValue((int)DxfCode.Text, "XR-PROBE"),
                        new TypedValue((int)DxfCode.Real, 42.5))
                };
                extDict.SetAt("AEC_META", xrec);
                tr.AddNewlyCreatedDBObject(xrec, true);

                tr.Commit();
            }

            var infoBuilder = new DatabaseSummaryInfoBuilder(db.SummaryInfo)
            {
                Title = "Coverage Fixture",
                Author = "Harvest Test"
            };
            infoBuilder.CustomPropertyTable["ProjectCode"] = "AEC-2026";
            db.SummaryInfo = infoBuilder.ToDatabaseSummaryInfo();
        }

        private static void EnsureLayer(Database db, Transaction tr, string layerName)
        {
            var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
            if (lt.Has(layerName))
            {
                return;
            }

            lt.UpgradeOpen();
            var rec = new LayerTableRecord { Name = layerName };
            lt.Add(rec);
            tr.AddNewlyCreatedDBObject(rec, true);
        }

        private static void EnsureRegApp(Database db, Transaction tr, string appName)
        {
            var rat = (RegAppTable)tr.GetObject(db.RegAppTableId, OpenMode.ForRead);
            if (rat.Has(appName))
            {
                return;
            }

            rat.UpgradeOpen();
            var rec = new RegAppTableRecord { Name = appName };
            rat.Add(rec);
            tr.AddNewlyCreatedDBObject(rec, true);
        }
    }
}
