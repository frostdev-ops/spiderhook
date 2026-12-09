// SPDX-License-Identifier: MIT
using System.Numerics;
using Kiln;

namespace SpiderHook.Core;

internal static class RayMath
{
    public const int MinRange = 5;
    public const int MaxRange = 60;
    public const int MinRemoveDelay = 1;
    public const int MaxRemoveDelay = 30;
    public const double GameRange = 18.5;        // the game refuses a pull to an anchor entity farther away
    public const double HelperDistance = 16.0;   // where the helper anchor goes for walls farther away
    public const double NearDistance = 2.5;      // "standing on it"
    public const double MaxSegmentLength = 250.0;
    public const double MinSegmentLength = 0.01;

    public static int ClampRange(int range) => Math.Clamp(range, MinRange, MaxRange);

    public static int ClampRemoveDelay(int seconds) => Math.Clamp(seconds, MinRemoveDelay, MaxRemoveDelay);

    public static WorldPosition Along(WorldPosition origin, Vector3 dir, double t) =>
        new(origin.X + dir.X * t, origin.Y + dir.Y * t, origin.Z + dir.Z * t);

    public static bool IsFinite(WorldPosition p) =>
        double.IsFinite(p.X) && double.IsFinite(p.Y) && double.IsFinite(p.Z);

    public static bool IsFinite(Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    /// <summary>Computes the ray distance bounds [tStart, tMax] along <paramref name="camDir"/> from
    /// <paramref name="camOrigin"/> such that points lie in front of the character and within
    /// <paramref name="maxRange"/> metres of <paramref name="playerPos"/>.</summary>
    public static bool TryComputeRaySegment(
        WorldPosition camOrigin,
        Vector3 camDir,
        float camDist,
        WorldPosition playerPos,
        double maxRange,
        out Vector3 unitDir,
        out double tStart,
        out double tMax)
    {
        unitDir = default;
        tStart = 0;
        tMax = 0;
        if (!IsFinite(camOrigin) || !IsFinite(playerPos) || !IsFinite(camDir)) return false;
        if (!float.IsFinite(camDist) || camDist < 0f || !double.IsFinite(maxRange) || maxRange <= 0) return false;

        var lenSq = camDir.LengthSquared();
        if (lenSq < 1e-6f) return false;
        unitDir = MathF.Abs(lenSq - 1f) < 1e-4f ? camDir : camDir / MathF.Sqrt(lenSq);

        tStart = Math.Max(0.5, (double)camDist + 0.5);
        var dx = camOrigin.X - playerPos.X;
        var dy = camOrigin.Y - playerPos.Y;
        var dz = camOrigin.Z - playerPos.Z;
        var b = (double)unitDir.X * dx + (double)unitDir.Y * dy + (double)unitDir.Z * dz;
        var c = dx * dx + dy * dy + dz * dz - maxRange * maxRange;
        var disc = b * b - c;
        tMax = disc > 0 ? -b + Math.Sqrt(disc) : 0;
        if (tMax - tStart > MaxSegmentLength) tMax = tStart + MaxSegmentLength;
        return tMax - tStart > MinSegmentLength;
    }

    public static WorldPosition ComputeAnchorPoint(WorldPosition camOrigin, Vector3 unitDir, double hitDistanceFromCam, double tStart) =>
        Along(camOrigin, unitDir, Math.Max(hitDistanceFromCam - 0.5, tStart));

    public static WorldPosition ComputePlacementSpot(WorldPosition playerPos, WorldPosition anchor, bool placeOnly, out bool isFar)
    {
        if (!placeOnly && playerPos.DistanceTo(anchor) > GameRange)
        {
            var len = playerPos.DistanceTo(anchor);
            if (len > 1e-3)
            {
                var to = new Vector3(
                    (float)((anchor.X - playerPos.X) / len),
                    (float)((anchor.Y - playerPos.Y) / len),
                    (float)((anchor.Z - playerPos.Z) / len));
                isFar = true;
                return Along(playerPos, to, HelperDistance);
            }
        }
        isFar = false;
        return anchor;
    }

    /// <summary>Projects a client static-collider crosshair hit onto the player's aim ray, verifying it lies ahead
    /// of the character, near the aim ray, and within <paramref name="maxRange"/> of the player.</summary>
    public static bool TryProjectCrosshairHit(
        WorldPosition camOrigin,
        Vector3 unitDir,
        WorldPosition playerPos,
        WorldPosition hitPos,
        double tStart,
        double maxRange,
        out double hitDistanceFromCam)
    {
        hitDistanceFromCam = 0;
        if (!IsFinite(hitPos) || !IsFinite(camOrigin) || !IsFinite(playerPos)) return false;
        if (hitPos.DistanceTo(playerPos) > maxRange) return false;

        var rx = hitPos.X - camOrigin.X;
        var ry = hitPos.Y - camOrigin.Y;
        var rz = hitPos.Z - camOrigin.Z;
        var proj = rx * unitDir.X + ry * unitDir.Y + rz * unitDir.Z;
        if (proj < tStart) return false;

        var px = rx - proj * unitDir.X;
        var py = ry - proj * unitDir.Y;
        var pz = rz - proj * unitDir.Z;
        var perpSq = px * px + py * py + pz * pz;
        if (perpSq > 1.0) return false;

        hitDistanceFromCam = proj;
        return true;
    }

    /// <summary>Validates a client static-collider hit against the server's verified voxel raycast and segment bounds.</summary>
    public static bool TryAcceptCrosshairHit(
        WorldPosition camOrigin,
        Vector3 unitDir,
        WorldPosition playerPos,
        WorldPosition hitPos,
        double tStart,
        double tMax,
        double maxRange,
        bool voxelVerified,
        double? voxelHitDistanceFromCam,
        out double hitDistanceFromCam)
    {
        hitDistanceFromCam = 0;
        if (!voxelVerified) return false;
        if (!TryProjectCrosshairHit(camOrigin, unitDir, playerPos, hitPos, tStart, maxRange, out var chT)) return false;
        if (chT > tMax) return false;
        if (voxelHitDistanceFromCam is { } vt && chT >= vt) return false;
        hitDistanceFromCam = chT;
        return true;
    }

    public static Quaternion FacingYawRotation(Vector3 dir)
    {
        var horizSq = dir.X * dir.X + dir.Z * dir.Z;
        if (horizSq < 1e-6f || !IsFinite(dir)) return Quaternion.Identity;
        return Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.Atan2(-dir.X, -dir.Z));
    }
}
