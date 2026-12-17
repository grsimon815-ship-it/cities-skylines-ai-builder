using System;
using System.Collections.Generic;
using System.Text;
using ColossalFramework;
using UnityEngine;

namespace AIBuilder
{
    /// <summary>
    /// Procedural urban engineering engine inside CS1 that generates a unique street network every time,
    /// supports small/medium/large (100+ buildings) districts, and supplies self-healing repair routines
    /// for InfrastructureWatchdog.
    /// </summary>
    public static class LocalArchitect
    {
        public static void ExecuteActionsAsync(JsonArray actions, bool needMoney, Action<string> onDone)
        {
            if (actions == null || actions.Count == 0)
            {
                if (onDone != null) onDone(string.Empty);
                return;
            }

            Singleton<SimulationManager>.instance.AddAction("AIBuilder_LocalArchitect", delegate
            {
                StringBuilder report = new StringBuilder();
                bool builtSomething = false;

                for (int i = 0; i < actions.Count; i++)
                {
                    JsonObject act = actions[i] as JsonObject;
                    if (act == null) continue;
                    string type = act.GetString("type", "").ToLowerInvariant();
                    if (type == "chat_only" || string.IsNullOrEmpty(type)) continue;

                    string msg = RunSingleActionOnSimThread(type, act, needMoney);
                    if (!string.IsNullOrEmpty(msg))
                    {
                        if (report.Length > 0) report.Append(" ");
                        report.Append(msg);
                    }
                    if (type == "build_district" || type == "connect_roads" || type == "fix_utilities" || type == "add_services")
                    {
                        builtSomething = true;
                    }
                }

                if (builtSomething && InfrastructureWatchdog.Instance != null)
                {
                    InfrastructureWatchdog.Instance.TriggerPostBuildVerification();
                }

                if (onDone != null) onDone(report.ToString());
            });
        }

        private static string RunSingleActionOnSimThread(string type, JsonObject act, bool needMoney)
        {
            try
            {
                if (type == "undo") return DistrictBuilder.UndoLastSync();
                if (type == "fix_roads") return FixRoadNotConnectedBuildings(needMoney);
                if (type == "fix_utilities")
                {
                    bool wantW = act.GetBool("water", true);
                    bool wantP = act.GetBool("power", true);
                    return FixUtilitiesOnSimThread(wantW, wantP, needMoney);
                }
                if (type == "connect_roads") return ConnectOpenRoadsInArea(needMoney);
                if (type == "add_services") return AddRequestedServices(act.GetArray("items"), needMoney);
                if (type == "build_district") return BuildProceduralDistrictInArea(act, needMoney);
                if (type == "verify_all")
                {
                    if (InfrastructureWatchdog.Instance != null)
                    {
                        InfrastructureWatchdog.Instance.RunImmediateCheck();
                    }
                    return "Запущена полная проверка всех зданий города (дороги, вода, канализация, свет).";
                }
                return "Неизвестное действие: " + type;
            }
            catch (Exception ex)
            {
                Debug.LogError("[AIBuilder] LocalArchitect error: " + ex);
                return "Ошибка выполнения (" + type + "): " + ex.Message;
            }
        }

        private static void GetActiveBounds(out float minX, out float maxX, out float minZ, out float maxZ)
        {
            SelectedAreaData sel = AreaSelectTool.CurrentSelection;
            if (sel != null && sel.HasSelection)
            {
                minX = sel.MinX; maxX = sel.MaxX;
                minZ = sel.MinZ; maxZ = sel.MaxZ;
            }
            else
            {
                Vector3 c = ToolsModifierControl.cameraController != null
                    ? ToolsModifierControl.cameraController.m_targetPosition
                    : Vector3.zero;
                minX = c.x - 440f; maxX = c.x + 440f;
                minZ = c.z - 400f; maxZ = c.z + 400f;
            }
        }

        private static bool IsDryUnlocked(float x, float z)
        {
            GameAreaManager gam = Singleton<GameAreaManager>.instance;
            if (gam.PointOutOfArea(new Vector3(x, 0f, z))) return false;

            TerrainManager tm = Singleton<TerrainManager>.instance;
            float th, wh;
            Vector3 vel, norm;
            if (tm.SampleWaterData(new Vector2(x, z), out th, out wh, out vel, out norm))
            {
                if (wh > th + 0.1f) return false;
            }
            return true;
        }

        private static bool IsClearOfRoads(float x, float z, float minClearance)
        {
            NetManager nm = Singleton<NetManager>.instance;
            for (ushort si = 1; si < NetManager.MAX_SEGMENT_COUNT; si++)
            {
                NetSegment s = nm.m_segments.m_buffer[si];
                if ((s.m_flags & NetSegment.Flags.Created) == 0 || (s.m_flags & NetSegment.Flags.Deleted) != 0) continue;
                if (s.Info == null || !(s.Info.m_netAI is RoadAI)) continue;
                Vector3 cp, dir;
                s.GetClosestPositionAndDirection(new Vector3(x, 0f, z), out cp, out dir);
                float d = Vector2.Distance(new Vector2(cp.x, cp.z), new Vector2(x, z));
                if (d < s.Info.m_halfWidth + minClearance) return false;
            }
            return true;
        }

        private static bool FindBestBuildableCenter(float minX, float maxX, float minZ, float maxZ, float reqW, float reqD, out float bestCx, out float bestCz)
        {
            bestCx = (minX + maxX) * 0.5f;
            bestCz = (minZ + maxZ) * 0.5f;

            float halfW = reqW * 0.5f;
            float halfD = reqD * 0.5f;
            float startX = Mathf.Min(minX + halfW, maxX - halfW);
            float endX = Mathf.Max(minX + halfW, maxX - halfW);
            float startZ = Mathf.Min(minZ + halfD, maxZ - halfD);
            float endZ = Mathf.Max(minZ + halfD, maxZ - halfD);

            TerrainManager tm = Singleton<TerrainManager>.instance;
            NetManager nm = Singleton<NetManager>.instance;
            BuildingManager bm = Singleton<BuildingManager>.instance;

            float bestScore = float.MaxValue;
            bool foundAny = false;

            const int steps = 8;
            for (int iz = 0; iz <= steps; iz++)
            {
                float cz = Mathf.Lerp(startZ, endZ, iz / (float)steps);
                for (int ix = 0; ix <= steps; ix++)
                {
                    float cx = Mathf.Lerp(startX, endX, ix / (float)steps);

                    float hMin = float.MaxValue;
                    float hMax = float.MinValue;
                    bool dry = true;
                    for (int sz = -2; sz <= 2 && dry; sz++)
                    {
                        for (int sx = -2; sx <= 2; sx++)
                        {
                            float px = cx + sx * (halfW * 0.45f);
                            float pz = cz + sz * (halfD * 0.45f);
                            if (!IsDryUnlocked(px, pz)) { dry = false; break; }
                            float h = tm.SampleDetailHeightSmooth(new Vector3(px, 0f, pz));
                            if (h < hMin) hMin = h;
                            if (h > hMax) hMax = h;
                        }
                    }
                    if (!dry) continue;

                    float slope = hMax - hMin;
                    if (slope > 34f) continue;

                    int obstacles = 0;
                    for (ushort bi = 1; bi < BuildingManager.MAX_BUILDING_COUNT; bi++)
                    {
                        Building b = bm.m_buildings.m_buffer[bi];
                        if ((b.m_flags & Building.Flags.Created) == 0 || (b.m_flags & Building.Flags.Deleted) != 0) continue;
                        if (Mathf.Abs(b.m_position.x - cx) < halfW && Mathf.Abs(b.m_position.z - cz) < halfD)
                        {
                            obstacles++;
                        }
                    }

                    int roadCross = 0;
                    for (ushort si = 1; si < NetManager.MAX_SEGMENT_COUNT; si++)
                    {
                        NetSegment s = nm.m_segments.m_buffer[si];
                        if ((s.m_flags & NetSegment.Flags.Created) == 0 || (s.m_flags & NetSegment.Flags.Deleted) != 0) continue;
                        if (s.Info == null || !(s.Info.m_netAI is RoadAI)) continue;
                        Vector3 mp = s.m_middlePosition;
                        if (Mathf.Abs(mp.x - cx) < halfW * 0.9f && Mathf.Abs(mp.z - cz) < halfD * 0.9f)
                        {
                            roadCross++;
                        }
                    }

                    float score = slope + obstacles * 22f + roadCross * 35f;
                    if (score < bestScore)
                    {
                        bestScore = score;
                        bestCx = cx;
                        bestCz = cz;
                        foundAny = true;
                    }
                }
            }
            return foundAny;
        }

        // =====================================================================
        // Watchdog Targeted Self-Healing Routines (called on simulation thread)
        // =====================================================================

