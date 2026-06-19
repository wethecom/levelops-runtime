using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.Rendering;

namespace LevelOps
{
    /// <summary>
    /// Runtime port of the editor PWB_SmartPaintTool — voxel-grid painting with full
    /// auto-tiling (SmartRulesEngine + SmartSolver + SceneGrid, all shared with the
    /// editor tool). Supports Stroke, BoxSolid, BoxHollow and Ramp modes, elevation,
    /// and the wave-propagation negotiation that makes neighbouring tiles re-fit.
    ///
    /// Differences from the editor tool (intentional, runtime-appropriate): uses the
    /// new Input System; Object.Instantiate instead of PrefabUtility + Undo; a
    /// coroutine batch-spawn instead of EditorApplication.update; mirroring and the
    /// scene-view gizmo/ghost preview are omitted. Auto-tiling correctness is intact.
    /// </summary>
    [AddComponentMenu("LevelOps/Runtime Smart Paint Tool")]
    public class RuntimeSmartPaintTool : MonoBehaviour, IRuntimePaintTool
    {
        [Header("References")]
        public Camera paintCamera;
        public Brush activeBrush;

        [Header("Settings")]
        public PWB_BrushSettings settings = new PWB_BrushSettings();

        [Header("Debug")]
        [Tooltip("Logs what the solver decides for each commit (ramp cell counts, placements, failures).")]
        public bool debugLog = false;

        [Header("Input")]
        public float maxRayDistance = 1000f;
        [Tooltip("Voxels instantiated per frame during a commit (avoids hitches on big fills).")]
        public int spawnBatchSize = 50;

        public Brush ActiveBrush => activeBrush;
        public PWB_BrushSettings ActiveSettings => settings;

        // --- stroke state ---
        private bool _isDragging;
        private bool _isErasing;
        private bool _isDraggingBridge;
        private Vector3Int _dragStartVoxel;
        private Vector3Int _startBoxVoxel;
        private int _currentYLevel;
        // When locked, the cursor stays on a fixed-elevation plane (_currentYLevel) instead of
        // snapping to the ground. This is how you set a ramp's end height on flat ground, and
        // how Box/Stroke build at a raised level. Point at an existing block to grab its height.
        private bool _isYLocked;
        // Stairs: step up/down 1 level every _rampStepRun cells (treads). Default 4 = gentle. Scroll to change.
        private int _rampStepRun = 4;
        private Vector3 _cellSize = Vector3.one;
        private string _lastBrushId = "";

        private readonly HashSet<Vector3Int> _activeVoxels = new HashSet<Vector3Int>();
        private readonly Dictionary<Vector3Int, BridgeNode> _bridgeConstraints = new Dictionary<Vector3Int, BridgeNode>();

        // --- solver scratch (mirrors the editor caches) ---
        private readonly HashSet<Vector3Int> _solverContext = new HashSet<Vector3Int>();
        private readonly Queue<Vector3Int> _updateQueue = new Queue<Vector3Int>();
        private readonly HashSet<Vector3Int> _queuedSet = new HashSet<Vector3Int>();
        private readonly Dictionary<Vector3Int, int> _negotiationCounters = new Dictionary<Vector3Int, int>();
        private readonly Dictionary<Vector3Int, SmartRulesEngine.VirtualVoxelData> _virtualGrid = new Dictionary<Vector3Int, SmartRulesEngine.VirtualVoxelData>();
        private readonly Dictionary<Vector2Int, (float height, Vector3 normal)> _terrainCache = new Dictionary<Vector2Int, (float, Vector3)>();

        private readonly List<(PWB_SubItem item, int rot, float score)> _cachedMatchCandidates = new List<(PWB_SubItem, int, float)>();
        private readonly List<(PWB_SubItem item, int rot, float score)> _cachedBestCandidates = new List<(PWB_SubItem, int, float)>();
        private readonly HashSet<Vector3Int> _cachedPotentialBlames = new HashSet<Vector3Int>();
        private readonly HashSet<Vector3Int> _cachedNeighborsToUpdate = new HashSet<Vector3Int>();

        // In-memory joker rules generated for legacy (items-only) brushes.
        private readonly HashSet<string> _jokerGenerated = new HashSet<string>();

        // --- preview / hint ---
        private bool _previewActive;
        private Vector3Int _previewMin, _previewMax;
        private Matrix4x4 _previewMatrix = Matrix4x4.identity;
        private Color _previewColor = new Color(0.2f, 0.9f, 0.4f, 1f);
        private string _hintText = "";
        private Material _lineMat;

        private static readonly Vector3Int[] CheckDirs =
        {
            Vector3Int.left, Vector3Int.right, Vector3Int.forward, Vector3Int.back, Vector3Int.up, Vector3Int.down
        };

        private struct BridgeNode
        {
            public Vector3Int Pos;
            public PWB_SmartRole Role;
            public Quaternion Rotation;
            public bool IsValid;
        }

        private void Reset() => paintCamera = Camera.main;

        private void Awake()
        {
            if (paintCamera == null) paintCamera = Camera.main;
            if (settings == null) settings = new PWB_BrushSettings();
        }

        private void OnEnable()
        {
            RenderPipelineManager.endCameraRendering += OnEndCameraRendering;
        }

        private void OnDisable()
        {
            RenderPipelineManager.endCameraRendering -= OnEndCameraRendering;

            // Abandon any in-progress stroke when the mode is switched off.
            _isDragging = false;
            _isErasing = false;
            _isDraggingBridge = false;
            _previewActive = false;
            _activeVoxels.Clear();
            _bridgeConstraints.Clear();
        }

        public void SetActiveBrush(Brush brush)
        {
            activeBrush = brush;
        }

        // ---------------- main loop ----------------

