// SPDX-License-Identifier: MIT
// SpiderHook for Kiln: aim at any wall, press the key (default G) or the gamepad button (default Interact), by default
// as a double press, and a temporary grapple anchor (the game's craftable PullUp anchor) is placed there; the mod pulls
// you to it, or leaves it for your own grapple, and removes it afterwards. A port of the ShroudForge version
// (src/mod.lua), with the same rules and settings (Support.cs).
//
// Threads: the key binding fires on the game's main thread and only records the press time. Everything else runs on
// the hosted server world's tick thread (Context.Tick.Pre and the grapple job's awaits). While the game is paused the
// server world does not step, so nothing here runs, no world change is sent, and the game clock (_clock) stands still.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using Kiln;

namespace SpiderHook;

public sealed class SpiderHookMod : Mod
{
    private const string AnchorTemplate = "Hookshot_Target01_PullUp_Front_Craftable";
    private const double GameRange = 18.5;        // the game refuses a pull to an anchor entity farther away
    private const double HelperDistance = 16.0;   // where the helper anchor goes for walls farther away
    private const double NearDistance = 2.5;      // "standing on it"
    private const long FireDebounceMs = 400;      // a key press and the gamepad action arriving together count once
    private const long WatchdogMs = 15000;

    private static readonly BuildOptions AnchorOptions = new()
    {
        Flags = BuildFlags.InBases | BuildFlags.Transient, Journal = false, Label = "spiderhook anchor",
    };

    private sealed class Removal
    {
        public EntityId Entity;
        public WorldPosition Point;
        public double At;
        public bool NoKeep;
    }

    private sealed class Doomed
    {
        public EntityId Entity;
        public int Tries;
    }

    private static readonly SpiderHookConfig Defaults = new();
    private ModConfig<SpiderHookConfig>? _cfg;
    private SpiderHookConfig C => _cfg?.Value ?? Defaults;
    private ModLog _log = null!;
    private KeyBinding? _key;
    private readonly ConcurrentQueue<long> _keyPresses = new();

    // the world
    private EntityId _player;
    private string? _layout;              // null: the layouts match this game build
    private ulong _nextFind;
    private double _clock;                // seconds of running game time
    private long? _offset;                // PlayerInput.serverTime - the hook's clock
    private long _lastTrigger, _ownTrigger = long.MinValue;
    private readonly Dictionary<uint, WorldPosition> _anchors = new();   // own anchors still in the world
    private readonly List<Removal> _pending = new();
    private readonly List<Doomed> _destroy = new();
    private long _lastProblemLog;

    // the grapple job (one at a time)
    private bool _busy, _waiting;
    private int _jobId;
    private long _jobStartedMs;
    private EntityId _current;            // placed by the running job and not handed to the removal rules yet

    // input
    private sealed class TriggerState
    {
        public bool Was, HoldFired;
        public long DownAt;
        public long? FirstTap;
    }

    private readonly record struct PadAction(string Label, int Bit, bool Hold, bool Stance);

    private TriggerState _keyTr = new(), _padTr = new();
    private readonly HashSet<string> _warned = new();
    private long _lastFire = long.MinValue / 2;

    private static long Now => Environment.TickCount64;

    // ------------------------------------------------------------------------------------------------ lifecycle

    public override void OnLoad()
    {
        _log = new ModLog(Log, Context.DataDirectory);
        try
        {
            _cfg = Config.Register<SpiderHookConfig>(ConfigKind.Client);
            _log.Debug = _cfg.Value.DetailedLog;
            _cfg.Changed += e => _log.Dbg($"settings changed: {string.Join(", ", e.Changed)}");
        }
        catch (Exception ex)
        {
            _log.Warn($"the settings could not be registered, using the defaults ({ex.GetType().Name}: {ex.Message})");
        }
        try
        {
            _key = KeyBindings.Register("spiderhook.hook", "G", () => _keyPresses.Enqueue(Now),
                "Grapple", "SpiderHook");
            _key.Consume = false;   // other mods use G too
        }
        catch (Exception ex)
        {
            _log.Warn($"the key could not be bound ({ex.GetType().Name}: {ex.Message}); the gamepad still works");
        }
        Context.Tick.Pre += OnPre;
        Log.Info($"spiderhook: {Context.Info.Version} loaded; its log: {_log.Path ?? "kiln.log"}");
        var c = C;
        _log.Info($"{Context.Info.Version} loaded: key {_key?.Key.ToString() ?? "none"}, {c.Trigger}; gamepad {c.Gamepad.Button}" +
            $"{(c.Gamepad.CombineWithSecondButton ? $" with {c.Gamepad.SecondButton} held" : "")}; {c.Mode}, range {c.MaximumRange} m, " +
            $"remove after {c.RemoveAnchorAfter} s{(c.KeepWhileStandingOnIt ? " (kept while near)" : "")}");
    }

