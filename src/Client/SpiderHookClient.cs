// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using Kiln;
using SpiderHook.Core;
using SpiderHook.Net;
using KClient = Kiln.Client;

namespace SpiderHook.Client;

/// <summary>Client half (game client only: solo, co-op host, or joined client). Owns client config, key binding,
/// local key-press queue, remote gamepad reading via GameInput/PadInput, and static-collider Crosshair sampling.</summary>
internal sealed class SpiderHookClient : IDisposable
{
    private static readonly SpiderHookConfig Defaults = new();

    private readonly ModLog _log;
    private readonly Hub _hub;
    private readonly ConcurrentQueue<long> _keyPresses = new();
    private readonly TriggerState _keyTr = new(), _remotePadTr = new();
    private readonly HashSet<string> _warned = new(StringComparer.Ordinal);

    private ModConfig<SpiderHookConfig>? _cfg;
    private KeyBinding? _key;
    private bool _keyDown;
    private uint _remoteSession;
    private long _lastRemoteFire = long.MinValue / 2;
    private bool _disposed;

    public SpiderHookClient(ModLog log, Hub hub)
    {
        _log = log;
        _hub = hub;
    }

    public SpiderHookConfig Config => _cfg?.Value ?? Defaults;

    public string KeyLabel => _key?.Key.ToString() ?? "none";

    public void Start()
    {
        try
        {
            _cfg = Kiln.Config.Register<SpiderHookConfig>(ConfigKind.Client);
            _log.Debug = _cfg.Value.DetailedLog;
            _cfg.Changed += e => _log.Dbg($"settings changed: {string.Join(", ", e.Changed)}");
        }
        catch (Exception ex)
        {
            _log.Warn($"the settings could not be registered, using the defaults ({ex.GetType().Name}: {ex.Message})");
        }

        try
        {
            _key = KeyBindings.Register("spiderhook.hook", "G", OnKeyPress, "Grapple", "SpiderHook");
            _key.Consume = false; // other mods use G too
        }
        catch (Exception ex)
        {
            _log.Warn($"the key could not be bound ({ex.GetType().Name}: {ex.Message}); the gamepad still works");
        }

        _hub.ResponseReceived += OnServerResponse;
        KClient.Tick += OnClientTick;
    }

    private void OnKeyPress()
    {
        if (!KClient.InGame) return;
        _keyPresses.Enqueue(Environment.TickCount64);
    }

    private void OnClientTick(in TickInfo tick)
    {
        if (_disposed) return;

        Volatile.Write(ref _keyDown, _key?.IsDown == true);

        if (!KClient.InGame)
        {
            ClearPendingInput();
            return;
        }

        // Hosted worlds evaluate keyboard + PlayerInput gamepad triggers together on the server tick thread.
        if (KClient.IsHosting) return;

        var session = KClient.ClientWorldSession;
        if (session != _remoteSession)
        {
            _remoteSession = session;
            ClearPendingInput();
        }

        var c = Config;
        _log.Debug = c.DetailedLog;
        var now = Environment.TickCount64;
        var byKey = TriggerLogic.EvaluateKey(
            _keyTr, _keyPresses, Volatile.Read(ref _keyDown), c.Trigger, now, c.DoublePressWindow, c.HoldTime);
        var (byPad, stance) = EvaluateRemoteGamepad(now, c);
        if ((!byKey && !byPad) || now - _lastRemoteFire <= TriggerLogic.FireDebounceMs) return;

        _lastRemoteFire = now;
        if (!_hub.ReachesServer)
        {
            WarnOnce($"no-server-{session}", "this server does not have SpiderHook installed; grapple ignored");
            return;
        }

        var placeOnly = c.Mode == HookMode.OnlyPlaceTheAnchor || (byPad && !byKey && stance);
        var ch = TryReadStaticCrosshairHit();
        var req = new GrappleRequest(
            PlaceOnly: placeOnly,
            FromGamepad: byPad && !byKey,
            MaximumRange: (byte)RayMath.ClampRange(c.MaximumRange),
            RemoveAnchorAfter: (byte)RayMath.ClampRemoveDelay(c.RemoveAnchorAfter),
            KeepWhileStandingOnIt: c.KeepWhileStandingOnIt,
            HasCrosshairHit: ch is not null,
            CrosshairX: ch?.X ?? 0,
            CrosshairY: ch?.Y ?? 0,
            CrosshairZ: ch?.Z ?? 0);
        if (!_hub.SendToServer(req))
            _log.Dbg("grapple request could not be sent to the server");
        else
            _log.Dbg($"sent grapple request ({(byKey ? "key" : "gamepad")}{(placeOnly ? ", only place" : "")})");
    }

