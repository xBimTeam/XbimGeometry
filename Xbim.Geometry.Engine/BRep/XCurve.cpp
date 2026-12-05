#include "XCurve.h"
#include "XLine.h"
#include "XCircle.h"
#include "XEllipse.h"
#include "XBSplineCurve.h"
#include<Geom_Line.hxx>

#include<Geom_Circle.hxx>
#include<Geom_Ellipse.hxx>
#include<Geom_Hyperbola.hxx>
#include<Geom_Parabola.hxx>
#include<Geom_BezierCurve.hxx>
#include<Geom_BSplineCurve.hxx>
#include<Geom_OffsetCurve.hxx>

#include <gp_Pnt.hxx>
#include <GCPnts_TangentialDeflection.hxx>
#include <Precision.hxx>
#include "XPoint.h"
#include "XVector.h"
namespace Xbim
{
	namespace Geometry
	{
		namespace BRep
		{
			const Handle(Geom_Curve) XCurve::GeomCurve(IXCurve^ xCurve)
			{
				return ((XCurve^)xCurve)->Ref();
			}

			IXCurve^ XCurve::GeomToXCurve(Handle(Geom_Curve) curve)
			{
				Handle(Geom_Line) line = Handle(Geom_Line)::DownCast(curve);
				if (!line.IsNull()) return gcnew XLine(line);
				Handle(Geom_Circle) circle = Handle(Geom_Circle)::DownCast(curve);
				if (!circle.IsNull()) return gcnew XCircle(circle);
				Handle(Geom_Ellipse) ellipse = Handle(Geom_Ellipse)::DownCast(curve);
				if (!ellipse.IsNull()) return gcnew XEllipse(ellipse);
				Handle(Geom_BSplineCurve) bSplineCurve = Handle(Geom_BSplineCurve)::DownCast(curve);
				if (!bSplineCurve.IsNull()) return gcnew XBSplineCurve(bSplineCurve);
				throw gcnew System::NotImplementedException("Curve Type not yet implemented as an interface");
				//TODO
				/*case GeomAbs_Hyperbola:
					break;
				case GeomAbs_Parabola:
					break;
				case GeomAbs_BezierCurve:
					break;
				case GeomAbs_OffsetCurve:
					break;
				case GeomAbs_OtherCurve:
					break;*/
			}


			IXPoint^ XCurve::GetPoint(double u)
			{
				gp_Pnt pnt;
				OccHandle()->D0(u, pnt);
				return gcnew XPoint(pnt);
			}
			IXPoint^ XCurve::GetSecondDerivative(double uParam, IXDirection^% direction, IXDirection^% normal)
			{
				gp_Pnt pnt;
				try
				{
					
					gp_Vec dir3d, norm3d;
					OccHandle()->D2(uParam, pnt, dir3d, norm3d);
					
					auto dir = gcnew XDirection(dir3d);
					direction = dir;
					auto norm = gcnew XDirection(norm3d.X(),norm3d.Y(),norm3d.Z());
					normal = norm;
					//normal can be null			
				}
				catch (const Standard_Failure&) //catch if we break the OCC rule that a direction cannot have all coords as 0
				{
					auto norm = gcnew XDirection();
					normal = norm;
				}
				return gcnew XPoint(pnt);
			}
			IXPoint^ XCurve::GetFirstDerivative(double u, IXDirection^% direction)
			{
				gp_Pnt pnt;
				gp_Vec vec;
				OccHandle()->D1(u, pnt, vec);
				auto dir = gcnew XDirection(vec);
				direction = dir;
				return gcnew XPoint(pnt);
			}

			array<XCurveSample>^ XCurve::DiscretizeWithParameters(double linearDeflection, double angularDeflection, int minPoints)
			{
				const Handle(Geom_Curve)& curve = OccHandle();
				if (curve.IsNull())
					return gcnew array<XCurveSample>(0);

				Standard_Real first = curve->FirstParameter();
				Standard_Real last = curve->LastParameter();
				if (Precision::IsInfinite(first) || Precision::IsInfinite(last) || last < first)
					return gcnew array<XCurveSample>(0);

				Standard_Real linDefl = linearDeflection > 1.0e-6 ? linearDeflection : 1.0e-6;
				Standard_Real angDefl = angularDeflection > 1.0e-3 ? angularDeflection : 1.0e-3;
				Standard_Integer minPts = minPoints >= 2 ? minPoints : 2;

				try
				{
					GeomAdaptor_Curve adaptor(curve, first, last);
					GCPnts_TangentialDeflection discretizer(adaptor, first, last, angDefl, linDefl, minPts);
					Standard_Integer nbPts = discretizer.NbPoints();
					if (nbPts >= 2)
					{
						array<XCurveSample>^ result = gcnew array<XCurveSample>(nbPts);
						for (Standard_Integer i = 1; i <= nbPts; ++i)
						{
							gp_Pnt p = discretizer.Value(i);
							Standard_Real u = discretizer.Parameter(i);
							result[i - 1] = XCurveSample(gcnew XPoint(p), u);
						}
						return result;
					}
				}
				catch (const Standard_Failure&)
				{
					// Fall back to uniform parameter sampling below
				}

				array<XCurveSample>^ fallback = gcnew array<XCurveSample>(minPts);
				for (Standard_Integer i = 0; i < minPts; ++i)
				{
					Standard_Real u = (minPts == 1) ? first : first + (last - first) * i / (minPts - 1);
					gp_Pnt p;
					curve->D0(u, p);
					fallback[i] = XCurveSample(gcnew XPoint(p), u);
				}
				return fallback;
			}

			array<IXPoint^>^ XCurve::Discretize(double linearDeflection, double angularDeflection, int minPoints)
			{
				array<XCurveSample>^ samples = DiscretizeWithParameters(linearDeflection, angularDeflection, minPoints);
				array<IXPoint^>^ points = gcnew array<IXPoint^>(samples->Length);
				for (int i = 0; i < samples->Length; ++i)
				{
					points[i] = samples[i].Point;
				}
				return points;
			}
		}
	}
}