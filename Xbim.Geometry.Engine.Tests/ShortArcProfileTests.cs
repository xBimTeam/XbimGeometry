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
    /// Elements along a curved wall of a round building have profiles with short arcs on a large radius,
    /// whose trims are only a small angle apart. The angle must not be compared with the model precision,
    /// which is a length, or the arc is taken for one with equal trims and built as a full circle.
    /// </summary>
    public class ShortArcProfileTests
    {
        private const double Depth = 1000;
        private const double Width = 400;

        private readonly ILoggerFactory _loggerFactory;
        private readonly IXbimGeometryServicesFactory _factory;

        public ShortArcProfileTests(ILoggerFactory loggerFactory, IXbimGeometryServicesFactory factory)
        {
            _loggerFactory = loggerFactory;
            _factory = factory;
        }

        [Theory]
        [InlineData(19050, 30, 217)] // 0.09°, well below 0.01 rad
        [InlineData(19050, 150, 0)] // 0.45°, from the start of the circle
        [InlineData(19050, 30, 359.99)] // across the start of the circle, where the trims differ by almost a full turn
        [InlineData(1000, 30, 217)] // 1.7°
        [InlineData(160200, 351, 0)] // 0.13°, as in the round column of issue #578
        public void Can_extrude_profile_with_short_arc_on_large_radius(double radius, double arcLength, double startAngle)
        {
            using var model = new MemoryModel(new EntityFactoryIfc4());
            model.ModelFactors.Initialise(Math.PI / 180, 0.001, 0.01); // millimetres, degrees, a precision as some exporters write
            var halfAngle = arcLength / radius / 2; // radians
            var extrusion = CreateExtrusion(model, radius, halfAngle * 180 / Math.PI, startAngle);
            var engine = _factory.CreateGeometryEngineV6(model, _loggerFactory);

            var solid = engine.SolidFactory.Build(extrusion) as IXSolid;

            solid.Should().NotBeNull();
            solid.IsValidShape().Should().BeTrue();
            // the quadrilateral between the arc's end points and the back of the profile, and the circular segment beyond its chord
            var height = 2 * radius * Math.Sin(halfAngle);
            var quadrilateral = (Width + radius * (Math.Cos(halfAngle) - 1)) * height;
            var circularSegment = radius * radius / 2 * (2 * halfAngle - Math.Sin(2 * halfAngle));
            var volume = (quadrilateral + circularSegment) * Depth;
            solid.Volume.Should().BeApproximately(volume, volume * 1e-6);
        }

        /// <summary>
        /// A trimmed curve built as a wire on its own, rather than as a segment of a composite curve, is checked for equal trims too.
        /// </summary>
        [Theory]
        [InlineData(19050, 30, 217)]
        [InlineData(160200, 351, 0)]
        public void Can_build_wire_from_short_arc_on_large_radius(double radius, double arcLength, double startAngle)
        {
            using var model = new MemoryModel(new EntityFactoryIfc4());
            model.ModelFactors.Initialise(Math.PI / 180, 0.001, 0.01); // millimetres, degrees, a precision as some exporters write
            var angle = arcLength / radius * 180 / Math.PI;
            IfcTrimmedCurve arc;
            using (var txn = model.BeginTransaction("short arc"))
            {
                arc = model.Instances.New<IfcTrimmedCurve>(c =>
                {
                    c.BasisCurve = model.Instances.New<IfcCircle>(circle =>
                    {
                        circle.Radius = radius;
                        circle.Position = model.Instances.New<IfcAxis2Placement2D>(p => p.Location = model.Instances.New<IfcCartesianPoint>(point => point.SetXY(0, 0)));
                    });
                    c.Trim1.Add(new IfcParameterValue(startAngle));
                    c.Trim2.Add(new IfcParameterValue(startAngle + angle));
                    c.SenseAgreement = true;
                    c.MasterRepresentation = IfcTrimmingPreference.PARAMETER;
                });
                txn.Commit();
            }
            var engine = _factory.CreateGeometryEngineV6(model, _loggerFactory);

            var wire = engine.WireFactory.Build(arc);

            wire.Should().NotBeNull();
            wire.Length.Should().BeApproximately(arcLength, arcLength * 1e-6);
        }

        /// <summary>
        /// A profile closed by an arc around (-radius, 0), turning through twice the half angle in degrees from below the X axis to above it,
        /// and three lines back to its start through x = -Width. The circle is rotated so that the arc starts at the given parameter.
        /// </summary>
        private static IIfcExtrudedAreaSolid CreateExtrusion(MemoryModel model, double radius, double halfAngle, double startAngle)
        {
            using var txn = model.BeginTransaction("short arc profile");

            IfcCartesianPoint Point(double x, double y) => model.Instances.New<IfcCartesianPoint>(p => p.SetXY(x, y));

            IfcCompositeCurveSegment Segment(IfcCurve curve) => model.Instances.New<IfcCompositeCurveSegment>(s =>
            {
                s.Transition = IfcTransitionCode.CONTINUOUS;
                s.SameSense = true;
                s.ParentCurve = curve;
            });

            IfcPolyline Line(IfcCartesianPoint start, IfcCartesianPoint end) => model.Instances.New<IfcPolyline>(p =>
            {
                p.Points.Add(start);
                p.Points.Add(end);
            });

            var radians = halfAngle * Math.PI / 180;
            var x = radius * (Math.Cos(radians) - 1);
            var y = radius * Math.Sin(radians);
            var refAngle = -radians - startAngle * Math.PI / 180;

            var arc = model.Instances.New<IfcTrimmedCurve>(c =>
            {
                c.BasisCurve = model.Instances.New<IfcCircle>(circle =>
                {
                    circle.Radius = radius;
                    circle.Position = model.Instances.New<IfcAxis2Placement2D>(p =>
                    {
                        p.Location = Point(-radius, 0);
                        p.RefDirection = model.Instances.New<IfcDirection>(d => d.SetXY(Math.Cos(refAngle), Math.Sin(refAngle)));
                    });
                });
                c.Trim1.Add(new IfcParameterValue(startAngle));
                c.Trim2.Add(new IfcParameterValue((startAngle + 2 * halfAngle) % 360));
                c.SenseAgreement = true;
                c.MasterRepresentation = IfcTrimmingPreference.PARAMETER;
            });

            var outerCurve = model.Instances.New<IfcCompositeCurve>(cc =>
            {
                cc.Segments.Add(Segment(arc));
                cc.Segments.Add(Segment(Line(Point(x, y), Point(-Width, y))));
                cc.Segments.Add(Segment(Line(Point(-Width, y), Point(-Width, -y))));
                cc.Segments.Add(Segment(Line(Point(-Width, -y), Point(x, -y))));
                cc.SelfIntersect = false;
            });

            var extrusion = model.Instances.New<IfcExtrudedAreaSolid>(e =>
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
            return extrusion;
        }
    }
}
