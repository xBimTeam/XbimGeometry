using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Xbim.Common.Geometry;
using Xbim.Common.XbimExtensions;
using Xbim.Ifc;
using Xbim.Ifc4.Interfaces;
using Xbim.Tessellator;
using Xunit;

namespace Xbim.Geometry.Engine.Tests
{
    public class TessellatorTests
    {
        [Fact]
        public void Test_Large_Coordinates_Reduction()
        {
            XbimGeometryType tp = Xbim.Common.Geometry.XbimGeometryType.PolyhedronBinary;
            using (var model = IfcStore.Open("TestFiles\\LargeTriangulatedCoordinates.ifc"))
            {
                var xbimTessellator = new XbimTessellator(model, tp);
                var representation = model.Instances.FirstOrDefault<IIfcFacetedBrep>();
                var shape = xbimTessellator.Mesh(representation);

                // geometry should have a local displacement
                Assert.True(shape.LocalShapeDisplacement.HasValue);

                // it should be more than 6 200 000
                var distance = shape.LocalShapeDisplacement.Value.Length;
                Assert.True(distance > 6200000);

                var ms = new MemoryStream(((IXbimShapeGeometryData)shape).ShapeData);
                var br = new BinaryReader(ms);
                var geometry = br.ReadShapeTriangulation();

                // vertex geometry should be small
                var vertex = geometry.Vertices.First();
                Assert.True(vertex.X < 1000);
                Assert.True(vertex.Y < 1000);
                Assert.True(vertex.Z < 1000);

                // bounding box should be at [0,0,0] position
                var bb = shape.BoundingBox;
                var pos = bb.Location;
                var test = Math.Abs(pos.X + pos.Y + pos.Z);
                Assert.True(test < 0.1)
;
            }
        }

        [Fact]
        public void Test_PolygonalFaceSet_Tessellation()
        {
            XbimGeometryType tp = Xbim.Common.Geometry.XbimGeometryType.PolyhedronBinary;
            using (var model = IfcStore.Open("TestFiles\\Ifc4TestFiles\\polygonal-face-tessellation.ifc"))
            {
                var xbimTessellator = new XbimTessellator(model, tp);
                XbimShapeGeometry shapeGeom;

                var shape = model.Instances.FirstOrDefault<IIfcPolygonalFaceSet>();
                shapeGeom = xbimTessellator.Mesh(shape);
                Assert.Equal(8000000000000, shapeGeom.BoundingBox.Volume);
            }
        }

        [Fact]
        public void TestBoundingBoxSize()
        {
            XbimGeometryType tp = Xbim.Common.Geometry.XbimGeometryType.PolyhedronBinary;
            using (var model = IfcStore.Open("TestFiles\\IfcExamples\\Roof-01_BCAD.ifc"))
            {
                var xbimTessellator = new XbimTessellator(model, tp);
                XbimShapeGeometry shapeGeom;

                var shape = model.Instances[1192] as IIfcGeometricRepresentationItem;
                shapeGeom = xbimTessellator.Mesh(shape);
                Debug.WriteLine(shapeGeom.BoundingBox);
            }
        }

        [Fact]
        public void TestPnSize_Add2_Support()
        {
            XbimGeometryType tp = Xbim.Common.Geometry.XbimGeometryType.PolyhedronBinary;
            using (var model = IfcStore.Open("TestFiles\\Ifc4TestFiles\\IfcTriangulatedFaceSet.ifc"))
            {
                var xbimTessellator = new XbimTessellator(model, tp);
                XbimShapeGeometry shapeGeom;

                var shape = model.Instances[48] as IIfcGeometricRepresentationItem;
                shapeGeom = xbimTessellator.Mesh(shape);
                Debug.WriteLine(shapeGeom.BoundingBox);
            }
        }