        public static string RepairDisconnectedRoadsSync(List<ProblemBuildingInfo> roadProblems, bool needMoney)
        {
            BuildingManager bm = Singleton<BuildingManager>.instance;
            NetManager nm = Singleton<NetManager>.instance;

            JsonArray removeIds = new JsonArray();
            JsonArray replaceBuildings = new JsonArray();
            JsonArray roads = new JsonArray();

            for (int i = 0; i < roadProblems.Count; i++)
            {
                ProblemBuildingInfo pb = roadProblems[i];
                Building b = bm.m_buildings.m_buffer[pb.Id];
                if ((b.m_flags & Building.Flags.Created) == 0 || (b.m_flags & Building.Flags.Deleted) != 0) continue;
                BuildingInfo info = b.Info;
                if (info == null) continue;

                if (info.m_placementStyle == ItemClass.Placement.Manual)
                {
                    Vector3 snappedPos;
                    float angleRad;
                    if (DistrictBuilder.TryFindClearRoadsideSpot(b.m_position, info, 450f, pb.Id, out snappedPos, out angleRad))
                    {
                        removeIds.Add((int)pb.Id);
                        JsonObject bo = new JsonObject();
                        bo["prefab"] = info.name;
                        bo["pos"] = new JsonArray { snappedPos.x, snappedPos.z };
                        bo["angleDeg"] = angleRad * Mathf.Rad2Deg;
                        bo["autoFaceRoad"] = false;
                        bo["snapToRoad"] = false;
                        replaceBuildings.Add(bo);
                        continue;
                    }
                }

                {
                    // Find nearest pedestrian street and run a short spur close to the building
                    float bestDist = 140f;
                    Vector3 bestClosest = Vector3.zero;
                    bool found = false;
                    for (ushort si = 1; si < NetManager.MAX_SEGMENT_COUNT; si++)
                    {
                        NetSegment s = nm.m_segments.m_buffer[si];
                        if ((s.m_flags & NetSegment.Flags.Created) == 0 || (s.m_flags & NetSegment.Flags.Deleted) != 0) continue;
                        if (s.Info == null || !(s.Info.m_netAI is RoadAI) || !s.Info.m_hasPedestrianLanes) continue;
                        Vector3 cp, dir;
                        s.GetClosestPositionAndDirection(b.m_position, out cp, out dir);
                        float d = Vector2.Distance(new Vector2(cp.x, cp.z), new Vector2(b.m_position.x, b.m_position.z));
                        if (d < bestDist && d > 16f)
                        {
                            bestDist = d;
                            bestClosest = cp;
                            found = true;
                        }
                    }
                    if (found)
                    {
                        Vector3 dir = (b.m_position - bestClosest);
                        dir.y = 0f;
                        if (dir.sqrMagnitude > 1f)
                        {
                            dir.Normalize();
                            float stopDist = Mathf.Max(14f, bestDist - 20f);
                            Vector3 endPt = bestClosest + dir * stopDist;
                            // Prefer narrow Gravel Road spur to avoid colliding with adjacent houses
                            AddRoad(roads, "Gravel Road", bestClosest.x, bestClosest.z, endPt.x, endPt.z, 0f, 0f, true);
                        }
                    }
                }
            }

            if (removeIds.Count == 0 && roads.Count == 0) return null;

            JsonObject plan = new JsonObject();
            if (removeIds.Count > 0)
            {
                plan["removeBuildings"] = removeIds;
                plan["buildings"] = replaceBuildings;
            }
            if (roads.Count > 0)
            {
                plan["roads"] = FilterValidRoadsViaDryRun(roads);
            }
            JsonObject res = DistrictBuilder.ExecutePlanSync(plan, false, needMoney);
            return string.Format("Дороги исправлены для {0} зд. ({1})", removeIds.Count + roads.Count, res.GetString("summary", ""));
        }

        public static string RepairUnwateredBuildingsSync(List<ProblemBuildingInfo> waterProblems, bool needMoney)
        {
            NetManager nm = Singleton<NetManager>.instance;
            JsonArray roads = new JsonArray();
            JsonArray buildings = new JsonArray();

            // Cluster problems & connect each cluster to nearest pipe node (or add Water Tower / Water Outlet)
            bool needCapacityTower = false;
            bool needCapacitySewage = false;

            for (int i = 0; i < waterProblems.Count; i++)
            {
                ProblemBuildingInfo pb = waterProblems[i];
                if ((pb.Problems & Notification.Problem1.Water) != 0) needCapacityTower = true;
                if ((pb.Problems & Notification.Problem1.Sewage) != 0) needCapacitySewage = true;

                // Find nearest Water Pipe segment within 90m
                float bestPipeDist = float.MaxValue;
                Vector3 bestPipePt = Vector3.zero;
                for (ushort si = 1; si < NetManager.MAX_SEGMENT_COUNT; si++)
                {
                    NetSegment s = nm.m_segments.m_buffer[si];
                    if ((s.m_flags & NetSegment.Flags.Created) == 0 || (s.m_flags & NetSegment.Flags.Deleted) != 0) continue;
                    if (s.Info == null || s.Info.name != "Water Pipe") continue;
                    Vector3 cp, dir;
                    s.GetClosestPositionAndDirection(new Vector3(pb.X, 0f, pb.Z), out cp, out dir);
                    float d = Vector2.Distance(new Vector2(cp.x, cp.z), new Vector2(pb.X, pb.Z));
                    if (d < bestPipeDist) { bestPipeDist = d; bestPipePt = cp; }
                }

                if (bestPipeDist > 85f)
                {
                    if (bestPipeDist < 420f)
                    {
                        AddPipe(roads, bestPipePt.x, bestPipePt.z, pb.X, pb.Z);
                    }
                    else
                    {
                        // Far isolated area: drop a new Water Tower + pipe right beside it
                        float tx = pb.X - 24f;
                        float tz = pb.Z;
                        if (!IsDryUnlocked(tx, tz)) { tx = pb.X; tz = pb.Z; }
                        JsonObject wt = new JsonObject();
                        wt["prefab"] = "Water Tower";
                        wt["pos"] = new JsonArray { tx, tz };
                        wt["autoFaceRoad"] = false;
                        wt["snapToRoad"] = false;
                        buildings.Add(wt);
                        AddPipe(roads, tx, tz, pb.X, pb.Z);
                    }
                }
                else
                {
                    // Pipe already exists nearby but building still has Water/Sewage problem -> needs more supply/treatment!
                    if ((pb.Problems & Notification.Problem1.WaterNotConnected) == 0) needCapacityTower = true;
                    if ((pb.Problems & Notification.Problem1.Sewage) != 0) needCapacitySewage = true;
                }

                if (roads.Count >= 6) break;
            }

            if (needCapacityTower)
            {
                ProblemBuildingInfo sample = waterProblems[0];
                float fx, fz;
                if (FindBestBuildableCenter(sample.X - 220f, sample.X + 220f, sample.Z - 220f, sample.Z + 220f, 32f, 32f, out fx, out fz))
                {
                    JsonObject wt = new JsonObject();
                    wt["prefab"] = "Water Tower";
                    wt["pos"] = new JsonArray { fx, fz };
                    wt["autoFaceRoad"] = false;
                    wt["snapToRoad"] = false;
                    buildings.Add(wt);
                    ConnectPointToNearestPipe(roads, fx, fz);
                }
            }

            if (needCapacitySewage)
            {
                ProblemBuildingInfo sample = waterProblems[0];
                float sx, sz;
                if (TryFindShorePoint(sample.X - 450f, sample.X + 450f, sample.Z - 450f, sample.Z + 450f, out sx, out sz))
                {
                    JsonObject wo = new JsonObject();
                    wo["prefab"] = "Water Outlet";
                    wo["pos"] = new JsonArray { sx, sz };
                    wo["autoFaceRoad"] = false;
                    wo["snapToRoad"] = false;
                    buildings.Add(wo);
                    ConnectPointToNearestPipe(roads, sx, sz);
                }
            }

            if (roads.Count == 0 && buildings.Count == 0) return null;

            JsonObject plan = new JsonObject();
            plan["roads"] = FilterValidRoadsViaDryRun(roads);
            plan["buildings"] = buildings;
            JsonObject res = DistrictBuilder.ExecutePlanSync(plan, false, needMoney);
            return "Вода/канализация: " + res.GetString("summary", "");
        }

        private static void ConnectPointToNearestPipe(JsonArray roads, float x, float z)
        {
            NetManager nm = Singleton<NetManager>.instance;
            float bestD = 500f;
            Vector3 bestPt = Vector3.zero;
            bool found = false;

            for (ushort si = 1; si < NetManager.MAX_SEGMENT_COUNT; si++)
            {
                NetSegment s = nm.m_segments.m_buffer[si];
                if ((s.m_flags & NetSegment.Flags.Created) == 0 || (s.m_flags & NetSegment.Flags.Deleted) != 0) continue;
                if (s.Info == null || s.Info.name != "Water Pipe") continue;
                Vector3 cp, dir;
                s.GetClosestPositionAndDirection(new Vector3(x, 0f, z), out cp, out dir);
                float d = Vector2.Distance(new Vector2(cp.x, cp.z), new Vector2(x, z));
                if (d < bestD && d > 8f) { bestD = d; bestPt = cp; found = true; }
            }

            if (found)
            {
                AddPipe(roads, x, z, bestPt.x, bestPt.z);
            }
        }

        public static string RepairUnpoweredBuildingsSync(List<ProblemBuildingInfo> powerProblems, bool needMoney)
        {
            BuildingManager bm = Singleton<BuildingManager>.instance;
            JsonArray roads = new JsonArray();
            JsonArray buildings = new JsonArray();

            ProblemBuildingInfo target = powerProblems[0];
            bool gridLowPower = (target.Problems & Notification.Problem1.Electricity) != 0 &&
                                (target.Problems & Notification.Problem1.ElectricityNotConnected) == 0;

            // Find nearest powered building
            float bestPoweredDist = 380f;
            Vector3 poweredPt = Vector3.zero;
            bool foundPowered = false;

            if (!gridLowPower)
            {
                for (ushort i = 1; i < BuildingManager.MAX_BUILDING_COUNT; i++)
                {
                    Building b = bm.m_buildings.m_buffer[i];
                    if ((b.m_flags & Building.Flags.Created) == 0 || (b.m_flags & Building.Flags.Deleted) != 0) continue;
                    if ((b.m_problems.m_Problems1 & (Notification.Problem1.Electricity | Notification.Problem1.ElectricityNotConnected)) != 0) continue;
                    if (b.Info == null || b.Info.m_class == null) continue;
                    if (b.Info.m_class.m_service == ItemClass.Service.Beautification && b.Info.name.IndexOf("Rock", StringComparison.OrdinalIgnoreCase) >= 0) continue;

                    float d = Vector2.Distance(new Vector2(b.m_position.x, b.m_position.z), new Vector2(target.X, target.Z));
                    if (d > 48f && d < bestPoweredDist)
                    {
                        bestPoweredDist = d;
                        poweredPt = b.m_position;
                        foundPowered = true;
                    }
                }
            }

            if (foundPowered && !gridLowPower)
            {
                float sx, sz, ex, ez;
                FindClearNonRoadPointNear(poweredPt.x, poweredPt.z, out sx, out sz);
                FindClearNonRoadPointNear(target.X, target.Z, out ex, out ez);
                JsonObject line = new JsonObject();
                line["prefab"] = "Power Line";
                line["start"] = new JsonArray { sx, sz };
                line["end"] = new JsonArray { ex, ez };
                line["snap"] = false;
                roads.Add(line);
            }
            else
            {
                // Add generation capacity right beside the unpowered cluster
                float gx, gz;
                if (FindBestBuildableCenter(target.X - 200f, target.X + 200f, target.Z - 200f, target.Z + 200f, 95f, 95f, out gx, out gz))
                {
                    bool largeGen = powerProblems.Count > 10 || gridLowPower;
                    JsonObject gen = new JsonObject();
                    gen["prefab"] = largeGen ? "Solar Power Plant" : "Advanced Wind Turbine";
                    gen["pos"] = new JsonArray { gx, gz };
                    gen["autoFaceRoad"] = largeGen;
                    gen["snapToRoad"] = largeGen;
                    buildings.Add(gen);

                    float ex, ez;
                    FindClearNonRoadPointNear(target.X, target.Z, out ex, out ez);
                    if (Vector2.Distance(new Vector2(gx, gz), new Vector2(ex, ez)) > 55f)
                    {
                        JsonObject line = new JsonObject();
                        line["prefab"] = "Power Line";
                        line["start"] = new JsonArray { gx, gz };
                        line["end"] = new JsonArray { ex, ez };
                        line["snap"] = false;
                        roads.Add(line);
                    }
                }
            }

            if (roads.Count == 0 && buildings.Count == 0) return null;

            JsonObject plan = new JsonObject();
            plan["roads"] = FilterValidRoadsViaDryRun(roads);
            plan["buildings"] = buildings;
            JsonObject res = DistrictBuilder.ExecutePlanSync(plan, false, needMoney);
            return "Электричество: " + res.GetString("summary", "");
        }

