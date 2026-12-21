using Rhino;
using Rhino.Geometry;
using Rhino.Geometry.Collections;
using System;
using System.Collections.Generic;
using System.Linq;
using Xbim.Common;
using Xbim.Common.Step21;
using Xbim.Ifc;
using Xbim.Ifc4.GeometricConstraintResource;
using Xbim.Ifc4.GeometricModelResource;
using Xbim.Ifc4.GeometryResource;
using Xbim.Ifc4.Interfaces;
using Xbim.Ifc4.Kernel;
using Xbim.Ifc4.MaterialResource;
using Xbim.Ifc4.MeasureResource;
using Xbim.Ifc4.PresentationAppearanceResource;
using Xbim.Ifc4.PresentationOrganizationResource;
using Xbim.Ifc4.ProductExtension;
using Xbim.Ifc4.ProfileResource;
using Xbim.Ifc4.PropertyResource;
using Xbim.Ifc4.UtilityResource;
using Xbim.Ifc4.RepresentationResource;
using Xbim.Ifc4.SharedBldgElements;
using Xbim.Ifc4.StructuralElementsDomain;
using Xbim.Ifc4.TopologyResource;
using Xbim.IO;

namespace QTO_Tool
{
    class IFCMethods
    {
        public static IfcStore CreateandInitIFCModel(string projectName)
        {
            var editor = new XbimEditorCredentials
            {
                ApplicationDevelopersName = "Digital Charcoal",
                ApplicationFullName = "QTO_TOOL",
                ApplicationIdentifier = "QTO",
                ApplicationVersion = "1.0",
                EditorsFamilyName = "N/A",
                EditorsGivenName = "N/A",
                EditorsOrganisationName = "Digital Charcoal"
            };

            // one export = one uniqueness scope for the deterministic GlobalIds
            usedDeterministicGlobalIds.Clear();

            var model = IfcStore.Create(editor, XbimSchemaVersion.Ifc4, XbimStoreType.InMemoryModel);

            using (ITransaction transaction = model.BeginTransaction("Initialise Model"))
            {
                IfcProject project = model.Instances.New<IfcProject>();
                project.Initialize(ProjectUnits.SIUnitsUK);
                project.Name = projectName;
                transaction.Commit();
            }

            return model;
        }

        public static IfcBuilding CreateBuilding(IfcStore model, string name)
        {
            using (var txn = model.BeginTransaction("Create Building"))
            {
                // Project -> Site -> Building is the spatial decomposition most
                // IFC viewers and model checkers expect.
                var site = model.Instances.New<IfcSite>();
                site.Name = "Site";
                site.CompositionType = IfcElementCompositionEnum.ELEMENT;
                site.ObjectPlacement = IFCMethods.CreateLocalPlacement(model, Plane.WorldXY);

                var building = model.Instances.New<IfcBuilding>();
                building.Name = name;
                building.CompositionType = IfcElementCompositionEnum.ELEMENT;

                IfcLocalPlacement buildingPlacement = IFCMethods.CreateLocalPlacement(model, Plane.WorldXY);
                buildingPlacement.PlacementRelTo = site.ObjectPlacement;
                building.ObjectPlacement = buildingPlacement;

                //get the project there should only be one and it should exist
                var project = model.Instances.OfType<IfcProject>().FirstOrDefault();
                project?.AddSite(site);
                site.AddBuilding(building);
                txn.Commit();

                return building;
            }
        }

        /// <summary>
        /// Creates one IfcBuildingStorey per floor defined in the elevation input and,
        /// when needed, a single fallback storey for elements whose floor bucket has no
        /// matching elevation entry (including the "-" bucket used when no elevations
        /// were defined). Returns a lookup from every floor bucket name in use to the
        /// storey that should contain its elements.
        /// </summary>
        public static Dictionary<string, IfcBuildingStorey> CreateBuildingStoreys(IfcStore model, IfcBuilding building,
            Dictionary<double, string> floorElevations, IEnumerable<string> floorNamesInUse)
        {
            Dictionary<string, IfcBuildingStorey> storeysByFloorName = new Dictionary<string, IfcBuildingStorey>();

            using (var txn = model.BeginTransaction("Create Building Storeys"))
            {
                double unitFactor = IFCMethods.GetModelUnitToMillimeterFactor();

                // Elevations are dictionary keys and therefore unique, but floor names
                // are not; a name shared by several elevations gets one storey placed
                // at the lowest of those elevations.
                foreach (var floorGroup in floorElevations
                    .GroupBy(entry => entry.Value)
                    .OrderBy(group => group.Min(entry => entry.Key)))
                {
                    double elevationInModelUnits = floorGroup.Min(entry => entry.Key);

                    storeysByFloorName[floorGroup.Key] = IFCMethods.CreateStorey(model, building,
                        floorGroup.Key, elevationInModelUnits * unitFactor);
                }

                IfcBuildingStorey fallbackStorey = null;

                foreach (string floorName in floorNamesInUse)
                {
                    if (storeysByFloorName.ContainsKey(floorName))
                    {
                        continue;
                    }

                    if (fallbackStorey == null)
                    {
                        fallbackStorey = IFCMethods.CreateStorey(model, building, "Unassigned", 0.0);
                    }

                    storeysByFloorName[floorName] = fallbackStorey;
                }

                txn.Commit();
            }

            return storeysByFloorName;
        }

        private static IfcBuildingStorey CreateStorey(IfcStore model, IfcBuilding building, string name, double elevationInMillimeters)
        {
            var storey = model.Instances.New<IfcBuildingStorey>();
            storey.Name = name;
            storey.CompositionType = IfcElementCompositionEnum.ELEMENT;
            storey.Elevation = new IfcLengthMeasure(elevationInMillimeters);

            // The storey placement carries the elevation. Element geometry is written
            // in absolute world coordinates and element placements are not chained to
            // the storey, so this does not shift any geometry.
            Plane storeyPlane = Plane.WorldXY;
            storeyPlane.Origin = new Point3d(0, 0, elevationInMillimeters);

            IfcLocalPlacement storeyPlacement = IFCMethods.CreateLocalPlacement(model, storeyPlane);
            storeyPlacement.PlacementRelTo = building.ObjectPlacement;
            storey.ObjectPlacement = storeyPlacement;

            building.AddToSpatialDecomposition(storey);

            return storey;
        }

