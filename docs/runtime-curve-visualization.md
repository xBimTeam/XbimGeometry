# Runtime Curve & 2D Entity Visualization (Alignments, Annotations, Grids)

This document describes the runtime curve discretization and extraction APIs in `XbimGeometry` for visualizing 1D/2D IFC entities (such as IFC 4.3 alignments, annotations, grids, footprints, and axes) in desktop or server-backed viewers **without modifying `IModel.GeometryStore`**.

---

## 1. Overview & Architecture

`Xbim3DModelContext` only populates `IModel.GeometryStore` with 3D triangulated meshes (`PolyhedronBinary`) for solid/surface body representations. Alignments (`IfcAlignment`, `IfcGradientCurve`, `IfcSegmentedReferenceCurve`), `IfcAnnotation`, `IfcGrid` axes, and `Axis` / `FootPrint` / `Plan` representations are intentionally excluded from the 3D mesh cache.

Instead of changing the `IGeometryStore` schema, platforms that have the native V6 geometry engine (`Xbim.Geometry.Engine`) can extract and discretize 1D/2D curves **at runtime**:

- **Zero cache/schema changes:** Works immediately on existing `.xbim` files without re-running `CreateContext()`.
- **Adaptive native discretization:** Analytical curves (circles, ellipses, spirals/clothoids, B-splines, composite curves, gradient curves, segmented reference curves) are discretized in a single native C++ call via OCCT's `GCPnts_TangentialDeflection`.
- **Pure-C# fast path:** Simple `IIfcPolyline` and linear `IIfcIndexedPolyCurve` entities are read directly in C# without invoking OCCT, keeping dense 2D CAD annotations fast.
- **Interactive queries:** Extracted curves optionally retain their live `IXCurve` handle so viewers can perform exact stationing/chainage, tangent, and curvature queries on hover or selection.

---

## 2. Packages, Namespaces & Public API

### A. `Xbim.Geometry.Abstractions` (`namespace Xbim.Geometry.Abstractions`)

- **`XCurveSample`** (`readonly struct`)
  - `IXPoint Point { get; }` — sampled point in local curve coordinates (`Z = 0` for 2D curves).
  - `double Parameter { get; }` — curve parameter at `Point`. For arc-length parameterized curves (alignments, `IfcGradientCurve`, `IfcSegmentedReferenceCurve`, `IfcCompositeCurve` of `IfcCurveSegment`, and polylines), `Parameter` is distance along the curve in model length units.
- **`IXCurve`** (implemented natively by `XCurve` for 3D and `XCurve2d` for 2D)
  - `IXPoint[] Discretize(double linearDeflection, double angularDeflection = 0.1, int minPoints = 2)`
  - `XCurveSample[] DiscretizeWithParameters(double linearDeflection, double angularDeflection = 0.1, int minPoints = 2)`
  - Existing interactive methods: `Length`, `FirstParameter`, `LastParameter`, `GetPoint(double uParam)`, `GetFirstDerivative(double uParam, out IXDirection direction)`, `GetSecondDerivative(double uParam, out IXDirection direction, out IXDirection normal)`.

### B. `Xbim.ModelGeometry.Scene` (`namespace Xbim.ModelGeometry.Scene.Curves`)

- **`XbimRuntimeCurveExtractor`**
  - Constructor: `XbimRuntimeCurveExtractor(IModel model, IXModelGeometryService geometryService = null, ILoggerFactory loggerFactory = null)`
    - If `geometryService` is omitted, resolves `IXbimGeometryServicesFactory` from `XbimServices.Current.ServiceProvider`.
  - `IReadOnlyList<RuntimeProductCurves> Extract(RuntimeCurveExtractionOptions options = null)`
    - Extracts curves for all matching products. **Defaults:** alignments (`IfcAlignment`, `IfcAlignmentHorizontal/Vertical/Cant`, `IfcLinearPositioningElement`, `IfcReferent`), `IIfcAnnotation`, and `IIfcGrid`.
  - `IReadOnlyList<RuntimeProductCurves> ExtractProduct(IIfcProduct product, RuntimeCurveExtractionOptions options = null)`
    - Extracts all matching curve representations for any specific `IIfcProduct` on demand (e.g., a wall's `Axis` or a space's `FootPrint`).
  - `RuntimeCurvePolyline ExtractCurve(IIfcCurve curve, XbimMatrix3D? transform = null, RuntimeCurveExtractionOptions options = null, string tag = null)`
    - Discretizes a single `IIfcCurve` directly (useful for standalone `IfcGradientCurve` or `IfcCompositeCurve` entities).

