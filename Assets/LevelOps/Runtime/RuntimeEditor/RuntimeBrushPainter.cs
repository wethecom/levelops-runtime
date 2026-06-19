using System.Collections.Generic;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;

namespace LevelOps
{
    /// <summary>
    /// Runtime brain for the Game Object (scatter) brush — the in-game analog of the
    /// editor PWB_BrushTool.OnSceneGUI. Reads pointer input, raycasts a surface and
    /// scatters prefabs via ScatterCore. Uses the new Input System (the project's
    /// active input backend) and Object.Instantiate (no editor PrefabUtility/Undo).
    /// </summary>
    [AddComponentMenu("LevelOps/Runtime Brush Painter")]
    public class RuntimeBrushPainter : MonoBehaviour, IScatterEnvironment, IRuntimePaintTool
    {
        [Header("References")]
        [Tooltip("Camera used to cast pointer rays. Falls back to Camera.main if unset.")]
        public Camera paintCamera;

        [Tooltip("The brush currently being painted. Set via the palette at runtime, or assigned here for testing.")]
        public Brush activeBrush;

        [Header("Settings")]
        [Tooltip("Live brush settings (radius / density / spacing / slope / parenting / layer mask).")]
        public PWB_BrushSettings settings = new PWB_BrushSettings();

        [Header("Input")]
        [Tooltip("Maximum ray distance for surface detection.")]
        public float maxRayDistance = 5000f;
        [Tooltip("How much one scroll notch changes the brush radius.")]
        public float scrollRadiusStep = 0.5f;
        [Tooltip("How much one scroll notch changes density when Ctrl is held.")]
        public int scrollDensityStep = 1;

        public Brush ActiveBrush => activeBrush;
        public PWB_BrushSettings ActiveSettings => settings;

        // --- stroke state ---
        private bool _isDrawing;
        private bool _isErasing;
        private bool _hasHit;
        private Vector3 _currentBrushCenter;
        private Vector3 _currentCenterNormal = Vector3.up;
        private GameObject _currentHitObject;
        private Vector3 _lastDrawPos = Vector3.positiveInfinity;

        private readonly RuntimeSpatialHash _spatialHash = new RuntimeSpatialHash();
        private readonly HashSet<Vector2Int> _spawnedCellsThisStroke = new HashSet<Vector2Int>();

        // Per-stroke spawned objects, newest stroke last, for a simple runtime undo.
        private readonly List<List<GameObject>> _strokeHistory = new List<List<GameObject>>();
        private List<GameObject> _currentStrokeObjects;

        private void Reset()
        {
            paintCamera = Camera.main;
        }

        private void Awake()
        {
            if (paintCamera == null) paintCamera = Camera.main;
            if (settings == null) settings = new PWB_BrushSettings();
        }

        public void SetActiveBrush(Brush brush)
        {
            activeBrush = brush;
            if (brush != null && brush.overrideGridSettings)
            {
                // Scatter doesn't use the grid, but honor any per-brush placement intent here if needed.
            }
        }

        private void Update()
        {
            var mouse = Mouse.current;
            if (mouse == null) return;
            if (paintCamera == null) paintCamera = Camera.main;
            if (paintCamera == null || activeBrush == null) return;

            HandleScroll(mouse);

            // Don't paint when the pointer is over the palette / any UI.
            bool overUI = EventSystem.current != null && EventSystem.current.IsPointerOverGameObject();

            UpdateHover(mouse);

            bool shift = Keyboard.current != null &&
                         (Keyboard.current.leftShiftKey.isPressed || Keyboard.current.rightShiftKey.isPressed);

            if (mouse.leftButton.wasPressedThisFrame && !overUI && _hasHit)
                BeginStroke(shift);
            else if (mouse.leftButton.isPressed && _isDrawing && _hasHit)
                ContinueStroke();
            else if (mouse.leftButton.wasReleasedThisFrame && _isDrawing)
                EndStroke();
        }

        internal static bool IsFinite(Vector2 v)
        {
            return !(float.IsNaN(v.x) || float.IsNaN(v.y) || float.IsInfinity(v.x) || float.IsInfinity(v.y));
        }

        private void HandleScroll(Mouse mouse)
        {
            float scrollY = mouse.scroll.ReadValue().y;
            if (Mathf.Abs(scrollY) < 0.01f) return;

            float dir = Mathf.Sign(scrollY);
            bool ctrl = Keyboard.current != null &&
                        (Keyboard.current.leftCtrlKey.isPressed || Keyboard.current.rightCtrlKey.isPressed);

            if (ctrl)
                settings.brushDensity = Mathf.Max(1, settings.brushDensity + (int)dir * scrollDensityStep);
            else
                settings.brushRadius = Mathf.Clamp(settings.brushRadius + dir * scrollRadiusStep, 0.1f, 100f);
        }

