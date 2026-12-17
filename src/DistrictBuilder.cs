using System;
using System.Collections.Generic;
using ColossalFramework;
using ColossalFramework.Math;
using UnityEngine;

namespace AIBuilder
{
    public sealed class BuildBatchRecord
    {
        public readonly List<ushort> CreatedSegments = new List<ushort>();
        public readonly List<ushort> CreatedBuildings = new List<ushort>();
        public byte CreatedDistrict = 0;
    }

    /// <summary>
    /// Executes JSON district plans on CS1's simulation thread and tracks created entities for undo.
    /// </summary>
    public static class DistrictBuilder
    {
        private static readonly object _planLock = new object();
        private static JsonObject _queuedPlan;
        private static readonly Stack<BuildBatchRecord> _undoStack = new Stack<BuildBatchRecord>();
        private static readonly ulong[] _checkSegMask = new ulong[NetManager.MAX_SEGMENT_COUNT >> 6];
        private static readonly ulong[] _checkBldMask = new ulong[BuildingManager.MAX_BUILDING_COUNT >> 6];

        public static bool HasQueuedPlan
        {
            get
            {
                lock (_planLock) { return _queuedPlan != null; }
            }
        }

        public static void QueuePlan(JsonObject plan)
        {
            lock (_planLock)
            {
                _queuedPlan = plan;
            }
        }

        public static void ExecuteQueuedAsync(bool dryRun, bool needMoney, Action<string> onDone)
        {
            JsonObject plan;
            lock (_planLock)
            {
                plan = _queuedPlan;
            }
            if (plan == null)
            {
                if (onDone != null) onDone("Нет загруженного плана.");
                return;
            }
            ExecutePlanAsync(plan, dryRun, needMoney, delegate(JsonObject res)
            {
                if (onDone != null) onDone(res.GetString("summary", "Готово."));
            });
        }

        public static void ExecutePlanAsync(JsonObject plan, bool dryRun, bool needMoney, Action<JsonObject> onDone)
        {
            Singleton<SimulationManager>.instance.AddAction("AIBuilder_Execute", delegate
            {
                JsonObject result = ExecutePlanOnSimThread(plan, dryRun, needMoney);
                if (onDone != null) onDone(result);
            });
        }

        public static JsonObject ExecutePlanSync(JsonObject plan, bool dryRun, bool needMoney)
        {
            return ExecutePlanOnSimThread(plan, dryRun, needMoney);
        }

        public static void UndoLastAsync(Action<string> onDone)
        {
            Singleton<SimulationManager>.instance.AddAction("AIBuilder_Undo", delegate
            {
                string msg = UndoLastOnSimThread();
                if (onDone != null) onDone(msg);
            });
        }

        public static string UndoLastSync()
        {
            return UndoLastOnSimThread();
        }

