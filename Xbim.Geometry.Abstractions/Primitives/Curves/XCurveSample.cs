namespace Xbim.Geometry.Abstractions
{
    /// <summary>
    /// A sampled point along an <see cref="IXCurve"/> together with its curve parameter
    /// (for arc-length parameterized curves such as alignments/gradient curves, this corresponds to distance along the curve).
    /// </summary>
    public readonly struct XCurveSample
    {
        public IXPoint Point { get; }
        public double Parameter { get; }

        public XCurveSample(IXPoint point, double parameter)
        {
            Point = point;
            Parameter = parameter;
        }
    }
}
