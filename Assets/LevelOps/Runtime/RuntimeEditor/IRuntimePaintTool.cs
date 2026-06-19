namespace LevelOps
{
    /// <summary>
    /// Common surface for the runtime painting tools (scatter brush, smart paint) so
    /// the palette can drive whichever mode is active without knowing the concrete type.
    /// Both implementations are MonoBehaviours, so the palette toggles them via .enabled.
    /// </summary>
    public interface IRuntimePaintTool
    {
        Brush ActiveBrush { get; }
        PWB_BrushSettings ActiveSettings { get; }
        void SetActiveBrush(Brush brush);
    }
}
