using System;
using System.Collections.Generic;
using System.Text;
using ColossalFramework;
using UnityEngine;

namespace AIBuilder
{
    public sealed class ProblemBuildingInfo
    {
        public ushort Id;
        public string Prefab;
        public float X;
        public float Z;
        public Notification.Problem1 Problems;
    }

    public sealed class CitySnapshot
    {
        public uint Population;
        public long Cash;
        public int ResDemand;
        public int ComDemand;
        public int WorkDemand;

        public int NoRoadCount;
        public int NoWaterCount;
        public int NoSewageCount;
        public int NoPowerCount;
        public int GarbageCount;
        public int FireCount;
        public int CrimeCount;
        public int DeathCount;
        public int TooFewServicesCount;

        // Live inspection of selected / camera area
        public int AreaUrbanRoads;
        public int AreaHighways;
        public int AreaOpenStubs;
        public int AreaBuildings;
        public int AreaWaterSources;
        public int AreaPowerSources;
        public int AreaPipes;
        public string AreaDistricts = "";
        public string RecentHistory = "";

        public readonly List<ProblemBuildingInfo> ProblemBuildings = new List<ProblemBuildingInfo>();

        public string ToPromptSummary()
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendFormat("Город: население={0}, бюджет={1}, спрос R/C/I={2}/{3}/{4}. ",
                Population, Cash, ResDemand, ComDemand, WorkDemand);

            string areaState = (AreaBuildings > 18 && AreaUrbanRoads > 8)
                ? string.Format("ЗАСТРОЕН (зданий={0}, улиц={1}{2})", AreaBuildings, AreaUrbanRoads,
                    string.IsNullOrEmpty(AreaDistricts) ? "" : ", район=" + AreaDistricts)
                : string.Format("СВОБОДНЫЙ (зданий={0}, улиц={1}, шоссе={2})", AreaBuildings, AreaUrbanRoads, AreaHighways);

            string waterState = (NoWaterCount > 0 || NoSewageCount > 0)
                ? string.Format("ПРОБЛЕМА (нет воды={0}, канализация={1})", NoWaterCount, NoSewageCount)
                : ((AreaWaterSources > 0 && AreaPipes > 0) ? "УЖЕ ПРОВЕДЕНА (жалоб=0)" : "НЕТ В ОБЛАСТИ");

            string powerState = (NoPowerCount > 0)
                ? string.Format("ПРОБЛЕМА (нет света={0})", NoPowerCount)
                : (AreaPowerSources > 0 ? "УЖЕ ПРОВЕДЕН (жалоб=0)" : "НЕТ В ОБЛАСТИ");

            string roadState = (NoRoadCount > 0)
                ? string.Format("ПРОБЛЕМА (без дороги={0})", NoRoadCount)
                : (AreaOpenStubs >= 2 ? string.Format("ЕСТЬ РАЗРЫВЫ (открытых концов={0})", AreaOpenStubs) : "ВСЕ СОЕДИНЕНО (открытых концов=" + AreaOpenStubs + ")");

            sb.AppendFormat("Участок: {0}. Вода: {1}. Свет: {2}. Дороги: {3}. Мусор_жалоб={4}. Прошлая_планировка={5}.",
                areaState, waterState, powerState, roadState, GarbageCount,
                string.IsNullOrEmpty(CityDiagnostics.LastLayoutUsed) ? "нет" : CityDiagnostics.LastLayoutUsed);

