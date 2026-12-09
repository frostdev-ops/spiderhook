// SPDX-License-Identifier: MIT
// Dynamic game-type layout resolution via Kiln.Api's GameTypes (kiln.types) plus official PlayerStates.AimOf
// (Kiln.Players) and World.WriteRaw (Kiln.World). Replaces all build-specific hardcoded offsets and enum numbers from
// SpiderHook 2.0.0 so the mod adapts automatically across Enshrouded patches (including 1287369 -> 1321983, where
// PlayerInput grew from 1472 to 1480 bytes and PlayerInputType shifted LockCombatTarget/RangedCombatArm/Sprint by +1).
using System.Buffers.Binary;
using System.Numerics;
using Kiln;

namespace SpiderHook.Server;

internal readonly record struct HookSnapshot(byte State, byte Type, long TriggerTime, uint AnchorId, WorldPosition AnchorPos)
{
    public bool Idle(GameLayout layout) => State == layout.StateInvalid;
}

internal readonly record struct OfferSnapshot(uint Entity, WorldPosition Pos);

internal readonly record struct CameraSnapshot(WorldPosition Pos, Vector3 Dir, float Distance);

internal readonly record struct InputSnapshot(long ServerTime, ulong Digital, bool Gamepad);

internal sealed class GameLayout
{
    public const double Fixed = 4294967296.0; // keen::WorldPosition: signed 32.32 fixed-point metres

    public int InputSize { get; private init; }
    public int HookSize { get; private init; }
    public int TargetingSize { get; private init; }

    // PlayerInput offsets
    public int InServerTime { get; private init; }
    public int InCamPos { get; private init; }
    public int InCamRot { get; private init; }
    public int InCamDist { get; private init; }
    public int InDigital { get; private init; }
    public int InMode { get; private init; }
    public byte ModeGamepad { get; private init; }

    // PlayerInputType bit numbers (resolved by enum name from keen::ecs::PlayerInputType)
    public IReadOnlyDictionary<string, int> InputBits { get; private init; } = new Dictionary<string, int>(StringComparer.Ordinal);

    // HookShot offsets & enum values
    public int HsTriggerAnchor { get; private init; }
    public int HsTriggerTime { get; private init; }
    public int HsSeqTrigger { get; private init; }
    public int HsType { get; private init; }
    public int HsState { get; private init; }
    public int HsAnchorId { get; private init; }
    public int HsAnchorPos { get; private init; }
    public int HsStartPos { get; private init; }
    public int HsTargetOffset { get; private init; }
    public int HsNormal { get; private init; }
    public int HsRope { get; private init; }
    public int HsEnemy { get; private init; }
    public int HsTrajectory { get; private init; }
    public int HsCamera { get; private init; }

    public byte StateInvalid { get; private init; }
    public byte StateEnter { get; private init; }
    public byte StateUpdate { get; private init; }
    public byte TypePullSelf { get; private init; }
    public ushort TriggerInteract { get; private init; }

    // HookShotTargeting offsets
    public int OfPos { get; private init; }
    public int OfEntity { get; private init; }

    private GameLayout() { }

    /// <summary>Resolves all required component layouts and enum values from the running game's live reflection table
    /// (<see cref="GameTypes"/>). Returns null and sets <paramref name="problem"/> if unavailable or incompatible.</summary>
    public static GameLayout? TryResolve(out string? problem)
    {
        if (!GameTypes.Available)
        {
            problem = "game reflection (kiln.types) is unavailable on this build";
            return null;
        }

        if (GameTypes.Find("keen::ecs::PlayerInput") is not { Kind: GameTypeKind.Struct } pi)
        {
            problem = "keen::ecs::PlayerInput is not in the game's type table";
            return null;
        }
        if (GameTypes.Find("keen::ecs::HookShot") is not { Kind: GameTypeKind.Struct } hs)
        {
            problem = "keen::ecs::HookShot is not in the game's type table";
            return null;
        }
        if (GameTypes.Find("keen::ecs::HookShotTargeting") is not { Kind: GameTypeKind.Struct } ht)
        {
            problem = "keen::ecs::HookShotTargeting is not in the game's type table";
            return null;
        }

        // PlayerInput fields
        if (!TryField(pi, "serverTime", 8, out var inServerTime, out _, out problem) ||
            !TryField(pi, "fromClient.camera.position", 24, out var inCamPos, out var posType, out problem) ||
            !TryField(pi, "fromClient.camera.orientation", 16, out var inCamRot, out var quatType, out problem) ||
            !TryField(pi, "fromClient.camera.distance", 4, out var inCamDist, out _, out problem) ||
            !TryField(pi, "fromClient.digitalInput", 8, out var inDigital, out _, out problem) ||
            !TryField(pi, "fromClientInputMode", 1, out var inMode, out var modeType, out problem))
            return null;

        if (!VerifyWorldPosition(posType!, out problem) || !VerifyQuaternion(quatType!, out problem))
            return null;

        if (!TryEnum(modeType!, "Gamepad", out var modeGamepad, out problem)) return null;

        var inputTypeEnum = GameTypes.Find("keen::ecs::PlayerInputType");
        if (inputTypeEnum is null)
        {
            problem = "keen::ecs::PlayerInputType is not in the game's type table";
            return null;
        }
        string[] wantedInputs = ["ContextualAction", "QuickUse0", "Block", "LockCombatTarget", "RangedCombatArm", "Sprint"];
        var inputBits = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var name in wantedInputs)
        {
            if (!TryEnum(inputTypeEnum, name, out var bit, out problem)) return null;
            if (bit < 0 || bit >= 64)
            {
                problem = $"PlayerInputType.{name} = {bit} is outside 0..63";
                return null;
            }
            inputBits[name] = (int)bit;
        }

