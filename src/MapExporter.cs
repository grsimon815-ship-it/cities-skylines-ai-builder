using System;
using System.Collections.Generic;
using ColossalFramework;
using UnityEngine;

namespace AIBuilder
{
    /// <summary>
    /// Exports terrain heightmap, water, existing roads/buildings, and available prefabs for the selected area.
    /// </summary>
    public static class MapExporter
    {
        public static JsonObject ExportCurrentArea()
        {
            SelectedAreaData sel = AreaSelectTool.CurrentSelection;
            float minX, maxX, minZ, maxZ;
            bool hasExplicitSelection = sel.HasSelection;

            if (hasExplicitSelection)
            {
                AreaSelectTool.AnalyzeSelection(sel);
                minX = sel.MinX;
                maxX = sel.MaxX;
                minZ = sel.MinZ;
                maxZ = sel.MaxZ;
            }
            else
            {
                Vector3 center = Vector3.zero;
                if (ToolsModifierControl.cameraController != null)
                {
                    center = ToolsModifierControl.cameraController.m_targetPosition;
                }
                minX = center.x - 180f;
                maxX = center.x + 180f;
                minZ = center.z - 180f;
                maxZ = center.z + 180f;
            }

            JsonObject root = new JsonObject();
            root["hasExplicitSelection"] = hasExplicitSelection;

            JsonObject bounds = new JsonObject();
            bounds["minX"] = minX;
            bounds["maxX"] = maxX;
            bounds["minZ"] = minZ;
            bounds["maxZ"] = maxZ;
            bounds["width"] = maxX - minX;
            bounds["depth"] = maxZ - minZ;
            bounds["centerX"] = (minX + maxX) * 0.5f;
            bounds["centerZ"] = (minZ + maxZ) * 0.5f;
            root["bounds"] = bounds;

            // Terrain & water grid (21x21)
            const int gridN = 21;
            TerrainManager tm = Singleton<TerrainManager>.instance;
            JsonArray heights = new JsonArray();
            JsonArray waterMask = new JsonArray();
            float minH = float.MaxValue;
            float maxH = float.MinValue;

            for (int iz = 0; iz < gridN; iz++)
            {
                float z = Mathf.Lerp(minZ, maxZ, iz / (float)(gridN - 1));
                JsonArray rowH = new JsonArray();
                JsonArray rowW = new JsonArray();
                for (int ix = 0; ix < gridN; ix++)
                {
                    float x = Mathf.Lerp(minX, maxX, ix / (float)(gridN - 1));
                    float h = tm.SampleDetailHeightSmooth(new Vector3(x, 0f, z));
                    if (h < minH) minH = h;
                    if (h > maxH) maxH = h;
                    rowH.Add(Math.Round(h, 2));

                    float th, wh;
                    Vector3 vel, norm;
                    bool isWater = false;
                    if (tm.SampleWaterData(new Vector2(x, z), out th, out wh, out vel, out norm))
                    {
                        if (wh > th + 0.15f) isWater = true;
                    }
                    rowW.Add(isWater ? 1 : 0);
                }
                heights.Add(rowH);
                waterMask.Add(rowW);
            }

            JsonObject terrain = new JsonObject();
            terrain["gridSize"] = gridN;
            terrain["minHeight"] = Math.Round(minH, 2);
            terrain["maxHeight"] = Math.Round(maxH, 2);
            terrain["heights"] = heights;
            terrain["water"] = waterMask;
            root["terrain"] = terrain;

            // Existing nodes and segments within +100m margin
            float margin = 100f;
            NetManager nm = Singleton<NetManager>.instance;
            JsonArray nodesArr = new JsonArray();
            HashSet<ushort> exportedNodeIds = new HashSet<ushort>();

            for (ushort i = 1; i < NetManager.MAX_NODE_COUNT; i++)
            {
                NetNode n = nm.m_nodes.m_buffer[i];
                if ((n.m_flags & NetNode.Flags.Created) == 0 || (n.m_flags & NetNode.Flags.Deleted) != 0) continue;
                if (n.m_position.x < minX - margin || n.m_position.x > maxX + margin ||
                    n.m_position.z < minZ - margin || n.m_position.z > maxZ + margin) continue;

                exportedNodeIds.Add(i);
                JsonObject no = new JsonObject();
                no["id"] = (int)i;
                no["x"] = Math.Round(n.m_position.x, 2);
                no["y"] = Math.Round(n.m_position.y, 2);
                no["z"] = Math.Round(n.m_position.z, 2);
                no["prefab"] = n.Info != null ? n.Info.name : "";
                nodesArr.Add(no);
                if (nodesArr.Count >= 1500) break;
            }
            root["nodes"] = nodesArr;

            JsonArray segsArr = new JsonArray();
            for (ushort i = 1; i < NetManager.MAX_SEGMENT_COUNT; i++)
            {
                NetSegment s = nm.m_segments.m_buffer[i];
                if ((s.m_flags & NetSegment.Flags.Created) == 0 || (s.m_flags & NetSegment.Flags.Deleted) != 0) continue;
                if (!exportedNodeIds.Contains(s.m_startNode) && !exportedNodeIds.Contains(s.m_endNode)) continue;

                NetNode ns = nm.m_nodes.m_buffer[s.m_startNode];
                NetNode ne = nm.m_nodes.m_buffer[s.m_endNode];

                JsonObject so = new JsonObject();
                so["id"] = (int)i;
                so["prefab"] = s.Info != null ? s.Info.name : "";
                so["startNode"] = (int)s.m_startNode;
                so["endNode"] = (int)s.m_endNode;
                so["start"] = new JsonArray { Math.Round(ns.m_position.x, 2), Math.Round(ns.m_position.z, 2) };
                so["end"] = new JsonArray { Math.Round(ne.m_position.x, 2), Math.Round(ne.m_position.z, 2) };
                so["mid"] = new JsonArray { Math.Round(s.m_middlePosition.x, 2), Math.Round(s.m_middlePosition.z, 2) };
                segsArr.Add(so);
                if (segsArr.Count >= 1500) break;
            }
            root["segments"] = segsArr;

            // Existing buildings inside +40m
            BuildingManager bm = Singleton<BuildingManager>.instance;
            JsonArray bldArr = new JsonArray();
            for (ushort i = 1; i < BuildingManager.MAX_BUILDING_COUNT; i++)
            {
                Building b = bm.m_buildings.m_buffer[i];
                if ((b.m_flags & Building.Flags.Created) == 0 || (b.m_flags & Building.Flags.Deleted) != 0) continue;
                if (b.m_position.x < minX - 40f || b.m_position.x > maxX + 40f ||
                    b.m_position.z < minZ - 40f || b.m_position.z > maxZ + 40f) continue;

                JsonObject bo = new JsonObject();
                bo["id"] = (int)i;
                bo["prefab"] = b.Info != null ? b.Info.name : "";
                bo["x"] = Math.Round(b.m_position.x, 2);
                bo["z"] = Math.Round(b.m_position.z, 2);
                bo["angle"] = Math.Round(b.m_angle * Mathf.Rad2Deg, 1);
                bldArr.Add(bo);
                if (bldArr.Count >= 250) break;
            }
            root["buildings"] = bldArr;

            // Unlocked tiles summary
            GameAreaManager gam = Singleton<GameAreaManager>.instance;
            JsonArray tilesArr = new JsonArray();
            for (int tz = 0; tz < 5; tz++)
            {
                for (int tx = 0; tx < 5; tx++)
                {
                    if (!gam.IsUnlocked(tx, tz)) continue;
                    float tMinX, tMinZ, tMaxX, tMaxZ;
                    gam.GetAreaBounds(tx, tz, out tMinX, out tMinZ, out tMaxX, out tMaxZ);
                    JsonObject to = new JsonObject();
                    to["tx"] = tx;
                    to["tz"] = tz;
                    to["minX"] = Math.Round(tMinX, 1);
                    to["maxX"] = Math.Round(tMaxX, 1);
                    to["minZ"] = Math.Round(tMinZ, 1);
                    to["maxZ"] = Math.Round(tMaxZ, 1);
                    tilesArr.Add(to);
                }
            }
            root["unlockedTiles"] = tilesArr;

            // Available road prefabs
            JsonArray roadPrefabs = new JsonArray();
            int netCount = PrefabCollection<NetInfo>.LoadedCount();
            for (uint i = 0; i < (uint)netCount; i++)
            {
                NetInfo info = PrefabCollection<NetInfo>.GetLoaded(i);
                if (info == null) continue;
                if ((info.m_availableIn & ItemClass.Availability.Game) == 0) continue;
                if (info.m_netAI is RoadAI || info.m_netAI is PedestrianWayAI || info.m_netAI is TrainTrackAI)
                {
                    JsonObject po = new JsonObject();
                    po["name"] = info.name;
                    po["halfWidth"] = Math.Round(info.m_halfWidth, 1);
                    po["ai"] = info.m_netAI.GetType().Name;
                    roadPrefabs.Add(po);
                }
            }
            root["roadPrefabs"] = roadPrefabs;

            // Available service / park building prefabs
            JsonArray servicePrefabs = new JsonArray();
            int bCount = PrefabCollection<BuildingInfo>.LoadedCount();
            for (uint i = 0; i < (uint)bCount; i++)
            {
                BuildingInfo info = PrefabCollection<BuildingInfo>.GetLoaded(i);
                if (info == null) continue;
                if ((info.m_availableIn & ItemClass.Availability.Game) == 0) continue;
                if (info.m_placementStyle != ItemClass.Placement.Manual) continue;
                if (info.m_class == null) continue;

                ItemClass.Service svc = info.m_class.m_service;
                if (svc == ItemClass.Service.Education ||
                    svc == ItemClass.Service.HealthCare ||
                    svc == ItemClass.Service.FireDepartment ||
                    svc == ItemClass.Service.PoliceDepartment ||
                    svc == ItemClass.Service.Beautification ||
                    svc == ItemClass.Service.PublicTransport ||
                    svc == ItemClass.Service.Electricity ||
                    svc == ItemClass.Service.Water ||
                    svc == ItemClass.Service.Garbage)
                {
                    JsonObject bo = new JsonObject();
                    bo["name"] = info.name;
                    bo["service"] = svc.ToString();
                    bo["w"] = info.m_cellWidth;
                    bo["l"] = info.m_cellLength;
                    servicePrefabs.Add(bo);
                }
            }
            root["servicePrefabs"] = servicePrefabs;

            return root;
        }
    }
}
