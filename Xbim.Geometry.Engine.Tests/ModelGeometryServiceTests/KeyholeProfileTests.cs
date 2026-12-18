using FluentAssertions;
using Microsoft.Extensions.Logging;
using System.Linq;
using Xbim.Geometry.Abstractions;
using Xbim.Geometry.Engine.Interop;
using Xbim.Ifc4;
using Xbim.Ifc4.GeometricModelResource;
using Xbim.Ifc4.GeometryResource;
using Xbim.Ifc4.Interfaces;
using Xbim.Ifc4.ProfileResource;
using Xbim.IO.Memory;
using Xunit;

namespace Xbim.Geometry.Engine.Tests
{
    /// <summary>
    /// Some exporters write a hollow profile as one "keyhole" polyline: the inner loop, a bridge to the outer loop,
    /// the outer loop, and the same bridge back. The polyline revisits points, which must map to the same vertices,
    /// and the profile must keep its hole.
    /// </summary>
    public class KeyholeProfileTests
    {
        private const double OuterSize = 100;
        private const double InnerSize = 60;
        private const double Depth = 1500;

        private readonly ILoggerFactory _loggerFactory;
        private readonly IXbimGeometryServicesFactory _factory;

        public KeyholeProfileTests(ILoggerFactory loggerFactory, IXbimGeometryServicesFactory factory)
        {
            _loggerFactory = loggerFactory;
            _factory = factory;
        }

        [Fact]
        public void Can_build_arbitrary_closed_profile_from_keyhole_polyline()
        {
            using var model = new MemoryModel(new EntityFactoryIfc4());
            var extrusion = CreateKeyholeExtrusion(model);
            var engine = _factory.CreateGeometryEngineV6(model, _loggerFactory);

            var face = engine.ProfileFactory.BuildFace(extrusion.SweptArea);

            face.Should().NotBeNull();
            face.Area.Should().BeApproximately(OuterSize * OuterSize - InnerSize * InnerSize, 1e-6);
        }

        [Fact]
        public void Can_extrude_arbitrary_closed_profile_from_keyhole_polyline()
        {
            using var model = new MemoryModel(new EntityFactoryIfc4());
            var extrusion = CreateKeyholeExtrusion(model);
            var engine = _factory.CreateGeometryEngineV6(model, _loggerFactory);

            var solid = engine.SolidFactory.Build(extrusion) as IXSolid;

            solid.Should().NotBeNull();
            solid.IsValidShape().Should().BeTrue();
            solid.Volume.Should().BeApproximately((OuterSize * OuterSize - InnerSize * InnerSize) * Depth, 1e-3);
        }

        private static IIfcExtrudedAreaSolid CreateKeyholeExtrusion(MemoryModel model)
        {
            using var txn = model.BeginTransaction("keyhole");
            const double o = OuterSize / 2;
            const double i = InnerSize / 2;

            // A square with a square hole, written as one keyhole polyline, as some exporters do.
            double[][] coordinates =
            {
                new[] { 0, -i }, new[] { -i, -i }, new[] { -i, i }, new[] { i, i }, new[] { i, -i }, new[] { 0, -i }, // inner loop, clockwise
                new[] { 0, -o }, // bridge
                new[] { o, -o }, new[] { o, o }, new[] { -o, o }, new[] { -o, -o }, new[] { 0, -o }, // outer loop, counterclockwise
                new[] { 0, -i }, // bridge back to the start
            };
            var polyline = model.Instances.New<IfcPolyline>(p =>
                p.Points.AddRange(coordinates.Select(c => model.Instances.New<IfcCartesianPoint>(cp => cp.SetXY(c[0], c[1])))));
            var profile = model.Instances.New<IfcArbitraryClosedProfileDef>(p =>
            {
                p.ProfileType = IfcProfileTypeEnum.AREA;
                p.OuterCurve = polyline;
            });
            var extrusion = model.Instances.New<IfcExtrudedAreaSolid>(e =>
            {
                e.SweptArea = profile;
                e.ExtrudedDirection = model.Instances.New<IfcDirection>(d => d.SetXYZ(0, 0, 1));
                e.Depth = Depth;
            });
            txn.Commit();
            return extrusion;
        }
    }
}
