#region Directives

using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xbim.Common;
using Xbim.Common.Configuration;
using Xbim.Common.Exceptions;
using Xbim.Common.Geometry;
using Xbim.Geometry.Abstractions;
using Xbim.Geometry.Engine.Interop;
using Xbim.Geometry.Engine.Interop.Internal;
using Xbim.Geometry.Exceptions;
using Xbim.Ifc4.Interfaces;
using Xbim.ModelGeometry.Scene.Clustering;
using Xbim.ModelGeometry.Scene.Extensions;
using Xbim.Tessellator;

// ReSharper disable AccessToDisposedClosure

#endregion

namespace Xbim.ModelGeometry.Scene
{
    /// <summary>
    /// Represents a gemetric representation context, i.e. a 'Body' and 'Model'Representation
    /// Note a 3DModelContext may contain multiple IIfcGeometricRepresentationContexts
    /// </summary>
    public class Xbim3DModelContext : ICanLog
    {
        // private static readonly IList<XbimShapeInstance> EmptyShapeList = new List<XbimShapeInstance>(1);

        #region Helper classes

        /// <summary>
        /// Contains all the information needed to perform the meshing of a product with openings and projections
        /// </summary>
        private class XbimProductBooleanInfo
        {
            private readonly Xbim3DModelContext _modelContext;
            private readonly int _contextId;
            private readonly int _styleId;
            private readonly int _productLabel;
            private readonly int _productType;
            private readonly XbimMatrix3D _productTransform;
            private IXbimGeometryObjectSet _productGeometries;
            private IXbimSolidSet _cutGeometries;
            private IXbimSolidSet _projectGeometries;



            public XbimProductBooleanInfo(Xbim3DModelContext modelContext, XbimCreateContextHelper contextHelper, IXbimGeometryEngine engine, IModel model, ConcurrentDictionary<int, bool> shapeIdsUsedMoreThanOnce, IList<XbimShapeInstance> productShapes, IList<XbimShapeInstance> cutToolIds, IList<XbimShapeInstance> projectToolIds, int context, int styleId, XbimMatrix3D productTransform)
            {
                _modelContext = modelContext;
                _contextId = context;
                _styleId = styleId;
                _productTransform = productTransform;

                // all the productShapes belong to the same product, take the first to identify it.
                XbimShapeInstance shape = productShapes.FirstOrDefault();
                _productLabel = shape != null ? shape.IfcProductLabel : 0;
                _productType = shape != null ? shape.IfcTypeId : 0;
                AddGeometries(contextHelper, engine, model, shapeIdsUsedMoreThanOnce, productShapes, cutToolIds, projectToolIds);
            }

            private void AddGeometries(XbimCreateContextHelper contextHelper, IXbimGeometryEngine engine, IModel model, ConcurrentDictionary<int, bool> shapeIdsUsedMoreThanOnce, IList<XbimShapeInstance> productShapes, IList<XbimShapeInstance> cutToolIds, IList<XbimShapeInstance> projectToolIds)
            {
                // todo: memory: I suppose that the memory footprint grows during meshing because all the shapes are retained in the XbimBooleanDefinition fields
                // this should be investigated and moved.

                bool placebo;
                _productGeometries = engine.CreateGeometryObjectSet();
                foreach (var argument in productShapes)
                {
                    // makes copy if used more than once
                    var copyIfMultuipleUsed = shapeIdsUsedMoreThanOnce.TryGetValue(argument.ShapeGeometryLabel, out placebo);
                    var geom = contextHelper.GetGeometryFromCache(argument, copyIfMultuipleUsed);
                    if (geom != null)
                        _productGeometries.Add(geom);
                    else
                        _modelContext.LogWarning(model.Instances[argument.IfcProductLabel],
                       "Some 3D geometric form definition is missing"
                       );
                }

                //now build the openings
                _cutGeometries = engine.CreateSolidSet();
                foreach (var openingShape in cutToolIds)
                {
                    // makes copy if used more than once
                    bool makeCopy = shapeIdsUsedMoreThanOnce.TryGetValue(openingShape.ShapeGeometryLabel, out placebo);
                    var openingGeom = contextHelper.GetGeometryFromCache(openingShape, makeCopy);
                    if (openingGeom != null)
                        _cutGeometries.Add(openingGeom);
                    else
                        _modelContext.LogWarning(model.Instances[openingShape.IfcProductLabel],
                       "Some 3D geometric form definition is missing");
                }

                //now all the projections
                _projectGeometries = engine.CreateSolidSet();
                foreach (var projectionShape in projectToolIds)
                {
                    var projGeom = contextHelper.GetGeometryFromCache(projectionShape, shapeIdsUsedMoreThanOnce.TryGetValue(projectionShape.ShapeGeometryLabel, out placebo));
                    if (projGeom != null)
                        _projectGeometries.Add(projGeom);
                    else
                        _modelContext.LogWarning(model.Instances[projectionShape.IfcProductLabel],
                       "Some 3D geometric form definition is missing");
                }
            }


            public int ContextId
            {
                get
                {
                    return _contextId;
                }
            }


            public int StyleId
            {
                get
                {
                    return _styleId;
                }
            }

            public XbimMatrix3D ProductTransform
            {
                get
                {
                    return _productTransform;
                }
            }

            public IXbimSolidSet CutGeometries
            {
                get { return _cutGeometries; }
            }

            public IXbimSolidSet ProjectGeometries
            {
                get { return _projectGeometries; }
            }

            public IXbimGeometryObjectSet ProductGeometries
            {
                get { return _productGeometries; }
            }

            public int ProductLabel
            {
                get { return _productLabel; }
            }

            public int ProductType
            {
                get { return _productType; }
            }
        }

        //private struct to hold details of references to geometries
        private struct GeometryReference
        {
            public XbimRect3D BoundingBox;
            public int GeometryId;
            public int StyleLabel;
            public XbimVector3D? LocalShapeDisplacement;
        }

        private class IfcRepresentationContextCollection : KeyedCollection<int, IIfcRepresentationContext>
        {
            protected override int GetKeyForItem(IIfcRepresentationContext item)
            {
                return item.EntityLabel;
            }
        }

        private class XbimCreateContextHelper : IDisposable
        {
            internal String InitialiseError;
            internal ConcurrentDictionary<int, GeometryReference> ShapeLookup;
            private bool _disposed;
            private readonly Xbim3DModelContext _modelContext;
            private ILogger _logger;

            public XbimCreateContextHelper(Xbim3DModelContext modelContext, IModel model, IfcRepresentationContextCollection contexts)
            {
                _modelContext = modelContext;
                Model = model;
                Contexts = contexts;
            }

            public XbimCreateContextHelper(Xbim3DModelContext modelContext, IModel model, IfcRepresentationContextCollection contexts, ILogger logger)
                : this(modelContext, model, contexts)
            {
                _logger = logger;
            }

            /// <summary>
            /// The key is the IIfc label of the geometry the value is the database record number
            /// </summary>
            internal ConcurrentDictionary<int, int> GeometryShapeLookup { get; private set; }

            private IModel Model { get; set; }
            private IfcRepresentationContextCollection Contexts { get; set; }
            internal ParallelOptions ParallelOptions { get; private set; }
            internal XbimPlacementTree PlacementTree { get; private set; }
            internal HashSet<int> MappedShapeIds { get; private set; }
            internal HashSet<int> FeatureElementShapeIds { get; private set; }
            internal List<IGrouping<IIfcElement, IIfcFeatureElement>> OpeningsAndProjections { get; private set; }
            private HashSet<int> VoidedProductIds { get; set; }
            internal HashSet<int> VoidedShapeIds { get; set; }
            internal HashSet<int> ProductShapeIds { get; private set; }
            internal ConcurrentDictionary<int, IXbimGeometryObject> CachedGeometries { get; private set; }
            internal int Total { get; private set; }
            internal int PercentageParsed { get; set; }
            internal int Tally { get; set; }
            internal bool GenerateFullGeometry { get; private set; }
            internal Dictionary<int, int> SurfaceStyles { get; private set; }

            internal Dictionary<IIfcRepresentationContext, ConcurrentQueue<XbimBBoxClusterElement>> Clusters
            {
                get;
                private set;
            }

            internal ConcurrentDictionary<int, List<GeometryReference>> MapGeometryReferences { get; private set; }
            internal ConcurrentDictionary<int, XbimMatrix3D> MapTransforms { get; private set; }

            // todo: the custom meshing behaviour needs to be unified.
            // todo: the whole helper needs to be restructured

            public MeshingBehaviourSetter CustomMeshBehaviour { get; internal set; }

            internal IXbimGeometryObject GetGeometryFromCache(XbimShapeInstance shapeInstance, bool makeCopy)
            {

                if (GeometryShapeLookup.TryGetValue(shapeInstance.ShapeGeometryLabel, out int ifcShapeId))
                {
                    if (CachedGeometries.TryGetValue(ifcShapeId, out IXbimGeometryObject obj))
                        return makeCopy ? obj.Transform(shapeInstance.Transformation) : obj.TransformShallow(shapeInstance.Transformation);
                } //it might be a map
                else
                {
                    if (ShapeLookup.TryGetValue(shapeInstance.InstanceLabel, out GeometryReference geomRef))
                    {
                        if (CachedGeometries.TryGetValue(geomRef.GeometryId, out IXbimGeometryObject obj))
                            return makeCopy ? obj.Transform(shapeInstance.Transformation) : obj.TransformShallow(shapeInstance.Transformation);
                    }
                }
                return null;
            }