        private static void FindClearNonRoadPointNear(float tx, float tz, out float ox, out float oz)
        {
            ox = tx; oz = tz;
            for (int r = 18; r <= 44; r += 12)
            {
                for (int a = 0; a < 8; a++)
                {
                    float ang = a * (Mathf.PI * 0.25f);
                    float cx = tx + Mathf.Cos(ang) * r;
                    float cz = tz + Mathf.Sin(ang) * r;
                    if (IsDryUnlocked(cx, cz) && IsClearOfRoads(cx, cz, 12f))
                    {
                        ox = cx; oz = cz;
                        return;
                    }
                }
            }
        }

        // =====================================================================
        // User Action Handlers
        // =====================================================================

        private static string FixRoadNotConnectedBuildings(bool needMoney)
        {
            BuildingManager bm = Singleton<BuildingManager>.instance;
            NetManager nm = Singleton<NetManager>.instance;
            List<ProblemBuildingInfo> list = new List<ProblemBuildingInfo>();

            for (ushort i = 1; i < BuildingManager.MAX_BUILDING_COUNT; i++)
            {
                Building b = bm.m_buildings.m_buffer[i];
                if ((b.m_flags & Building.Flags.Created) == 0 || (b.m_flags & Building.Flags.Deleted) != 0) continue;
                BuildingInfo info = b.Info;
                if (info == null) continue;

                bool hasProblem = (b.m_problems.m_Problems1 & Notification.Problem1.RoadNotConnected) != 0;
                bool misalignedManual = false;

                if (!hasProblem && info.m_placementStyle == ItemClass.Placement.Manual && info.m_placementMode == BuildingInfo.PlacementMode.Roadside)
                {
                    float bestDist = float.MaxValue;
                    float bestIdeal = 24f;
                    for (ushort si = 1; si < NetManager.MAX_SEGMENT_COUNT; si++)
                    {
                        NetSegment s = nm.m_segments.m_buffer[si];
                        if ((s.m_flags & NetSegment.Flags.Created) == 0 || (s.m_flags & NetSegment.Flags.Deleted) != 0) continue;
                        if (s.Info == null || !(s.Info.m_netAI is RoadAI) || !s.Info.m_hasPedestrianLanes) continue;
                        Vector3 cp, dir;
                        s.GetClosestPositionAndDirection(b.m_position, out cp, out dir);
                        float d = Vector2.Distance(new Vector2(cp.x, cp.z), new Vector2(b.m_position.x, b.m_position.z));
                        if (d < bestDist)
                        {
                            bestDist = d;
                            bestIdeal = s.Info.m_halfWidth + info.m_cellLength * 4.0f;
                        }
                    }
                    if (bestDist < 75f && Mathf.Abs(bestDist - bestIdeal) > 4.0f) misalignedManual = true;
                }

                if (hasProblem || misalignedManual)
                {
                    ProblemBuildingInfo pb = new ProblemBuildingInfo();
                    pb.Id = i; pb.Prefab = info.name; pb.X = b.m_position.x; pb.Z = b.m_position.z;
                    pb.Problems = b.m_problems.m_Problems1;
                    list.Add(pb);
                }
            }

            if (list.Count == 0)
            {
                return "Все здания уже имеют подъезд к дорогам — ничего исправлять не нужно.";
            }

            string msg = RepairDisconnectedRoadsSync(list, needMoney);
            CityDiagnostics.RecordAction("fix_roads(" + list.Count + ")", null);
            return msg ?? "Все здания уже подключены к дорогам.";
        }

        private static string FixUtilitiesOnSimThread(bool wantWater, bool wantPower, bool needMoney)
        {
            CitySnapshot snap = CityDiagnostics.CaptureSnapshot();
            float minX, maxX, minZ, maxZ;
            GetActiveBounds(out minX, out maxX, out minZ, out maxZ);

            bool needW = (wantWater && (snap.NoWaterCount > 0 || snap.NoSewageCount > 0 || snap.AreaWaterSources == 0 || snap.AreaPipes == 0))
                         || snap.NoWaterCount > 0 || snap.NoSewageCount > 0;
            bool needP = (wantPower && (snap.NoPowerCount > 0 || snap.AreaPowerSources == 0))
                         || snap.NoPowerCount > 0;

            if (!needW && !needP)
            {
                return "Вода, канализация и электричество в этой области уже проведены и работают без жалоб — повторно строить не нужно.";
            }

            JsonArray roads = new JsonArray();
            JsonArray buildings = new JsonArray();

            float wMinX = float.MaxValue, wMaxX = float.MinValue, wMinZ = float.MaxValue, wMaxZ = float.MinValue;
            int wCount = 0;
            float pSumX = 0f, pSumZ = 0f;
            int pCount = 0;

            for (int i = 0; i < snap.ProblemBuildings.Count; i++)
            {
                ProblemBuildingInfo pb = snap.ProblemBuildings[i];
                if ((pb.Problems & (Notification.Problem1.Water | Notification.Problem1.WaterNotConnected | Notification.Problem1.Sewage | Notification.Problem1.DirtyWater)) != 0)
                {
                    if (pb.X < wMinX) wMinX = pb.X;
                    if (pb.X > wMaxX) wMaxX = pb.X;
                    if (pb.Z < wMinZ) wMinZ = pb.Z;
                    if (pb.Z > wMaxZ) wMaxZ = pb.Z;
                    wCount++;
                }
                if ((pb.Problems & (Notification.Problem1.Electricity | Notification.Problem1.ElectricityNotConnected)) != 0)
                {
                    pSumX += pb.X;
                    pSumZ += pb.Z;
                    pCount++;
                }
            }

            if (wCount == 0) { wMinX = minX + 40f; wMaxX = maxX - 40f; wMinZ = minZ + 40f; wMaxZ = maxZ - 40f; }
            else { wMinX -= 40f; wMaxX += 40f; wMinZ -= 40f; wMaxZ += 40f; }

            if (wMaxX - wMinX > 900f) { float cx = (wMinX + wMaxX) * 0.5f; wMinX = cx - 420f; wMaxX = cx + 420f; }
            if (wMaxZ - wMinZ > 900f) { float cz = (wMinZ + wMaxZ) * 0.5f; wMinZ = cz - 420f; wMaxZ = cz + 420f; }

            if (needW) AddWaterGridPlan(roads, buildings, wMinX, wMaxX, wMinZ, wMaxZ, true);
            if (needP)
            {
                float px = pCount > 0 ? pSumX / pCount : (minX + maxX) * 0.5f;
                float pz = pCount > 0 ? pSumZ / pCount : (minZ + maxZ) * 0.5f;
                AddPowerPlan(roads, buildings, px, pz, pCount > 10);
            }

            JsonArray validRoads = FilterValidRoadsViaDryRun(roads);
            JsonObject plan = new JsonObject();
            plan["roads"] = validRoads;
            plan["buildings"] = buildings;

            JsonObject res = DistrictBuilder.ExecutePlanSync(plan, false, needMoney);
            CityDiagnostics.RecordAction("fix_utilities(w=" + needW + ",p=" + needP + ")", null);
            return res.GetString("summary", "Коммуникации обновлены.");
        }

        private static void AddWaterGridPlan(JsonArray roads, JsonArray buildings, float minX, float maxX, float minZ, float maxZ, bool includeShoreOutlet)
        {
            float spineX = minX - 24f;
            float midZ = (minZ + maxZ) * 0.5f;
            if (!IsDryUnlocked(spineX, midZ))
            {
                float fx, fz;
                if (FindBestBuildableCenter(minX - 60f, maxX + 60f, minZ - 60f, maxZ + 60f, 32f, 32f, out fx, out fz))
                {
                    spineX = fx; midZ = fz;
                }
            }

            JsonObject wt = new JsonObject();
            wt["prefab"] = "Water Tower";
            wt["pos"] = new JsonArray { spineX, midZ };
            wt["autoFaceRoad"] = false;
            wt["snapToRoad"] = false;
            buildings.Add(wt);

            if ((maxX - minX) * (maxZ - minZ) > 150000f && IsDryUnlocked(spineX, midZ + 28f))
            {
                JsonObject wt2 = new JsonObject();
                wt2["prefab"] = "Water Tower";
                wt2["pos"] = new JsonArray { spineX, midZ + 28f };
                wt2["autoFaceRoad"] = false;
                wt2["snapToRoad"] = false;
                buildings.Add(wt2);
            }

            if (includeShoreOutlet)
            {
                float shoreX, shoreZ;
                if (TryFindShorePoint(minX - 300f, maxX + 300f, minZ - 300f, maxZ + 300f, out shoreX, out shoreZ))
                {
                    JsonObject wo = new JsonObject();
                    wo["prefab"] = "Water Outlet";
                    wo["pos"] = new JsonArray { shoreX, shoreZ };
                    wo["autoFaceRoad"] = false;
                    wo["snapToRoad"] = false;
                    buildings.Add(wo);

                    AddPipe(roads, spineX, midZ, shoreX, shoreZ);
                }
            }

            int rows = Mathf.Max(2, Mathf.CeilToInt((maxZ - minZ) / 135f) + 1);
            float prevZ = midZ;
            float eastX = maxX + 18f;
            float prevEastZ = float.NaN;

            for (int r = 0; r < rows; r++)
            {
                float rz = Mathf.Lerp(minZ, maxZ, rows == 1 ? 0.5f : r / (float)(rows - 1));
                AddPipe(roads, spineX, prevZ, spineX, rz);
                AddPipe(roads, spineX, rz, eastX, rz);
                if (!float.IsNaN(prevEastZ))
                {
                    AddPipe(roads, eastX, prevEastZ, eastX, rz);
                }
                prevZ = rz;
                prevEastZ = rz;
            }
        }

