using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging;
using Xbim.Common;
using Xbim.Common.Configuration;
using Xbim.Common.Geometry;
using Xbim.Geometry.Abstractions;
using Xbim.Geometry.Engine.Interop;
using Xbim.Ifc4.Interfaces;
using Xbim.Ifc4x3.GeometryResource;
using Xbim.Ifc4x3.ProductExtension;
using Xbim.ModelGeometry.Scene.Extensions;

namespace Xbim.ModelGeometry.Scene.Curves
{
    /// <summary>
    /// Extracts and discretizes IFC alignments, annotations, grids, and other 1D/2D curve
    /// representations at runtime using the V6 geometry engine (with a pure-C# fast path for
    /// simple polylines), without modifying <c>IModel.GeometryStore</c>.
    /// </summary>
    public class XbimRuntimeCurveExtractor
    {
        private readonly IModel _model;
        private readonly IXModelGeometryService _geometryService;
        private readonly ILogger _logger;

        public XbimRuntimeCurveExtractor(IModel model, IXModelGeometryService geometryService = null, ILoggerFactory loggerFactory = null)
        {
            _model = model ?? throw new ArgumentNullException(nameof(model));
            var lf = loggerFactory ?? XbimServices.Current.GetLoggerFactory();
            _logger = lf?.CreateLogger<XbimRuntimeCurveExtractor>();

            if (geometryService != null)
            {
                _geometryService = geometryService;
            }
            else
            {
                var factory = XbimServices.Current.ServiceProvider?.GetService(typeof(IXbimGeometryServicesFactory)) as IXbimGeometryServicesFactory;
                if (factory != null)
                {
                    _geometryService = factory.CreateModelGeometryService(model, lf);
                }
            }
        }

        /// <summary>
        /// Extracts curves for all products matching <paramref name="options"/>.
        /// By default, extracts alignments, annotations, and grids.
        /// </summary>
        public IReadOnlyList<RuntimeProductCurves> Extract(RuntimeCurveExtractionOptions options = null)
        {
            var opts = options ?? new RuntimeCurveExtractionOptions();
            var results = new List<RuntimeProductCurves>();
            var visitedProducts = new HashSet<int>();

            foreach (var product in _model.Instances.OfType<IIfcProduct>())
            {
                if (!ShouldExtractProduct(product, opts))
                    continue;

                if (!visitedProducts.Add(product.EntityLabel))
                    continue;

                var extracted = ExtractProduct(product, opts);
                if (extracted.Count > 0)
                    results.AddRange(extracted);
            }

            return results;
        }

        /// <summary>
        /// Extracts all matching 1D/2D curve representations for a single <paramref name="product"/>.
        /// Works for any <see cref="IIfcProduct"/> regardless of default type filters.
        /// </summary>
        public IReadOnlyList<RuntimeProductCurves> ExtractProduct(IIfcProduct product, RuntimeCurveExtractionOptions options = null)
        {
            if (product == null)
                throw new ArgumentNullException(nameof(product));

            var opts = options ?? new RuntimeCurveExtractionOptions();
            var results = new List<RuntimeProductCurves>();

            var productTransform = ResolveProductTransform(product, opts.ModelTranslation);

            // Handle IIfcGrid axes directly (U, V, W axes are not always duplicated as standard shape representations)
            if (product is IIfcGrid grid)
            {
                var gridGroup = ExtractGridAxes(grid, productTransform, opts);
                if (gridGroup != null)
                    results.Add(gridGroup);
            }

            if (product.Representation?.Representations == null)
                return results;

            foreach (var rep in product.Representation.Representations)
            {
                if (!IsCurveCandidateRepresentation(rep, opts))
                    continue;

                var curves = new List<RuntimeCurvePolyline>();
                int styleLabel = 0;

                foreach (var item in rep.Items)
                {
                    if (styleLabel == 0)
                        styleLabel = GetStyleLabel(item);

                    ExtractRepresentationItem(item, productTransform, opts, curves);
                }

                if (curves.Count == 0)
                    continue;

                var bbox = XbimRect3D.Empty;
                foreach (var c in curves)
                {
                    if (!c.BoundingBox.IsEmpty)
                        bbox.Union(c.BoundingBox);
                }

                results.Add(new RuntimeProductCurves
                {
                    IfcProductLabel = product.EntityLabel,
                    IfcTypeId = _model.Metadata.ExpressTypeId(product),
                    ProductName = product.Name,
                    RepresentationIdentifier = rep.RepresentationIdentifier.HasValue ? rep.RepresentationIdentifier.Value.ToString() : string.Empty,
                    RepresentationContextLabel = rep.ContextOfItems?.EntityLabel ?? 0,
                    StyleLabel = styleLabel,
                    BoundingBox = bbox,
                    Curves = curves
                });
            }

            return results;
        }