            /// <summary>
            /// Initialise the <see cref="XbimCreateContextHelper"/>
            /// </summary>
            /// <param name="adjustWcs"></param>
            /// <param name="engine"></param>
            /// <param name="generateFullGeometry"><c>true</c> if full BREPS required, <c>false</c> just to Tesselate</param>
            /// <returns></returns>
            internal bool Initialise(bool adjustWcs, IXbimGeometryEngine engine, bool generateFullGeometry = false)
            {
                try
                {
                    _logger?.LogTrace("Initialising CreateContextHelper");
                    _logger?.LogTrace("Initialising XbimPlacementTree");
                    PlacementTree = new XbimPlacementTree(Model, engine, adjustWcs);
                    GeometryShapeLookup = new ConcurrentDictionary<int, int>();
                    MapGeometryReferences = new ConcurrentDictionary<int, List<GeometryReference>>();
                    MapTransforms = new ConcurrentDictionary<int, XbimMatrix3D>();

                    _logger?.LogTrace("Performing GetOpeningsAndProjections");
                    GetOpeningsAndProjections();
                    VoidedProductIds = new HashSet<int>();
                    VoidedShapeIds = new HashSet<int>();
                    ParallelOptions = new ParallelOptions();
                    // ParallelOptions.MaxDegreeOfParallelism = 16;

                    _logger?.LogTrace("Checking VoidedProductIds");
                    CachedGeometries = new ConcurrentDictionary<int, IXbimGeometryObject>();
                    foreach (var voidedShapeId in OpeningsAndProjections.Select(op => op.Key.EntityLabel))
                        VoidedProductIds.Add(voidedShapeId);
                    _logger?.LogTrace("Performing GetProductShapeIds");
                    GetProductShapeIds();
                    ShapeLookup = new ConcurrentDictionary<int, GeometryReference>();
                    //Get the surface styles
                    _logger?.LogTrace("Performing GetSurfaceStyles");
                    GetSurfaceStyles();
                    _logger?.LogTrace("Performing GetClusters");
                    GetClusters();
                    Total = ProductShapeIds.Count + OpeningsAndProjections.Count;
                    Tally = 0;
                    PercentageParsed = 0;
                    InitialiseError = "";
                    GenerateFullGeometry = generateFullGeometry;
                    return true;
                }
                catch (Exception e)
                {
                    _modelContext.LogError("Unexpected failure during context initialisation", e);
                    InitialiseError = e.Message;
                    return false;
                }
            }

            private void GetClusters()
            {
                Clusters = new Dictionary<IIfcRepresentationContext, ConcurrentQueue<XbimBBoxClusterElement>>();
                foreach (var context in Contexts) Clusters.Add(context, new ConcurrentQueue<XbimBBoxClusterElement>());
            }

            private struct ElementWithFeature
            {
                internal IIfcElement Element;
                internal IIfcFeatureElement Feature;
            }

            private void GetOpeningsAndProjections()
            {
                //srl change the way we handle aggregation as some ifc models now send them in multiple relationships
                //var compoundElementsDictionary =
                //    Model.Instances.OfType<IIfcRelAggregates>()
                //        .Where(x => x.RelatingObject is IIfcElement)
                //        .ToDictionary(x => x.RelatingObject, y => y.RelatedObjects);
                var compoundElementsDictionary = XbimMultiValueDictionary<IIfcObjectDefinition, IIfcObjectDefinition>.Create<HashSet<IIfcObjectDefinition>>();
                foreach (var aggRel in Model.Instances.OfType<IIfcRelAggregates>())
                {
                    if (aggRel.RelatingObject is null)
                    {
                        _modelContext.LogWarning(aggRel, "Invalid null value for RelatingObject");
                        continue;
                    }
                    foreach (var relObj in aggRel.RelatedObjects)
                    {
                        compoundElementsDictionary.Add(aggRel.RelatingObject, relObj);
                    }
                }

                // openings
                var elementsWithFeatures = new List<ElementWithFeature>();
                var openingRelations = Model.Instances.OfType<IIfcRelVoidsElement>()
                    .Where(
                        r =>
                            r.RelatingBuildingElement != null && r.RelatingBuildingElement.Representation != null &&
                            r.RelatedOpeningElement != null && r.RelatedOpeningElement.Representation != null).ToList();
                foreach (var openingRelation in openingRelations)
                {
                    // process parts
                    if (compoundElementsDictionary.TryGetValue(openingRelation.RelatingBuildingElement,
                        out ICollection<IIfcObjectDefinition> childrenElements))
                    {
                        elementsWithFeatures.AddRange(
                            childrenElements.OfType<IIfcElement>().Select(childElement => new ElementWithFeature()
                            {
                                Element = childElement,
                                Feature = openingRelation.RelatedOpeningElement
                            }));
                    }
                    // process parent
                    elementsWithFeatures.Add(new ElementWithFeature()
                    {
                        Element = openingRelation.RelatingBuildingElement,
                        Feature = openingRelation.RelatedOpeningElement
                    });
                }


                // projections
                var projectingRelations = Model.Instances.OfType<IIfcRelProjectsElement>()
                    .Where(
                        r =>
                            r.RelatingElement.Representation != null &&
                            r.RelatedFeatureElement.Representation != null).ToList();
                foreach (var projectionRelation in projectingRelations)
                {
                    // process parts
                    if (compoundElementsDictionary.TryGetValue(projectionRelation.RelatingElement, out ICollection<IIfcObjectDefinition> childrenElements))
                    {
                        elementsWithFeatures.AddRange(
                            childrenElements.OfType<IIfcElement>().Select(childElement => new ElementWithFeature()
                            {
                                Element = childElement,
                                Feature = projectionRelation.RelatedFeatureElement
                            }));
                    }

                    // process parent
                    elementsWithFeatures.Add(new ElementWithFeature()
                    {
                        Element = projectionRelation.RelatingElement,
                        Feature = projectionRelation.RelatedFeatureElement
                    });
                }

                OpeningsAndProjections = elementsWithFeatures.GroupBy(x => x.Element, y => y.Feature).ToList();
            }


            private void GetSurfaceStyles()
            {
                //get all the surface styles

                var styledItemsGroup = Model.Instances
                    .OfType<IIfcStyledItem>()
                    .Where(s => s.Item != null)
                    .GroupBy(s => s.Item.EntityLabel);
                SurfaceStyles = new Dictionary<int, int>();
                foreach (var styledItemGrouping in styledItemsGroup)
                {
                    var val =
                        styledItemGrouping.SelectMany(st => st.Styles.SelectMany(s => s.SurfaceStyles)).FirstOrDefault();
                    if (val != null)
                    {
                        SurfaceStyles.Add(styledItemGrouping.Key, val.EntityLabel);
                    }
                }
            }


            /// <summary>
            /// populates the  hash sets with the identities of the representation items used in the model
            /// </summary>
            private void GetProductShapeIds()
            {
                MappedShapeIds = new HashSet<int>();
                FeatureElementShapeIds = new HashSet<int>();
                ProductShapeIds = new HashSet<int>();

                List<IIfcProduct> products = new List<IIfcProduct>();
                try
                {
                    foreach (var item in Model.Instances.OfType<IIfcProduct>())
                    {
                        try
                        {
                            var t = item.Representation; // on invalid schema files, this throws an exception.
                            if (item != null)
                            {
                                products.Add(item);
                            }
                        }
                        catch (Exception ex)
                        {
                            _modelContext.LogWarning(ex, item, "Exception thrown getting representation for product.");
                        }
                    }
                }
                catch (Exception productOpeningException)
                {
                    _modelContext.LogError("Exception thrown products.", productOpeningException);
                }

                foreach (var product in products)
                {
                    if (CustomMeshBehaviour != null)
                    {
                        double v1 = 0, v2 = 0; // v1 and v2 are ignored in this case
                        var behaviour = CustomMeshBehaviour(product.EntityLabel, product.ExpressType.TypeId, ref v1, ref v2);
                        if (behaviour == MeshingBehaviourResult.Skip)
                            continue;
                    }

                    var isFeatureElementShape = product is IIfcFeatureElement;
                    var isVoidedProductShape = VoidedProductIds.Contains(product.EntityLabel);
                    //select representations that are in the required context
                    //only want solid representations for this context, but rep type is optional so just filter identified 2d elements
                    //we can only handle one representation in a context and this is in an implementers agreement
                    if (product.Representation != null)
                    {
                        if (product.Representation.Representations == null)
                            continue;

                        // Write product representations of context
                        foreach (var rep in product.Representation.Representations.Where(r => _modelContext.IsInContext(Contexts, r) && 
                            r.IsBodyRepresentation(_modelContext.BodyRepresentations)))
                        {
                            foreach (var shape in rep.Items.Where(i => !(i is IIfcGeometricSet)))
                            {
                                if (shape is IIfcMappedItem mappedItem)
                                {
                                    ProcessMappedItem(isFeatureElementShape, isVoidedProductShape, mappedItem);
                                }
                                else
                                {
                                    //if not already processed add it
                                    ProductShapeIds.Add(shape.EntityLabel);
                                    if (isFeatureElementShape) FeatureElementShapeIds.Add(shape.EntityLabel);
                                    if (isVoidedProductShape) VoidedShapeIds.Add(shape.EntityLabel);
                                }
                            }
                        }
                    }
                }
            }

            private void ProcessMappedItem(bool isFeatureElementShape, bool isVoidedProductShape, IIfcMappedItem mappedItem)
            {
                MappedShapeIds.Add(mappedItem.EntityLabel);
                //make sure any shapes mapped are in the set to process as well
                foreach (var item in mappedItem.MappingSource.MappedRepresentation.Items)
                {
                    if (item is IIfcMappedItem)
                        ProcessMappedItem(isFeatureElementShape, isVoidedProductShape, item as IIfcMappedItem);
                    else if (item != null && !(item is IIfcGeometricSet))
                    {
                        var mappedItemLabel = item.EntityLabel;
                        //if not already processed add it

                        ProductShapeIds.Add(mappedItemLabel);
                        if (isFeatureElementShape) FeatureElementShapeIds.Add(mappedItemLabel);
                        if (isVoidedProductShape) VoidedShapeIds.Add(mappedItemLabel);
                    }
                }
            }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                if (CachedGeometries != null)
                {
                    foreach (var cachedGeom in CachedGeometries)
                    {
                        if (cachedGeom.Value != null)
                            cachedGeom.Value.Dispose();
                    }
                }
                GC.SuppressFinalize(this);
            }
        }

        #endregion

        private readonly IfcRepresentationContextCollection _contexts;
        private readonly IXbimGeometryEngine _engine;
        private readonly XGeometryEngineVersion engineVersion;
        private readonly IModel _model;
        private readonly DynamicDeflection _dynamicDeflection;
        
        private IXbimGeometryEngine Engine => _engine;

        /// <summary>
        /// Defines the duration milliseconds that Boolean operations will be allowed to run for.
        /// </summary>
        /// <remarks>Defaults to 60 seconds if not specified in the 'BooleanTimeOut' appSetting or environment variable - but overrideable statically before the context is created.
        /// Zero means no limit. An element whose openings take longer to cut is written without them</remarks>
        static public int BooleanTimeOutMilliSeconds;
        /// <summary>
        /// The set of Body Representation Identifiers to be considered as 3D Body representation
        /// </summary>
        public HashSet<string> BodyRepresentations { get; } = new HashSet<string> { "body", /* "surface", */ "facetation", "reference" };
        // TODO: Review 'facetation' is non standard and only seems to occur in old 2x2 models
        // e.g. https://github.com/Autodesk/revit-ifc/blob/1fa27c402e1a3ed813594d09273f90ca31393815/Source/Revit.IFC.Import/Data/IFCRepresentation.cs#L102

