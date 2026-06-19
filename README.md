# levelops-runtime

Runtime (Play-mode / build) overlay for the **LevelOps** level-painting tool: paint in-game instead of only in the Unity Editor.

Features:
- **Smart Paint voxel tool** with auto-tiling (Stroke / Box / Hollow / Ramp), 3D stairs, elevation lock, wireframe + on-screen preview.
- **Scatter Game Object brush** (radius / density / spacing / slope).
- **Self-building uGUI palette** with mode switch and settings.
- **Fly camera** for moving around while painting.

> ⚠️ **Requires the LevelOps asset** (commercial). This repo contains only the original mod code we wrote — it does **not** include LevelOps itself or any of its source files. You must own LevelOps. A few one-time edits to your LevelOps copy are needed — see **[INSTALL.md](INSTALL.md)**.

## Layout
```
Assets/LevelOps/Runtime/RuntimeEditor/   ← runtime tools (+ LevelOps.RuntimeEditor.asmdef)
Assets/LevelOps/Runtime/RuntimeEditor/UI/RuntimePaletteController.cs
Assets/LevelOps/Editor/RuntimeBrushMigration.cs
```

## Requirements
- Unity URP, new Input System (`com.unity.inputsystem`), uGUI.
- LevelOps installed in the same project (provides `Brush`, `SceneGrid`, `SmartRulesEngine`, etc.).

## Quick start (after INSTALL.md)
1. Add **Fly Camera** to your camera.
2. Add **Runtime Palette Controller** to an empty GameObject (auto-creates painters + EventSystem).
3. Give paint surfaces colliders.
4. Play → pick a brush → Smart Paint → drag. Ramp: point at / scroll to a second height, drag between two levels.

## License
Original code here is MIT (`LICENSE`) — covers only these files, not the LevelOps asset they interoperate with.