        private static JsonObject ExecutePlanOnSimThread(JsonObject plan, bool dryRun, bool needMoney)
        {
            JsonObject res = new JsonObject();
            BuildBatchRecord batch = new BuildBatchRecord();
            List<ushort> roadSegmentIds = new List<ushort>();
            JsonArray errors = new JsonArray();

            int roadsOk = 0;
            int roadsFail = 0;
            int zonesApplied = 0;
            int buildingsOk = 0;
            int buildingsFail = 0;

            TerrainManager tm = Singleton<TerrainManager>.instance;
            NetManager nm = Singleton<NetManager>.instance;

            // 0. Optional removeBuildings (for relocating/replacing buildings cleanly)
            if (!dryRun)
            {
                JsonArray remArr = plan.GetArray("removeBuildings");
                if (remArr != null)
                {
                    BuildingManager bmRem = Singleton<BuildingManager>.instance;
                    for (int i = 0; i < remArr.Count; i++)
                    {
                        ushort bid = (ushort)Mathf.RoundToInt(remArr.GetFloat(i, 0f));
                        if (bid != 0 && (bmRem.m_buildings.m_buffer[bid].m_flags & Building.Flags.Created) != 0)
                        {
                            bmRem.ReleaseBuilding(bid);
                        }
                    }
                }
            }

            // 1. Roads
            JsonArray roads = plan.GetArray("roads");
            if (roads != null)
            {
                bool[] existedBefore = null;
                if (!dryRun)
                {
                    existedBefore = new bool[NetManager.MAX_SEGMENT_COUNT];
                    for (int sIdx = 1; sIdx < NetManager.MAX_SEGMENT_COUNT; sIdx++)
                    {
                        NetSegment segSnap = nm.m_segments.m_buffer[sIdx];
                        existedBefore[sIdx] = (segSnap.m_flags & NetSegment.Flags.Created) != 0 && (segSnap.m_flags & NetSegment.Flags.Deleted) == 0;
                    }
                }

                FastList<NetTool.NodePosition> nodeBuffer = new FastList<NetTool.NodePosition>();
                for (int i = 0; i < roads.Count; i++)
                {
                    JsonObject r = roads[i] as JsonObject;
                    if (r == null) { roadSegmentIds.Add(0); continue; }

                    string prefabName = r.GetString("prefab", "Basic Road");
                    NetInfo info = PrefabCollection<NetInfo>.FindLoaded(prefabName);
                    if (info == null)
                    {
                        roadsFail++;
                        roadSegmentIds.Add(0);
                        errors.Add(string.Format("road[{0}]: prefab '{1}' not found", i, prefabName));
                        continue;
                    }

                    JsonArray startArr = r.GetArray("start");
                    JsonArray endArr = r.GetArray("end");
                    if (startArr == null || startArr.Count < 2 || endArr == null || endArr.Count < 2)
                    {
                        roadsFail++;
                        roadSegmentIds.Add(0);
                        errors.Add(string.Format("road[{0}]: missing start/end", i));
                        continue;
                    }

                    float sx = startArr.GetFloat(0, 0f);
                    float sz = startArr.GetFloat(1, 0f);
                    float ex = endArr.GetFloat(0, 0f);
                    float ez = endArr.GetFloat(1, 0f);
                    float elev = r.GetFloat("elevation", 0f);
                    float startElev = r.ContainsKey("startElev") ? r.GetFloat("startElev", elev) : elev;
                    float endElev = r.ContainsKey("endElev") ? r.GetFloat("endElev", elev) : elev;
                    bool allowSnap = r.GetBool("snap", true);
                    float snapDist = r.GetFloat("snapDistance", 12f);

                    JsonArray midArr = r.GetArray("mid");
                    bool hasMid = midArr != null && midArr.Count >= 2;
                    float mx = hasMid ? midArr.GetFloat(0, (sx + ex) * 0.5f) : (sx + ex) * 0.5f;
                    float mz = hasMid ? midArr.GetFloat(1, (sz + ez) * 0.5f) : (sz + ez) * 0.5f;

                    float sy = r.ContainsKey("startY") ? r.GetFloat("startY", 0f) : (tm.SampleDetailHeightSmooth(new Vector3(sx, 0f, sz)) + startElev);
                    float ey = r.ContainsKey("endY") ? r.GetFloat("endY", 0f) : (tm.SampleDetailHeightSmooth(new Vector3(ex, 0f, ez)) + endElev);
                    float midElev = (startElev + endElev) * 0.5f;
                    float my = r.ContainsKey("midY") ? r.GetFloat("midY", 0f) : (tm.SampleDetailHeightSmooth(new Vector3(mx, 0f, mz)) + midElev);

                    Vector3 startPos = new Vector3(sx, sy, sz);
                    Vector3 endPos = new Vector3(ex, ey, ez);
                    Vector3 midPos = new Vector3(mx, my, mz);

                    NetTool.ControlPoint cpStart = MakeControlPoint(startPos, startElev, allowSnap, snapDist);
                    NetTool.ControlPoint cpEnd = MakeControlPoint(endPos, endElev, allowSnap, snapDist);

                    Vector3 chord = cpEnd.m_position - cpStart.m_position;
                    Vector3 chordDir = chord.sqrMagnitude > 0.001f ? chord.normalized : Vector3.forward;

                    NetTool.ControlPoint cpMid = new NetTool.ControlPoint();
                    if (hasMid)
                    {
                        Vector3 d1 = (midPos - cpStart.m_position);
                        d1.y = 0f;
                        if (d1.sqrMagnitude < 0.01f) d1 = chordDir;
                        else d1.Normalize();

                        cpStart.m_direction = d1;
                        cpMid.m_position = midPos;
                        cpMid.m_direction = d1;
                        cpMid.m_elevation = midElev;

                        Vector3 d2 = (cpEnd.m_position - midPos);
                        d2.y = 0f;
                        cpEnd.m_direction = d2.sqrMagnitude > 0.01f ? d2.normalized : chordDir;
                    }
                    else
                    {
                        cpStart.m_direction = chordDir;
                        cpMid.m_position = (cpStart.m_position + cpEnd.m_position) * 0.5f;
                        cpMid.m_direction = chordDir;
                        cpMid.m_elevation = midElev;
                        cpEnd.m_direction = chordDir;
                    }

                    ushort firstNode, lastNode, segment;
                    int cost, prodRate;
                    nodeBuffer.Clear();

                    ToolBase.ToolErrors err = NetTool.CreateNode(
                        info,
                        cpStart,
                        cpMid,
                        cpEnd,
                        nodeBuffer,
                        32,
                        dryRun,
                        false,
                        false,
                        true,
                        needMoney,
                        false,
                        false,
                        0,
                        out firstNode,
                        out lastNode,
                        out segment,
                        out cost,
                        out prodRate
                    );

                    if (err == ToolBase.ToolErrors.None && (dryRun || segment != 0))
                    {
                        roadsOk++;
                        roadSegmentIds.Add(segment);
                    }
                    else
                    {
                        roadsFail++;
                        roadSegmentIds.Add(0);
                        errors.Add(string.Format("road[{0}] ({1}): {2}", i, prefabName, err));
                    }
                }

                if (!dryRun && existedBefore != null)
                {
                    for (int sIdx = 1; sIdx < NetManager.MAX_SEGMENT_COUNT; sIdx++)
                    {
                        if (existedBefore[sIdx]) continue;
                        NetSegment segSnap = nm.m_segments.m_buffer[sIdx];
                        if ((segSnap.m_flags & NetSegment.Flags.Created) != 0 && (segSnap.m_flags & NetSegment.Flags.Deleted) == 0)
                        {
                            batch.CreatedSegments.Add((ushort)sIdx);
                        }
                    }
                }
            }

            // 2. Zones (only applied when not dryRun)
            if (!dryRun)
            {
                JsonArray zones = plan.GetArray("zones");
                if (zones != null)
                {
                    for (int i = 0; i < zones.Count; i++)
                    {
                        JsonObject z = zones[i] as JsonObject;
                        if (z == null) continue;

                        if (z.ContainsKey("roadIndex"))
                        {
                            int rIdx = z.GetInt("roadIndex", -1);
                            if (rIdx >= 0 && rIdx < roadSegmentIds.Count && roadSegmentIds[rIdx] != 0)
                            {
                                ushort segId = roadSegmentIds[rIdx];
                                ItemClass.Zone leftZ = ParseZone(z.GetString("left", "None"));
                                ItemClass.Zone rightZ = ParseZone(z.GetString("right", "None"));
                                zonesApplied += ApplySegmentZones(segId, leftZ, rightZ);
                            }
                        }
                        else if (z.ContainsKey("rect"))
                        {
                            JsonArray rect = z.GetArray("rect");
                            ItemClass.Zone zoneType = ParseZone(z.GetString("type", "ResidentialLow"));
                            if (rect != null && rect.Count >= 4 && zoneType != ItemClass.Zone.None)
                            {
                                zonesApplied += ApplyRectZones(
                                    rect.GetFloat(0, 0f),
                                    rect.GetFloat(1, 0f),
                                    rect.GetFloat(2, 0f),
                                    rect.GetFloat(3, 0f),
                                    zoneType
                                );
                            }
                        }
                    }
                }
            }

            // 3. Buildings (services / parks / transport)
            JsonArray buildings = plan.GetArray("buildings");
            if (buildings != null)
            {
                BuildingManager bm = Singleton<BuildingManager>.instance;
                SimulationManager sm = Singleton<SimulationManager>.instance;

                for (int i = 0; i < buildings.Count; i++)
                {
                    JsonObject b = buildings[i] as JsonObject;
                    if (b == null) continue;

                    string prefabName = b.GetString("prefab", "");
                    BuildingInfo bInfo = PrefabCollection<BuildingInfo>.FindLoaded(prefabName);
                    if (bInfo == null)
                    {
                        buildingsFail++;
                        errors.Add(string.Format("building[{0}]: prefab '{1}' not found", i, prefabName));
                        continue;
                    }

                    JsonArray posArr = b.GetArray("pos");
                    if (posArr == null || posArr.Count < 2)
                    {
                        buildingsFail++;
                        errors.Add(string.Format("building[{0}]: missing pos", i));
                        continue;
                    }

                    float bx = posArr.GetFloat(0, 0f);
                    float bz = posArr.GetFloat(1, 0f);
                    float by = tm.SampleDetailHeightSmooth(new Vector3(bx, 0f, bz));
                    Vector3 pos = new Vector3(bx, by, bz);

                    float angleDeg = b.GetFloat("angleDeg", 0f);
                    bool autoFace = b.GetBool("autoFaceRoad", true);
                    bool snapToRoad = b.GetBool("snapToRoad", bInfo.m_placementMode == BuildingInfo.PlacementMode.Roadside);
                    bool requireClearSpace = b.GetBool("requireClearSpace", false);
                    bool snapOk = true;
                    if (autoFace || snapToRoad)
                    {
                        Vector3 snappedPos;
                        float autoAngle;
                        snapOk = TrySnapAndFaceRoad(pos, bInfo, requireClearSpace ? 180f : 110f, snapToRoad, out snappedPos, out autoAngle);
                        if (snapOk)
                        {
                            if (snapToRoad) pos = snappedPos;
                            if (autoFace) angleDeg = autoAngle * Mathf.Rad2Deg;
                        }
                    }
                    if (requireClearSpace && snapToRoad && !snapOk)
                    {
                        buildingsFail++;
                        errors.Add(string.Format("building[{0}] ({1}): no clear roadside space", i, prefabName));
                        continue;
                    }
                    float angleRad = angleDeg * Mathf.Deg2Rad;

                    if (dryRun)
                    {
                        buildingsOk++;
                        continue;
                    }

                    ushort bId;
                    if (bm.CreateBuilding(out bId, ref sm.m_randomizer, bInfo, pos, angleRad, 0, sm.m_currentBuildIndex))
                    {
                        buildingsOk++;
                        batch.CreatedBuildings.Add(bId);
                    }
                    else
                    {
                        buildingsFail++;
                        errors.Add(string.Format("building[{0}] ({1}): CreateBuilding failed", i, prefabName));
                    }
                }
            }

            // 4. Optional District painting
            if (!dryRun)
            {
                JsonObject dist = plan.GetObject("district");
                if (dist != null)
                {
                    JsonArray rect = dist.GetArray("rect");
                    string dName = dist.GetString("name", "AI District");
                    if (rect != null && rect.Count >= 4)
                    {
                        byte distId = CreateAndPaintDistrict(
                            dName,
                            rect.GetFloat(0, 0f),
                            rect.GetFloat(1, 0f),
                            rect.GetFloat(2, 0f),
                            rect.GetFloat(3, 0f)
                        );
                        batch.CreatedDistrict = distId;
                    }
                }

                if (batch.CreatedSegments.Count > 0 || batch.CreatedBuildings.Count > 0 || batch.CreatedDistrict != 0)
                {
                    _undoStack.Push(batch);
                }
            }

            string summary = string.Format(
                "{0}: дорог {1} (ошибок {2}), зонировано блоков: {3}, зданий {4} (ошибок {5}).",
                dryRun ? "Проверка" : "Построено",
                roadsOk, roadsFail, zonesApplied, buildingsOk, buildingsFail
            );

            res["ok"] = (roadsFail == 0 && buildingsFail == 0);
            res["dryRun"] = dryRun;
            res["roadsOk"] = roadsOk;
            res["roadsFail"] = roadsFail;
            res["zonesApplied"] = zonesApplied;
            res["buildingsOk"] = buildingsOk;
            res["buildingsFail"] = buildingsFail;
            res["errors"] = errors;
            res["summary"] = summary;
            return res;
        }

