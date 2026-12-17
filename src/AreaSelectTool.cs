using System;
using ColossalFramework;
using ColossalFramework.Math;
using ColossalFramework.UI;
using UnityEngine;

namespace AIBuilder
{
    public sealed class SelectedAreaData
    {
        public bool HasSelection;
        public float MinX;
        public float MaxX;
        public float MinZ;
        public float MaxZ;
        public float MinHeight;
        public float MaxHeight;
        public bool HasWater;
        public int ExistingNodes;
        public int ExistingSegments;

        public float Width { get { return Mathf.Abs(MaxX - MinX); } }
        public float Depth { get { return Mathf.Abs(MaxZ - MinZ); } }
        public float CenterX { get { return (MinX + MaxX) * 0.5f; } }
        public float CenterZ { get { return (MinZ + MaxZ) * 0.5f; } }

        public Quad3 ToQuad3()
        {
            float y = (MinHeight + MaxHeight) * 0.5f;
            return new Quad3(
                new Vector3(MinX, y, MinZ),
                new Vector3(MaxX, y, MinZ),
                new Vector3(MaxX, y, MaxZ),
                new Vector3(MinX, y, MaxZ)
            );
        }

        public string GetSummaryLine()
        {
            if (!HasSelection)
            {
                return "Область не выбрана — нажмите «Выделить область»";
            }
            float slopeDelta = MaxHeight - MinHeight;
            string slopeText = slopeDelta < 4f ? "ровная" : (slopeDelta < 14f ? "умеренный уклон" : "крутой рельеф");
            string waterText = HasWater ? "вода: да" : "вода: нет";
            return string.Format(
                "{0:0}×{1:0} м | {2} (Δ{3:0} м) | {4} | дорог: {5}",
                Width, Depth, slopeText, slopeDelta, waterText, ExistingSegments
            );
        }
    }

    /// <summary>
    /// Custom CS1 ToolBase that lets the player click-drag a rectangular build area directly on the terrain.
    /// </summary>
    public sealed class AreaSelectTool : ToolBase
    {
        private bool _hasHit;
        private Vector3 _hoverPos;
        private bool _isDragging;
        private Vector3 _dragStart;

        public static SelectedAreaData CurrentSelection = new SelectedAreaData();
        public static event Action SelectionChanged;

        public static AreaSelectTool EnsureRegistered()
        {
            ToolController tc = ToolsModifierControl.toolController;
            if (tc == null) return null;

            AreaSelectTool tool = tc.GetComponent<AreaSelectTool>();
            if (tool == null)
            {
                tool = tc.gameObject.AddComponent<AreaSelectTool>();
            }
            return tool;
        }

        public static void Activate()
        {
            AreaSelectTool tool = EnsureRegistered();
            if (tool != null)
            {
                ToolsModifierControl.toolController.CurrentTool = tool;
            }
        }

        public static void ClearSelection()
        {
            CurrentSelection = new SelectedAreaData();
            if (SelectionChanged != null) SelectionChanged();
        }

        protected override void OnEnable()
        {
            base.OnEnable();
            _isDragging = false;
            _hasHit = false;
        }

        protected override void OnDisable()
        {
            base.OnDisable();
            _isDragging = false;
            ShowToolInfo(false, null, Vector3.zero);
        }

        protected override void OnToolUpdate()
        {
            base.OnToolUpdate();

            if (UIView.HasModalInput() || UIView.HasInputFocus())
            {
                _hasHit = false;
                return;
            }

            if (ToolsModifierControl.toolController != null && ToolsModifierControl.toolController.IsInsideUI)
            {
                _hasHit = false;
                return;
            }

            Ray mouseRay = Camera.main.ScreenPointToRay(Input.mousePosition);
            RaycastInput input = new RaycastInput(mouseRay, Camera.main.farClipPlane);
            input.m_ignoreTerrain = false;

            RaycastOutput output;
            if (RayCast(input, out output))
            {
                _hasHit = true;
                _hoverPos = output.m_hitPos;
            }
            else
            {
                _hasHit = false;
            }

            if (_hasHit)
            {
                if (_isDragging)
                {
                    float w = Mathf.Abs(_hoverPos.x - _dragStart.x);
                    float d = Mathf.Abs(_hoverPos.z - _dragStart.z);
                    ShowToolInfo(true, string.Format("Область: {0:0} м × {1:0} м\nОтпустите ЛКМ для выбора (ПКМ — отмена)", w, d), _hoverPos);
                }
                else
                {
                    ShowToolInfo(true, "Зажмите ЛКМ и протяните прямоугольник\n(ПКМ или Esc — отмена)", _hoverPos);
                }
            }
            else
            {
                ShowToolInfo(false, null, Vector3.zero);
            }
        }