        private static void AddPowerPlan(JsonArray roads, JsonArray buildings, float targetX, float targetZ, bool highCapacity)
        {
            float genX, genZ;
            if (!FindBestBuildableCenter(targetX - 240f, targetX + 240f, targetZ - 240f, targetZ + 240f, 95f, 95f, out genX, out genZ))
            {
                genX = targetX - 80f; genZ = targetZ;
            }

            if (highCapacity)
            {
                JsonObject solar = new JsonObject();
                solar["prefab"] = "Solar Power Plant";
                solar["pos"] = new JsonArray { genX, genZ };
                solar["autoFaceRoad"] = true;
                solar["snapToRoad"] = true;
                buildings.Add(solar);
            }
            else
            {
                JsonObject turbine = new JsonObject();
                turbine["prefab"] = "Advanced Wind Turbine";
                turbine["pos"] = new JsonArray { genX, genZ };
                turbine["autoFaceRoad"] = false;
                turbine["snapToRoad"] = false;
                buildings.Add(turbine);
            }

            float ex, ez;
            FindClearNonRoadPointNear(targetX, targetZ, out ex, out ez);
            if (Vector2.Distance(new Vector2(genX, genZ), new Vector2(ex, ez)) > 55f)
            {
                JsonObject line = new JsonObject();
                line["prefab"] = "Power Line";
                line["start"] = new JsonArray { genX, genZ };
                line["end"] = new JsonArray { ex, ez };
                line["snap"] = false;
                roads.Add(line);
            }
        }

        private static bool TryFindShorePoint(float minX, float maxX, float minZ, float maxZ, out float sx, out float sz)
        {
            sx = 0f; sz = 0f;
            TerrainManager tm = Singleton<TerrainManager>.instance;
            GameAreaManager gam = Singleton<GameAreaManager>.instance;

            const int n = 18;
            for (int iz = 0; iz <= n; iz++)
            {
                float z = Mathf.Lerp(minZ, maxZ, iz / (float)n);
                for (int ix = 0; ix <= n; ix++)
                {
                    float x = Mathf.Lerp(minX, maxX, ix / (float)n);
                    if (gam.PointOutOfArea(new Vector3(x, 0f, z))) continue;
                    float th, wh;
                    Vector3 vel, norm;
                    if (tm.SampleWaterData(new Vector2(x, z), out th, out wh, out vel, out norm))
                    {
                        if (wh > th + 0.3f && wh - th < 8.0f) { sx = x; sz = z; return true; }
                    }
                }
            }
            return false;
        }

        private sealed class RoadStubInfo
        {
            public ushort NodeId;
            public Vector3 Pos;
            public Vector3 OutgoingDir;
            public bool IsHighway;
            public bool IsIncomingEnd;
            public string Prefab;
        }

        private static string ConnectOpenRoadsInArea(bool needMoney)
        {
            float minX, maxX, minZ, maxZ;
            GetActiveBounds(out minX, out maxX, out minZ, out maxZ);

            NetManager nm = Singleton<NetManager>.instance;
            List<RoadStubInfo> stubs = new List<RoadStubInfo>();

            for (ushort i = 1; i < NetManager.MAX_NODE_COUNT; i++)
            {
                NetNode n = nm.m_nodes.m_buffer[i];
                if ((n.m_flags & NetNode.Flags.Created) == 0 || (n.m_flags & NetNode.Flags.Deleted) != 0) continue;
                if (n.Info == null || !(n.Info.m_netAI is RoadAI)) continue;
                if (n.m_position.x < minX - 100f || n.m_position.x > maxX + 100f ||
                    n.m_position.z < minZ - 100f || n.m_position.z > maxZ + 100f) continue;

                int segCount = 0;
                ushort singleSeg = 0;
                for (int k = 0; k < 8; k++)
                {
                    ushort sid = n.GetSegment(k);
                    if (sid != 0) { segCount++; singleSeg = sid; }
                }
                if (segCount != 1 || singleSeg == 0) continue;

                NetSegment seg = nm.m_segments.m_buffer[singleSeg];
                ushort otherId = seg.m_startNode == i ? seg.m_endNode : seg.m_startNode;
                Vector3 otherPos = nm.m_nodes.m_buffer[otherId].m_position;
                Vector3 outDir = n.m_position - otherPos;
                outDir.y = 0f;
                if (outDir.sqrMagnitude < 0.01f) outDir = Vector3.forward;
                else outDir.Normalize();

                RoadStubInfo info = new RoadStubInfo();
                info.NodeId = i;
                info.Pos = n.m_position;
                info.OutgoingDir = outDir;
                info.IsHighway = !n.Info.m_hasPedestrianLanes;
                info.IsIncomingEnd = (seg.m_endNode == i);
                info.Prefab = n.Info.name;
                stubs.Add(info);
            }

            if (stubs.Count == 0)
            {
                return "В выделенной области нет свободных концов дорог для соединения.";
            }

            JsonArray roads = new JsonArray();
            HashSet<ushort> used = new HashSet<ushort>();
            int pairsBuilt = 0;

            if (stubs.Count == 1)
            {
                // Connect single dead-end stub to the nearest other road segment in the area
                RoadStubInfo a = stubs[0];
                float bestDist = 450f;
                Vector3 bestPt = Vector3.zero;
                Vector3 bestDir = a.OutgoingDir;
                bool foundOther = false;
                for (ushort si = 1; si < NetManager.MAX_SEGMENT_COUNT; si++)
                {
                    NetSegment s = nm.m_segments.m_buffer[si];
                    if ((s.m_flags & NetSegment.Flags.Created) == 0 || (s.m_flags & NetSegment.Flags.Deleted) != 0) continue;
                    if (s.Info == null || !(s.Info.m_netAI is RoadAI)) continue;
                    if (s.m_startNode == a.NodeId || s.m_endNode == a.NodeId) continue;
                    Vector3 mp = s.m_middlePosition;
                    if (mp.x < minX - 100f || mp.x > maxX + 100f || mp.z < minZ - 100f || mp.z > maxZ + 100f) continue;
                    float d = Vector2.Distance(new Vector2(a.Pos.x, a.Pos.z), new Vector2(mp.x, mp.z));
                    if (d >= 24f && d < bestDist)
                    {
                        bestDist = d;
                        bestPt = mp;
                        bestDir = (mp - a.Pos);
                        bestDir.y = 0f;
                        if (bestDir.sqrMagnitude > 0.01f) bestDir.Normalize();
                        else bestDir = a.OutgoingDir;
                        foundOther = true;
                    }
                }
                if (foundOther)
                {
                    AddSmoothSplineWithBridge(roads, a.Prefab, a.Pos, a.OutgoingDir, bestPt, bestDir);
                    pairsBuilt++;
                }
            }

            // First pass: one-way highway directional pairs (allow gentle angles too)
            for (int i = 0; i < stubs.Count; i++)
            {
                RoadStubInfo a = stubs[i];
                if (!a.IsHighway || !a.IsIncomingEnd || used.Contains(a.NodeId)) continue;

                RoadStubInfo bestB = null;
                float bestScore = float.MaxValue;
                for (int j = 0; j < stubs.Count; j++)
                {
                    if (i == j) continue;
                    RoadStubInfo b = stubs[j];
                    if (!b.IsHighway || b.IsIncomingEnd || used.Contains(b.NodeId)) continue;

                    float d = Vector2.Distance(new Vector2(a.Pos.x, a.Pos.z), new Vector2(b.Pos.x, b.Pos.z));
                    if (d < 40f) continue;

                    Vector3 ab = (b.Pos - a.Pos);
                    ab.y = 0f; ab.Normalize();
                    float alignA = Vector3.Dot(a.OutgoingDir, ab);
                    float alignB = Vector3.Dot(b.OutgoingDir, -ab);
                    if (alignA < -0.35f || alignB < -0.35f) continue;

                    float score = d - (alignA + alignB) * 120f;
                    if (score < bestScore) { bestScore = score; bestB = b; }
                }

                if (bestB != null)
                {
                    used.Add(a.NodeId); used.Add(bestB.NodeId);
                    AddSmoothSplineWithBridge(roads, a.Prefab, a.Pos, a.OutgoingDir, bestB.Pos, -bestB.OutgoingDir);
                    pairsBuilt++;
                }
            }

            // Second pass: urban streets or any remaining pair of stubs
            for (int i = 0; i < stubs.Count; i++)
            {
                RoadStubInfo a = stubs[i];
                if (used.Contains(a.NodeId)) continue;

                RoadStubInfo bestB = null;
                float bestDist = float.MaxValue;
                for (int j = i + 1; j < stubs.Count; j++)
                {
                    RoadStubInfo b = stubs[j];
                    if (used.Contains(b.NodeId)) continue;
                    if (a.IsHighway && b.IsHighway && a.IsIncomingEnd == b.IsIncomingEnd) continue;
                    float d = Vector2.Distance(new Vector2(a.Pos.x, a.Pos.z), new Vector2(b.Pos.x, b.Pos.z));
                    if (d >= 24f && d < bestDist) { bestDist = d; bestB = b; }
                }

                if (bestB != null)
                {
                    used.Add(a.NodeId); used.Add(bestB.NodeId);
                    string usePrefab = !a.IsHighway ? a.Prefab : (!bestB.IsHighway ? bestB.Prefab : a.Prefab);
                    AddSmoothSplineWithBridge(roads, usePrefab, a.Pos, a.OutgoingDir, bestB.Pos, -bestB.OutgoingDir);
                    pairsBuilt++;
                    if (pairsBuilt >= 4) break;
                }
            }

            if (roads.Count == 0 && stubs.Count >= 2)
            {
                RoadStubInfo s0 = stubs[0];
                RoadStubInfo s1 = stubs[1];
                string pref = !s0.IsHighway ? s0.Prefab : s1.Prefab;
                AddSmoothSplineWithBridge(roads, pref, s0.Pos, s0.OutgoingDir, s1.Pos, -s1.OutgoingDir);
            }

            if (roads.Count == 0)
            {
                return "Не удалось построить соединение между найденными дорогами в области.";
            }

            JsonArray valid = FilterValidRoadsViaDryRun(roads);
            JsonObject plan = new JsonObject();
            plan["roads"] = valid;
            JsonObject res = DistrictBuilder.ExecutePlanSync(plan, false, needMoney);
            CityDiagnostics.RecordAction("connect_roads", null);
            return res.GetString("summary", "Дороги соединены.");
        }