        private void Update()
        {
            var mouse = Mouse.current;
            if (mouse == null) return;
            if (paintCamera == null) paintCamera = Camera.main;
            if (paintCamera == null || activeBrush == null) return;

            _cellSize = settings.moduleSize;
            if (_cellSize.x < 0.01f) _cellSize.x = 1f;
            if (_cellSize.y < 0.01f) _cellSize.y = 1f;
            if (_cellSize.z < 0.01f) _cellSize.z = 1f;

            SyncBrushMemoryIfNeeded(activeBrush);

            Matrix4x4 gridMatrix = Matrix4x4.TRS(Vector3.zero, Quaternion.Euler(0, settings.gridRotationY, 0), Vector3.one);
            Matrix4x4 invGridMatrix = gridMatrix.inverse;

            bool overUI = EventSystem.current != null && EventSystem.current.IsPointerOverGameObject();
            bool shift = Keyboard.current != null && (Keyboard.current.leftShiftKey.isPressed || Keyboard.current.rightShiftKey.isPressed);
            bool ctrl = Keyboard.current != null && (Keyboard.current.leftCtrlKey.isPressed || Keyboard.current.rightCtrlKey.isPressed);

            // Scroll sets the locked target elevation (always in Ramp mode, or with Shift in other
            // modes); plain scroll in Box/Stroke changes the layer count. G returns to the ground.
            bool rampMode = settings.smartPaintMode == PWB_SmartPaintMode.Ramp;
            float scrollY = mouse.scroll.ReadValue().y;
            if (!overUI && Mathf.Abs(scrollY) > 0.01f)
            {
                int dir = scrollY > 0 ? 1 : -1;
                if (shift) { _currentYLevel += dir; _isYLocked = true; }                  // set the other level (height)
                else if (rampMode) _rampStepRun = Mathf.Clamp(_rampStepRun + dir, 1, 12);  // tread length (cells per step)
                else settings.smartPaintHeight = Mathf.Clamp(settings.smartPaintHeight + dir, 1, 20);
            }
            if (Keyboard.current != null && Keyboard.current.gKey.wasPressedThisFrame)
                _isYLocked = false;

            // Resolve the hovered grid cell.
            _previewActive = false;
            if (!TryGetHoverVoxel(mouse, gridMatrix, invGridMatrix, out Vector3Int gridCoord, out Vector3Int hoveredVoxel))
                return;

            UpdatePreview(gridCoord, ctrl, gridMatrix, settings);

            if (mouse.leftButton.wasPressedThisFrame && !overUI)
                BeginStroke(gridCoord, hoveredVoxel, ctrl, gridMatrix, invGridMatrix);
            else if (mouse.leftButton.isPressed && _isDragging)
                ContinueStroke(gridCoord, hoveredVoxel, gridMatrix, invGridMatrix);
            else if (mouse.leftButton.wasReleasedThisFrame && _isDragging)
                EndStroke(gridMatrix);
        }

        private bool TryGetHoverVoxel(Mouse mouse, Matrix4x4 gridMatrix, Matrix4x4 invGridMatrix,
                                      out Vector3Int gridCoord, out Vector3Int hoveredVoxel)
        {
            gridCoord = Vector3Int.zero;
            hoveredVoxel = Vector3Int.zero;

            Vector2 screenPos = mouse.position.ReadValue();
            // Guard against NaN/inf pointer position (e.g. cursor locked by the fly camera).
            if (!RuntimeBrushPainter.IsFinite(screenPos)) return false;
            Ray ray = paintCamera.ScreenPointToRay(screenPos);

            float planeY = (_currentYLevel * _cellSize.y) - (_cellSize.y * 0.5f) + settings.surfaceOffset;
            Vector3 planeNormal = gridMatrix.MultiplyVector(Vector3.up);
            Vector3 planePoint = gridMatrix.MultiplyPoint3x4(new Vector3(0, planeY, 0));
            Plane dragPlane = new Plane(planeNormal, planePoint);

            // Locked elevation: stay on the fixed plane at _currentYLevel (don't snap to the ground).
            if (_isYLocked)
            {
                if (dragPlane.Raycast(ray, out float lenter))
                {
                    Vector3 lp = ray.GetPoint(lenter) - new Vector3(0, settings.surfaceOffset, 0);
                    gridCoord = WorldToGrid(lp, _cellSize, invGridMatrix);
                    gridCoord.y = _currentYLevel;
                    hoveredVoxel = gridCoord;
                    return true;
                }
                return false;
            }

            int safeMask = settings.layerMask & ~(1 << 2);
            if (Physics.Raycast(ray, out RaycastHit hit, maxRayDistance, safeMask, QueryTriggerInteraction.Ignore))
            {
                var ident = hit.collider.GetComponentInParent<SmartBrushIdentifier>();
                if (ident != null && ident.hasLogicalPos && ident.BrushGuid == activeBrush.BrushId)
                {
                    // Hovering an existing voxel of this brush: target the adjacent face cell.
                    hoveredVoxel = ident.logicalGridPos;
                    Vector3 localNormal = invGridMatrix.MultiplyVector(hit.normal);
                    Vector3Int dir = Vector3Int.zero;
                    if (Mathf.Abs(localNormal.x) > 0.5f) dir = new Vector3Int((int)Mathf.Sign(localNormal.x), 0, 0);
                    else if (Mathf.Abs(localNormal.y) > 0.5f) dir = new Vector3Int(0, (int)Mathf.Sign(localNormal.y), 0);
                    else if (Mathf.Abs(localNormal.z) > 0.5f) dir = new Vector3Int(0, 0, (int)Mathf.Sign(localNormal.z));
                    gridCoord = hoveredVoxel + dir;
                    _currentYLevel = gridCoord.y;
                    return true;
                }

                Vector3 hitPoint = hit.point - new Vector3(0, settings.surfaceOffset, 0);
                gridCoord = WorldToGrid(hitPoint, _cellSize, invGridMatrix);
                Vector3 ln = invGridMatrix.MultiplyVector(hit.normal);
                if (ln.y > 0.5f)
                    gridCoord = WorldToGrid(hitPoint + new Vector3(0, _cellSize.y * 0.5f, 0), _cellSize, invGridMatrix);
                _currentYLevel = gridCoord.y;
                hoveredVoxel = gridCoord;
                return true;
            }

            if (dragPlane.Raycast(ray, out float enter))
            {
                Vector3 hitPoint = ray.GetPoint(enter) - new Vector3(0, settings.surfaceOffset, 0);
                gridCoord = WorldToGrid(hitPoint, _cellSize, invGridMatrix);
                gridCoord.y = _currentYLevel;
                hoveredVoxel = gridCoord;
                return true;
            }

            return false;
        }

        private void BeginStroke(Vector3Int gridCoord, Vector3Int hoveredVoxel, bool erase,
                                 Matrix4x4 gridMatrix, Matrix4x4 invGridMatrix)
        {
            _isDragging = true;
            _isErasing = erase;
            _dragStartVoxel = gridCoord;
            _activeVoxels.Clear();
            _bridgeConstraints.Clear();
            _isDraggingBridge = false;

            if (_isErasing)
            {
                _activeVoxels.Add(hoveredVoxel);
            }
            else if (settings.smartPaintMode == PWB_SmartPaintMode.Ramp)
            {
                _isDraggingBridge = true;
                BuildBridge(_dragStartVoxel, gridCoord);
            }
            else if (settings.smartPaintMode == PWB_SmartPaintMode.Stroke)
            {
                AddVoxel(gridCoord);
            }
            else
            {
                _startBoxVoxel = gridCoord;
                CalculateBox(_startBoxVoxel, gridCoord, settings.smartPaintMode == PWB_SmartPaintMode.BoxHollow);
            }
        }