        /// <summary>
        /// Discretizes a single <see cref="IIfcCurve"/> into a <see cref="RuntimeCurvePolyline"/>.
        /// </summary>
        public RuntimeCurvePolyline ExtractCurve(IIfcCurve curve, XbimMatrix3D? transform = null, RuntimeCurveExtractionOptions options = null, string tag = null)
        {
            if (curve == null)
                throw new ArgumentNullException(nameof(curve));

            var opts = options ?? new RuntimeCurveExtractionOptions();
            var xform = transform ?? BuildTranslationMatrix(opts.ModelTranslation);

            // Pure-C# fast path for simple linear polylines
            if (TryExtractSimplePolyline(curve, xform, tag, out var fastResult))
                return fastResult;

            if (_geometryService == null)
            {
                _logger?.LogWarning("Cannot discretize analytical curve #{EntityLabel} ({CurveType}) because no IXModelGeometryService is available.",
                    curve.EntityLabel, curve.GetType().Name);
                return null;
            }

            try
            {
                var xCurve = _geometryService.CurveFactory.Build(curve);
                if (xCurve == null)
                    return null;

                double linearDeflection = opts.LinearDeflection ?? _model.ModelFactors.DeflectionTolerance;
                double angularDeflection = opts.AngularDeflection ?? _model.ModelFactors.DeflectionAngle;
                int minPoints = Math.Max(2, opts.MinPointsPerCurve);

                var samples = xCurve.DiscretizeWithParameters(linearDeflection, angularDeflection, minPoints);
                if (samples == null || samples.Length < 2)
                    return null;

                var points = new XbimPoint3D[samples.Length];
                var parameters = new double[samples.Length];
                var bbox = XbimRect3D.Empty;

                for (int i = 0; i < samples.Length; i++)
                {
                    var sp = samples[i].Point;
                    var p = xform.Transform(new XbimPoint3D(sp.X, sp.Y, xCurve.Is3d ? sp.Z : 0.0));
                    points[i] = p;
                    parameters[i] = samples[i].Parameter;
                    bbox.Union(p);
                }

                return new RuntimeCurvePolyline
                {
                    IfcCurveLabel = curve.EntityLabel,
                    Tag = tag,
                    Is3d = xCurve.Is3d,
                    Length = xCurve.Length,
                    Points = points,
                    Parameters = parameters,
                    BoundingBox = bbox,
                    Transform = xform,
                    LiveCurve = opts.RetainLiveCurves ? xCurve : null
                };
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Failed to build/discretize curve #{EntityLabel} ({CurveType}).",
                    curve.EntityLabel, curve.GetType().Name);
                return null;
            }
        }

        private static bool ShouldExtractProduct(IIfcProduct product, RuntimeCurveExtractionOptions opts)
        {
            if (opts.ProductFilter != null && opts.ProductFilter(product))
                return true;

            if (opts.IncludeOtherProducts)
                return true;

            if (opts.IncludeAnnotations && product is IIfcAnnotation)
                return true;

            if (opts.IncludeGrids && product is IIfcGrid)
                return true;

            if (opts.IncludeAlignments && IsAlignmentProduct(product))
                return true;

            return false;
        }

