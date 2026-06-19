using System.Collections.Generic;
using UnityEngine;

namespace LevelOps
{
    /// <summary>
    /// Pure, engine-only port of the scatter sampling math from the editor
    /// PWB_BrushTool.ProcessScatter. The non-portable parts (surface raycasting,
    /// occupancy lookup, instantiation) are delegated through IScatterEnvironment
    /// so the same loop can serve a runtime painter. This intentionally drops the
    /// editor-only features the runtime build does not ship: mirror placements,
    /// excluded-bounds blocking and the GPU preview pass.
    /// </summary>
    public interface IScatterEnvironment
    {
        /// <summary>
        /// Cast straight down from (xz, topY) to find a surface. Returns false when
        /// nothing valid is hit. blocked lets the environment veto a hit (e.g. it
        /// belongs to the brush being painted) without it counting as "no surface".
        /// </summary>
        bool TryGroundSample(float x, float z, float topY, LayerMask mask, string ignoreBrushGuid,
                             out Vector3 point, out Vector3 normal, out GameObject hitObj, out bool blocked);

        /// <summary>True if an instance of the same brush already sits within spacing.</summary>
        bool IsOccupied(Vector3 pos, float spacingSqr, string brushGuid);

        /// <summary>Instantiate the chosen item at the computed transform.</summary>
        void Spawn(PWB_SubItem item, Vector3 pos, Quaternion rot, Vector3 scale, GameObject hitObj, Brush brush);
    }

    public static class ScatterCore
    {
        // Reused per-call so the inner loop allocates nothing.
        private static readonly List<PWB_SubItem> _validItems = new List<PWB_SubItem>(64);

        private static void CollectValidItems(Brush brush)
        {
            _validItems.Clear();
            if (brush.items != null)
            {
                foreach (var item in brush.items)
                    if (item != null && item.prefab != null && item.enabled) _validItems.Add(item);
            }
            if (brush.smartSlots != null)
            {
                foreach (var slot in brush.smartSlots)
                {
                    if (slot.variations != null)
                        foreach (var v in slot.variations)
                            if (v != null && v.prefab != null && v.enabled) _validItems.Add(v);
                    if (slot.adjacentVariations != null)
                        foreach (var v in slot.adjacentVariations)
                            if (v != null && v.prefab != null && v.enabled) _validItems.Add(v);
                }
            }
        }

        private static PWB_SubItem GetWeightedRandomItem(List<PWB_SubItem> validItems, float totalWeight)
        {
            if (validItems.Count == 0) return null;
            if (totalWeight <= 0f) return validItems[Random.Range(0, validItems.Count)];

            float randomVal = Random.Range(0f, totalWeight);
            float currentSum = 0f;
            foreach (var item in validItems)
            {
                currentSum += item.probability;
                if (randomVal <= currentSum) return item;
            }
            return validItems[validItems.Count - 1];
        }