        private void ContinueStroke(Vector3Int gridCoord, Vector3Int hoveredVoxel,
                                    Matrix4x4 gridMatrix, Matrix4x4 invGridMatrix)
        {
            if (_isErasing)
                _activeVoxels.Add(hoveredVoxel);
            else if (_isDraggingBridge)
                BuildBridge(_dragStartVoxel, gridCoord);
            else if (settings.smartPaintMode == PWB_SmartPaintMode.Stroke)
                AddVoxel(gridCoord);
            else
                CalculateBox(_startBoxVoxel, gridCoord, settings.smartPaintMode == PWB_SmartPaintMode.BoxHollow);
        }

        private void EndStroke(Matrix4x4 gridMatrix)
        {
            _isDragging = false;
            if (_isErasing)
            {
                ProcessEraser(activeBrush, settings, gridMatrix);
            }
            else
            {
                if (_isDraggingBridge) CommitBridgeConstraints();
                SpawnStructure(activeBrush, settings);
            }
            _isDraggingBridge = false;
        }

        // ---------------- brush memory / joker rules ----------------

        private void SyncBrushMemoryIfNeeded(Brush brush)
        {
            if (brush == null) return;

            if ((brush.smartSlots == null || brush.smartSlots.Count == 0) &&
                brush.items != null && brush.items.Count > 0 && !_jokerGenerated.Contains(brush.BrushId))
            {
                AutoGenerateJokerRules(brush);
                _jokerGenerated.Add(brush.BrushId);
            }

            if (_lastBrushId != brush.BrushId)
            {
                _lastBrushId = brush.BrushId;
                _terrainCache.Clear();
                SmartRulesEngine.RebuildSocketCache(brush);
                SceneGrid.RebuildFromScene(brush.BrushId, _cellSize);
            }
        }

        // Runtime variant of the editor's joker generation: builds an in-memory rule
        // (no AssetDatabase) so legacy items-only brushes still smart-paint.
        private static void AutoGenerateJokerRules(Brush brush)
        {
            PWB_SmartRuleDefinition jokerRule = ScriptableObject.CreateInstance<PWB_SmartRuleDefinition>();
            jokerRule.name = brush.name + "_AutoJoker";
            jokerRule.symmetry = PWB_SymmetryMode.Rotate90;
            jokerRule.InitializeSpatialRulesIfEmpty();

            if (brush.smartSlots == null) brush.smartSlots = new List<PWB_SmartSlot>();

            var slot = new PWB_SmartSlot { role = PWB_SmartRole.Straight, variations = new List<PWB_SubItem>() };
            foreach (var item in brush.items)
            {
                if (item == null || item.prefab == null) continue;
                slot.variations.Add(new PWB_SubItem(item.prefab)
                {
                    positionOffset = item.positionOffset,
                    rotationOffset = item.rotationOffset,
                    scaleMultiplier = item.scaleMultiplier,
                    probability = item.probability,
                    enabled = item.enabled,
                    smartRule = jokerRule
                });
            }
            brush.smartSlots.Add(slot);
        }

        // ---------------- grid math ----------------

        private static Vector3Int WorldToGrid(Vector3 worldPos, Vector3 size, Matrix4x4 invMatrix)
        {
            Vector3 localPos = invMatrix.MultiplyPoint3x4(worldPos);
            return new Vector3Int(Mathf.RoundToInt(localPos.x / size.x), Mathf.RoundToInt(localPos.y / size.y), Mathf.RoundToInt(localPos.z / size.z));
        }

        private static Vector3 GridToWorld(Vector3Int coord, Vector3 size, Matrix4x4 matrix)
        {
            Vector3 localPos = new Vector3(coord.x * size.x, coord.y * size.y, coord.z * size.z);
            return matrix.MultiplyPoint3x4(localPos);
        }

        private float GetTerrainHeightAndNormal(Vector3 pos, PWB_BrushSettings settings, out Vector3 normal)
        {
            Vector2Int cacheKey = new Vector2Int(Mathf.RoundToInt(pos.x * 10f), Mathf.RoundToInt(pos.z * 10f));
            if (_terrainCache.TryGetValue(cacheKey, out var cached)) { normal = cached.normal; return cached.height; }

            normal = Vector3.up;
            float height = pos.y;
            bool hitFound = false;

            if (Terrain.activeTerrain != null)
            {
                TerrainCollider tc = Terrain.activeTerrain.GetComponent<TerrainCollider>();
                if (tc != null)
                {
                    float terrainTopY = Terrain.activeTerrain.transform.position.y + Terrain.activeTerrain.terrainData.size.y + 10f;
                    Ray tRay = new Ray(new Vector3(pos.x, terrainTopY, pos.z), Vector3.down);
                    if (tc.Raycast(tRay, out RaycastHit tHit, terrainTopY * 2f)) { normal = tHit.normal; height = tHit.point.y; hitFound = true; }
                }
            }

            if (!hitFound)
            {
                Vector3 rayStart = new Vector3(pos.x, 1000f, pos.z);
                if (Physics.Raycast(rayStart, Vector3.down, out RaycastHit hit, 2000f, settings.terrainProjectionLayers, QueryTriggerInteraction.Ignore))
                { normal = hit.normal; height = hit.point.y; }
            }

            _terrainCache[cacheKey] = (height, normal);
            return height;
        }

        private Vector3 GetPhysicalPosition(Vector3Int logicalVoxel, PWB_BrushSettings settings, Matrix4x4 gridMatrix, out Vector3 terrainNormal)
        {
            Vector3 pos = GridToWorld(logicalVoxel, _cellSize, gridMatrix);
            terrainNormal = Vector3.up;
            if (settings.smartPaintProjectToTerrain)
            {
                Vector3 basePos = GridToWorld(new Vector3Int(logicalVoxel.x, 0, logicalVoxel.z), _cellSize, gridMatrix);
                float terrainY = GetTerrainHeightAndNormal(basePos, settings, out terrainNormal);
                pos.y = terrainY + (logicalVoxel.y * _cellSize.y);
            }
            pos.y += settings.surfaceOffset;
            return pos;
        }

        // ---------------- voxel collection ----------------

        private void AddVoxel(Vector3Int center)
        {
            int extent = Mathf.Max(0, settings.smartPaintSize - 1);
            int height = Mathf.Max(1, settings.smartPaintHeight);
            for (int x = -extent; x <= extent; x++)
                for (int z = -extent; z <= extent; z++)
                    for (int y = 0; y < height; y++)
                        _activeVoxels.Add(new Vector3Int(center.x + x, center.y + y, center.z + z));
        }

