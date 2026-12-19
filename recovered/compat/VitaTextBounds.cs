using UnityEngine;

namespace SHCompat
{
    public static class VitaTextBounds
    {
        // Both locals belong to one GetScreenRect call, after RebuildMesh has
        // updated the box. Never reuse a layout across calls or text objects.
        public static Bounds Read(TypogenicText text, ref bool cached, ref Bounds value)
        {
            if (cached)
                return value;

            var box = text.GetComponent<BoxCollider>();
            if (!VitaPostFX.Enabled() || box == null || !box.enabled || !box.gameObject.activeInHierarchy)
                return box.bounds;

            // Match Radical's collider_world_bounds, including signed scale and
            // rotated parents, without publishing every dirty physics transform
            // just to project a UI rectangle.
            var transform = box.transform;
            if (transform == null)
                return box.bounds;
            var center = box.center;
            var half = box.size * 0.5f;
            var lo = Vector3.positiveInfinity;
            var hi = Vector3.negativeInfinity;
            for (int i = 0; i < 8; ++i)
            {
                var corner = center + new Vector3(
                    (i & 1) == 0 ? -half.x : half.x,
                    (i & 2) == 0 ? -half.y : half.y,
                    (i & 4) == 0 ? -half.z : half.z);
                var point = transform.TransformPoint(corner);
                lo = Vector3.Min(lo, point);
                hi = Vector3.Max(hi, point);
            }
            value = new Bounds((lo + hi) * 0.5f, hi - lo);
            cached = true;
            return value;
        }
    }
}