        protected override void OnToolGUI(Event e)
        {
            if (e == null) return;

            if (e.type == EventType.MouseDown && e.button == 0 && _hasHit)
            {
                if (ToolsModifierControl.toolController != null && !ToolsModifierControl.toolController.IsInsideUI)
                {
                    _isDragging = true;
                    _dragStart = _hoverPos;
                    e.Use();
                }
            }
            else if (e.type == EventType.MouseUp && e.button == 0 && _isDragging)
            {
                _isDragging = false;
                if (_hasHit)
                {
                    CommitSelection(_dragStart, _hoverPos);
                }
                ToolsModifierControl.SetTool<DefaultTool>();
                e.Use();
            }
            else if ((e.type == EventType.MouseDown && e.button == 1) || (e.type == EventType.KeyDown && e.keyCode == KeyCode.Escape))
            {
                _isDragging = false;
                ToolsModifierControl.SetTool<DefaultTool>();
                e.Use();
            }
        }

        public override void RenderOverlay(RenderManager.CameraInfo cameraInfo)
        {
            base.RenderOverlay(cameraInfo);
            if (!_hasHit) return;

            OverlayEffect oe = Singleton<RenderManager>.instance.OverlayEffect;
            if (oe == null) return;

            if (_isDragging)
            {
                float minX = Mathf.Min(_dragStart.x, _hoverPos.x);
                float maxX = Mathf.Max(_dragStart.x, _hoverPos.x);
                float minZ = Mathf.Min(_dragStart.z, _hoverPos.z);
                float maxZ = Mathf.Max(_dragStart.z, _hoverPos.z);
                Quad3 quad = new Quad3(
                    new Vector3(minX, _hoverPos.y, minZ),
                    new Vector3(maxX, _hoverPos.y, minZ),
                    new Vector3(maxX, _hoverPos.y, maxZ),
                    new Vector3(minX, _hoverPos.y, maxZ)
                );
                Color col = new Color(0.2f, 0.78f, 1.0f, 0.45f);
                oe.DrawQuad(cameraInfo, col, quad, -1f, 1280f, false, true);
            }
            else
            {
                oe.DrawCircle(cameraInfo, new Color(0.2f, 0.78f, 1.0f, 0.65f), _hoverPos, 16f, -1f, 1280f, false, true);
            }
        }

        private static void CommitSelection(Vector3 a, Vector3 b)
        {
            float minX = Mathf.Min(a.x, b.x);
            float maxX = Mathf.Max(a.x, b.x);
            float minZ = Mathf.Min(a.z, b.z);
            float maxZ = Mathf.Max(a.z, b.z);

            if ((maxX - minX) < 32f || (maxZ - minZ) < 32f)
            {
                // Minimum usable selection: 120x120 centered on click if user just clicked
                float cx = (minX + maxX) * 0.5f;
                float cz = (minZ + maxZ) * 0.5f;
                minX = cx - 80f;
                maxX = cx + 80f;
                minZ = cz - 80f;
                maxZ = cz + 80f;
            }

            SelectedAreaData sel = new SelectedAreaData();
            sel.HasSelection = true;
            sel.MinX = minX;
            sel.MaxX = maxX;
            sel.MinZ = minZ;
            sel.MaxZ = maxZ;

            AnalyzeSelection(sel);
            CurrentSelection = sel;

            if (SelectionChanged != null) SelectionChanged();
        }

        public static void AnalyzeSelection(SelectedAreaData sel)
        {
            TerrainManager tm = Singleton<TerrainManager>.instance;
            float minH = float.MaxValue;
            float maxH = float.MinValue;
            bool hasWater = false;

            const int samples = 10;
            for (int iz = 0; iz <= samples; iz++)
            {
                float z = Mathf.Lerp(sel.MinZ, sel.MaxZ, iz / (float)samples);
                for (int ix = 0; ix <= samples; ix++)
                {
                    float x = Mathf.Lerp(sel.MinX, sel.MaxX, ix / (float)samples);
                    float h = tm.SampleDetailHeightSmooth(new Vector3(x, 0f, z));
                    if (h < minH) minH = h;
                    if (h > maxH) maxH = h;

                    float th, wh;
                    Vector3 vel, norm;
                    if (tm.SampleWaterData(new Vector2(x, z), out th, out wh, out vel, out norm))
                    {
                        if (wh > th + 0.1f) hasWater = true;
                    }
                }
            }

            sel.MinHeight = minH == float.MaxValue ? 0f : minH;
            sel.MaxHeight = maxH == float.MinValue ? 0f : maxH;
            sel.HasWater = hasWater;

            NetManager nm = Singleton<NetManager>.instance;
            int nodes = 0;
            int segs = 0;
            float margin = 40f;
            for (ushort i = 1; i < NetManager.MAX_NODE_COUNT; i++)
            {
                NetNode n = nm.m_nodes.m_buffer[i];
                if ((n.m_flags & NetNode.Flags.Created) == 0 || (n.m_flags & NetNode.Flags.Deleted) != 0) continue;
                if (n.m_position.x >= sel.MinX - margin && n.m_position.x <= sel.MaxX + margin &&
                    n.m_position.z >= sel.MinZ - margin && n.m_position.z <= sel.MaxZ + margin)
                {
                    nodes++;
                }
            }
            for (ushort i = 1; i < NetManager.MAX_SEGMENT_COUNT; i++)
            {
                NetSegment s = nm.m_segments.m_buffer[i];
                if ((s.m_flags & NetSegment.Flags.Created) == 0 || (s.m_flags & NetSegment.Flags.Deleted) != 0) continue;
                Vector3 mp = s.m_middlePosition;
                if (mp.x >= sel.MinX - margin && mp.x <= sel.MaxX + margin &&
                    mp.z >= sel.MinZ - margin && mp.z <= sel.MaxZ + margin)
                {
                    segs++;
                }
            }
            sel.ExistingNodes = nodes;
            sel.ExistingSegments = segs;
        }
    }