    public override void OnUnload()
    {
        try
        {
            if (Game.IsTickThread && World.Available && Build.Available)
            {
                if (!_current.IsNone) Queue(_current);
                foreach (var r in _pending) Queue(r.Entity);
                _pending.Clear();
                foreach (var d in _destroy.ToArray())
                {
                    try { Build.RemoveProp(d.Entity, AnchorOptions); _anchors.Remove(d.Entity.Value); }
                    catch (Exception ex) { _log.Warn($"anchor {Where(d.Entity)} could not be removed on unload: {ex.Message}"); }
                }
                _destroy.Clear();
            }
            if (_anchors.Count > 0) _log.Warn($"anchors that may still be in the world: {string.Join("; ", _anchors.Keys.Select(k => Where(new EntityId(k))))}");
        }
        catch (Exception ex) { _log.Warn($"unloading: {ex.Message}"); }
        _key?.Dispose();
        _log.Dispose();
    }

    // ------------------------------------------------------------------------------------------------ every step

    private void OnPre(in TickInfo tick)
    {
        if (!World.Available) return;
        try { Step(tick); }
        catch (Exception ex)
        {
            if (Now - _lastProblemLog < 60000) return;
            _lastProblemLog = Now;
            _log.Warn($"internal error (logged at most once a minute): {ex}");
        }
    }

    private void Step(in TickInfo tick)
    {
        _clock += Math.Min(tick.ClockDeltaTime.TotalSeconds, 0.25);
        if (!EnsurePlayer(tick.Step))
        {
            while (_keyPresses.TryDequeue(out _)) { }
            return;
        }

        var now = Now;
        var c = C;
        _log.Debug = c.DetailedLog;
        var byKey = KeyTrigger(now, c);
        var (byPad, stance) = PadTrigger(now, c);
        if ((byKey || byPad) && now - _lastFire > FireDebounceMs)
        {
            _lastFire = now;
            // Block and Aim held put the character in a stance in which the game refuses the pull: only place then.
            Fire(now, byKey ? "key" : "gamepad", c.Mode == HookMode.OnlyPlaceTheAnchor || (byPad && !byKey && stance));
        }

        ObserveTrigger();
        ProcessPending();
        ProcessDestroy();

        if (_busy && !_waiting && now - _jobStartedMs > WatchdogMs)
        {
            _log.Warn("a grapple took too long and was aborted; presses work again");
            EndJob();
        }
    }

    private bool EnsurePlayer(ulong step)
    {
        if (!_player.IsNone && World.Exists(_player)) return _layout is null;
        if (step < _nextFind) return false;
        _nextFind = step + 60;
        var players = World.Find("PlayerInput");
        if (players.Count == 0) return false;
        if (!_player.IsNone) NewWorld();
        _player = players[0];
        _layout = GameData.LayoutProblem(_player);
        if (_layout is not null)
        {
            _log.Warn($"this game build's data layout differs, SpiderHook is off: {_layout}");
            return false;
        }
        if (!Build.Available) _log.Warn("Kiln's building service is not available on this game build: no anchors can be placed");
        if (GameData.ReadHook(_player) is { } h) _lastTrigger = h.TriggerTime;
        _log.Info($"ready (player {_player})");
        return true;
    }

    private void NewWorld()
    {
        if (_anchors.Count > 0)
            _log.Warn($"the world changed before these anchors were removed: {string.Join("; ", _anchors.Keys.Select(k => Where(new EntityId(k))))}");
        _jobId++;
        _busy = _waiting = false;
        _current = EntityId.None;
        _anchors.Clear();
        _pending.Clear();
        _destroy.Clear();
        _offset = null;
        _keyTr = new TriggerState();
        _padTr = new TriggerState();
    }