        private static string UndoLastOnSimThread()
        {
            if (_undoStack.Count == 0)
            {
                return "Нечего откатывать.";
            }

            BuildBatchRecord batch = _undoStack.Pop();
            BuildingManager bm = Singleton<BuildingManager>.instance;
            NetManager nm = Singleton<NetManager>.instance;
            DistrictManager dm = Singleton<DistrictManager>.instance;

            int bRemoved = 0;
            for (int i = batch.CreatedBuildings.Count - 1; i >= 0; i--)
            {
                ushort id = batch.CreatedBuildings[i];
                if (id != 0 && (bm.m_buildings.m_buffer[id].m_flags & Building.Flags.Created) != 0)
                {
                    bm.ReleaseBuilding(id);
                    bRemoved++;
                }
            }

            int sRemoved = 0;
            for (int i = batch.CreatedSegments.Count - 1; i >= 0; i--)
            {
                ushort id = batch.CreatedSegments[i];
                if (id != 0 && (nm.m_segments.m_buffer[id].m_flags & NetSegment.Flags.Created) != 0)
                {
                    nm.ReleaseSegment(id, false);
                    sRemoved++;
                }
            }

            if (batch.CreatedDistrict != 0)
            {
                dm.ReleaseDistrict(batch.CreatedDistrict);
            }

            return string.Format("Откат выполнен: удалено сегментов {0}, зданий {1}.", sRemoved, bRemoved);
        }