        static Xbim3DModelContext()
        {
            var timeOut = System.Configuration.ConfigurationManager.AppSettings["BooleanTimeOut"] ?? Environment.GetEnvironmentVariable("BooleanTimeOut");
            if (!int.TryParse(timeOut, out int BooleanTimeOutSeconds))
                BooleanTimeOutSeconds = 60;
            BooleanTimeOutMilliSeconds = BooleanTimeOutSeconds * 1000;
        }


        /// <summary>
        /// Initialises a model context from the model
        /// </summary>
        /// <param name="model"></param>
        /// <param name="loggerFactory"></param>
        /// <param name="engineVersion"></param>
        /// <param name="contextType"></param>
        /// <param name="requiredContextIdentifier"></param>
        public Xbim3DModelContext(IModel model, ILoggerFactory loggerFactory, XGeometryEngineVersion engineVersion, string contextType = "model", string requiredContextIdentifier = null)
            : this(model, contextType, requiredContextIdentifier, loggerFactory?.CreateLogger<Xbim3DModelContext>(), engineVersion, loggerFactory)
        {
        }
        
        //The maximum extent for any dimension of any products bouding box 
        //private double _maxXyz;

        /// <summary>
        /// Initialises a model context from the model
        /// </summary>
        /// <param name="model"></param>
        /// <param name="contextType"></param>
        /// <param name="requiredContextIdentifier"></param>
        /// <param name="logger"></param>
        /// <param name="engineVersion"></param>
        /// <param name="loggerFactory"></param>
        public Xbim3DModelContext(IModel model, string contextType = "model", string requiredContextIdentifier = null,
            ILogger logger = null, XGeometryEngineVersion engineVersion = XGeometryEngineVersion.V5, ILoggerFactory loggerFactory = null) : base(logger)
        {

            var factory = InternalServiceProvider.GetService<IXbimGeometryServicesFactory>();

            if (factory == null)
            {
                throw new InvalidOperationException("An implementation of IXbimGeometryServicesFactory could not be found.\n\nTo fix this add the following before calling any xbim functionality:\n\n XbimServices.Current.ConfigureServices(opt => opt.AddXbimToolkit(conf => conf.AddGeometryServices()));");
            }

            _model = model;
            if (loggerFactory == null) loggerFactory = InternalServiceProvider.GetLoggerFactory();
            _logger = logger ?? (loggerFactory.CreateLogger<XbimGeometryEngine>());
            this.engineVersion = engineVersion;
            _engine = factory.CreateGeometryEngine(engineVersion, model, loggerFactory);
            
            _dynamicDeflection = new DynamicDeflection(model.ModelFactors, _engine, _logger);
            
            if (engineVersion == XGeometryEngineVersion.V6)
            {
                _modelServices = ((IXGeometryEngineV6)_engine).ModelGeometryService;
                _modelServices.Timeout = BooleanTimeOutMilliSeconds / 1000.0;
            }
            else
                _modelServices = factory.CreateModelGeometryService(model, loggerFactory);
            model.AddRevitWorkArounds();
            var wr2 = model.AddWorkAroundTrimForPolylinesIncorrectlySetToOneForEntireCurve();
            // Get the required context

            model.AddArchicadWorkArounds(_logger);
            model.AddNotImplemented2DPointByDistanceWorkaround(_logger);

            // because IfcGeometricRepresentationSubContext is indexed but IIfcGeometricRepresentationContext is not we 
            // build a list starting from subcontexts to speed up the lookup, this is a workaround so that the method
            // is fast on xbimModels that have been already generated (without the index).
            //
            var builtContextList = new List<IIfcGeometricRepresentationContext>();
            builtContextList.AddRange(
                model.Instances.OfType<IIfcGeometricRepresentationSubContext>()
                );

            var parentContexts = builtContextList.OfType<IIfcGeometricRepresentationSubContext>().Select(x => x.ParentContext).Distinct().ToList(); // tolist is needed to prevent collection change.
            builtContextList.AddRange(parentContexts);

            // There can be multiple (non-sub) Contexts in a model - especially in merged models. Not all will always have Child contexts
            var childlessContexts = model.Instances.OfType<IIfcGeometricRepresentationContext>()
                .Where(c => !(c is IIfcGeometricRepresentationSubContext))
                .Where(c => !c.HasSubContexts.Any());
            builtContextList.AddRange(childlessContexts);

            // from this moment we are using the same code we were using before on the prepared builtContextList
            // 
            var contexts = builtContextList.Where(
                        c =>
                            string.Compare(c.ContextType, contextType, true) == 0 ||
                            string.Compare(c.ContextType, "design", true) == 0).ToList();
            //allow for incorrect older models


            if (requiredContextIdentifier != null && contexts.Any())
            //filter on the identifier if defined and we have more than one model context
            {
                var subContexts =
                    contexts.Where(c => c.ContextIdentifier.HasValue
                        && requiredContextIdentifier.ToLower().Contains(c.ContextIdentifier.Value.ToString().ToLower())).ToList();
                if (subContexts.Any())
                    contexts = subContexts;
                //filter to use body if specified, if not just strtick with the generat model context (avoids problems with earlier Revit exports where sub contexts were not given)
            }
            if (!contexts.Any())
            {
                //have a look for older standards
                contexts =
                    model.Instances.OfType<IIfcGeometricRepresentationContext>()
                        .Where(
                            c =>
                                string.Compare(c.ContextType, "design", true) == 0 ||
                                string.Compare(c.ContextType, "model", true) == 0).ToList();
                if (contexts.Any())
                {
                    LogInfo(this,
                        "Unable to find any Geometric Representation contexts with Context Type = {0} and Context Identifier = {1}, using Context Type = 'Design' instead. NB This does not comply with IFC 2x3 or greater, the schema is {2}",
                        contextType, requiredContextIdentifier, string.Join(",", model.Header.FileSchema.Schemas));
                }
                else
                {
                    contexts = model.Instances.OfType<IIfcGeometricRepresentationContext>().ToList();
                    if (contexts.Any())
                    {
                        var ctxtString = contexts.Aggregate("", (current, ctxt) => current + (ctxt.ContextType + " "));
                        if (string.IsNullOrWhiteSpace(ctxtString)) ctxtString = "$";
                        LogInfo(this,
                            "Unable to find any Geometric Representation contexts with Context Type = {0} and Context Identifier = {1}, using  available Context Types '{2}'. NB This does not comply with IFC 2x2 or greater",
                            contextType, requiredContextIdentifier, ctxtString.TrimEnd(' '));
                    }
                    else
                    {
                        LogWarning(this,
                            "Unable to find any Geometric Representation contexts in this file, it is illegal and does not comply with IFC 2x2 or greater");
                    }
                }
            }
            _contexts = new IfcRepresentationContextCollection();
            if (!contexts.Any())
                return;
            foreach (var context in contexts)
            {
                _contexts.Add(context);
            }
        }

        /// <summary>
        /// Lists the context that have been identified by the 3dModelContext initialisation
        /// </summary>
        public IEnumerable<IIfcRepresentationContext> Contexts
        {
            get
            {
                foreach (var context in _contexts)
                {
                    yield return context;
                }
            }
        }

        /// <summary>
        /// Gets the mode associated with this <see cref="Xbim3DModelContext"/>
        /// </summary>
        public IModel Model
        {
            get { return _model; }
        }

        /// <summary>Creates a 3D graphical representation of the model using the Geometry Engine</summary>
        /// <returns></returns>
        public bool CreateContext()
        {
            return CreateContext(null, true, generateBREPs: false);
        }

        /// <summary>Creates a 3D graphical representation of the model using the Geometry Engine</summary>
        /// <param name="progDelegate">A progress delegate</param>
        /// <returns></returns>
        public bool CreateContext(ReportProgressDelegate progDelegate)
        {
            return CreateContext(progDelegate, true, generateBREPs: false);
        }

        /// <summary>Creates a 3D graphical representation of the model using the Geometry Engine</summary>
        /// <param name="progDelegate">A progress delegate</param>
        /// <param name="adjustWcs">When <c>true</c> adjusts for World Coordinate System placement</param>
        /// <returns></returns>
        public bool CreateContext(ReportProgressDelegate progDelegate = null, bool adjustWcs = true)
        {
            return CreateContext(progDelegate, adjustWcs, generateBREPs: false);
        }

