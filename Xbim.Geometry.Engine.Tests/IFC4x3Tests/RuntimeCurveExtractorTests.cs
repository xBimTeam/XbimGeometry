using FluentAssertions;
using Microsoft.Extensions.Logging;
using System;
using System.Linq;
using Xbim.Common.Geometry;
using Xbim.Geometry.Abstractions;
using Xbim.Geometry.Engine.Interop;
using Xbim.Ifc4x3.GeometricConstraintResource;
using Xbim.Ifc4x3.GeometricModelResource;
using Xbim.Ifc4x3.GeometryResource;
using Xbim.Ifc4x3.MeasureResource;
using Xbim.Ifc4x3.ProductExtension;
using Xbim.Ifc4x3.RepresentationResource;
using Xbim.Ifc4x3.SharedBldgElements;
using Xbim.IO.Memory;
using Xbim.ModelGeometry.Scene.Curves;
using Xunit;
using ILoggerFactory = Microsoft.Extensions.Logging.ILoggerFactory;

namespace Xbim.Geometry.Engine.Tests.IFC4x3Tests
{
    public class RuntimeCurveExtractorTests
    {
        private readonly IXbimGeometryServicesFactory _factory;
        private readonly ILoggerFactory _loggerFactory;

        public RuntimeCurveExtractorTests(IXbimGeometryServicesFactory factory, ILoggerFactory loggerFactory)
        {
            _factory = factory;
            _loggerFactory = loggerFactory;
        }

        [Fact]
        public void ExtractsAlignments_FromIfc4x3Model()
        {
            var ifcFile = @"TestFiles\IFC4x3\PlacmentOfSignal.ifc";
            using var model = MemoryModel.OpenRead(ifcFile);
            var geomService = _factory.CreateModelGeometryService(model, _loggerFactory);
            var extractor = new XbimRuntimeCurveExtractor(model, geomService, _loggerFactory);

            var extracted = extractor.Extract();

            extracted.Should().NotBeEmpty("PlacmentOfSignal.ifc contains an IfcAlignment (#2278)");
            var alignment = extracted.FirstOrDefault(p => p.IfcProductLabel == 2278);
            alignment.Should().NotBeNull();
            alignment!.Curves.Should().NotBeEmpty();

            var mainCurve = alignment.Curves.First();
            mainCurve.Points.Length.Should().BeGreaterThan(20);
            mainCurve.Parameters.Length.Should().Be(mainCurve.Points.Length);
            mainCurve.LiveCurve.Should().NotBeNull();
            mainCurve.TryEvaluateAtParameter(mainCurve.Length * 0.5, out var midPt, out var midTan).Should().BeTrue();
            midTan.Length.Should().BeApproximately(1.0, 1e-4);
            alignment.BoundingBox.IsEmpty.Should().BeFalse();
        }

        [Fact]
        public void ExtractCurve_SupportsInteractiveStationQueries_OnIssue554Roundabout()
        {
            var ifcFile = @"TestFiles\Github\Github_issue_554_inconsistentLengthTreatment.ifc";
            using var model = MemoryModel.OpenRead(ifcFile);
            var geomService = _factory.CreateModelGeometryService(model, _loggerFactory);
            var extractor = new XbimRuntimeCurveExtractor(model, geomService, _loggerFactory);

            // Roundabout gradient curve (#132, radius 23.4m, circumference ~147.03m)
            var gradientCurve = model.Instances[132] as IfcGradientCurve;
            gradientCurve.Should().NotBeNull();

            var roundabout = extractor.ExtractCurve(gradientCurve!);

            roundabout.Should().NotBeNull();
            roundabout!.Points.Length.Should().BeGreaterThan(20);
            roundabout.Parameters.Length.Should().Be(roundabout.Points.Length);
            roundabout.LiveCurve.Should().NotBeNull();
            roundabout.Length.Should().BeApproximately(2 * Math.PI * 23.4, 0.5);

            // Interactive stationing query at 0.0m and 0.2m along the roundabout
            roundabout.TryEvaluateAtParameter(0.0, out var p0, out var t0).Should().BeTrue();
            roundabout.TryEvaluateAtParameter(0.2, out var p02, out var t02).Should().BeTrue();
            t0.Length.Should().BeApproximately(1.0, 1e-4);
            t02.Length.Should().BeApproximately(1.0, 1e-4);
            (p02 - p0).Length.Should().BeApproximately(0.2, 0.01);
        }