        private static NetTool.ControlPoint MakeControlPoint(Vector3 pos, float elevation, bool allowSnap, float snapDist)
        {
            NetTool.ControlPoint cp = new NetTool.ControlPoint();
            cp.m_position = pos;
            cp.m_elevation = elevation;

            if (!allowSnap) return cp;

            NetManager nm = Singleton<NetManager>.instance;
            float bestNodeDistSq = snapDist * snapDist;
            ushort bestNode = 0;
            Vector3 bestNodePos = pos;

            for (ushort i = 1; i < NetManager.MAX_NODE_COUNT; i++)
            {
                NetNode n = nm.m_nodes.m_buffer[i];
                if ((n.m_flags & NetNode.Flags.Created) == 0 || (n.m_flags & NetNode.Flags.Deleted) != 0) continue;
                float dx = n.m_position.x - pos.x;
                float dz = n.m_position.z - pos.z;
                float dSq = dx * dx + dz * dz;
                if (dSq < bestNodeDistSq)
                {
                    bestNodeDistSq = dSq;
                    bestNode = i;
                    bestNodePos = n.m_position;
                }
            }

            if (bestNode != 0)
            {
                cp.m_node = bestNode;
                cp.m_position = bestNodePos;
                return cp;
            }

            // Fallback: snap to nearest segment if within snapDist
            float bestSegDistSq = snapDist * snapDist;
            ushort bestSeg = 0;
            Vector3 bestSegPos = pos;

            for (ushort i = 1; i < NetManager.MAX_SEGMENT_COUNT; i++)
            {
                NetSegment s = nm.m_segments.m_buffer[i];
                if ((s.m_flags & NetSegment.Flags.Created) == 0 || (s.m_flags & NetSegment.Flags.Deleted) != 0) continue;
                Vector3 a = nm.m_nodes.m_buffer[s.m_startNode].m_position;
                Vector3 b = nm.m_nodes.m_buffer[s.m_endNode].m_position;
                Vector3 ab = b - a;
                float lenSq = ab.x * ab.x + ab.z * ab.z;
                if (lenSq < 0.1f) continue;

                float t = Mathf.Clamp01(((pos.x - a.x) * ab.x + (pos.z - a.z) * ab.z) / lenSq);
                Vector3 proj = a + ab * t;
                float dx = proj.x - pos.x;
                float dz = proj.z - pos.z;
                float dSq = dx * dx + dz * dz;
                if (dSq < bestSegDistSq)
                {
                    bestSegDistSq = dSq;
                    bestSeg = i;
                    bestSegPos = proj;
                }
            }

            if (bestSeg != 0)
            {
                cp.m_segment = bestSeg;
                cp.m_position = bestSegPos;
            }

            return cp;
        }

