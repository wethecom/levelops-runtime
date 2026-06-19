using System.Collections.Generic;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem.UI;
using UnityEngine.UI;

namespace LevelOps
{
    /// <summary>
    /// Functional uGUI palette for the runtime Game Object brush. Loads brushes from
    /// Resources, builds a scrollable thumbnail grid plus radius/density/spacing
    /// sliders entirely in code (so no prefab authoring is required), and drives the
    /// RuntimeBrushPainter. Drop this on an empty GameObject in a scene that also has
    /// a camera and a paintable collider.
    ///
    /// The helper UI classes (BrushButton, SettingsPanelBinder) live in this same
    /// file on purpose: keeping them in one compilation unit avoids any cross-file
    /// import-order resolution issues during asset reimport.
    /// </summary>
    [AddComponentMenu("LevelOps/Runtime Palette Controller")]
    public class RuntimePaletteController : MonoBehaviour
    {
        [Header("References")]
        [Tooltip("Scatter painter to drive. If unset, one is found in the scene or created.")]
        public RuntimeBrushPainter painter;
        [Tooltip("Smart paint (voxel) tool. If unset, one is found in the scene or created.")]
        public RuntimeSmartPaintTool smartPainter;

        [Header("Resources")]
        public string resourcesPath = RuntimeBrushRegistry.DefaultResourcesPath;

        [Header("Layout")]
        public float panelWidth = 320f;
        public Vector2 cellSize = new Vector2(96f, 116f);

        private enum PaintMode { Scatter, SmartPaint }

        private readonly RuntimeBrushRegistry _registry = new RuntimeBrushRegistry();
        private readonly List<BrushButton> _buttons = new List<BrushButton>();
        private BrushButton _selected;
        private Font _font;
        private SettingsPanelBinder _binder;

        // Both tools share one settings object so the palette sliders drive whichever is active.
        private PWB_BrushSettings _sharedSettings;
        private PaintMode _mode = PaintMode.Scatter;
        private GameObject _scatterSettingsPanel;
        private GameObject _smartSettingsPanel;
        private Button _scatterModeBtn, _smartModeBtn;
        private readonly List<(PWB_SmartPaintMode mode, Image bg)> _smartModeButtons = new List<(PWB_SmartPaintMode, Image)>();
        // Stepper value labels refreshed each frame so external changes (e.g. scroll) stay in sync.
        private readonly List<System.Action> _stepperRefreshers = new List<System.Action>();

        private void Update()
        {
            for (int i = 0; i < _stepperRefreshers.Count; i++) _stepperRefreshers[i]();
        }

        private void Start()
        {
            _font = LoadFont();

            if (painter == null) painter = Object.FindFirstObjectByType<RuntimeBrushPainter>();
            if (painter == null)
                painter = new GameObject("RuntimeBrushPainter").AddComponent<RuntimeBrushPainter>();

            if (smartPainter == null) smartPainter = Object.FindFirstObjectByType<RuntimeSmartPaintTool>();
            if (smartPainter == null)
                smartPainter = new GameObject("RuntimeSmartPaintTool").AddComponent<RuntimeSmartPaintTool>();

            // Share one settings instance across both tools.
            _sharedSettings = painter.settings ?? new PWB_BrushSettings();
            painter.settings = _sharedSettings;
            smartPainter.settings = _sharedSettings;

            // Smart-paint defaults: 1×1 footprint with half-height cells, Box mode.
            _sharedSettings.moduleSize = new Vector3(1f, 0.5f, 1f);
            _sharedSettings.smartPaintMode = PWB_SmartPaintMode.BoxSolid;

            EnsureEventSystem();
            _registry.Load(resourcesPath);
            BuildUI();
            SetMode(PaintMode.SmartPaint);
        }

        private static Font LoadFont()
        {
            Font f = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            if (f == null) f = Resources.GetBuiltinResource<Font>("Arial.ttf");
            return f;
        }

        private void EnsureEventSystem()
        {
            if (EventSystem.current != null) return;
            var es = new GameObject("EventSystem", typeof(EventSystem));
            // New Input System backend requires the InputSystem UI module.
            es.AddComponent<InputSystemUIInputModule>();
        }

        // ---------------- UI construction ----------------

