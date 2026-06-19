using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace LevelOps
{
    /// <summary>
    /// Runtime port of the spatial hash nested inside the editor PWB_BrushTool.
    /// Used for spacing checks during scatter and for erase. Unlike the editor
    /// version it owns its own identifier list (no editor-only static cache) and
    /// destroys objects with Object.Destroy instead of Undo.DestroyObjectImmediate.
    /// </summary>
    public class RuntimeSpatialHash
    {
        private const float _cellSize = 10f;
        private readonly Dictionary<Vector2Int, List<SmartBrushIdentifier>> _grid = new Dictionary<Vector2Int, List<SmartBrushIdentifier>>();
        private readonly Stack<List<SmartBrushIdentifier>> _listPool = new Stack<List<SmartBrushIdentifier>>();
        private List<SmartBrushIdentifier> _cachedIdentifiers;

        private static Vector2Int KeyOf(Vector3 pos)
        {
            return new Vector2Int(Mathf.FloorToInt(pos.x / _cellSize), Mathf.FloorToInt(pos.z / _cellSize));
        }

        public void Clear()
        {
            foreach (var kvp in _grid)
            {
                kvp.Value.Clear();
                _listPool.Push(kvp.Value);
            }
            _grid.Clear();
        }

        /// <summary>Drop the cached scene scan so the next Build re-scans the scene.</summary>
        public void InvalidateSceneCache()
        {
            _cachedIdentifiers = null;
        }

        public void Build(GameObject ignoreObj)
        {
            Clear();

            if (_cachedIdentifiers == null)
            {
                _cachedIdentifiers = Object.FindObjectsByType<SmartBrushIdentifier>(FindObjectsInactive.Exclude, FindObjectsSortMode.None).ToList();
            }

            foreach (var ident in _cachedIdentifiers)
            {
                if (ident == null) continue;
                if (ignoreObj != null && (ident.gameObject == ignoreObj || ignoreObj.transform.IsChildOf(ident.transform))) continue;
                Add(ident);
            }
        }

        public void Add(SmartBrushIdentifier ident)
        {
            if (ident == null) return;
            Vector2Int key = KeyOf(ident.transform.position);
            if (!_grid.TryGetValue(key, out var list))
            {
                list = _listPool.Count > 0 ? _listPool.Pop() : new List<SmartBrushIdentifier>();
                _grid[key] = list;
            }
            list.Add(ident);
            if (_cachedIdentifiers != null && !_cachedIdentifiers.Contains(ident)) _cachedIdentifiers.Add(ident);
        }

        public void Remove(SmartBrushIdentifier ident)
        {
            if (ident == null) return;
            Vector2Int key = KeyOf(ident.transform.position);
            if (_grid.TryGetValue(key, out var list))
            {
                list.Remove(ident);
            }
        }

        public bool IsOccupied(Vector3 pos, float sqrRadius, string brushGuid)
        {
            if (_grid.Count == 0) return false;

            float radius = Mathf.Sqrt(sqrRadius);
            int minX = Mathf.FloorToInt((pos.x - radius) / _cellSize);
            int maxX = Mathf.FloorToInt((pos.x + radius) / _cellSize);
            int minZ = Mathf.FloorToInt((pos.z - radius) / _cellSize);
            int maxZ = Mathf.FloorToInt((pos.z + radius) / _cellSize);

            for (int x = minX; x <= maxX; x++)
            {
                for (int z = minZ; z <= maxZ; z++)
                {
                    if (_grid.TryGetValue(new Vector2Int(x, z), out var list))
                    {
                        foreach (var ident in list)
                        {
                            if (ident != null && ident.BrushGuid == brushGuid && (ident.transform.position - pos).sqrMagnitude <= sqrRadius) return true;
                        }
                    }
                }
            }
            return false;
        }

        public void EraseInRadius(Vector3 strokeCenter, float radius, string brushGuid)
        {
            float sqrRadius = radius * radius;
            int minX = Mathf.FloorToInt((strokeCenter.x - radius) / _cellSize);
            int maxX = Mathf.FloorToInt((strokeCenter.x + radius) / _cellSize);
            int minZ = Mathf.FloorToInt((strokeCenter.z - radius) / _cellSize);
            int maxZ = Mathf.FloorToInt((strokeCenter.z + radius) / _cellSize);

            List<SmartBrushIdentifier> toDestroy = new List<SmartBrushIdentifier>();

            for (int x = minX; x <= maxX; x++)
            {
                for (int z = minZ; z <= maxZ; z++)
                {
                    if (_grid.TryGetValue(new Vector2Int(x, z), out var list))
                    {
                        foreach (var ident in list)
                        {
                            if (ident == null || ident.BrushGuid != brushGuid) continue;

                            bool shouldErase = false;
                            Vector3 diff = ident.transform.position - strokeCenter;
                            diff.y = 0;

                            if (diff.sqrMagnitude <= sqrRadius)
                            {
                                shouldErase = true;
                            }
                            else
                            {
                                Renderer[] renderers = ident.GetComponentsInChildren<Renderer>();
                                if (renderers.Length > 0)
                                {
                                    Bounds b = renderers[0].bounds;
                                    for (int i = 1; i < renderers.Length; i++) b.Encapsulate(renderers[i].bounds);
                                    if (b.SqrDistance(strokeCenter) <= sqrRadius) shouldErase = true;
                                }
                            }

                            if (shouldErase) toDestroy.Add(ident);
                        }
                    }
                }
            }

            foreach (var ident in toDestroy)
            {
                Remove(ident);
                _cachedIdentifiers?.Remove(ident);
                Object.Destroy(ident.gameObject);
            }
        }
    }
}