        private static void AddSmoothSplineWithBridge(JsonArray roads, string prefab, Vector3 p0, Vector3 dir0, Vector3 p1, Vector3 dir1)
        {
            TerrainManager tm = Singleton<TerrainManager>.instance;
            float dist = Vector2.Distance(new Vector2(p0.x, p0.z), new Vector2(p1.x, p1.z));
            int steps = Mathf.Clamp(Mathf.CeilToInt(dist / 160f), 1, 14);

            Vector3 t0 = dir0.normalized * (dist * 0.42f);
            Vector3 t1 = dir1.normalized * (dist * 0.42f);
            Vector3 c1 = p0 + t0;
            Vector3 c2 = p1 - t1;

            float yStart = tm.SampleDetailHeightSmooth(new Vector3(p0.x, 0f, p0.z));
            float yEnd = tm.SampleDetailHeightSmooth(new Vector3(p1.x, 0f, p1.z));

            for (int i = 0; i < steps; i++)
            {
                float u0 = i / (float)steps;
                float u1 = (i + 1) / (float)steps;
                float um = (u0 + u1) * 0.5f;

                Vector3 a = EvalCubic(p0, c1, c2, p1, u0);
                Vector3 b = EvalCubic(p0, c1, c2, p1, u1);
                Vector3 m = EvalCubic(p0, c1, c2, p1, um);

                float ga = tm.SampleDetailHeightSmooth(new Vector3(a.x, 0f, a.z));
                float gb = tm.SampleDetailHeightSmooth(new Vector3(b.x, 0f, b.z));
                float gm = tm.SampleDetailHeightSmooth(new Vector3(m.x, 0f, m.z));

                float deckA = Mathf.Max(ga, Mathf.Lerp(yStart, yEnd, u0));
                float deckB = Mathf.Max(gb, Mathf.Lerp(yStart, yEnd, u1));
                float deckM = Mathf.Max(gm, Mathf.Lerp(yStart, yEnd, um));

                JsonObject seg = new JsonObject();
                seg["prefab"] = prefab;
                seg["start"] = new JsonArray { a.x, a.z };
                seg["mid"] = new JsonArray { m.x, m.z };
                seg["end"] = new JsonArray { b.x, b.z };
                seg["startElev"] = Mathf.Max(0f, deckA - ga);
                seg["endElev"] = Mathf.Max(0f, deckB - gb);
                if (deckA > ga + 2f) seg["startY"] = deckA;
                if (deckM > gm + 2f) seg["midY"] = deckM;
                if (deckB > gb + 2f) seg["endY"] = deckB;
                seg["snap"] = true;
                seg["snapDistance"] = 10f;
                roads.Add(seg);
            }
        }

        private static Vector3 EvalCubic(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, float t)
        {
            float u = 1f - t;
            return (u * u * u) * p0 + (3f * u * u * t) * p1 + (3f * u * t * t) * p2 + (t * t * t) * p3;
        }

        private static string AddRequestedServices(JsonArray items, bool needMoney)
        {
            if (items == null || items.Count == 0) return "Не указано, какие здания добавить.";

            float minX, maxX, minZ, maxZ;
            GetActiveBounds(out minX, out maxX, out minZ, out maxZ);

            NetManager nm = Singleton<NetManager>.instance;
            List<Vector3> streetSpots = new List<Vector3>();
            for (ushort si = 1; si < NetManager.MAX_SEGMENT_COUNT; si++)
            {
                NetSegment s = nm.m_segments.m_buffer[si];
                if ((s.m_flags & NetSegment.Flags.Created) == 0 || (s.m_flags & NetSegment.Flags.Deleted) != 0) continue;
                if (s.Info == null || !(s.Info.m_netAI is RoadAI) || !s.Info.m_hasPedestrianLanes) continue;
                Vector3 mp = s.m_middlePosition;
                if (mp.x < minX || mp.x > maxX || mp.z < minZ || mp.z > maxZ) continue;

                Vector3 d = nm.m_nodes.m_buffer[s.m_endNode].m_position - nm.m_nodes.m_buffer[s.m_startNode].m_position;
                d.y = 0f;
                if (d.sqrMagnitude < 1f) continue;
                d.Normalize();
                Vector3 perp = new Vector3(-d.z, 0f, d.x);
                streetSpots.Add(mp + perp * 28f);
                if (streetSpots.Count >= 50) break;
            }

            if (streetSpots.Count == 0)
            {
                return "В выбранной области нет городских улиц для размещения сервисов.";
            }

            JsonArray buildings = new JsonArray();
            int spotIdx = 0;
            for (int i = 0; i < items.Count; i++)
            {
                string key = Convert.ToString(items[i]).ToLowerInvariant();
                string prefab = MapServiceKeyToPrefab(key);
                if (string.IsNullOrEmpty(prefab)) continue;

                Vector3 p = streetSpots[spotIdx % streetSpots.Count];
                spotIdx += 3;
                JsonObject bo = new JsonObject();
                bo["prefab"] = prefab;
                bo["pos"] = new JsonArray { p.x, p.z };
                bo["autoFaceRoad"] = true;
                bo["snapToRoad"] = true;
                buildings.Add(bo);
            }

            JsonObject plan = new JsonObject();
            plan["buildings"] = buildings;
            JsonObject res = DistrictBuilder.ExecutePlanSync(plan, false, needMoney);
            return res.GetString("summary", "Сервисы добавлены.");
        }

        private static string MapServiceKeyToPrefab(string key)
        {
            if (key == "school") return "Elementary_School_EU";
            if (key == "highschool") return "highschool_EU";
            if (key == "university") return "University_EU";
            if (key == "clinic") return "medicalclinicEU";
            if (key == "hospital") return "hospital_EU";
            if (key == "fire") return "firehouse_EU";
            if (key == "police") return "police_station_EU";
            if (key == "park") return "Regular Park";
            if (key == "plaza") return "Expensive Plaza";
            if (key == "garbage") return "Combustion Plant";
            if (key == "power") return "Solar Power Plant";
            if (key == "water") return "Water Tower";
            return null;
        }

        // =====================================================================
        // Procedural Street Network Generator (Small -> Large 100+ buildings)
        // =====================================================================

        private sealed class ProcEdge
        {
            public float X0, Z0, Xm, Zm, X1, Z1;
            public bool Curved;
            public string Prefab;
        }

        private static void RotatePt(float lx, float lz, float cx, float cz, float cosA, float sinA, out float wx, out float wz)
        {
            wx = cx + lx * cosA - lz * sinA;
            wz = cz + lx * sinA + lz * cosA;
        }

        private static string ChooseProceduralMotif(string requestedLayout, string style, System.Random rng)
        {
            string[] pool = (style == "industrial")
                ? new string[] { "subdivision", "terraces" }
                : new string[] { "subdivision", "multi_hub_web", "organic_spine", "terraces" };

            if (!string.IsNullOrEmpty(requestedLayout) && requestedLayout != "auto")
            {
                if (requestedLayout == "radial_plaza" && CityDiagnostics.LastLayoutUsed != "multi_hub_web") return "multi_hub_web";
                if (requestedLayout == "organic_curves" && CityDiagnostics.LastLayoutUsed != "organic_spine") return "organic_spine";
                if (requestedLayout == "terraced_avenues" && CityDiagnostics.LastLayoutUsed != "terraces") return "terraces";
            }

            List<string> fresh = new List<string>();
            for (int i = 0; i < pool.Length; i++)
            {
                if (pool[i] != CityDiagnostics.LastLayoutUsed) fresh.Add(pool[i]);
            }
            if (fresh.Count == 0) return pool[rng.Next(pool.Length)];
            return fresh[rng.Next(fresh.Count)];
        }