        private void BuildUI()
        {
            // Canvas
            var canvasGO = CreateChild(transform, "PaletteCanvas");
            var canvas = canvasGO.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            var scaler = canvasGO.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.matchWidthOrHeight = 0.5f;
            canvasGO.AddComponent<GraphicRaycaster>();

            // Left panel
            var panel = CreateUIElement("Panel", canvasGO.transform, out RectTransform panelRT);
            var panelImg = panel.AddComponent<Image>();
            panelImg.color = new Color(0.12f, 0.12f, 0.14f, 0.96f);
            panelRT.anchorMin = new Vector2(0f, 0f);
            panelRT.anchorMax = new Vector2(0f, 1f);
            panelRT.pivot = new Vector2(0f, 0.5f);
            panelRT.sizeDelta = new Vector2(panelWidth, 0f);
            panelRT.anchoredPosition = Vector2.zero;

            var vlayout = panel.AddComponent<VerticalLayoutGroup>();
            vlayout.padding = new RectOffset(10, 10, 10, 10);
            vlayout.spacing = 8f;
            vlayout.childControlWidth = true;
            vlayout.childControlHeight = true;   // let the brush scroll view expand to fill height
            vlayout.childForceExpandWidth = true;
            vlayout.childForceExpandHeight = false;

            // Title
            CreateLabel(panel.transform, "Brushes", 20, FontStyle.Bold, 28f);

            // Mode toggle (Scatter / Smart Paint)
            BuildModeToggle(panel.transform);

            // Scroll view (grid)
            BuildBrushGrid(panel.transform);

            // Settings (one panel per mode; visibility toggled by SetMode)
            BuildScatterSettings(panel.transform);
            BuildSmartSettings(panel.transform);
        }

        private void BuildModeToggle(Transform parent)
        {
            var row = CreateUIElement("ModeToggle", parent, out RectTransform _);
            var h = row.AddComponent<HorizontalLayoutGroup>();
            h.spacing = 6f; h.childControlWidth = true; h.childControlHeight = true;
            h.childForceExpandWidth = true; h.childForceExpandHeight = true;
            row.AddComponent<LayoutElement>().minHeight = 30f;

            _scatterModeBtn = CreateButton(row.transform, "Scatter", () => SetMode(PaintMode.Scatter));
            _smartModeBtn = CreateButton(row.transform, "Smart Paint", () => SetMode(PaintMode.SmartPaint));
        }

        private void SetMode(PaintMode mode)
        {
            _mode = mode;
            if (painter != null) painter.enabled = (mode == PaintMode.Scatter);
            if (smartPainter != null) smartPainter.enabled = (mode == PaintMode.SmartPaint);
            if (_scatterSettingsPanel != null) _scatterSettingsPanel.SetActive(mode == PaintMode.Scatter);
            if (_smartSettingsPanel != null) _smartSettingsPanel.SetActive(mode == PaintMode.SmartPaint);

            var active = new Color(0.20f, 0.45f, 0.85f, 1f);
            var idle = new Color(0.25f, 0.25f, 0.28f, 1f);
            if (_scatterModeBtn != null) _scatterModeBtn.GetComponent<Image>().color = mode == PaintMode.Scatter ? active : idle;
            if (_smartModeBtn != null) _smartModeBtn.GetComponent<Image>().color = mode == PaintMode.SmartPaint ? active : idle;
        }