    /// <summary>Called on the host tick thread to consume the local player's keyboard trigger.</summary>
    public bool EvaluateHostKeyboard(long nowMs, SpiderHookConfig c)
    {
        if (!KClient.InGame)
        {
            ClearPendingInput();
            return false;
        }
        return TriggerLogic.EvaluateKey(
            _keyTr, _keyPresses, Volatile.Read(ref _keyDown), c.Trigger, nowMs, c.DoublePressWindow, c.HoldTime);
    }

    public void ClearPendingInput()
    {
        while (_keyPresses.TryDequeue(out _)) { }
        _keyTr.Reset();
        _remotePadTr.Reset();
    }

    /// <summary>Reads a fresh static-collider hit from Kiln's Crosshair service when available, ignoring entities
    /// (actors, harvestables, props) so voxel/wall aiming is never hijacked by foreground clutter.</summary>
    public WorldPosition? TryReadStaticCrosshairHit()
    {
        if (!Crosshair.Available || !Crosshair.TryGet(out var hit)) return null;
        if (!hit.IsHit || hit.HasEntity || hit.Position is not { } pos) return null;
        return RayMath.IsFinite(pos) ? pos : null;
    }

    private (bool Fire, bool Stance) EvaluateRemoteGamepad(long nowMs, SpiderHookConfig c)
    {
        if (TriggerLogic.SpecOf(c.Gamepad.Button) is not { } spec) return (false, false);
        if (!PadInput.Available) return (false, false);
        var pad = PadInput.Read();
        if (!pad.Connected)
        {
            _remotePadTr.Reset();
            return (false, false);
        }

        var style = c.Trigger;
        if (style == TriggerStyle.Hold && !spec.Hold)
        {
            WarnOnce($"hold-{spec.Label}", $"{spec.Label} cannot be held; using double press");
            style = TriggerStyle.DoublePress;
        }

        var active = IsRemoteActionDown(pad, spec.Kind);
        if (!TriggerLogic.Step(_remotePadTr, active, style, nowMs, c.DoublePressWindow, c.HoldTime))
            return (false, false);

        PadActionSpec? second = null;
        if (c.Gamepad.CombineWithSecondButton)
        {
            second = TriggerLogic.SpecOf(c.Gamepad.SecondButton);
            if (!IsRemoteActionDown(pad, second.Value.Kind))
            {
                _log.Dbg($"gamepad press ignored: {second.Value.Label} is not held");
                return (false, false);
            }
        }

        return (true, (spec.Stance && style == TriggerStyle.Hold) || second?.Stance == true);
    }

    private static bool IsRemoteActionDown(PadState pad, GamepadButton btn)
    {
        var anyPadDown = pad.Buttons != PadButtons.None || pad.LeftTrigger > 0.25f || pad.RightTrigger > 0.25f;
        if (!anyPadDown) return false;

        return btn switch
        {
            GamepadButton.Interact => GameInput.Available ? GameInput.IsHeld(GameAction.Interact) : pad.IsDown(PadButtons.Y),
            GamepadButton.Aim => GameInput.Available ? GameInput.IsHeld(GameAction.SecondaryAttack) : pad.IsDown(PadButtons.LT),
            GamepadButton.Block => GameInput.Available ? GameInput.IsHeld(GameAction.Block) : pad.IsDown(PadButtons.LB),
            GamepadButton.LockOnTarget => pad.IsDown(PadButtons.RightStick),
            GamepadButton.ActionSlot1 => pad.IsDown(PadButtons.Up),
            GamepadButton.SprintCrouch => pad.IsDown(PadButtons.LeftStick),
            _ => false,
        };
    }

    private void OnServerResponse(GrappleResponse r)
    {
        if (r.Accepted) _log.Dbg($"server: {r.Reason}");
        else _log.Info($"server: {r.Reason}");
    }

    private void WarnOnce(string key, string text)
    {
        if (_warned.Add(key)) _log.Info(text);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        KClient.Tick -= OnClientTick;
        _hub.ResponseReceived -= OnServerResponse;
        _key?.Dispose();
        _key = null;
    }
}