        private static int ApplySegmentZones(ushort segmentId, ItemClass.Zone leftZone, ItemClass.Zone rightZone)
        {
            NetManager nm = Singleton<NetManager>.instance;
            NetSegment seg = nm.m_segments.m_buffer[segmentId];
            int count = 0;

            if (leftZone != ItemClass.Zone.None)
            {
                count += PaintBlock(seg.m_blockStartLeft, leftZone);
                count += PaintBlock(seg.m_blockEndLeft, leftZone);
            }
            if (rightZone != ItemClass.Zone.None)
            {
                count += PaintBlock(seg.m_blockStartRight, rightZone);
                count += PaintBlock(seg.m_blockEndRight, rightZone);
            }
            return count;
        }

        private static int PaintBlock(ushort blockId, ItemClass.Zone zone)
        {
            if (blockId == 0) return 0;
            ZoneManager zm = Singleton<ZoneManager>.instance;
            ZoneBlock block = zm.m_blocks.m_buffer[blockId];
            if ((block.m_flags & 1u) == 0) return 0;

            int rows = block.RowCount;
            bool changed = false;
            for (int z = 0; z < rows; z++)
            {
                for (int x = 0; x < 4; x++)
                {
                    if (block.SetZone(x, z, zone))
                    {
                        changed = true;
                    }
                }
            }
            if (changed)
            {
                zm.m_blocks.m_buffer[blockId] = block;
                zm.m_blocks.m_buffer[blockId].RefreshZoning(blockId);
                return 1;
            }
            return 0;
        }

        private static int ApplyRectZones(float minX, float minZ, float maxX, float maxZ, ItemClass.Zone zone)
        {
            float rMinX = Mathf.Min(minX, maxX);
            float rMaxX = Mathf.Max(minX, maxX);
            float rMinZ = Mathf.Min(minZ, maxZ);
            float rMaxZ = Mathf.Max(minZ, maxZ);

            ZoneManager zm = Singleton<ZoneManager>.instance;
            int count = 0;

            for (ushort i = 1; i < ZoneManager.MAX_BLOCK_COUNT; i++)
            {
                ZoneBlock block = zm.m_blocks.m_buffer[i];
                if ((block.m_flags & 1u) == 0) continue;
                Vector3 p = block.m_position;
                if (p.x < rMinX - 24f || p.x > rMaxX + 24f || p.z < rMinZ - 24f || p.z > rMaxZ + 24f) continue;

                // Check center inside rect
                if (p.x >= rMinX && p.x <= rMaxX && p.z >= rMinZ && p.z <= rMaxZ)
                {
                    count += PaintBlock(i, zone);
                }
            }
            return count;
        }