        private void BuildBrushGrid(Transform parent)
        {
            var scrollGO = CreateUIElement("BrushScroll", parent, out RectTransform _);
            var scrollImg = scrollGO.AddComponent<Image>();
            scrollImg.color = new Color(0.08f, 0.08f, 0.09f, 1f);
            var scroll = scrollGO.AddComponent<ScrollRect>();
            scroll.horizontal = false;
            scroll.vertical = true;
            scroll.movementType = ScrollRect.MovementType.Clamped;
            var scrollLE = scrollGO.AddComponent<LayoutElement>();
            scrollLE.flexibleHeight = 1f;   // takes all leftover vertical space in the panel
            scrollLE.minHeight = 340f;

            // Viewport
            var viewport = CreateUIElement("Viewport", scrollGO.transform, out RectTransform viewRT);
            viewRT.anchorMin = Vector2.zero;
            viewRT.anchorMax = Vector2.one;
            viewRT.sizeDelta = Vector2.zero;
            viewRT.pivot = new Vector2(0f, 1f);
            var viewImg = viewport.AddComponent<Image>();
            viewImg.color = new Color(1f, 1f, 1f, 0.01f);
            viewport.AddComponent<Mask>().showMaskGraphic = false;
            scroll.viewport = viewRT;

            // Content
            var content = CreateUIElement("Content", viewport.transform, out RectTransform contentRT);
            contentRT.anchorMin = new Vector2(0f, 1f);
            contentRT.anchorMax = new Vector2(1f, 1f);
            contentRT.pivot = new Vector2(0.5f, 1f);
            contentRT.anchoredPosition = Vector2.zero;
            var grid = content.AddComponent<GridLayoutGroup>();
            grid.cellSize = cellSize;
            grid.spacing = new Vector2(8f, 8f);
            grid.padding = new RectOffset(8, 8, 8, 8);
            var fitter = content.AddComponent<ContentSizeFitter>();
            fitter.verticalFit = ContentSizeFitter.FitMode.PreferredSize;
            scroll.content = contentRT;

            // Populate
            foreach (var brush in _registry.AllBrushes)
                CreateBrushButton(content.transform, brush);

            if (_registry.AllBrushes.Count > 0)
                Select(_buttons[0]);
        }

        private void CreateBrushButton(Transform parent, Brush brush)
        {
            var btnGO = CreateUIElement("Brush_" + (brush != null ? brush.brushName : "null"), parent, out RectTransform _);
            var bg = btnGO.AddComponent<Image>();
            var button = btnGO.AddComponent<Button>();
            button.targetGraphic = bg;

            // Thumbnail
            var thumbGO = CreateUIElement("Thumb", btnGO.transform, out RectTransform thumbRT);
            thumbRT.anchorMin = new Vector2(0.5f, 1f);
            thumbRT.anchorMax = new Vector2(0.5f, 1f);
            thumbRT.pivot = new Vector2(0.5f, 1f);
            thumbRT.anchoredPosition = new Vector2(0f, -6f);
            thumbRT.sizeDelta = new Vector2(cellSize.x - 16f, cellSize.x - 16f);
            var thumb = thumbGO.AddComponent<RawImage>();

            // Label
            var labelGO = CreateUIElement("Label", btnGO.transform, out RectTransform labelRT);
            labelRT.anchorMin = new Vector2(0f, 0f);
            labelRT.anchorMax = new Vector2(1f, 0f);
            labelRT.pivot = new Vector2(0.5f, 0f);
            labelRT.anchoredPosition = new Vector2(0f, 2f);
            labelRT.sizeDelta = new Vector2(0f, 24f);
            var label = labelGO.AddComponent<Text>();
            label.font = _font;
            label.fontSize = 11;
            label.alignment = TextAnchor.MiddleCenter;
            label.horizontalOverflow = HorizontalWrapMode.Wrap;
            label.verticalOverflow = VerticalWrapMode.Truncate;
            label.color = Color.white;

            var brushBtn = btnGO.AddComponent<BrushButton>();
            brushBtn.Init(brush, bg, thumb, label);
            button.onClick.AddListener(() => Select(brushBtn));
            _buttons.Add(brushBtn);
        }

        private void BuildScatterSettings(Transform parent)
        {
            var box = CreateUIElement("ScatterSettings", parent, out RectTransform _);
            _scatterSettingsPanel = box;
            box.AddComponent<Image>().color = new Color(0.16f, 0.16f, 0.18f, 1f);
            var v = box.AddComponent<VerticalLayoutGroup>();
            v.padding = new RectOffset(10, 10, 10, 10);
            v.spacing = 6f;
            v.childControlWidth = true;
            v.childControlHeight = true;
            v.childForceExpandWidth = true;
            v.childForceExpandHeight = false;
            var le = box.AddComponent<LayoutElement>();
            le.minHeight = 210f;

            CreateLabel(box.transform, "Settings", 16, FontStyle.Bold, 22f);

            var radius = CreateSliderRow(box.transform, "Radius", out Text radiusVal);
            var density = CreateSliderRow(box.transform, "Density", out Text densityVal);
            var spacing = CreateSliderRow(box.transform, "Spacing", out Text spacingVal);
            var surface = CreateSliderRow(box.transform, "Surface Offset", out Text surfaceVal);

            _binder = box.AddComponent<SettingsPanelBinder>();
            _binder.Bind(painter, radius, radiusVal, density, densityVal, spacing, spacingVal, surface, surfaceVal);

            // Hint
            var hintRow = CreateUIElement("HintRow", box.transform, out RectTransform _);
            hintRow.AddComponent<LayoutElement>().minHeight = 32f;
            CreateLabel(hintRow.transform, "Hold Shift to erase. Scroll = radius, Ctrl+Scroll = density.", 11, FontStyle.Italic, 32f);

            // Undo button
            var undo = CreateButton(box.transform, "Undo Last Stroke", () => painter.UndoLastStroke());
            undo.GetComponent<LayoutElement>().minHeight = 30f;
        }

