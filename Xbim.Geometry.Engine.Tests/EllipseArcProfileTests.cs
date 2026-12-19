using FluentAssertions;
using Microsoft.Extensions.Logging;
using System;
using Xbim.Geometry.Abstractions;
using Xbim.Geometry.Engine.Interop;
using Xbim.Ifc4;
using Xbim.Ifc4.GeometricModelResource;
using Xbim.Ifc4.GeometryResource;
using Xbim.Ifc4.Interfaces;
using Xbim.Ifc4.MeasureResource;
using Xbim.Ifc4.ProfileResource;
using Xbim.IO.Memory;
using Xunit;

namespace Xbim.Geometry.Engine.Tests
{
    /// <summary>
    /// Composite curves with arcs on ellipses that are almost circles, with the second semi axis slightly longer than the first.
    /// An arc after the first segment is joined to the wire by projecting its end vertices onto it, which can miss an end point
    /// when the ellipse is not centred on the origin, so the arc must then be joined with the parameters of its own trims.
    /// </summary>
    public class EllipseArcProfileTests
    {
        private const double Depth = 1;
        private const double InnerSemiAxis = 0.4;
        private const double OuterSemiAxis = 4;
        private const double AxisRatio = 1.00085; // the second semi axis is this much longer than the first
        private const double StartAngle = 270; // degrees
        private const double MiddleAngle = 350;
        private const double EndAngle = 80;

        private readonly ILoggerFactory _loggerFactory;
        private readonly IXbimGeometryServicesFactory _factory;

        public EllipseArcProfileTests(ILoggerFactory loggerFactory, IXbimGeometryServicesFactory factory)
        {
            _loggerFactory = loggerFactory;
            _factory = factory;
        }

        [Theory]
        [InlineData(0, 0, 0)]
        [InlineData(0, 0, 90)]
        [InlineData(-9, 0.3, 90)]
        [InlineData(-16, 1.5, 33)]
        public void Can_extrude_profile_with_arcs_on_almost_circular_ellipses(double x, double y, double rotation)
        {
            using var model = new MemoryModel(new EntityFactoryIfc4());
            model.ModelFactors.Initialise(Math.PI / 180, 1, 1e-5); // metres, degrees
            IfcExtrudedAreaSolid extrusion;
            using (var txn = model.BeginTransaction("ellipse arc profile"))
            {
                var outerCurve = CreateRingSector(model, x, y, rotation);
                extrusion = model.Instances.New<IfcExtrudedAreaSolid>(e =>
                {
                    e.SweptArea = model.Instances.New<IfcArbitraryClosedProfileDef>(p =>
                    {
                        p.ProfileType = IfcProfileTypeEnum.AREA;
                        p.OuterCurve = outerCurve;
                    });
                    e.Position = model.Instances.New<IfcAxis2Placement3D>(p => p.Location = model.Instances.New<IfcCartesianPoint>(c => c.SetXYZ(0, 0, 0)));
                    e.ExtrudedDirection = model.Instances.New<IfcDirection>(d => d.SetXYZ(0, 0, 1));
                    e.Depth = Depth;
                });
                txn.Commit();
            }
            var engine = _factory.CreateGeometryEngineV6(model, _loggerFactory);

            var solid = engine.SolidFactory.Build(extrusion) as IXSolid;

            solid.Should().NotBeNull();
            solid.IsValidShape().Should().BeTrue();
            // the area an ellipse sweeps between two parameters is half the product of its semi axes times their difference
            var sweep = (EndAngle + 360 - StartAngle) * Math.PI / 180;
            var area = (OuterSemiAxis * OuterSemiAxis - InnerSemiAxis * InnerSemiAxis) * AxisRatio * sweep / 2;
            solid.Volume.Should().BeApproximately(area * Depth, area * Depth * 1e-6);
        }

        /// <summary>
        /// A ring sector between two ellipses centred on (x, y), whose first axes point in the direction of the rotation in degrees:
        /// a line out from the inner ellipse at the start angle, an arc on the outer ellipse to the middle angle and another one across
        /// its zero parameter to the end angle, a line back to the inner ellipse, and an arc on the inner ellipse, trimmed from the start
        /// angle to the end angle, that runs backwards to close the curve.
        /// </summary>
        private static IfcCompositeCurve CreateRingSector(MemoryModel model, double x, double y, double rotation)
        {
            var radians = rotation * Math.PI / 180;
            var cos = Math.Cos(radians);
            var sin = Math.Sin(radians);

            IfcCartesianPoint Location(double px, double py) => model.Instances.New<IfcCartesianPoint>(p => p.SetXY(px, py));

            IfcCartesianPoint Point(double semiAxis, double angle)
            {
                var t = angle * Math.PI / 180;
                var u = semiAxis * Math.Cos(t);
                var v = semiAxis * AxisRatio * Math.Sin(t);
                return Location(x + u * cos - v * sin, y + u * sin + v * cos);
            }

            IfcAxis2Placement2D Position() => model.Instances.New<IfcAxis2Placement2D>(p =>
            {
                p.Location = Location(x, y);
                p.RefDirection = model.Instances.New<IfcDirection>(d => d.SetXY(cos, sin));
            });

            IfcCompositeCurveSegment Segment(IfcCurve curve, bool sameSense = true) => model.Instances.New<IfcCompositeCurveSegment>(s =>
            {
                s.Transition = IfcTransitionCode.CONTINUOUS;
                s.SameSense = sameSense;
                s.ParentCurve = curve;
            });

            IfcPolyline Line(IfcCartesianPoint start, IfcCartesianPoint end) => model.Instances.New<IfcPolyline>(p =>
            {
                p.Points.Add(start);
                p.Points.Add(end);
            });

            IfcTrimmedCurve Arc(double semiAxis, double trim1, double trim2) => model.Instances.New<IfcTrimmedCurve>(c =>
            {
                c.BasisCurve = model.Instances.New<IfcEllipse>(e =>
                {
                    e.SemiAxis1 = semiAxis;
                    e.SemiAxis2 = semiAxis * AxisRatio;
                    e.Position = Position();
                });
                c.Trim1.Add(new IfcParameterValue(trim1));
                c.Trim2.Add(new IfcParameterValue(trim2));
                c.SenseAgreement = true;
                c.MasterRepresentation = IfcTrimmingPreference.PARAMETER;
            });

            return model.Instances.New<IfcCompositeCurve>(cc =>
            {
                cc.Segments.Add(Segment(Line(Point(InnerSemiAxis, StartAngle), Point(OuterSemiAxis, StartAngle))));
                cc.Segments.Add(Segment(Arc(OuterSemiAxis, StartAngle, MiddleAngle)));
                cc.Segments.Add(Segment(Arc(OuterSemiAxis, MiddleAngle, EndAngle)));
                cc.Segments.Add(Segment(Line(Point(OuterSemiAxis, EndAngle), Point(InnerSemiAxis, EndAngle))));
                cc.Segments.Add(Segment(Arc(InnerSemiAxis, StartAngle, EndAngle), false));
                cc.SelfIntersect = false;
            });
        }
    }
}