        public static void CreateAndAddIFCElement(IfcStore model, Dictionary<string, IfcBuildingStorey> storeysByFloorName, object templates)
        {
            // Every concrete container (AllWalls, AllBeams, ...) derives from
            // AllTemplates and buckets its templates by floor name, so a single
            // loop covers all element types; ToBuildingElementIfc dispatches on
            // the concrete template type.
            if (!(templates is AllTemplates templateContainer))
            {
                throw new ArgumentException("Expected an AllTemplates-derived container.", nameof(templates));
            }

            foreach (KeyValuePair<string, List<object>> entry in templateContainer.allTemplates)
            {
                IfcBuildingStorey storey;
                if (!storeysByFloorName.TryGetValue(entry.Key, out storey))
                {
                    throw new InvalidOperationException("No building storey was created for floor \"" + entry.Key + "\".");
                }

                foreach (object template in entry.Value)
                {
                    //begin a transaction
                    using (var txn = model.BeginTransaction("Add IFC Element"))
                    {
                        List<IfcBuildingElement> buildingElements = IFCMethods.ToBuildingElementIfc(model, template);

                        if (buildingElements.Count == 0)
                        {
                            // Unknown template type: leave the transaction uncommitted
                            // so it rolls back instead of writing an orphan material.
                            continue;
                        }

                        storey.AddElement(buildingElements[0]);

                        txn.Commit();
                    }
                }
            }
        }

        public static List<IfcBuildingElement> ToBuildingElementIfc(IfcStore model, object template)
        {
            IfcRelAssociatesMaterial ifcRelAssociatesMaterial = IFCMethods.CreateIfcRelAssociatesMaterial(model, "Concrete", "Undefined");

            List<IfcBuildingElement> buildingElements = IFCMethods.CreateBuildingElements(model, template, ifcRelAssociatesMaterial);

            return buildingElements;
        }

        /// <summary>
        /// Elements the running export skipped because Rhino could not mesh
        /// their geometry. Cleared by the export click handler before the run
        /// and shown to the user afterwards.
        /// </summary>
        public static readonly List<string> SkippedMeshElements = new List<string>();

        /// <summary>
        /// Meshes a template's Brep for the IFC body. Mesh.CreateFromBrep
        /// returns null when meshing fails, and appending null throws - which
        /// used to abort the whole export for one marginal solid. Returns null
        /// so the caller can skip that one element; the skip is logged with
        /// the element's identity and collected in SkippedMeshElements.
        /// </summary>
        private static Mesh MeshForIfcBody(Brep geometry, string elementType, string nameAbb, string id, string layerName)
        {
            Mesh[] meshParts = geometry == null
                ? null
                : Mesh.CreateFromBrep(geometry, MeshingParameters.QualityRenderMesh);

            Mesh mesh = null;

            if (meshParts != null && meshParts.Length > 0)
            {
                mesh = new Mesh();
                mesh.Append(meshParts);
            }

            if (mesh == null || mesh.Faces.Count == 0)
            {
                string description = elementType + " " + nameAbb + " (" + id + ") on layer '" + layerName + "'";

                SkippedMeshElements.Add(description);

                Logger.Warn("IFC export: could not mesh " + description + "; the element was skipped.");

                return null;
            }

            return mesh;
        }

