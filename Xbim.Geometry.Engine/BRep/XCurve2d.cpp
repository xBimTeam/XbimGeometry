#include "XCurve2d.h"

#include <gp_Pnt.hxx>
#include <GCPnts_TangentialDeflection.hxx>
#include <Precision.hxx>
#include "X2dPoint.h"
#include "X2dVector.h"
#include "XDirection.h"
namespace Xbim
{
	namespace Geometry
	{
		namespace BRep
		{
			const Handle(Geom2d_Curve) XCurve2d::GeomCurve2d(IXCurve^ xCurve)
			{
				return ((XCurve2d^)xCurve)->Ref();
			}

			IXPoint^ XCurve2d::GetPoint(double u)
			{
				gp_Pnt2d pnt;
				OccHandle()->D0(u, pnt);
				return gcnew X2dPoint(pnt);
			}
			IXPoint^ XCurve2d::GetFirstDerivative(double u, IXDirection^% direction)
			{
				gp_Pnt2d pnt;
				gp_Vec2d vec;
				OccHandle()->D1(u, pnt, vec);
				auto dir  = gcnew XDirection(vec.X(), vec.Y());
				direction = dir;
				return gcnew X2dPoint(pnt);
			}
			IXPoint^ XCurve2d::GetSecondDerivative(double u, IXDirection^% direction, IXDirection^% normal)
			{
				gp_Pnt2d pnt;
				try
				{

					gp_Vec2d dir2d, norm2d;
					OccHandle()->D2(u, pnt, dir2d, norm2d);				
					auto dir = gcnew XDirection(dir2d.X(),dir2d.Y());
					direction = dir;
					auto norm = gcnew XDirection(norm2d.X(), norm2d.Y());
					normal = norm;
					//normal can be null				
				}
				catch (const Standard_ConstructionError& ) //catch if we break the OCC rule that a direction cannot have all coords as 0
				{
					auto norm  = gcnew XDirection();
					normal = norm;
				}
				
				return gcnew X2dPoint(pnt);
				
			}

			array<XCurveSample>^ XCurve2d::DiscretizeWithParameters(double linearDeflection, double angularDeflection, int minPoints)
			{
				const Handle(Geom2d_Curve)& curve = OccHandle();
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
					Geom2dAdaptor_Curve adaptor(curve, first, last);
					GCPnts_TangentialDeflection discretizer(adaptor, first, last, angDefl, linDefl, minPts);
					Standard_Integer nbPts = discretizer.NbPoints();
					if (nbPts >= 2)
					{
						array<XCurveSample>^ result = gcnew array<XCurveSample>(nbPts);
						for (Standard_Integer i = 1; i <= nbPts; ++i)
						{
							gp_Pnt p = discretizer.Value(i);
							Standard_Real u = discretizer.Parameter(i);
							result[i - 1] = XCurveSample(gcnew X2dPoint(gp_Pnt2d(p.X(), p.Y())), u);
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
					gp_Pnt2d p;
					curve->D0(u, p);
					fallback[i] = XCurveSample(gcnew X2dPoint(p), u);
				}
				return fallback;
			}

			array<IXPoint^>^ XCurve2d::Discretize(double linearDeflection, double angularDeflection, int minPoints)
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