        // HookShot fields
        if (!TryField(hs, "triggerAnchorEntityId", 4, out var hsTrigAnchor, out _, out problem) ||
            !TryField(hs, "triggerTime", 8, out var hsTrigTime, out _, out problem) ||
            !TryField(hs, "sequenceTrigger", 2, out var hsSeqTrig, out var seqTrigType, out problem) ||
            !TryField(hs, "hookShotType", 1, out var hsType, out var hookTypeEnum, out problem) ||
            !TryField(hs, "hookShotState", 1, out var hsState, out var hookStateEnum, out problem) ||
            !TryField(hs, "anchorEntityId", 4, out var hsAnchorId, out _, out problem) ||
            !TryField(hs, "anchorPosition", 24, out var hsAnchorPos, out var hsPosType, out problem) ||
            !TryField(hs, "hookPullStartPosition", 24, out var hsStartPos, out _, out problem) ||
            !TryField(hs, "hookPullActorTargetOffset", 12, out var hsTargetOff, out _, out problem) ||
            !TryField(hs, "hookPullAnchorNormal", 12, out var hsNormal, out _, out problem) ||
            !TryField(hs, "hookSwingRopeLength", 4, out var hsRope, out _, out problem) ||
            !TryField(hs, "isEnemyHookAnchor", 1, out var hsEnemy, out _, out problem) ||
            !TryField(hs, "hookPullUseTrajectoryCurve", 1, out var hsTraj, out _, out problem) ||
            !TryField(hs, "useHookShotCamera", 1, out var hsCam, out _, out problem))
            return null;

        if (!VerifyWorldPosition(hsPosType!, out problem)) return null;

        if (!TryEnum(hookStateEnum!, "Invalid", out var stateInvalid, out problem) ||
            !TryEnum(hookStateEnum!, "Enter", out var stateEnter, out problem) ||
            !TryEnum(hookStateEnum!, "Update", out var stateUpdate, out problem) ||
            !TryEnum(hookTypeEnum!, "PullSelf", out var typePullSelf, out problem) ||
            !TryEnum(seqTrigType!, "Interact", out var trigInteract, out problem))
            return null;

        // HookShotTargeting fields
        if (!TryField(ht, "bestInteractionOffer.targetTransform.position", 24, out var ofPos, out var ofPosType, out problem) ||
            !TryField(ht, "bestInteractionOffer.hookEntityId", 4, out var ofEntity, out _, out problem))
            return null;
        if (!VerifyWorldPosition(ofPosType!, out problem)) return null;

