// SPDX-License-Identifier: MIT
using Kiln;

namespace SpiderHook.Net;

/// <summary>Optional network channel ("spiderhook:main") so joined clients with SpiderHook can grapple on a
/// dedicated server or co-op host while vanilla clients and players without SpiderHook can still join freely.</summary>
internal sealed class Hub : IDisposable
{
    private NetChannel? _ch;

    public event Action<GrappleRequest, EntityId>? GrappleRequested;
    public event Action<GrappleResponse>? ResponseReceived;

    public void Open()
    {
        if (_ch is not null) return;
        _ch = Network.Channel(ChannelInfo.Name, ChannelInfo.Version, required: false, maxMessageBytes: ChannelInfo.MaxMessageBytes)
            .Register<GrappleRequest>((m, ctx) => GrappleRequested?.Invoke(m, ctx.Player), NetDirection.ToServer)
            .Register<GrappleResponse>((m, _) => ResponseReceived?.Invoke(m), NetDirection.ToClient);
    }

    public bool ReachesServer => _ch is { ReachesServer: true };

    public bool SendToServer(GrappleRequest request) => _ch?.SendToServer(request) ?? false;

    public bool SendTo(EntityId player, GrappleResponse response) => _ch?.SendTo(player, response) ?? false;

    internal void DispatchRemoteForTest(GrappleRequest request, EntityId player) => GrappleRequested?.Invoke(request, player);

    public void Dispose()
    {
        _ch?.Dispose();
        _ch = null;
    }
}