        /// <summary>
        /// Scatter one brush stamp centred at strokeCenter (with the surface normal
        /// of that center). spawnedCells tracks cells already painted this stroke so
        /// drag-stepping doesn't double up. Returns the number of objects spawned.
        /// </summary>
        public static int ProcessScatter(Brush brush, PWB_BrushSettings settings, Vector3 strokeCenter,
                                         Vector3 centerNormal, IScatterEnvironment env, HashSet<Vector2Int> spawnedCells)
        {
            CollectValidItems(brush);
            if (_validItems.Count == 0) return 0;

            float totalWeight = 0f;
            foreach (var i in _validItems) totalWeight += i.probability;

            float spacingSqr = settings.brushSpacing * settings.brushSpacing;

            float minCellByRadius = settings.brushRadius / 12f;
            float cellSize = Mathf.Max(0.2f, settings.brushSpacing, minCellByRadius);

            float r = settings.brushRadius;
            float radiusSqr = r * r;
            float area = Mathf.PI * radiusSqr;
            float cellArea = cellSize * cellSize;
            int estimatedCells = Mathf.Max(1, Mathf.CeilToInt(area / cellArea));
            float fillProbability = Mathf.Clamp01((float)settings.brushDensity / estimatedCells);

            if (estimatedCells > 800)
            {
                float scale = Mathf.Sqrt(estimatedCells / 800f);
                cellSize *= scale;
                estimatedCells = 800;
                fillProbability = Mathf.Clamp01((float)settings.brushDensity / 800f);
            }

            int minX = Mathf.FloorToInt((strokeCenter.x - r) / cellSize);
            int maxX = Mathf.FloorToInt((strokeCenter.x + r) / cellSize);
            int minZ = Mathf.FloorToInt((strokeCenter.z - r) / cellSize);
            int maxZ = Mathf.FloorToInt((strokeCenter.z + r) / cellSize);

            Random.State oldState = Random.state;
            Plane centerPlane = new Plane(centerNormal, strokeCenter);

            int maxToSpawn = settings.brushDensity;
            int spawnedThisCall = 0;

            for (int x = minX; x <= maxX; x++)
            {
                for (int z = minZ; z <= maxZ; z++)
                {
                    Vector2Int cellKey = new Vector2Int(x, z);
                    if (spawnedCells != null && spawnedCells.Contains(cellKey)) continue;

                    int seed = (x * 73856093) ^ (z * 19349663);
                    Random.InitState(seed);

                    float offsetX = Random.Range(0f, cellSize);
                    float offsetZ = Random.Range(0f, cellSize);
                    Vector3 target3DPos = new Vector3(x * cellSize + offsetX, strokeCenter.y, z * cellSize + offsetZ);

                    float dx = target3DPos.x - strokeCenter.x;
                    float dz = target3DPos.z - strokeCenter.z;
                    if ((dx * dx + dz * dz) > radiusSqr) continue;

                    if (Random.value > fillProbability)
                    {
                        if (spawnedCells != null) spawnedCells.Add(cellKey);
                        continue;
                    }

                    if (!env.TryGroundSample(target3DPos.x, target3DPos.z, strokeCenter.y + 1000f,
                                             settings.layerMask, brush.BrushId,
                                             out Vector3 hitPoint, out Vector3 hitNormal, out GameObject hitObj, out bool blocked))
                    {
                        // Final fallback: the brush center plane.
                        Ray planeRay = new Ray(new Vector3(target3DPos.x, strokeCenter.y + 1000f, target3DPos.z), Vector3.down);
                        if (!centerPlane.Raycast(planeRay, out float pDist)) continue;
                        hitPoint = planeRay.GetPoint(pDist);
                        hitNormal = centerPlane.normal;
                        hitObj = null;
                    }
                    else if (blocked)
                    {
                        continue;
                    }

                    bool isTerrain = hitObj != null && hitObj.GetComponent<Terrain>() != null;
                    if (settings.brushSurfaceType == PWB_SurfaceType.TerrainOnly && !isTerrain) continue;
                    if (settings.brushSurfaceType == PWB_SurfaceType.MeshesOnly && isTerrain) continue;

                    PWB_SubItem item = GetWeightedRandomItem(_validItems, totalWeight);
                    if (item == null || item.prefab == null) continue;

                    Quaternion baseRot = Quaternion.Euler(item.rotationOffset);
                    Quaternion randomRot = brush.GetRandomRotation();
                    Quaternion finalRot = randomRot * baseRot;

                    Vector3 finalScale = Vector3.Scale(item.prefab.transform.localScale, item.scaleMultiplier);
                    if (brush.randomScale) finalScale = Vector3.Scale(finalScale, brush.GetRandomScale());

                    // Brush mask: only paint onto objects belonging to a specific brush.
                    if (settings.brushMaskTarget != null)
                    {
                        if (hitObj == null) continue;
                        var ident = hitObj.GetComponentInParent<SmartBrushIdentifier>();
                        if (ident == null || ident.BrushGuid != settings.brushMaskTarget.BrushId) continue;
                    }

                    float slopeAngle = Vector3.Angle(Vector3.up, hitNormal);
                    if (slopeAngle > settings.brushMaxSlope) continue;

                    if (env.IsOccupied(hitPoint, spacingSqr, brush.BrushId)) continue;

                    env.Spawn(item, hitPoint, finalRot, finalScale, hitObj, brush);

                    if (spawnedCells != null) spawnedCells.Add(cellKey);

                    spawnedThisCall++;
                    if (spawnedThisCall >= maxToSpawn) goto END_SCATTER;
                }
            }

        END_SCATTER:
            Random.state = oldState;
            return spawnedThisCall;
        }
    }
}
