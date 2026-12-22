using FluentAssertions;
using Microsoft.Extensions.Logging;
using System;
using System.IO;
using System.Linq;
using Xbim.Common.Geometry;
using Xbim.Common.XbimExtensions;
using Xbim.Geometry.Abstractions;
using Xbim.Geometry.Engine.Interop;
using Xbim.Geometry.Exceptions;
using Xbim.Ifc4;
using Xbim.Ifc4.GeometricConstraintResource;
using Xbim.Ifc4.GeometricModelResource;
using Xbim.Ifc4.GeometryResource;
using Xbim.Ifc4.Interfaces;
using Xbim.Ifc4.Kernel;
using Xbim.Ifc4.ProductExtension;
using Xbim.Ifc4.RepresentationResource;
using Xbim.Ifc4.SharedBldgElements;
using Xbim.IO.Memory;
using Xbim.ModelGeometry.Scene;
using Xunit;

namespace Xbim.Geometry.Engine.Tests
{
    /// <summary>
    /// The time out of the model context is static, so these tests must not run in parallel with others.
    /// </summary>
    [CollectionDefinition(nameof(BooleanTimeoutTests), DisableParallelization = true)]
    public class BooleanTimeoutCollection
    {
    }

    /// <summary>
    /// Cutting one mesh from another that nearly coincides with it can take hours, so a boolean must stop when its time is up.
    /// A time out much shorter than any boolean takes is used here, so that the tests are quick and do not depend on the machine.
    /// </summary>
    [Collection(nameof(BooleanTimeoutTests))]
    public class BooleanTimeoutTests
    {
        private const int OpeningCount = 40;

        private readonly ILoggerFactory _loggerFactory;
        private readonly IXbimGeometryServicesFactory _factory;

        public BooleanTimeoutTests(ILoggerFactory loggerFactory, IXbimGeometryServicesFactory factory)
        {
            _loggerFactory = loggerFactory;
            _factory = factory;
        }

        [Fact]
        public void Boolean_stops_when_its_time_is_up()
        {
            using var model = CreateModel();
            IfcBooleanResult difference;
            using (var txn = model.BeginTransaction("difference"))
            {
                difference = model.Instances.New<IfcBooleanResult>(b =>
                {
                    b.Operator = IfcBooleanOperator.DIFFERENCE;
                    b.FirstOperand = CreateBlock(model, 0, 0, 0, 100, 100, 100);
                    b.SecondOperand = CreateBlock(model, 25, 25, -10, 50, 50, 120);
                });
                txn.Commit();
            }
            var engine = _factory.CreateGeometryEngineV6(model, _loggerFactory);
            var service = engine.ModelGeometryService;
            Func<IXShape> build = () => engine.BooleanFactory.Build(difference);

            service.Timeout.Should().Be(60);
            build.Should().NotThrow();

            // also takes effect once the boolean factory is in use
            service.Timeout = 1e-9;
            build.Should().Throw<XbimGeometryFactoryException>();

            // no limit
            service.Timeout = 0;
            ((IXSolid)build()).Volume.Should().BeApproximately(100 * 100 * 100 - 50 * 50 * 100, 1e-3);
        }

