#include "NBooleanFactory.h"

#include <TopoDS.hxx>
#include <TopExp_Explorer.hxx>
#include "../../Services/Unmanaged/NProgressMonitor.h"
#include <BOPAlgo_PaveFiller.hxx>
#include <Standard_Type.hxx>
#include <BOPAlgo_Alerts.hxx>
#include <ShapeFix_Shape.hxx>
#include <BRepCheck_Analyzer.hxx>
#include <BRep_Tool.hxx>
#include <Geom_Plane.hxx>
#include <Geom_RectangularTrimmedSurface.hxx>
#include <ShapeUpgrade_UnifySameDomain.hxx>
#include <TopoDS.hxx>

// Unifies the edges and faces of a boolean result as BRepAlgoAPI_BuilderAlgo::SimplifyResult does, but only merges planar faces.
// Merging split curved faces may not finish, e.g. drill holes cut across a notch (GitHub #587), and OCCT 7.8 cannot cancel it.
static TopoDS_Shape UnifyPlanarFaces(const TopoDS_Shape& shape, double linearTolerance, bool nonDestructive)
{
	ShapeUpgrade_UnifySameDomain unifier(shape, Standard_True, Standard_True, Standard_True);
	unifier.SetLinearTolerance(linearTolerance);
	unifier.SetAngularTolerance(Precision::Angular());
	unifier.SetSafeInputMode(nonDestructive);
	unifier.AllowInternalEdges(Standard_False);
	// a kept edge forbids merging of the faces connected to it
	for (TopExp_Explorer faces(shape, TopAbs_FACE); faces.More(); faces.Next())
	{
		Handle(Geom_Surface) surface = BRep_Tool::Surface(TopoDS::Face(faces.Current()));
		Handle(Geom_RectangularTrimmedSurface) trimmed = Handle(Geom_RectangularTrimmedSurface)::DownCast(surface);
		if (!trimmed.IsNull())
			surface = trimmed->BasisSurface();
		if (surface.IsNull() || surface->IsKind(STANDARD_TYPE(Geom_Plane)))
			continue;
		for (TopExp_Explorer edges(faces.Current(), TopAbs_EDGE); edges.More(); edges.Next())
			unifier.KeepShape(edges.Current());
	}
	unifier.Build();
	return unifier.Shape();
}

bool NBooleanFactory::IsEmpty(const TopoDS_Shape& shape)
{
	return shape.IsNull() || shape.NbChildren() == 0;
}


TopoDS_Shape NBooleanFactory::Union(const TopoDS_Shape& left, const TopoDS_Shape& right, double fuzzyTolerance, bool& hasWarnings)
{
	//Unioning two solids must return one or more solids unless left and right are both empty shapes
	if (IsEmpty(left) && IsEmpty(right))
	{
		pLoggingService->LogWarning("Attempt to Union two empty solids. Result is an empty solid");
		hasWarnings = true;
		return TopoDS_Shape();
	}
	if (IsEmpty(right))
	{
		pLoggingService->LogWarning("Attempt to Union two solids, the right one is empty. Result is the left solid");
		hasWarnings = true;
		return left;
	}
	if (IsEmpty(left))
	{
		pLoggingService->LogWarning("Attempt to Union two solids, the left one is empty. Result is the right solid");
		hasWarnings = true;
		return right;
	}
	TopoDS_ListOfShape arguments;
	TopoDS_ListOfShape tools;
	arguments.Append(left);
	tools.Append(right);
	return PerformBoolean(arguments, tools, fuzzyTolerance, BOPAlgo_FUSE, hasWarnings);
}


TopoDS_Shape NBooleanFactory::Cut(const TopoDS_Shape& left, const TopoDS_Shape& right, double fuzzyTolerance, bool& hasWarnings)
{
	//Cutting two solids must return one or more solids unless left and right are both empty shapes
	//or the cut removes all content
	if (IsEmpty(left) && IsEmpty(right))
	{
		pLoggingService->LogWarning("Attempt to Cut two empty solids. Result is an empty solid");
		hasWarnings = true;
		return TopoDS_Shape();
	}
	if (IsEmpty(right))
	{
		pLoggingService->LogWarning("Attempt to Cut two solids, the right one is empty. Result is the left solid");
		hasWarnings = true;
		return left;
	}
	if (IsEmpty(left))
	{
		pLoggingService->LogWarning("Attempt to Cut two solids, the left one is empty. Result is an empty solid");
		hasWarnings = true;
		return TopoDS_Shape();
	}
	TopoDS_ListOfShape arguments;
	TopoDS_ListOfShape tools;
	arguments.Append(left);
	tools.Append(right);
	return PerformBoolean(arguments, tools, fuzzyTolerance, BOPAlgo_CUT, hasWarnings);
}