        /// <summary>
        /// An open surface has no inside or outside, so unifying must keep the orientation it has in the model.
        /// A bowl or a dome is the kind of shape where the outward test from the bounding box centre gets it wrong.
        /// </summary>
        [Theory]
        [InlineData(1.0, true)]   //bowl facing up
        [InlineData(1.0, false)]  //bowl facing down
        [InlineData(-1.0, true)]  //dome facing up
        [InlineData(-1.0, false)] //dome facing down
        public void UnifyFaceOrientation_keeps_model_orientation_of_open_surface(double curvature, bool facingUp)
        {
            var mesh = new XbimTriangulatedMesh(200, 1e-5f);
            var vertex = new int[11, 11];
            for (var i = 0; i <= 10; i++)
                for (var j = 0; j <= 10; j++)
                {
                    double x = i - 5, y = j - 5;
                    vertex[i, j] = mesh.AddVertex(new Vec3(x, y, curvature * 0.05 * (x * x + y * y)));
                }
            for (var j = 0; j < 10; j++)
                for (var i = 0; i < 10; i++)
                {
                    int v00 = vertex[i, j], v10 = vertex[i + 1, j], v11 = vertex[i + 1, j + 1], v01 = vertex[i, j + 1];
                    if (facingUp)
                    {
                        mesh.AddTriangle(v00, v10, v11, 0);
                        mesh.AddTriangle(v00, v11, v01, 0);
                    }
                    else
                    {
                        mesh.AddTriangle(v00, v11, v10, 0);
                        mesh.AddTriangle(v00, v01, v11, 0);
                    }
                }

            mesh.UnifyFaceOrientation();

            var triangles = mesh.Triangles.ToList();
            Assert.Equal(200, triangles.Count);
            Assert.All(triangles, t => Assert.Equal(facingUp, t.Normal.Z > 0));
        }

        /// <summary>
        /// A closed solid is still turned to face outward, whichever way it is wound in the model
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void UnifyFaceOrientation_turns_closed_solid_outward(bool reversed)
        {
            var mesh = new XbimTriangulatedMesh(12, 1e-5f);
            var v = new[]
            {
                mesh.AddVertex(new Vec3(0, 0, 0)), mesh.AddVertex(new Vec3(1, 0, 0)),
                mesh.AddVertex(new Vec3(1, 1, 0)), mesh.AddVertex(new Vec3(0, 1, 0)),
                mesh.AddVertex(new Vec3(0, 0, 1)), mesh.AddVertex(new Vec3(1, 0, 1)),
                mesh.AddVertex(new Vec3(1, 1, 1)), mesh.AddVertex(new Vec3(0, 1, 1))
            };
            var outwardQuads = new[]
            {
                new[] { 0, 3, 2, 1 }, new[] { 4, 5, 6, 7 }, new[] { 0, 1, 5, 4 },
                new[] { 3, 7, 6, 2 }, new[] { 0, 4, 7, 3 }, new[] { 1, 2, 6, 5 }
            };
            foreach (var q in outwardQuads)
            {
                if (reversed)
                {
                    mesh.AddTriangle(v[q[0]], v[q[2]], v[q[1]], 0);
                    mesh.AddTriangle(v[q[0]], v[q[3]], v[q[2]], 0);
                }
                else
                {
                    mesh.AddTriangle(v[q[0]], v[q[1]], v[q[2]], 0);
                    mesh.AddTriangle(v[q[0]], v[q[2]], v[q[3]], 0);
                }
            }

            mesh.UnifyFaceOrientation();

            var positions = mesh.Vertices.ToList();
            var volume = 0.0;
            foreach (var t in mesh.Faces.Values.SelectMany(f => f))
            {
                var a = positions[t[0].StartVertexIndex];
                var b = positions[t[0].NextEdge.StartVertexIndex];
                var c = positions[t[0].NextEdge.NextEdge.StartVertexIndex];
                volume += (a.X * (b.Y * c.Z - b.Z * c.Y) - a.Y * (b.X * c.Z - b.Z * c.X) + a.Z * (b.X * c.Y - b.Y * c.X)) / 6;
            }
            Assert.Equal(1.0, volume, 6);
        }
    }
}
