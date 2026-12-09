// SPDX-License-Identifier: MIT
using Kiln;

namespace SpiderHook.Net;

internal static class ChannelInfo
{
    public const string Name = "spiderhook:main";
    public const string Version = "1";
    public const int MaxMessageBytes = 512;
}

internal readonly record struct GrappleRequest(
    bool PlaceOnly,
    bool FromGamepad,
    byte MaximumRange,
    byte RemoveAnchorAfter,
    bool KeepWhileStandingOnIt,
    bool HasCrosshairHit,
    double CrosshairX,
    double CrosshairY,
    double CrosshairZ) : INetMessage<GrappleRequest>
{
    public void Encode(NetWriter w)
    {
        byte flags = 0;
        if (PlaceOnly) flags |= 1;
        if (FromGamepad) flags |= 2;
        if (KeepWhileStandingOnIt) flags |= 4;
        if (HasCrosshairHit) flags |= 8;
        w.Byte(flags);
        w.Byte(MaximumRange);
        w.Byte(RemoveAnchorAfter);
        if (HasCrosshairHit)
        {
            w.Double(CrosshairX);
            w.Double(CrosshairY);
            w.Double(CrosshairZ);
        }
    }

    public static GrappleRequest Decode(ref NetReader r)
    {
        var flags = r.Byte();
        var maxRange = r.Byte();
        var removeAfter = r.Byte();
        var hasCh = (flags & 8) != 0;
        double x = 0, y = 0, z = 0;
        if (hasCh)
        {
            x = r.Double();
            y = r.Double();
            z = r.Double();
        }
        return new GrappleRequest(
            PlaceOnly: (flags & 1) != 0,
            FromGamepad: (flags & 2) != 0,
            MaximumRange: maxRange,
            RemoveAnchorAfter: removeAfter,
            KeepWhileStandingOnIt: (flags & 4) != 0,
            HasCrosshairHit: hasCh,
            CrosshairX: x,
            CrosshairY: y,
            CrosshairZ: z);
    }
}

internal readonly record struct GrappleResponse(bool Accepted, string Reason) : INetMessage<GrappleResponse>
{
    public void Encode(NetWriter w)
    {
        w.Bool(Accepted);
        w.String(Reason ?? "");
    }

    public static GrappleResponse Decode(ref NetReader r) =>
        new(r.Bool(), r.String());
}