TopoDS_Shape NBooleanFactory::Intersect(const TopoDS_Shape& left, const TopoDS_Shape& right, double fuzzyTolerance, bool& hasWarnings)
{
	//Intersection of two solids can  return one or no solids if left or right are empty shapes
	//then there can be no intersection
	if (IsEmpty(left) || IsEmpty(right))
	{
		pLoggingService->LogWarning("Attempt to Intersect one or more empty solids. Result is an empty solid");
		hasWarnings = true;
		return TopoDS_Shape();
	}
	TopoDS_ListOfShape arguments;
	TopoDS_ListOfShape tools;
	arguments.Append(left);
	tools.Append(right);
	return PerformBoolean(arguments, tools, fuzzyTolerance, BOPAlgo_COMMON, hasWarnings);
}
TopoDS_Shape NBooleanFactory::PerformBoolean(const TopoDS_ListOfShape& arguments, const TopoDS_ListOfShape& tools, double fuzzyTolerance, BOPAlgo_Operation operation, bool& hasWarnings)
{
	return PerformBoolean(arguments, tools, fuzzyTolerance, operation, hasWarnings, false);
}
TopoDS_Shape NBooleanFactory::PerformBoolean(const TopoDS_ListOfShape& arguments, const TopoDS_ListOfShape& tools, double fuzzyTolerance, BOPAlgo_Operation operation, bool& hasWarnings, bool attemptingFix)
{
	//try and operate
	try
	{
		hasWarnings = false;
		BRepAlgoAPI_BooleanOperation bop;
		bop.SetArguments(arguments);
		bop.SetTools(tools);
		bop.SetOperation(operation);
		bop.SetRunParallel(false);
		//aBOP.SetCheckInverted(true);
		bop.SetNonDestructive(true);
		bop.SetFuzzyValue(fuzzyTolerance);
		//bop.SetGlue(BOPAlgo_GlueShift);
		Handle(NProgressMonitor) monitor = new NProgressMonitor(_timeout);
		bop.Build(monitor->Start());
		if (monitor->TimedOut())
		{
			std::ostringstream msg;
			msg << "Boolean operation timed out after " << monitor->ElapsedTime() << " seconds";
			pLoggingService->LogWarning(msg.str().c_str());
			return TopoDS_Shape(); //return empty so we fire a managed exception
		}

		//if (bop.HasWarnings())
		//{
		//	hasWarnings = true;
		//	std::ostringstream msg;
		//	//bop.DumpWarnings(msg);
		//	auto report = bop.GetReport();
		//	report->Dump(msg);
		//	pLoggingService->LogDebug(msg.str().c_str());
		//}
		if (bop.HasErrors())
		{
			std::ostringstream msg;
			//bop.DumpErrors(msg);
			auto& report = bop.GetReport();
			report->Dump(msg);
			Standard_Failure::Raise(msg.str().c_str());
		}

		if (bop.IsDone()) //work out what to do in this situation
		{
			TopoDS_Shape result = bop.Shape();
			BRepCheck_Analyzer analyzer(result);

			if (!analyzer.IsValid()) {
				pLoggingService->LogWarning("Boolean resulting shape is invalid, skipping SimplifyResult().");
			}
			else
			{
				result = UnifyPlanarFaces(result, fuzzyTolerance, true);
			}
			
			//if we have a self intersection acquired it means one of the input shapes had a self intersection, fix up the input shapes and repeat, if we have not tried to do so before
			if (bop.DSFiller()->HasWarning(STANDARD_TYPE(BOPAlgo_AlertAcquiredSelfIntersection)) && !attemptingFix)
			{
				TopoDS_ListOfShape fixedArguments;
				TopoDS_ListOfShape fixedTools;
				bool fixPossible = false;
				for (auto&& argument : arguments)
				{
					ShapeFix_Shape shapeFixer(argument);
					if (shapeFixer.Perform())
					{
						fixedArguments.Append(shapeFixer.Shape());
						fixPossible = true;
					}
					else
						fixedArguments.Append(argument);
				}
				for (auto&& tool : tools)
				{
					ShapeFix_Shape shapeFixer(tool);
					if (shapeFixer.Perform())
					{
						fixedTools.Append(shapeFixer.Shape());
						fixPossible = true;
					}
					else
						fixedTools.Append(tool);
				}
				if(fixPossible)
					return PerformBoolean(fixedArguments, fixedTools, fuzzyTolerance, operation, hasWarnings, true);

			}
			if(attemptingFix)
				pLoggingService->LogDebug("Self-intersection of sub-shapes in the Boolean Operations output results has been fixed.");
			return TrimTopology(result);
		}
	}
	catch (const Standard_Failure& e)
	{
		LogStandardFailure(e);
	}
	pLoggingService->LogError("Failed to perform boolean");
	return TopoDS_Shape(); //return empty so we fire a managed exception
}

/// <summary>
/// Reduces the shape to its highest level topology, i.e. if a compound contains one solid the solid is returned, only trims compounds
/// </summary>
/// <param name="shape"></param>
/// <returns></returns>
TopoDS_Shape NBooleanFactory::TrimTopology(const TopoDS_Shape& shape)
{
	if (shape.ShapeType() != TopAbs_COMPOUND || shape.NbChildren() != 1) return shape;//more than one top level shape cannot be simplified
	TopoDS_Iterator exp(shape);
	auto child = exp.Value();
	return TrimTopology(child);
}