        private void CalculateBox(Vector3Int start, Vector3Int end, bool isHollow)
        {
            _activeVoxels.Clear();
            int minX = Mathf.Min(start.x, end.x), maxX = Mathf.Max(start.x, end.x);
            int minZ = Mathf.Min(start.z, end.z), maxZ = Mathf.Max(start.z, end.z);
            int minY = Mathf.Min(start.y, end.y), maxY = Mathf.Max(start.y, end.y);
            int heightAdd = Mathf.Max(1, settings.smartPaintHeight);

            for (int x = minX; x <= maxX; x++)
                for (int z = minZ; z <= maxZ; z++)
                    for (int y = minY; y <= maxY + (heightAdd - 1); y++)
                    {
                        if (isHollow && !(x == minX || x == maxX || z == minZ || z == maxZ || y == minY || y == maxY + (heightAdd - 1))) continue;
                        _activeVoxels.Add(new Vector3Int(x, y, z));
                    }
        }

        // ---------------- ramp bridge ----------------

        // Faithful port of the editor CalculateSingleBridge: interpolates the height from
        // the start cell to the end cell across the run, marking each step where the height
        // changes as a Ramp. The end's Y comes from where you point — drag onto a higher
        // existing block, or raise the locked elevation (scroll) — so the ramp spans levels.
        private void BuildBridge(Vector3Int start, Vector3Int end)
        {
            _activeVoxels.Clear();
            _bridgeConstraints.Clear();

            Vector3Int delta = end - start;
            if (Mathf.Abs(delta.x) > Mathf.Abs(delta.z)) { end.z = start.z; delta.z = 0; }
            else { end.x = start.x; delta.x = 0; }

            int steps = Mathf.Max(Mathf.Abs(delta.x), Mathf.Abs(delta.z));
            Vector3Int moveDir = new Vector3Int(delta.x == 0 ? 0 : (int)Mathf.Sign(delta.x), 0, delta.z == 0 ? 0 : (int)Mathf.Sign(delta.z));
            if (steps == 0) moveDir = Vector3Int.forward;
            Vector3Int crossDir = new Vector3Int(-moveDir.z, 0, moveDir.x);
            int widthExtent = Mathf.Max(0, settings.smartPaintSize - 1);

            // 3D staircase from the start cell's height toward the end cell's height: step by
            // ONE level every _rampStepRun cells (long flat treads), clamped so it lands on the
            // end level. delta.y = end.y - start.y, so it genuinely spans two levels (e.g. 10 -> 1).
            // Built from FillCenter (solid centre) blocks.
            int stepRun = Mathf.Max(1, _rampStepRun);
            int totalRise = delta.y;                       // signed: + climbs, - descends
            int riseSign = totalRise >= 0 ? 1 : -1;
            int[] Y = new int[steps + 1];
            for (int i = 0; i <= steps; i++)
            {
                if (steps == 0) { Y[i] = end.y; continue; }
                int stepped = riseSign * (i / stepRun);    // 0,0,0,0,1,1,1,1,2,... for stepRun=4
                if (Mathf.Abs(stepped) > Mathf.Abs(totalRise)) stepped = totalRise;  // stop at the target level
                Y[i] = start.y + stepped;
            }

            Vector3Int current = start;
            for (int i = 0; i <= steps; i++)
            {
                for (int w = -widthExtent; w <= widthExtent; w++)
                {
                    Vector3Int pos = new Vector3Int(current.x, Y[i], current.z) + crossDir * w;
                    _activeVoxels.Add(pos);
                    _bridgeConstraints[pos] = new BridgeNode { Pos = pos, Role = PWB_SmartRole.FillCenter, Rotation = Quaternion.LookRotation(moveDir), IsValid = true };
                }
                if (i < steps) current += moveDir;
            }
        }

        private void CommitBridgeConstraints()
        {
            // _activeVoxels and _bridgeConstraints already populated by BuildBridge.
        }

        // ---------------- eraser ----------------

        private void ProcessEraser(Brush brush, PWB_BrushSettings settings, Matrix4x4 gridMatrix)
        {
            if (_activeVoxels.Count == 0) return;
            _cachedNeighborsToUpdate.Clear();

            foreach (var voxel in _activeVoxels)
            {
                var data = SceneGrid.Get(voxel);
                if (data != null)
                {
                    if (data.Instance != null) Destroy(data.Instance);
                    SceneGrid.Unregister(voxel);
                    foreach (var d in CheckDirs)
                    {
                        Vector3Int neighbor = voxel + d;
                        if (SceneGrid.IsOccupied(neighbor) && !_activeVoxels.Contains(neighbor)) _cachedNeighborsToUpdate.Add(neighbor);
                    }
                }

                if (settings.smartPaintEraseForeign)
                {
                    Vector3 worldPos = GetPhysicalPosition(voxel, settings, gridMatrix, out _);
                    Vector3 halfExtents = _cellSize * 0.45f;
                    Quaternion gridRot = Quaternion.Euler(0, settings.gridRotationY, 0);
                    foreach (var hitCol in Physics.OverlapBox(worldPos, halfExtents, gridRot))
                    {
                        var ident = hitCol.GetComponentInParent<SmartBrushIdentifier>();
                        if (ident != null && ident.BrushGuid != brush.BrushId) Destroy(ident.gameObject);
                        else if (ident == null && hitCol.GetComponentInParent<Terrain>() == null && hitCol.bounds.size.magnitude < _cellSize.magnitude * 3f)
                            Destroy(hitCol.gameObject);
                    }
                }
            }

            _activeVoxels.Clear();
            if (_cachedNeighborsToUpdate.Count > 0)
            {
                foreach (var n in _cachedNeighborsToUpdate) _activeVoxels.Add(n);
                SpawnStructure(brush, settings);
            }
        }

        // ---------------- wave-propagation solve (ported from PWB_SmartPaintTool) ----------------

