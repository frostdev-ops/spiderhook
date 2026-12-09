// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Numerics;
using Kiln;
using SpiderHook.Client;
using SpiderHook.Core;
using SpiderHook.Net;
using KClient = Kiln.Client;

namespace SpiderHook.Server;

internal sealed class SpiderHookServer : IDisposable
{
    private const string AnchorTemplate = "Hookshot_Target01_PullUp_Front_Craftable";
    private const long WatchdogMs = 15_000;
    private const long RemoteCooldownMs = 250;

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

    private sealed class PlayerSession(EntityId player)
    {
        public EntityId Player { get; } = player;
        public long? ClockOffset;
        public long LastTrigger;
        public long OwnTrigger = long.MinValue;
        public bool Busy;
        public bool Waiting;
        public int JobId;
        public long JobStartedMs;
        public EntityId Current;
        public EntityId Landing;
        public readonly Dictionary<uint, WorldPosition> Anchors = new();
        public readonly List<Removal> Pending = [];
        public readonly List<Doomed> Destroy = [];
        public readonly TriggerState PadTr = new();
        public long LastFire = long.MinValue / 2;
        public bool Disconnected;
    }

    private static readonly SpiderHookServerConfig ServerDefaults = new();

    private readonly ModContext _context;
    private readonly ModLog _log;
    private readonly Hub _hub;
    private readonly SpiderHookClient? _client;

    private ModConfig<SpiderHookServerConfig>? _serverCfg;
    private IDisposable? _playerLeftSub;
    private IDisposable? _serverStoppingSub;
    private CommandRegistration? _cmdReg;

    private GameLayout? _layout;
    private string? _layoutProblem;
    private bool _layoutTried;
    private bool _layoutWarned;
    private bool _buildWarned;
    private ulong _nextFind;
    private EntityId _hostPlayer;
    private double _clock;
    private uint _serverSession;
    private long _lastProblemLog;
    private readonly Dictionary<uint, PlayerSession> _sessions = new();
    private readonly HashSet<string> _warned = new(StringComparer.Ordinal);
    private bool _disposed;

    public SpiderHookServer(ModContext context, ModLog log, Hub hub, SpiderHookClient? client)
    {
        _context = context;
        _log = log;
        _hub = hub;
        _client = client;
    }

    private static bool IsServerWorld => KClient.IsDedicatedServer || KClient.IsHosting;
    private static long Now => Environment.TickCount64;
    private SpiderHookServerConfig ServerCfg => _serverCfg?.Value ?? ServerDefaults;