        [Theory]
        [InlineData(60000, true)]
        [InlineData(0, true)] // no limit
        [InlineData(1, false)]
        public void Element_is_written_without_its_openings_when_cutting_them_times_out(int timeoutMilliseconds, bool isCut)
        {
            using var model = CreateModel();
            var wall = CreateWallWithOpenings(model);
            var defaultTimeout = Xbim3DModelContext.BooleanTimeOutMilliSeconds;
            try
            {
                Xbim3DModelContext.BooleanTimeOutMilliSeconds = timeoutMilliseconds;
                var context = new Xbim3DModelContext(model, _loggerFactory, XGeometryEngineVersion.V6);
                context.CreateContext(null, false).Should().BeTrue();
            }
            finally
            {
                Xbim3DModelContext.BooleanTimeOutMilliSeconds = defaultTimeout;
            }

            using var reader = model.GeometryStore.BeginRead();
            var instance = reader.ShapeInstancesOfEntity(wall)
                .Should().ContainSingle(i => i.RepresentationType == XbimGeometryRepresentationType.OpeningsAndAdditionsIncluded).Subject;
            IXbimShapeGeometryData geometry = reader.ShapeGeometry(instance.ShapeGeometryLabel);
            using var data = new BinaryReader(new MemoryStream(geometry.ShapeData));
            var triangles = data.ReadShapeTriangulation().Faces.Sum(f => f.TriangleCount);

            if (isCut)
                triangles.Should().BeGreaterThan(OpeningCount * 8); // each opening has four sides of two triangles
            else
                triangles.Should().Be(12); // a box
        }

        private static MemoryModel CreateModel()
        {
            var model = new MemoryModel(new EntityFactoryIfc4());
            model.ModelFactors.Initialise(1, 0.001, 1e-5); // millimetres, radians
            return model;
        }

        private static IfcWall CreateWallWithOpenings(MemoryModel model)
        {
            using var txn = model.BeginTransaction("wall");
            var context = model.Instances.New<IfcGeometricRepresentationContext>(c =>
            {
                c.ContextType = "Model";
                c.ContextIdentifier = "Body";
                c.CoordinateSpaceDimension = 3;
                c.Precision = 1e-5;
                c.WorldCoordinateSystem = CreatePlacement(model, 0, 0, 0);
            });
            var wall = model.Instances.New<IfcWall>(w =>
            {
                w.GlobalId = Guid.NewGuid();
                w.ObjectPlacement = model.Instances.New<IfcLocalPlacement>(p => p.RelativePlacement = CreatePlacement(model, 0, 0, 0));
                w.Representation = CreateShape(model, context, CreateBlock(model, 0, 0, 0, OpeningCount * 200, 200, 1000));
            });
            for (var i = 0; i < OpeningCount; i++)
            {
                var opening = model.Instances.New<IfcOpeningElement>(o =>
                {
                    o.GlobalId = Guid.NewGuid();
                    o.ObjectPlacement = model.Instances.New<IfcLocalPlacement>(p =>
                    {
                        p.PlacementRelTo = wall.ObjectPlacement;
                        p.RelativePlacement = CreatePlacement(model, 0, 0, 0);
                    });
                    o.Representation = CreateShape(model, context, CreateBlock(model, i * 200 + 50, -50, 300, 100, 300, 400));
                });
                model.Instances.New<IfcRelVoidsElement>(r =>
                {
                    r.GlobalId = Guid.NewGuid();
                    r.RelatingBuildingElement = wall;
                    r.RelatedOpeningElement = opening;
                });
            }
            txn.Commit();
            return wall;
        }

        private static IfcProductDefinitionShape CreateShape(MemoryModel model, IfcGeometricRepresentationContext context, IfcBlock block) =>
            model.Instances.New<IfcProductDefinitionShape>(s => s.Representations.Add(model.Instances.New<IfcShapeRepresentation>(r =>
            {
                r.ContextOfItems = context;
                r.RepresentationIdentifier = "Body";
                r.RepresentationType = "CSG";
                r.Items.Add(block);
            })));

        private static IfcBlock CreateBlock(MemoryModel model, double x, double y, double z, double xLength, double yLength, double zLength) =>
            model.Instances.New<IfcBlock>(b =>
            {
                b.Position = CreatePlacement(model, x, y, z);
                b.XLength = xLength;
                b.YLength = yLength;
                b.ZLength = zLength;
            });

        private static IfcAxis2Placement3D CreatePlacement(MemoryModel model, double x, double y, double z) =>
            model.Instances.New<IfcAxis2Placement3D>(p => p.Location = model.Instances.New<IfcCartesianPoint>(c => c.SetXYZ(x, y, z)));
    }
}