        private static string BuildProceduralDistrictInArea(JsonObject act, bool needMoney)
        {
            System.Random rng = new System.Random(Environment.TickCount ^ Guid.NewGuid().GetHashCode());
            string style = act.GetString("style", "garden_suburb").ToLowerInvariant();
            string zone = act.GetString("zone", "ResidentialLow");
            string size = act.GetString("size", "medium").ToLowerInvariant();
            string reqLayout = act.GetString("layout", "auto").ToLowerInvariant();
            string distName = act.GetString("name", "Новый Район");
            bool wantUtilities = act.GetBool("utilities", true);
            bool wantServices = act.GetBool("services", true);
            bool wantConnect = act.GetBool("connect_highway", true);

            float minX, maxX, minZ, maxZ;
            GetActiveBounds(out minX, out maxX, out minZ, out maxZ);

            // Desired target footprint: large = ~840x720m (easily 100-200+ buildings), medium = ~440x360m, small = ~230x200m
            float targetW = size == "large" ? 840f : (size == "small" ? 230f : 440f);
            float targetD = size == "large" ? 720f : (size == "small" ? 200f : 360f);

            float availW = Mathf.Max(160f, (maxX - minX) * 0.92f);
            float availD = Mathf.Max(160f, (maxZ - minZ) * 0.92f);

            // If player asked for LARGE but drew a smaller box, try expanding search across unlocked tile bounds if needed
            float blockW = Mathf.Min(targetW, availW);
            float blockD = Mathf.Min(targetD, availD);
            if (size == "large" && (blockW < 560f || blockD < 480f))
            {
                // Keep at least inside unlocked bounds around selection center
                float sCx = (minX + maxX) * 0.5f;
                float sCz = (minZ + maxZ) * 0.5f;
                minX = Mathf.Min(minX, sCx - 450f);
                maxX = Mathf.Max(maxX, sCx + 450f);
                minZ = Mathf.Min(minZ, sCz - 400f);
                maxZ = Mathf.Max(maxZ, sCz + 400f);
                blockW = targetW;
                blockD = targetD;
            }

            float cx, cz;
            if (!FindBestBuildableCenter(minX, maxX, minZ, maxZ, blockW, blockD, out cx, out cz))
            {
                // Step down gradually until a dry buildable plateau fits
                float[] scales = new float[] { 0.8f, 0.65f, 0.45f };
                bool found = false;
                for (int si = 0; si < scales.Length; si++)
                {
                    float tw = Mathf.Max(180f, blockW * scales[si]);
                    float td = Mathf.Max(160f, blockD * scales[si]);
                    if (FindBestBuildableCenter(minX, maxX, minZ, maxZ, tw, td, out cx, out cz))
                    {
                        blockW = tw; blockD = td; found = true; break;
                    }
                }
                if (!found)
                {
                    return "В выделенной области нет подходящего ровного сухого участка (или он уже плотно застроен).";
                }
            }

            int existingInBox = 0;
            BuildingManager bmCheck = Singleton<BuildingManager>.instance;
            for (ushort bi = 1; bi < BuildingManager.MAX_BUILDING_COUNT; bi++)
            {
                Building b = bmCheck.m_buildings.m_buffer[bi];
                if ((b.m_flags & Building.Flags.Created) == 0 || (b.m_flags & Building.Flags.Deleted) != 0) continue;
                if (Mathf.Abs(b.m_position.x - cx) < blockW * 0.42f && Mathf.Abs(b.m_position.z - cz) < blockD * 0.42f)
                {
                    existingInBox++;
                }
            }
            int maxDensity = Mathf.Max(45, Mathf.RoundToInt((blockW * blockD) / 4000f));
            if (existingInBox > maxDensity)
            {
                return "Этот участок уже плотно застроен (обнаружено " + existingInBox + " зданий). Выдели свободное место рядом, чтобы я спроектировал новый уникальный район!";
            }

            string motif = ChooseProceduralMotif(reqLayout, style, rng);
            float angleDeg = (float)(rng.NextDouble() * 50.0 - 25.0);
            float angleRad = angleDeg * Mathf.Deg2Rad;
            float cosA = Mathf.Cos(angleRad);
            float sinA = Mathf.Sin(angleRad);

            float halfW = blockW * 0.5f;
            float halfD = blockD * 0.5f;

            string[] streetVariants = new string[] { "Basic Road Decoration Trees", "Small Road with Tree Median", "Basic Road Decoration Grass", "Small Road with Wide Sidewalks" };
            string innerSt = style == "industrial" ? "Basic Road" : streetVariants[rng.Next(streetVariants.Length)];
            string medAve = style == "industrial" ? "Medium Road" : "Medium Road with Wide Sidewalks Trees";
            string grandAve = (style == "highrise_city" || style == "downtown" || size == "large")
                ? (style == "industrial" ? "Large Road" : "Large Road with Tree Median")
                : medAve;

            List<ProcEdge> genEdges = new List<ProcEdge>();

            if (motif == "subdivision")
            {
                // Outer ring avenue + recursive randomized BSP block subdivision
                GenerateProceduralSubdivision(genEdges, -halfW, halfW, -halfD, halfD, grandAve, medAve, innerSt, rng);
            }
            else if (motif == "multi_hub_web")
            {
                GenerateProceduralMultiHubWeb(genEdges, halfW, halfD, size == "large", grandAve, medAve, innerSt, rng);
            }
            else if (motif == "organic_spine")
            {
                GenerateProceduralOrganicSpine(genEdges, halfW, halfD, grandAve, medAve, innerSt, rng);
            }
            else
            {
                GenerateProceduralTerraces(genEdges, halfW, halfD, grandAve, medAve, innerSt, rng);
            }

            // Rotate all generated procedural edges into world space
            JsonArray roads = new JsonArray();
            List<Vector3> streetMidpoints = new List<Vector3>();

            for (int i = 0; i < genEdges.Count; i++)
            {
                ProcEdge e = genEdges[i];
                float wx0, wz0, wx1, wz1;
                RotatePt(e.X0, e.Z0, cx, cz, cosA, sinA, out wx0, out wz0);
                RotatePt(e.X1, e.Z1, cx, cz, cosA, sinA, out wx1, out wz1);

                if (e.Curved)
                {
                    float wxm, wzm;
                    RotatePt(e.Xm, e.Zm, cx, cz, cosA, sinA, out wxm, out wzm);
                    AddCurvedRoad(roads, e.Prefab, wx0, wz0, wxm, wzm, wx1, wz1);
                }
                else
                {
                    AddRoad(roads, e.Prefab, wx0, wz0, wx1, wz1, 0f, 0f, true);
                }

                if (e.Prefab != "Oneway Road Decoration Grass")
                {
                    Vector3 d = new Vector3(wx1 - wx0, 0f, wz1 - wz0);
                    if (d.sqrMagnitude > 400f)
                    {
                        d.Normalize();
                        Vector3 perp = new Vector3(-d.z, 0f, d.x);
                        float midX = (wx0 + wx1) * 0.5f + perp.x * 28f;
                        float midZ = (wz0 + wz1) * 0.5f + perp.z * 28f;
                        streetMidpoints.Add(new Vector3(midX, 0f, midZ));
                    }
                }
            }

            // Zones across the rotated footprint
            JsonArray zones = new JsonArray();
            float rExtent = Mathf.Max(halfW, halfD) * 1.16f + 24f;
            if (style == "highrise_city")
            {
                AddZoneRect(zones, cx - rExtent, cz - rExtent, cx + rExtent, cz + rExtent, "ResidentialHigh");
                AddZoneRect(zones, cx - halfW * 0.45f, cz - halfD * 0.45f, cx + halfW * 0.45f, cz + halfD * 0.45f, "CommercialHigh");
            }
            else if (style == "downtown")
            {
                AddZoneRect(zones, cx - rExtent, cz - rExtent, cx + rExtent, cz + rExtent, "Office");
                AddZoneRect(zones, cx - halfW * 0.42f, cz - halfD * 0.42f, cx + halfW * 0.42f, cz + halfD * 0.42f, "CommercialHigh");
            }
            else if (zone == "mixed")
            {
                AddZoneRect(zones, cx - rExtent, cz - rExtent, cx + rExtent, cz + rExtent, "ResidentialLow");
                AddZoneRect(zones, cx - halfW * 0.55f, cz - halfD * 0.55f, cx + halfW * 0.55f, cz + halfD * 0.55f, "ResidentialHigh");
                AddZoneRect(zones, cx - halfW * 0.25f, cz - halfD * 0.25f, cx + halfW * 0.25f, cz + halfD * 0.25f, "CommercialLow");
            }
            else
            {
                AddZoneRect(zones, cx - rExtent, cz - rExtent, cx + rExtent, cz + rExtent, zone);
                if (style != "industrial")
                {
                    AddZoneRect(zones, cx + halfW * 0.45f, cz - 40f, cx + rExtent, cz + 40f, "CommercialLow");
                }
            }

            // Services placed along actual procedural streets (snapToRoad=true guarantees sidewalk flush fit!)
            JsonArray buildings = new JsonArray();
            if (wantServices && streetMidpoints.Count > 0)
            {
                string[] parkChoices = new string[] { "Botanical garden", "JapaneseGarden", "Tennis_Court_EU", "Regular Park", "Regular Playground", "Tropical Garden", "Expensive Park", "Future Plaza" };
                List<string> svcList = new List<string>();
                if (style == "industrial")
                {
                    svcList.Add("Fire_Station_EU");
                    svcList.Add("Combustion Plant");
                    svcList.Add("police_station_EU");
                }
                else
                {
                    svcList.Add("Elementary_School_EU");
                    svcList.Add("medicalclinicEU");
                    svcList.Add("firehouse_EU");
                    svcList.Add("police_station_EU");
                    svcList.Add(parkChoices[rng.Next(parkChoices.Length)]);
                    if (size == "large" || style == "highrise_city" || style == "downtown")
                    {
                        svcList.Add("highschool_EU");
                        svcList.Add("hospital_EU");
                        svcList.Add("Fire_Station_EU");
                        svcList.Add("Police Headquarters EU");
                        svcList.Add("Combustion Plant");
                        svcList.Add(parkChoices[(rng.Next(parkChoices.Length) + 3) % parkChoices.Length]);
                        svcList.Add("Expensive Plaza");
                    }
                }

                int stride = Mathf.Max(1, streetMidpoints.Count / Mathf.Max(1, svcList.Count));
                for (int i = 0; i < svcList.Count; i++)
                {
                    Vector3 pt = streetMidpoints[(i * stride) % streetMidpoints.Count];
                    AddServiceBuilding(buildings, svcList[i], pt.x, pt.z);
                }
            }

            if (wantConnect)
            {
                float ex, ez;
                RotatePt(halfW * 0.9f, 0f, cx, cz, cosA, sinA, out ex, out ez);
                TryAddNearestRoadConnection(roads, ex, ez, cx, cz, halfW, halfD);
            }

            // Phase 1: Build roads first so zones and services bind ONLY to real created segments
            JsonArray cleanRoads = FilterValidRoadsViaDryRun(roads);
            JsonObject roadPlan = new JsonObject();
            roadPlan["roads"] = cleanRoads;
            JsonObject roadRes = DistrictBuilder.ExecutePlanSync(roadPlan, false, needMoney);

            // Sample real pedestrian streets created inside the district footprint
            List<Vector3> realStreetSpots = new List<Vector3>();
            NetManager nmPost = Singleton<NetManager>.instance;
            float scanMargin = Mathf.Max(halfW, halfD) + 60f;
            for (ushort si = 1; si < NetManager.MAX_SEGMENT_COUNT; si++)
            {
                NetSegment seg = nmPost.m_segments.m_buffer[si];
                if ((seg.m_flags & NetSegment.Flags.Created) == 0 || (seg.m_flags & NetSegment.Flags.Deleted) != 0) continue;
                if (seg.Info == null || !(seg.Info.m_netAI is RoadAI) || !seg.Info.m_hasPedestrianLanes) continue;
                if (seg.Info.name == "Oneway Road Decoration Grass") continue;

                Vector3 mp = seg.m_middlePosition;
                if (Mathf.Abs(mp.x - cx) > scanMargin || Mathf.Abs(mp.z - cz) > scanMargin) continue;

                Vector3 a = nmPost.m_nodes.m_buffer[seg.m_startNode].m_position;
                Vector3 b = nmPost.m_nodes.m_buffer[seg.m_endNode].m_position;
                Vector3 dir = b - a;
                dir.y = 0f;
                if (dir.sqrMagnitude < 400f) continue;
                dir.Normalize();

                Vector3 perp = new Vector3(-dir.z, 0f, dir.x);
                realStreetSpots.Add(mp + perp * 26f);
                realStreetSpots.Add(mp - perp * 26f);
            }

            // Rebuild service list spread across verified existing street sides
            JsonArray verifiedBuildings = new JsonArray();
            if (wantServices && realStreetSpots.Count > 0)
            {
                JsonArray sourceSvc = buildings;
                int totalSvc = sourceSvc.Count;
                int stride = Mathf.Max(1, realStreetSpots.Count / Mathf.Max(1, totalSvc));
                for (int i = 0; i < totalSvc; i++)
                {
                    JsonObject srcB = sourceSvc[i] as JsonObject;
                    if (srcB == null) continue;
                    string pref = srcB.GetString("prefab", "");
                    Vector3 pt = realStreetSpots[(i * stride) % realStreetSpots.Count];
                    AddServiceBuilding(verifiedBuildings, pref, pt.x, pt.z);
                }
            }

            // Phase 2: Utilities, verified roadside services, zones, and district painting
            JsonArray utilRoads = new JsonArray();
            if (wantUtilities)
            {
                AddWaterGridPlan(utilRoads, verifiedBuildings, cx - halfW, cx + halfW, cz - halfD, cz + halfD, true);
                bool highCap = (style == "highrise_city" || style == "downtown" || style == "industrial" || size == "large");
                AddPowerPlan(utilRoads, verifiedBuildings, cx - halfW, cz, highCap);
            }

            JsonObject phase2Plan = new JsonObject();
            if (utilRoads.Count > 0) phase2Plan["roads"] = FilterValidRoadsViaDryRun(utilRoads);
            phase2Plan["zones"] = zones;
            phase2Plan["buildings"] = verifiedBuildings;

            JsonObject distObj = new JsonObject();
            distObj["name"] = distName;
            distObj["rect"] = new JsonArray { cx - halfW - 25f, cz - halfD - 25f, cx + halfW + 25f, cz + halfD + 25f };
            phase2Plan["district"] = distObj;

            JsonObject res = DistrictBuilder.ExecutePlanSync(phase2Plan, false, needMoney);
            CityDiagnostics.RecordAction("build_district('" + distName + "', " + style + ", " + motif + ", " + size + ")", motif);
            return string.Format("Район «{0}» ({1}, размер {2:0}×{3:0} м, поворот {4:0}°): дорог {5}, {6}",
                distName, motif, blockW, blockD, angleDeg, roadRes.GetInt("roadsOk", 0), res.GetString("summary", "готово."));
        }

