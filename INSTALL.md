# Install

These are the one-time edits to make **LevelOps run at runtime**. They modify files that belong to the LevelOps asset, so they aren't included here — you apply them to your own licensed copy. Do these **before** importing this overlay (the overlay won't compile until they're done).

> Tip: the editor utility `RuntimeBrushMigration.cs` (included) automates the brush relocation in step 5 via the menu **LevelOps ▸ Runtime**.

## 1. Move the auto-tiling core into the runtime assembly
The solver is Editor-only in stock LevelOps; the runtime tools need it at runtime.

Move these three files from `Assets/LevelOps/Editor/` to a new folder `Assets/LevelOps/Runtime/SmartCore/`:
- `SceneGrid.cs`
- `SmartRulesEngine.cs`
- `SmartSolver.cs`

In each moved file, delete the leading `#if UNITY_EDITOR` line and the trailing `#endif`. In `SmartRulesEngine.cs` also delete the now-unused `using UnityEditor;`.
(They use no editor-only APIs, so they compile fine at runtime.)

## 2. Make `PWB_Socket.cs` build-safe — `Assets/LevelOps/Runtime/PWB_Socket.cs`
Delete the leading `#if UNITY_EDITOR` and the trailing `#endif` (the whole file is needlessly wrapped; it uses only `UnityEngine`).

## 3. Make `PWB_SmartRuleDefinition.cs` build-safe — `Assets/LevelOps/Runtime/PWB_SmartRuleDefinition.cs`
- Wrap the `using UnityEditor;` line in `#if UNITY_EDITOR` / `#endif`.
- Wrap the editor-only methods in `#if UNITY_EDITOR` / `#endif`: `ApplyVisualStateToRules`, `ApplyDirection`, `RouteItemToRole`, `GetOrCreateUniversalSocket`.
- Leave `DetermineRoleFromVisuals`, `GetRole`, `GetSocketForSide`, `GetRotatedOffset` **unguarded** (`GetRole` calls `DetermineRoleFromVisuals`).

## 4. Add palette fields to `Brush.cs` — `Assets/LevelOps/Runtime/Brush.cs`
Add two serialized fields (used for runtime palette grouping + thumbnails):
```csharp
public string category = "Default";
public Texture2D icon;
```

## 5. Brushes in a Resources folder (so they load in a build)
Move the scatter `Brush` assets to `Assets/LevelOps/Resources/LevelOpsBrushes/<Category>/` (preserving their `.meta` so GUIDs survive). Then run **LevelOps ▸ Runtime ▸ 2. Bake Brush Icons** to fill in thumbnails. Optionally point the editor `PaletteWindow.ROOT_PATH` at `Assets/LevelOps/Resources/LevelOpsBrushes`.

## 6. Import this overlay
Copy this repo's `Assets/LevelOps/Runtime/RuntimeEditor/` and `Assets/LevelOps/Editor/RuntimeBrushMigration.cs` into the project. The `LevelOps.RuntimeEditor.asmdef` references `LevelOps.Runtime` and `Unity.InputSystem`.

When it compiles, see the README quick-start.