        /// <summary>Creates a 3D graphical representation of the model using the Geometry Engine</summary>
        /// <remarks>Note: Brep generation is only supported with <see cref="XGeometryEngineVersion.V6"/> engine mode.</remarks>
        /// <param name="progDelegate">A progress delegate</param>
        /// <param name="adjustWcs">When <c>true</c> adjusts for World Coordinate System placement</param>
        /// <param name="generateBREPs">When <c>true</c> meshing is based off BREPs (slower) otherwise <c>false</c> indicates we just want a mesh, without interim BREPs (faster)</param>
        /// <param name="postTessellationCallback"></param>
        /// <param name="dynamicDeflectionSettings"></param>
        /// <returns></returns>
        public bool CreateContext(ReportProgressDelegate progDelegate = null, bool adjustWcs = true, bool generateBREPs = false,
            Func<XbimTriangulatedMesh, int, XbimTriangulatedMesh> postTessellationCallback = null,
            DynamicDeflectionSettings dynamicDeflectionSettings = null)
        {
            _logger.LogTrace("Starting creation of model scene");
            //NB we no longer support creation of  geometry storage other than binary, other code remains for reading but not writing 
            var geomStorageType = XbimGeometryType.PolyhedronBinary;
            if (_contexts == null || Engine == null)
            {
                _logger.LogWarning("No model context instance or model engine found. Finishing...");
                return false;
            }

            var geometryStore = _model.GeometryStore;

            if (geometryStore == null)
            {
                _logger.LogWarning("No GeometryStore in model. Finishing...");
                return false;
            }

            using (var geometryTransaction = geometryStore.BeginInit())
            {
                if (geometryTransaction == null)
                {
                    _logger.LogWarning("No Transaction created. Finishing...");
                    return false;
                }
                using (var contextHelper = new XbimCreateContextHelper(this, _model, _contexts, _logger))
                {
                    contextHelper.CustomMeshBehaviour = CustomMeshingBehaviour;
                    _logger.LogTrace("Starting Initialise sequence");
                    progDelegate?.Invoke(-1, "Initialise");
                    // Creation of full BREP representation is an optional V6 only feature
                    

                    var createFullGeometry = engineVersion == XGeometryEngineVersion.V6 && generateBREPs == true;
                    if (!contextHelper.Initialise(adjustWcs, _engine, createFullGeometry))
                        throw new Exception("Failed to initialise geometric context, " + contextHelper.InitialiseError);
                    progDelegate?.Invoke(101, "Initialise");

                    if (MaxThreads > 0)
                    {
                        contextHelper.ParallelOptions.MaxDegreeOfParallelism = MaxThreads;
                    }

                    _logger.LogTrace("Starting WriteShapeGeometries");
                    WriteShapeGeometries(contextHelper, progDelegate, geometryTransaction, geomStorageType, postTessellationCallback, dynamicDeflectionSettings);
                    _logger.LogTrace("Starting PrepareMapGeometryReferences");
                    PrepareMapGeometryReferences(contextHelper, progDelegate);

                    // process features
                    _logger.LogTrace("Starting WriteProductsWithFeatures");
                    var processed = WriteProductsWithFeatures(contextHelper, progDelegate, geomStorageType, geometryTransaction);

                    _logger.LogTrace("Starting WriteProductShapes");
                    progDelegate?.Invoke(-1, "WriteProductShapes");
                    var productsRemaining = _model.Instances.OfType<IIfcProduct>()
                        .Where(p =>
                            p.Representation != null
                            && !processed.Contains(p.EntityLabel)
                        ).ToList();


                    WriteProductShapes(contextHelper, productsRemaining, geometryTransaction);
                    progDelegate?.Invoke(101, "WriteProductShapes");
                    //Write out the actual representation item reference count

                    int nextRegionNumber = 1;
                    //Write out the regions of the model
                    progDelegate?.Invoke(-1, "WriteRegionsToDb");
                    _logger.LogTrace("Starting WriteRegionsToStore");
                    foreach (var cluster in contextHelper.Clusters)
                    {
                        nextRegionNumber = WriteRegionsToStore(cluster.Key, cluster.Value, geometryTransaction, contextHelper.PlacementTree.WorldCoordinateSystem, nextRegionNumber);
                    }
                    progDelegate?.Invoke(101, "WriteRegionsToDb");

                }
                geometryTransaction.Commit();
            }
            _logger.LogTrace("Finished creation of model scene");
            return true;
        }

        /// <summary>
        /// Enum defining Meshing behaviour
        /// </summary>
        [Flags]
        public enum MeshingBehaviourResult
        {
            /// <summary>
            /// Perform additions
            /// </summary>
            PerformAdditions = 1,
            /// <summary>
            /// Perform subtractuions
            /// </summary>
            PerformSubtractions = 2,
            /// <summary>
            /// Replace bounding boxes
            /// </summary>
            ReplaceBoundingBox = 4,
            /// <summary>
            /// Skip Meshing
            /// </summary>
            Skip = 8,
            /// <summary>
            /// Default Meshing
            /// </summary>
            Default = PerformAdditions | PerformSubtractions
        }

        /// <summary>
        /// Delegate enabling custom meshing behaviour
        /// </summary>
        /// <param name="elementId"></param>
        /// <param name="typeId"></param>
        /// <param name="linearDeflection"></param>
        /// <param name="angularDeflection"></param>
        /// <returns></returns>

        public delegate MeshingBehaviourResult MeshingBehaviourSetter(int elementId, int typeId, ref double linearDeflection,
            ref double angularDeflection);

        /// <summary>
        /// A custom function to determine the behaviour and deflection associated with individual items in the mesher.
        /// Default properties can set in the Model.Modelfactors if the same deflection applies to all elements.
        /// </summary>
        public MeshingBehaviourSetter CustomMeshingBehaviour;
        private IXModelGeometryService _modelServices;

        /// <summary>
        /// Computes and writes to the DB all shapes of products considering their features (openings and extensions).
        /// The process starts from listing all OpeningsAndProjections (from the context) then performs the solid operations.
        /// </summary>
        private HashSet<int> WriteProductsWithFeatures(XbimCreateContextHelper contextHelper,
            ReportProgressDelegate progDelegate, XbimGeometryType geomType, IGeometryStoreInitialiser txn
            )
        {
            // "processed" has been changed to a concurrentDictonary (it was a hashset) because of multi-threading support in the parrallel loop
            // resulted in fluctuating problems in release mode; the byte value is not used, but is a cheap cost to pay (there's no ConcurrentHashSet implementation in .Net)
            // see http://stackoverflow.com/questions/18922985/concurrent-hashsett-in-net-framework
            var processed = new ConcurrentDictionary<int, byte>();

            var localPercentageParsed = 0;
            var localTally = 0;
            var featureCount = contextHelper.OpeningsAndProjections.Count;
            progDelegate?.Invoke(-1, "WriteFeatureElements (" + contextHelper.OpeningsAndProjections.Count + " elements)");

            var shapeIdsUsedMoreThanOnce = new ConcurrentDictionary<int, bool>();
            var allShapeIds = new ConcurrentDictionary<int, bool>();

            var openingAndProjectionOps = new ConcurrentBag<XbimProductBooleanInfo>(); // prepares the information to perform the openings and projections
            // srl this was a workaround to resolve some isues with OCC booleans that are now fixed in 7.3
            // var precision = Math.Max(_model.ModelFactors.OneMilliMeter / 50, _model.ModelFactors.Precision); //set the precision to 100th mm but never less than precision
            //var p = Model.Instances.OfType<IIfcProject>().FirstOrDefault();
            //if (
            //    p != null
            //    && p.OwnerHistory.OwningApplication.ApplicationFullName.Value.ToString().Contains("Archicad")
            //    && p.OwnerHistory.OwningApplication.Version.ToString().Contains("19")
            //    )
            //{
            //    _model.ModelFactors.Precision = _model.ModelFactors.Precision / 10;
            //}
            var precision = _model.ModelFactors.Precision;
            // make sure all the geometries we have cached are sewn
            // contextHelper.SewGeometries(Engine);
            Parallel.ForEach(contextHelper.OpeningsAndProjections, contextHelper.ParallelOptions, elementToFeatureGroup =>
            //      foreach (IGrouping<IIfcElement, IIfcFeatureElement> elementToFeatureGroup in contextHelper.OpeningsAndProjections)
            {
                int context = 0;
                int styleId = 0; //take the style of any part of the main shape
                var element = elementToFeatureGroup.Key;
                using var _ = _logger.BeginScope("WriteProductsWithFeatures {entityLabel}", element.EntityLabel);
                // _logger.LogTrace("Processing features for {0}", element.EntityLabel);

                // here is where the feature's geometry are calculated
                //
                var elementShapes = WriteProductShape(contextHelper, element, false, txn);
                var productShapes = new List<XbimShapeInstance>();
                foreach (var elemShape in elementShapes)
                {
                    if (!allShapeIds.TryAdd(elemShape.ShapeGeometryLabel, true))
                        shapeIdsUsedMoreThanOnce.TryAdd(elemShape.ShapeGeometryLabel, true);
                    productShapes.Add(elemShape);
                    context = elemShape.RepresentationContext;
                    if (elemShape.StyleLabel > 0)
                        styleId = elemShape.StyleLabel;
                }

                if (productShapes.Count == 0)
                {
                    processed.TryAdd(element.EntityLabel, 0);
                }
                if (productShapes.Count > 0)
                {
                    // Normalize product/feature operands into a shared product-local frame
                    // so feature booleans follow the same bbox contract as regular products.
                    var productTransform = productShapes[0].Transformation;
                    var inverseProductTransform = productTransform;
                    var canNormaliseToProductLocal = true;
                    try
                    {
                        inverseProductTransform.Invert();
                    }
                    catch (Exception)
                    {
                        canNormaliseToProductLocal = false;
                        productTransform = XbimMatrix3D.Identity;
                    }

                    if (canNormaliseToProductLocal)
                        NormalizeShapeTransforms(productShapes, inverseProductTransform);

                    var cutTools = new List<XbimShapeInstance>();
                    var projectTools = new List<XbimShapeInstance>();
                    foreach (var feature in elementToFeatureGroup)
                    {
                        // here is where the feature's geometry are calculated
                        //
                        var isCut = feature is IIfcFeatureElementSubtraction;
                        var featureShapes = WriteProductShape(contextHelper, feature, false, txn);

                        foreach (var featureShape in featureShapes)
                        {
                            if (!allShapeIds.TryAdd(featureShape.ShapeGeometryLabel, true))
                                shapeIdsUsedMoreThanOnce.TryAdd(featureShape.ShapeGeometryLabel, true);
                            // Seems to break all openings. Reversed 1/9/23. Se GH #444.  One for SRL 
                            //if (featureShape.RepresentationType != XbimGeometryRepresentationType.OpeningsAndAdditionsOnly) //skip if the geometry of the feature is for reference only
                            //{
                            if (canNormaliseToProductLocal)
                                featureShape.Transformation = XbimMatrix3D.Multiply(featureShape.Transformation, inverseProductTransform);

                            if (isCut)
                                cutTools.Add(featureShape);
                            else
                                projectTools.Add(featureShape);
                            //}
                        }
                        processed.TryAdd(feature.EntityLabel, 0);

                    }
                    var boolOp = new XbimProductBooleanInfo(this, contextHelper, Engine, Model, shapeIdsUsedMoreThanOnce, productShapes, cutTools, projectTools, context, styleId, productTransform);
                    openingAndProjectionOps.Add(boolOp);
                }
            });

            // process all the openings and projections starting with the most operations first
            //contextHelper.ParallelOptions.MaxDegreeOfParallelism = 1;
            Parallel.ForEach(openingAndProjectionOps.OrderByDescending(b => b.CutGeometries.Count + b.ProjectGeometries.Count), contextHelper.ParallelOptions, openingAndProjectionOp =>
            {
                using var _ = _logger.BeginScope("WriteProductsWithFeaturesBooleans {entityLabel}", openingAndProjectionOp.ProductLabel);
                Interlocked.Increment(ref localTally);
                var elementLabel = 0;
                try
                {
                    if (progDelegate != null)
                    {
                        var newPercentage = Convert.ToInt32((double)localTally / featureCount * 100.0);
                        if (newPercentage > localPercentageParsed)
                        {
                            Interlocked.Exchange(ref localPercentageParsed, newPercentage);
                            progDelegate(localPercentageParsed, "Building Elements");
                        }
                    }
                    if (!openingAndProjectionOp.ProductGeometries.Any())
                        return;

                    elementLabel = openingAndProjectionOp.ProductLabel;
                    var typeId = openingAndProjectionOp.ProductType;

                    // determine quality and behaviour for specific geometry
                    //
                    var mf = _model.ModelFactors;
                    var thisDeflectionDistance = mf.DeflectionTolerance;
                    var thisDeflectionAngle = mf.DeflectionAngle;
                    var behaviour = MeshingBehaviourResult.Default;

                    if (CustomMeshingBehaviour != null)
                    {
                        behaviour = CustomMeshingBehaviour(elementLabel, typeId, ref thisDeflectionDistance, ref thisDeflectionAngle);
                        if (behaviour == MeshingBehaviourResult.Skip)
                            return; // we are in a parallel loop, this continues to the next
                    }

                    // Get all the parts of this element into a set of solid geometries
                    var elementGeom = openingAndProjectionOp.ProductGeometries;
                    // make the finished shape
                    if (behaviour.HasFlag(MeshingBehaviourResult.PerformAdditions) && openingAndProjectionOp.ProjectGeometries.Any())
                    {
                        var nextGeom = elementGeom.Union(openingAndProjectionOp.ProjectGeometries, _modelServices.MinimumGap, _logger);
                        if (nextGeom.IsValid)
                        {
                            if (nextGeom.First != null && nextGeom.First.IsValid)
                                elementGeom = nextGeom;
                            else
                                LogWarning(_model.Instances[elementLabel], "Projections are an empty shape");
                        }
                        else
                            LogWarning(_model.Instances[elementLabel], "Joining of projections has failed. Projections have been ignored");
                    }


                    if (behaviour.HasFlag(MeshingBehaviourResult.PerformSubtractions) && openingAndProjectionOp.CutGeometries.Any())
                    {
                        IXbimGeometryObjectSet nextGeom;
                        try
                        {

                            nextGeom = elementGeom.Cut(openingAndProjectionOp.CutGeometries, _modelServices.MinimumGap, _logger);
                            if (nextGeom.IsValid)
                            {
                                if (nextGeom.First != null && nextGeom.First.IsValid)
                                    elementGeom = nextGeom;
                                else
                                    LogWarning(_model.Instances[elementLabel],
                                        "Cutting openings has resulted in an empty shape");
                            }
                            else
                                LogWarning(_model.Instances[elementLabel],
                                    "Cutting openings has failed. Openings have been ignored");
                        }
                        catch (TimeoutException)
                        {
                            LogWarning(_model.Instances[elementLabel], "Cutting openings has failed. Openings have been ignored. Operation timed out after {0} seconds", BooleanTimeOutMilliSeconds / 1000);

                        }


                    }

                    // now add to the DB     
                    //
                    foreach (var geom in elementGeom)
                    {
                        XbimShapeGeometry shapeGeometry = new XbimShapeGeometry
                        {
                            IfcShapeLabel = elementLabel,
                            GeometryHash = 0,
                            LOD = XbimLOD.LOD_Unspecified,
                            Format = geomType,
                            BoundingBox = elementGeom.BoundingBox
                        };
                        var memStream = new MemoryStream(0x4000);

                        if (geomType == XbimGeometryType.PolyhedronBinary)
                        {
                            using var bw = new BinaryWriter(memStream);
                            Engine.WriteTriangulation(bw, geom, mf.Precision,
                                thisDeflectionDistance, thisDeflectionAngle);
                        }
                        else
                        {
                            using (var tw = new StreamWriter(memStream))
                            {
                                Engine.WriteTriangulation(tw, geom, mf.Precision,
                                    thisDeflectionDistance, thisDeflectionAngle);
                            }
                        }
                        ((IXbimShapeGeometryData)shapeGeometry).ShapeData = memStream.ToArray();
                        if (shapeGeometry.ShapeData.Length > 0)
                        {
                            var shapeInstance = new XbimShapeInstance
                            {
                                IfcProductLabel = elementLabel,
                                ShapeGeometryLabel = 0, /* This gets Set to appropriate value a few lines below */
                                StyleLabel = openingAndProjectionOp.StyleId,
                                RepresentationType = XbimGeometryRepresentationType.OpeningsAndAdditionsIncluded,
                                RepresentationContext = openingAndProjectionOp.ContextId,
                                IfcTypeId = (short)typeId,
                                // Store result as local bbox + product transform (not world bbox + identity).
                                Transformation = openingAndProjectionOp.ProductTransform,
                                BoundingBox = elementGeom.BoundingBox
                            };

                            shapeInstance.ShapeGeometryLabel = txn.AddShapeGeometry(shapeGeometry);
                            txn.AddShapeInstance(shapeInstance, shapeInstance.ShapeGeometryLabel);
                        }
                    }
                    processed.TryAdd(elementLabel, 0);
                }
                catch (Exception e)
                {
                    LogWarning(e, _model.Instances[elementLabel],
                        "Contains openings but its basic geometry can not be built, {0}", e.Message);
                }
                //if (progDelegate != null) progDelegate(101, "FeatureElement, (#" + element.EntityLabel + " ended)");
            });
            contextHelper.PercentageParsed = localPercentageParsed;
            contextHelper.Tally = localTally;
            progDelegate?.Invoke(101, "WriteFeatureElements, (" + localTally + " written)");

            // return hash set for high efficiency of subsequent Contains() calls.
            return new HashSet<int>(processed.Keys);
        }