    /// <summary>
    /// Keeps the selected district rectangle visible on the terrain while the AI Builder panel is open.
    /// </summary>
    public sealed class SelectionOverlayRenderer : IRenderableManager
    {
        public static bool ShowOverlay = true;
        private static SelectionOverlayRenderer _instance;
        private static bool _registered;

        public static void EnsureRegistered()
        {
            if (_registered) return;
            _instance = new SelectionOverlayRenderer();
            RenderManager.RegisterRenderableManager(_instance);
            _registered = true;
        }

        public string GetName() { return "AIBuilderSelectionOverlay"; }
        public DrawCallData GetDrawCallData() { return default(DrawCallData); }
        public void BeginRendering(RenderManager.CameraInfo cameraInfo) { }
        public void EndRendering(RenderManager.CameraInfo cameraInfo) { }
        public void UndergroundOverlay(RenderManager.CameraInfo cameraInfo) { }
        public void CheckReferences() { }
        public void InitRenderData() { }
        public bool CalculateGroupData(int groupX, int groupZ, int layer, ref int vertexCount, ref int triangleCount, ref int objectCount, ref RenderGroup.VertexArrays vertexArrays) { return false; }
        public void PopulateGroupData(int groupX, int groupZ, int layer, ref int vertexIndex, ref int triangleIndex, Vector3 groupPosition, RenderGroup.MeshData data, ref Vector3 min, ref Vector3 max, ref float maxRenderDistance, ref float maxInstanceDistance, ref bool requireSurfaceMaps) { }
        public void EndOverlay(RenderManager.CameraInfo cameraInfo) { }

        public void BeginOverlay(RenderManager.CameraInfo cameraInfo)
        {
            if (!ShowOverlay) return;
            if (!AreaSelectTool.CurrentSelection.HasSelection) return;
            if (ToolsModifierControl.toolController != null && ToolsModifierControl.toolController.CurrentTool is AreaSelectTool) return;

            OverlayEffect oe = Singleton<RenderManager>.instance.OverlayEffect;
            if (oe == null) return;

            SelectedAreaData sel = AreaSelectTool.CurrentSelection;
            Color fill = new Color(0.15f, 0.75f, 0.95f, 0.22f);
            oe.DrawQuad(cameraInfo, fill, sel.ToQuad3(), -1f, 1280f, false, true);

            // Draw crisp border edges
            Color edge = new Color(0.25f, 0.88f, 1.0f, 0.85f);
            float y = (sel.MinHeight + sel.MaxHeight) * 0.5f;
            Vector3 p00 = new Vector3(sel.MinX, y, sel.MinZ);
            Vector3 p10 = new Vector3(sel.MaxX, y, sel.MinZ);
            Vector3 p11 = new Vector3(sel.MaxX, y, sel.MaxZ);
            Vector3 p01 = new Vector3(sel.MinX, y, sel.MaxZ);

            oe.DrawSegment(cameraInfo, edge, new Segment3(p00, p10), 4f, 0f, -1f, 1280f, false, true);
            oe.DrawSegment(cameraInfo, edge, new Segment3(p10, p11), 4f, 0f, -1f, 1280f, false, true);
            oe.DrawSegment(cameraInfo, edge, new Segment3(p11, p01), 4f, 0f, -1f, 1280f, false, true);
            oe.DrawSegment(cameraInfo, edge, new Segment3(p01, p00), 4f, 0f, -1f, 1280f, false, true);
        }
    }
}
