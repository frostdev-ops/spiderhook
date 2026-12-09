// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Kiln;
using Kiln.TestKit;
using SpiderHook.Client;
using SpiderHook.Core;
using SpiderHook.Net;
using SpiderHook.Server;

namespace SpiderHook.Offline;

public sealed class GameLayoutAndModTests
{
    [Fact]
    public void Mod_loads_creates_server_config_runs_command_reloads_and_unloads()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<SpiderHookMod>();
        kiln.Step(3);
        Assert.True(mod.IsLoaded, mod.Error ?? kiln.DumpLogs());

        var serverCfgPath = Path.Combine(kiln.ConfigDirectory, "spiderhook-kiln-server.json");
        Assert.True(File.Exists(serverCfgPath), kiln.DumpLogs());

        var cmd = kiln.RunCommand("spiderhook");
        Assert.True(cmd.Found, kiln.DumpLogs());
        Assert.True(cmd.Ok);
        Assert.Contains(cmd.Output, l => l.Contains("SpiderHook 2.1.0", StringComparison.Ordinal));

        var errors = kiln.LogsOf(mod).Where(l => l.Level is LogLevel.Error or LogLevel.Warn).ToList();
        Assert.Empty(errors);

        var reloaded = kiln.Reload(mod);
        kiln.Step(2);
        Assert.True(reloaded.IsLoaded, reloaded.Error ?? kiln.DumpLogs());
        kiln.Unload(reloaded);
    }

    [Fact]
    public void GameLayout_resolves_via_GameTypes_and_reads_and_writes_FakeWorld_components()
    {
        using var kiln = new KilnHarness();
        var ada = kiln.Players.Join("Ada");
        kiln.Step();

        GameLayout? layout = null;
        string? problem = null;
        kiln.Run(() =>
        {
            layout = GameLayout.TryResolve(out problem);
        });

        Assert.Null(problem);
        Assert.NotNull(layout);

        var inputBytes = new byte[layout!.InputSize];
        var hookBytes = new byte[layout.HookSize];
        var offerBytes = new byte[layout.TargetingSize];

        // Populate PlayerInput fields at dynamic offsets resolved from GameTypes
        BinaryPrimitives.WriteInt64LittleEndian(inputBytes.AsSpan(layout.InServerTime), 9_000_000_000L);
        WriteFixedPos(inputBytes, layout.InCamPos, new WorldPosition(10.0, 20.0, 30.0));
        var q = Quaternion.Identity;
        BinaryPrimitives.WriteSingleLittleEndian(inputBytes.AsSpan(layout.InCamRot), q.X);
        BinaryPrimitives.WriteSingleLittleEndian(inputBytes.AsSpan(layout.InCamRot + 4), q.Y);
        BinaryPrimitives.WriteSingleLittleEndian(inputBytes.AsSpan(layout.InCamRot + 8), q.Z);
        BinaryPrimitives.WriteSingleLittleEndian(inputBytes.AsSpan(layout.InCamRot + 12), q.W);
        BinaryPrimitives.WriteSingleLittleEndian(inputBytes.AsSpan(layout.InCamDist), 4.5f);

        Assert.True(layout.TryGetInputBit("LockCombatTarget", out var lockBit));
        Assert.True(layout.TryGetInputBit("Block", out var blockBit));
        var digital = (1UL << lockBit) | (1UL << blockBit);
        BinaryPrimitives.WriteUInt64LittleEndian(inputBytes.AsSpan(layout.InDigital), digital);
        inputBytes[layout.InMode] = layout.ModeGamepad;

        // Populate HookShotTargeting offer
        WriteFixedPos(offerBytes, layout.OfPos, new WorldPosition(15.0, 22.0, 35.0));
        BinaryPrimitives.WriteUInt32LittleEndian(offerBytes.AsSpan(layout.OfEntity), 777u);

        kiln.Entities.SetBytes(ada.Entity, "PlayerInput", inputBytes);
        kiln.Entities.SetBytes(ada.Entity, "HookShot", hookBytes);
        kiln.Entities.SetBytes(ada.Entity, "HookShotTargeting", offerBytes);

        kiln.Run(() =>
        {
            Assert.Null(layout.VerifyPlayer(ada.Entity));

            var inp = layout.ReadInput(ada.Entity);
            Assert.NotNull(inp);
            Assert.Equal(9_000_000_000L, inp.Value.ServerTime);
            Assert.True(inp.Value.Gamepad);
            Assert.True(GameLayout.Held(inp.Value.Digital, lockBit));
            Assert.True(GameLayout.Held(inp.Value.Digital, blockBit));

            var cam = layout.ReadCameraFromInput(ada.Entity);
            Assert.NotNull(cam);
            Assert.Equal(new WorldPosition(10.0, 20.0, 30.0), cam.Value.Pos);
            Assert.Equal(Vector3.UnitZ, cam.Value.Dir);
            Assert.Equal(4.5f, cam.Value.Distance);

            var offer = layout.ReadOffer(ada.Entity);
            Assert.NotNull(offer);
            Assert.Equal(777u, offer.Value.Entity);
            Assert.Equal(new WorldPosition(15.0, 22.0, 35.0), offer.Value.Pos);

            // Test World.WriteRaw pull initiation and AnchorPos patching
            var target = new WorldPosition(25.0, 28.0, 42.0);
            var from = new WorldPosition(10.0, 18.0, 34.0);
            Assert.True(layout.WritePull(ada.Entity, 555u, target, from, 123456L));

            var hook = layout.ReadHook(ada.Entity);
            Assert.NotNull(hook);
            Assert.Equal(layout.StateEnter, hook.Value.State);
            Assert.Equal(layout.TypePullSelf, hook.Value.Type);
            Assert.Equal(555u, hook.Value.AnchorId);
            Assert.Equal(123456L, hook.Value.TriggerTime);
            Assert.True(hook.Value.AnchorPos.DistanceTo(target) < 1e-6);

            var patched = new WorldPosition(30.0, 31.0, 45.0);
            Assert.True(layout.WriteAnchorPos(ada.Entity, patched));
            var hook2 = layout.ReadHook(ada.Entity);
            Assert.NotNull(hook2);
            Assert.True(hook2.Value.AnchorPos.DistanceTo(patched) < 1e-6);

            var bob = kiln.Entities.Create();
            var mismatch = layout.VerifyPlayer(bob);
            Assert.NotNull(mismatch);
            Assert.Contains("PlayerInput", mismatch, StringComparison.Ordinal);
            Assert.False(layout.WritePull(bob, 1u, target, from, 100L));

            // NaN/Infinity quaternion or negative/NaN camera distance must be rejected
            var badRot = (byte[])inputBytes.Clone();
            BinaryPrimitives.WriteSingleLittleEndian(badRot.AsSpan(layout.InCamRot), float.NaN);
            kiln.Entities.SetBytes(ada.Entity, "PlayerInput", badRot);
            Assert.Null(layout.ReadCameraFromInput(ada.Entity));

            var hugeRot = (byte[])inputBytes.Clone();
            BinaryPrimitives.WriteSingleLittleEndian(hugeRot.AsSpan(layout.InCamRot + 12), 10f);
            kiln.Entities.SetBytes(ada.Entity, "PlayerInput", hugeRot);
            Assert.Null(layout.ReadCameraFromInput(ada.Entity));

            var negDist = (byte[])inputBytes.Clone();
            BinaryPrimitives.WriteSingleLittleEndian(negDist.AsSpan(layout.InCamDist), -1f);
            kiln.Entities.SetBytes(ada.Entity, "PlayerInput", negDist);
            Assert.Null(layout.ReadCameraFromInput(ada.Entity));
        });
    }

    [Fact]
    public void Server_config_defaults_and_PlayerLeft_handle_disconnects_cleanly()
    {
        var serverCfg = new SpiderHookServerConfig();
        Assert.True(serverCfg.AllowJoinedPlayers);
        Assert.Equal(60, serverCfg.MaximumAllowedRange);
        Assert.False(serverCfg.DetailedLog);

        using var kiln = new KilnHarness();
        var mod = kiln.Load<SpiderHookMod>();
        var p = kiln.Players.Join("Visitor");
        kiln.Step(2);
        p.Leave();
        kiln.Step(2);

        var cmd = kiln.RunCommand("spiderhook");
        Assert.True(cmd.Ok);
        Assert.Contains(cmd.Output, l => l.Contains("anchors=0", StringComparison.Ordinal));
        var errors = kiln.LogsOf(mod).Where(l => l.Level is LogLevel.Error or LogLevel.Warn).ToList();
        Assert.Empty(errors);
    }

    [Fact]
    public void Client_IsRemoteActionDown_ignores_buttons_hidden_by_kiln_menu()
    {
        var visible = new PadState(0, true, PadButtons.Up, Vector2.Zero, Vector2.Zero, 0f, 0f);
        Assert.True(SpiderHookClient.IsRemoteActionDown(visible, GamepadButton.ActionSlot1));

        var hidden = new PadState(0, true, PadButtons.Up, Vector2.Zero, Vector2.Zero, 0f, 0f) { Hidden = PadButtons.Up };
        Assert.False(SpiderHookClient.IsRemoteActionDown(hidden, GamepadButton.ActionSlot1));

        var hiddenTrigger = new PadState(0, true, PadButtons.LT, Vector2.Zero, Vector2.Zero, 0.8f, 0f) { Hidden = PadButtons.LT };
        Assert.False(SpiderHookClient.IsRemoteActionDown(hiddenTrigger, GamepadButton.Aim));
    }

    [Fact]
    public void Server_tracks_landing_anchors_cleans_up_on_disconnect_endjob_and_ServerStoppingEvent()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<SpiderHookMod>();
        var p1 = kiln.Players.Join("Runner");
        var p2 = kiln.Players.Join("Leaver");
        var ghost = kiln.Entities.Create();
        kiln.Step(2);

        // Seed Current, Landing, and Pending anchors for p1, p2, and ghost
        RunOnLoadedServer(kiln, mod, (srv, _) =>
        {
            var t = srv.GetType();
            var track = t.GetMethod("TrackAnchorForTest", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var endJob = t.GetMethod("TriggerEndJobForTest", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var trackedProp = t.GetProperty("TrackedAnchorCount", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var destroyProp = t.GetProperty("PendingDestroyCount", BindingFlags.Instance | BindingFlags.NonPublic)!;

            // p1: EndJob(queueCurrent: false) must still queue Landing so it cannot leak on replace/watchdog
            track.Invoke(srv, [p1.Entity, new EntityId(9001), new EntityId(9002), EntityId.None]);
            Assert.Equal(2, (int)trackedProp.GetValue(srv)!);
            endJob.Invoke(srv, [p1.Entity, false]);
            Assert.Equal(1, (int)destroyProp.GetValue(srv)!);

            // p2: Current + Landing + Pending all queued on PlayerLeftEvent -> MarkDisconnected
            track.Invoke(srv, [p2.Entity, new EntityId(9003), new EntityId(9004), new EntityId(9005)]);
            // ghost: Current + Landing queued when !World.Exists(entity) is detected in Step
            track.Invoke(srv, [ghost, new EntityId(9006), new EntityId(9007), EntityId.None]);
            Assert.Equal(7, (int)trackedProp.GetValue(srv)!);
        });

        p2.Leave();
        Assert.True(kiln.Entities.Destroy(ghost));
        kiln.Step(2);

        RunOnLoadedServer(kiln, mod, (srv, _) =>
        {
            var t = srv.GetType();
            var destroyProp = t.GetProperty("PendingDestroyCount", BindingFlags.Instance | BindingFlags.NonPublic)!;
            Assert.Equal(6, (int)destroyProp.GetValue(srv)!);
        });

        // ServerStoppingEvent runs cleanup before ResetWorld (and inspects all 7 seeded anchors)
        kiln.Stop();
        var modLogPath = Path.Combine(Path.GetDirectoryName(kiln.ConfigDirectory)!, "logs", "spiderhook-kiln.log");
        var logText = File.ReadAllText(modLogPath);
        Assert.Contains("anchors that may still be in the world", logText, StringComparison.Ordinal);
        foreach (var id in new[] { "9001", "9002", "9003", "9004", "9005", "9006", "9007" })
            Assert.Contains(id, logText, StringComparison.Ordinal);
        Assert.DoesNotContain("server stopping before", logText, StringComparison.Ordinal);
    }

    [Fact]
    public void OnRemoteGrapple_enforces_cooldown_and_rejects_disabled_or_missing_players()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<SpiderHookMod>();
        var ada = kiln.Players.Join("Ada");
        kiln.Step(2);

        GameLayout? layout = null;
        kiln.Run(() => layout = GameLayout.TryResolve(out _));
        Assert.NotNull(layout);

        kiln.Entities.SetBytes(ada.Entity, "PlayerInput", new byte[layout!.InputSize]);
        kiln.Entities.SetBytes(ada.Entity, "HookShot", new byte[layout.HookSize]);
        kiln.Entities.SetBytes(ada.Entity, "HookShotTargeting", new byte[layout.TargetingSize]);

        var req = new SpiderHook.Net.GrappleRequest(
            PlaceOnly: true,
            FromGamepad: false,
            MaximumRange: 60,
            RemoveAnchorAfter: 3,
            KeepWhileStandingOnIt: true,
            HasCrosshairHit: false,
            CrosshairX: 0,
            CrosshairY: 0,
            CrosshairZ: 0);

        // Two back-to-back remote requests within 250ms: only the first runs GrappleJob
        RunOnLoadedServer(kiln, mod, (_, hub) =>
        {
            var dispatch = hub.GetType().GetMethod("DispatchRemoteForTest", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var msgType = hub.GetType().Assembly.GetType("SpiderHook.Net.GrappleRequest")!;
            var remoteReq = Activator.CreateInstance(msgType,
                req.PlaceOnly, req.FromGamepad, req.MaximumRange, req.RemoveAnchorAfter, req.KeepWhileStandingOnIt,
                req.HasCrosshairHit, req.CrosshairX, req.CrosshairY, req.CrosshairZ)!;

            dispatch.Invoke(hub, [remoteReq, ada.Entity]);
            dispatch.Invoke(hub, [remoteReq, ada.Entity]);
            // Non-existent entity is safely rejected without throwing
            dispatch.Invoke(hub, [remoteReq, new EntityId(999_999)]);
        });

        kiln.Step(2);

        var modLogPath = Path.Combine(Path.GetDirectoryName(kiln.ConfigDirectory)!, "logs", "spiderhook-kiln.log");
        var lines = File.ReadAllLines(modLogPath);
        var buildUnavailableCount = lines.Count(l => l.Contains("press ignored: Kiln's building service is not available", StringComparison.Ordinal));
        Assert.Equal(1, buildUnavailableCount);
        Assert.DoesNotContain(kiln.LogsOf(mod), l => l.Level == LogLevel.Error);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunOnLoadedServer(KilnHarness kiln, ModHandle mod, Action<object, object> action)
    {
        kiln.Run(() =>
        {
            var inst = mod.Instance;
            var t = inst.GetType();
            var srv = t.GetProperty("Server", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(inst)!;
            var hub = t.GetProperty("Hub", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(inst)!;
            action(srv, hub);
        });
    }

    [Fact]
    public void Queries_and_Crosshair_fakes_cooperate_with_RayMath()
    {
        using var kiln = new KilnHarness();
        kiln.Queries.Voxels = r => FakeVoxelAnswer.Hit(new WorldPosition(0, 2, 16));
        kiln.Crosshair.Aim(new WorldPosition(0, 2, 8), Vector3.UnitY, 12f, EntityId.None);
        kiln.Step();

        var cam = new WorldPosition(0, 2, -4);
        var player = new WorldPosition(0, 1, 0);
        var dir = Vector3.UnitZ;

        kiln.Run(() =>
        {
            Assert.True(RayMath.TryComputeRaySegment(cam, dir, 4f, player, 25, out var unitDir, out var tStart, out var tMax));
            var from = RayMath.Along(cam, unitDir, tStart);
            var to = RayMath.Along(cam, unitDir, tMax);

            var rayRes = Queries.RaycastVoxels(from, to);
            Assert.True(rayRes.Ok);
            Assert.NotNull(rayRes.Hit);
            var voxelT = tStart + rayRes.Hit!.Distance;
            Assert.Equal(20.0, voxelT, precision: 4);

            Assert.True(Crosshair.TryGet(out var ch));
            Assert.True(ch.IsHit);
            Assert.False(ch.HasEntity);
            Assert.True(RayMath.TryProjectCrosshairHit(cam, unitDir, player, ch.Position!.Value, tStart, 25, out var chT));
            Assert.Equal(12.0, chT, precision: 4);
            Assert.True(chT < voxelT);
        });
    }

    [Fact]
    public void Client_config_defaults_and_ModLog_rotation_behave_as_documented()
    {
        var cfg = new SpiderHookConfig();
        Assert.Equal(HookMode.PullAutomatically, cfg.Mode);
        Assert.Equal(3, cfg.RemoveAnchorAfter);
        Assert.True(cfg.KeepWhileStandingOnIt);
        Assert.Equal(18, cfg.MaximumRange);
        Assert.Equal(TriggerStyle.DoublePress, cfg.Trigger);
        Assert.Equal(350, cfg.DoublePressWindow);
        Assert.Equal(400, cfg.HoldTime);
        Assert.False(cfg.DetailedLog);
        Assert.Equal(GamepadButton.Interact, cfg.Gamepad.Button);
        Assert.False(cfg.Gamepad.CombineWithSecondButton);
        Assert.Equal(SecondGamepadButton.Block, cfg.Gamepad.SecondButton);

        var root = Path.Combine(Path.GetTempPath(), "spiderhook-log-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var dataDir = Path.Combine(root, "data", "spiderhook-kiln");
            var logsDir = Path.Combine(root, "logs");
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(logsDir);

            using (var l1 = new ModLog(null, dataDir))
            {
                l1.Info("first");
            }
            Assert.True(File.Exists(Path.Combine(logsDir, "spiderhook-kiln.log")));

            using (var l2 = new ModLog(null, dataDir))
            {
                l2.Debug = true;
                l2.Dbg("second");
            }
            Assert.True(File.Exists(Path.Combine(logsDir, "spiderhook-kiln.old.log")));
            Assert.Contains("first", File.ReadAllText(Path.Combine(logsDir, "spiderhook-kiln.old.log")));
            Assert.Contains("second", File.ReadAllText(Path.Combine(logsDir, "spiderhook-kiln.log")));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static void WriteFixedPos(byte[] buf, int offset, WorldPosition p)
    {
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(offset), (long)Math.Round(p.X * GameLayout.Fixed));
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(offset + 8), (long)Math.Round(p.Y * GameLayout.Fixed));
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(offset + 16), (long)Math.Round(p.Z * GameLayout.Fixed));
    }
}