    public void Start()
    {
        if (KClient.IsDedicatedServer || !KClient.IsClient)
        {
            try
            {
                _serverCfg = Config.Register<SpiderHookServerConfig>(ConfigKind.Server);
                _log.Debug = _serverCfg.Value.DetailedLog;
                _serverCfg.Changed += e =>
                {
                    _log.Debug = _serverCfg.Value.DetailedLog;
                    _log.Dbg($"server settings changed: {string.Join(", ", e.Changed)}");
                };
            }
            catch (Exception ex)
            {
                _log.Warn($"server settings could not be registered, using defaults ({ex.GetType().Name}: {ex.Message})");
            }
        }

        _hub.GrappleRequested += OnRemoteGrapple;
        _playerLeftSub = Events.On<PlayerLeftEvent>(OnPlayerLeft);
        _serverStoppingSub = Events.On<ServerStoppingEvent>(_ => OnServerStopping());
        _context.Tick.Pre += OnPre;

        if (Chat.Available)
        {
            try
            {
                _cmdReg = Commands.Register(
                    "spiderhook",
                    OnCommand,
                    CommandPermission.Everyone,
                    usage: "",
                    description: "Shows SpiderHook status, capabilities, and active grapple anchors");
            }
            catch (Exception ex)
            {
                _log.Dbg($"command /spiderhook could not be registered: {ex.Message}");
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _context.Tick.Pre -= OnPre;
        _hub.GrappleRequested -= OnRemoteGrapple;
        _playerLeftSub?.Dispose();
        _playerLeftSub = null;
        _serverStoppingSub?.Dispose();
        _serverStoppingSub = null;
        _cmdReg?.Dispose();
        _cmdReg = null;

        try
        {
            CleanupAllAnchorsOnUnload();
        }
        catch (Exception ex)
        {
            _log.Warn($"unloading: {ex.Message}");
        }
        _sessions.Clear();
    }

    // ------------------------------------------------------------------------------------------------ tick & lifecycle

    private void OnPre(in TickInfo tick)
    {
        if (_disposed || !IsServerWorld || !World.Available) return;
        try
        {
            Step(tick);
        }
        catch (Exception ex)
        {
            if (Now - _lastProblemLog < 60_000) return;
            _lastProblemLog = Now;
            _log.Warn($"internal error (logged at most once a minute): {ex}");
        }
    }

    private void Step(in TickInfo tick)
    {
        var sessionId = KClient.ServerWorldSession;
        if (sessionId != 0 && _serverSession != 0 && sessionId != _serverSession)
        {
            ResetWorld("world session changed");
            _client?.ClearPendingInput();
        }
        if (sessionId != 0) _serverSession = sessionId;

        _clock += Math.Min(tick.ClockDeltaTime.TotalSeconds, 0.25);

        if (KClient.IsHosting && _client is not null)
        {
            StepHostLocalPlayer(tick.Step, _client);
        }
        else if (KClient.IsDedicatedServer)
        {
            _log.Debug = ServerCfg.DetailedLog;
        }

        // Advance observation & cleanup for every active or disconnected session with anchors.
        foreach (var kv in _sessions.ToArray())
        {
            var s = kv.Value;
            if (!s.Disconnected && !World.Exists(s.Player))
                MarkDisconnected(s);

            if (!s.Disconnected && _layout is not null)
                ObserveTrigger(s);

            ProcessPending(s);
            ProcessDestroy(s);

            if (s.Busy && !s.Waiting && Now - s.JobStartedMs > WatchdogMs)
            {
                _log.Warn($"a grapple for {s.Player} took too long and was aborted; presses work again");
                EndJob(s);
            }

            if (s.Disconnected && !s.Busy && s.Pending.Count == 0 && s.Destroy.Count == 0 && s.Anchors.Count == 0)
                _sessions.Remove(kv.Key);
        }
    }

    private void StepHostLocalPlayer(ulong step, SpiderHookClient client)
    {
        var cfg = client.Config;
        _log.Debug = cfg.DetailedLog;

        var player = ResolveHostPlayer(step);
        if (player.IsNone || !EnsureLayoutFor(player))
        {
            client.ClearPendingInput();
            return;
        }

        if (_hostPlayer != player)
        {
            if (!_hostPlayer.IsNone && _sessions.TryGetValue(_hostPlayer.Value, out var oldSession))
                MarkDisconnected(oldSession);
            _hostPlayer = player;
            if (_layout?.ReadHook(player) is { } h) GetOrCreateSession(player).LastTrigger = h.TriggerTime;
            _log.Info($"ready (host player {player})");
        }

        var session = GetOrCreateSession(player);
        var now = Now;
        var byKey = client.EvaluateHostKeyboard(now, cfg);
        var (byPad, stance) = PadTrigger(session, now, cfg);
        if ((byKey || byPad) && now - session.LastFire > TriggerLogic.FireDebounceMs)
        {
            session.LastFire = now;
            // Block and Aim held put the character in a stance where the game refuses the pull: only place then.
            var placeOnly = cfg.Mode == HookMode.OnlyPlaceTheAnchor || (byPad && !byKey && stance);
            var ch = client.TryReadStaticCrosshairHit();
            StartGrapple(
                session,
                now,
                byKey ? "key" : "gamepad",
                placeOnly,
                RayMath.ClampRange(cfg.MaximumRange),
                RayMath.ClampRemoveDelay(cfg.RemoveAnchorAfter),
                cfg.KeepWhileStandingOnIt,
                ch,
                sendReply: false);
        }
    }

    private EntityId ResolveHostPlayer(ulong step)
    {
        if (KClient.HasLocalPlayer)
        {
            var local = KClient.LocalPlayer;
            return !local.IsNone && World.Exists(local) ? local : EntityId.None;
        }

        if (!_hostPlayer.IsNone && World.Exists(_hostPlayer)) return _hostPlayer;
        if (step < _nextFind) return EntityId.None;
        _nextFind = step + 60;
        var players = World.Find("PlayerInput");
        return players.Count > 0 ? players[0] : EntityId.None;
    }

    private void OnPlayerLeft(PlayerLeftEvent e)
    {
        if (_sessions.TryGetValue(e.Player.Entity.Value, out var s))
        {
            MarkDisconnected(s);
        }
    }

    private void OnRemoteGrapple(GrappleRequest req, EntityId player)
    {
        if (_disposed || !IsServerWorld || !World.Available) return;
        if (KClient.IsHosting && KClient.HasLocalPlayer && player == KClient.LocalPlayer) return;

        if (KClient.IsDedicatedServer && !ServerCfg.AllowJoinedPlayers)
        {
            _hub.SendTo(player, new GrappleResponse(false, "SpiderHook is disabled for joined players on this server"));
            return;
        }

        if (player.IsNone || !World.Exists(player))
        {
            _hub.SendTo(player, new GrappleResponse(false, "player entity is not active in the server world"));
            return;
        }

        if (!EnsureLayoutFor(player))
        {
            _hub.SendTo(player, new GrappleResponse(false, _layoutProblem ?? "game layout mismatch on server"));
            return;
        }

        var session = GetOrCreateSession(player);
        session.Disconnected = false;

        // Enforce a server-side cooldown across network jitter while blocking packet floods.
        var now = Now;
        if (now - session.LastFire <= RemoteCooldownMs)
        {
            _log.Dbg($"remote press for {player} ignored: rate-limited");
            return;
        }
        session.LastFire = now;

        if (req.FromGamepad && _layout!.ReadOffer(player) is { Entity: not 0 } offer && !session.Anchors.ContainsKey(offer.Entity))
        {
            _log.Dbg($"remote gamepad press for {player} ignored: game offers a real anchor");
            return;
        }

        var maxAllowed = KClient.IsDedicatedServer ? RayMath.ClampRange(ServerCfg.MaximumAllowedRange) : RayMath.MaxRange;
        var range = Math.Clamp((int)req.MaximumRange, RayMath.MinRange, maxAllowed);
        var delay = RayMath.ClampRemoveDelay(req.RemoveAnchorAfter);
        WorldPosition? ch = req.HasCrosshairHit ? new WorldPosition(req.CrosshairX, req.CrosshairY, req.CrosshairZ) : null;

        StartGrapple(
            session,
            now,
            req.FromGamepad ? "remote-gamepad" : "remote-key",
            req.PlaceOnly,
            range,
            delay,
            req.KeepWhileStandingOnIt,
            ch,
            sendReply: true);
    }

    // ------------------------------------------------------------------------------------------------ layout & sessions

    internal bool EnsureLayoutFor(EntityId player)
    {
        if (!_layoutTried)
        {
            _layoutTried = true;
            _layout = GameLayout.TryResolve(out _layoutProblem);
            if (_layout is null)
            {
                _log.Warn($"game type layout could not be resolved, SpiderHook is off: {_layoutProblem}");
                _layoutWarned = true;
                return false;
            }
            if (!Build.Available || !Capabilities.Is("kiln.build"))
            {
                if (!_buildWarned)
                {
                    _buildWarned = true;
                    _log.Warn("Kiln's building service is not available on this game build: no anchors can be placed");
                }
            }
        }
        if (_layout is null) return false;

        var mismatch = _layout.VerifyPlayer(player);
        if (mismatch is not null)
        {
            _layoutProblem = mismatch;
            if (!_layoutWarned)
            {
                _layoutWarned = true;
                _log.Warn($"this game build's component size differs, SpiderHook is off: {mismatch}");
            }
            return false;
        }
        return true;
    }

    private PlayerSession GetOrCreateSession(EntityId player)
    {
        if (!_sessions.TryGetValue(player.Value, out var s))
        {
            s = new PlayerSession(player);
            if (_layout?.ReadHook(player) is { } h) s.LastTrigger = h.TriggerTime;
            _sessions[player.Value] = s;
        }
        return s;
    }

    private static void QueueAllSessionAnchors(PlayerSession s)
    {
        if (!s.Current.IsNone) Queue(s, s.Current);
        if (!s.Landing.IsNone) Queue(s, s.Landing);
        s.Current = EntityId.None;
        s.Landing = EntityId.None;
        foreach (var r in s.Pending) Queue(s, r.Entity);
        s.Pending.Clear();
        foreach (var id in s.Anchors.Keys) Queue(s, new EntityId(id));
    }

    private void MarkDisconnected(PlayerSession s)
    {
        s.Disconnected = true;
        s.JobId++;
        s.Busy = s.Waiting = false;
        QueueAllSessionAnchors(s);
    }

    private void OnServerStopping()
    {
        // Remove all temporary anchors while the server world is still live, before the final shutdown save.
        try
        {
            CleanupAllAnchorsOnUnload();
        }
        catch (Exception ex)
        {
            _log.Warn($"stopping cleanup: {ex.Message}");
        }
        ResetWorld("server stopping", warnRemaining: false);
    }

    private void ResetWorld(string why, bool warnRemaining = true)
    {
        if (warnRemaining)
        {
            var remaining = _sessions.Values.SelectMany(s => s.Anchors.Select(kv => (s, kv.Key))).ToList();
            if (remaining.Count > 0)
                _log.Warn($"{why} before {remaining.Count} anchor(s) were removed: {string.Join("; ", remaining.Select(x => Where(x.s, new EntityId(x.Key))))}");
        }
        foreach (var s in _sessions.Values)
        {
            s.JobId++;
            s.Busy = s.Waiting = false;
            s.Current = EntityId.None;
            s.Landing = EntityId.None;
            s.Anchors.Clear();
            s.Pending.Clear();
            s.Destroy.Clear();
            s.ClockOffset = null;
            s.PadTr.Reset();
        }
        _sessions.Clear();
        _hostPlayer = EntityId.None;
    }

    private void CleanupAllAnchorsOnUnload()
    {
        var canBuild = Game.IsTickThread && World.Available && Build.Available && Capabilities.Is("kiln.build");
        foreach (var s in _sessions.Values)
        {
            s.JobId++;
            s.Busy = s.Waiting = false;
            if (canBuild)
            {
                QueueAllSessionAnchors(s);
                foreach (var d in s.Destroy.ToArray())
                {
                    try
                    {
                        if (Build.Prop(d.Entity) is null || Build.RemoveProp(d.Entity, AnchorOptions(s.Player)))
                            s.Anchors.Remove(d.Entity.Value);
                    }
                    catch (Exception ex)
                    {
                        _log.Warn($"anchor {Where(s, d.Entity)} could not be removed on unload: {ex.Message}");
                    }
                }
                s.Destroy.Clear();
            }
            if (s.Anchors.Count > 0)
                _log.Warn($"anchors that may still be in the world: {string.Join("; ", s.Anchors.Keys.Select(k => Where(s, new EntityId(k))))}");
        }
    }

    // ------------------------------------------------------------------------------------------------ host gamepad

    private (bool Fire, bool Stance) PadTrigger(PlayerSession s, long now, SpiderHookConfig c)
    {
        if (_layout is null || TriggerLogic.SpecOf(c.Gamepad.Button) is not { } spec) return (false, false);
        if (!_layout.TryGetInputBit(spec.InputTypeName, out var bit)) return (false, false);
        if (_layout.ReadInput(s.Player) is not { } input) return (false, false);
        if (!input.Gamepad)
        {
            s.PadTr.Reset();
            return (false, false);
        }

        var style = c.Trigger;
        if (style == TriggerStyle.Hold && !spec.Hold)
        {
            WarnOnce($"hold-{spec.Label}", $"{spec.Label} cannot be held (the game only reports the press); using double press");
            style = TriggerStyle.DoublePress;
        }
        if (!TriggerLogic.Step(s.PadTr, GameLayout.Held(input.Digital, bit), style, now, c.DoublePressWindow, c.HoldTime))
            return (false, false);

        PadActionSpec? second = null;
        if (c.Gamepad.CombineWithSecondButton)
        {
            second = TriggerLogic.SpecOf(c.Gamepad.SecondButton);
            if (!_layout.TryGetInputBit(second.Value.InputTypeName, out var secondBit) || !GameLayout.Held(input.Digital, secondBit))
            {
                _log.Dbg($"gamepad press ignored: {second.Value.Label} is not held");
                return (false, false);
            }
        }
        if (_layout.ReadOffer(s.Player) is { Entity: not 0 } o && !s.Anchors.ContainsKey(o.Entity))
        {
            _log.Dbg("gamepad press ignored: the game offers a real anchor");
            return (false, false);
        }
        return (true, (spec.Stance && style == TriggerStyle.Hold) || second?.Stance == true);
    }

    private void WarnOnce(string key, string text)
    {
        if (_warned.Add(key)) _log.Info(text);
    }

    // ------------------------------------------------------------------------------------------------ grapple job

    private void StartGrapple(
        PlayerSession s,
        long now,
        string by,
        bool placeOnly,
        int maxRange,
        int removeDelaySec,
        bool keepWhileNear,
        WorldPosition? staticCrosshairHit,
        bool sendReply)
    {
        if (s.Busy)
        {
            if (!s.Waiting)
            {
                _log.Dbg("press ignored: the previous grapple is still being handled");
                return;
            }
            _log.Dbg("a waiting anchor is replaced");
            var old = s.Current;
            EndJob(s, queueCurrent: false);
            if (!old.IsNone) RemoveNow(s, old, "replaced");
        }

        s.Busy = true;
        s.JobStartedMs = now;
        var id = ++s.JobId;
        _log.Dbg($"press ({by}, player {s.Player}{(placeOnly ? ", only place" : "")})");
        _ = RunJob(s, id, Stopwatch.StartNew(), placeOnly, maxRange, removeDelaySec, keepWhileNear, staticCrosshairHit, sendReply);
    }

    private async Task RunJob(
        PlayerSession s,
        int id,
        Stopwatch sw,
        bool placeOnly,
        int maxRange,
        int removeDelaySec,
        bool keepWhileNear,
        WorldPosition? staticCrosshairHit,
        bool sendReply)
    {
        try
        {
            await GrappleJob(s, id, sw, placeOnly, maxRange, removeDelaySec, keepWhileNear, staticCrosshairHit, sendReply);
        }
        catch (Exception ex)
        {
            _log.Warn($"a grapple for {s.Player} failed: {ex}");
            if (sendReply) _hub.SendTo(s.Player, new GrappleResponse(false, $"grapple failed: {ex.Message}"));
        }
        finally
        {
            if (id == s.JobId) EndJob(s);
        }
    }

    private void EndJob(PlayerSession s, bool queueCurrent = true)
    {
        s.JobId++;
        s.Busy = s.Waiting = false;
        if (queueCurrent && !s.Current.IsNone) Queue(s, s.Current);
        if (!s.Landing.IsNone) Queue(s, s.Landing);
        s.Current = EntityId.None;
        s.Landing = EntityId.None;
    }

    private static async Task<bool> Next(PlayerSession s, int id, ModContext context)
    {
        await context.Scheduler.NextTick();
        return id == s.JobId && !s.Disconnected;
    }

    private async Task GrappleJob(
        PlayerSession s,
        int id,
        Stopwatch sw,
        bool placeOnly,
        int maxRange,
        int removeDelaySec,
        bool keepWhileNear,
        WorldPosition? staticCrosshairHit,
        bool sendReply)
    {
        if (_layout is not { } layout) return;
        var p = s.Player;

        void Fail(string msg, bool info = true)
        {
            if (info) _log.Info(msg);
            else _log.Dbg(msg);
            if (sendReply) _hub.SendTo(p, new GrappleResponse(false, msg));
        }

        if (layout.ReadHook(p) is not { } initialHook || !initialHook.Idle(layout))
        {
            _log.Dbg("press ignored: already grappling");
            return;
        }
        if (!Build.Available || !Capabilities.Is("kiln.build"))
        {
            Fail("press ignored: Kiln's building service is not available");
            return;
        }
        if (s.ClockOffset is null && !await CalibrationWrite(s, layout, id))
        {
            if (id == s.JobId && !s.Disconnected) Fail("press ignored: the game clock could not be calibrated");
            return;
        }
        if (layout.ReadCamera(p) is not { } cam)
        {
            Fail("press ignored: camera not readable");
            return;
        }
        if (!World.TryGetPosition(p, out var playerPos))
        {
            Fail("press ignored: player position not readable");
            return;
        }
        if (!RayMath.TryComputeRaySegment(cam.Pos, cam.Dir, cam.Distance, playerPos, maxRange, out var unitDir, out var tStart, out var tMax))
        {
            Fail("no wall within range");
            return;
        }

        var (hitT, why) = await Ray(cam.Pos, unitDir, playerPos, tStart, tMax, maxRange, staticCrosshairHit, s, id);
        if (id != s.JobId || s.Disconnected) return;
        if (hitT is not { } d)
        {
            Fail(why);
            return;
        }

        var anchor = RayMath.ComputeAnchorPoint(cam.Pos, unitDir, d, tStart);
        var spot = RayMath.ComputePlacementSpot(playerPos, anchor, placeOnly, out var far);
        if (far)
            _log.Dbg($"wall at {playerPos.DistanceTo(anchor):F1} m is beyond the game's range: helper anchor at {RayMath.HelperDistance:F0} m");

        var e = Place(s, spot, unitDir);
        if (e.IsNone)
        {
            Fail("no anchor could be placed (protected zone or unloaded area)");
            return;
        }
        s.Current = e;
        _log.Dbg($"anchor {Where(s, e)} placed {sw.Elapsed.TotalMilliseconds:F0} ms after the press");

        if (placeOnly)
        {
            if (sendReply) _hub.SendTo(p, new GrappleResponse(true, "anchor placed"));
            await WaitForOwnGrapple(s, layout, e, spot, removeDelaySec, keepWhileNear, id);
            return;
        }

        OfferSnapshot? offer = null;
        for (var i = 0; i < 3 && !far; i++)
        {
            if (layout.ReadOffer(p) is { } o && o.Entity == e.Value) { offer = o; break; }
            if (!await Next(s, id, _context)) return;
        }
        var target = offer?.Pos ?? anchor;
        var landing = EntityId.None;
        var result = await Pull(s, layout, e, target, playerPos, far || offer is null,
            far ? () => landing = PlaceLanding(s, anchor, unitDir) : null, sw, id);
        if (id != s.JobId || s.Disconnected) return;

        if (result == "done")
        {
            _log.Dbg("pull done");
            if (sendReply) _hub.SendTo(p, new GrappleResponse(true, "pull done"));
        }
        else
        {
            var msg = $"the pull did not happen: {result}{(far ? " (far pull)" : "")}";
            Fail(msg);
        }

        s.Current = EntityId.None;
        s.Landing = EntityId.None;
        if (far)
        {
            Schedule(s, e, spot, 0, noKeep: true);
            if (!landing.IsNone) Schedule(s, landing, anchor, removeDelaySec, noKeep: !keepWhileNear);
        }
        else
        {
            Schedule(s, e, spot, removeDelaySec, noKeep: !keepWhileNear);
        }
    }

    private async Task WaitForOwnGrapple(PlayerSession s, GameLayout layout, EntityId e, WorldPosition point,
        int removeDelaySec, bool keepWhileNear, int id)
    {
        s.Waiting = true;
        var placedAt = _clock;
        var hooked = false;
        while (true)
        {
            if (!await Next(s, id, _context)) return;
            var h = layout.ReadHook(s.Player);
            if (h is { } snap && !snap.Idle(layout))
            {
                if (!hooked)
                {
                    hooked = true;
                    s.Waiting = false;
                    _log.Dbg("the player grapples to the anchor");
                }
            }
            else if (hooked || _clock - placedAt >= removeDelaySec)
            {
                break;
            }
        }
        s.Waiting = false;
        s.Current = EntityId.None;
        if (hooked) Schedule(s, e, point, removeDelaySec, noKeep: !keepWhileNear);
        else Queue(s, e);
    }

    // ------------------------------------------------------------------------------------------------ aiming ray

    /// <summary>Uses Kiln.Queries.RaycastVoxels as the primary raycaster (no chunk allocations, native C++ voxel DDA),
    /// falling back to chunked Build.TryRead/ReadAsync when queries.voxel_ray is unavailable or uncached, and optionally
    /// picks a closer static-collider Crosshair hit when present.</summary>
    private async Task<(double? HitT, string Why)> Ray(
        WorldPosition origin,
        Vector3 dir,
        WorldPosition playerPos,
        double tStart,
        double tMax,
        double maxRange,
        WorldPosition? staticCrosshairHit,
        PlayerSession s,
        int id)
    {
        double? voxelT = null;
        string failWhy = "no wall within range";
        var needFallbackScan = true;
        var voxelVerified = false;

        if (Capabilities.Is("queries.voxel_ray"))
        {
            var from = RayMath.Along(origin, dir, tStart);
            var to = RayMath.Along(origin, dir, tMax);
            for (var attempt = 0; attempt < 5; attempt++)
            {
                VoxelRayResult res;
                try
                {
                    res = Queries.RaycastVoxels(from, to);
                }
                catch (KilnUnavailableException)
                {
                    break;
                }
                if (res.Ok)
                {
                    needFallbackScan = false;
                    voxelVerified = true;
                    if (res.Hit is { } hit)
                        voxelT = tStart + hit.Distance;
                    break;
                }
                if (res.Reason is "BudgetExceeded" or "FrameBudget")
                {
                    if (!await Next(s, id, _context)) return (null, "cancelled");
                    continue;
                }
                failWhy = $"aiming failed ({res.Reason ?? "unknown"})";
                break; // NotLoaded / OutOfGrid -> fall back to Build.TryRead/ReadAsync
            }
        }

        if (needFallbackScan)
        {
            var (fallbackT, fallbackWhy, fallbackVerified) = await RayViaBuildGrid(origin, dir, tStart, tMax, s, id);
            if (id != s.JobId || s.Disconnected) return (null, "cancelled");
            voxelT = fallbackT;
            voxelVerified = fallbackVerified;
            if (fallbackT is null && fallbackWhy.Length > 0) failWhy = fallbackWhy;
        }

        if (staticCrosshairHit is { } chPos &&
            RayMath.TryAcceptCrosshairHit(origin, dir, playerPos, chPos, tStart, tMax, maxRange, voxelVerified, voxelT, out var chT))
        {
            _log.Dbg($"using static crosshair collider hit at {chT:F1} m");
            return (chT, "");
        }

        return voxelT is not null ? (voxelT, "") : (null, failWhy);
    }

    private async Task<(double? HitT, string Why, bool Verified)> RayViaBuildGrid(
        WorldPosition origin, Vector3 dir, double tStart, double tMax, PlayerSession s, int id)
    {
        if (!Build.Available || !Capabilities.Is("kiln.build"))
            return (null, "aiming failed: Kiln's building service is not available", false);
        if (Build.Grid is not { } grid)
            return (null, "aiming failed: the voxel grid is not available", false);

        var cellSize = grid.CellSize;
        if (cellSize <= 0)
            return (null, "aiming failed: invalid voxel grid cell size", false);
        var o = grid.Origin;
        var step = cellSize / 2;
        CellPos Cell(double t) => new(
            (int)Math.Floor((origin.X + dir.X * t - o.X) / cellSize),
            (int)Math.Floor((origin.Y + dir.Y * t - o.Y) / cellSize),
            (int)Math.Floor((origin.Z + dir.Z * t - o.Z) / cellSize));

        for (var t0 = tStart; t0 < tMax;)
        {
            var t1 = Math.Min(t0 + 4, tMax);
            CellPos a = Cell(t0), b = Cell(t1);
            int lx = Math.Min(a.X, b.X) - 1, ly = Math.Min(a.Y, b.Y) - 1, lz = Math.Min(a.Z, b.Z) - 1;
            var box = new CellBox(lx, ly, lz, Math.Max(a.X, b.X) + 1 - lx + 1, Math.Max(a.Y, b.Y) + 1 - ly + 1, Math.Max(a.Z, b.Z) + 1 - lz + 1);
            if (!Build.TryRead(box, out var cells))
            {
                try { cells = await Build.ReadAsync(box, TimeSpan.FromSeconds(1)); }
                catch (Exception ex) { return (null, $"aiming failed: {ex.Message}", false); }
                if (id != s.JobId || s.Disconnected) return (null, "cancelled", false);
            }
            for (var t = t0; t <= t1; t += step)
            {
                var c = Cell(t);
                if (!cells[box.Index(c.X - lx, c.Y - ly, c.Z - lz)].IsAir) return (t, "", true);
            }
            t0 = t1;
        }
        return (null, "no wall within range", true);
    }

    // ------------------------------------------------------------------------------------------------ placing

    private static BuildOptions AnchorOptions(EntityId actor) => new()
    {
        Flags = BuildFlags.InBases | BuildFlags.Transient,
        Journal = false,
        Label = "spiderhook anchor",
        Actor = actor,
    };

    private EntityId Place(PlayerSession s, WorldPosition point, Vector3 dir)
    {
        if (!Build.Available || !Capabilities.Is("kiln.build")) return EntityId.None;
        var rot = RayMath.FacingYawRotation(dir);
        try
        {
            // itemId = uint.MaxValue so dismantling a temporary SpiderHook anchor never grants free grapple items.
            var e = Build.PlaceProp(AnchorTemplate, point, rot, uint.MaxValue, AnchorOptions(s.Player));
            if (e.IsNone)
            {
                _log.Info($"placing was refused at {point} (a protected zone)");
                return EntityId.None;
            }
            s.Anchors[e.Value] = point;
            return e;
        }
        catch (Exception ex)
        {
            _log.Warn($"placing the anchor failed: {ex.GetType().Name}: {ex.Message}");
            return EntityId.None;
        }
    }

    private EntityId PlaceLanding(PlayerSession s, WorldPosition point, Vector3 dir)
    {
        var e = Place(s, point, dir);
        if (!e.IsNone)
        {
            s.Landing = e;
            _log.Dbg($"landing anchor {Where(s, e)} placed at the wall");
        }
        return e;
    }

    // ------------------------------------------------------------------------------------------------ pulling

    private async Task<string> Pull(
        PlayerSession s,
        GameLayout layout,
        EntityId anchor,
        WorldPosition target,
        WorldPosition from,
        bool patch,
        Action? onStarted,
        Stopwatch sw,
        int id)
    {
        var p = s.Player;
        var written = false;
        for (var attempt = 0; attempt < 10 && !written; attempt++)
        {
            if (s.ClockOffset is not { } offset || layout.ReadInput(p) is not { } input) return "no game time";
            var now = input.ServerTime - offset;
            s.OwnTrigger = now;
            written = layout.WritePull(p, anchor.Value, target, from, now);
            if (!written && !await Next(s, id, _context)) return "cancelled";
        }
        if (!written) return "the hook could not be written";

        var updates = 0;
        for (var i = 0; i < 300; i++)
        {
            if (!await Next(s, id, _context)) return "cancelled";
            if (layout.ReadHook(p) is not { } h) continue;
            if (h.State == layout.StateUpdate)
            {
                if (++updates == 1) _log.Dbg($"pull started {sw.Elapsed.TotalMilliseconds:F0} ms after the press");
                if (patch && h.AnchorPos.DistanceTo(target) > 0.01) layout.WriteAnchorPos(p, target);
                else if (onStarted is { } cb)
                {
                    onStarted = null;
                    cb();
                }
            }
            else if (h.Idle(layout))
            {
                return updates > 0 ? "done" : "the game cancelled it";
            }
        }
        return "done";
    }

    private async Task<bool> CalibrationWrite(PlayerSession s, GameLayout layout, int id)
    {
        var p = s.Player;
        for (var attempt = 1; attempt <= 6; attempt++)
        {
            if (layout.ReadHook(p) is { } before && before.Idle(layout) && World.TryGetPosition(p, out var at))
            {
                s.OwnTrigger = 1;
                if (layout.WritePull(p, 0, at, at, 1))
                {
                    for (var i = 0; i < 20; i++)
                    {
                        if (!await Next(s, id, _context)) return false;
                        if (layout.ReadHook(p) is { } h && h.Idle(layout) && h.TriggerTime != 1 && h.TriggerTime != before.TriggerTime)
                        {
                            s.LastTrigger = h.TriggerTime;
                            Calibrate(s, layout, h.TriggerTime, $"calibration write, attempt {attempt}");
                            return true;
                        }
                    }
                }
            }
            for (var i = 0; i < 30; i++)
                if (!await Next(s, id, _context)) return false;
        }
        return false;
    }

    private void ObserveTrigger(PlayerSession s)
    {
        if (_layout is null || _layout.ReadHook(s.Player) is not { } h || h.TriggerTime == s.LastTrigger) return;
        s.LastTrigger = h.TriggerTime;
        if (h.TriggerTime != s.OwnTrigger && h.TriggerTime > 1)
            Calibrate(s, _layout, h.TriggerTime, "the game stamped a grapple");
    }

    private void Calibrate(PlayerSession s, GameLayout layout, long trigger, string from)
    {
        if (layout.ReadInput(s.Player) is not { } input) return;
        var first = s.ClockOffset is null;
        s.ClockOffset = input.ServerTime - trigger;
        if (first) _log.Dbg($"clock calibrated for {s.Player} ({from})");
    }

    // ------------------------------------------------------------------------------------------------ removal

    private void Schedule(PlayerSession s, EntityId e, WorldPosition point, double delay, bool noKeep = false) =>
        s.Pending.Add(new Removal { Entity = e, Point = point, At = _clock + delay, NoKeep = noKeep });

    private static void Queue(PlayerSession s, EntityId e)
    {
        if (!e.IsNone && s.Destroy.All(d => d.Entity != e))
            s.Destroy.Add(new Doomed { Entity = e });
    }

    private void ProcessPending(PlayerSession s)
    {
        if (s.Pending.Count == 0) return;
        WorldPosition? pos = !s.Disconnected && World.TryGetPosition(s.Player, out var p) ? p : null;
        for (var i = 0; i < s.Pending.Count;)
        {
            var r = s.Pending[i];
            var due = _clock >= r.At;
            if (due && !r.NoKeep && pos is { } pp && pp.DistanceTo(r.Point) < RayMath.NearDistance) due = false;
            if (due)
            {
                Queue(s, r.Entity);
                s.Pending.RemoveAt(i);
            }
            else
            {
                i++;
            }
        }
    }

    private void ProcessDestroy(PlayerSession s)
    {
        if (s.Destroy.Count == 0) return;
        if (!s.Disconnected && (_layout is null || _layout.ReadHook(s.Player) is not { } h || !h.Idle(_layout))) return;
        if (!Build.Available || !Capabilities.Is("kiln.build")) return;

        var d = s.Destroy[0];
        if (Build.Prop(d.Entity) is null)
        {
            _log.Dbg($"anchor {Where(s, d.Entity)} is already gone");
            Forget(s, 0);
            return;
        }
        try
        {
            var removed = Build.RemoveProp(d.Entity, AnchorOptions(s.Player));
            if (removed)
            {
                _log.Dbg($"anchor {Where(s, d.Entity)} removed");
                Forget(s, 0);
                return;
            }
            BumpRetry(s, d, "removal refused");
        }
        catch (Exception ex)
        {
            BumpRetry(s, d, ex.Message);
        }
    }

    private void BumpRetry(PlayerSession s, Doomed d, string reason)
    {
        if (++d.Tries >= 20)
        {
            _log.Info($"gave up removing anchor {Where(s, d.Entity)}: {reason}");
            Forget(s, 0);
        }
        else
        {
            _log.Dbg($"anchor {Where(s, d.Entity)} not removed yet: {reason}");
            s.Destroy.RemoveAt(0);
            s.Destroy.Add(d);
        }
    }

    private void RemoveNow(PlayerSession s, EntityId e, string why)
    {
        if (!Build.Available || !Capabilities.Is("kiln.build") || _layout is null || _layout.ReadHook(s.Player) is not { } h || !h.Idle(_layout))
        {
            Queue(s, e);
            return;
        }
        var where = Where(s, e);
        try
        {
            if (Build.RemoveProp(e, AnchorOptions(s.Player)))
            {
                s.Anchors.Remove(e.Value);
                _log.Dbg($"anchor {where} removed ({why})");
            }
            else
            {
                Queue(s, e);
            }
        }
        catch (Exception ex)
        {
            _log.Dbg($"anchor {where} not removed yet ({why}): {ex.Message}");
            Queue(s, e);
        }
    }

    private static void Forget(PlayerSession s, int index)
    {
        s.Anchors.Remove(s.Destroy[index].Entity.Value);
        s.Destroy.RemoveAt(index);
    }

    private static string Where(PlayerSession s, EntityId e) =>
        s.Anchors.TryGetValue(e.Value, out var p) ? $"{e} at {p}" : e.ToString();

    // ------------------------------------------------------------------------------------------------ command

    internal int TrackedAnchorCount => _sessions.Values.Sum(x => x.Anchors.Count);

    internal int PendingDestroyCount => _sessions.Values.Sum(x => x.Destroy.Count);

    internal void TrackAnchorForTest(EntityId player, EntityId current, EntityId landing, EntityId pending)
    {
        var s = GetOrCreateSession(player);
        s.Disconnected = false;
        if (!current.IsNone)
        {
            s.Current = current;
            s.Anchors[current.Value] = new WorldPosition(1, 2, 3);
        }
        if (!landing.IsNone)
        {
            s.Landing = landing;
            s.Anchors[landing.Value] = new WorldPosition(4, 5, 6);
        }
        if (!pending.IsNone)
        {
            s.Pending.Add(new Removal { Entity = pending, Point = new WorldPosition(7, 8, 9), At = _clock + 10 });
            s.Anchors[pending.Value] = new WorldPosition(7, 8, 9);
        }
    }

    internal void TriggerEndJobForTest(EntityId player, bool queueCurrent = true)
    {
        if (_sessions.TryGetValue(player.Value, out var s))
            EndJob(s, queueCurrent);
    }

    private void OnCommand(CommandContext ctx)
    {
        var totalAnchors = _sessions.Values.Sum(x => x.Anchors.Count);
        var layoutState = _layout is not null ? $"ok (PlayerInput {_layout.InputSize} B, HookShot {_layout.HookSize} B)"
            : _layoutProblem is { } p ? $"off: {p}" : "waiting for world";
        ctx.Reply($"SpiderHook {_context.Info.Version} ({KClient.State}): layout {layoutState}; " +
            $"build={Capabilities.Is("kiln.build")}, queries.voxel_ray={Capabilities.Is("queries.voxel_ray")}, " +
            $"players.aim={Capabilities.Is("players.aim")}; sessions={_sessions.Count}, anchors={totalAnchors}");
    }
}
