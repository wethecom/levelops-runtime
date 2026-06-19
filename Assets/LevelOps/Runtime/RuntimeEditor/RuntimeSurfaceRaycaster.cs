using UnityEngine;

namespace LevelOps
{
    /// <summary>
    /// Runtime replacement for the editor's collider-less Burst mesh raycaster.
    /// Uses Physics against colliders (terrain colliders included). Surfaces must
    /// have a Collider to be paintable at runtime; the painter supplies a y=0
    /// plane fallback for empty scenes.
    /// </summary>
    public static class RuntimeSurfaceRaycaster
    {
        private static readonly RaycastHit[] _buffer = new RaycastHit[32];

        /// <summary>
        /// Cast a ray and return the nearest surface hit. Hits belonging to the
        /// active brush (ignoreBrushGuid) are skipped so the brush paints "through"
        /// its own objects onto the ground beneath. If every hit belongs to the
        /// active brush, blocked is true (the sample should be discarded rather than
        /// treated as empty space).
        /// </summary>
        public static bool TryHit(Ray ray, float maxDistance, LayerMask mask, string ignoreBrushGuid,
                                  out Vector3 point, out Vector3 normal, out GameObject hitObj, out bool blocked)
        {
            point = Vector3.zero;
            normal = Vector3.up;
            hitObj = null;
            blocked = false;

            int count = Physics.RaycastNonAlloc(ray, _buffer, maxDistance, mask, QueryTriggerInteraction.Ignore);
            if (count == 0) return false;

            int nearestAnyIdx = -1;
            float nearestAnyDist = float.MaxValue;
            int nearestValidIdx = -1;
            float nearestValidDist = float.MaxValue;

            bool checkGuid = !string.IsNullOrEmpty(ignoreBrushGuid);

            for (int i = 0; i < count; i++)
            {
                float d = _buffer[i].distance;

                if (d < nearestAnyDist)
                {
                    nearestAnyDist = d;
                    nearestAnyIdx = i;
                }

                bool isOwnBrush = false;
                if (checkGuid)
                {
                    var ident = _buffer[i].collider.GetComponentInParent<SmartBrushIdentifier>();
                    if (ident != null && ident.BrushGuid == ignoreBrushGuid) isOwnBrush = true;
                }

                if (!isOwnBrush && d < nearestValidDist)
                {
                    nearestValidDist = d;
                    nearestValidIdx = i;
                }
            }

            if (nearestValidIdx >= 0)
            {
                ref RaycastHit hit = ref _buffer[nearestValidIdx];
                point = hit.point;
                normal = hit.normal;
                hitObj = hit.collider.gameObject;
                blocked = false;
                return true;
            }

            // Every hit belonged to the active brush: report the nearest as blocked.
            if (nearestAnyIdx >= 0)
            {
                ref RaycastHit hit = ref _buffer[nearestAnyIdx];
                point = hit.point;
                normal = hit.normal;
                hitObj = hit.collider.gameObject;
                blocked = true;
                return true;
            }

            return false;
        }
    }
}