        private static void GenerateProceduralSubdivision(List<ProcEdge> edges, float x0, float x1, float z0, float z1, string grandAve, string medAve, string innerSt, System.Random rng)
        {
            // Outer perimeter avenue with slightly chamfered / split segments
            AddProcLine(edges, grandAve, x0, z0, x1, z0);
            AddProcLine(edges, grandAve, x1, z0, x1, z1);
            AddProcLine(edges, grandAve, x1, z1, x0, z1);
            AddProcLine(edges, grandAve, x0, z1, x0, z0);

            SubdivideRectRecursive(edges, x0, x1, z0, z1, 0, medAve, innerSt, rng);
        }

        private static void SubdivideRectRecursive(List<ProcEdge> edges, float x0, float x1, float z0, float z1, int depth, string medAve, string innerSt, System.Random rng)
        {
            float w = x1 - x0;
            float d = z1 - z0;
            if (w < 125f && d < 125f) return;
            if (depth >= 5) return;
            if (depth >= 2 && w < 175f && d < 175f && rng.NextDouble() < 0.22)
            {
                // Leave occasional larger courtyard block for organic diversity
                return;
            }

            bool splitVert = (w > d * 1.15f) ? true : ((d > w * 1.15f) ? false : rng.Next(2) == 0);
            float t = (float)(0.38 + rng.NextDouble() * 0.24);
            string prefab = depth == 0 ? medAve : innerSt;

            if (splitVert && w >= 120f)
            {
                float xm = x0 + w * t;
                // Slight natural skew on inner streets
                float skew = (depth > 0 && d < 260f) ? (float)(rng.NextDouble() * 14.0 - 7.0) : 0f;
                AddProcLine(edges, prefab, xm - skew, z0, xm + skew, z1);
                SubdivideRectRecursive(edges, x0, xm, z0, z1, depth + 1, medAve, innerSt, rng);
                SubdivideRectRecursive(edges, xm, x1, z0, z1, depth + 1, medAve, innerSt, rng);
            }
            else if (d >= 120f)
            {
                float zm = z0 + d * t;
                float skew = (depth > 0 && w < 260f) ? (float)(rng.NextDouble() * 14.0 - 7.0) : 0f;
                AddProcLine(edges, prefab, x0, zm - skew, x1, zm + skew);
                SubdivideRectRecursive(edges, x0, x1, z0, zm, depth + 1, medAve, innerSt, rng);
                SubdivideRectRecursive(edges, x0, x1, zm, z1, depth + 1, medAve, innerSt, rng);
            }
        }

        private static void GenerateProceduralMultiHubWeb(List<ProcEdge> edges, float halfW, float halfD, bool isLarge, string grandAve, string medAve, string innerSt, System.Random rng)
        {
            float maxR = Mathf.Min(halfW, halfD) * 0.9f;
            float rHub = Mathf.Clamp(maxR * 0.14f, 26f, 40f);
            int spokes = isLarge ? (6 + rng.Next(2)) : (4 + rng.Next(2));

            // Center roundabout
            for (int s = 0; s < 4; s++)
            {
                float a0 = s * Mathf.PI * 0.5f;
                float a1 = (s + 1) * Mathf.PI * 0.5f;
                float am = (a0 + a1) * 0.5f;
                AddProcCurve(edges, "Oneway Road Decoration Grass",
                    Mathf.Cos(a0) * rHub, Mathf.Sin(a0) * rHub,
                    Mathf.Cos(am) * (rHub * 1.41f), Mathf.Sin(am) * (rHub * 1.41f),
                    Mathf.Cos(a1) * rHub, Mathf.Sin(a1) * rHub);
            }

            // Concentric rings every ~115m
            List<float> ringRadii = new List<float>();
            float r = rHub + 105f;
            while (r <= maxR)
            {
                ringRadii.Add(r);
                r += 105f + (float)(rng.NextDouble() * 25.0);
            }
            if (ringRadii.Count == 0) ringRadii.Add(maxR);

            float[] angles = new float[spokes];
            for (int s = 0; s < spokes; s++)
            {
                angles[s] = s * (2f * Mathf.PI / spokes) + (float)(rng.NextDouble() * 0.18 - 0.09);
            }

            float outerR = ringRadii[ringRadii.Count - 1];
            for (int s = 0; s < spokes; s++)
            {
                float ang = angles[s];
                float prevR = rHub;
                for (int ri = 0; ri < ringRadii.Count; ri++)
                {
                    float curR = ringRadii[ri];
                    AddProcLine(edges, medAve, Mathf.Cos(ang) * prevR, Mathf.Sin(ang) * prevR, Mathf.Cos(ang) * curR, Mathf.Sin(ang) * curR);
                    prevR = curR;
                }
            }

            for (int ri = 0; ri < ringRadii.Count; ri++)
            {
                float curR = ringRadii[ri];
                string ringPrefab = (ri == ringRadii.Count - 1) ? grandAve : innerSt;
                for (int s = 0; s < spokes; s++)
                {
                    float a0 = angles[s];
                    float a1 = angles[(s + 1) % spokes];
                    float diff = a1 - a0;
                    if (diff < 0f) diff += 2f * Mathf.PI;
                    float am = a0 + diff * 0.5f;
                    AddProcCurve(edges, ringPrefab,
                        Mathf.Cos(a0) * curR, Mathf.Sin(a0) * curR,
                        Mathf.Cos(am) * (curR * 1.09f), Mathf.Sin(am) * (curR * 1.09f),
                        Mathf.Cos(a1) * curR, Mathf.Sin(a1) * curR);
                }
            }
        }