        private static void NormalizeShapeTransforms(IList<XbimShapeInstance> shapes, XbimMatrix3D inverseTransform)
        {
            foreach (var shape in shapes)
            {
                shape.Transformation = XbimMatrix3D.Multiply(shape.Transformation, inverseTransform);
            }
        }

        private XbimMatrix3D ApplyShapeDisplacement(GeometryReference shape, XbimMatrix3D transformation)
        {
            if (!shape.LocalShapeDisplacement.HasValue)
                return transformation;

            var translation = XbimMatrix3D.CreateTranslation(shape.LocalShapeDisplacement.Value);
            return XbimMatrix3D.Multiply(translation, transformation);
        }

        private void WriteProductShapes(XbimCreateContextHelper contextHelper, IEnumerable<IIfcProduct> products, IGeometryStoreInitialiser txn)
        {
            var localTally = contextHelper.Tally;
            var localPercentageParsed = contextHelper.PercentageParsed;

            // write any grids we have converted 
            // grids are written here, they are products (parallel loop  below) 
            // but they are not processed there because their representation is (likely) not body (IsBodyRepresentation())
            //
            foreach (var grid in Model.Instances.OfType<IIfcGrid>())
            {
                if (contextHelper.ShapeLookup.TryGetValue(grid.EntityLabel, out GeometryReference instance) &&
                    grid.Representation != null &&
                    grid.Representation.Representations.Count > 0)
                {
                    XbimMatrix3D placementTransform = XbimPlacementTree.GetTransform(grid, contextHelper.PlacementTree, Engine);
                    placementTransform = ApplyShapeDisplacement(instance, placementTransform);

                    // int context = 0;
                    var gRep = grid.Representation?.Representations?.FirstOrDefault();
                    var context = gRep.ContextOfItems;
                    var intContext = (context == null) ? 0 : context.EntityLabel;

                    WriteShapeInstanceToStore(instance.GeometryId, instance.StyleLabel, intContext, grid,
                        placementTransform, instance.BoundingBox,
                        XbimGeometryRepresentationType.OpeningsAndAdditionsIncluded, txn);
                }
            }

            Parallel.ForEach(products, contextHelper.ParallelOptions, product =>
            {
                using var _ = _logger.BeginScope("WriteProductShapes {entityLabel}", product.EntityLabel);
                // select representations that are in the required context
                // only want solid representations for this context, but rep type is optional so just filter identified 2d elements
                // we can only handle one representation in a context and this is in an implementers agreement
                if (product.Representation == null)
                    return;
                if (product.Representation.Representations == null)
                    return;

                // Write product representations of context
                if (product.Representation.Representations.Any(r => IsInContext(_contexts, r) && r.IsBodyRepresentation(BodyRepresentations)))
                {
                    WriteProductShape(contextHelper, product, true, txn);
                }
            }
            );
            contextHelper.Tally = localTally;
            contextHelper.PercentageParsed = localPercentageParsed;
        }

        private bool IsInContext(IfcRepresentationContextCollection contexts, IIfcRepresentation r)
        {
            if (!contexts.Any()) return true; //if we have no context take everything

            if (r.ContextOfItems == null)
            {
                if (contexts.Count == 1) // Malformed but assume everything is in the context when there is only single
                {
                    LogWarning(r, "Inferring default context for this representation");
                    return true;
                }
                LogWarning(r, "No Context found for this representation - skipping shape");
                return false;
            }
            // check for entity label to take advantage of keyed collection
            return contexts.Contains(r.ContextOfItems.EntityLabel);
        }


        /// <summary>
        /// Process the products shape and writes the instances of shape geometries to the Database
        /// </summary>
        /// <param name="contextHelper"></param>
        /// <param name="product">the product to write</param>
        /// <param name="includesOpenings"></param>
        /// <param name="txn"></param>
        /// <returns>IEnumerable of XbimShapeInstance that have been written</returns>
        private IEnumerable<XbimShapeInstance> WriteProductShape(XbimCreateContextHelper contextHelper, IIfcProduct product,
            bool includesOpenings, IGeometryStoreInitialiser txn)
        {
            if (CustomMeshingBehaviour != null)
            {
                double v1 = 0, v2 = 0; // v1 and v2 are ignored in this case
                var behaviour = CustomMeshingBehaviour(product.EntityLabel, product.ExpressType.TypeId, ref v1, ref v2);
                if (behaviour == MeshingBehaviourResult.Skip)
                    return Enumerable.Empty<XbimShapeInstance>();
            }

            if (product.Representation == null)
                return Enumerable.Empty<XbimShapeInstance>();
            if (product.Representation.Representations == null)
                return Enumerable.Empty<XbimShapeInstance>();

            var reps = product.Representation.Representations.Where(r => IsInContext(_contexts, r) && r.IsBodyRepresentation(BodyRepresentations));

            // logic to classify feature tagging
            var repType = includesOpenings
                ? XbimGeometryRepresentationType.OpeningsAndAdditionsIncluded
                : XbimGeometryRepresentationType.OpeningsAndAdditionsExcluded;

            if (product is IIfcFeatureElement)
            {
                //  might come in here from direct meshing or from meshing of remaining objects; either way mark as appropriate
                repType = XbimGeometryRepresentationType.OpeningsAndAdditionsOnly;
            }

            // transform setup
            var placementTransform = XbimPlacementTree.GetTransform(product, contextHelper.PlacementTree, Engine, _logger);

            // process the items and evaluate here
            return reps.SelectMany(r => WriteProductShapeRepresentationItems(contextHelper, product, txn, r, repType, placementTransform, r.Items)).ToList();
        }