        private void SpawnStructure(Brush brush, PWB_BrushSettings settings)
        {
            if (_activeVoxels.Count == 0) return;

            _solverContext.Clear();
            _updateQueue.Clear();
            _queuedSet.Clear();
            _negotiationCounters.Clear();
            _virtualGrid.Clear();

            foreach (var v in _activeVoxels)
            {
                _solverContext.Add(v);
                _updateQueue.Enqueue(v);
                _queuedSet.Add(v);
                foreach (var d in CheckDirs)
                {
                    Vector3Int n = v + d;
                    if (SceneGrid.IsOccupied(n)) _solverContext.Add(n);
                }
            }

            const int MAX_NEGOTIATIONS_PER_VOXEL = 3;
            const int MAX_TOTAL_ITERATIONS = 5000;
            int safetyCounter = 0;

            while (_updateQueue.Count > 0 && safetyCounter < MAX_TOTAL_ITERATIONS)
            {
                safetyCounter++;
                Vector3Int currentVoxel = _updateQueue.Dequeue();
                _queuedSet.Remove(currentVoxel);

                var existingData = SceneGrid.Get(currentVoxel);
                if (existingData != null && existingData.Instance != null)
                {
                    var identCheck = existingData.Instance.GetComponent<SmartBrushIdentifier>();
                    if (identCheck != null && identCheck.IsManualOverride) continue;
                }

                foreach (var d in CheckDirs)
                {
                    Vector3Int n = currentVoxel + d;
                    if (SceneGrid.IsOccupied(n) || _virtualGrid.ContainsKey(n)) _solverContext.Add(n);
                }

                var geoSolve = SmartRulesEngine.SolveVirtual(currentVoxel, _solverContext, _virtualGrid, settings.smartPaintMode);
                PWB_SmartRole preferredRole = geoSolve.Role;
                int requiredRot = -1;

                if (_bridgeConstraints.TryGetValue(currentVoxel, out var bridgeNode))
                {
                    preferredRole = bridgeNode.Role;
                    Vector3 fwd = bridgeNode.Rotation * Vector3.forward;
                    if (Mathf.Abs(fwd.z) > 0.5f) requiredRot = fwd.z > 0 ? 0 : 2;
                    else if (Mathf.Abs(fwd.x) > 0.5f) requiredRot = fwd.x > 0 ? 1 : 3;
                }

                MatchResult bestMatch = FindBestMatch(currentVoxel, brush, _solverContext, preferredRole, requiredRot);

                var currentData = SceneGrid.Get(currentVoxel);
                bool hasVirtualData = _virtualGrid.TryGetValue(currentVoxel, out var virtualData);
                bool needsUpdate = false;
                bool negotiationTriggered = false;

                if (!bestMatch.Success)
                {
                    if (bestMatch.BlamedNeighbors != null && bestMatch.BlamedNeighbors.Count > 0)
                    {
                        if (!_negotiationCounters.ContainsKey(currentVoxel)) _negotiationCounters[currentVoxel] = 0;
                        if (_negotiationCounters[currentVoxel] < MAX_NEGOTIATIONS_PER_VOXEL)
                        {
                            _negotiationCounters[currentVoxel]++;
                            foreach (var badNeighbor in bestMatch.BlamedNeighbors)
                            {
                                bool isNeighborLocked = false;
                                if (!_virtualGrid.ContainsKey(badNeighbor))
                                {
                                    var badNData = SceneGrid.Get(badNeighbor);
                                    if (badNData != null && badNData.Instance != null)
                                    {
                                        var badNIdent = badNData.Instance.GetComponent<SmartBrushIdentifier>();
                                        if (badNIdent != null && badNIdent.IsManualOverride) isNeighborLocked = true;
                                    }
                                }
                                if (!isNeighborLocked && (SceneGrid.IsOccupied(badNeighbor) || _activeVoxels.Contains(badNeighbor) || _virtualGrid.ContainsKey(badNeighbor)))
                                {
                                    if (!_activeVoxels.Contains(badNeighbor)) _activeVoxels.Add(badNeighbor);
                                    if (!_queuedSet.Contains(badNeighbor)) { _updateQueue.Enqueue(badNeighbor); _queuedSet.Add(badNeighbor); _solverContext.Add(badNeighbor); }
                                }
                            }
                            if (!_queuedSet.Contains(currentVoxel)) { _updateQueue.Enqueue(currentVoxel); _queuedSet.Add(currentVoxel); }
                            negotiationTriggered = true;
                        }
                    }
                }
                else
                {
                    if (hasVirtualData)
                    {
                        bool isOldValid = SmartRulesEngine.CheckSockets(currentVoxel, virtualData.Rule, virtualData.RotationIndex, _solverContext, _virtualGrid) &&
                                          SmartRulesEngine.CheckSpatialRules(currentVoxel, virtualData.Rule, virtualData.RotationIndex, _solverContext, brush.BrushId, _virtualGrid);
                        if (!isOldValid || _activeVoxels.Contains(currentVoxel))
                            if (virtualData.Item.smartRule != bestMatch.Item.smartRule || virtualData.RotationIndex != bestMatch.RotationIndex) needsUpdate = true;
                    }
                    else if (currentData != null)
                    {
                        bool isOldValid = SmartRulesEngine.CheckSockets(currentVoxel, currentData.Rule, currentData.RotationIndex, _solverContext, _virtualGrid) &&
                                          SmartRulesEngine.CheckSpatialRules(currentVoxel, currentData.Rule, currentData.RotationIndex, _solverContext, brush.BrushId, _virtualGrid);
                        if (!isOldValid || _activeVoxels.Contains(currentVoxel))
                            if (currentData.Rule != bestMatch.Item.smartRule || currentData.RotationIndex != bestMatch.RotationIndex) needsUpdate = true;
                    }
                    else needsUpdate = true;
                }

                if (needsUpdate && !negotiationTriggered)
                {
                    _virtualGrid[currentVoxel] = new SmartRulesEngine.VirtualVoxelData
                    {
                        Item = bestMatch.Item,
                        RotationIndex = bestMatch.RotationIndex,
                        Rule = bestMatch.Item.smartRule,
                        Role = preferredRole
                    };
                    foreach (var d in CheckDirs)
                    {
                        Vector3Int neighbor = currentVoxel + d;
                        if (SceneGrid.IsOccupied(neighbor) || _activeVoxels.Contains(neighbor) || _virtualGrid.ContainsKey(neighbor))
                            if (!_queuedSet.Contains(neighbor)) { _updateQueue.Enqueue(neighbor); _queuedSet.Add(neighbor); _solverContext.Add(neighbor); }
                    }
                }
            }

            if (debugLog)
            {
                int fillSlots = 0;
                foreach (var slot in brush.smartSlots) if (slot.role == PWB_SmartRole.FillCenter) fillSlots++;

                int bridgeCells = _bridgeConstraints.Count, placed = 0, unplaced = 0;
                foreach (var bc in _bridgeConstraints)
                {
                    if (_virtualGrid.ContainsKey(bc.Key)) placed++;
                    else unplaced++;
                }
                Debug.Log($"[SmartPaint] stairs brush='{brush.brushName}' fillCenterSlotsInBrush={fillSlots} | " +
                          $"bridgeCells={bridgeCells} placed={placed} unplaced={unplaced} totalToSpawn={_virtualGrid.Count}");
            }

            _activeVoxels.Clear();
            _bridgeConstraints.Clear();

            if (_virtualGrid.Count > 0)
                StartCoroutine(SpawnVirtualGrid(brush, settings, new Dictionary<Vector3Int, SmartRulesEngine.VirtualVoxelData>(_virtualGrid)));
        }

