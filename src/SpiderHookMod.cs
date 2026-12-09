// SPDX-License-Identifier: MIT
// SpiderHook for Kiln 0.2.0-dev.32.30 (Mod API 0.2.51): aim at any wall, press the key (default G) or the gamepad button
// (default Interact), by default as a double press, and a temporary grapple anchor (Hookshot_Target01_PullUp_Front_Craftable)
// is placed there; the mod pulls you to it, or leaves it for your own grapple, and removes it afterwards.
// Originally by notrix (Nexus 305); updated and maintained by Frostdev.
using Kiln;
using SpiderHook.Client;
using SpiderHook.Net;
using SpiderHook.Server;
using KClient = Kiln.Client;

namespace SpiderHook;

public sealed class SpiderHookMod : Mod
{
    private ModLog _log = null!;
    private Hub _hub = null!;
    private SpiderHookClient? _client;
    private SpiderHookServer? _server;

    internal Hub Hub => _hub;
    internal SpiderHookServer? Server => _server;

    public override void OnLoad()
    {
        _log = new ModLog(Log, Context.DataDirectory);
        _hub = new Hub();
        _hub.Open();

        if (KClient.IsClient && !KClient.IsDedicatedServer)
        {
            _client = new SpiderHookClient(_log, _hub);
            _client.Start();
        }

        _server = new SpiderHookServer(Context, _log, _hub, _client);
        _server.Start();

        Log.Info($"spiderhook: {Context.Info.Version} loaded; log: {_log.Path ?? "kiln.log"}");
        if (_client is not null)
        {
            var c = _client.Config;
            _log.Info($"{Context.Info.Version} loaded: key {_client.KeyLabel}, {c.Trigger}; gamepad {c.Gamepad.Button}" +
                $"{(c.Gamepad.CombineWithSecondButton ? $" with {c.Gamepad.SecondButton} held" : "")}; {c.Mode}, range {c.MaximumRange} m, " +
                $"remove after {c.RemoveAnchorAfter} s{(c.KeepWhileStandingOnIt ? " (kept while near)" : "")}");
        }
        else
        {
            _log.Info($"{Context.Info.Version} loaded on dedicated server");
        }
    }

    public override void OnUnload()
    {
        _server?.Dispose();
        _server = null;
        _client?.Dispose();
        _client = null;
        _hub.Dispose();
        _log.Dispose();
    }
}
