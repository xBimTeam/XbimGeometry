# Xbim.ModelGeometry.Scene


XbimGeometry is part of the [Xbim Toolkit](https://github.com/xBimTeam). 

This package provides a simple means of constructing an fully coordinated 3D scene from an Ifc Model
using the xbim Geometry Engine.

## Runtime Curve & 2D Visualization

Use `Xbim.ModelGeometry.Scene.Curves.XbimRuntimeCurveExtractor` to extract and discretize IFC 4.3 alignments, `IfcAnnotation`, `IfcGrid`, and opt-in `Axis`/`FootPrint`/`Plan` curve representations at runtime without modifying `IModel.GeometryStore`:

- `Extract(RuntimeCurveExtractionOptions)` — defaults to alignments, annotations, and grids; supports `IncludeOtherProducts`, `ProductFilter`, `RepresentationIdentifiers`, `ModelTranslation` (double-precision WCS shift), and `RetainLiveCurves`.
- `ExtractProduct(IIfcProduct, ...)` / `ExtractCurve(IIfcCurve, ...)` — on-demand extraction for any product or curve.
- `RuntimeCurvePolyline.TryEvaluateAtParameter(param, out worldPoint, out worldTangent)` — interactive stationing/hover queries backed by live `IXCurve` handles (or polyline interpolation).

See `docs/runtime-curve-visualization.md` in the `XbimGeometry` repository for the complete viewer integration guide.