        private IEnumerator SpawnVirtualGrid(Brush brush, PWB_BrushSettings settings, Dictionary<Vector3Int, SmartRulesEngine.VirtualVoxelData> grid)
        {
            Matrix4x4 gridMatrix = Matrix4x4.TRS(Vector3.zero, Quaternion.Euler(0, settings.gridRotationY, 0), Vector3.one);
            Quaternion gridRot = Quaternion.Euler(0, settings.gridRotationY, 0);
            int spawnedThisFrame = 0;

            foreach (var kvp in grid)
            {
                Vector3Int voxel = kvp.Key;
                var vData = kvp.Value;
                if (vData.Item == null || vData.Item.prefab == null) continue;

                var currentData = SceneGrid.Get(voxel);
                if (currentData != null)
                {
                    if (currentData.Instance != null) Destroy(currentData.Instance);
                    SceneGrid.Unregister(voxel);
                }

                Vector3 worldPos = GetPhysicalPosition(voxel, settings, gridMatrix, out Vector3 tNormal);

                if (settings.smartPaintEraseForeign)
                {
                    Vector3 halfExtents = _cellSize * 0.45f;
                    foreach (var hitCol in Physics.OverlapBox(worldPos, halfExtents, gridRot))
                    {
                        var fIdent = hitCol.GetComponentInParent<SmartBrushIdentifier>();
                        if (fIdent != null && fIdent.BrushGuid != brush.BrushId) Destroy(fIdent.gameObject);
                    }
                }

                Quaternion solverRot = Quaternion.Euler(0, vData.RotationIndex * 90f, 0);
                Quaternion finalRot = gridRot * solverRot * Quaternion.Euler(vData.Item.rotationOffset);
                if (settings.smartPaintProjectToTerrain && brush.alignToNormal)
                    finalRot = Quaternion.FromToRotation(Vector3.up, tNormal) * finalRot;

                GameObject obj = Instantiate(vData.Item.prefab);
                obj.transform.position = worldPos + finalRot * vData.Item.positionOffset;
                obj.transform.rotation = finalRot;
                obj.transform.localScale = Vector3.Scale(vData.Item.prefab.transform.localScale, vData.Item.scaleMultiplier);

                Transform smartParent = RuntimeHierarchyManager.GetSmartParent(settings, brush, null);
                if (smartParent != null) obj.transform.SetParent(smartParent, true);

                var ident = obj.GetComponent<SmartBrushIdentifier>();
                if (ident == null) ident = obj.AddComponent<SmartBrushIdentifier>();
                ident.BrushGuid = brush.BrushId;
                ident.CurrentRole = vData.Role;
                ident.smartRule = vData.Item.smartRule;
                ident.logicalGridPos = voxel;
                ident.hasLogicalPos = true;

                SceneGrid.Register(voxel, obj, vData.Item.smartRule, vData.RotationIndex);

                if (++spawnedThisFrame >= spawnBatchSize) { spawnedThisFrame = 0; yield return null; }
            }
        }

        private struct MatchResult
        {
            public PWB_SubItem Item;
            public int RotationIndex;
            public bool Success;
            public List<Vector3Int> BlamedNeighbors;
        }

        private MatchResult FindBestMatch(Vector3Int voxel, Brush brush, HashSet<Vector3Int> context, PWB_SmartRole preferredRole, int requiredRot = -1)
        {
            _cachedMatchCandidates.Clear();
            _cachedPotentialBlames.Clear();
            bool isRectangular = Mathf.Abs(_cellSize.x - _cellSize.z) > 0.001f;

            foreach (var slot in brush.smartSlots)
            {
                var allItemsInSlot = new List<PWB_SubItem>(slot.variations);
                if (slot.adjacentVariations != null) allItemsInSlot.AddRange(slot.adjacentVariations);

                foreach (var item in allItemsInSlot)
                {
                    if (item == null || !item.enabled || item.smartRule == null) continue;
                    bool hasCustomMatrix = item.smartRule.spatialRules != null && item.smartRule.spatialRules.Any(r => r.state != PWB_CellState.Ignore);

                    if (slot.role == PWB_SmartRole.Ramp && preferredRole != PWB_SmartRole.Ramp && !hasCustomMatrix) continue;
                    if (preferredRole == PWB_SmartRole.Ramp && slot.role != PWB_SmartRole.Ramp && !hasCustomMatrix) continue;

                    int maxRot = (item.smartRule.symmetry == PWB_SymmetryMode.Static) ? 1 : 4;
                    for (int r = 0; r < maxRot; r++)
                    {
                        if (isRectangular && (r == 1 || r == 3)) continue;
                        if (requiredRot != -1 && slot.role == PWB_SmartRole.Ramp && r != requiredRot) continue;

                        if (!SmartRulesEngine.CheckSpatialRules(voxel, item.smartRule, r, context, brush.BrushId, _virtualGrid)) continue;
                        if (!SmartRulesEngine.CheckSockets(voxel, item.smartRule, r, context, _virtualGrid))
                        {
                            if (slot.role == preferredRole) CollectBlamedNeighbors(voxel, item.smartRule, r, _cachedPotentialBlames);
                            continue;
                        }

                        float score = item.probability;
                        if (slot.role == preferredRole) score += 75f;

                        int complexity = 0;
                        if (item.smartRule.spatialRules != null)
                            foreach (var sr in item.smartRule.spatialRules)
                                if (sr.state != PWB_CellState.Ignore) { complexity += 10; if (sr.state == PWB_CellState.MustHaveTag) complexity += 20; }
                        score += complexity;
                        if (slot.role == PWB_SmartRole.FillCenter) score -= 10f;

                        _cachedMatchCandidates.Add((item, r, score));
                    }
                }
            }

            if (_cachedMatchCandidates.Count == 0)
                return new MatchResult { Success = false, BlamedNeighbors = _cachedPotentialBlames.ToList() };

            float maxScore = float.MinValue;
            foreach (var c in _cachedMatchCandidates) if (c.score > maxScore) maxScore = c.score;

            _cachedBestCandidates.Clear();
            float totalWeight = 0f;
            foreach (var c in _cachedMatchCandidates)
                if (c.score >= maxScore - 10f) { _cachedBestCandidates.Add(c); totalWeight += c.item.probability; }

            if (_cachedBestCandidates.Count == 1)
                return new MatchResult { Item = _cachedBestCandidates[0].item, RotationIndex = _cachedBestCandidates[0].rot, Success = true };

            float randomPoint = Random.Range(0, totalWeight);
            float currentSum = 0;
            foreach (var c in _cachedBestCandidates)
            {
                currentSum += c.item.probability;
                if (randomPoint <= currentSum) return new MatchResult { Item = c.item, RotationIndex = c.rot, Success = true };
            }
            var last = _cachedBestCandidates[_cachedBestCandidates.Count - 1];
            return new MatchResult { Item = last.item, RotationIndex = last.rot, Success = true };
        }