- **`RuntimeCurveExtractionOptions`**
  - `IncludeAlignments` (default `true`)
  - `IncludeAnnotations` (default `true`)
  - `IncludeGrids` (default `true`)
  - `IncludeOtherProducts` (default `false`) — set `true` to extract curve representations from *all* `IIfcProduct` instances.
  - `ProductFilter` (`Func<IIfcProduct, bool>`) — optional predicate to include arbitrary additional products.
  - `RepresentationIdentifiers` — case-insensitive set defaulting to `{ "Axis", "FootPrint", "Annotation", "Plan", "Reference", "SurveyPoints" }`.
  - `LinearDeflection` / `AngularDeflection` — default to `model.ModelFactors.DeflectionTolerance` / `DeflectionAngle`.
  - `MinPointsPerCurve` (default `2`).
  - `ModelTranslation` (`XbimVector3D?`) — **important for geo-referenced models**: double-precision shift applied before returning `Points` and `BoundingBox`.
  - `RetainLiveCurves` (default `true`) — retains `IXCurve` on each `RuntimeCurvePolyline` for interactive queries.

- **`RuntimeProductCurves`**
  - `IfcProductLabel` (`int`), `IfcTypeId` (`short`), `ProductName` (`string`), `RepresentationIdentifier` (`string`, e.g., `"Axis"`, `"FootPrint"`, `"Annotation"`, `"Grid"`), `RepresentationContextLabel` (`int`), `StyleLabel` (`int`, `IIfcStyledItem` label or `0`), `BoundingBox` (`XbimRect3D`), `Curves` (`IReadOnlyList<RuntimeCurvePolyline>`).

- **`RuntimeCurvePolyline`**
  - `IfcCurveLabel` (`int`), `Tag` (`string`, e.g., `IIfcGridAxis.AxisTag`), `Is3d` (`bool`), `Length` (`double`), `Points` (`XbimPoint3D[]`), `Parameters` (`double[]`, parallel to `Points`), `BoundingBox` (`XbimRect3D`), `Transform` (`XbimMatrix3D`), `LiveCurve` (`IXCurve`).
  - `bool TryEvaluateAtParameter(double parameter, out XbimPoint3D worldPoint, out XbimVector3D worldTangent)` — evaluates exact point & unit tangent in scene coordinates using `LiveCurve` when present, or interpolates along `Points`/`Parameters` for pure-C# polylines.

---

## 3. Downstream Viewer Integration Checklist

When implementing alignment & 2D visualization in a viewer (e.g., `FastViewer`):

### Step 1: Ensure Geometry Services Are Registered
```csharp
XbimServices.Current.ConfigureServices(opt =>
    opt.AddXbimToolkit(conf => conf.AddGeometryServices()));
```

### Step 2: Match the 3D Scene Coordinate Frame (`ModelTranslation`)
Geo-referenced infrastructure models often have large coordinates (e.g., UTM coordinates `> 10^5 m`). Pass the **same double-precision translation** used by the 3D scene (`-modelTranslation` from `ContextRegions`) into `RuntimeCurveExtractionOptions.ModelTranslation` **before** converting `XbimPoint3D` vertices to `float` GPU buffers:

```csharp
XbimVector3D? sceneShift = null;
if (!model.GeometryStore.IsEmpty)
{
    using var reader = model.GeometryStore.BeginRead();
    var largestRegion = reader.ContextRegions
        .Select(r => r.MostPopulated())
        .Where(r => r != null)
        .OrderByDescending(r => r.Population)
        .FirstOrDefault();

    if (largestRegion != null)
    {
        var c = largestRegion.Centre;
        sceneShift = new XbimVector3D(-c.X, -c.Y, -c.Z);
    }
}
```
*(Match whatever exact WCS/region offset your viewer applies to `XbimShapeInstance.Transformation` so lines align with 3D meshes with zero float jitter.)*