        private static ItemClass.Zone ParseZone(string name)
        {
            if (string.IsNullOrEmpty(name)) return ItemClass.Zone.None;
            try { return (ItemClass.Zone)Enum.Parse(typeof(ItemClass.Zone), name, true); }
            catch { return ItemClass.Zone.None; }
        }

        private struct RoadCandidate : IComparable<RoadCandidate>
        {
            public float DistSq;
            public ushort SegId;
            public Vector3 ClosestPos;
            public Vector3 ToRoad;
            public float HalfWidth;

            public int CompareTo(RoadCandidate other)
            {
                return DistSq.CompareTo(other.DistSq);
            }
        }

        private static bool IsFootprintClear(Vector3 candPos, float angleRad, BuildingInfo bInfo, ushort targetSegId, float targetHalfWidth, ushort ignoreBuildingId)
        {
            NetManager nm = Singleton<NetManager>.instance;
            BuildingManager bm = Singleton<BuildingManager>.instance;

            // Sidewalk faces (-sin(angle), 0, cos(angle)) in CS1
            Vector3 fwd = new Vector3(-Mathf.Sin(angleRad), 0f, Mathf.Cos(angleRad));
            Vector3 right = new Vector3(fwd.z, 0f, -fwd.x);

            float halfW = Mathf.Max(2f, bInfo.m_cellWidth * 4.0f - 1.5f);
            float halfL = Mathf.Max(2f, bInfo.m_cellLength * 4.0f - 1.5f);

            Vector3[] pts = new Vector3[5];
            pts[0] = candPos;
            pts[1] = candPos + right * halfW + fwd * (halfL * 0.7f);
            pts[2] = candPos - right * halfW + fwd * (halfL * 0.7f);
            pts[3] = candPos + right * halfW - fwd * halfL;
            pts[4] = candPos - right * halfW - fwd * halfL;

            float rejectRange = Mathf.Max(halfW, halfL) + 60f;

            for (ushort si = 1; si < NetManager.MAX_SEGMENT_COUNT; si++)
            {
                NetSegment s = nm.m_segments.m_buffer[si];
                if ((s.m_flags & NetSegment.Flags.Created) == 0 || (s.m_flags & NetSegment.Flags.Deleted) != 0) continue;
                if (s.Info == null || !(s.Info.m_netAI is RoadAI)) continue;

                Vector3 a = nm.m_nodes.m_buffer[s.m_startNode].m_position;
                Vector3 b = nm.m_nodes.m_buffer[s.m_endNode].m_position;
                if (candPos.x < Mathf.Min(a.x, b.x) - rejectRange || candPos.x > Mathf.Max(a.x, b.x) + rejectRange ||
                    candPos.z < Mathf.Min(a.z, b.z) - rejectRange || candPos.z > Mathf.Max(a.z, b.z) + rejectRange) continue;

                float minClear = (si == targetSegId) ? (targetHalfWidth + bInfo.m_cellLength * 3.3f) : (s.Info.m_halfWidth + 2.0f);
                float minClearSq = minClear * minClear;

                int maxPt = (si == targetSegId) ? 1 : 5;
                for (int k = 0; k < maxPt; k++)
                {
                    Vector3 cp, rdir;
                    s.GetClosestPositionAndDirection(pts[k], out cp, out rdir);
                    float dx = cp.x - pts[k].x;
                    float dz = cp.z - pts[k].z;
                    if (dx * dx + dz * dz < minClearSq) return false;
                }
            }

            float selfR = Mathf.Sqrt(halfW * halfW + halfL * halfL);
            for (ushort bi = 1; bi < BuildingManager.MAX_BUILDING_COUNT; bi++)
            {
                if (bi == ignoreBuildingId) continue;
                Building b = bm.m_buildings.m_buffer[bi];
                if ((b.m_flags & Building.Flags.Created) == 0 || (b.m_flags & Building.Flags.Deleted) != 0) continue;
                if (b.Info == null) continue;

                float dx = b.m_position.x - candPos.x;
                float dz = b.m_position.z - candPos.z;
                float maxDist = selfR + Mathf.Sqrt(b.Info.m_cellWidth * b.Info.m_cellWidth + b.Info.m_cellLength * b.Info.m_cellLength) * 4.0f;
                if (dx * dx + dz * dz < maxDist * maxDist * 0.72f) return false;
            }

            return true;
        }

