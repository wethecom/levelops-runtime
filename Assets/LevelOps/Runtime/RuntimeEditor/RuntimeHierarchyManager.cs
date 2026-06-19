using System.Collections.Generic;
using UnityEngine;

namespace LevelOps
{
    /// <summary>
    /// Runtime port of the editor PWB_HierarchyManager. Picks/creates a parent
    /// transform for spawned objects based on the brush settings' parenting mode.
    /// Drops the editor-only PrefabUtility prefab-root resolution and Undo.
    /// </summary>
    public static class RuntimeHierarchyManager
    {
        private const string AutoToolName = "Brush";

        private static readonly Dictionary<string, Transform> _folderCache = new Dictionary<string, Transform>();

        public static void ClearCache() => _folderCache.Clear();

        public static Transform GetSmartParent(PWB_BrushSettings settings, Brush brush, GameObject hitObject = null)
        {
            if (settings == null) return null;

            if (settings.parentingMode == PWB_ParentingMode.None)
                return null;

            if (settings.parentingMode == PWB_ParentingMode.ParentToHitObject)
            {
                Transform hitParent = TryGetHitObjectParent(hitObject);
                if (hitParent != null) return hitParent;
                return GetAutoOrSingleParent(settings, brush);
            }

            if (settings.parentingMode == PWB_ParentingMode.AutoCreateSubParents)
                return GetAutoSubParent(brush);

            return GetSingleParent(settings);
        }

        private static Transform TryGetHitObjectParent(GameObject hitObject)
        {
            if (hitObject == null) return null;
            if (hitObject.GetComponentInParent<Terrain>() != null) return null;
            return hitObject.transform;
        }

        private static Transform GetAutoOrSingleParent(PWB_BrushSettings settings, Brush brush)
        {
            if (!string.IsNullOrEmpty(settings.parentName) && settings.parentName != "Environment_Art")
                return GetSingleParent(settings);
            return GetAutoSubParent(brush);
        }

        private static Transform GetSingleParent(PWB_BrushSettings settings)
        {
            string pName = string.IsNullOrEmpty(settings.parentName) ? "_Environment_Props" : settings.parentName;
            return GetOrCreateFolder(null, pName);
        }

        private static Transform GetAutoSubParent(Brush brush)
        {
            string rootName = "[LevelOps_Auto]";
            string brushName = brush != null && !string.IsNullOrEmpty(brush.brushName) ? brush.brushName : "Default_Brush";

            Transform rootFolder = GetOrCreateFolder(null, rootName);
            Transform toolFolder = GetOrCreateFolder(rootFolder, AutoToolName);
            Transform brushFolder = GetOrCreateFolder(toolFolder, brushName);
            return brushFolder;
        }

        private static Transform GetOrCreateFolder(Transform parent, string folderName)
        {
            string path = parent == null ? folderName : $"{parent.name}/{folderName}";

            if (_folderCache.TryGetValue(path, out Transform cached) && cached != null)
                return cached;

            Transform found = null;
            if (parent == null)
            {
                GameObject go = GameObject.Find(folderName);
                if (go != null) found = go.transform;
            }
            else
            {
                found = parent.Find(folderName);
            }

            if (found != null)
            {
                _folderCache[path] = found;
                return found;
            }

            GameObject newFolder = new GameObject(folderName);
            if (parent != null) newFolder.transform.SetParent(parent);

            _folderCache[path] = newFolder.transform;
            return newFolder.transform;
        }
    }
}
