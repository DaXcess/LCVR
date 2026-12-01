using UnityEngine;

namespace LCVR.Physics.Interactions;

internal static class LadderGeometry
{
    private const float MAX_HAND_REACH = 1.8f;
    private const float MAX_TOP_RISE = 1.25f;
    private const float MAX_TOP_REACH = 1.8f;
    private const float TOP_CLEARANCE = 0.06f;
    private const float DESCENT_MAX_DROP = 1.9f;

    public static bool CanReach(Vector3 headset, Vector3 contact, int mask)
    {
        if ((contact - headset).sqrMagnitude > MAX_HAND_REACH * MAX_HAND_REACH)
            return false;

        var sightEnd = Vector3.MoveTowards(contact, headset, 0.08f);
        return !UnityEngine.Physics.Linecast(headset, sightEnd, mask, QueryTriggerInteraction.Ignore);
    }

    public static bool CanReturnToLedge(CharacterController capsule, Vector3 destination, int mask)
    {
        var (centerOffset, _, halfHeight) = GetCapsuleGeometry(capsule);
        var feet = destination + Vector3.up * (centerOffset.y - halfHeight);
        return HasFooting(feet, mask) && IsLedgePathClear(capsule, capsule.transform.position, destination, mask);
    }

    public static bool TryGetDescentMount(CharacterController capsule, BoxCollider box, InteractTrigger trigger,
        Vector3 headset, int mask, out Vector3 mount, out Vector3 rung)
    {
        mount = default;
        rung = default;
        if (!trigger.ladderHorizontalPosition)
            return false;

        var body = capsule.transform.position;
        var top = trigger.topOfLadderPosition.position;
        var (centerOffset, radius, halfHeight) = GetCapsuleGeometry(capsule);
        var feet = body + Vector3.up * (centerOffset.y - halfHeight);
        var distanceToTop = Vector3.ProjectOnPlane(top - feet, Vector3.up).sqrMagnitude;
        if (Mathf.Abs(feet.y - top.y) > 0.55f || distanceToTop > MAX_TOP_REACH * MAX_TOP_REACH || !HasFooting(feet, mask))
            return false;

        var center = box.transform.TransformPoint(box.center);
        var axis = box.transform.up;
        var authoredStand = trigger.ladderHorizontalPosition.position;
        var outward = Vector3.ProjectOnPlane(authoredStand - PointAtHeight(authoredStand.y), Vector3.up);
        if (outward.sqrMagnitude < 0.01f)
            return false;

        var reachHeight = Mathf.Min(top.y + 0.1f, box.bounds.max.y - 0.12f);
        var nextBodyHeight = body.y + reachHeight + 0.55f - headset.y;
        var drop = body.y - nextBodyHeight;
        if (drop < 0.2f || drop > DESCENT_MAX_DROP)
            return false;

        var standoff = Mathf.Max(outward.magnitude, radius + 0.18f);
        var direction = outward.normalized;
        var contact = box.ClosestPoint(PointAtHeight(reachHeight));
        var candidate = PointAtHeight(nextBodyHeight) + direction * standoff;
        if (IsMountClear(candidate))
        {
            mount = candidate;
            rung = contact;
            return true;
        }

        candidate += direction * 0.2f;
        if (!IsMountClear(candidate))
            return false;

        mount = candidate;
        rung = contact;
        return true;

        Vector3 PointAtHeight(float height) => center + axis * ((height - center.y) / axis.y);

        bool IsMountClear(Vector3 point)
        {
            var mountedHead = headset + point - body;
            return Vector3.ProjectOnPlane(point - body, Vector3.up).sqrMagnitude <= MAX_TOP_REACH * MAX_TOP_REACH &&
                   CanReach(mountedHead, contact, mask) && IsLedgePathClear(capsule, body, point, mask);
        }
    }

    private static bool HasFooting(Vector3 feet, int mask)
    {
        return UnityEngine.Physics.Raycast(feet + Vector3.up * 0.12f, Vector3.down, 0.35f, mask,
            QueryTriggerInteraction.Ignore);
    }

    public static bool TryGetLanding(CharacterController capsule, Vector3 top, float headHeight, int mask,
        out Vector3 landing)
    {
        landing = default;
        var position = capsule.transform.position;
        var (centerOffset, _, halfHeight) = GetCapsuleGeometry(capsule);
        var feet = position.y + centerOffset.y - halfHeight;

        if (top.y - feet > MAX_TOP_RISE || top.y < feet - 0.35f || headHeight < top.y + 0.1f ||
            Vector3.ProjectOnPlane(top - position, Vector3.up).sqrMagnitude > MAX_TOP_REACH * MAX_TOP_REACH)
            return false;

        if (!UnityEngine.Physics.Raycast(top + Vector3.up * 0.35f, Vector3.down, out var ground, 0.7f, mask,
                QueryTriggerInteraction.Ignore) || Vector3.Angle(ground.normal, Vector3.up) > capsule.slopeLimit)
            return false;

        landing = new Vector3(top.x, ground.point.y + TOP_CLEARANCE - centerOffset.y + halfHeight, top.z);
        return landing.y - position.y <= MAX_TOP_RISE && landing.y >= position.y - 0.35f &&
               IsLedgePathClear(capsule, position, landing, mask);
    }

    private static (Vector3 centerOffset, float radius, float halfHeight) GetCapsuleGeometry(CharacterController capsule)
    {
        var body = capsule.transform;
        var scale = body.lossyScale;
        var radius = capsule.radius * Mathf.Max(Mathf.Abs(scale.x), Mathf.Abs(scale.z));
        var halfHeight = Mathf.Max(radius, capsule.height * Mathf.Abs(scale.y) * 0.5f);
        return (body.TransformPoint(capsule.center) - body.position, radius, halfHeight);
    }

    private static bool IsLedgePathClear(CharacterController capsule, Vector3 position, Vector3 landing, int mask)
    {
        var (centerOffset, radius, halfHeight) = GetCapsuleGeometry(capsule);
        var lift = Mathf.Max(position.y, landing.y) + TOP_CLEARANCE - position.y;
        var raised = position + Vector3.up * lift;
        var across = new Vector3(landing.x, raised.y, landing.z);
        var segment = Vector3.up * (halfHeight - radius);
        var clearanceRadius = Mathf.Max(0.01f, radius - Mathf.Min(radius * 0.1f, capsule.skinWidth));
        return !BlockedAt(raised) && !BlockedAt(across) && !BlockedAt(landing) &&
               !BlockedBetween(position, raised) && !BlockedBetween(raised, across) && !BlockedBetween(across, landing);

        bool BlockedAt(Vector3 point)
        {
            var center = point + centerOffset;
            return UnityEngine.Physics.CheckCapsule(center - segment, center + segment, clearanceRadius, mask,
                QueryTriggerInteraction.Ignore);
        }

        bool BlockedBetween(Vector3 from, Vector3 to)
        {
            var delta = to - from;
            var center = from + centerOffset;
            return delta.sqrMagnitude > 0.000001f && UnityEngine.Physics.CapsuleCast(center - segment, center + segment,
                clearanceRadius, delta.normalized, delta.magnitude, mask, QueryTriggerInteraction.Ignore);
        }
    }
}
