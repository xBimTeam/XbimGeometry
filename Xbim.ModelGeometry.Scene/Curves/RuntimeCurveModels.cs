using System;
using System.Collections.Generic;
using Xbim.Common.Geometry;
using Xbim.Geometry.Abstractions;
using Xbim.Ifc4.Interfaces;

namespace Xbim.ModelGeometry.Scene.Curves
{
    /// <summary>
    /// Configuration for runtime extraction and discretization of alignments, annotations,
    /// grids, and other 1D/2D curve representations without modifying <c>IModel.GeometryStore</c>.
    /// </summary>
    public class RuntimeCurveExtractionOptions
    {
        /// <summary>
        /// Include IFC 4.3 alignment and linear positioning entities
        /// (e.g. IfcAlignment, IfcAlignmentHorizontal/Vertical/Cant, IfcLinearPositioningElement, IfcReferent).
        /// Default: true.
        /// </summary>
        public bool IncludeAlignments { get; set; } = true;

        /// <summary>
        /// Include <see cref="IIfcAnnotation"/> entities. Default: true.
        /// </summary>
        public bool IncludeAnnotations { get; set; } = true;

        /// <summary>
        /// Include <see cref="IIfcGrid"/> axes (U, V, W). Default: true.
        /// </summary>
        public bool IncludeGrids { get; set; } = true;

        /// <summary>
        /// When true, extracts matching curve representations from all <see cref="IIfcProduct"/> instances
        /// (for example wall Axis or space FootPrint representations). Default: false.
        /// </summary>
        public bool IncludeOtherProducts { get; set; } = false;

        /// <summary>
        /// Optional predicate to select additional (or custom) products beyond the default flags.
        /// When provided, any product matching this predicate is also extracted.
        /// </summary>
        public Func<IIfcProduct, bool> ProductFilter { get; set; }

        /// <summary>
        /// Case-insensitive set of IFC RepresentationIdentifiers to extract curves from.
        /// </summary>
        public HashSet<string> RepresentationIdentifiers { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Axis",
            "FootPrint",
            "Annotation",
            "Plan",
            "Reference",
            "SurveyPoints"
        };

        /// <summary>
        /// Linear deflection tolerance in model length units for curve discretization.
        /// When null, defaults to <c>model.ModelFactors.DeflectionTolerance</c>.
        /// </summary>
        public double? LinearDeflection { get; set; }

        /// <summary>
        /// Angular deflection tolerance in radians for curve discretization.
        /// When null, defaults to <c>model.ModelFactors.DeflectionAngle</c>.
        /// </summary>
        public double? AngularDeflection { get; set; }

        /// <summary>
        /// Minimum number of sample points per curve. Default: 2.
        /// </summary>
        public int MinPointsPerCurve { get; set; } = 2;

        /// <summary>
        /// Optional double-precision translation (e.g. negative ModelTranslation / WCS offset from ContextRegions)
        /// applied to discretized points so they align with 3D scene meshes without float precision loss.
        /// </summary>
        public XbimVector3D? ModelTranslation { get; set; }

        /// <summary>
        /// Retain the native <see cref="IXCurve"/> handle on each extracted polyline for interactive
        /// runtime queries (e.g. exact stationing, tangent/normal evaluation on hover). Default: true.
        /// </summary>
        public bool RetainLiveCurves { get; set; } = true;
    }

    /// <summary>
    /// A single discretized curve/polyline ready for rendering, with parallel parameter values
    /// and an optional live <see cref="IXCurve"/> handle for exact interactive queries.
    /// </summary>
    public class RuntimeCurvePolyline
    {
        public int IfcCurveLabel { get; set; }
        public string Tag { get; set; }
        public bool Is3d { get; set; }
        public double Length { get; set; }
        public XbimPoint3D[] Points { get; set; } = Array.Empty<XbimPoint3D>();
        public double[] Parameters { get; set; } = Array.Empty<double>();
        public XbimRect3D BoundingBox { get; set; } = XbimRect3D.Empty;
        public XbimMatrix3D Transform { get; set; } = XbimMatrix3D.Identity;
        public IXCurve LiveCurve { get; set; }

        /// <summary>
        /// Evaluates a world/scene point and unit tangent at the specified curve parameter
        /// (for alignments/gradient curves and polylines, parameter corresponds to distance along the curve).
        /// Uses <see cref="LiveCurve"/> when available, otherwise linearly interpolates along <see cref="Points"/>.
        /// </summary>
        public bool TryEvaluateAtParameter(double parameter, out XbimPoint3D worldPoint, out XbimVector3D worldTangent)
        {
            if (LiveCurve != null)
            {
                var u = Math.Max(LiveCurve.FirstParameter, Math.Min(LiveCurve.LastParameter, parameter));
                var localPt = LiveCurve.GetFirstDerivative(u, out var localDir);
                var pt3 = new XbimPoint3D(localPt.X, localPt.Y, LiveCurve.Is3d ? localPt.Z : 0.0);
                worldPoint = Transform.Transform(pt3);

                var tan3 = new XbimVector3D(localDir.X, localDir.Y, LiveCurve.Is3d ? localDir.Z : 0.0);
                var origin = Transform.Transform(new XbimPoint3D(0, 0, 0));
                var tip = Transform.Transform(new XbimPoint3D(tan3.X, tan3.Y, tan3.Z));
                worldTangent = (tip - origin).Normalized();
                return true;
            }

            if (Points == null || Points.Length < 2 || Parameters == null || Parameters.Length != Points.Length)
            {
                worldPoint = default(XbimPoint3D);
                worldTangent = default(XbimVector3D);
                return false;
            }

            if (parameter <= Parameters[0])
            {
                worldPoint = Points[0];
                worldTangent = (Points[1] - Points[0]).Normalized();
                return true;
            }

            var lastIdx = Points.Length - 1;
            if (parameter >= Parameters[lastIdx])
            {
                worldPoint = Points[lastIdx];
                worldTangent = (Points[lastIdx] - Points[lastIdx - 1]).Normalized();
                return true;
            }

            int idx = Array.BinarySearch(Parameters, parameter);
            if (idx >= 0)
            {
                worldPoint = Points[idx];
                var nextIdx = idx < lastIdx ? idx + 1 : idx;
                var prevIdx = idx < lastIdx ? idx : idx - 1;
                worldTangent = (Points[nextIdx] - Points[prevIdx]).Normalized();
                return true;
            }

            int upper = ~idx;
            int lower = upper - 1;
            double span = Parameters[upper] - Parameters[lower];
            double t = span > 0 ? (parameter - Parameters[lower]) / span : 0.0;
            var seg = Points[upper] - Points[lower];
            worldPoint = Points[lower] + (seg * t);
            worldTangent = seg.Normalized();
            return true;
        }
    }

    /// <summary>
    /// Extracted runtime curve data grouped by IFC product and representation.
    /// </summary>
    public class RuntimeProductCurves
    {
        public int IfcProductLabel { get; set; }
        public short IfcTypeId { get; set; }
        public string ProductName { get; set; }
        public string RepresentationIdentifier { get; set; }
        public int RepresentationContextLabel { get; set; }
        public int StyleLabel { get; set; }
        public XbimRect3D BoundingBox { get; set; } = XbimRect3D.Empty;
        public IReadOnlyList<RuntimeCurvePolyline> Curves { get; set; } = Array.Empty<RuntimeCurvePolyline>();
    }
}