        public static List<IfcBuildingElement> CreateBuildingElements(IfcStore model, object template, IfcRelAssociatesMaterial relAssociatesMaterial)
        {
            List<IfcBuildingElement> buildingElements = new List<IfcBuildingElement>();

            List<IfcCartesianPoint> ifcVertices = new List<IfcCartesianPoint>();

            Plane insertPlane = Plane.WorldXY;

            Mesh meshGeometry = new Mesh();

            MeshFaceList faces;

            MeshVertexList vertices;

            IfcShapeRepresentation shape;

            IfcFaceBasedSurfaceModel faceBasedSurfaceModel;

            if (template.GetType() == typeof(QTO_Tool.WallTemplate))
            {
                meshGeometry = MeshForIfcBody(((WallTemplate)template).geometry, "Wall",
                    ((WallTemplate)template).nameAbb, ((WallTemplate)template).id, ((WallTemplate)template).layerName);

                if (meshGeometry == null)
                {
                    return buildingElements;
                }

                faces = meshGeometry.Faces;
                vertices = meshGeometry.Vertices;

                ifcVertices = IFCMethods.VerticesToIfcCartesianPoints(model, vertices);

                faceBasedSurfaceModel = IFCMethods.CreateIfcFaceBasedSurfaceModel(model, faces, ifcVertices, ((WallTemplate)template).color);

                shape = IFCMethods.CreateIfcShapeRepresentation(model, "Body", ((WallTemplate)template).layerName);
                shape.Items.Add(faceBasedSurfaceModel);

                IfcWall ifcWall = IFCMethods.CreateWall(model, (WallTemplate)template, shape, insertPlane);
                relAssociatesMaterial.RelatedObjects.Add(ifcWall);
                buildingElements.Add(ifcWall);
            }
            else if (template.GetType() == typeof(QTO_Tool.BeamTemplate))
            {
                meshGeometry = MeshForIfcBody(((BeamTemplate)template).geometry, "Beam",
                    ((BeamTemplate)template).nameAbb, ((BeamTemplate)template).id, ((BeamTemplate)template).layerName);

                if (meshGeometry == null)
                {
                    return buildingElements;
                }

                faces = meshGeometry.Faces;
                vertices = meshGeometry.Vertices;

                ifcVertices = IFCMethods.VerticesToIfcCartesianPoints(model, vertices);

                faceBasedSurfaceModel = IFCMethods.CreateIfcFaceBasedSurfaceModel(model, faces, ifcVertices, ((BeamTemplate)template).color);

                shape = IFCMethods.CreateIfcShapeRepresentation(model, "Body", ((BeamTemplate)template).layerName);
                shape.Items.Add(faceBasedSurfaceModel);

                IfcBeam ifcBeam = IFCMethods.CreateBeam(model, (BeamTemplate)template, shape, insertPlane);
                relAssociatesMaterial.RelatedObjects.Add(ifcBeam);
                buildingElements.Add(ifcBeam);
            }
            else if (template.GetType() == typeof(QTO_Tool.ColumnTemplate))
            {
                meshGeometry = MeshForIfcBody(((ColumnTemplate)template).geometry, "Column",
                    ((ColumnTemplate)template).nameAbb, ((ColumnTemplate)template).id, ((ColumnTemplate)template).layerName);

                if (meshGeometry == null)
                {
                    return buildingElements;
                }

                faces = meshGeometry.Faces;
                vertices = meshGeometry.Vertices;

                ifcVertices = IFCMethods.VerticesToIfcCartesianPoints(model, vertices);

                faceBasedSurfaceModel = IFCMethods.CreateIfcFaceBasedSurfaceModel(model, faces, ifcVertices, ((ColumnTemplate)template).color);

                shape = IFCMethods.CreateIfcShapeRepresentation(model, "Body", ((ColumnTemplate)template).layerName);
                shape.Items.Add(faceBasedSurfaceModel);

                IfcColumn column = IFCMethods.CreateColumn(model, (ColumnTemplate)template, shape, insertPlane);
                relAssociatesMaterial.RelatedObjects.Add(column);
                buildingElements.Add(column);
            }
            else if (template.GetType() == typeof(QTO_Tool.FootingTemplate))
            {
                meshGeometry = MeshForIfcBody(((FootingTemplate)template).geometry, "Footing",
                    ((FootingTemplate)template).nameAbb, ((FootingTemplate)template).id, ((FootingTemplate)template).layerName);

                if (meshGeometry == null)
                {
                    return buildingElements;
                }

                faces = meshGeometry.Faces;
                vertices = meshGeometry.Vertices;

                ifcVertices = IFCMethods.VerticesToIfcCartesianPoints(model, vertices);

                faceBasedSurfaceModel = IFCMethods.CreateIfcFaceBasedSurfaceModel(model, faces, ifcVertices, ((FootingTemplate)template).color);

                shape = IFCMethods.CreateIfcShapeRepresentation(model, "Body", ((FootingTemplate)template).layerName);
                shape.Items.Add(faceBasedSurfaceModel);

                IfcFooting footing = IFCMethods.CreateFooting(model, (FootingTemplate)template, shape, insertPlane);
                relAssociatesMaterial.RelatedObjects.Add(footing);
                buildingElements.Add(footing);
            }
            else if (template.GetType() == typeof(QTO_Tool.ContinuousFootingTemplate))
            {
                meshGeometry = MeshForIfcBody(((ContinuousFootingTemplate)template).geometry, "Continuous footing",
                    ((ContinuousFootingTemplate)template).nameAbb, ((ContinuousFootingTemplate)template).id, ((ContinuousFootingTemplate)template).layerName);

                if (meshGeometry == null)
                {
                    return buildingElements;
                }

                faces = meshGeometry.Faces;
                vertices = meshGeometry.Vertices;

                ifcVertices = IFCMethods.VerticesToIfcCartesianPoints(model, vertices);

                faceBasedSurfaceModel = IFCMethods.CreateIfcFaceBasedSurfaceModel(model, faces, ifcVertices, ((ContinuousFootingTemplate)template).color);

                shape = IFCMethods.CreateIfcShapeRepresentation(model, "Body", ((ContinuousFootingTemplate)template).layerName);
                shape.Items.Add(faceBasedSurfaceModel);

                IfcFooting continuousFooting = IFCMethods.CreateContinuousFooting(model, (ContinuousFootingTemplate)template, shape, insertPlane);
                relAssociatesMaterial.RelatedObjects.Add(continuousFooting);
                buildingElements.Add(continuousFooting);
            }
            else if (template.GetType() == typeof(QTO_Tool.CurbTemplate))
            {
                meshGeometry = MeshForIfcBody(((CurbTemplate)template).geometry, "Curb",
                    ((CurbTemplate)template).nameAbb, ((CurbTemplate)template).id, ((CurbTemplate)template).layerName);

                if (meshGeometry == null)
                {
                    return buildingElements;
                }

                faces = meshGeometry.Faces;
                vertices = meshGeometry.Vertices;

                ifcVertices = IFCMethods.VerticesToIfcCartesianPoints(model, vertices);

                faceBasedSurfaceModel = IFCMethods.CreateIfcFaceBasedSurfaceModel(model, faces, ifcVertices, ((CurbTemplate)template).color);

                shape = IFCMethods.CreateIfcShapeRepresentation(model, "Body", ((CurbTemplate)template).layerName);
                shape.Items.Add(faceBasedSurfaceModel);

                var curb = IFCMethods.CreateCurb(model, (CurbTemplate)template, shape, insertPlane);
                relAssociatesMaterial.RelatedObjects.Add(curb);
                buildingElements.Add(curb);
            }
            else if (template.GetType() == typeof(QTO_Tool.SlabTemplate))
            {
                meshGeometry = MeshForIfcBody(((SlabTemplate)template).geometry, "Slab",
                    ((SlabTemplate)template).nameAbb, ((SlabTemplate)template).id, ((SlabTemplate)template).layerName);

                if (meshGeometry == null)
                {
                    return buildingElements;
                }

                faces = meshGeometry.Faces;
                vertices = meshGeometry.Vertices;

                ifcVertices = IFCMethods.VerticesToIfcCartesianPoints(model, vertices);

                faceBasedSurfaceModel = IFCMethods.CreateIfcFaceBasedSurfaceModel(model, faces, ifcVertices, ((SlabTemplate)template).color);

                shape = IFCMethods.CreateIfcShapeRepresentation(model, "Body", ((SlabTemplate)template).layerName);
                shape.Items.Add(faceBasedSurfaceModel);

                var slab = IFCMethods.CreateSlab(model, (SlabTemplate)template, shape, insertPlane);
                relAssociatesMaterial.RelatedObjects.Add(slab);
                buildingElements.Add(slab);
            }
            else if (template.GetType() == typeof(QTO_Tool.StyrofoamTemplate))
            {
                meshGeometry = MeshForIfcBody(((StyrofoamTemplate)template).geometry, "Styrofoam",
                    ((StyrofoamTemplate)template).nameAbb, ((StyrofoamTemplate)template).id, ((StyrofoamTemplate)template).layerName);

                if (meshGeometry == null)
                {
                    return buildingElements;
                }

                faces = meshGeometry.Faces;
                vertices = meshGeometry.Vertices;

                ifcVertices = IFCMethods.VerticesToIfcCartesianPoints(model, vertices);

                faceBasedSurfaceModel = IFCMethods.CreateIfcFaceBasedSurfaceModel(model, faces, ifcVertices, ((StyrofoamTemplate)template).color);

                shape = IFCMethods.CreateIfcShapeRepresentation(model, "Body", ((StyrofoamTemplate)template).layerName);
                shape.Items.Add(faceBasedSurfaceModel);

                var styrofoam = IFCMethods.CreateStyrofoam(model, (StyrofoamTemplate)template, shape, insertPlane);
                relAssociatesMaterial.RelatedObjects.Add(styrofoam);
                buildingElements.Add(styrofoam);
            }
            else if (template.GetType() == typeof(QTO_Tool.StairTemplate))
            {
                meshGeometry = MeshForIfcBody(((StairTemplate)template).geometry, "Stair",
                    ((StairTemplate)template).nameAbb, ((StairTemplate)template).id, ((StairTemplate)template).layerName);

                if (meshGeometry == null)
                {
                    return buildingElements;
                }

                faces = meshGeometry.Faces;
                vertices = meshGeometry.Vertices;

                ifcVertices = IFCMethods.VerticesToIfcCartesianPoints(model, vertices);

                faceBasedSurfaceModel = IFCMethods.CreateIfcFaceBasedSurfaceModel(model, faces, ifcVertices, ((StairTemplate)template).color);

                shape = IFCMethods.CreateIfcShapeRepresentation(model, "Body", ((StairTemplate)template).layerName);
                shape.Items.Add(faceBasedSurfaceModel);

                var styrofoam = IFCMethods.CreateStair(model, (StairTemplate)template, shape, insertPlane);
                relAssociatesMaterial.RelatedObjects.Add(styrofoam);
                buildingElements.Add(styrofoam);
            }

            return buildingElements;
        }