    // ------------------------------------------------------------------------------------------------ input

    /// <summary>The shared trigger rules for the key and the gamepad button: single press, double press within the
    /// window, or held for the hold time (fires once per hold).</summary>
    private static bool TriggerStep(TriggerState tr, bool active, TriggerStyle style, long now, SpiderHookConfig c)
    {
        var rising = active && !tr.Was;
        tr.Was = active;
        if (rising) tr.DownAt = now;
        switch (style)
        {
            case TriggerStyle.SinglePress:
                return rising;
            case TriggerStyle.DoublePress:
                if (!rising) return false;
                if (tr.FirstTap is { } first && now - first <= c.DoublePressWindow)
                {
                    tr.FirstTap = null;
                    return true;
                }
                tr.FirstTap = now;
                return false;
            default:
                if (!active)
                {
                    tr.HoldFired = false;
                    return false;
                }
                if (tr.HoldFired || now - tr.DownAt < c.HoldTime) return false;
                tr.HoldFired = true;
                return true;
        }
    }

    /// <summary>The keyboard key. Single and double press count the press events the key binding recorded (short taps
    /// between two steps are kept); hold uses the key's held state.</summary>
    private bool KeyTrigger(long now, SpiderHookConfig c)
    {
        if (c.Trigger == TriggerStyle.Hold)
        {
            while (_keyPresses.TryDequeue(out _)) { }
            return TriggerStep(_keyTr, _key?.IsDown == true, TriggerStyle.Hold, now, c);
        }
        var fired = false;
        while (_keyPresses.TryDequeue(out var t))
        {
            if (c.Trigger == TriggerStyle.SinglePress) { fired = true; continue; }
            if (_keyTr.FirstTap is { } first && t - first <= c.DoublePressWindow)
            {
                _keyTr.FirstTap = null;
                fired = true;
            }
            else _keyTr.FirstTap = t;
        }
        return fired;
    }

    private static PadAction? ActionOf(GamepadButton b) => b switch
    {
        GamepadButton.LockOnTarget => new("Lock On Target", GameData.InputLockCombatTarget, false, false),
        GamepadButton.ActionSlot1 => new("Action slot 1", GameData.InputQuickUse0, true, false),
        GamepadButton.Interact => new("Interact", GameData.InputInteract, true, false),
        GamepadButton.Aim => new("Aim", GameData.InputRangedCombatArm, true, true),
        GamepadButton.Block => new("Block", GameData.InputBlock, true, true),
        GamepadButton.SprintCrouch => new("Sprint/Crouch", GameData.InputSprint, false, false),
        _ => null,
    };

    private static PadAction ActionOf(SecondGamepadButton b) => b switch
    {
        SecondGamepadButton.ActionSlot1 => new("Action slot 1", GameData.InputQuickUse0, true, false),
        SecondGamepadButton.Interact => new("Interact", GameData.InputInteract, true, false),
        SecondGamepadButton.Aim => new("Aim", GameData.InputRangedCombatArm, true, true),
        _ => new("Block", GameData.InputBlock, true, true),
    };

    /// <summary>The gamepad button, recognised through the game action behind it, only while the game is in gamepad
    /// mode. While the game offers a real anchor, the button keeps its normal grapple. Stance: a held Block or Aim
    /// (Hold trigger, or as the held second button), in which the game refuses the pull.</summary>
    private (bool Fire, bool Stance) PadTrigger(long now, SpiderHookConfig c)
    {
        if (ActionOf(c.Gamepad.Button) is not { } a || GameData.ReadInput(_player) is not { } input) return (false, false);
        if (!input.Gamepad)
        {
            _padTr = new TriggerState();
            return (false, false);
        }
        var style = c.Trigger;
        if (style == TriggerStyle.Hold && !a.Hold)
        {
            WarnOnce($"hold-{a.Label}", $"{a.Label} cannot be held (the game only reports the press); using double press");
            style = TriggerStyle.DoublePress;
        }
        if (!TriggerStep(_padTr, GameData.Held(input.Digital, a.Bit), style, now, c)) return (false, false);

        PadAction? second = null;
        if (c.Gamepad.CombineWithSecondButton)
        {
            second = ActionOf(c.Gamepad.SecondButton);
            if (!GameData.Held(input.Digital, second.Value.Bit))
            {
                _log.Dbg($"gamepad press ignored: {second.Value.Label} is not held");
                return (false, false);
            }
        }
        if (GameData.ReadOffer(_player) is { Entity: not 0 } o && !_anchors.ContainsKey(o.Entity))
        {
            _log.Dbg("gamepad press ignored: the game offers a real anchor");
            return (false, false);
        }
        return (true, (a.Stance && style == TriggerStyle.Hold) || second?.Stance == true);
    }