            return sb.ToString();
        }
    }

    /// <summary>
    /// Reads real-time city demand, building problems, existing infrastructure in the target area,
    /// and remembers recent AI build history to avoid repeating or duplicating work.
    /// </summary>
    public static class CityDiagnostics
    {
        private static readonly object _histLock = new object();
        private static readonly List<string> _recentHistory = new List<string>();
        private static string _lastLayoutUsed = "";

        public static string LastLayoutUsed
        {
            get { lock (_histLock) { return _lastLayoutUsed; } }
        }

        public static void RecordAction(string entry, string layoutUsed)
        {
            lock (_histLock)
            {
                if (!string.IsNullOrEmpty(entry))
                {
                    _recentHistory.Add(entry);
                    if (_recentHistory.Count > 8) _recentHistory.RemoveAt(0);
                }
                if (!string.IsNullOrEmpty(layoutUsed))
                {
                    _lastLayoutUsed = layoutUsed;
                }
            }
        }

        public static string GetHistoryString()
        {
            lock (_histLock)
            {
                if (_recentHistory.Count == 0) return "пока ничего не строилось";
                return string.Join("; ", _recentHistory.ToArray());
            }
        }

        public static CitySnapshot CaptureSnapshot()
        {
            CitySnapshot snap = new CitySnapshot();
            DistrictManager dm = Singleton<DistrictManager>.instance;
            ZoneManager zm = Singleton<ZoneManager>.instance;
            EconomyManager em = Singleton<EconomyManager>.instance;
            BuildingManager bm = Singleton<BuildingManager>.instance;
            NetManager nm = Singleton<NetManager>.instance;

            if (dm != null && dm.m_districts.m_buffer != null && dm.m_districts.m_buffer.Length > 0)
            {
                snap.Population = dm.m_districts.m_buffer[0].m_populationData.m_finalCount;
            }
            if (em != null)
            {
                snap.Cash = em.LastCashAmount / 100L;
            }
            if (zm != null)
            {
                snap.ResDemand = zm.m_actualResidentialDemand;
                snap.ComDemand = zm.m_actualCommercialDemand;
                snap.WorkDemand = zm.m_actualWorkplaceDemand;
            }

            // Target area bounds
            float minX, maxX, minZ, maxZ;
            SelectedAreaData sel = AreaSelectTool.CurrentSelection;
            if (sel != null && sel.HasSelection)
            {
                minX = sel.MinX; maxX = sel.MaxX; minZ = sel.MinZ; maxZ = sel.MaxZ;
            }
            else
            {
                Vector3 c = ToolsModifierControl.cameraController != null
                    ? ToolsModifierControl.cameraController.m_targetPosition
                    : Vector3.zero;
                minX = c.x - 320f; maxX = c.x + 320f; minZ = c.z - 320f; maxZ = c.z + 320f;
            }

            HashSet<string> distNames = new HashSet<string>();

            if (bm != null)
            {
                for (ushort i = 1; i < BuildingManager.MAX_BUILDING_COUNT; i++)
                {
                    Building b = bm.m_buildings.m_buffer[i];
                    if ((b.m_flags & Building.Flags.Created) == 0 || (b.m_flags & Building.Flags.Deleted) != 0) continue;

                    string pName = b.Info != null ? b.Info.name : "";
                    bool inArea = b.m_position.x >= minX - 40f && b.m_position.x <= maxX + 40f &&
                                  b.m_position.z >= minZ - 40f && b.m_position.z <= maxZ + 40f;
                    if (inArea && b.Info != null)
                    {
                        ItemClass.Service svc = b.Info.m_class != null ? b.Info.m_class.m_service : ItemClass.Service.None;
                        bool isDecorationRock = pName.IndexOf("Rock", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                pName.IndexOf("Boulder", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                pName.IndexOf("Cliff", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                pName.IndexOf("Pillar", StringComparison.OrdinalIgnoreCase) >= 0;
                        if (!isDecorationRock)
                        {
                            snap.AreaBuildings++;
                        }
                        if (svc == ItemClass.Service.Water) snap.AreaWaterSources++;
                        if (svc == ItemClass.Service.Electricity) snap.AreaPowerSources++;

                        if (dm != null)
                        {
                            byte dId = dm.GetDistrict(b.m_position);
                            if (dId != 0)
                            {
                                string dn = dm.GetDistrictName(dId);
                                if (!string.IsNullOrEmpty(dn)) distNames.Add(dn);
                            }
                        }
                    }

                    Notification.Problem1 p = b.m_problems.m_Problems1;
                    if (p == Notification.Problem1.None) continue;

                    bool track = false;
                    if ((p & Notification.Problem1.RoadNotConnected) != 0) { snap.NoRoadCount++; track = true; }
                    if ((p & (Notification.Problem1.Water | Notification.Problem1.WaterNotConnected)) != 0) { snap.NoWaterCount++; track = true; }
                    if ((p & (Notification.Problem1.Sewage | Notification.Problem1.DirtyWater)) != 0) { snap.NoSewageCount++; track = true; }
                    if ((p & (Notification.Problem1.Electricity | Notification.Problem1.ElectricityNotConnected)) != 0) { snap.NoPowerCount++; track = true; }
                    if ((p & (Notification.Problem1.Garbage | Notification.Problem1.LandfillFull)) != 0) { snap.GarbageCount++; track = true; }
                    if ((p & Notification.Problem1.Fire) != 0) { snap.FireCount++; }
                    if ((p & Notification.Problem1.Crime) != 0) { snap.CrimeCount++; }
                    if ((p & Notification.Problem1.Death) != 0) { snap.DeathCount++; }
                    if ((p & Notification.Problem1.TooFewServices) != 0) { snap.TooFewServicesCount++; }

                    if (track && snap.ProblemBuildings.Count < 300)
                    {
                        ProblemBuildingInfo info = new ProblemBuildingInfo();
                        info.Id = i;
                        info.Prefab = pName;
                        info.X = b.m_position.x;
                        info.Z = b.m_position.z;
                        info.Problems = p;
                        snap.ProblemBuildings.Add(info);
                    }
                }
            }

            if (nm != null)
            {
                for (ushort i = 1; i < NetManager.MAX_SEGMENT_COUNT; i++)
                {
                    NetSegment s = nm.m_segments.m_buffer[i];
                    if ((s.m_flags & NetSegment.Flags.Created) == 0 || (s.m_flags & NetSegment.Flags.Deleted) != 0) continue;
                    if (s.Info == null) continue;
                    Vector3 mp = s.m_middlePosition;
                    if (mp.x < minX - 40f || mp.x > maxX + 40f || mp.z < minZ - 40f || mp.z > maxZ + 40f) continue;

                    if (s.Info.m_netAI is RoadAI)
                    {
                        if (s.Info.m_hasPedestrianLanes) snap.AreaUrbanRoads++;
                        else snap.AreaHighways++;
                    }
                    else if (s.Info.name == "Water Pipe")
                    {
                        snap.AreaPipes++;
                    }
                }

                for (ushort i = 1; i < NetManager.MAX_NODE_COUNT; i++)
                {
                    NetNode n = nm.m_nodes.m_buffer[i];
                    if ((n.m_flags & NetNode.Flags.Created) == 0 || (n.m_flags & NetNode.Flags.Deleted) != 0) continue;
                    if (n.Info == null || !(n.Info.m_netAI is RoadAI)) continue;
                    if (n.m_position.x < minX - 100f || n.m_position.x > maxX + 100f ||
                        n.m_position.z < minZ - 100f || n.m_position.z > maxZ + 100f) continue;

                    int segCount = 0;
                    for (int k = 0; k < 8; k++)
                    {
                        if (n.GetSegment(k) != 0) segCount++;
                    }
                    if (segCount == 1) snap.AreaOpenStubs++;
                }
            }

            if (distNames.Count > 0)
            {
                string[] arr = new string[distNames.Count];
                distNames.CopyTo(arr);
                snap.AreaDistricts = string.Join(", ", arr);
            }
            snap.RecentHistory = GetHistoryString();

            return snap;
        }
    }
}