### Step 3: Extract Curves (Ideally on a Background Task)
```csharp
using Xbim.ModelGeometry.Scene.Curves;

var extractor = new XbimRuntimeCurveExtractor(model, geomService, loggerFactory);

// Default layer: alignments + annotations + grids
var productCurves = extractor.Extract(new RuntimeCurveExtractionOptions
{
    ModelTranslation = sceneShift,
    RetainLiveCurves = true
});
```

To extract curves from other products (e.g. wall `Axis` or space `FootPrint`), either call `extractor.ExtractProduct(product, options)` on demand or pass `IncludeOtherProducts = true` / a custom `ProductFilter`.

### Step 4: Upload to Line Renderer
- Each `RuntimeCurvePolyline.Points` is an ordered polyline (`P[0] -> P[1] -> ... -> P[n-1]`).
  - For a **line-list** GPU buffer, emit pairs `(Points[i], Points[i + 1])` for `i = 0 .. Points.Length - 2`.
  - For a **line-strip** GPU buffer, upload `Points` directly with primitive restart or separate draw calls.
- Group or layer curves in the UI by `RuntimeProductCurves.RepresentationIdentifier` (`"Axis"`, `"FootPrint"`, `"Annotation"`, `"Grid"`) or `IfcTypeId`.
- If `RuntimeCurvePolyline.Tag` is non-empty (e.g., `IfcGridAxis.AxisTag` = `"A"`, `"1"`), render an optional billboard/text label at the endpoints (`Points[0]` / `Points[^1]`).
- If `StyleLabel != 0`, resolve `(IIfcStyledItem)model.Instances[StyleLabel]` to read `IIfcCurveStyle` colour/width if desired.

### Step 5: Interactive Hover / Stationing Queries
- Keep a reference to the `RuntimeCurvePolyline` for selected/hovered alignments.
- When picking a polyline segment `(i, i + 1)` at fractional position `t ∈ [0, 1]`:
  ```csharp
  double station = curve.Parameters[i] + t * (curve.Parameters[i + 1] - curve.Parameters[i]);
  if (curve.TryEvaluateAtParameter(station, out var exactPoint, out var unitTangent))
  {
      // Display station/chainage readout, marker at exactPoint, tangent arrow along unitTangent
  }
  ```
- For curvature/normal queries, use `curve.LiveCurve?.GetSecondDerivative(station, out var dir, out var normal)` and transform by `curve.Transform`.

### Step 6: Memory & Performance Tips
- For models with tens of thousands of 2D CAD annotations, consider running two passes or setting `RetainLiveCurves = false` for non-alignment annotations (`IIfcPolyline` already uses the pure-C# fast path with `LiveCurve == null`).
- You can re-discretize an individual `LiveCurve` with a tighter `linearDeflection` when the user zooms in closely on an alignment.

---

## 4. Source & Test References

- Interface & sample struct:
  - `Xbim.Geometry.Abstractions/Primitives/Curves/IXCurve.cs`
  - `Xbim.Geometry.Abstractions/Primitives/Curves/XCurveSample.cs`
- Native OCCT discretization:
  - `Xbim.Geometry.Engine/BRep/XCurve.cpp` (`XCurve::Discretize`, `XCurve::DiscretizeWithParameters`)
  - `Xbim.Geometry.Engine/BRep/XCurve2d.cpp` (`XCurve2d::Discretize`, `XCurve2d::DiscretizeWithParameters`)
- Runtime extractor & DTOs:
  - `Xbim.ModelGeometry.Scene/Curves/RuntimeCurveModels.cs`
  - `Xbim.ModelGeometry.Scene/Curves/XbimRuntimeCurveExtractor.cs`
- Unit tests (usage examples):
  - `Xbim.Geometry.Engine.Tests/IFC4x3Tests/RuntimeCurveExtractorTests.cs`