        [Fact]
        public void ExtractsAnnotationsGridsAndOptInOtherProducts_WithModelTranslation()
        {
            using var model = new MemoryModel(new Xbim.Ifc4x3.EntityFactoryIfc4x3Add2());
            using (var txn = model.BeginTransaction("Create test 2D entities"))
            {
                var ctx = model.Instances.New<IfcGeometricRepresentationContext>(c =>
                {
                    c.ContextType = "Plan";
                    c.CoordinateSpaceDimension = 3;
                    c.Precision = 1e-5;
                });

                // 1. IfcAnnotation with a 2D polyline (pure-C# fast path)
                var p1 = model.Instances.New<IfcCartesianPoint>(p => p.SetXY(0, 0));
                var p2 = model.Instances.New<IfcCartesianPoint>(p => p.SetXY(10, 0));
                var p3 = model.Instances.New<IfcCartesianPoint>(p => p.SetXY(10, 5));
                var poly = model.Instances.New<IfcPolyline>(pl =>
                {
                    pl.Points.Add(p1);
                    pl.Points.Add(p2);
                    pl.Points.Add(p3);
                });
                var curveSet = model.Instances.New<IfcGeometricCurveSet>(s => s.Elements.Add(poly));
                var annRep = model.Instances.New<IfcShapeRepresentation>(r =>
                {
                    r.ContextOfItems = ctx;
                    r.RepresentationIdentifier = "Annotation";
                    r.RepresentationType = "GeometricCurveSet";
                    r.Items.Add(curveSet);
                });
                model.Instances.New<IfcAnnotation>(a =>
                {
                    a.Name = "TestAnnotation";
                    a.Representation = model.Instances.New<IfcProductDefinitionShape>(s => s.Representations.Add(annRep));
                });

                // 2. IfcGrid with U-axis
                var g1 = model.Instances.New<IfcCartesianPoint>(p => p.SetXY(0, 0));
                var g2 = model.Instances.New<IfcCartesianPoint>(p => p.SetXY(0, 20));
                var gridLine = model.Instances.New<IfcPolyline>(pl =>
                {
                    pl.Points.Add(g1);
                    pl.Points.Add(g2);
                });
                var uAxis = model.Instances.New<IfcGridAxis>(ax =>
                {
                    ax.AxisTag = "A";
                    ax.AxisCurve = gridLine;
                    ax.SameSense = true;
                });
                model.Instances.New<IfcGrid>(g =>
                {
                    g.Name = "TestGrid";
                    g.UAxes.Add(uAxis);
                });

                // 3. IfcWall with an Axis representation (excluded by default, opt-in via IncludeOtherProducts or ExtractProduct)
                var w1 = model.Instances.New<IfcCartesianPoint>(p => p.SetXY(1, 2));
                var w2 = model.Instances.New<IfcCartesianPoint>(p => p.SetXY(6, 2));
                var wallAxis = model.Instances.New<IfcPolyline>(pl =>
                {
                    pl.Points.Add(w1);
                    pl.Points.Add(w2);
                });
                var wallRep = model.Instances.New<IfcShapeRepresentation>(r =>
                {
                    r.ContextOfItems = ctx;
                    r.RepresentationIdentifier = "Axis";
                    r.RepresentationType = "Curve2D";
                    r.Items.Add(wallAxis);
                });
                model.Instances.New<IfcWall>(w =>
                {
                    w.Name = "TestWall";
                    w.Representation = model.Instances.New<IfcProductDefinitionShape>(s => s.Representations.Add(wallRep));
                });

                txn.Commit();
            }

            var geomService = _factory.CreateModelGeometryService(model, _loggerFactory);
            var extractor = new XbimRuntimeCurveExtractor(model, geomService, _loggerFactory);

            // Default extraction: Annotation + Grid only (Wall excluded)
            var defaultResults = extractor.Extract();
            defaultResults.Select(r => r.ProductName).Should().Contain("TestAnnotation");
            defaultResults.Select(r => r.ProductName).Should().Contain("TestGrid");
            defaultResults.Select(r => r.ProductName).Should().NotContain("TestWall");

            var gridCurve = defaultResults.Single(r => r.ProductName == "TestGrid").Curves.Single();
            gridCurve.Tag.Should().Be("A");
            gridCurve.Length.Should().BeApproximately(20.0, 1e-6);

            var annCurve = defaultResults.Single(r => r.ProductName == "TestAnnotation").Curves.Single();
            annCurve.Length.Should().BeApproximately(15.0, 1e-6);
            annCurve.TryEvaluateAtParameter(12.5, out var midPt, out var midTan).Should().BeTrue();
            midPt.X.Should().BeApproximately(10.0, 1e-6);
            midPt.Y.Should().BeApproximately(2.5, 1e-6);
            midTan.Y.Should().BeApproximately(1.0, 1e-6);

            // Opt-in extraction for other products + WCS ModelTranslation
            var shift = new XbimVector3D(-100, -200, 0);
            var allResults = extractor.Extract(new RuntimeCurveExtractionOptions
            {
                IncludeOtherProducts = true,
                ModelTranslation = shift
            });
            var wallCurves = allResults.Single(r => r.ProductName == "TestWall");
            wallCurves.RepresentationIdentifier.Should().Be("Axis");
            wallCurves.Curves.Single().Points[0].X.Should().BeApproximately(-99.0, 1e-6);
            wallCurves.Curves.Single().Points[0].Y.Should().BeApproximately(-198.0, 1e-6);
        }
    }
}
