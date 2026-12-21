using FluentAssertions;
using Microsoft.Extensions.Logging;
using System;
using Xbim.Common.Step21;
using Xbim.Geometry.Abstractions;
using Xbim.Geometry.Engine.Interop;
using Xbim.Ifc4;
using Xbim.Ifc4.GeometricModelResource;
using Xbim.Ifc4.GeometryResource;
using Xbim.Ifc4.Interfaces;
using Xbim.Ifc4.MeasureResource;
using Xbim.IO.Memory;
using Xunit;

namespace Xbim.Geometry.Engine.Tests
{
    /// <summary>
    /// Some exporters leave near-zero segments in composite curves, for example between the bends of bent reinforcing bars.
    /// A segment only a few times longer than the model precision is too short to sweep, but it must not stop the rest of the curve
    /// and the solid swept along it from being built.
    /// </summary>
    public class NearZeroSegmentTests
    {
        private const double Radius = 5;
        private const double BendRadius = 25;
        private const double Leg = 100;

        private readonly ILoggerFactory _loggerFactory;
        private readonly IXbimGeometryServicesFactory _factory;

        public NearZeroSegmentTests(ILoggerFactory loggerFactory, IXbimGeometryServicesFactory factory)
        {
            _loggerFactory = loggerFactory;
            _factory = factory;
        }

        [Theory]
        [InlineData(0)]
        [InlineData(2.12e-5)]
        [InlineData(1e-9)]
        [InlineData(1e-4)]
        [InlineData(1e-3)]
        [InlineData(1e-2)]
        [InlineData(0.1)]
        [InlineData(1)]
        public void Can_sweep_disk_along_composite_curve_with_near_zero_segment(double shortSegment)
        {
            using var model = new MemoryModel(new EntityFactoryIfc4());
            model.ModelFactors.Initialise(1, 0.001, 1e-5); // millimetres, radians
            var sweptDisk = CreateBentBar(model, shortSegment);
            var engine = _factory.CreateGeometryEngineV6(model, _loggerFactory);

            var solid = engine.SolidFactory.Build(sweptDisk) as IXSolid;

            solid.Should().NotBeNull();
            solid.IsValidShape().Should().BeTrue();
            var length = 2 * Leg + Math.PI * BendRadius + shortSegment;
            solid.Volume.Should().BeApproximately(Math.PI * Radius * Radius * length, 1);
        }

        /// <summary>
        /// A trimmed circle with equal trims is built as a full circle, but a near-zero arc in a composite curve is not meant as one.
        /// </summary>
        [Theory]
        [InlineData(3.3e-8)] // trims equal within the confusion tolerance of 1e-7
        [InlineData(1e-6)]
        public void Can_sweep_disk_along_composite_curve_with_near_zero_arc(double shortArcAngle)
        {
            using var model = new MemoryModel(new EntityFactoryIfc4());
            model.ModelFactors.Initialise(1, 0.001, 1e-5); // millimetres, radians
            var sweptDisk = CreateBentBar(model, 0, shortArcAngle);
            var engine = _factory.CreateGeometryEngineV6(model, _loggerFactory);

            var solid = engine.SolidFactory.Build(sweptDisk) as IXSolid;

            solid.Should().NotBeNull();
            solid.IsValidShape().Should().BeTrue();
            var length = 2 * Leg + Math.PI * BendRadius;
            solid.Volume.Should().BeApproximately(Math.PI * Radius * Radius * length, 1);
        }

        /// <summary>
        /// A bar in the XZ plane: a leg along X, a 90° bend up to Z, an optional short line along Z,
        /// an optional short arc, a second 90° bend back along -X, and a leg along -X.
        /// </summary>
        private static IIfcSweptDiskSolid CreateBentBar(MemoryModel model, double shortSegment, double shortArcAngle = 0)
        {
            using var txn = model.BeginTransaction("bent bar");

            IfcCartesianPoint Point(double x, double y, double z) => model.Instances.New<IfcCartesianPoint>(p => p.SetXYZ(x, y, z));
            IfcDirection Direction(double x, double y, double z) => model.Instances.New<IfcDirection>(d => d.SetXYZ(x, y, z));

            IfcCompositeCurveSegment Segment(IfcCurve curve) => model.Instances.New<IfcCompositeCurveSegment>(s =>
            {
                s.Transition = IfcTransitionCode.CONTINUOUS;
                s.SameSense = true;
                s.ParentCurve = curve;
            });

            IfcTrimmedCurve Line(IfcCartesianPoint start, IfcDirection direction, double length) => model.Instances.New<IfcTrimmedCurve>(c =>
            {
                c.BasisCurve = model.Instances.New<IfcLine>(l =>
                {
                    l.Pnt = start;
                    l.Dir = model.Instances.New<IfcVector>(v =>
                    {
                        v.Orientation = direction;
                        v.Magnitude = 1;
                    });
                });
                c.Trim1.Add(new IfcParameterValue(0));
                c.Trim2.Add(new IfcParameterValue(length));
                c.SenseAgreement = true;
                c.MasterRepresentation = IfcTrimmingPreference.PARAMETER;
            });

            // An arc around the centre, from the point in refDirection, turning towards axis × refDirection.
            IfcTrimmedCurve Bend(IfcCartesianPoint centre, IfcDirection refDirection, IfcDirection axis, double angle = Math.PI / 2) => model.Instances.New<IfcTrimmedCurve>(c =>
            {
                c.BasisCurve = model.Instances.New<IfcCircle>(circle =>
                {
                    circle.Radius = BendRadius;
                    circle.Position = model.Instances.New<IfcAxis2Placement3D>(p =>
                    {
                        p.Location = centre;
                        p.Axis = axis;
                        p.RefDirection = refDirection;
                    });
                });
                c.Trim1.Add(new IfcParameterValue(0));
                c.Trim2.Add(new IfcParameterValue(angle));
                c.SenseAgreement = true;
                c.MasterRepresentation = IfcTrimmingPreference.PARAMETER;
            });

            var directrix = model.Instances.New<IfcCompositeCurve>(cc =>
            {
                cc.Segments.Add(Segment(Line(Point(0, 0, 0), Direction(1, 0, 0), Leg)));
                // from (Leg, 0, 0) around (Leg, 0, BendRadius) to (Leg + BendRadius, 0, BendRadius)
                cc.Segments.Add(Segment(Bend(Point(Leg, 0, BendRadius), Direction(0, 0, -1), Direction(0, -1, 0))));
                if (shortSegment > 0)
                    cc.Segments.Add(Segment(Line(Point(Leg + BendRadius, 0, BendRadius), Direction(0, 0, 1), shortSegment)));
                if (shortArcAngle > 0)
                    cc.Segments.Add(Segment(Bend(Point(Leg, 0, BendRadius), Direction(1, 0, 0), Direction(0, -1, 0), shortArcAngle)));
                // from (Leg + BendRadius, 0, BendRadius + s) around (Leg, 0, BendRadius + s) to (Leg, 0, 2 BendRadius + s)
                cc.Segments.Add(Segment(Bend(Point(Leg, 0, BendRadius + shortSegment), Direction(1, 0, 0), Direction(0, -1, 0))));
                cc.Segments.Add(Segment(Line(Point(Leg, 0, 2 * BendRadius + shortSegment), Direction(-1, 0, 0), Leg)));
                cc.SelfIntersect = false;
            });

            var sweptDisk = model.Instances.New<IfcSweptDiskSolid>(s =>
            {
                s.Directrix = directrix;
                s.Radius = Radius;
            });
            txn.Commit();
            return sweptDisk;
        }
    }
}