        /// <summary>Derive the element's IfcGlobalId from its stable Rhino identity.
        ///
        /// xBIM mints a RANDOM GlobalId per element per export, so every re-export
        /// re-identified every element and broke any 4D task or issue link built
        /// against the previous file. The standard IFC base64 compression used here
        /// is byte-for-byte what ifcopenshell's guid.compress() produces, so other
        /// tools can address the same element without sharing a line of code.
        ///
        /// The identity is the QTO_STABLE_ID user string when present, because the
        /// checkup re-mints every object id it rebuilds - obj.Id alone is only stable
        /// within one checkup generation. The stamp is written at the first checkup
        /// with the FILE id and preserved by later checkups. Objects
        /// without a stamp (added after the checkup, or a failed stamp) fall back to
        /// their object id.
        ///
        /// A stable id that another element of this export already used (copy-paste
        /// duplicates the user string; the checkup's duplicate pass can miss locked
        /// or hidden holders) must never become a duplicate GlobalId - that is
        /// schema-invalid - so the second holder falls back to its object id, loudly.
        ///
        /// Never throws. An unusable id leaves xBIM's random one - no worse than the
        /// previous behaviour - and says so in the log rather than silently.</summary>
        private static readonly HashSet<string> usedDeterministicGlobalIds = new HashSet<string>(StringComparer.Ordinal);

        private static void SetDeterministicGlobalId(IfcRoot element, Dictionary<string, string> attributeUserStrings, string rhinoObjectId)
        {
            if (element == null)
                return;

            try
            {
                Guid id = Guid.Empty;

                string stamped;
                bool usedStamp = attributeUserStrings != null &&
                    attributeUserStrings.TryGetValue(Methods.StableIdKey, out stamped) &&
                    Guid.TryParse(stamped, out id) && id != Guid.Empty;

                if (!usedStamp && (!Guid.TryParse(rhinoObjectId, out id) || id == Guid.Empty))
                {
                    Logger.Warn("IFC: '" + rhinoObjectId + "' is not a usable Rhino object id - keeping the generated GlobalId.");
                    return;
                }

                string candidate = IfcGloballyUniqueId.ConvertToBase64(id);

                if (!usedDeterministicGlobalIds.Add(candidate))
                {
                    Guid fallback;
                    if (usedStamp && Guid.TryParse(rhinoObjectId, out fallback) && fallback != Guid.Empty && fallback != id)
                    {
                        string second = IfcGloballyUniqueId.ConvertToBase64(fallback);

                        if (usedDeterministicGlobalIds.Add(second))
                        {
                            Logger.Warn("IFC: stable id '" + id + "' is already used by another element of this export;" +
                                " element " + rhinoObjectId + " was exported under its object id instead." +
                                " Re-run Start Checkup to repair the duplicated stamps.");
                            element.GlobalId = second;
                            return;
                        }
                    }

                    Logger.Warn("IFC: id '" + id + "' is already used by another element of this export and no unique" +
                        " fallback exists - keeping the generated GlobalId for element '" + rhinoObjectId + "'.");
                    return;
                }

                element.GlobalId = candidate;
            }
            catch (Exception ex)
            {
                Logger.Warn("IFC: could not derive a stable GlobalId from '" + rhinoObjectId + "' - " + ex.Message);
            }
        }

        /// <summary>State the units the QTO property VALUES are actually in.
        ///
        /// They are not the units the IFC header declares, and that is not a schema
        /// violation: IfcReal carries no unit, so "GROSS VOLUME = 203.57" makes no
        /// unit claim at all. It also gives a reader no way to learn the number is
        /// cubic yards - which it is on every ft/in model
        /// (Methods.SetVolumeConversionFactor, SetAreaConversionFactor,
        /// SetLengthConversionFactor). Baking the unit into the property NAME was
        /// rejected: the name would then differ between an imperial and a metric
        /// project and break any consumer matching on names. The units get their own
        /// set instead, per element so it survives federation and re-export.</summary>
        private static void AttachQtoUnitsPropertySet(IfcStore model, IfcObjectDefinition element)
        {
            string modelUnit = "";
            try
            {
                if (RunQTO.doc != null && RunQTO.doc.IsAvailable)
                    modelUnit = RunQTO.doc.GetUnitSystemName(true, true, true, true) ?? "";
            }
            catch (Exception ex)
            {
                Logger.Warn("IFC: could not read the model unit system for the QTO Units pset - " + ex.Message);
            }

            bool imperial = modelUnit == "ft" || modelUnit == "in";
            string volumeUnit = imperial ? "CY" : (modelUnit.Length > 0 ? modelUnit + "3" : "model");
            string areaUnit = modelUnit == "in" ? "ft2" : (modelUnit.Length > 0 ? modelUnit + "2" : "model");
            string lengthUnit = modelUnit == "in" ? "ft" : (modelUnit.Length > 0 ? modelUnit : "model");

            model.Instances.New<IfcRelDefinesByProperties>(rel =>
            {
                rel.RelatedObjects.Add(element);

                rel.RelatingPropertyDefinition = model.Instances.New<IfcPropertySet>(pset =>
                {
                    pset.Name = "QTO Units";

                    pset.HasProperties.AddRange(new[] {
                        model.Instances.New<IfcPropertySingleValue>(p =>
                        {
                            p.Name = "VOLUME";
                            p.NominalValue = new IfcText(volumeUnit);
                        }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                        {
                            p.Name = "AREA";
                            p.NominalValue = new IfcText(areaUnit);
                        }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                        {
                            p.Name = "LENGTH";
                            p.NominalValue = new IfcText(lengthUnit);
                        })
                    });
                });
            });
        }