        private void CollectBlamedNeighbors(Vector3Int currentPos, PWB_SmartRuleDefinition rule, int rot, HashSet<Vector3Int> blameList)
        {
            CheckSingleDirectionBlame(currentPos, Vector3Int.forward, 0, rule, rot, blameList);
            CheckSingleDirectionBlame(currentPos, Vector3Int.right, 1, rule, rot, blameList);
            CheckSingleDirectionBlame(currentPos, Vector3Int.back, 2, rule, rot, blameList);
            CheckSingleDirectionBlame(currentPos, Vector3Int.left, 3, rule, rot, blameList);
            CheckSingleDirectionBlame(currentPos, Vector3Int.up, 4, rule, rot, blameList);
            CheckSingleDirectionBlame(currentPos, Vector3Int.down, 5, rule, rot, blameList);
        }

        private void CheckSingleDirectionBlame(Vector3Int pos, Vector3Int dir, int worldSide, PWB_SmartRuleDefinition rule, int rot, HashSet<Vector3Int> blameList)
        {
            Vector3Int neighborPos = pos + dir;
            PWB_SmartRuleDefinition neighborRule = null;
            int neighborRotIndex = 0;
            bool occupied = false;

            if (_virtualGrid.TryGetValue(neighborPos, out var vData)) { neighborRule = vData.Rule; neighborRotIndex = vData.RotationIndex; occupied = true; }
            else if (SceneGrid.IsOccupied(neighborPos))
            {
                var nd = SceneGrid.Get(neighborPos);
                if (nd != null && nd.Rule != null) { neighborRule = nd.Rule; neighborRotIndex = nd.RotationIndex; occupied = true; }
            }
            if (!occupied || neighborRule == null) return;

            PWB_Socket mySocket = GetSocketForCheck(rule, worldSide, rot);
            int oppSide = (worldSide + 2) % 4;
            if (worldSide == 4) oppSide = 5;
            if (worldSide == 5) oppSide = 4;
            PWB_Socket theirSocket = GetSocketForCheck(neighborRule, oppSide, neighborRotIndex);

            bool compatible;
            if (mySocket == null && theirSocket == null) compatible = true;
            else if (mySocket != null && theirSocket != null) compatible = mySocket.IsCompatibleWith(theirSocket);
            else compatible = false;

            if (!compatible) blameList.Add(neighborPos);
        }

        private static PWB_Socket GetSocketForCheck(PWB_SmartRuleDefinition rule, int worldSide, int rotationIndex)
        {
            if (worldSide == 4) return rule.socketTop;
            if (worldSide == 5) return rule.socketBottom;
            int localSide = (worldSide - rotationIndex);
            while (localSide < 0) localSide += 4;
            localSide %= 4;
            switch (localSide)
            {
                case 0: return rule.socketNorth;
                case 1: return rule.socketEast;
                case 2: return rule.socketSouth;
                case 3: return rule.socketWest;
            }
            return null;
        }

        // ---------------- preview & hint ----------------

        private void UpdatePreview(Vector3Int gridCoord, bool ctrl, Matrix4x4 gridMatrix, PWB_BrushSettings s)
        {
            _previewMatrix = gridMatrix;
            bool erasing = _isDragging ? _isErasing : ctrl;
            _previewColor = erasing ? new Color(0.95f, 0.3f, 0.25f, 1f) : new Color(0.2f, 0.9f, 0.4f, 1f);

            int extent = Mathf.Max(0, s.smartPaintSize - 1);
            int height = Mathf.Max(1, s.smartPaintHeight);

            // Ramp: show the bounds of the bridge voxels with a run/rise readout.
            if (_isDraggingBridge && _activeVoxels.Count > 0)
            {
                Vector3Int mn = new Vector3Int(int.MaxValue, int.MaxValue, int.MaxValue);
                Vector3Int mx = new Vector3Int(int.MinValue, int.MinValue, int.MinValue);
                foreach (var v in _activeVoxels) { mn = Vector3Int.Min(mn, v); mx = Vector3Int.Max(mx, v); }
                _previewMin = mn;
                _previewMax = mx;
                int run = Mathf.Max(mx.x - mn.x, mx.z - mn.z) + 1;
                _hintText = $"Stairs   run {run}   Y {_dragStartVoxel.y}→{gridCoord.y}   step every {_rampStepRun} cells";
                _previewActive = true;
                return;
            }

            // In ramp mode but not yet dragging: show tread length + how to set the other level.
            if (s.smartPaintMode == PWB_SmartPaintMode.Ramp)
            {
                _previewMin = new Vector3Int(gridCoord.x - extent, gridCoord.y, gridCoord.z - extent);
                _previewMax = new Vector3Int(gridCoord.x + extent, gridCoord.y, gridCoord.z + extent);
                _hintText = _isYLocked
                    ? $"Stairs   step every {_rampStepRun}   target Y {_currentYLevel} [locked]   (Scroll=step, Shift+Scroll=height, G=ground)"
                    : $"Stairs   step every {_rampStepRun} cells   (Scroll=step length, Shift+Scroll=target height, then drag)";
                _previewActive = true;
                return;
            }

            bool boxDragging = _isDragging && !_isErasing &&
                               (s.smartPaintMode == PWB_SmartPaintMode.BoxSolid || s.smartPaintMode == PWB_SmartPaintMode.BoxHollow);

            if (boxDragging)
            {
                Vector3Int a = _startBoxVoxel, b = gridCoord;
                int minX = Mathf.Min(a.x, b.x), maxX = Mathf.Max(a.x, b.x);
                int minZ = Mathf.Min(a.z, b.z), maxZ = Mathf.Max(a.z, b.z);
                int minY = Mathf.Min(a.y, b.y), maxY = Mathf.Max(a.y, b.y) + (height - 1);
                _previewMin = new Vector3Int(minX, minY, minZ);
                _previewMax = new Vector3Int(maxX, maxY, maxZ);
                _hintText = $"{ModeName(s)}   {maxX - minX + 1} × {maxZ - minZ + 1}   ×{maxY - minY + 1}h";
            }
            else
            {
                _previewMin = new Vector3Int(gridCoord.x - extent, gridCoord.y, gridCoord.z - extent);
                _previewMax = new Vector3Int(gridCoord.x + extent, gridCoord.y + height - 1, gridCoord.z + extent);
                string m = erasing ? "Erase" : ModeName(s);
                _hintText = $"{m}   size {extent * 2 + 1}   height {height}   (Y {gridCoord.y})";
            }
            _previewActive = true;
        }

