using System;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using AcException = Autodesk.AutoCAD.Runtime.Exception;

namespace AEC_Batch_Data_Haravester.Extraction
{
    /// <summary>
    /// Measuring an entity is the one geometric read that can legitimately fail on a valid
    /// object (a degenerate or open curve cannot be measured). A missing measurement must
    /// not cost the row, so every measured extractor goes through here.
    ///
    /// This is per type rather than on the Curve base class because the managed API does
    /// not put Length on Curve: Polyline, Line and Arc each expose their own, and a circle
    /// is measured by its circumference. One helper keeps the failure policy identical
    /// without pretending the API is more uniform than it is.
    ///
    /// Every measurement takes the context so a nested block's length is reported in
    /// drawing units rather than in the block's microspace. A line is measured from its
    /// transformed endpoints, which stays exact under a non-uniform block scale; the other
    /// curves use the transform's scalar scale. Areas use <see cref="HarvestContext.ScaleArea"/>,
    /// which is exact for a planar affine transform.
    /// </summary>
    internal static class CurveLength
    {
        private const int SimpsonIntervals = 64;
        private const int CurveSampleSegments = 128;

        public static double? TryMeasure(Polyline polyline, HarvestContext context)
            => Try(() =>
            {
                if (context.Depth == 0 || context.IsUniformScale)
                {
                    return context.ScaleLength(polyline.Length);
                }

                return MeasureTransformedPolyline(polyline, context);
            });

        public static double? TryMeasure(Line line, HarvestContext context)
            => Try(() =>
            {
                Point3d start = context.TransformPoint(line.StartPoint);
                Point3d end = context.TransformPoint(line.EndPoint);
                return start.DistanceTo(end);
            });

        public static double? TryMeasure(Arc arc, HarvestContext context)
            => Try(() =>
            {
                if (context.Depth == 0 || context.IsUniformScale)
                {
                    return context.ScaleLength(arc.Length);
                }

                Vector3d normal = arc.Normal.IsZeroLength() ? Vector3d.ZAxis : arc.Normal.GetNormal();
                Matrix3d planeToWorld = Matrix3d.PlaneToWorld(normal);
                Vector3d u = Vector3d.XAxis.TransformBy(planeToWorld);
                Vector3d v = Vector3d.YAxis.TransformBy(planeToWorld);

                double sweep = arc.EndAngle - arc.StartAngle;
                if (sweep <= 0.0)
                {
                    sweep += 2.0 * Math.PI;
                }

                return TransformedArcLength(
                    arc.Radius, u, v, arc.StartAngle, arc.StartAngle + sweep, context);
            });

        public static double? TryMeasure(Circle circle, HarvestContext context)
            => Try(() =>
            {
                if (context.Depth == 0 || context.IsUniformScale)
                {
                    return context.ScaleLength(circle.Circumference);
                }

                Vector3d normal = circle.Normal.IsZeroLength()
                    ? Vector3d.ZAxis
                    : circle.Normal.GetNormal();
                Matrix3d planeToWorld = Matrix3d.PlaneToWorld(normal);
                Vector3d u = Vector3d.XAxis.TransformBy(planeToWorld);
                Vector3d v = Vector3d.YAxis.TransformBy(planeToWorld);

                return TransformedArcLength(
                    circle.Radius, u, v, 0.0, 2.0 * Math.PI, context);
            });

        /// <summary>
        /// The fallback curve measurement: distance from the start parameter to the end
        /// parameter. A ray or xline is unbounded, so its "length" is infinite and is
        /// reported blank rather than as a number no consumer can use. Under a non-uniform
        /// block scale, measures the transformed 3D geometry directly.
        /// </summary>
        public static double? TryMeasure(Curve curve, HarvestContext context)
            => Try(() =>
            {
                double length = curve.GetDistanceAtParameter(curve.EndParam);
                if (!double.IsFinite(length) || length <= 0.0)
                {
                    return double.NaN;
                }

                if (context.Depth == 0 || context.IsUniformScale)
                {
                    return context.ScaleLength(length);
                }

                return MeasureTransformedCurve(curve, context);
            });

        public static double? TryArea(Circle circle, HarvestContext context)
            => Try(() => PositiveOrNaN(context.ScaleArea(circle.Area, circle.Normal)));

        /// <summary>
        /// A lightweight polyline's area is only defined when it is closed; an open one is
        /// a route, not an enclosure, so its area stays blank instead of becoming 0.000.
        /// </summary>
        public static double? TryArea(Polyline polyline, HarvestContext context)
            => Try(() => polyline.Closed
                ? PositiveOrNaN(context.ScaleArea(polyline.Area, polyline.Normal))
                : double.NaN);

        /// <summary>Curve.Area throws for open curves, so a failure is a blank cell.</summary>
        public static double? TryArea(Curve curve, HarvestContext context)
            => Try(() =>
            {
                if (!curve.Closed)
                {
                    return double.NaN;
                }

                double area = curve.Area;
                if (!double.IsFinite(area) || area <= 0.0)
                {
                    return double.NaN;
                }

                return curve is Ellipse ellipse
                    ? context.ScaleArea(area, ellipse.Normal)
                    : context.ScaleArea(area);
            });