        private static void AttachQtoAttributesPropertySet(IfcStore model, IfcObjectDefinition element, Dictionary<string, string> attributeUserStrings)
        {
            if (attributeUserStrings == null || attributeUserStrings.Count == 0)
                return;

            model.Instances.New<IfcRelDefinesByProperties>(rel =>
            {
                rel.RelatedObjects.Add(element);

                rel.RelatingPropertyDefinition = model.Instances.New<IfcPropertySet>(pset =>
                {
                    pset.Name = "QTO Attributes";

                    int unnamedIndex = 0;
                    foreach (var kvp in attributeUserStrings.OrderBy(x => x.Key, StringComparer.Ordinal))
                    {
                        string propName = string.IsNullOrWhiteSpace(kvp.Key)
                            ? "EmptyKey_" + (++unnamedIndex).ToString()
                            : kvp.Key;

                        pset.HasProperties.Add(model.Instances.New<IfcPropertySingleValue>(p =>
                        {
                            p.Name = propName;
                            p.NominalValue = new IfcText(kvp.Value ?? "");
                        }));
                    }
                });
            });
        }

        private static IfcWall CreateWall(IfcStore model, WallTemplate wallTemplate, IfcShapeRepresentation shape, Plane insertPlane)
        {
            var wall = model.Instances.New<IfcWall>();
            wall.Name = wallTemplate.nameAbb;
            SetDeterministicGlobalId(wall, wallTemplate.AttributeUserStrings, wallTemplate.id);

            //set a few basic properties
            model.Instances.New<IfcRelDefinesByProperties>(rel =>
            {
                rel.RelatedObjects.Add(wall);

                rel.RelatingPropertyDefinition = model.Instances.New<IfcPropertySet>(pset =>
                {
                    pset.Name = "QTO Properties";

                    pset.HasProperties.AddRange(new[] {
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "NAME ABB.";
                        p.NominalValue = new IfcText(wall.Name);
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "FLOOR";
                        p.NominalValue = new IfcText(wallTemplate.floor);
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "GROSS VOLUME";
                        p.NominalValue = new IfcReal(Math.Round(wallTemplate.grossVolume, 2));
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "NET VOLUME";
                        p.NominalValue = new IfcReal(Math.Round(wallTemplate.netVolume, 2));
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "OPENING AREA";
                        p.NominalValue = new IfcReal(Math.Round(wallTemplate.openingArea, 2));
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "TOP AREA";
                        p.NominalValue = new IfcReal(Math.Round(wallTemplate.topArea, 2));
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "END AREA";
                        p.NominalValue = new IfcReal(Math.Round(wallTemplate.endArea, 2));
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "SIDE-1";
                        p.NominalValue = new IfcReal(Math.Round(wallTemplate.sideArea_1, 2));
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "SIDE-2";
                        p.NominalValue = new IfcReal(Math.Round(wallTemplate.sideArea_2, 2));
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "LENGTH";
                        p.NominalValue = new IfcReal(Math.Round(wallTemplate.length, 2));
                    })
                    });
                });
            });

            AttachQtoAttributesPropertySet(model, wall, wallTemplate.AttributeUserStrings);

            AttachQtoUnitsPropertySet(model, wall);

            wall.PredefinedType = IfcWallTypeEnum.STANDARD;

            IFCMethods.ApplyRepresentationAndPlacement(model, wall, shape, insertPlane);