        private void BuildSmartSettings(Transform parent)
        {
            var box = CreateUIElement("SmartSettings", parent, out RectTransform _);
            _smartSettingsPanel = box;
            box.AddComponent<Image>().color = new Color(0.16f, 0.16f, 0.18f, 1f);
            var v = box.AddComponent<VerticalLayoutGroup>();
            v.padding = new RectOffset(10, 10, 10, 10);
            v.spacing = 6f;
            v.childControlWidth = true; v.childControlHeight = true;
            v.childForceExpandWidth = true; v.childForceExpandHeight = false;
            box.AddComponent<LayoutElement>().minHeight = 240f;

            CreateLabel(box.transform, "Smart Paint", 16, FontStyle.Bold, 22f);

            // Mode buttons (Stroke / Box / Hollow / Ramp)
            var modeRow = CreateUIElement("SmartModeRow", box.transform, out RectTransform _);
            var h = modeRow.AddComponent<HorizontalLayoutGroup>();
            h.spacing = 4f; h.childControlWidth = true; h.childControlHeight = true;
            h.childForceExpandWidth = true; h.childForceExpandHeight = true;
            modeRow.AddComponent<LayoutElement>().minHeight = 28f;

            _smartModeButtons.Clear();
            AddSmartModeButton(modeRow.transform, "Stroke", PWB_SmartPaintMode.Stroke);
            AddSmartModeButton(modeRow.transform, "Box", PWB_SmartPaintMode.BoxSolid);
            AddSmartModeButton(modeRow.transform, "Hollow", PWB_SmartPaintMode.BoxHollow);
            AddSmartModeButton(modeRow.transform, "Ramp", PWB_SmartPaintMode.Ramp);
            RefreshSmartModeButtons();

            // Stepper rows (reliable +/- controls instead of hand-built sliders).
            CreateStepperRow(box.transform, "Cell Size",
                () => _sharedSettings.moduleSize.x,
                v => _sharedSettings.moduleSize = new Vector3(v, _sharedSettings.moduleSize.y, v), 0.25f, 10f, 0.25f, "0.00");
            CreateStepperRow(box.transform, "Cell Height",
                () => _sharedSettings.moduleSize.y,
                v => _sharedSettings.moduleSize = new Vector3(_sharedSettings.moduleSize.x, v, _sharedSettings.moduleSize.z), 0.25f, 10f, 0.25f, "0.00");
            CreateStepperRow(box.transform, "Size",
                () => _sharedSettings.smartPaintSize,
                v => _sharedSettings.smartPaintSize = Mathf.RoundToInt(v), 1f, 10f, 1f, "0");
            CreateStepperRow(box.transform, "Layers",
                () => _sharedSettings.smartPaintHeight,
                v => _sharedSettings.smartPaintHeight = Mathf.RoundToInt(v), 1f, 20f, 1f, "0");

            var hintRow = CreateUIElement("SmartHintRow", box.transform, out RectTransform _);
            hintRow.AddComponent<LayoutElement>().minHeight = 32f;
            CreateLabel(hintRow.transform, "Ctrl = erase. Shift+Scroll = elevation. Drag for Box/Ramp.", 11, FontStyle.Italic, 32f);
        }

        private void AddSmartModeButton(Transform parent, string label, PWB_SmartPaintMode mode)
        {
            var btn = CreateButton(parent, label, () => { _sharedSettings.smartPaintMode = mode; RefreshSmartModeButtons(); });
            _smartModeButtons.Add((mode, btn.GetComponent<Image>()));
        }

