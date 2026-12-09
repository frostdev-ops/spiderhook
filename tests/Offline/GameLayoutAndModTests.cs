// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Numerics;
using Kiln;
using Kiln.TestKit;
using SpiderHook.Core;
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