    private void WarnOnce(string key, string text)
    {
        if (_warned.Add(key)) _log.Info(text);
    }

    private void Fire(long now, string by, bool placeOnly)
    {
        if (_busy)
        {
            if (!_waiting)
            {
                _log.Dbg("press ignored: the previous grapple is still being handled");
                return;
            }
            // A placed anchor is still waiting for the player's grapple: replace it (remove it first).
            _log.Dbg("a waiting anchor is replaced");
            var old = _current;
            EndJob(queueCurrent: false);
            if (!old.IsNone) RemoveNow(old, "replaced");
        }
        _busy = true;
        _jobStartedMs = now;
        var id = ++_jobId;
        _log.Dbg($"press ({by}{(placeOnly ? ", only place" : "")})");
        _ = RunJob(id, Stopwatch.StartNew(), placeOnly);
    }

    private async Task RunJob(int id, Stopwatch sw, bool placeOnly)
    {
        try { await GrappleJob(id, sw, placeOnly); }
        catch (Exception ex) { _log.Warn($"a grapple failed: {ex}"); }
        finally
        {
            if (id == _jobId) EndJob();
        }
    }

    private void EndJob(bool queueCurrent = true)
    {
        _jobId++;
        _busy = _waiting = false;
        if (queueCurrent && !_current.IsNone) Queue(_current);
        _current = EntityId.None;
    }

    /// <summary>Waits one step; false when this job was ended meanwhile (replaced, aborted, world changed).</summary>
    private async Task<bool> Next(int id)
    {
        await Context.Scheduler.NextTick();
        return id == _jobId;
    }

    // ------------------------------------------------------------------------------------------------ one press