        private void RefreshSmartModeButtons()
        {
            var active = new Color(0.20f, 0.45f, 0.85f, 1f);
            var idle = new Color(0.25f, 0.25f, 0.28f, 1f);
            foreach (var (mode, bg) in _smartModeButtons)
                if (bg != null) bg.color = _sharedSettings.smartPaintMode == mode ? active : idle;
        }

        // ---------------- selection ----------------

        private void Select(BrushButton btn)
        {
            if (btn == null) return;
            if (_selected != null) _selected.SetSelected(false);
            _selected = btn;
            _selected.SetSelected(true);
            painter.SetActiveBrush(btn.Brush);
            smartPainter.SetActiveBrush(btn.Brush);
        }

        // ---------------- UI helpers ----------------

        private static GameObject CreateChild(Transform parent, string name)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            return go;
        }

        private static GameObject CreateUIElement(string name, Transform parent, out RectTransform rt)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            rt = go.GetComponent<RectTransform>();
            return go;
        }

        private Text CreateLabel(Transform parent, string text, int size, FontStyle style, float minHeight)
        {
            var go = CreateUIElement("Label", parent, out RectTransform _);
            var t = go.AddComponent<Text>();
            t.font = _font;
            t.text = text;
            t.fontSize = size;
            t.fontStyle = style;
            t.color = Color.white;
            t.alignment = TextAnchor.MiddleLeft;
            t.horizontalOverflow = HorizontalWrapMode.Wrap;
            go.AddComponent<LayoutElement>().minHeight = minHeight;
            return t;
        }

        private Slider CreateSliderRow(Transform parent, string labelText, out Text valueText)
        {
            var row = CreateUIElement(labelText + "Row", parent, out RectTransform _);
            var h = row.AddComponent<HorizontalLayoutGroup>();
            h.spacing = 6f;
            h.childControlWidth = true;
            h.childControlHeight = true;
            h.childForceExpandHeight = true;
            h.childAlignment = TextAnchor.MiddleLeft;
            row.AddComponent<LayoutElement>().minHeight = 26f;

            var nameLabel = CreateUIElement("Name", row.transform, out RectTransform _);
            var nt = nameLabel.AddComponent<Text>();
            nt.font = _font; nt.text = labelText; nt.fontSize = 12; nt.color = Color.white;
            nt.alignment = TextAnchor.MiddleLeft;
            nameLabel.AddComponent<LayoutElement>().preferredWidth = 100f;

            var sliderGO = CreateUIElement("Slider", row.transform, out RectTransform _);
            var slider = sliderGO.AddComponent<Slider>();
            sliderGO.AddComponent<LayoutElement>().flexibleWidth = 1f;

            // Background
            var bgGO = CreateUIElement("Background", sliderGO.transform, out RectTransform bgRT);
            Stretch(bgRT, 0f, 0.25f, 1f, 0.75f);
            bgGO.AddComponent<Image>().color = new Color(0.05f, 0.05f, 0.06f, 1f);

            // Fill
            var fillArea = CreateUIElement("Fill Area", sliderGO.transform, out RectTransform fillAreaRT);
            Stretch(fillAreaRT, 0f, 0.25f, 1f, 0.75f);
            var fillGO = CreateUIElement("Fill", fillArea.transform, out RectTransform fillRT);
            fillRT.anchorMin = new Vector2(0f, 0f); fillRT.anchorMax = new Vector2(0f, 1f);
            fillRT.sizeDelta = new Vector2(10f, 0f);
            fillGO.AddComponent<Image>().color = new Color(0.20f, 0.45f, 0.85f, 1f);

            // Handle
            var handleArea = CreateUIElement("Handle Slide Area", sliderGO.transform, out RectTransform handleAreaRT);
            Stretch(handleAreaRT, 0f, 0f, 1f, 1f);
            var handleGO = CreateUIElement("Handle", handleArea.transform, out RectTransform handleRT);
            handleRT.sizeDelta = new Vector2(14f, 0f);
            handleGO.AddComponent<Image>().color = Color.white;

            slider.fillRect = fillRT;
            slider.handleRect = handleRT;
            slider.targetGraphic = handleGO.GetComponent<Image>();
            slider.direction = Slider.Direction.LeftToRight;

            var valGO = CreateUIElement("Value", row.transform, out RectTransform _);
            valueText = valGO.AddComponent<Text>();
            valueText.font = _font; valueText.text = "0"; valueText.fontSize = 12; valueText.color = Color.white;
            valueText.alignment = TextAnchor.MiddleRight;
            valGO.AddComponent<LayoutElement>().preferredWidth = 44f;

            return slider;
        }

        private void CreateStepperRow(Transform parent, string label, System.Func<float> get, System.Action<float> set,
                                      float min, float max, float step, string fmt)
        {
            var row = CreateUIElement(label + "Row", parent, out RectTransform _);
            var h = row.AddComponent<HorizontalLayoutGroup>();
            h.spacing = 6f; h.childControlWidth = true; h.childControlHeight = true;
            h.childForceExpandHeight = true; h.childAlignment = TextAnchor.MiddleLeft;
            row.AddComponent<LayoutElement>().minHeight = 28f;

            var nameLabel = CreateUIElement("Name", row.transform, out RectTransform _);
            var nt = nameLabel.AddComponent<Text>();
            nt.font = _font; nt.text = label; nt.fontSize = 12; nt.color = Color.white; nt.alignment = TextAnchor.MiddleLeft;
            nameLabel.AddComponent<LayoutElement>().preferredWidth = 90f;

            var minus = CreateButton(row.transform, "−", () => { });
            minus.GetComponent<LayoutElement>().preferredWidth = 34f;

            var valGO = CreateUIElement("Value", row.transform, out RectTransform _);
            var valText = valGO.AddComponent<Text>();
            valText.font = _font; valText.fontSize = 14; valText.color = Color.white; valText.alignment = TextAnchor.MiddleCenter;
            valGO.AddComponent<LayoutElement>().flexibleWidth = 1f;

            var plus = CreateButton(row.transform, "+", () => { });
            plus.GetComponent<LayoutElement>().preferredWidth = 34f;

            void Refresh() => valText.text = get().ToString(fmt);
            Refresh();
            _stepperRefreshers.Add(Refresh);
            minus.onClick.AddListener(() => { set(Mathf.Clamp(get() - step, min, max)); Refresh(); });
            plus.onClick.AddListener(() => { set(Mathf.Clamp(get() + step, min, max)); Refresh(); });
        }

        private Button CreateButton(Transform parent, string text, UnityEngine.Events.UnityAction onClick)
        {
            var go = CreateUIElement("Button_" + text, parent, out RectTransform _);
            var img = go.AddComponent<Image>();
            img.color = new Color(0.25f, 0.25f, 0.28f, 1f);
            var btn = go.AddComponent<Button>();
            btn.targetGraphic = img;
            btn.onClick.AddListener(onClick);
            go.AddComponent<LayoutElement>();

            var labelGO = CreateUIElement("Text", go.transform, out RectTransform labelRT);
            Stretch(labelRT, 0f, 0f, 1f, 1f);
            var t = labelGO.AddComponent<Text>();
            t.font = _font; t.text = text; t.fontSize = 13; t.color = Color.white;
            t.alignment = TextAnchor.MiddleCenter;
            return btn;
        }

        private static void Stretch(RectTransform rt, float xMin, float yMin, float xMax, float yMax)
        {
            rt.anchorMin = new Vector2(xMin, yMin);
            rt.anchorMax = new Vector2(xMax, yMax);
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;
        }
    }

    /// <summary>
    /// One brush tile in the runtime palette grid. Holds the Brush reference, shows
    /// its pre-baked icon, and reflects selection state via a highlight border.
    /// </summary>
    public class BrushButton : MonoBehaviour
    {
        public Brush Brush { get; private set; }

        private Image _background;
        private RawImage _thumbnail;
        private Text _label;

        private static readonly Color NormalColor = new Color(0.22f, 0.22f, 0.24f, 1f);
        private static readonly Color SelectedColor = new Color(0.20f, 0.45f, 0.85f, 1f);

        public void Init(Brush brush, Image background, RawImage thumbnail, Text label)
        {
            Brush = brush;
            _background = background;
            _thumbnail = thumbnail;
            _label = label;

            if (_label != null) _label.text = brush != null ? brush.brushName : "(null)";
            if (_thumbnail != null)
            {
                if (brush != null && brush.icon != null)
                {
                    _thumbnail.texture = brush.icon;
                    _thumbnail.color = Color.white;
                }
                else
                {
                    _thumbnail.texture = null;
                    _thumbnail.color = new Color(0.35f, 0.35f, 0.38f, 1f);
                }
            }
            SetSelected(false);
        }

        public void SetSelected(bool selected)
        {
            if (_background != null) _background.color = selected ? SelectedColor : NormalColor;
        }
    }

    /// <summary>
    /// Binds palette sliders to the live PWB_BrushSettings on the painter. Keeps the
    /// sliders in sync when the painter changes values (e.g. scroll-wheel radius).
    /// </summary>
    public class SettingsPanelBinder : MonoBehaviour
    {
        private RuntimeBrushPainter _painter;
        private Slider _radius, _density, _spacing, _surfaceOffset;
        private Text _radiusVal, _densityVal, _spacingVal, _surfaceVal;
        private bool _suppress;

        public void Bind(RuntimeBrushPainter painter,
                         Slider radius, Text radiusVal,
                         Slider density, Text densityVal,
                         Slider spacing, Text spacingVal,
                         Slider surfaceOffset, Text surfaceVal)
        {
            _painter = painter;
            _radius = radius; _radiusVal = radiusVal;
            _density = density; _densityVal = densityVal;
            _spacing = spacing; _spacingVal = spacingVal;
            _surfaceOffset = surfaceOffset; _surfaceVal = surfaceVal;

            var s = painter.ActiveSettings;

            Setup(_radius, 0.1f, 100f, false, s.brushRadius, v => { s.brushRadius = v; UpdateLabel(_radiusVal, v, false); });
            Setup(_density, 1f, 100f, true, s.brushDensity, v => { s.brushDensity = Mathf.RoundToInt(v); UpdateLabel(_densityVal, v, true); });
            Setup(_spacing, 0.1f, 50f, false, s.brushSpacing, v => { s.brushSpacing = v; UpdateLabel(_spacingVal, v, false); });
            Setup(_surfaceOffset, -5f, 5f, false, s.surfaceOffset, v => { s.surfaceOffset = v; UpdateLabel(_surfaceVal, v, false); });
        }

        private void Setup(Slider slider, float min, float max, bool wholeNumbers, float initial, UnityEngine.Events.UnityAction<float> onChange)
        {
            if (slider == null) return;
            slider.minValue = min;
            slider.maxValue = max;
            slider.wholeNumbers = wholeNumbers;
            slider.SetValueWithoutNotify(initial);
            slider.onValueChanged.AddListener(v =>
            {
                if (_suppress) return;
                onChange(v);
            });
            onChange(initial);
        }

        private static void UpdateLabel(Text label, float v, bool whole)
        {
            if (label == null) return;
            label.text = whole ? Mathf.RoundToInt(v).ToString() : v.ToString("0.0");
        }

        public void PushFromSettings()
        {
            if (_painter == null) return;
            var s = _painter.ActiveSettings;
            _suppress = true;
            if (_radius != null) { _radius.SetValueWithoutNotify(s.brushRadius); UpdateLabel(_radiusVal, s.brushRadius, false); }
            if (_density != null) { _density.SetValueWithoutNotify(s.brushDensity); UpdateLabel(_densityVal, s.brushDensity, true); }
            if (_spacing != null) { _spacing.SetValueWithoutNotify(s.brushSpacing); UpdateLabel(_spacingVal, s.brushSpacing, false); }
            if (_surfaceOffset != null) { _surfaceOffset.SetValueWithoutNotify(s.surfaceOffset); UpdateLabel(_surfaceVal, s.surfaceOffset, false); }
            _suppress = false;
        }

        private void Update()
        {
            if (_painter == null || _radius == null) return;
            var s = _painter.ActiveSettings;
            if (!Mathf.Approximately(_radius.value, s.brushRadius) ||
                (_density != null && Mathf.RoundToInt(_density.value) != s.brushDensity))
            {
                PushFromSettings();
            }
        }
    }
}