        problem = null;
        return new GameLayout
        {
            InputSize = pi.Size,
            HookSize = hs.Size,
            TargetingSize = ht.Size,
            InServerTime = inServerTime,
            InCamPos = inCamPos,
            InCamRot = inCamRot,
            InCamDist = inCamDist,
            InDigital = inDigital,
            InMode = inMode,
            ModeGamepad = checked((byte)modeGamepad),
            InputBits = inputBits,
            HsTriggerAnchor = hsTrigAnchor,
            HsTriggerTime = hsTrigTime,
            HsSeqTrigger = hsSeqTrig,
            HsType = hsType,
            HsState = hsState,
            HsAnchorId = hsAnchorId,
            HsAnchorPos = hsAnchorPos,
            HsStartPos = hsStartPos,
            HsTargetOffset = hsTargetOff,
            HsNormal = hsNormal,
            HsRope = hsRope,
            HsEnemy = hsEnemy,
            HsTrajectory = hsTraj,
            HsCamera = hsCam,
            StateInvalid = checked((byte)stateInvalid),
            StateEnter = checked((byte)stateEnter),
            StateUpdate = checked((byte)stateUpdate),
            TypePullSelf = checked((byte)typePullSelf),
            TriggerInteract = checked((ushort)trigInteract),
            OfPos = ofPos,
            OfEntity = ofEntity,
        };
    }

    public string? VerifyPlayer(EntityId player)
    {
        var input = World.ComponentSize(player, "PlayerInput");
        var hook = World.ComponentSize(player, "HookShot");
        var targeting = World.ComponentSize(player, "HookShotTargeting");
        if (input == InputSize && hook == HookSize && targeting == TargetingSize) return null;
        return $"PlayerInput {input} bytes (expected {InputSize}), HookShot {hook} ({HookSize}), HookShotTargeting {targeting} ({TargetingSize})";
    }

    public bool TryGetInputBit(string inputTypeName, out int bit) => InputBits.TryGetValue(inputTypeName, out bit);

    public static bool Held(ulong digital, int bit) => (uint)bit < 64 && ((digital >> bit) & 1UL) != 0;

    // ------------------------------------------------------------------------------------------------ reads

    public HookSnapshot? ReadHook(EntityId p)
    {
        var b = World.ReadBytes(p, "HookShot");
        if (b is null || b.Length < HookSize) return null;
        return new HookSnapshot(b[HsState], b[HsType], I64(b, HsTriggerTime), U32(b, HsAnchorId), PosAt(b, HsAnchorPos));
    }

    public OfferSnapshot? ReadOffer(EntityId p)
    {
        var b = World.ReadBytes(p, "HookShotTargeting");
        if (b is null || b.Length < TargetingSize) return null;
        return new OfferSnapshot(U32(b, OfEntity), PosAt(b, OfPos));
    }

    /// <summary>Reads the player's camera aim, preferring Kiln's official <see cref="PlayerStates.AimOf"/> service
    /// and falling back to reflected <c>PlayerInput.fromClient.camera</c> only when <c>players.aim</c> is off.</summary>
    public CameraSnapshot? ReadCamera(EntityId p)
    {
        if (Capabilities.Is("players.aim"))
        {
            if (PlayerStates.AimOf(p) is { } aim)
                return new CameraSnapshot(aim.Origin, aim.Direction, aim.Distance);
            return null;
        }
        return ReadCameraFromInput(p);
    }

    public CameraSnapshot? ReadCameraFromInput(EntityId p)
    {
        var b = World.ReadBytes(p, "PlayerInput");
        if (b is null || b.Length < InputSize) return null;
        var q = new Quaternion(F32(b, InCamRot), F32(b, InCamRot + 4), F32(b, InCamRot + 8), F32(b, InCamRot + 12));
        var lenSq = q.LengthSquared();
        if (!(lenSq >= 0.5f && lenSq <= 4.0f)) return null;
        var dist = F32(b, InCamDist);
        if (!float.IsFinite(dist) || dist < 0f) return null;
        var pos = PosAt(b, InCamPos);
        var dir = Vector3.Normalize(Vector3.Transform(Vector3.UnitZ, q));
        if (!SpiderHook.Core.RayMath.IsFinite(pos) || !SpiderHook.Core.RayMath.IsFinite(dir)) return null;
        return new CameraSnapshot(pos, dir, dist);
    }

    public InputSnapshot? ReadInput(EntityId p)
    {
        var b = World.ReadBytes(p, "PlayerInput");
        if (b is null || b.Length < InputSize) return null;
        return new InputSnapshot(I64(b, InServerTime), BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(InDigital)), b[InMode] == ModeGamepad);
    }

    // ------------------------------------------------------------------------------------------------ writes

    /// <summary>Starts a pull to <paramref name="at"/> (state Enter written last). HookShot is an unmarked runtime
    /// component in the engine (neither save- nor replication-tracked; network_hook_shot replicates ClientHookShot),
    /// and must take effect immediately in Tick.Pre before hook_shot_enter_exit steps, so World.WriteRaw is used
    /// against GameTypes-verified offsets.</summary>
    public bool WritePull(EntityId p, uint anchor, WorldPosition at, WorldPosition from, long time)
    {
        const string C = "HookShot";
        return World.WriteRaw(p, C, HsType, TypePullSelf)
            && World.WriteRaw(p, C, HsSeqTrigger, anchor == 0 ? (ushort)0 : TriggerInteract)
            && World.WriteRaw(p, C, HsAnchorId, anchor)
            && World.WriteRaw(p, C, HsTriggerAnchor, 0u)
            && WriteAnchorPos(p, at)
            && WritePos(p, HsStartPos, from)
            && World.WriteRaw(p, C, HsTargetOffset, Vector3.Zero)
            && World.WriteRaw(p, C, HsNormal, Vector3.UnitY)
            && World.WriteRaw(p, C, HsTrajectory, (byte)1)
            && World.WriteRaw(p, C, HsCamera, (byte)1)
            && World.WriteRaw(p, C, HsEnemy, (byte)0)
            && World.WriteRaw(p, C, HsRope, 0f)
            && World.WriteRaw(p, C, HsTriggerTime, time)
            && World.WriteRaw(p, C, HsState, StateEnter);
    }

    public bool WriteAnchorPos(EntityId p, WorldPosition at) => WritePos(p, HsAnchorPos, at);

    private static bool WritePos(EntityId p, int offset, WorldPosition v) =>
        World.WriteRaw(p, "HookShot", offset, ToFixed(v.X))
        && World.WriteRaw(p, "HookShot", offset + 8, ToFixed(v.Y))
        && World.WriteRaw(p, "HookShot", offset + 16, ToFixed(v.Z));

    // ------------------------------------------------------------------------------------------------ helpers

    private static bool TryField(GameType root, string path, int expectedSize, out int offset, out GameType? type, out string? problem)
    {
        offset = 0;
        type = root;
        var curr = root;
        foreach (var part in path.Split('.'))
        {
            curr = curr.Resolved;
            if (curr.Field(part) is not { } f)
            {
                problem = $"{root.QualifiedName} is missing field '{path}'";
                type = null;
                return false;
            }
            offset += f.Offset;
            curr = f.Type;
        }
        type = curr.Resolved;
        if (type.Size != expectedSize)
        {
            problem = $"{root.QualifiedName}.{path} is {type.Size} bytes (expected {expectedSize})";
            return false;
        }
        problem = null;
        return true;
    }

    private static bool TryEnum(GameType enumType, string valueName, out long value, out string? problem)
    {
        var resolved = enumType.Resolved;
        foreach (var (name, val) in resolved.EnumValues)
        {
            if (string.Equals(name, valueName, StringComparison.Ordinal))
            {
                value = val;
                problem = null;
                return true;
            }
        }
        value = 0;
        problem = $"{resolved.QualifiedName} is missing enumerator '{valueName}'";
        return false;
    }

    private static bool VerifyWorldPosition(GameType t, out string? problem)
    {
        if (t.Field("x") is { Offset: 0, Type.Size: 8 } &&
            t.Field("y") is { Offset: 8, Type.Size: 8 } &&
            t.Field("z") is { Offset: 16, Type.Size: 8 })
        {
            problem = null;
            return true;
        }
        problem = $"{t.QualifiedName} does not have x@0/y@8/z@16 int64 layout";
        return false;
    }

    private static bool VerifyQuaternion(GameType t, out string? problem)
    {
        if (t.Field("x") is { Offset: 0, Type.Size: 4 } &&
            t.Field("y") is { Offset: 4, Type.Size: 4 } &&
            t.Field("z") is { Offset: 8, Type.Size: 4 } &&
            t.Field("w") is { Offset: 12, Type.Size: 4 })
        {
            problem = null;
            return true;
        }
        problem = $"{t.QualifiedName} does not have x@0/y@4/z@8/w@12 float32 layout";
        return false;
    }

    private static long I64(byte[] b, int o) => BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(o));
    private static uint U32(byte[] b, int o) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(o));
    private static float F32(byte[] b, int o) => BinaryPrimitives.ReadSingleLittleEndian(b.AsSpan(o));
    private static WorldPosition PosAt(byte[] b, int o) => new(I64(b, o) / Fixed, I64(b, o + 8) / Fixed, I64(b, o + 16) / Fixed);
    private static long ToFixed(double m) => (long)Math.Round(m * Fixed);
}
