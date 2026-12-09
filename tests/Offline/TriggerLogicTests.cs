// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using SpiderHook.Core;

namespace SpiderHook.Offline;

public sealed class TriggerLogicTests
{
    [Fact]
    public void SinglePress_fires_only_on_rising_edge()
    {
        var tr = new TriggerState();
        Assert.False(TriggerLogic.Step(tr, false, TriggerStyle.SinglePress, 100, 350, 400));
        Assert.True(TriggerLogic.Step(tr, true, TriggerStyle.SinglePress, 110, 350, 400));
        Assert.False(TriggerLogic.Step(tr, true, TriggerStyle.SinglePress, 120, 350, 400));
        Assert.False(TriggerLogic.Step(tr, false, TriggerStyle.SinglePress, 130, 350, 400));
        Assert.True(TriggerLogic.Step(tr, true, TriggerStyle.SinglePress, 140, 350, 400));
    }

    [Fact]
    public void DoublePress_requires_two_taps_within_window()
    {
        var tr = new TriggerState();
        Assert.False(TriggerLogic.Step(tr, true, TriggerStyle.DoublePress, 1000, 350, 400));
        Assert.False(TriggerLogic.Step(tr, false, TriggerStyle.DoublePress, 1050, 350, 400));
        // Too late (500 ms > 350 ms): does not fire, records 1500 as new FirstTap
        Assert.False(TriggerLogic.Step(tr, true, TriggerStyle.DoublePress, 1500, 350, 400));
        Assert.False(TriggerLogic.Step(tr, false, TriggerStyle.DoublePress, 1550, 350, 400));
        // Within window (200 ms <= 350 ms): fires and clears FirstTap
        Assert.True(TriggerLogic.Step(tr, true, TriggerStyle.DoublePress, 1700, 350, 400));
        Assert.Null(tr.FirstTap);
    }

    [Fact]
    public void Hold_fires_once_after_hold_duration_until_released()
    {
        var tr = new TriggerState();
        Assert.False(TriggerLogic.Step(tr, true, TriggerStyle.Hold, 1000, 350, 400));
        Assert.False(TriggerLogic.Step(tr, true, TriggerStyle.Hold, 1399, 350, 400));
        Assert.True(TriggerLogic.Step(tr, true, TriggerStyle.Hold, 1400, 350, 400));
        Assert.False(TriggerLogic.Step(tr, true, TriggerStyle.Hold, 1800, 350, 400));
        Assert.False(TriggerLogic.Step(tr, false, TriggerStyle.Hold, 1850, 350, 400));
        Assert.False(TriggerLogic.Step(tr, true, TriggerStyle.Hold, 1900, 350, 400));
        Assert.True(TriggerLogic.Step(tr, true, TriggerStyle.Hold, 2300, 350, 400));
    }

    [Fact]
    public void EvaluateKey_catches_double_tap_queued_between_ticks()
    {
        var tr = new TriggerState();
        var q = new ConcurrentQueue<long>();
        q.Enqueue(1000);
        q.Enqueue(1180);

        Assert.True(TriggerLogic.EvaluateKey(tr, q, isDown: false, TriggerStyle.DoublePress, 1200, 350, 400));
        Assert.Empty(q);
    }

    [Fact]
    public void PadActionSpecs_preserve_hold_and_stance_semantics()
    {
        Assert.Null(TriggerLogic.SpecOf(GamepadButton.Off));

        var lockOn = TriggerLogic.SpecOf(GamepadButton.LockOnTarget)!.Value;
        Assert.Equal("LockCombatTarget", lockOn.InputTypeName);
        Assert.False(lockOn.Hold);
        Assert.False(lockOn.Stance);

        var aim = TriggerLogic.SpecOf(GamepadButton.Aim)!.Value;
        Assert.Equal("RangedCombatArm", aim.InputTypeName);
        Assert.True(aim.Hold);
        Assert.True(aim.Stance);

        var block = TriggerLogic.SpecOf(GamepadButton.Block)!.Value;
        Assert.Equal("Block", block.InputTypeName);
        Assert.True(block.Hold);
        Assert.True(block.Stance);

        var interact = TriggerLogic.SpecOf(GamepadButton.Interact)!.Value;
        Assert.Equal("ContextualAction", interact.InputTypeName);
        Assert.True(interact.Hold);
        Assert.False(interact.Stance);

        var secondBlock = TriggerLogic.SpecOf(SecondGamepadButton.Block);
        Assert.True(secondBlock.Stance);
    }
}
