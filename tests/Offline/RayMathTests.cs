// SPDX-License-Identifier: MIT
using System.Numerics;
using Kiln;
using SpiderHook.Core;

namespace SpiderHook.Offline;

public sealed class RayMathTests
{
    [Fact]
    public void TryComputeRaySegment_places_end_on_player_range_sphere()
    {
        var player = new WorldPosition(100, 50, 200);
        var camOrigin = new WorldPosition(100, 52, 196); // ~4.47 m behind/above player
        var camDir = Vector3.Normalize(new Vector3(0.4f, 0.2f, 1.0f));
        const float camDist = 4.0f;
        const double maxRange = 18.0;

        var ok = RayMath.TryComputeRaySegment(camOrigin, camDir, camDist, player, maxRange,
            out var unitDir, out var tStart, out var tMax);

        Assert.True(ok);
        Assert.Equal(4.5, tStart, precision: 6);
        var end = RayMath.Along(camOrigin, unitDir, tMax);
        Assert.Equal(maxRange, end.DistanceTo(player), precision: 4);
    }

    [Fact]
    public void TryComputeRaySegment_rejects_degenerate_inputs_and_caps_max_length()
    {
        var player = new WorldPosition(0, 0, 0);
        Assert.False(RayMath.TryComputeRaySegment(player, Vector3.Zero, 3f, player, 18, out _, out _, out _));
        Assert.False(RayMath.TryComputeRaySegment(player, Vector3.UnitZ, 3f, player, 2, out _, out _, out _)); // tMax=2 <= tStart=3.5
        Assert.False(RayMath.TryComputeRaySegment(player, Vector3.UnitZ, 4.5f, player, 5.005, out _, out _, out _)); // tMax-tStart=0.005 <= MinSegmentLength
        Assert.False(RayMath.TryComputeRaySegment(new WorldPosition(double.NaN, 0, 0), Vector3.UnitZ, 3f, player, 18, out _, out _, out _));

        Assert.True(RayMath.TryComputeRaySegment(player, Vector3.UnitZ, 1f, player, 500, out _, out var tStart, out var tMax));
        Assert.True(tMax - tStart <= RayMath.MaxSegmentLength + 1e-6);
    }

    [Fact]
    public void ComputeAnchorPoint_backs_off_half_metre_clamped_to_tStart()
    {
        var origin = new WorldPosition(0, 10, 0);
        var near = RayMath.ComputeAnchorPoint(origin, Vector3.UnitZ, 4.7, 4.5);
        Assert.Equal(4.5, near.Z, precision: 6);

        var wall = RayMath.ComputeAnchorPoint(origin, Vector3.UnitZ, 15.0, 4.5);
        Assert.Equal(14.5, wall.Z, precision: 6);
    }

    [Fact]
    public void ComputePlacementSpot_uses_helper_beyond_game_range_only_when_auto_pulling()
    {
        var player = new WorldPosition(0, 0, 0);
        var closeWall = new WorldPosition(0, 0, 15);
        var farWall = new WorldPosition(0, 0, 40);

        var spotClose = RayMath.ComputePlacementSpot(player, closeWall, placeOnly: false, out var farClose);
        Assert.False(farClose);
        Assert.Equal(closeWall, spotClose);

        var spotFarAuto = RayMath.ComputePlacementSpot(player, farWall, placeOnly: false, out var farAuto);
        Assert.True(farAuto);
        Assert.Equal(RayMath.HelperDistance, spotFarAuto.DistanceTo(player), precision: 6);

        var spotFarPlaceOnly = RayMath.ComputePlacementSpot(player, farWall, placeOnly: true, out var farManual);
        Assert.False(farManual);
        Assert.Equal(farWall, spotFarPlaceOnly);
    }

    [Fact]
    public void TryProjectCrosshairHit_accepts_on_ray_in_range_and_rejects_outliers()
    {
        var cam = new WorldPosition(0, 2, -4);
        var player = new WorldPosition(0, 1, 0);
        var dir = Vector3.UnitZ;

        Assert.True(RayMath.TryProjectCrosshairHit(cam, dir, player, new WorldPosition(0.1, 2.0, 10), 4.5, 18, out var hitT));
        Assert.Equal(14.0, hitT, precision: 6);

        // Behind tStart (behind character)
        Assert.False(RayMath.TryProjectCrosshairHit(cam, dir, player, new WorldPosition(0, 2, -1), 4.5, 18, out _));

        // Too far off aim ray
        Assert.False(RayMath.TryProjectCrosshairHit(cam, dir, player, new WorldPosition(2.5, 2, 10), 4.5, 18, out _));

        // Beyond maxRange from player
        Assert.False(RayMath.TryProjectCrosshairHit(cam, dir, player, new WorldPosition(0, 2, 25), 4.5, 18, out _));
    }

    [Fact]
    public void TryAcceptCrosshairHit_requires_verified_voxels_segment_bounds_and_closer_hit()
    {
        var cam = new WorldPosition(0, 2, -4);
        var player = new WorldPosition(0, 1, 0);
        var dir = Vector3.UnitZ;
        var hit = new WorldPosition(0, 2, 10); // chT = 14.0

        // Unverified voxel LOS (e.g. unloaded chunks or budget exhausted): must refuse
        Assert.False(RayMath.TryAcceptCrosshairHit(cam, dir, player, hit, 4.5, 22.0, 18.0, voxelVerified: false, null, out _));

        // Beyond tMax on the ray segment: must refuse
        Assert.False(RayMath.TryAcceptCrosshairHit(cam, dir, player, hit, 4.5, 12.0, 18.0, voxelVerified: true, null, out _));

        // Behind a closer voxel wall: must refuse
        Assert.False(RayMath.TryAcceptCrosshairHit(cam, dir, player, hit, 4.5, 22.0, 18.0, voxelVerified: true, 12.0, out _));

        // Closer than voxel wall on verified clear ray: accepted
        Assert.True(RayMath.TryAcceptCrosshairHit(cam, dir, player, hit, 4.5, 22.0, 18.0, voxelVerified: true, 18.0, out var acceptedT));
        Assert.Equal(14.0, acceptedT, precision: 6);

        // Verified clear sky behind static collider: accepted
        Assert.True(RayMath.TryAcceptCrosshairHit(cam, dir, player, hit, 4.5, 22.0, 18.0, voxelVerified: true, null, out var skyT));
        Assert.Equal(14.0, skyT, precision: 6);
    }

    [Fact]
    public void FacingYawRotation_handles_vertical_aim_without_nan()
    {
        var up = RayMath.FacingYawRotation(Vector3.UnitY);
        Assert.Equal(Quaternion.Identity, up);

        var forward = RayMath.FacingYawRotation(Vector3.UnitZ);
        Assert.True(float.IsFinite(forward.X) && float.IsFinite(forward.W));
    }

    [Fact]
    public void Clampers_keep_values_within_config_bounds()
    {
        Assert.Equal(5, RayMath.ClampRange(1));
        Assert.Equal(60, RayMath.ClampRange(200));
        Assert.Equal(18, RayMath.ClampRange(18));

        Assert.Equal(1, RayMath.ClampRemoveDelay(0));
        Assert.Equal(30, RayMath.ClampRemoveDelay(99));
        Assert.Equal(3, RayMath.ClampRemoveDelay(3));
    }
}