        private void UpdateHover(Mouse mouse)
        {
            Vector2 screenPos = mouse.position.ReadValue();
            // The pointer position can be NaN/inf (e.g. while the cursor is locked by the
            // fly camera). Feeding that to ScreenPointToRay spams "out of view frustum".
            if (!IsFinite(screenPos)) { _hasHit = false; return; }
            Ray ray = paintCamera.ScreenPointToRay(screenPos);
            if (RuntimeSurfaceRaycaster.TryHit(ray, maxRayDistance, settings.layerMask, null,
                                               out Vector3 point, out Vector3 normal, out GameObject obj, out _))
            {
                _currentBrushCenter = point;
                _currentCenterNormal = normal;
                _currentHitObject = obj;
                _hasHit = true;
            }
            else
            {
                // y=0 plane fallback so painting works in empty scenes / on collider-less ground.
                Plane ground = new Plane(Vector3.up, Vector3.zero);
                if (ground.Raycast(ray, out float dist))
                {
                    _currentBrushCenter = ray.GetPoint(dist);
                    _currentCenterNormal = Vector3.up;
                    _currentHitObject = null;
                    _hasHit = true;
                }
                else
                {
                    _hasHit = false;
                }
            }
        }

        private void BeginStroke(bool erasing)
        {
            _isDrawing = true;
            _isErasing = erasing;
            _spawnedCellsThisStroke.Clear();

            _spatialHash.InvalidateSceneCache();
            _spatialHash.Build(_currentHitObject);

            if (_isErasing)
            {
                _currentStrokeObjects = null;
                _spatialHash.EraseInRadius(_currentBrushCenter, settings.brushRadius, activeBrush.BrushId);
            }
            else
            {
                _currentStrokeObjects = new List<GameObject>();
                _strokeHistory.Add(_currentStrokeObjects);
                ScatterCore.ProcessScatter(activeBrush, settings, _currentBrushCenter, _currentCenterNormal, this, _spawnedCellsThisStroke);
            }

            _lastDrawPos = _currentBrushCenter;
        }

        private void ContinueStroke()
        {
            float dist = Vector3.Distance(_lastDrawPos, _currentBrushCenter);

            if (_isErasing)
            {
                if (dist >= settings.brushRadius * 0.2f)
                {
                    int steps = Mathf.Max(1, Mathf.CeilToInt(dist / (settings.brushRadius * 0.5f)));
                    for (int i = 1; i <= steps; i++)
                    {
                        Vector3 interPos = Vector3.Lerp(_lastDrawPos, _currentBrushCenter, (float)i / steps);
                        _spatialHash.EraseInRadius(interPos, settings.brushRadius, activeBrush.BrushId);
                    }
                    _lastDrawPos = _currentBrushCenter;
                }
            }
            else
            {
                if (dist >= settings.brushMinDragDistance)
                {
                    int steps = Mathf.Max(1, Mathf.FloorToInt(dist / Mathf.Max(0.001f, settings.brushMinDragDistance)));
                    if (steps > 3) steps = 3;
                    for (int i = 1; i <= steps; i++)
                    {
                        Vector3 interPos = Vector3.Lerp(_lastDrawPos, _currentBrushCenter, (float)i / steps);
                        ScatterCore.ProcessScatter(activeBrush, settings, interPos, _currentCenterNormal, this, _spawnedCellsThisStroke);
                    }
                    _lastDrawPos = _currentBrushCenter;
                }
            }
        }

        private void EndStroke()
        {
            _isDrawing = false;
            _isErasing = false;
            _currentStrokeObjects = null;
        }

        /// <summary>Destroy every object spawned by the most recent scatter stroke.</summary>
        public void UndoLastStroke()
        {
            if (_strokeHistory.Count == 0) return;
            var last = _strokeHistory[_strokeHistory.Count - 1];
            _strokeHistory.RemoveAt(_strokeHistory.Count - 1);
            foreach (var go in last)
            {
                if (go == null) continue;
                var ident = go.GetComponent<SmartBrushIdentifier>();
                if (ident != null) _spatialHash.Remove(ident);
                Destroy(go);
            }
        }

        // ---------------- IScatterEnvironment ----------------

        bool IScatterEnvironment.TryGroundSample(float x, float z, float topY, LayerMask mask, string ignoreBrushGuid,
                                                 out Vector3 point, out Vector3 normal, out GameObject hitObj, out bool blocked)
        {
            Ray ray = new Ray(new Vector3(x, topY, z), Vector3.down);
            return RuntimeSurfaceRaycaster.TryHit(ray, maxRayDistance, mask, ignoreBrushGuid,
                                                  out point, out normal, out hitObj, out blocked);
        }

        bool IScatterEnvironment.IsOccupied(Vector3 pos, float spacingSqr, string brushGuid)
        {
            return _spatialHash.IsOccupied(pos, spacingSqr, brushGuid);
        }

        void IScatterEnvironment.Spawn(PWB_SubItem item, Vector3 pos, Quaternion rot, Vector3 scale, GameObject hitObj, Brush brush)
        {
            GameObject newObj = Instantiate(item.prefab);
            var t = newObj.transform;
            t.position = pos;
            t.rotation = rot;
            t.localScale = scale;

            Transform parent = RuntimeHierarchyManager.GetSmartParent(settings, brush, hitObj);
            if (parent != null) t.SetParent(parent, true);

            var passport = newObj.GetComponent<SmartBrushIdentifier>();
            if (passport == null) passport = newObj.AddComponent<SmartBrushIdentifier>();
            passport.BrushGuid = brush.BrushId;
            passport.IsManualOverride = true;

            _spatialHash.Add(passport);
            _currentStrokeObjects?.Add(newObj);
        }
    }
}