        private static string ModeName(PWB_BrushSettings s)
        {
            switch (s.smartPaintMode)
            {
                case PWB_SmartPaintMode.BoxSolid: return "Box";
                case PWB_SmartPaintMode.BoxHollow: return "Box (Hollow)";
                case PWB_SmartPaintMode.Ramp: return "Ramp";
                default: return "Stroke";
            }
        }

        private void OnEndCameraRendering(ScriptableRenderContext ctx, Camera cam)
        {
            // URP path: draw after the paint camera renders.
            if (!_previewActive) return;
            if (paintCamera != null && cam != paintCamera) return;
            DrawPreviewGL();
        }

        private void OnRenderObject()
        {
            // Built-in pipeline path. Under an SRP (URP) this is skipped; the
            // RenderPipelineManager callback handles drawing there.
            if (GraphicsSettings.currentRenderPipeline != null) return;
            if (!_previewActive) return;
            DrawPreviewGL();
        }

        private static readonly float[] _twoFaces = new float[2];

        private void DrawPreviewGL()
        {
            EnsureLineMaterial();
            if (_lineMat == null) return;

            Vector3 cs = _cellSize;
            int nx = _previewMax.x - _previewMin.x + 1;
            int ny = _previewMax.y - _previewMin.y + 1;
            int nz = _previewMax.z - _previewMin.z + 1;

            float BX(int i) => (_previewMin.x + i) * cs.x - cs.x * 0.5f;
            float BY(int j) => (_previewMin.y + j) * cs.y - cs.y * 0.5f;
            float BZ(int k) => (_previewMin.z + k) * cs.z - cs.z * 0.5f;
            void Line(float ax, float ay, float az, float bx, float by, float bz)
            {
                GL.Vertex(P(ax, ay, az));
                GL.Vertex(P(bx, by, bz));
            }

            float x0 = BX(0), x1 = BX(nx), y0 = BY(0), y1 = BY(ny), z0 = BZ(0), z1 = BZ(nz);

            _lineMat.SetPass(0);
            GL.PushMatrix();
            GL.Begin(GL.LINES);

            // Faint internal cell grid on the box faces (skipped if too dense to read).
            if ((nx > 1 || ny > 1 || nz > 1) && nx <= 32 && ny <= 32 && nz <= 32)
            {
                Color faint = _previewColor; faint.a = 0.22f;
                GL.Color(faint);

                _twoFaces[0] = x0; _twoFaces[1] = x1;
                foreach (float xf in _twoFaces)
                {
                    for (int j = 0; j <= ny; j++) Line(xf, BY(j), z0, xf, BY(j), z1);
                    for (int k = 0; k <= nz; k++) Line(xf, y0, BZ(k), xf, y1, BZ(k));
                }
                _twoFaces[0] = y0; _twoFaces[1] = y1;
                foreach (float yf in _twoFaces)
                {
                    for (int i = 0; i <= nx; i++) Line(BX(i), yf, z0, BX(i), yf, z1);
                    for (int k = 0; k <= nz; k++) Line(x0, yf, BZ(k), x1, yf, BZ(k));
                }
                _twoFaces[0] = z0; _twoFaces[1] = z1;
                foreach (float zf in _twoFaces)
                {
                    for (int i = 0; i <= nx; i++) Line(BX(i), y0, zf, BX(i), y1, zf);
                    for (int j = 0; j <= ny; j++) Line(x0, BY(j), zf, x1, BY(j), zf);
                }
            }

            // Bright outer box outline.
            GL.Color(_previewColor);
            Line(x0, y0, z0, x1, y0, z0); Line(x1, y0, z0, x1, y0, z1); Line(x1, y0, z1, x0, y0, z1); Line(x0, y0, z1, x0, y0, z0);
            Line(x0, y1, z0, x1, y1, z0); Line(x1, y1, z0, x1, y1, z1); Line(x1, y1, z1, x0, y1, z1); Line(x0, y1, z1, x0, y1, z0);
            Line(x0, y0, z0, x0, y1, z0); Line(x1, y0, z0, x1, y1, z0); Line(x1, y0, z1, x1, y1, z1); Line(x0, y0, z1, x0, y1, z1);

            GL.End();
            GL.PopMatrix();
        }

        private Vector3 P(float x, float y, float z)
        {
            Vector3 w = _previewMatrix.MultiplyPoint3x4(new Vector3(x, y, z));
            w.y += settings.surfaceOffset;
            return w;
        }

        private void EnsureLineMaterial()
        {
            if (_lineMat != null) return;
            Shader s = Shader.Find("Hidden/Internal-Colored");
            if (s == null) return;
            _lineMat = new Material(s) { hideFlags = HideFlags.HideAndDontSave };
            _lineMat.SetInt("_SrcBlend", (int)BlendMode.SrcAlpha);
            _lineMat.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
            _lineMat.SetInt("_Cull", (int)CullMode.Off);
            _lineMat.SetInt("_ZWrite", 0);
            _lineMat.SetInt("_ZTest", (int)CompareFunction.Always);
        }

        private GUIStyle _hintStyle;

        private void OnGUI()
        {
            if (!_previewActive || string.IsNullOrEmpty(_hintText)) return;
            if (_hintStyle == null)
                _hintStyle = new GUIStyle(GUI.skin.label) { fontSize = 14, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
            _hintStyle.normal.textColor = Color.white;

            Vector2 size = _hintStyle.CalcSize(new GUIContent(_hintText));
            float w = size.x + 20f, h = size.y + 10f;
            float x = (Screen.width - w) * 0.5f;
            float y = 14f;

            Color prev = GUI.color;
            GUI.color = new Color(0f, 0f, 0f, 0.6f);
            GUI.DrawTexture(new Rect(x, y, w, h), Texture2D.whiteTexture);
            GUI.color = prev;
            GUI.Label(new Rect(x, y, w, h), _hintText, _hintStyle);
        }
    }
}
