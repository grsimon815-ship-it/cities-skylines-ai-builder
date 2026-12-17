using System;
using System.Collections.Generic;
using ColossalFramework;
using UnityEngine;

namespace AIBuilder
{
    /// <summary>
    /// Continuously monitors every building in the city for RoadNotConnected, Water, Sewage, and Electricity problems.
    /// After any build (and periodically in the background when enabled), it iteratively repairs issues until
    /// every building is connected.
    /// </summary>
    public sealed class InfrastructureWatchdog : MonoBehaviour
    {
        private static InfrastructureWatchdog _instance;
        public static InfrastructureWatchdog Instance { get { return _instance; } }

        public bool AutoWatchEnabled = true;

        private bool _postBuildActive;
        private int _postBuildRemainingPasses;
        private float _nextCheckTime;
        private bool _repairInFlight;
        private readonly Dictionary<ushort, int> _seenCounts = new Dictionary<ushort, int>();

        public static void Create()
        {
            if (_instance != null) return;
            GameObject go = new GameObject("AIBuilderWatchdog");
            _instance = go.AddComponent<InfrastructureWatchdog>();
            _instance._nextCheckTime = Time.realtimeSinceStartup + 14f;
        }

        public static void DestroyWatchdog()
        {
            if (_instance != null)
            {
                Destroy(_instance.gameObject);
                _instance = null;
            }
        }

        public void TriggerPostBuildVerification()
        {
            _postBuildActive = true;
            _postBuildRemainingPasses = 4;
            _nextCheckTime = Time.realtimeSinceStartup + 5.0f;
        }

        public void RunImmediateCheck()
        {
            _postBuildActive = true;
            _postBuildRemainingPasses = 4;
            _nextCheckTime = Time.realtimeSinceStartup + 0.2f;
        }

        private void Update()
        {
            if (_repairInFlight) return;
            if (!AutoWatchEnabled && !_postBuildActive) return;
            if (Time.realtimeSinceStartup < _nextCheckTime) return;

            SimulationManager sm = Singleton<SimulationManager>.instance;
            if (sm == null) return;
            if (sm.SimulationPaused && !_postBuildActive)
            {
                _nextCheckTime = Time.realtimeSinceStartup + 4f;
                return;
            }

            _repairInFlight = true;
            bool isPostBuild = _postBuildActive;

            sm.AddAction("AIBuilder_WatchdogScan", delegate
            {
                string report = ScanAndRepairOnSimThread(isPostBuild);
                if (ChatWindowUI.Instance != null)
                {
                    ChatWindowUI.Instance.EnqueueMainThread(delegate
                    {
                        if (!string.IsNullOrEmpty(report))
                        {
                            ChatWindowUI.Instance.AddSystemMessage("[Надзор] " + report);
                        }
                        _repairInFlight = false;
                        if (_postBuildActive)
                        {
                            _postBuildRemainingPasses--;
                            if (string.IsNullOrEmpty(report) || _postBuildRemainingPasses <= 0)
                            {
                                _postBuildActive = false;
                                if (string.IsNullOrEmpty(report))
                                {
                                    ChatWindowUI.Instance.AddSystemMessage("[Надзор] Проверка завершена: все здания подключены к дорогам, воде, канализации и электричеству.");
                                }
                                _nextCheckTime = Time.realtimeSinceStartup + 14f;
                            }
                            else
                            {
                                _nextCheckTime = Time.realtimeSinceStartup + 6.5f;
                            }
                        }
                        else
                        {
                            _nextCheckTime = Time.realtimeSinceStartup + 14f;
                        }
                    });
                }
                else
                {
                    _repairInFlight = false;
                    _nextCheckTime = Time.realtimeSinceStartup + 14f;
                }
            });
        }

        private string ScanAndRepairOnSimThread(bool immediatePass)
        {
            BuildingManager bm = Singleton<BuildingManager>.instance;
            if (bm == null) return null;

            List<ProblemBuildingInfo> roadProblems = new List<ProblemBuildingInfo>();
            List<ProblemBuildingInfo> waterProblems = new List<ProblemBuildingInfo>();
            List<ProblemBuildingInfo> powerProblems = new List<ProblemBuildingInfo>();
            HashSet<ushort> activeProblemIds = new HashSet<ushort>();

            for (ushort i = 1; i < BuildingManager.MAX_BUILDING_COUNT; i++)
            {
                Building b = bm.m_buildings.m_buffer[i];
                if ((b.m_flags & Building.Flags.Created) == 0 || (b.m_flags & Building.Flags.Deleted) != 0) continue;

                Notification.Problem1 p = b.m_problems.m_Problems1;
                if (p == Notification.Problem1.None) continue;

                bool hasRoad = (p & Notification.Problem1.RoadNotConnected) != 0;
                bool hasWater = (p & (Notification.Problem1.Water | Notification.Problem1.WaterNotConnected | Notification.Problem1.Sewage | Notification.Problem1.DirtyWater)) != 0;
                bool hasPower = (p & (Notification.Problem1.Electricity | Notification.Problem1.ElectricityNotConnected)) != 0;

                if (!hasRoad && !hasWater && !hasPower) continue;

                activeProblemIds.Add(i);
                int seen;
                if (!_seenCounts.TryGetValue(i, out seen)) seen = 0;
                seen++;
                _seenCounts[i] = seen;

                // Require persistence across 2 scans in background mode (immediatePass bypasses on 2nd pass too)
                if (!immediatePass && seen < 2) continue;

                ProblemBuildingInfo info = new ProblemBuildingInfo();
                info.Id = i;
                info.Prefab = b.Info != null ? b.Info.name : "";
                info.X = b.m_position.x;
                info.Z = b.m_position.z;
                info.Problems = p;

                if (hasRoad) roadProblems.Add(info);
                if (hasWater) waterProblems.Add(info);
                if (hasPower) powerProblems.Add(info);
            }

            // Prune resolved IDs
            List<ushort> toRemove = new List<ushort>();
            foreach (KeyValuePair<ushort, int> kv in _seenCounts)
            {
                if (!activeProblemIds.Contains(kv.Key)) toRemove.Add(kv.Key);
            }
            for (int k = 0; k < toRemove.Count; k++) _seenCounts.Remove(toRemove[k]);

            if (roadProblems.Count == 0 && waterProblems.Count == 0 && powerProblems.Count == 0)
            {
                return null;
            }

            List<string> fixes = new List<string>();
            bool needMoney = ChatWindowUI.Instance != null ? !ChatWindowUI.Instance.FreeBuildMode : false;

            if (roadProblems.Count > 0)
            {
                string rMsg = LocalArchitect.RepairDisconnectedRoadsSync(roadProblems, needMoney);
                if (!string.IsNullOrEmpty(rMsg)) fixes.Add(rMsg);
            }

            if (waterProblems.Count > 0)
            {
                string wMsg = LocalArchitect.RepairUnwateredBuildingsSync(waterProblems, needMoney);
                if (!string.IsNullOrEmpty(wMsg)) fixes.Add(wMsg);
            }

            if (powerProblems.Count > 0)
            {
                string pMsg = LocalArchitect.RepairUnpoweredBuildingsSync(powerProblems, needMoney);
                if (!string.IsNullOrEmpty(pMsg)) fixes.Add(pMsg);
            }

            if (fixes.Count == 0) return null;
            return string.Join(" | ", fixes.ToArray());
        }
    }
}