        private static void GenerateProceduralOrganicSpine(List<ProcEdge> edges, float halfW, float halfD, string grandAve, string medAve, string innerSt, System.Random rng)
        {
            // Curved main spine across X from -halfW to +halfW with random sinusoidal amplitude
            int segs = Mathf.Max(3, Mathf.CeilToInt((halfW * 2f) / 140f));
            float amp = (float)(rng.NextDouble() * 35.0 + 18.0) * (rng.Next(2) == 0 ? 1f : -1f);
            float freq = (float)(1.2 + rng.NextDouble() * 1.1);

            float[] spineX = new float[segs + 1];
            float[] spineZ = new float[segs + 1];
            for (int i = 0; i <= segs; i++)
            {
                float t = i / (float)segs;
                spineX[i] = Mathf.Lerp(-halfW * 0.92f, halfW * 0.92f, t);
                spineZ[i] = Mathf.Sin(t * Mathf.PI * freq) * amp;
                if (i > 0)
                {
                    float mx = (spineX[i - 1] + spineX[i]) * 0.5f;
                    float mz = Mathf.Sin(((i - 0.5f) / segs) * Mathf.PI * freq) * amp;
                    AddProcCurve(edges, grandAve, spineX[i - 1], spineZ[i - 1], mx, mz, spineX[i], spineZ[i]);
                }
            }

            // Branch north & south ribs and looping crescents
            float[] northEndsX = new float[segs + 1];
            float[] northEndsZ = new float[segs + 1];
            float[] southEndsX = new float[segs + 1];
            float[] southEndsZ = new float[segs + 1];

            for (int i = 0; i <= segs; i++)
            {
                float jitterN = (float)(rng.NextDouble() * 26.0 - 13.0);
                float jitterS = (float)(rng.NextDouble() * 26.0 - 13.0);
                northEndsX[i] = spineX[i] + jitterN;
                northEndsZ[i] = halfD * (float)(0.75 + rng.NextDouble() * 0.16);
                southEndsX[i] = spineX[i] + jitterS;
                southEndsZ[i] = -halfD * (float)(0.75 + rng.NextDouble() * 0.16);

                string ribPrefab = (i == 0 || i == segs || i == segs / 2) ? medAve : innerSt;
                AddProcLine(edges, ribPrefab, spineX[i], spineZ[i], northEndsX[i], northEndsZ[i]);
                AddProcLine(edges, ribPrefab, spineX[i], spineZ[i], southEndsX[i], southEndsZ[i]);

                // Add mid-rib cross links if tall enough
                if (halfD >= 220f && i > 0)
                {
                    float midNZ0 = (spineZ[i - 1] + northEndsZ[i - 1]) * 0.5f;
                    float midNZ1 = (spineZ[i] + northEndsZ[i]) * 0.5f;
                    float midNX0 = (spineX[i - 1] + northEndsX[i - 1]) * 0.5f;
                    float midNX1 = (spineX[i] + northEndsX[i]) * 0.5f;
                    AddProcLine(edges, innerSt, midNX0, midNZ0, midNX1, midNZ1);

                    float midSZ0 = (spineZ[i - 1] + southEndsZ[i - 1]) * 0.5f;
                    float midSZ1 = (spineZ[i] + southEndsZ[i]) * 0.5f;
                    float midSX0 = (spineX[i - 1] + southEndsX[i - 1]) * 0.5f;
                    float midSX1 = (spineX[i] + southEndsX[i]) * 0.5f;
                    AddProcLine(edges, innerSt, midSX0, midSZ0, midSX1, midSZ1);
                }

                if (i > 0)
                {
                    AddProcCurve(edges, innerSt, northEndsX[i - 1], northEndsZ[i - 1],
                        (northEndsX[i - 1] + northEndsX[i]) * 0.5f, Mathf.Max(northEndsZ[i - 1], northEndsZ[i]) + 14f,
                        northEndsX[i], northEndsZ[i]);
                    AddProcCurve(edges, innerSt, southEndsX[i - 1], southEndsZ[i - 1],
                        (southEndsX[i - 1] + southEndsX[i]) * 0.5f, Mathf.Min(southEndsZ[i - 1], southEndsZ[i]) - 14f,
                        southEndsX[i], southEndsZ[i]);
                }
            }
        }

        private static void GenerateProceduralTerraces(List<ProcEdge> edges, float halfW, float halfD, string grandAve, string medAve, string innerSt, System.Random rng)
        {
            int lanes = Mathf.Clamp(Mathf.CeilToInt((halfD * 2f) / 115f) + 1, 3, 7);
            int xSegs = Mathf.Max(2, Mathf.CeilToInt((halfW * 2f) / 180f));
            float amp = (float)(rng.NextDouble() * 28.0 + 14.0) * (rng.Next(2) == 0 ? 1f : -1f);

            float[,] px = new float[lanes, xSegs + 1];
            float[,] pz = new float[lanes, xSegs + 1];

            for (int r = 0; r < lanes; r++)
            {
                float baseZ = Mathf.Lerp(-halfD * 0.9f, halfD * 0.9f, r / (float)(lanes - 1));
                string prefab = (r == 0 || r == lanes - 1) ? grandAve : ((r == lanes / 2) ? medAve : innerSt);
                for (int c = 0; c <= xSegs; c++)
                {
                    float t = c / (float)xSegs;
                    px[r, c] = Mathf.Lerp(-halfW * 0.92f, halfW * 0.92f, t);
                    pz[r, c] = baseZ + Mathf.Sin(t * Mathf.PI * 1.4f + r * 0.35f) * amp;
                    if (c > 0)
                    {
                        float mx = (px[r, c - 1] + px[r, c]) * 0.5f;
                        float mz = (pz[r, c - 1] + pz[r, c]) * 0.5f + amp * 0.15f;
                        AddProcCurve(edges, prefab, px[r, c - 1], pz[r, c - 1], mx, mz, px[r, c], pz[r, c]);
                    }
                }
            }

            // Staggered cross connectors between adjacent terraces
            for (int r = 0; r < lanes - 1; r++)
            {
                for (int c = 0; c <= xSegs; c++)
                {
                    if (c == 0 || c == xSegs || ((r + c) % 2 == 0))
                    {
                        AddProcLine(edges, (c == 0 || c == xSegs) ? medAve : innerSt, px[r, c], pz[r, c], px[r + 1, c], pz[r + 1, c]);
                    }
                }
            }
        }

        private static void AddProcLine(List<ProcEdge> edges, string prefab, float x0, float z0, float x1, float z1)
        {
            ProcEdge e = new ProcEdge();
            e.Prefab = prefab; e.X0 = x0; e.Z0 = z0; e.X1 = x1; e.Z1 = z1; e.Curved = false;
            edges.Add(e);
        }

        private static void AddProcCurve(List<ProcEdge> edges, string prefab, float x0, float z0, float xm, float zm, float x1, float z1)
        {
            ProcEdge e = new ProcEdge();
            e.Prefab = prefab; e.X0 = x0; e.Z0 = z0; e.Xm = xm; e.Zm = zm; e.X1 = x1; e.Z1 = z1; e.Curved = true;
            edges.Add(e);
        }

        private static void TryAddNearestRoadConnection(JsonArray roads, float entryX, float entryZ, float distCx, float distCz, float halfW, float halfD)
        {
            NetManager nm = Singleton<NetManager>.instance;
            float bestDist = 450f;
            Vector3 bestPt = Vector3.zero;
            bool found = false;

            for (ushort i = 1; i < NetManager.MAX_SEGMENT_COUNT; i++)
            {
                NetSegment s = nm.m_segments.m_buffer[i];
                if ((s.m_flags & NetSegment.Flags.Created) == 0 || (s.m_flags & NetSegment.Flags.Deleted) != 0) continue;
                if (s.Info == null || !(s.Info.m_netAI is RoadAI) || !s.Info.m_hasPedestrianLanes) continue;
                Vector3 mp = s.m_middlePosition;
                if (Mathf.Abs(mp.x - distCx) < halfW + 20f && Mathf.Abs(mp.z - distCz) < halfD + 20f) continue;

                float d = Vector2.Distance(new Vector2(mp.x, mp.z), new Vector2(entryX, entryZ));
                if (d < bestDist && d > 25f) { bestDist = d; bestPt = mp; found = true; }
            }

            if (found)
            {
                Vector3 d0 = (bestPt - new Vector3(entryX, 0f, entryZ));
                d0.y = 0f;
                if (d0.sqrMagnitude > 1f) d0.Normalize();
                AddSmoothSplineWithBridge(roads, "Medium Road with Wide Sidewalks Trees", new Vector3(entryX, 0f, entryZ), d0, bestPt, d0);
            }
        }

        private static JsonArray FilterValidRoadsViaDryRun(JsonArray roads)
        {
            JsonArray valid = new JsonArray();
            for (int i = 0; i < roads.Count; i++)
            {
                JsonObject singlePlan = new JsonObject();
                JsonArray arr = new JsonArray();
                arr.Add(roads[i]);
                singlePlan["roads"] = arr;
                JsonObject res = DistrictBuilder.ExecutePlanSync(singlePlan, true, false);
                if (res.GetInt("roadsFail", 1) == 0)
                {
                    valid.Add(roads[i]);
                }
            }
            return valid;
        }

        private static void AddRoad(JsonArray roads, string prefab, float x0, float z0, float x1, float z1, float e0, float e1, bool snap)
        {
            JsonObject seg = new JsonObject();
            seg["prefab"] = prefab;
            seg["start"] = new JsonArray { x0, z0 };
            seg["end"] = new JsonArray { x1, z1 };
            seg["startElev"] = e0;
            seg["endElev"] = e1;
            seg["snap"] = snap;
            seg["snapDistance"] = 8f;
            roads.Add(seg);
        }

        private static void AddPipe(JsonArray roads, float x0, float z0, float x1, float z1)
        {
            if (Vector2.Distance(new Vector2(x0, z0), new Vector2(x1, z1)) < 4f) return;
            JsonObject seg = new JsonObject();
            seg["prefab"] = "Water Pipe";
            seg["start"] = new JsonArray { x0, z0 };
            seg["end"] = new JsonArray { x1, z1 };
            seg["snap"] = true;
            seg["snapDistance"] = 10f;
            roads.Add(seg);
        }

        private static void AddCurvedRoad(JsonArray roads, string prefab, float x0, float z0, float xm, float zm, float x1, float z1)
        {
            JsonObject seg = new JsonObject();
            seg["prefab"] = prefab;
            seg["start"] = new JsonArray { x0, z0 };
            seg["mid"] = new JsonArray { xm, zm };
            seg["end"] = new JsonArray { x1, z1 };
            seg["snap"] = true;
            seg["snapDistance"] = 8f;
            roads.Add(seg);
        }

        private static void AddZoneRect(JsonArray zones, float minX, float minZ, float maxX, float maxZ, string type)
        {
            JsonObject z = new JsonObject();
            z["rect"] = new JsonArray { minX, minZ, maxX, maxZ };
            z["type"] = type;
            zones.Add(z);
        }

        private static void AddServiceBuilding(JsonArray buildings, string prefab, float x, float z)
        {
            JsonObject b = new JsonObject();
            b["prefab"] = prefab;
            b["pos"] = new JsonArray { x, z };
            b["autoFaceRoad"] = true;
            b["snapToRoad"] = true;
            b["requireClearSpace"] = true;
            buildings.Add(b);
        }
    }
}