        public static double? TryArea(Hatch hatch, HarvestContext context)
            => Try(() => PositiveOrNaN(context.ScaleArea(hatch.Area, hatch.Normal)));

        private static double PositiveOrNaN(double value)
            => double.IsFinite(value) && value > 0.0 ? value : double.NaN;

        private static double MeasureTransformedPolyline(Polyline polyline, HarvestContext context)
        {
            int vertices = polyline.NumberOfVertices;
            if (vertices < 2)
            {
                return 0.0;
            }

            int segments = polyline.Closed ? vertices : vertices - 1;
            double total = 0.0;

            for (int i = 0; i < segments; i++)
            {
                SegmentType type = polyline.GetSegmentType(i);
                if (type == SegmentType.Line)
                {
                    Point3d a = context.TransformPoint(polyline.GetPoint3dAt(i));
                    Point3d b = context.TransformPoint(polyline.GetPoint3dAt((i + 1) % vertices));
                    total += a.DistanceTo(b);
                }
                else if (type == SegmentType.Arc)
                {
                    using CircularArc3d arc = polyline.GetArcSegmentAt(i);
                    Vector3d normal = arc.Normal.IsZeroLength()
                        ? Vector3d.ZAxis
                        : arc.Normal.GetNormal();
                    Vector3d u = arc.ReferenceVector.IsZeroLength()
                        ? Vector3d.XAxis
                        : arc.ReferenceVector.GetNormal();
                    Vector3d v = normal.CrossProduct(u);

                    double sweep = arc.EndAngle - arc.StartAngle;
                    if (sweep <= 0.0)
                    {
                        sweep += 2.0 * Math.PI;
                    }

                    total += TransformedArcLength(
                        arc.Radius, u, v, arc.StartAngle, arc.StartAngle + sweep, context);
                }
            }

            return total;
        }

        private static double MeasureTransformedCurve(Curve curve, HarvestContext context)
        {
            try
            {
                using Curve3d? ge = curve.GetGeCurve();
                if (ge is not null)
                {
                    ge.TransformBy(context.Transform);
                    Interval interval = ge.GetInterval();
                    if (interval.IsBounded)
                    {
                        return ge.GetLength(
                            interval.LowerBound, interval.UpperBound, Tolerance.Global.EqualPoint);
                    }
                }
            }
            catch (AcException)
            {
                // AcGe conics can throw eNonUniformScaling on TransformBy; fall through to
                // dense parameter sampling, which handles any affine map smoothly.
            }

            double startParam = curve.StartParam;
            double endParam = curve.EndParam;
            if (!double.IsFinite(startParam) || !double.IsFinite(endParam) || endParam <= startParam)
            {
                return double.NaN;
            }

            double step = (endParam - startParam) / CurveSampleSegments;
            Point3d prev = context.TransformPoint(curve.GetPointAtParameter(startParam));
            double sum = 0.0;

            for (int i = 1; i <= CurveSampleSegments; i++)
            {
                double p = i == CurveSampleSegments ? endParam : startParam + (i * step);
                Point3d curr = context.TransformPoint(curve.GetPointAtParameter(p));
                sum += prev.DistanceTo(curr);
                prev = curr;
            }

            return sum;
        }

        private static double TransformedArcLength(
            double radius,
            Vector3d u,
            Vector3d v,
            double startAngle,
            double endAngle,
            HarvestContext context)
        {
            if (radius <= 0.0 || endAngle <= startAngle)
            {
                return 0.0;
            }

            Point3d origin = context.TransformPoint(Point3d.Origin);
            Point3d alongU = context.TransformPoint(Point3d.Origin + u);
            Point3d alongV = context.TransformPoint(Point3d.Origin + v);

            var lu = new Vector3d(alongU.X - origin.X, alongU.Y - origin.Y, alongU.Z - origin.Z);
            var lv = new Vector3d(alongV.X - origin.X, alongV.Y - origin.Y, alongV.Z - origin.Z);

            double h = (endAngle - startAngle) / SimpsonIntervals;
            double sum = ArcSpeed(radius, lu, lv, startAngle) + ArcSpeed(radius, lu, lv, endAngle);

            for (int i = 1; i < SimpsonIntervals; i++)
            {
                double t = startAngle + (i * h);
                double weight = (i & 1) == 0 ? 2.0 : 4.0;
                sum += weight * ArcSpeed(radius, lu, lv, t);
            }

            return (h / 3.0) * sum;
        }

        private static double ArcSpeed(double radius, Vector3d lu, Vector3d lv, double angle)
        {
            double s = -radius * Math.Sin(angle);
            double c = radius * Math.Cos(angle);
            var tangent = new Vector3d(
                (s * lu.X) + (c * lv.X),
                (s * lu.Y) + (c * lv.Y),
                (s * lu.Z) + (c * lv.Z));
            return tangent.Length;
        }

        private static double? Try(Func<double> read)
        {
            try
            {
                double value = read();
                return double.IsFinite(value) ? value : (double?)null;
            }
            catch (System.Exception ex) when (
                ex is AcException
                || ex is InvalidOperationException
                || ex is ArgumentException
                || ex is OverflowException
                || ex is ArithmeticException)
            {
                return null;
            }
        }
    }
}