        public static bool TryFindClearRoadsideSpot(Vector3 refPos, BuildingInfo bInfo, float maxDist, ushort ignoreBuildingId, out Vector3 snappedPos, out float angleRad)
        {
            snappedPos = refPos;
            angleRad = 0f;
            if (bInfo == null) return false;

            NetManager nm = Singleton<NetManager>.instance;
            TerrainManager tm = Singleton<TerrainManager>.instance;
            float maxDistSq = maxDist * maxDist;
            List<RoadCandidate> candidates = new List<RoadCandidate>();

            for (ushort i = 1; i < NetManager.MAX_SEGMENT_COUNT; i++)
            {
                NetSegment s = nm.m_segments.m_buffer[i];
                if ((s.m_flags & NetSegment.Flags.Created) == 0 || (s.m_flags & NetSegment.Flags.Deleted) != 0) continue;
                if (s.Info == null || !(s.Info.m_netAI is RoadAI) || !s.Info.m_hasPedestrianLanes) continue;

                Vector3 a = nm.m_nodes.m_buffer[s.m_startNode].m_position;
                Vector3 b = nm.m_nodes.m_buffer[s.m_endNode].m_position;
                if (refPos.x < Mathf.Min(a.x, b.x) - maxDist - 30f || refPos.x > Mathf.Max(a.x, b.x) + maxDist + 30f ||
                    refPos.z < Mathf.Min(a.z, b.z) - maxDist - 30f || refPos.z > Mathf.Max(a.z, b.z) + maxDist + 30f) continue;

                Vector3 closestPos, roadDir;
                s.GetClosestPositionAndDirection(refPos, out closestPos, out roadDir);
                Vector3 toRoad = closestPos - refPos;
                toRoad.y = 0f;
                float dSq = toRoad.sqrMagnitude;
                if (dSq < maxDistSq)
                {
                    RoadCandidate rc = new RoadCandidate();
                    rc.DistSq = dSq;
                    rc.SegId = i;
                    rc.ClosestPos = closestPos;
                    rc.ToRoad = toRoad;
                    rc.HalfWidth = s.Info.m_halfWidth;
                    candidates.Add(rc);
                }
            }

            if (candidates.Count == 0) return false;
            candidates.Sort();

            bool hasGeomFallback = false;
            Vector3 geomPos = refPos;
            float geomAngle = 0f;
            float[] slides = new float[] { 0f, -18f, 18f, -34f, 34f, -52f, 52f };

            int limit = Mathf.Min(candidates.Count, 18);
            for (int ci = 0; ci < limit; ci++)
            {
                RoadCandidate rc = candidates[ci];
                NetSegment seg = nm.m_segments.m_buffer[rc.SegId];
                Vector3 pA = nm.m_nodes.m_buffer[seg.m_startNode].m_position;
                Vector3 pB = nm.m_nodes.m_buffer[seg.m_endNode].m_position;
                Vector3 ab = pB - pA;
                ab.y = 0f;
                float segLen = ab.magnitude;
                if (segLen < 16f) continue;
                Vector3 abDir = ab / segLen;

                Vector3 dir = rc.ToRoad.sqrMagnitude >= 0.25f ? rc.ToRoad.normalized : new Vector3(-abDir.z, 0f, abDir.x);
                float candAngle = Mathf.Atan2(-dir.x, dir.z);
                float targetDist = rc.HalfWidth + bInfo.m_cellLength * 4.0f;

                float nodeClearance = Mathf.Min(segLen * 0.36f, bInfo.m_cellWidth * 4.0f + 10f);
                float proj = Vector3.Dot(rc.ClosestPos - pA, abDir);

                for (int si = 0; si < slides.Length; si++)
                {
                    float u = Mathf.Clamp(proj + slides[si], nodeClearance, segLen - nodeClearance);
                    Vector3 roadPt = pA + abDir * u;
                    Vector3 cp, rdir;
                    seg.GetClosestPositionAndDirection(roadPt, out cp, out rdir);

                    // Compute consistent normal facing from building toward road
                    Vector3 perp = new Vector3(-rdir.z, 0f, rdir.x);
                    perp.y = 0f;
                    if (perp.sqrMagnitude < 0.01f) perp = dir;
                    else perp.Normalize();
                    if (Vector3.Dot(perp, dir) < 0f) perp = -perp;

                    float localAngle = Mathf.Atan2(-perp.x, perp.z);
                    float sx = cp.x - perp.x * targetDist;
                    float sz = cp.z - perp.z * targetDist;
                    float sy = tm.SampleDetailHeightSmooth(new Vector3(sx, 0f, sz));
                    Vector3 candPos = new Vector3(sx, sy, sz);

                    if (!IsFootprintClear(candPos, localAngle, bInfo, rc.SegId, rc.HalfWidth, ignoreBuildingId)) continue;

                    Array.Clear(_checkSegMask, 0, _checkSegMask.Length);
                    Array.Clear(_checkBldMask, 0, _checkBldMask.Length);
                    ToolBase.ToolErrors err = BuildingTool.CheckSpace(
                        bInfo,
                        bInfo.m_placementMode,
                        (int)ignoreBuildingId,
                        candPos,
                        sy - 6f,
                        sy + 6f,
                        localAngle,
                        bInfo.m_cellWidth,
                        bInfo.m_cellLength,
                        true,
                        _checkSegMask,
                        _checkBldMask
                    );

                    if (err == ToolBase.ToolErrors.None)
                    {
                        snappedPos = candPos;
                        angleRad = localAngle;
                        return true;
                    }

                    if (!hasGeomFallback && (err & ToolBase.ToolErrors.ObjectCollision) == 0 && (err & ToolBase.ToolErrors.CannotBuildOnWater) == 0)
                    {
                        hasGeomFallback = true;
                        geomPos = candPos;
                        geomAngle = localAngle;
                    }
                }
            }

            if (hasGeomFallback)
            {
                snappedPos = geomPos;
                angleRad = geomAngle;
                return true;
            }
            return false;
        }

