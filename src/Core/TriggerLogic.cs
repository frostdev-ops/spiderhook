// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;

namespace SpiderHook.Core;

internal sealed class TriggerState
{
    public bool Was;
    public bool HoldFired;
    public long DownAt;
    public long? FirstTap;

    public void Reset()
    {
        Was = false;
        HoldFired = false;
        DownAt = 0;
        FirstTap = null;
    }
}

internal readonly record struct PadActionSpec(
    string Label,
    string InputTypeName,
    bool Hold,
    bool Stance,
    GamepadButton Kind);

internal static class TriggerLogic
{
    public const long FireDebounceMs = 400;

    /// <summary>Shared trigger rules for keyboard and gamepad inputs: single press, double press within the window,
    /// or held for the hold duration (fires once per hold).</summary>
    public static bool Step(TriggerState tr, bool active, TriggerStyle style, long nowMs, int doublePressWindowMs, int holdTimeMs)
    {
        var rising = active && !tr.Was;
        tr.Was = active;
        if (rising) tr.DownAt = nowMs;
        switch (style)
        {
            case TriggerStyle.SinglePress:
                return rising;
            case TriggerStyle.DoublePress:
                if (!rising) return false;
                if (tr.FirstTap is { } first && nowMs - first <= doublePressWindowMs)
                {
                    tr.FirstTap = null;
                    return true;
                }
                tr.FirstTap = nowMs;
                return false;
            default:
                if (!active)
                {
                    tr.HoldFired = false;
                    return false;
                }
                if (tr.HoldFired || nowMs - tr.DownAt < holdTimeMs) return false;
                tr.HoldFired = true;
                return true;
        }
    }

    /// <summary>Evaluates keyboard trigger using recorded press timestamps (for SinglePress / DoublePress so taps
    /// between ticks are never missed) or the live held state (for Hold).</summary>
    public static bool EvaluateKey(
        TriggerState tr,
        ConcurrentQueue<long> pressQueue,
        bool isDown,
        TriggerStyle style,
        long nowMs,
        int doublePressWindowMs,
        int holdTimeMs)
    {
        if (style == TriggerStyle.Hold)
        {
            while (pressQueue.TryDequeue(out _)) { }
            return Step(tr, isDown, TriggerStyle.Hold, nowMs, doublePressWindowMs, holdTimeMs);
        }

        var fired = false;
        while (pressQueue.TryDequeue(out var t))
        {
            if (style == TriggerStyle.SinglePress)
            {
                fired = true;
                continue;
            }
            if (tr.FirstTap is { } first && t - first <= doublePressWindowMs)
            {
                tr.FirstTap = null;
                fired = true;
            }
            else
            {
                tr.FirstTap = t;
            }
        }
        return fired;
    }

    public static PadActionSpec? SpecOf(GamepadButton button) => button switch
    {
        GamepadButton.LockOnTarget => new("Lock On Target", "LockCombatTarget", false, false, GamepadButton.LockOnTarget),
        GamepadButton.ActionSlot1 => new("Action slot 1", "QuickUse0", true, false, GamepadButton.ActionSlot1),
        GamepadButton.Interact => new("Interact", "ContextualAction", true, false, GamepadButton.Interact),
        GamepadButton.Aim => new("Aim", "RangedCombatArm", true, true, GamepadButton.Aim),
        GamepadButton.Block => new("Block", "Block", true, true, GamepadButton.Block),
        GamepadButton.SprintCrouch => new("Sprint/Crouch", "Sprint", false, false, GamepadButton.SprintCrouch),
        _ => null,
    };

    public static PadActionSpec SpecOf(SecondGamepadButton button) => button switch
    {
        SecondGamepadButton.ActionSlot1 => new("Action slot 1", "QuickUse0", true, false, GamepadButton.ActionSlot1),
        SecondGamepadButton.Interact => new("Interact", "ContextualAction", true, false, GamepadButton.Interact),
        SecondGamepadButton.Aim => new("Aim", "RangedCombatArm", true, true, GamepadButton.Aim),
        _ => new("Block", "Block", true, true, GamepadButton.Block),
    };
}