        private List<XbimShapeInstance> WriteProductShapeRepresentationItems(XbimCreateContextHelper contextHelper, IIfcProduct product, IGeometryStoreInitialiser txn,
            IIfcRepresentation rep, XbimGeometryRepresentationType repType, XbimMatrix3D placementTransform, IItemSet<IIfcRepresentationItem> representationItems)
        {
            var shapesInstances = new List<XbimShapeInstance>();
            if (rep.ContextOfItems == null)
            {
                LogWarning(product, "Unable to write representation because no ContextOfItems was provided for representation {0}", rep.EntityLabel);
                return shapesInstances;
            }
            var contextId = rep.ContextOfItems.EntityLabel;
            //if we are processing opens but the rep identifier is reference we should not perform any booleans operatons, set flag to avoid
            if (repType == XbimGeometryRepresentationType.OpeningsAndAdditionsIncluded &&
                string.Compare(rep.RepresentationIdentifier, "reference", true) == 0)
            {
                repType = XbimGeometryRepresentationType.OpeningsAndAdditionsOnly;
            }
            ;
            foreach (var representationItem in representationItems)
            {
                if (representationItem is IIfcMappedItem theMap)
                {
                    var mapId = representationItem.EntityLabel;

                    // todo: we need to clarify the content of MapGeometryReferences
                    //
                    if (contextHelper.MapGeometryReferences.TryGetValue(mapId, out List<GeometryReference> mapGeomIds))
                    //if we have something to write                           
                    {
                        var mapTransform = contextHelper.MapTransforms[mapId];
                        foreach (var mappedGeometryReference in mapGeomIds)
                        {
                            var trans = XbimMatrix3D.Multiply(mapTransform, placementTransform);
                            trans = ApplyShapeDisplacement(mappedGeometryReference, trans);

                            shapesInstances.Add(
                                WriteShapeInstanceToStore(mappedGeometryReference.GeometryId, mappedGeometryReference.StyleLabel, contextId,
                                    product,
                                    trans,
                                    mappedGeometryReference.BoundingBox,
                                    repType, txn)
                                );

                            // do not include opening elements in the clusters (to determine the regions)
                            //
                            if (!(product is IIfcOpeningElement))
                            {
                                //transform the bounds
                                var transformedProductBounds = mappedGeometryReference.BoundingBox.Transform(trans);
                                contextHelper.Clusters[rep.ContextOfItems].Enqueue(
                                    new XbimBBoxClusterElement(mappedGeometryReference.GeometryId, transformedProductBounds)
                                    );
                            }
                        }
                    }
                    else
                    {
                        // maps might not be meshed if they were excluded by the custom meshing behaviour
                        //
                        if (contextHelper.MapTransforms.TryGetValue(mapId, out _))
                        {
                            var mapTransform = contextHelper.MapTransforms[mapId];
                            var trans = XbimMatrix3D.Multiply(mapTransform, placementTransform);
                            shapesInstances.AddRange(
                                WriteProductShapeRepresentationItems(contextHelper, product, txn, rep, repType, trans, theMap.MappingSource.MappedRepresentation.Items)
                                );
                        }
                    }
                }
                else //it is a direct reference to geometry shape
                {
                    if (contextHelper.ShapeLookup.TryGetValue(representationItem.EntityLabel, out GeometryReference instance))
                    {
                        var trans = ApplyShapeDisplacement(instance, placementTransform);

                        shapesInstances.Add(
                            WriteShapeInstanceToStore(instance.GeometryId, instance.StyleLabel, contextId, product,
                                trans, instance.BoundingBox /*productBounds*/,
                                repType, txn)
                            );
                        // do not include opening elements in the clusters (to determine the regions)
                        //
                        if (!(product is IIfcOpeningElement))
                        {
                            // transform the bounds
                            var transproductBounds = instance.BoundingBox.Transform(trans);
                            contextHelper.Clusters[rep.ContextOfItems].Enqueue(
                                new XbimBBoxClusterElement(instance.GeometryId,
                                    transproductBounds));
                        }
                    }
                }
            }
            return shapesInstances;
        }

        private void PrepareMapGeometryReferences(XbimCreateContextHelper contextHelper, ReportProgressDelegate progDelegate)
        {
            progDelegate?.Invoke(-1, "WriteMappedItems (" + contextHelper.MappedShapeIds.Count + " items)");
            Parallel.ForEach(contextHelper.MappedShapeIds, contextHelper.ParallelOptions, mapId =>
            {
                using var _ = _logger.BeginScope("PrepareMapGeometryReferences {entityLabel}", mapId);
                var entity = _model.Instances[mapId];
                if (!(entity is IIfcMappedItem map))
                {
                    LogError(_model.Instances[entity.EntityLabel], "Is an illegal entity in maps collection");
                    return;
                }
                var mapShapes = new List<GeometryReference>();
                foreach (var mapShape in map.MappingSource.MappedRepresentation.Items)
                {
                    //Check if we have already written this shape geometry, we should have so throw an exception if not
                    var mapShapeLabel = mapShape.EntityLabel;
                    if (contextHelper.ShapeLookup.TryGetValue(mapShapeLabel, out GeometryReference mapGeometryRef))
                    {
                        // try to get style for map first as that would override lower level style
                        if (GetStyleId(contextHelper, map.EntityLabel, out int style))
                            mapGeometryRef.StyleLabel = style;
                        // get actual shape style
                        else if (GetStyleId(contextHelper, mapShapeLabel, out style))
                            mapGeometryRef.StyleLabel = style;
                        mapShapes.Add(mapGeometryRef);
                    }

                    else if (!(mapShape is IIfcGeometricSet) && !(mapShape is IIfcMappedItem)) //ignore non solid geometry sets //it might be a map
                    {
                        LogWarning(_model.Instances[mapShape.EntityLabel], "Failed to find shape in map");
                    }
                }
                if (mapShapes.Any()) //if we have something to write
                {
                    contextHelper.MapGeometryReferences.TryAdd(map.EntityLabel, mapShapes);
                }
                var targetTransform = map.MappingTarget.ToMatrix3D();
                var sourceTransform = map.MappingSource.MappingOrigin.ToMatrix3D();
                contextHelper.MapTransforms.TryAdd(map.EntityLabel,
                    XbimMatrix3D.Multiply(targetTransform, sourceTransform));
            });
            progDelegate?.Invoke(101, "WriteMappedItems, (" + contextHelper.MappedShapeIds.Count + " written)");
        }

        private bool GetStyleId(XbimCreateContextHelper contextHelper, int shapeId, out int styleId)
        {
            if (contextHelper.SurfaceStyles.TryGetValue(shapeId, out styleId))
                return true;

            if (!(Model.Instances[shapeId] is IIfcBooleanResult item))
            {
                styleId = 0;
                return false;
            }

            var operands = new[] { item.FirstOperand, item.SecondOperand }.Where(o => o != null);
            var stack = new Stack<IIfcBooleanOperand>(operands);
            while (stack.Count != 0)
            {
                var o = stack.Pop();
                // use nested style definition if it is defined
                if (contextHelper.SurfaceStyles.TryGetValue(o.EntityLabel, out styleId))
                {
                    return true;
                }

                // check for nested booleans
                item = o as IIfcBooleanResult;
                if (item == null)
                    continue;

                // dig deeper
                if (item.FirstOperand != null)
                    stack.Push(item.FirstOperand);
                if (item.SecondOperand != null)
                    stack.Push(item.SecondOperand);
            }

            // no nested styling found
            styleId = 0;
            return false;
        }

        /// <summary>
        /// Defines the maximum number of threads to use in parallel operations  any value less then 1 is not used..
        /// </summary>
        public int MaxThreads { get; set; }


