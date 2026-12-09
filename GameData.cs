// SPDX-License-Identifier: MIT
// The game components SpiderHook reads and writes, by byte offset. Layouts from Kiln's type dump of client build
// 26430625 (sigdb/types/client/5d9ef2f1...json). Every use checks the component sizes first (LayoutOk), so a game
// update with a different layout switches the mod off instead of writing into the wrong bytes.
using System.Buffers.Binary;
using System.Numerics;
using Kiln;

namespace SpiderHook;

internal readonly record struct Hook(byte State, byte Type, long TriggerTime, uint AnchorId, WorldPosition AnchorPos)
{
    public bool Idle => State == GameData.StateInvalid;
}

internal readonly record struct Offer(uint Entity, WorldPosition Pos);

internal readonly record struct Camera(WorldPosition Pos, Vector3 Dir, float Distance);

internal static class GameData
{
    public const double Fixed = 4294967296.0;   // WorldPosition: signed 32.32 fixed point

    public const int InputSize = 1472, HookSize = 192, TargetingSize = 160;
    private const int InServerTime = 0, InCamPos = 40, InCamRot = 64, InCamDist = 80, InDigital = 944, InMode = 1449;
    private const int HsTriggerAnchor = 0, HsTriggerTime = 8, HsSeqTrigger = 16, HsType = 40, HsState = 41,
        HsAnchorId = 72, HsAnchorPos = 80, HsStartPos = 104, HsTargetOffset = 128, HsNormal = 140, HsRope = 184,
        HsEnemy = 188, HsTrajectory = 189, HsCamera = 190;
    private const int OfPos = 0, OfEntity = 76;   // HookShotTargeting.bestInteractionOffer

    public const byte StateInvalid = 0, StateEnter = 1, StateUpdate = 2;
    private const byte TypePullSelf = 3;
    private const ushort TriggerInteract = 12;   // ActionSequenceTrigger.Interact: the game plays the grapple sequence

    // keen::ecs::PlayerInputType bits in PlayerInput.fromClient.digitalInput
    public const int InputInteract = 5, InputQuickUse0 = 14, InputBlock = 30, InputLockCombatTarget = 43,
        InputRangedCombatArm = 50, InputSprint = 53;

    public static bool Held(ulong digital, int bit) => ((digital >> bit) & 1) != 0;

    public static string? LayoutProblem(EntityId p)
    {
        var input = World.ComponentSize(p, "PlayerInput");
        var hook = World.ComponentSize(p, "HookShot");
        var targeting = World.ComponentSize(p, "HookShotTargeting");
        if (input == InputSize && hook == HookSize && targeting == TargetingSize) return null;
        return $"PlayerInput {input} bytes (expected {InputSize}), HookShot {hook} ({HookSize}), HookShotTargeting {targeting} ({TargetingSize})";
    }

    // ---------------------------------------------------------------------------------------------------- reads

    public static Hook? ReadHook(EntityId p)
    {
        var b = World.ReadBytes(p, "HookShot");
        if (b is null || b.Length < HookSize) return null;
        return new Hook(b[HsState], b[HsType], I64(b, HsTriggerTime), U32(b, HsAnchorId), PosAt(b, HsAnchorPos));
    }

    public static Offer? ReadOffer(EntityId p)
    {
        var b = World.ReadBytes(p, "HookShotTargeting");
        if (b is null || b.Length < TargetingSize) return null;
        return new Offer(U32(b, OfEntity), PosAt(b, OfPos));
    }

    public static Camera? ReadCamera(EntityId p)
    {
        var b = World.ReadBytes(p, "PlayerInput");
        if (b is null || b.Length < InputSize) return null;
        var q = new Quaternion(F32(b, InCamRot), F32(b, InCamRot + 4), F32(b, InCamRot + 8), F32(b, InCamRot + 12));
        if (q.LengthSquared() < 0.5f) return null;   // no camera sent yet
        return new Camera(PosAt(b, InCamPos), Vector3.Normalize(Vector3.Transform(Vector3.UnitZ, q)), F32(b, InCamDist));
    }

    /// <summary>serverTime, the game actions held (bit mask), and whether the game is in gamepad mode.</summary>
    public static (long ServerTime, ulong Digital, bool Gamepad)? ReadInput(EntityId p)
    {
        var b = World.ReadBytes(p, "PlayerInput");
        if (b is null || b.Length < InputSize) return null;
        return (I64(b, InServerTime), BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(InDigital)), b[InMode] == 1);
    }

    // ---------------------------------------------------------------------------------------------------- writes

    /// <summary>Starts a pull to <paramref name="at"/> (state Enter, written last). With sequenceTrigger Interact the
    /// game plays its own grapple sequence (animation and sound), as for a real grapple.</summary>
    public static bool WritePull(EntityId p, uint anchor, WorldPosition at, WorldPosition from, long time)
    {
        const string C = "HookShot";
        return World.TryWrite(p, C, HsType, TypePullSelf)
            && World.TryWrite(p, C, HsSeqTrigger, anchor == 0 ? (ushort)0 : TriggerInteract)
            && World.TryWrite(p, C, HsAnchorId, anchor)
            && World.TryWrite(p, C, HsTriggerAnchor, 0u)
            && WriteAnchorPos(p, at)
            && WritePos(p, HsStartPos, from)
            && World.TryWrite(p, C, HsTargetOffset, Vector3.Zero)
            && World.TryWrite(p, C, HsNormal, Vector3.UnitY)
            && World.TryWrite(p, C, HsTrajectory, (byte)1)
            && World.TryWrite(p, C, HsCamera, (byte)1)
            && World.TryWrite(p, C, HsEnemy, (byte)0)
            && World.TryWrite(p, C, HsRope, 0f)
            && World.TryWrite(p, C, HsTriggerTime, time)
            && World.TryWrite(p, C, HsState, StateEnter);
    }

    public static bool WriteAnchorPos(EntityId p, WorldPosition at) => WritePos(p, HsAnchorPos, at);

    private static bool WritePos(EntityId p, int offset, WorldPosition v) =>
        World.TryWrite(p, "HookShot", offset, ToFixed(v.X))
        && World.TryWrite(p, "HookShot", offset + 8, ToFixed(v.Y))
        && World.TryWrite(p, "HookShot", offset + 16, ToFixed(v.Z));

    // ---------------------------------------------------------------------------------------------------- bytes

    private static long I64(byte[] b, int o) => BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(o));
    private static uint U32(byte[] b, int o) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(o));
    private static float F32(byte[] b, int o) => BinaryPrimitives.ReadSingleLittleEndian(b.AsSpan(o));
    private static WorldPosition PosAt(byte[] b, int o) => new(I64(b, o) / Fixed, I64(b, o + 8) / Fixed, I64(b, o + 16) / Fixed);
    private static long ToFixed(double m) => (long)Math.Round(m * Fixed);

    public static double Dist(WorldPosition a, WorldPosition b) => a.DistanceTo(b);
    public static WorldPosition Along(WorldPosition o, Vector3 d, double t) => new(o.X + d.X * t, o.Y + d.Y * t, o.Z + d.Z * t);
}
