#if UNITY_EDITOR
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace LevelOps
{
    /// <summary>
    /// One-shot editor utilities to prepare scatter Brush assets for the runtime
    /// palette: relocate them under a Resources folder (so Resources.LoadAll finds
    /// them in a build), bake their category from the source folder, and bake a
    /// persistent icon from the prefab preview (AssetPreview is editor-only).
    /// </summary>
    public static class RuntimeBrushMigration
    {
        private const string SourceRoot = "Assets/LevelOps/Brushes";
        private const string DestRoot = "Assets/LevelOps/Resources/LevelOpsBrushes";
        private const string IconFolder = DestRoot + "/_Icons";

        [MenuItem("LevelOps/Runtime/1. Migrate Brushes To Resources")]
        public static void MigrateBrushesToResources()
        {
            EnsureFolder(DestRoot);

            string[] guids = AssetDatabase.FindAssets("t:Brush");
            int moved = 0, categorized = 0;

            foreach (var guid in guids)
            {
                string path = AssetDatabase.GUIDToAssetPath(guid).Replace("\\", "/");
                var brush = AssetDatabase.LoadAssetAtPath<Brush>(path);
                if (brush == null) continue;

                // Derive category from the immediate subfolder under the source root.
                string category = "Default";
                if (path.StartsWith(SourceRoot + "/"))
                {
                    string rel = path.Substring(SourceRoot.Length + 1);
                    int slash = rel.IndexOf('/');
                    category = slash > 0 ? rel.Substring(0, slash) : "Root";
                }
                else if (path.StartsWith(DestRoot + "/"))
                {
                    string rel = path.Substring(DestRoot.Length + 1);
                    int slash = rel.IndexOf('/');
                    category = slash > 0 ? rel.Substring(0, slash) : "Root";
                }

                if (brush.category != category)
                {
                    brush.category = category;
                    EditorUtility.SetDirty(brush);
                    categorized++;
                }

                // Move into Resources/<Category>/, preserving the file name & GUID.
                if (!path.StartsWith(DestRoot + "/"))
                {
                    string destDir = $"{DestRoot}/{category}";
                    EnsureFolder(destDir);
                    string fileName = Path.GetFileName(path);
                    string destPath = AssetDatabase.GenerateUniqueAssetPath($"{destDir}/{fileName}");
                    string error = AssetDatabase.MoveAsset(path, destPath);
                    if (string.IsNullOrEmpty(error)) moved++;
                    else Debug.LogError($"[LevelOps] Failed to move {path} -> {destPath}: {error}");
                }
            }

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
            Debug.Log($"[LevelOps] Brush migration complete. Moved {moved}, categorized {categorized}. " +
                      $"Brushes now under {DestRoot}. Run 'Bake Brush Icons' next.");
        }

        // --- Async icon baking (AssetPreview loads over several frames) ---
        private static Queue<Brush> _bakeQueue;
        private static int _bakeTotal;

        [MenuItem("LevelOps/Runtime/2. Bake Brush Icons")]
        public static void BakeBrushIcons()
        {
            EnsureFolder(IconFolder);

            var brushes = AssetDatabase.FindAssets("t:Brush")
                .Select(g => AssetDatabase.LoadAssetAtPath<Brush>(AssetDatabase.GUIDToAssetPath(g)))
                .Where(b => b != null && b.items != null && b.items.Count > 0 && b.items[0].prefab != null)
                .ToList();

            if (brushes.Count == 0)
            {
                Debug.LogWarning("[LevelOps] No brushes with a prefab to bake icons for.");
                return;
            }

            // Warm up previews so the editor starts rendering them.
            foreach (var b in brushes) AssetPreview.GetAssetPreview(b.items[0].prefab);

            _bakeQueue = new Queue<Brush>(brushes);
            _bakeTotal = brushes.Count;
            EditorApplication.update += BakeTick;
        }

        private static void BakeTick()
        {
            if (_bakeQueue == null || _bakeQueue.Count == 0)
            {
                FinishBaking();
                return;
            }

            // Don't hammer; wait until the editor has finished loading previews.
            if (AssetPreview.IsLoadingAssetPreviews()) return;

            var brush = _bakeQueue.Peek();
            GameObject prefab = brush.items[0].prefab;
            Texture2D preview = AssetPreview.GetAssetPreview(prefab);

            if (preview == null)
            {
                // Still not ready this tick; try again next tick.
                AssetPreview.GetAssetPreview(prefab);
                return;
            }

            _bakeQueue.Dequeue();

            Texture2D readable = ToReadable(preview);
            string iconPath = $"{IconFolder}/{brush.name}_icon.png";
            File.WriteAllBytes(iconPath, readable.EncodeToPNG());
            Object.DestroyImmediate(readable);

            AssetDatabase.ImportAsset(iconPath, ImportAssetOptions.ForceUpdate);
            var icon = AssetDatabase.LoadAssetAtPath<Texture2D>(iconPath);
            brush.icon = icon;
            EditorUtility.SetDirty(brush);

            EditorUtility.DisplayProgressBar("Baking Brush Icons",
                brush.name, 1f - (_bakeQueue.Count / (float)_bakeTotal));
        }

        private static void FinishBaking()
        {
            EditorApplication.update -= BakeTick;
            EditorUtility.ClearProgressBar();
            _bakeQueue = null;
            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
            Debug.Log($"[LevelOps] Baked icons for {_bakeTotal} brush(es) into {IconFolder}.");
        }

        private static Texture2D ToReadable(Texture2D src)
        {
            RenderTexture rt = RenderTexture.GetTemporary(src.width, src.height, 0, RenderTextureFormat.ARGB32);
            Graphics.Blit(src, rt);
            RenderTexture prev = RenderTexture.active;
            RenderTexture.active = rt;
            var dst = new Texture2D(src.width, src.height, TextureFormat.RGBA32, false);
            dst.ReadPixels(new Rect(0, 0, src.width, src.height), 0, 0);
            dst.Apply();
            RenderTexture.active = prev;
            RenderTexture.ReleaseTemporary(rt);
            return dst;
        }

        private static void EnsureFolder(string path)
        {
            if (AssetDatabase.IsValidFolder(path)) return;
            string parent = Path.GetDirectoryName(path).Replace("\\", "/");
            string leaf = Path.GetFileName(path);
            if (!AssetDatabase.IsValidFolder(parent)) EnsureFolder(parent);
            AssetDatabase.CreateFolder(parent, leaf);
        }
    }
}
#endif