    private async Task GrappleJob(int id, Stopwatch sw, bool placeOnly)
    {
        var cfg = C;
        var p = _player;
        if (GameData.ReadHook(p) is not { Idle: true })
        {
            _log.Dbg("press ignored: already grappling");
            return;
        }
        if (!Build.Available) { _log.Info("press ignored: Kiln's building service is not available"); return; }
        if (_offset is null && !await CalibrationWrite(p, id))
        {
            if (id == _jobId) _log.Info("press ignored: the game clock could not be calibrated");
            return;
        }
        if (GameData.ReadCamera(p) is not { } cam) { _log.Info("press ignored: camera not readable"); return; }
        if (World.Position(p) is not { } player) { _log.Info("press ignored: player position not readable"); return; }
        var dir = cam.Dir;

        // The range counts from the character, not from the camera behind it: the ray along the aim only searches
        // points within that distance of the character. |cam + dir*t - player| = range gives the farthest t.
        var start = cam.Distance + 0.5;
        var rel = new Vector3((float)(cam.Pos.X - player.X), (float)(cam.Pos.Y - player.Y), (float)(cam.Pos.Z - player.Z));
        double b = Vector3.Dot(dir, rel), c = rel.LengthSquared() - (double)cfg.MaximumRange * cfg.MaximumRange;
        var disc = b * b - c;
        var tMax = disc > 0 ? -b + Math.Sqrt(disc) : 0;
        if (tMax <= start) { _log.Info("no wall within range"); return; }
        var (hit, why) = await Ray(cam.Pos, dir, start, tMax, id);
        if (id != _jobId) return;
        if (hit is not { } d) { _log.Info(why); return; }
        var anchor = GameData.Along(cam.Pos, dir, Math.Max(d - 0.5, start));

        // The game only starts a pull to an anchor entity within its own grapple range. For a wall farther away, a
        // helper anchor goes onto the line to the wall within that range, and the pull target is set to the wall point
        // in the first pull frames; a landing anchor is placed at the wall during the pull.
        var spot = anchor;
        var far = false;
        if (!placeOnly && GameData.Dist(player, anchor) > GameRange)
        {
            var len = GameData.Dist(player, anchor);
            var to = new Vector3((float)((anchor.X - player.X) / len), (float)((anchor.Y - player.Y) / len), (float)((anchor.Z - player.Z) / len));
            spot = GameData.Along(player, to, HelperDistance);
            far = true;
            _log.Dbg($"wall at {len:F1} m is beyond the game's range: helper anchor at {HelperDistance:F0} m on the line to it");
        }

        var e = Place(spot, dir);
        if (e.IsNone) { _log.Info("no anchor could be placed (see the warning above, if any)"); return; }
        _current = e;
        _log.Dbg($"anchor {Where(e)} placed {sw.Elapsed.TotalMilliseconds:F0} ms after the press");

        if (placeOnly)
        {
            await WaitForOwnGrapple(p, e, spot, id);
            return;
        }

        // Best case the game offers our anchor (a step or two): then its own pull point is the target.
        Offer? offer = null;
        for (var i = 0; i < 3 && !far; i++)
        {
            if (GameData.ReadOffer(p) is { } o && o.Entity == e.Value) { offer = o; break; }
            if (!await Next(id)) return;
        }
        var target = offer?.Pos ?? anchor;
        var landing = EntityId.None;
        var result = await Pull(p, e, target, player, far || offer is null,
            far ? () => landing = PlaceLanding(anchor, dir) : null, sw, id);
        if (id != _jobId) return;
        if (result == "done") _log.Dbg("pull done");
        else _log.Info($"the pull did not happen: {result}{(far ? " (far pull)" : "")}");

        _current = EntityId.None;
        if (far)
        {
            Schedule(e, spot, 0, noKeep: true);   // the helper floats in the air: remove it right away
            if (!landing.IsNone) Schedule(landing, anchor, C.RemoveAnchorAfter);
        }
        else Schedule(e, spot, C.RemoveAnchorAfter);
    }

    /// <summary>"Only place the anchor": the anchor waits for the player's own grapple. Removed after the delay, or
    /// the delay after the grapple ended; a new press replaces it.</summary>
    private async Task WaitForOwnGrapple(EntityId p, EntityId e, WorldPosition point, int id)
    {
        _waiting = true;
        var placedAt = _clock;
        var hooked = false;
        while (true)
        {
            if (!await Next(id)) return;   // replaced: the press removed it
            var h = GameData.ReadHook(p);
            if (h is { Idle: false })
            {
                if (!hooked) { hooked = true; _waiting = false; _log.Dbg("the player grapples to the anchor"); }
            }
            else if (hooked || _clock - placedAt >= C.RemoveAnchorAfter) break;
        }
        _waiting = false;
        _current = EntityId.None;
        if (hooked) Schedule(e, point, C.RemoveAnchorAfter);
        else Queue(e);
    }

    // ------------------------------------------------------------------------------------------------ aiming

    /// <summary>The distance along the ray to the first cell that is not air, searched in 4 m pieces.</summary>
    private async Task<(double? Hit, string Why)> Ray(WorldPosition origin, Vector3 dir, double tStart, double tMax, int id)
    {
        if (Build.Grid is not { } grid) return (null, "aiming failed: the voxel grid is not available");
        var s = grid.CellSize;
        var o = grid.Origin;
        var step = s / 2;
        CellPos Cell(double t) => new(
            (int)Math.Floor((origin.X + dir.X * t - o.X) / s),
            (int)Math.Floor((origin.Y + dir.Y * t - o.Y) / s),
            (int)Math.Floor((origin.Z + dir.Z * t - o.Z) / s));

        for (var t0 = tStart; t0 < tMax;)
        {
            var t1 = Math.Min(t0 + 4, tMax);
            CellPos a = Cell(t0), b = Cell(t1);
            int lx = Math.Min(a.X, b.X) - 1, ly = Math.Min(a.Y, b.Y) - 1, lz = Math.Min(a.Z, b.Z) - 1;
            var box = new CellBox(lx, ly, lz, Math.Max(a.X, b.X) + 1 - lx + 1, Math.Max(a.Y, b.Y) + 1 - ly + 1, Math.Max(a.Z, b.Z) + 1 - lz + 1);
            if (!Build.TryRead(box, out var cells))
            {
                try { cells = await Build.ReadAsync(box, TimeSpan.FromSeconds(1)); }
                catch (Exception ex) { return (null, $"aiming failed: {ex.Message}"); }
                if (id != _jobId) return (null, "cancelled");
            }
            for (var t = t0; t <= t1; t += step)
            {
                var c = Cell(t);
                if (!cells[box.Index(c.X - lx, c.Y - ly, c.Z - lz)].IsAir) return (t, "");
            }
            t0 = t1;
        }
        return (null, "no wall within range");
    }

