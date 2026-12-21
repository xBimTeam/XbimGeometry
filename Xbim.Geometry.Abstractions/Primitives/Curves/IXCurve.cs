namespace Xbim.Geometry.Abstractions
{
    public interface IXCurve
    {
        XCurveType CurveType { get; }
        bool Is3d { get; }
        double Length { get; }
        double FirstParameter { get; }
        double LastParameter { get; }
        IXPoint GetPoint(double uParam);
        IXPoint GetFirstDerivative(double uParam, out IXDirection direction);
        IXPoint GetSecondDerivative(double uParam, out IXDirection direction, out IXDirection normal);
        IXPoint[] Discretize(double linearDeflection, double angularDeflection = 0.1, int minPoints = 2);
        XCurveSample[] DiscretizeWithParameters(double linearDeflection, double angularDeflection = 0.1, int minPoints = 2);
    }
}
