// SPDX-License-Identifier: MIT
using Kiln;
using SpiderHook.Net;

namespace SpiderHook.Offline;

public sealed class NetMessagesTests
{
    [Fact]
    public void GrappleRequest_roundtrips_with_and_without_crosshair_hit()
    {
        var reqWithHit = new GrappleRequest(
            PlaceOnly: true,
            FromGamepad: true,
            MaximumRange: 42,
            RemoveAnchorAfter: 7,
            KeepWhileStandingOnIt: true,
            HasCrosshairHit: true,
            CrosshairX: 123.456,
            CrosshairY: -78.9,
            CrosshairZ: 456.125);

        var w1 = new NetWriter();
        reqWithHit.Encode(w1);
        var r1 = new NetReader(w1.WrittenSpan);
        var decoded1 = GrappleRequest.Decode(ref r1);
        Assert.True(r1.End);
        Assert.Equal(reqWithHit, decoded1);

        var reqNoHit = new GrappleRequest(
            PlaceOnly: false,
            FromGamepad: false,
            MaximumRange: 18,
            RemoveAnchorAfter: 3,
            KeepWhileStandingOnIt: false,
            HasCrosshairHit: false,
            CrosshairX: 0,
            CrosshairY: 0,
            CrosshairZ: 0);

        var w2 = new NetWriter();
        reqNoHit.Encode(w2);
        var r2 = new NetReader(w2.WrittenSpan);
        var decoded2 = GrappleRequest.Decode(ref r2);
        Assert.True(r2.End);
        Assert.Equal(reqNoHit, decoded2);
    }

    [Fact]
    public void GrappleResponse_roundtrips()
    {
        var resp = new GrappleResponse(false, "no wall within range");
        var w = new NetWriter();
        resp.Encode(w);
        var r = new NetReader(w.WrittenSpan);
        var decoded = GrappleResponse.Decode(ref r);
        Assert.True(r.End);
        Assert.Equal(resp, decoded);
    }
}