        private void WriteShapeGeometries(XbimCreateContextHelper contextHelper,
            ReportProgressDelegate progDelegate,
            IGeometryStoreInitialiser geometryStore,
            XbimGeometryType geomStorageType,
            Func<XbimTriangulatedMesh, int, 
            XbimTriangulatedMesh> postTessellationCallback = null,
            DynamicDeflectionSettings dynamicDeflectionSettings = null)
        {
            var localPercentageParsed = contextHelper.PercentageParsed;
            var localTally = contextHelper.Tally;
            // var dedupCount = 0;
            var xbimTessellator = new XbimTessellator(Model, geomStorageType, postTessellationCallback: postTessellationCallback);
            //var geomHash = new ConcurrentDictionary<RepresentationItemGeometricHashKey, int>();

            //var mapLookup = new ConcurrentDictionary<int, int>();
            progDelegate?.Invoke(-1, "WriteShapeGeometries (" + contextHelper.ProductShapeIds.Count + " shapes)");
            var precision = Model.ModelFactors.Precision;
            var deflection = Model.ModelFactors.DeflectionTolerance;
            var deflectionAngle = Model.ModelFactors.DeflectionAngle;
            //if we have any grids turn them in to geometry
            foreach (var grid in Model.Instances.OfType<IIfcGrid>())
            {
                using (var geomModel = Engine.CreateGrid(grid, _logger))
                {
                    if (geomModel != null && geomModel.IsValid)
                    {
                        var shapeGeom = Engine.CreateShapeGeometry(geomModel, precision, deflection, deflectionAngle, geomStorageType, _logger);
                        shapeGeom.IfcShapeLabel = grid.EntityLabel;

                        var refCounter = new GeometryReference
                        {
                            BoundingBox = (shapeGeom).BoundingBox,
                            GeometryId = geometryStore.AddShapeGeometry(shapeGeom),
                            // if shape had large coordinates these might be reduced. This represents the
                            // local displacement of the shape. It needs to be applied to shape (and bounding box) placement in the product.
                            LocalShapeDisplacement = shapeGeom.LocalShapeDisplacement
                        };
                        contextHelper.ShapeLookup.TryAdd(shapeGeom.IfcShapeLabel, refCounter);
                    }
                }
            }
            // TODO: Verify if this is obsolete
            // var geomCache = new ConcurrentDictionary<int, IXbimGeometryObject>();
            // Model.Tag = geomCache;
            ConcurrentDictionary<int, byte> processed = new ConcurrentDictionary<int, byte>();
            try
            {


                //   int c = 0;
                //contextHelper.ParallelOptions.MaxDegreeOfParallelism = 1;
                Parallel.ForEach(contextHelper.ProductShapeIds, contextHelper.ParallelOptions, (shapeId) =>
                {
                    using var _ = _logger.BeginScope("WriteShapeGeometry {entityLabel}", shapeId);
                    Stopwatch productMeshingTime = new Stopwatch();
                    productMeshingTime.Start();
                    // Console.WriteLine($"{c} - {shapeId}");
                    // Interlocked.Increment(ref c);
                    if (processed.TryGetValue(shapeId, out byte b))
                        return; //skip it

                    processed.TryAdd(shapeId, 0); //we are only going to try once
                    Interlocked.Increment(ref localTally);
                    IIfcGeometricRepresentationItem shape;
                    try
                    {
                        shape = (IIfcGeometricRepresentationItem)Model.Instances[shapeId];
                    }
                    catch (Exception ex)
                    {
                        var errmsg = string.Format("Error getting IIfcGeometricRepresentationItem for EntityLabel #{0}. Geometry Ignored.", shapeId);
                        LogError(errmsg, ex);
                        return;
                    }
                    if (shape == null)
                    {
                        var errmsg = string.Format("IIfcGeometricRepresentationItem for EntityLabel #{0} not found. Geometry Ignored.", shapeId);
                        LogError(errmsg);
                        return;
                    }
                    var shapeMetaData = new ShapeContext(shape, contextHelper);
                    // var isFeatureElementShape = contextHelper.FeatureElementShapeIds.Contains(shapeId);
                    // var isVoidedProductShape = contextHelper.VoidedShapeIds.Contains(shapeId);

                    // Console.WriteLine(shape.GetType().Name);
                    XbimShapeGeometry shapeGeom = null;
                    IXbimGeometryObject geomModel = null;
                    if (contextHelper.GenerateFullGeometry == false && ShouldTesselateShapeDirectly(shapeMetaData, xbimTessellator)) // if we can mesh the shape directly just do it
                    {
                        shapeGeom = xbimTessellator.Mesh(shape);
                    }
                    else //we need to create a geometry object
                    {
                        try
                        {
                            geomModel = Engine.Create(shape, _logger);
                        }
                        catch (XbimGeometryFaceSetTooLargeException fse)
                        {
                            int faceSetEntityLabel = (int)fse.Data["LargeFaceSetLabel"];
                            string faceSetEntityType = (string)fse.Data["LargeFaceSetType"];
                            _logger.LogWarning(fse, "Large Face Set #{0} {1} detected and handled as Mesh", faceSetEntityLabel, faceSetEntityType);

                            //just mesh the big shape as we have no idea what we shoudl have               
                            shapeGeom = xbimTessellator.Mesh((IIfcRepresentationItem)Model.Instances[faceSetEntityLabel]);
                        }
                        catch (XbimGeometryServiceException)
                        {
                            //this is a handled geoemtry excpetion where no shape geoemtry is returned,
                            //the issues will have been logged, carry on to the next one
                            _logger.LogWarning("Failed to build geometry for #{0}=({1})", shape.EntityLabel, shape.GetType().Name.ToUpper());

                        }
                        catch (XbimGeometryFactoryException)
                        {
                            //this is a handled geoemtry excpetion where no shape geoemtry is returned,
                            //the issues will have been logged, carry on to the next one
                            _logger.LogWarning("Failed to build geometry for #{0}=({1})", shape.EntityLabel, shape.GetType().Name.ToUpper());

                        }

                        if (geomModel != null && geomModel.IsValid)
                        {
                            if (dynamicDeflectionSettings != null)
                            {
                                var def = _dynamicDeflection.GetDeflection
                                    (shape, geomModel.BoundingBox, deflection, deflectionAngle, dynamicDeflectionSettings);

                                (deflection, deflectionAngle) = (def.Linear, def.Angular);
                            }
                            
                            shapeGeom = Engine.CreateShapeGeometry(geomModel, precision, deflection, deflectionAngle, geomStorageType, _logger);
                            if (shapeMetaData.IsFeatureElementShape)
                            {
                                if (geomModel is IXbimGeometryObjectSet geomSet)
                                {
                                    var solidSet = Engine.CreateSolidSet();
                                    solidSet.Add(geomSet);
                                    contextHelper.CachedGeometries.TryAdd(shapeId, solidSet);
                                }
                                //we need for boolean operations later, add the polyhedron if the face is planar
                                else contextHelper.CachedGeometries.TryAdd(shapeId, geomModel);
                            }
                            else if (shapeMetaData.IsVoidedProductShape)
                                contextHelper.CachedGeometries.TryAdd(shapeId, geomModel);
                        }
                    }

                    if (shapeGeom == null || shapeGeom.ShapeData == null || shapeGeom.ShapeData.Length == 0)
                        LogDebug(shape, "Is an empty shape");
                    else if (shapeGeom.BoundingBox.SizeX >= 1e100)   // Short cut for Infinite BBox
                        LogWarning(shape, "Is an invalid shape");
                    else
                    {
                        shapeGeom.IfcShapeLabel = shapeId;
                        var reference = new GeometryReference
                        {
                            BoundingBox = shapeGeom.BoundingBox,
                            GeometryId = geometryStore.AddShapeGeometry(shapeGeom),
                            // if shape had large coordinates these might be reduced. This represents the
                            // local displacement of the shape. It needs to be applied to shape (and bounding box) placement in the product.
                            // This is often the case for already triangulated geometry from infrastructure tools like Bentley.
                            // Large coordinates stored as floats loose numerical precision which is visible as distorted
                            // geometry when visualised.
                            LocalShapeDisplacement = shapeGeom.LocalShapeDisplacement
                        };
                        GetStyleId(contextHelper, shapeGeom.IfcShapeLabel, out int styleLabel);
                        reference.StyleLabel = styleLabel;
                        contextHelper.ShapeLookup.TryAdd(shapeGeom.IfcShapeLabel, reference);
                        if (contextHelper.CachedGeometries.ContainsKey(shapeGeom.IfcShapeLabel))
                        {
                            //keep a record of the IFC label and database record mapping
                            contextHelper.GeometryShapeLookup.TryAdd(shapeGeom.ShapeLabel, shapeGeom.IfcShapeLabel);
                        }

                        //   shapeGeometries.Add(shapeGeom);
                    }
                    if (geomModel != null && geomModel.IsValid && !shapeMetaData.IsFeatureElementShape && !shapeMetaData.IsVoidedProductShape)
                    {
                        // TODO: Why don't we dispose of the engine for Voids / subtractions? 
                        geomModel.Dispose();
                    }
                    if (progDelegate != null)
                    {
                        var newPercentage = Convert.ToInt32((double)localTally / contextHelper.Total * 100.0);
                        if (newPercentage > localPercentageParsed)
                        {
                            Interlocked.Exchange(ref localPercentageParsed, newPercentage);
                            progDelegate(localPercentageParsed, "Creating Geometry");
                        }
                    }
                    if (productMeshingTime.ElapsedMilliseconds > 20000)
                    {
                        LogWarning(shape, "Long meshing time of shape geometry: {0} ms.", productMeshingTime.ElapsedMilliseconds);
                        Debug.WriteLine($"-\t{productMeshingTime.ElapsedMilliseconds,5}\tms {shape.GetType()}: #{shape.EntityLabel}");
                    }
                    //  Interlocked.Decrement(ref c);
                    //  Console.WriteLine($"->{c} - {shapeId}");
                }
            );

            }
            catch (AggregateException e)
            {
                foreach (var ex in e.InnerExceptions)
                {
                    LogError("Processing failure", ex);
                }
                throw new XbimException("Processing halted due to model error, see logs", e);
            }
            contextHelper.PercentageParsed = localPercentageParsed;
            contextHelper.Tally = localTally;
            Debug.Assert(contextHelper.ProductShapeIds.Count == processed.Count);
            progDelegate?.Invoke(101, "WriteShapeGeometries, (" + localTally + " written)");
        }

        private bool ShouldTesselateShapeDirectly(ShapeContext shapeMeta, XbimTessellator xbimTessellator)
        {
            return !shapeMeta.IsFeatureElementShape && !shapeMeta.IsVoidedProductShape && xbimTessellator.CanMesh(shapeMeta.Shape);
        }

        //private IXbimGeometryObject CallWithTimeout(IIfcGeometricRepresentationItem shape, ILogger logger, int booleanTimeOutMilliSeconds)
        //{
        //    Thread threadToKill = null;
        //    Func<IXbimGeometryObject> wrappedAction = () =>
        //    {
        //        threadToKill = Thread.CurrentThread;
        //        try
        //        {
        //            return Engine.Create(shape, logger);
        //        }
        //        catch (ThreadAbortException)
        //        {
        //            _logger.LogWarning("Thread aborted due to timeout");
        //            Thread.ResetAbort();// cancel hard aborting, lets to finish it nicely.
        //            return null;
        //        }

        //    };

        //    IAsyncResult result = wrappedAction.BeginInvoke(null, null);
        //    if (result.AsyncWaitHandle.WaitOne(booleanTimeOutMilliSeconds))
        //    {
        //        var res = wrappedAction.EndInvoke(result);
        //        result.AsyncWaitHandle.Close();
        //        return res;
        //    }
        //    else
        //    {
        //        threadToKill?.Abort();
        //        throw new TimeoutException();
        //    }
        //}
        //private IXbimGeometryObjectSet CutWithTimeOut(IXbimGeometryObjectSet elementGeom, IXbimSolidSet cutGeometries, double precision, int booleanTimeOutMilliSeconds)
        //{
        //    Thread threadToKill = null;
        //    Func<IXbimGeometryObjectSet> wrappedAction = () =>
        //    {
        //        try
        //        {
        //            threadToKill = Thread.CurrentThread;
        //            return elementGeom.Cut(cutGeometries, precision);
        //        }
        //        catch (ThreadAbortException)
        //        {
        //            _logger.LogWarning("Thread aborted due to timeout");
        //            Thread.ResetAbort();// cancel hard aborting, lets to finish it nicely.
        //            return null;
        //        }
        //    };