        private static bool TrySnapAndFaceRoad(Vector3 pos, BuildingInfo bInfo, float maxDist, bool snapToRoad, out Vector3 snappedPos, out float angleRad)
        {
            if (snapToRoad && bInfo != null)
            {
                return TryFindClearRoadsideSpot(pos, bInfo, maxDist, 0, out snappedPos, out angleRad);
            }

            snappedPos = pos;
            angleRad = 0f;
            NetManager nm = Singleton<NetManager>.instance;
            float bestDistSq = maxDist * maxDist;
            Vector3 bestToRoad = Vector3.zero;
            bool found = false;

            for (ushort i = 1; i < NetManager.MAX_SEGMENT_COUNT; i++)
            {
                NetSegment s = nm.m_segments.m_buffer[i];
                if ((s.m_flags & NetSegment.Flags.Created) == 0 || (s.m_flags & NetSegment.Flags.Deleted) != 0) continue;
                if (s.Info == null || !(s.Info.m_netAI is RoadAI) || !s.Info.m_hasPedestrianLanes) continue;

                Vector3 closestPos, roadDir;
                s.GetClosestPositionAndDirection(pos, out closestPos, out roadDir);
                Vector3 toRoad = closestPos - pos;
                toRoad.y = 0f;
                float dSq = toRoad.sqrMagnitude;
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    bestToRoad = toRoad;
                    found = true;
                }
            }

            if (!found || bestToRoad.sqrMagnitude < 0.01f) return false;
            Vector3 dir = bestToRoad.normalized;
            angleRad = Mathf.Atan2(-dir.x, dir.z);
            return true;
        }

        private static byte CreateAndPaintDistrict(string name, float minX, float minZ, float maxX, float maxZ)
        {
            DistrictManager dm = Singleton<DistrictManager>.instance;
            byte distId;
            if (!dm.CreateDistrict(out distId)) return 0;

            float rMinX = Mathf.Min(minX, maxX);
            float rMaxX = Mathf.Max(minX, maxX);
            float rMinZ = Mathf.Min(minZ, maxZ);
            float rMaxZ = Mathf.Max(minZ, maxZ);

            int res = DistrictManager.DISTRICTGRID_RESOLUTION;
            float cellSize = DistrictManager.DISTRICTGRID_CELL_SIZE;
            float half = res * cellSize * 0.5f;

            int gxMin = Mathf.Clamp(Mathf.FloorToInt((rMinX + half) / cellSize), 0, res - 1);
            int gxMax = Mathf.Clamp(Mathf.CeilToInt((rMaxX + half) / cellSize), 0, res - 1);
            int gzMin = Mathf.Clamp(Mathf.FloorToInt((rMinZ + half) / cellSize), 0, res - 1);
            int gzMax = Mathf.Clamp(Mathf.CeilToInt((rMaxZ + half) / cellSize), 0, res - 1);

            for (int gz = gzMin; gz <= gzMax; gz++)
            {
                for (int gx = gxMin; gx <= gxMax; gx++)
                {
                    DistrictManager.Cell cell = new DistrictManager.Cell();
                    cell.m_district1 = distId;
                    cell.m_alpha1 = 255;
                    dm.ModifyCell(gx, gz, cell);
                }
            }

            dm.AreaModified(gxMin, gzMin, gxMax, gzMax, true);
            dm.StartCoroutine(dm.SetDistrictName(distId, name));
            return distId;
        }
    }
}