            return wall;
        }

        private static IfcBeam CreateBeam(IfcStore model, BeamTemplate beamTemplate, IfcShapeRepresentation shape, Plane insertPlane)
        {
            var beam = model.Instances.New<IfcBeam>();
            beam.Name = beamTemplate.nameAbb;
            SetDeterministicGlobalId(beam, beamTemplate.AttributeUserStrings, beamTemplate.id);

            //set a few basic properties
            model.Instances.New<IfcRelDefinesByProperties>(rel =>
            {
                rel.RelatedObjects.Add(beam);

                rel.RelatingPropertyDefinition = model.Instances.New<IfcPropertySet>(pset =>
                {
                    pset.Name = "QTO Properties";

                    pset.HasProperties.AddRange(new[] {
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "NAME ABB.";
                        p.NominalValue = new IfcText(beam.Name);
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "FLOOR";
                        p.NominalValue = new IfcText(beamTemplate.floor);
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "GROSS VOLUME";
                        p.NominalValue = new IfcReal(Math.Round(beamTemplate.grossVolume, 2));
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "NET VOLUME";
                        p.NominalValue = new IfcReal(Math.Round(beamTemplate.netVolume, 2));
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "OPENING AREA";
                        p.NominalValue = new IfcReal(Math.Round(beamTemplate.openingArea, 2));
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "BOTTOM AREA";
                        p.NominalValue = new IfcReal(Math.Round(beamTemplate.bottomArea, 2));
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "END AREA";
                        p.NominalValue = new IfcReal(Math.Round(beamTemplate.endArea, 2));
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "SIDE-1";
                        p.NominalValue = new IfcReal(Math.Round(beamTemplate.sideArea_1, 2));
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "SIDE-2";
                        p.NominalValue = new IfcReal(Math.Round(beamTemplate.sideArea_2, 2));
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "LENGTH";
                        p.NominalValue = new IfcReal(Math.Round(beamTemplate.length, 2));
                    })
                    });
                });
            });

            AttachQtoAttributesPropertySet(model, beam, beamTemplate.AttributeUserStrings);

            AttachQtoUnitsPropertySet(model, beam);

            beam.PredefinedType = IfcBeamTypeEnum.BEAM;

            IFCMethods.ApplyRepresentationAndPlacement(model, beam, shape, insertPlane);

            return beam;
        }

        private static IfcColumn CreateColumn(IfcStore model, ColumnTemplate columnTemplate, IfcShapeRepresentation shape, Plane insertPlane)
        {
            var column = model.Instances.New<IfcColumn>();
            column.Name = columnTemplate.nameAbb;
            SetDeterministicGlobalId(column, columnTemplate.AttributeUserStrings, columnTemplate.id);

            //set a few basic properties
            model.Instances.New<IfcRelDefinesByProperties>(rel =>
            {
                rel.RelatedObjects.Add(column);

                rel.RelatingPropertyDefinition = model.Instances.New<IfcPropertySet>(pset =>
                {
                    pset.Name = "QTO Properties";

                    pset.HasProperties.AddRange(new[] {
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "NAME ABB.";
                        p.NominalValue = new IfcText(column.Name);
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "FLOOR";
                        p.NominalValue = new IfcText(columnTemplate.floor);
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "GROSS VOLUME";
                        p.NominalValue = new IfcReal(Math.Round(columnTemplate.volume, 2));
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "SIDE AREA";
                        p.NominalValue = new IfcReal(Math.Round(columnTemplate.sideArea, 2));
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "HEIGHT";
                        p.NominalValue = new IfcReal(Math.Round(columnTemplate.height, 2));
                    })
                    });
                });
            });

            AttachQtoAttributesPropertySet(model, column, columnTemplate.AttributeUserStrings);

            AttachQtoUnitsPropertySet(model, column);

            column.PredefinedType = IfcColumnTypeEnum.COLUMN;

            IFCMethods.ApplyRepresentationAndPlacement(model, column, shape, insertPlane);

            return column;
        }

        private static IfcWall CreateCurb(IfcStore model, CurbTemplate curbTemplate, IfcShapeRepresentation shape, Plane insertPlane)
        {
            var curb = model.Instances.New<IfcWall>();
            curb.Name = curbTemplate.nameAbb;
            SetDeterministicGlobalId(curb, curbTemplate.AttributeUserStrings, curbTemplate.id);

            //set a few basic properties
            model.Instances.New<IfcRelDefinesByProperties>(rel =>
            {
                rel.RelatedObjects.Add(curb);

                rel.RelatingPropertyDefinition = model.Instances.New<IfcPropertySet>(pset =>
                {
                    pset.Name = "QTO Properties";

                    pset.HasProperties.AddRange(new[] {
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "NAME ABB.";
                        p.NominalValue = new IfcText(curb.Name);
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "FLOOR";
                        p.NominalValue = new IfcText(curbTemplate.floor);
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "GROSS VOLUME";
                        p.NominalValue = new IfcReal(Math.Round(curbTemplate.grossVolume, 2));
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "NET VOLUME";
                        p.NominalValue = new IfcReal(Math.Round(curbTemplate.netVolume, 2));
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "OPENING AREA";
                        p.NominalValue = new IfcReal(Math.Round(curbTemplate.openingArea, 2));
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "TOP AREA";
                        p.NominalValue = new IfcReal(Math.Round(curbTemplate.topArea, 2));
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "END AREA";
                        p.NominalValue = new IfcReal(Math.Round(curbTemplate.endArea, 2));
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "SIDE-1";
                        p.NominalValue = new IfcReal(Math.Round(curbTemplate.sideArea_1, 2));
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "SIDE-2";
                        p.NominalValue = new IfcReal(Math.Round(curbTemplate.sideArea_2, 2));
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "LENGTH";
                        p.NominalValue = new IfcReal(Math.Round(curbTemplate.length, 2));
                    })
                    });
                });
            });

            AttachQtoAttributesPropertySet(model, curb, curbTemplate.AttributeUserStrings);

            AttachQtoUnitsPropertySet(model, curb);

            curb.PredefinedType = IfcWallTypeEnum.STANDARD;

            IFCMethods.ApplyRepresentationAndPlacement(model, curb, shape, insertPlane);

            return curb;
        }

        private static IfcFooting CreateFooting(IfcStore model, FootingTemplate footingTemplate, IfcShapeRepresentation shape, Plane insertPlane)
        {
            var footing = model.Instances.New<IfcFooting>();
            footing.Name = footingTemplate.nameAbb;
            SetDeterministicGlobalId(footing, footingTemplate.AttributeUserStrings, footingTemplate.id);

            //set a few basic properties
            model.Instances.New<IfcRelDefinesByProperties>(rel =>
            {
                rel.RelatedObjects.Add(footing);

                rel.RelatingPropertyDefinition = model.Instances.New<IfcPropertySet>(pset =>
                {
                    pset.Name = "QTO Properties";

                    pset.HasProperties.AddRange(new[] {
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "NAME ABB.";
                        p.NominalValue = new IfcText(footing.Name);
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "FLOOR";
                        p.NominalValue = new IfcText(footingTemplate.floor);
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "GROSS VOLUME";
                        p.NominalValue = new IfcReal(Math.Round(footingTemplate.volume, 2));
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "TOP AREA";
                        p.NominalValue = new IfcReal(Math.Round(footingTemplate.topArea, 2));
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "BOTTOM AREA";
                        p.NominalValue = new IfcReal(Math.Round(footingTemplate.bottomArea, 2));
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "SIDE AREA";
                        p.NominalValue = new IfcReal(Math.Round(footingTemplate.sideArea, 2));
                    })
                    });
                });
            });

            AttachQtoAttributesPropertySet(model, footing, footingTemplate.AttributeUserStrings);

            AttachQtoUnitsPropertySet(model, footing);

            footing.PredefinedType = IfcFootingTypeEnum.PAD_FOOTING;

            IFCMethods.ApplyRepresentationAndPlacement(model, footing, shape, insertPlane);

            return footing;
        }

        private static IfcFooting CreateContinuousFooting(IfcStore model, ContinuousFootingTemplate continuousFootingTemplate, IfcShapeRepresentation shape, Plane insertPlane)
        {
            var continuousFooting = model.Instances.New<IfcFooting>();
            continuousFooting.Name = continuousFootingTemplate.nameAbb;
            SetDeterministicGlobalId(continuousFooting, continuousFootingTemplate.AttributeUserStrings, continuousFootingTemplate.id);

            //set a few basic properties
            model.Instances.New<IfcRelDefinesByProperties>(rel =>
            {
                rel.RelatedObjects.Add(continuousFooting);

                rel.RelatingPropertyDefinition = model.Instances.New<IfcPropertySet>(pset =>
                {
                    pset.Name = "QTO Properties";

                    pset.HasProperties.AddRange(new[] {
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "NAME ABB.";
                        p.NominalValue = new IfcText(continuousFooting.Name);
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "FLOOR";
                        p.NominalValue = new IfcText(continuousFootingTemplate.floor);
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "GROSS VOLUME";
                        p.NominalValue = new IfcReal(Math.Round(continuousFootingTemplate.grossVolume, 2));
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "NET VOLUME";
                        p.NominalValue = new IfcReal(Math.Round(continuousFootingTemplate.netVolume, 2));
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "OPENING AREA";
                        p.NominalValue = new IfcReal(Math.Round(continuousFootingTemplate.openingArea, 2));
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "TOP AREA";
                        p.NominalValue = new IfcReal(Math.Round(continuousFootingTemplate.topArea, 2));
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "BOTTOM AREA";
                        p.NominalValue = new IfcReal(Math.Round(continuousFootingTemplate.bottomArea, 2));
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "END AREA";
                        p.NominalValue = new IfcReal(Math.Round(continuousFootingTemplate.endArea, 2));
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "SIDE-1";
                        p.NominalValue = new IfcReal(Math.Round(continuousFootingTemplate.sideArea_1, 2));
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "SIDE-2";
                        p.NominalValue = new IfcReal(Math.Round(continuousFootingTemplate.sideArea_2, 2));
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "LENGTH";
                        p.NominalValue = new IfcReal(Math.Round(continuousFootingTemplate.length, 2));
                    })
                    });
                });
            });

            AttachQtoAttributesPropertySet(model, continuousFooting, continuousFootingTemplate.AttributeUserStrings);

            AttachQtoUnitsPropertySet(model, continuousFooting);

            continuousFooting.PredefinedType = IfcFootingTypeEnum.STRIP_FOOTING;

            IFCMethods.ApplyRepresentationAndPlacement(model, continuousFooting, shape, insertPlane);

            return continuousFooting;
        }

        private static IfcSlab CreateSlab(IfcStore model, SlabTemplate slabTemplate, IfcShapeRepresentation shape, Plane insertPlane)
        {
            var slab = model.Instances.New<IfcSlab>();
            slab.Name = slabTemplate.nameAbb;
            SetDeterministicGlobalId(slab, slabTemplate.AttributeUserStrings, slabTemplate.id);

            //set a few basic properties
            model.Instances.New<IfcRelDefinesByProperties>(rel =>
            {
                rel.RelatedObjects.Add(slab);

                rel.RelatingPropertyDefinition = model.Instances.New<IfcPropertySet>(pset =>
                {
                    pset.Name = "QTO Properties";

                    pset.HasProperties.AddRange(new[] {
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "NAME ABB.";
                        p.NominalValue = new IfcText(slab.Name);
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "FLOOR";
                        p.NominalValue = new IfcText(slabTemplate.floor);
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "GROSS VOLUME";
                        p.NominalValue = new IfcReal(Math.Round(slabTemplate.grossVolume, 2));
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "NET VOLUME";
                        p.NominalValue = new IfcReal(Math.Round(slabTemplate.netVolume, 2));
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "TOP AREA";
                        p.NominalValue = new IfcReal(Math.Round(slabTemplate.topArea, 2));
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "BOTTOM AREA";
                        p.NominalValue = new IfcReal(Math.Round(slabTemplate.bottomArea, 2));
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "EDGE AREA";
                        p.NominalValue = new IfcReal(Math.Round(slabTemplate.edgeArea, 2));
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "PERIMETER";
                        p.NominalValue = new IfcReal(Math.Round(slabTemplate.perimeter, 2));
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "OPENING PERIMETER";
                        p.NominalValue = new IfcReal(Math.Round(slabTemplate.openingPerimeter, 2));
                    })
                    });
                });
            });

            AttachQtoAttributesPropertySet(model, slab, slabTemplate.AttributeUserStrings);

            AttachQtoUnitsPropertySet(model, slab);

            slab.PredefinedType = IfcSlabTypeEnum.FLOOR;

            IFCMethods.ApplyRepresentationAndPlacement(model, slab, shape, insertPlane);

            return slab;
        }

        private static IfcSlab CreateStyrofoam(IfcStore model, StyrofoamTemplate styrofoamTemplate, IfcShapeRepresentation shape, Plane insertPlane)
        {
            var styrofoam = model.Instances.New<IfcSlab>();
            styrofoam.Name = styrofoamTemplate.nameAbb;
            SetDeterministicGlobalId(styrofoam, styrofoamTemplate.AttributeUserStrings, styrofoamTemplate.id);

            //set a few basic properties
            model.Instances.New<IfcRelDefinesByProperties>(rel =>
            {
                rel.RelatedObjects.Add(styrofoam);

                rel.RelatingPropertyDefinition = model.Instances.New<IfcPropertySet>(pset =>
                {
                    pset.Name = "QTO Properties";

                    pset.HasProperties.AddRange(new[] {
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "NAME ABB.";
                        p.NominalValue = new IfcText(styrofoam.Name);
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "FLOOR";
                        p.NominalValue = new IfcText(styrofoamTemplate.floor);
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "GROSS VOLUME";
                        p.NominalValue = new IfcNumericMeasure(styrofoamTemplate.volume);
                    })
                    });
                });
            });

            AttachQtoAttributesPropertySet(model, styrofoam, styrofoamTemplate.AttributeUserStrings);

            AttachQtoUnitsPropertySet(model, styrofoam);

            styrofoam.PredefinedType = IfcSlabTypeEnum.NOTDEFINED;

            IFCMethods.ApplyRepresentationAndPlacement(model, styrofoam, shape, insertPlane);

            return styrofoam;
        }

        private static IfcStair CreateStair(IfcStore model, StairTemplate stairTemplate, IfcShapeRepresentation shape, Plane insertPlane)
        {
            var stair = model.Instances.New<IfcStair>();
            stair.Name = stairTemplate.nameAbb;
            SetDeterministicGlobalId(stair, stairTemplate.AttributeUserStrings, stairTemplate.id);

            //set a few basic properties
            model.Instances.New<IfcRelDefinesByProperties>(rel =>
            {
                rel.RelatedObjects.Add(stair);

                rel.RelatingPropertyDefinition = model.Instances.New<IfcPropertySet>(pset =>
                {
                    pset.Name = "QTO Properties";

                    pset.HasProperties.AddRange(new[] {
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "NAME ABB.";
                        p.NominalValue = new IfcText(stair.Name);
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "FLOOR";
                        p.NominalValue = new IfcText(stairTemplate.floor);
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "GROSS VOLUME";
                        p.NominalValue = new IfcNumericMeasure(stairTemplate.volume);
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "BOTTOM AREA";
                        p.NominalValue = new IfcNumericMeasure(stairTemplate.bottomArea);
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "SIDE AREA";
                        p.NominalValue = new IfcNumericMeasure(stairTemplate.sideArea);
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "TREAD AREA";
                        p.NominalValue = new IfcNumericMeasure(stairTemplate.treadArea);
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "RISER AREA";
                        p.NominalValue = new IfcNumericMeasure(stairTemplate.riserArea);
                    }),
                        model.Instances.New<IfcPropertySingleValue>(p =>
                    {
                        p.Name = "TREAD COUNT";
                        p.NominalValue = new IfcInteger(stairTemplate.treadCount);
                    })
                    });
                });
            });

            AttachQtoAttributesPropertySet(model, stair, stairTemplate.AttributeUserStrings);

            AttachQtoUnitsPropertySet(model, stair);

            stair.PredefinedType = IfcStairTypeEnum.NOTDEFINED;

            IFCMethods.ApplyRepresentationAndPlacement(model, stair, shape, insertPlane);

            return stair;
        }

        /// <summary>
        /// Scale factor from the active document's unit system to millimeters.
        /// The IFC model is initialized with SI units and a millimeter length
        /// unit, so all exported coordinates and elevations must use it.
        /// </summary>
        public static double GetModelUnitToMillimeterFactor()
        {
            return RhinoMath.UnitScale(RunQTO.doc.ModelUnitSystem, UnitSystem.Millimeters);
        }

        public static List<IfcCartesianPoint> VerticesToIfcCartesianPoints(IfcStore model, MeshVertexList vertices)
        {
            List<IfcCartesianPoint> ifcCartesianPoints = new List<IfcCartesianPoint>();

            double unitFactor = IFCMethods.GetModelUnitToMillimeterFactor();

            foreach (var vertex in vertices)
            {
                IfcCartesianPoint currentVertex = model.Instances.New<IfcCartesianPoint>();

                currentVertex.SetXYZ(vertex.X * unitFactor, vertex.Y * unitFactor, vertex.Z * unitFactor);

                ifcCartesianPoints.Add(currentVertex);
            }

            return ifcCartesianPoints;
        }

        //public static List<IfcCartesianPoint> PointsToIfcCartesianPoints(IfcStore model, List<Point3d> points, bool closeShape)
        //{
        //    List<IfcCartesianPoint> ifcCartesianPoints = new List<IfcCartesianPoint>();

        //    foreach (var point in points)
        //    {
        //        IfcCartesianPoint currentVertex = model.Instances.New<IfcCartesianPoint>();
        //        currentVertex.SetXYZ(point.X, point.Y, point.Z);
        //        ifcCartesianPoints.Add(currentVertex);
        //    }

        //    if (closeShape)
        //    {
        //        IfcCartesianPoint currentVertex = model.Instances.New<IfcCartesianPoint>();
        //        currentVertex.SetXYZ(points[0].X, points[0].Y, points[0].Z);
        //        ifcCartesianPoints.Add(currentVertex);
        //    }

        //    return ifcCartesianPoints;
        //}

        public static IfcFaceBasedSurfaceModel CreateIfcFaceBasedSurfaceModel(IfcStore model, MeshFaceList faces, List<IfcCartesianPoint> ifcVertices,
            System.Drawing.Color _representaionColour)
        {
            IfcConnectedFaceSet faceSet = model.Instances.New<IfcConnectedFaceSet>();

            foreach (MeshFace meshFace in faces)
            {
                List<IfcCartesianPoint> points = new List<IfcCartesianPoint>
                {
                    ifcVertices[meshFace.A], ifcVertices[meshFace.B], ifcVertices[meshFace.C]
                };
                if (meshFace.C != meshFace.D)
                {
                    points.Add(ifcVertices[meshFace.D]);
                }

                var polyLoop = model.Instances.New<IfcPolyLoop>();
                polyLoop.Polygon.AddRange(points);
                var bound = model.Instances.New<IfcFaceOuterBound>();
                bound.Bound = polyLoop;
                var face = model.Instances.New<IfcFace>();
                face.Bounds.Add(bound);

                faceSet.CfsFaces.Add(face);
            }

            var faceBasedSurfaceModel = model.Instances.New<IfcFaceBasedSurfaceModel>();
            faceBasedSurfaceModel.FbsmFaces.Add(faceSet);

            var representationColor = model.Instances.New<IfcColourRgb>();
            representationColor.Red = (_representaionColour.R / 255.0);
            representationColor.Green = (_representaionColour.G / 255.0);
            representationColor.Blue = (_representaionColour.B / 255.0);

            var newStyleRendering = model.Instances.New<IfcSurfaceStyleRendering>();
            newStyleRendering.SurfaceColour = representationColor;

            var newSurfaceStyle = model.Instances.New<IfcSurfaceStyle>();
            newSurfaceStyle.Styles.Add(newStyleRendering);

            var newStyleAssignment = model.Instances.New<IfcPresentationStyleAssignment>();
            newStyleAssignment.Styles.Add(newSurfaceStyle);

            var newStyledItem = model.Instances.New<IfcStyledItem>();
            newStyledItem.Item = faceBasedSurfaceModel;
            newStyledItem.Styles.Add(newStyleAssignment);

            return faceBasedSurfaceModel;
        }

        public static IfcShapeRepresentation CreateIfcShapeRepresentation(IfcStore model, string representationType, string layerName)
        {
            var shape = model.Instances.New<IfcShapeRepresentation>();
            var modelContext = model.Instances.OfType<IfcGeometricRepresentationContext>().FirstOrDefault();
            shape.ContextOfItems = modelContext;
            shape.RepresentationType = representationType;
            shape.RepresentationIdentifier = representationType;

            // IfcPresentationLayerAssignment is required for CAD presentation in IfcWall or IfcWallStandardCase
            var ifcPresentationLayerAssignment = model.Instances.New<IfcPresentationLayerAssignment>();
            ifcPresentationLayerAssignment.Name = layerName;
            ifcPresentationLayerAssignment.AssignedItems.Add(shape);

            return shape;
        }

        public static IfcRelAssociatesMaterial CreateIfcRelAssociatesMaterial(IfcStore model, string name, string grade)
        {
            var material = model.Instances.New<IfcMaterial>();
            material.Category = name;
            material.Name = grade;
            IfcRelAssociatesMaterial ifcRelAssociatesMaterial = model.Instances.New<IfcRelAssociatesMaterial>();
            ifcRelAssociatesMaterial.RelatingMaterial = material;

            return ifcRelAssociatesMaterial;
        }

        private static void ApplyRepresentationAndPlacement(IfcStore model, IfcBuildingElement element, IfcShapeRepresentation shape, Plane insertPlane)
        {
            IfcProductDefinitionShape representation = model.Instances.New<IfcProductDefinitionShape>();
            representation.Representations.Add(shape);
            element.Representation = representation;

            IfcLocalPlacement localPlacement = IFCMethods.CreateLocalPlacement(model, insertPlane);
            element.ObjectPlacement = localPlacement;
        }

        private static IfcLocalPlacement CreateLocalPlacement(IfcStore model, Plane insertPlane)
        {
            var localPlacement = model.Instances.New<IfcLocalPlacement>();
            var ax3D = model.Instances.New<IfcAxis2Placement3D>();

            var location = model.Instances.New<IfcCartesianPoint>();
            location.SetXYZ(insertPlane.OriginX, insertPlane.OriginY, insertPlane.OriginZ);
            ax3D.Location = location;

            ax3D.RefDirection = model.Instances.New<IfcDirection>();
            ax3D.RefDirection.SetXYZ(insertPlane.XAxis.X, insertPlane.XAxis.Y, insertPlane.XAxis.Z);
            ax3D.Axis = model.Instances.New<IfcDirection>();
            ax3D.Axis.SetXYZ(insertPlane.ZAxis.X, insertPlane.ZAxis.Y, insertPlane.ZAxis.Z);
            localPlacement.RelativePlacement = ax3D;

            return localPlacement;
        }
    }
}