        //    IAsyncResult result = wrappedAction.BeginInvoke(null, null);
        //    if (result.AsyncWaitHandle.WaitOne(booleanTimeOutMilliSeconds))
        //    {
        //        var res = wrappedAction.EndInvoke(result);
        //        result.AsyncWaitHandle.Close();
        //        return res;
        //    }
        //    else
        //    {
        //        threadToKill?.Abort();
        //        throw new TimeoutException();
        //    }
        //}

        private int WriteRegionsToStore(IIfcRepresentationContext context, IEnumerable<XbimBBoxClusterElement> elementsToCluster, IGeometryStoreInitialiser txn, XbimMatrix3D WorldCoordinateSystem, int nextRegionNumber)
        {
            //set up a world to partition the model
            var metre = _model.ModelFactors.OneMetre;

            var regions = new XbimRegionCollection();
            // the XbimDBSCAN method adopted for clustering produces clusters of contiguous elements.
            // if the maximum size is a problem they could then be split using other algorithms that divide spaces equally
            //
            var v = XbimDbscan.GetClusters(elementsToCluster, 5 * metre); // .OrderByDescending(x => x.GeometryIds.Count);

            regions.AddRange(v.Select(item => new XbimRegion("Region " + nextRegionNumber++, item.Bound, item.GeometryIds.Count, WorldCoordinateSystem)));
            regions.ContextLabel = context.EntityLabel;
            txn.AddRegions(regions);
            return nextRegionNumber;
        }

        // todo: is xbimShapeInstance the right place for the context id? should it be in the shape instead? 
        // I undestand there's an implementor agreement on the number of contexts, but we know they are not as strict as in the past.
        //

        /// <summary>
        /// Writes the geometry as a string into the database
        /// </summary>
        /// <returns></returns>
        private XbimShapeInstance WriteShapeInstanceToStore(int shapeLabel, int styleLabel, int ctxtId,
            IIfcProduct product, XbimMatrix3D placementTransform, XbimRect3D bounds,
            XbimGeometryRepresentationType repType, IGeometryStoreInitialiser txn)
        {
            var shapeInstance = new XbimShapeInstance
            {
                IfcProductLabel = product.EntityLabel,
                ShapeGeometryLabel = shapeLabel,
                StyleLabel = styleLabel,
                RepresentationType = repType,
                RepresentationContext = ctxtId,
                IfcTypeId = _model.Metadata.ExpressTypeId(product),
                Transformation = placementTransform,
                BoundingBox = bounds
            };

            try
            {
                txn.AddShapeInstance(shapeInstance, shapeLabel);

            }
            catch (Exception e)
            {
                LogError(e, _model.Instances[product.EntityLabel], "Failed to create geometry, {0}", e.Message);
            }


            return shapeInstance;
        }


        /// <summary>
        /// Returns an enumerable of all XbimShape Instances in the model in this context, retrieveAllData will ensure that
        /// bounding box and transformation data are also retrieved
        /// </summary>
        /// <returns></returns>
        public IEnumerable<XbimShapeInstance> ShapeInstances()
        {
            using (var reader = _model.GeometryStore.BeginRead())
            {
                foreach (var shapeInstance in reader.ShapeInstances)
                {
                    yield return shapeInstance;
                }
            }
        }

        /// <summary>
        /// Returns the list of ShapeGeometries in the model in this context.
        /// </summary>
        /// <returns></returns>
        public IEnumerable<XbimShapeGeometry> ShapeGeometries()
        {

            using (var reader = _model.GeometryStore.BeginRead())
            {
                foreach (var shapeGeometry in reader.ShapeGeometries)
                {
                    yield return shapeGeometry;
                }
            }
        }

        /// <summary>
        /// Returns a single <see cref="XbimShapeGeometry"/> matching the provided label
        /// </summary>
        /// <param name="shapeGeometryLabel"></param>
        /// <returns></returns>
        public XbimShapeGeometry ShapeGeometry(int shapeGeometryLabel)
        {
            using (var reader = _model.GeometryStore.BeginRead())
            {
                return reader.ShapeGeometry(shapeGeometryLabel);
            }
        }

        /// <summary>
        /// Returns a single <see cref="XbimShapeGeometry"/> matching the provided ShapeInstance's label
        /// </summary>
        /// <param name="shapeInstance"></param>
        /// <returns></returns>
        public XbimShapeGeometry ShapeGeometry(XbimShapeInstance shapeInstance)
        {
            return ShapeGeometry(shapeInstance.ShapeGeometryLabel);
        }

        /// <summary>
        /// Returns the list of regions in the context
        /// </summary>
        /// <returns></returns>
        public IEnumerable<XbimRegion> GetRegions()
        {
            var contextIds = _contexts.Select(c => c.EntityLabel).ToList();
            using (var reader = _model.GeometryStore.BeginRead())
            {
                foreach (var regions in reader.ContextRegions)
                {
                    if (contextIds.Contains(regions.ContextLabel))
                    {
                        foreach (var region in regions)
                        {
                            yield return region;
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Get the region with the greates population
        /// </summary>
        /// <returns></returns>
        public XbimRegion GetLargestRegion()
        {
            var regions = new XbimRegionCollection();
            foreach (var region in GetRegions())
            {
                regions.Add(region);
            }
            return regions.MostPopulated();
        }


        /// <summary>
        /// Returns all instances of the specified shape geometry
        /// </summary>
        /// <param name="geometry"></param>
        /// <param name="ignoreFeatures">if true any instances of this geometry that are openings or projects are ignored</param>
        /// <returns></returns>
        public IEnumerable<XbimShapeInstance> ShapeInstancesOf(XbimShapeGeometry geometry, bool ignoreFeatures = false)
        {
            using (var reader = _model.GeometryStore.BeginRead())
            {
                foreach (var context in _contexts)
                {
                    foreach (var shapeInstance in reader.ShapeInstancesOfGeometry(geometry.ShapeLabel))
                    {
                        if (!MatchesShapeRequirements(shapeInstance, context, ignoreFeatures))
                            continue;
                        yield return shapeInstance;
                    }
                }
            }
        }

        private bool MatchesShapeRequirements(IXbimShapeInstanceData shapeInstance, IIfcRepresentationContext context, bool ignoreFeatures)
        {
            return context.EntityLabel == shapeInstance.RepresentationContext && // all must belong to relevant RepresentationContext
                (
                    (typeof(IIfcFeatureElement).IsAssignableFrom(_model.Metadata.GetType(shapeInstance.IfcTypeId)) && // is feature
                        shapeInstance.RepresentationType == (byte)XbimGeometryRepresentationType.OpeningsAndAdditionsOnly) // then look for feature shape
                    ||
                    // normal items
                    (
                        (ignoreFeatures && shapeInstance.RepresentationType == (byte)XbimGeometryRepresentationType.OpeningsAndAdditionsExcluded)
                        ||
                        shapeInstance.RepresentationType == (byte)XbimGeometryRepresentationType.OpeningsAndAdditionsIncluded
                    )
                );
        }

        /// <summary>
        /// Gets the list of <see cref="XbimShapeInstance"/> matching the label
        /// </summary>
        /// <param name="geometryLabel"></param>
        /// <param name="ignoreFeatures"></param>
        /// <returns></returns>
        public IEnumerable<XbimShapeInstance> ShapeInstancesOf(int geometryLabel, bool ignoreFeatures = false)
        {
            using (var reader = _model.GeometryStore.BeginRead())
            {
                foreach (var context in _contexts)
                {
                    foreach (var shapeInstance in reader.ShapeInstancesOfGeometry(geometryLabel))
                    {
                        if (!MatchesShapeRequirements(shapeInstance, context, ignoreFeatures))
                            continue;
                        yield return shapeInstance;
                    }
                }
            }
        }

        /// <summary>
        /// Returns the shape instances of the specified product in this context
        /// </summary>
        /// <param name="product"></param>
        /// <returns></returns>
        public IEnumerable<XbimShapeInstance> ShapeInstancesOf(IIfcProduct product)
        {
            using (var reader = _model.GeometryStore.BeginRead())
            {
                foreach (var context in _contexts)
                {
                    foreach (var shapeInstance in reader.ShapeInstancesOfEntity(product))
                    {
                        if (context.EntityLabel == shapeInstance.RepresentationContext)
                        {
                            yield return shapeInstance;
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Returns a triangulated mesh geometry fopr the specified shape
        /// </summary>
        /// <returns></returns>
        public IXbimMeshGeometry3D ShapeGeometryMeshOf(int shapeGeometryLabel)
        {
            var sg = ShapeGeometry(shapeGeometryLabel);
            var mg = new XbimMeshGeometry3D();
            mg.Read(sg.ShapeData);
            return mg;
        }

        /// <summary>
        /// Returns a triangulated mesh geometry fopr the specified shape geometry
        /// </summary>
        /// <returns></returns>
        public IXbimMeshGeometry3D ShapeGeometryMeshOf(XbimShapeGeometry shapeGeometry)
        {
            var mg = new XbimMeshGeometry3D();
            mg.Read(shapeGeometry.ShapeData);
            return mg;
        }

        /// <summary>
        /// Returns a triangulated mesh geometry fopr the specified shape instance, all transformations are applied
        /// </summary>
        /// <returns></returns>
        public IXbimMeshGeometry3D ShapeGeometryMeshOf(XbimShapeInstance shapeInstance)
        {
            var sg = ShapeGeometry(shapeInstance.ShapeGeometryLabel);
            var mg = new XbimMeshGeometry3D();
            mg.Add(sg.ShapeData, shapeInstance.IfcTypeId, shapeInstance.IfcProductLabel,
                shapeInstance.InstanceLabel, shapeInstance.Transformation, (short)_model.UserDefinedId);
            return mg;
        }

        private class ShapeContext
        {
            public ShapeContext(IIfcGeometricRepresentationItem shape, XbimCreateContextHelper contextHelper)
            {
                IsVoidedProductShape = contextHelper.VoidedShapeIds.Contains(shape.EntityLabel);
                IsFeatureElementShape = contextHelper.FeatureElementShapeIds.Contains(shape.EntityLabel);
                Shape = shape;
            }

            public IIfcGeometricRepresentationItem Shape { get; }
            public bool IsVoidedProductShape { get; }
            public bool IsFeatureElementShape { get; }
        }
    }
}