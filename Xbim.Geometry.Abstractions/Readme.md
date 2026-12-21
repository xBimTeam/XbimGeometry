# Xbim.Geometry.Abstractions


XbimGeometry is part of the [Xbim Toolkit](https://github.com/xBimTeam). 

This package provides a set of .NET interfaces for interacting with the underylying GeometryEngine
primitives, without taking a dependency on the C++/CLI implementation.

## Curve Discretization & Interactive Queries

`IXCurve` exposes native adaptive discretization (`Discretize` and `DiscretizeWithParameters`, returning `XCurveSample` pairs of `(IXPoint Point, double Parameter)`) alongside `GetPoint`, `GetFirstDerivative`, and `GetSecondDerivative` for runtime visualization and interactive alignment inspection.