        private static bool IsAlignmentProduct(IIfcProduct product)
        {
            if (product is IfcLinearPositioningElement || product is IfcReferent)
                return true;

            // Covers IfcAlignment, IfcAlignmentHorizontal, IfcAlignmentVertical, IfcAlignmentCant, etc.
            var typeName = product.GetType().Name;
            return typeName.IndexOf("Alignment", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsCurveCandidateRepresentation(IIfcRepresentation rep, RuntimeCurveExtractionOptions opts)
        {
            if (rep == null || rep.Items == null || rep.Items.Count == 0)
                return false;

            if (rep.RepresentationIdentifier.HasValue &&
                opts.RepresentationIdentifiers.Contains(rep.RepresentationIdentifier.Value.ToString()))
            {
                return true;
            }

            if (rep.RepresentationType.HasValue)
            {
                var repType = rep.RepresentationType.Value.ToString();
                if (repType.Equals("Curve2D", StringComparison.OrdinalIgnoreCase) ||
                    repType.Equals("Curve3D", StringComparison.OrdinalIgnoreCase) ||
                    repType.Equals("GeometricCurveSet", StringComparison.OrdinalIgnoreCase) ||
                    repType.Equals("GeometricSet", StringComparison.OrdinalIgnoreCase) ||
                    repType.Equals("Annotation2D", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private RuntimeProductCurves ExtractGridAxes(IIfcGrid grid, XbimMatrix3D transform, RuntimeCurveExtractionOptions opts)
        {
            var curves = new List<RuntimeCurvePolyline>();
            AppendGridAxes(grid.UAxes, transform, opts, curves);
            AppendGridAxes(grid.VAxes, transform, opts, curves);
            AppendGridAxes(grid.WAxes, transform, opts, curves);

            if (curves.Count == 0)
                return null;

            var bbox = XbimRect3D.Empty;
            foreach (var c in curves)
            {
                if (!c.BoundingBox.IsEmpty)
                    bbox.Union(c.BoundingBox);
            }

            return new RuntimeProductCurves
            {
                IfcProductLabel = grid.EntityLabel,
                IfcTypeId = _model.Metadata.ExpressTypeId(grid),
                ProductName = grid.Name,
                RepresentationIdentifier = "Grid",
                RepresentationContextLabel = grid.Representation?.Representations?.FirstOrDefault()?.ContextOfItems?.EntityLabel ?? 0,
                StyleLabel = 0,
                BoundingBox = bbox,
                Curves = curves
            };
        }

        private void AppendGridAxes(IEnumerable<IIfcGridAxis> axes, XbimMatrix3D transform, RuntimeCurveExtractionOptions opts, List<RuntimeCurvePolyline> curves)
        {
            if (axes == null)
                return;

            foreach (var axis in axes)
            {
                if (axis?.AxisCurve == null)
                    continue;

                var tag = axis.AxisTag.HasValue ? axis.AxisTag.Value.ToString() : null;
                var poly = ExtractCurve(axis.AxisCurve, transform, opts, tag);
                if (poly != null)
                    curves.Add(poly);
            }
        }

        private void ExtractRepresentationItem(IIfcRepresentationItem item, XbimMatrix3D transform, RuntimeCurveExtractionOptions opts, List<RuntimeCurvePolyline> curves)
        {
            if (item == null)
                return;

            if (item is IIfcCurve curve)
            {
                var poly = ExtractCurve(curve, transform, opts);
                if (poly != null)
                    curves.Add(poly);
                return;
            }

            if (item is IIfcGeometricSet geomSet)
            {
                foreach (var elem in geomSet.Elements)
                {
                    if (elem is IIfcCurve setCurve)
                    {
                        var poly = ExtractCurve(setCurve, transform, opts);
                        if (poly != null)
                            curves.Add(poly);
                    }
                }
                return;
            }

            if (item is IIfcMappedItem mappedItem && mappedItem.MappingSource?.MappedRepresentation?.Items != null)
            {
                var mapTransform = XbimMatrix3D.Identity;
                if (mappedItem.MappingSource.MappingOrigin != null)
                    mapTransform = mappedItem.MappingSource.MappingOrigin.ToMatrix3D();
                if (mappedItem.MappingTarget != null)
                    mapTransform = mapTransform * mappedItem.MappingTarget.ToMatrix3D();

                var combined = mapTransform * transform;
                foreach (var mappedSubItem in mappedItem.MappingSource.MappedRepresentation.Items)
                {
                    ExtractRepresentationItem(mappedSubItem, combined, opts, curves);
                }
            }
        }

        private static bool TryExtractSimplePolyline(IIfcCurve curve, XbimMatrix3D transform, string tag, out RuntimeCurvePolyline result)
        {
            result = null;

            if (curve is IIfcPolyline polyline)
            {
                if (polyline.Points == null || polyline.Points.Count < 2)
                    return false;

                var is3d = (int)polyline.Dim == 3;
                var rawPoints = new XbimPoint3D[polyline.Points.Count];
                for (int i = 0; i < polyline.Points.Count; i++)
                {
                    var p = polyline.Points[i];
                    rawPoints[i] = new XbimPoint3D(p.X, p.Y, is3d ? p.Z : 0.0);
                }

                result = BuildPolylineFromPoints(curve.EntityLabel, tag, is3d, rawPoints, transform);
                return true;
            }

            if (curve is IIfcIndexedPolyCurve indexedPolyCurve)
            {
                // Only use pure-C# fast path when there are no arc segments (works across IFC4 and IFC4x3)
                if (indexedPolyCurve.Segments != null &&
                    indexedPolyCurve.Segments.Any(s => s != null && s.GetType().Name.IndexOf("ArcIndex", StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    return false;
                }

                var pointList = ExtractIndexedPoints(indexedPolyCurve.Points, out bool is3d);
                if (pointList == null || pointList.Length < 2)
                    return false;

                XbimPoint3D[] orderedPoints;
                if (indexedPolyCurve.Segments == null || indexedPolyCurve.Segments.Count == 0)
                {
                    orderedPoints = pointList;
                }
                else
                {
                    var list = new List<XbimPoint3D>();
                    foreach (var seg in indexedPolyCurve.Segments)
                    {
                        if (seg?.Value is System.Collections.IEnumerable indices)
                        {
                            foreach (var idx in indices)
                            {
                                int zeroBased = Convert.ToInt32(idx) - 1;
                                if (zeroBased >= 0 && zeroBased < pointList.Length)
                                {
                                    var pt = pointList[zeroBased];
                                    if (list.Count == 0 || (list[list.Count - 1] - pt).Length > 1e-9)
                                        list.Add(pt);
                                }
                            }
                        }
                    }

                    if (list.Count < 2)
                        return false;

                    orderedPoints = list.ToArray();
                }

                result = BuildPolylineFromPoints(curve.EntityLabel, tag, is3d, orderedPoints, transform);
                return true;
            }

            return false;
        }

        private static XbimPoint3D[] ExtractIndexedPoints(IIfcCartesianPointList pointList, out bool is3d)
        {
            is3d = false;
            if (pointList is IIfcCartesianPointList3D list3d)
            {
                is3d = true;
                var pts = new XbimPoint3D[list3d.CoordList.Count];
                int i = 0;
                foreach (var coord in list3d.CoordList)
                {
                    pts[i++] = new XbimPoint3D(coord[0], coord[1], coord[2]);
                }
                return pts;
            }

            if (pointList is IIfcCartesianPointList2D list2d)
            {
                is3d = false;
                var pts = new XbimPoint3D[list2d.CoordList.Count];
                int i = 0;
                foreach (var coord in list2d.CoordList)
                {
                    pts[i++] = new XbimPoint3D(coord[0], coord[1], 0.0);
                }
                return pts;
            }

            return null;
        }

        private static RuntimeCurvePolyline BuildPolylineFromPoints(int curveLabel, string tag, bool is3d, XbimPoint3D[] localPoints, XbimMatrix3D transform)
        {
            var worldPoints = new XbimPoint3D[localPoints.Length];
            var parameters = new double[localPoints.Length];
            var bbox = XbimRect3D.Empty;
            double accumLength = 0.0;

            for (int i = 0; i < localPoints.Length; i++)
            {
                if (i > 0)
                    accumLength += (localPoints[i] - localPoints[i - 1]).Length;

                var wp = transform.Transform(localPoints[i]);
                worldPoints[i] = wp;
                parameters[i] = accumLength;
                bbox.Union(wp);
            }

            return new RuntimeCurvePolyline
            {
                IfcCurveLabel = curveLabel,
                Tag = tag,
                Is3d = is3d,
                Length = accumLength,
                Points = worldPoints,
                Parameters = parameters,
                BoundingBox = bbox,
                Transform = transform,
                LiveCurve = null
            };
        }

        private XbimMatrix3D ResolveProductTransform(IIfcProduct product, XbimVector3D? modelTranslation)
        {
            var localTransform = XbimMatrix3D.Identity;

            if (product.ObjectPlacement != null)
            {
                if (_geometryService != null)
                {
                    try
                    {
                        var location = _geometryService.ModelPlacementBuilder.BuildLocation(product.ObjectPlacement, false);
                        if (location != null)
                        {
                            localTransform = new XbimMatrix3D(
                                location.M11, location.M12, location.M13, 0,
                                location.M21, location.M22, location.M23, 0,
                                location.M31, location.M32, location.M33, 0,
                                location.OffsetX, location.OffsetY, location.OffsetZ, location.M44);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogWarning(ex, "Failed to resolve placement via ModelPlacementBuilder for product #{EntityLabel}; falling back to local placement chain.",
                            product.EntityLabel);
                        localTransform = ResolveLocalPlacementFallback(product.ObjectPlacement);
                    }
                }
                else
                {
                    localTransform = ResolveLocalPlacementFallback(product.ObjectPlacement);
                }
            }

            if (modelTranslation.HasValue)
            {
                localTransform = localTransform * BuildTranslationMatrix(modelTranslation);
            }

            return localTransform;
        }

        private static XbimMatrix3D ResolveLocalPlacementFallback(IIfcObjectPlacement placement)
        {
            var transform = XbimMatrix3D.Identity;
            var current = placement as IIfcLocalPlacement;
            int guard = 0;
            while (current != null && guard++ < 64)
            {
                if (current.RelativePlacement != null)
                    transform = transform * current.RelativePlacement.ToMatrix3D();
                current = current.PlacementRelTo as IIfcLocalPlacement;
            }
            return transform;
        }

        private static XbimMatrix3D BuildTranslationMatrix(XbimVector3D? translation)
        {
            if (!translation.HasValue)
                return XbimMatrix3D.Identity;

            var m = XbimMatrix3D.Identity;
            m.OffsetX = translation.Value.X;
            m.OffsetY = translation.Value.Y;
            m.OffsetZ = translation.Value.Z;
            return m;
        }

        private static int GetStyleLabel(IIfcRepresentationItem item)
        {
            var styled = item?.StyledByItem?.FirstOrDefault();
            return styled?.EntityLabel ?? 0;
        }
    }
}