    // ------------------------------------------------------------------------------------------------ placing

    /// <summary>Places an anchor at the point, rotated to face the player (yaw only).</summary>
    private EntityId Place(WorldPosition point, Vector3 dir)
    {
        var rot = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.Atan2(-dir.X, -dir.Z));
        try
        {
            var e = Build.PlaceProp(AnchorTemplate, point, rot, 0, AnchorOptions);
            if (e.IsNone)
            {
                _log.Info($"placing was refused at {point} (a protected zone)");
                return EntityId.None;
            }
            _anchors[e.Value] = point;
            return e;
        }
        catch (Exception ex)
        {
            _log.Warn($"placing the anchor failed: {ex.GetType().Name}: {ex.Message}");
            return EntityId.None;
        }
    }

    private EntityId PlaceLanding(WorldPosition point, Vector3 dir)
    {
        var e = Place(point, dir);
        if (!e.IsNone) _log.Dbg($"landing anchor {Where(e)} placed at the wall");
        return e;
    }

    // ------------------------------------------------------------------------------------------------ the pull

    /// <summary>Writes the pull, then follows it until it ends. With <paramref name="patch"/>, writes the target back
    /// whenever the game replaced it (anchor not offered, or the far pull's helper). <paramref name="onStarted"/> runs
    /// once in a running frame that needed no patch.</summary>
    private async Task<string> Pull(EntityId p, EntityId anchor, WorldPosition target, WorldPosition from, bool patch,
        Action? onStarted, Stopwatch sw, int id)
    {
        var written = false;
        for (var attempt = 0; attempt < 10 && !written; attempt++)
        {
            if (_offset is not { } offset || GameData.ReadInput(p) is not { } input) return "no game time";
            var now = input.ServerTime - offset;
            _ownTrigger = now;
            written = GameData.WritePull(p, anchor.Value, target, from, now);
            if (!written && !await Next(id)) return "cancelled";
        }
        if (!written) return "the hook could not be written";

        var updates = 0;
        for (var i = 0; i < 300; i++)
        {
            if (!await Next(id)) return "cancelled";
            if (GameData.ReadHook(p) is not { } h) continue;
            if (h.State == GameData.StateUpdate)
            {
                if (++updates == 1) _log.Dbg($"pull started {sw.Elapsed.TotalMilliseconds:F0} ms after the press");
                if (patch && GameData.Dist(h.AnchorPos, target) > 0.01) GameData.WriteAnchorPos(p, target);
                else if (onStarted is { } cb)
                {
                    onStarted = null;
                    cb();
                }
            }
            else if (h.Idle) return updates > 0 ? "done" : "the game cancelled it";
        }
        return "done";
    }

    /// <summary>A grapple without an anchor, which the game cancels at once and thereby stamps its own time: that gives
    /// the offset between PlayerInput.serverTime and the hook's clock.</summary>
    private async Task<bool> CalibrationWrite(EntityId p, int id)
    {
        for (var attempt = 1; attempt <= 6; attempt++)
        {
            if (GameData.ReadHook(p) is { Idle: true } before && World.Position(p) is { } at)
            {
                _ownTrigger = 1;
                if (GameData.WritePull(p, 0, at, at, 1))
                {
                    for (var i = 0; i < 20; i++)
                    {
                        if (!await Next(id)) return false;
                        if (GameData.ReadHook(p) is { Idle: true } h && h.TriggerTime != 1 && h.TriggerTime != before.TriggerTime)
                        {
                            _lastTrigger = h.TriggerTime;
                            Calibrate(h.TriggerTime, $"calibration write, attempt {attempt}");
                            return true;
                        }
                    }
                }
            }
            for (var i = 0; i < 30; i++)
                if (!await Next(id)) return false;
        }
        return false;
    }

    /// <summary>Every time the game stamps a grapple of its own, that is "now" in its clock: keeps the offset fresh.</summary>
    private void ObserveTrigger()
    {
        if (GameData.ReadHook(_player) is not { } h || h.TriggerTime == _lastTrigger) return;
        _lastTrigger = h.TriggerTime;
        if (h.TriggerTime != _ownTrigger && h.TriggerTime > 1) Calibrate(h.TriggerTime, "the game stamped a grapple");
    }

    private void Calibrate(long trigger, string from)
    {
        if (GameData.ReadInput(_player) is not { } input) return;
        var first = _offset is null;
        _offset = input.ServerTime - trigger;
        if (first) _log.Dbg($"clock calibrated ({from})");
    }

    // ------------------------------------------------------------------------------------------------ removing

    private void Schedule(EntityId e, WorldPosition point, double delay, bool noKeep = false) =>
        _pending.Add(new Removal { Entity = e, Point = point, At = _clock + delay, NoKeep = noKeep });

    private void Queue(EntityId e)
    {
        if (!e.IsNone && _destroy.All(d => d.Entity != e)) _destroy.Add(new Doomed { Entity = e });
    }

    /// <summary>Due after the delay; postponed while the player stands within 2.5 m of the anchor.</summary>
    private void ProcessPending()
    {
        if (_pending.Count == 0) return;
        var pos = C.KeepWhileStandingOnIt ? World.Position(_player) : null;
        for (var i = 0; i < _pending.Count;)
        {
            var r = _pending[i];
            var due = _clock >= r.At;
            if (due && !r.NoKeep && pos is { } pp && GameData.Dist(pp, r.Point) < NearDistance) due = false;
            if (due)
            {
                Queue(r.Entity);
                _pending.RemoveAt(i);
            }
            else i++;
        }
    }

    /// <summary>One removal per step, never while the hook is active. An anchor that is already gone (disassembled)
    /// is forgotten; a removal that keeps failing goes to the back so it never blocks the others.</summary>
    private void ProcessDestroy()
    {
        if (_destroy.Count == 0 || GameData.ReadHook(_player) is not { Idle: true }) return;
        var d = _destroy[0];
        if (Build.Prop(d.Entity) is null)
        {
            _log.Dbg($"anchor {Where(d.Entity)} is already gone (disassembled?)");
            Forget(0);
            return;
        }
        try
        {
            Build.RemoveProp(d.Entity, AnchorOptions);
            _log.Dbg($"anchor {Where(d.Entity)} removed");
            Forget(0);
        }
        catch (Exception ex)
        {
            if (++d.Tries >= 20)
            {
                _log.Info($"gave up removing anchor {Where(d.Entity)}: {ex.Message}");
                Forget(0);
            }
            else
            {
                _log.Dbg($"anchor {Where(d.Entity)} not removed yet: {ex.Message}");
                _destroy.RemoveAt(0);
                _destroy.Add(d);
            }
        }
    }

    /// <summary>Right away, for a replaced waiting anchor (queued when the hook is active).</summary>
    private void RemoveNow(EntityId e, string why)
    {
        if (GameData.ReadHook(_player) is not { Idle: true }) { Queue(e); return; }
        var where = Where(e);
        try
        {
            Build.RemoveProp(e, AnchorOptions);
            _anchors.Remove(e.Value);
            _log.Dbg($"anchor {where} removed ({why})");
        }
        catch (Exception ex)
        {
            _log.Dbg($"anchor {Where(e)} not removed yet ({why}): {ex.Message}");
            Queue(e);
        }
    }

    private void Forget(int index)
    {
        _anchors.Remove(_destroy[index].Entity.Value);
        _destroy.RemoveAt(index);
    }

    private string Where(EntityId e) => _anchors.TryGetValue(e.Value, out var p) ? $"{e} at {p}" : e.ToString();
}
