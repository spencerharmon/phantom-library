using System;
using System.Security.Claims;
using Jellyfin.Plugin.PhantomLibrary.Api;
using Jellyfin.Plugin.PhantomLibrary.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.PhantomLibrary.Tests;

public sealed class ClientErrorMetricsTests
{
    [Theory]
    [InlineData("/Videos/4323e67d8b10939f2b66e877d7d10e2c/stream", "video_stream")]
    [InlineData("/Videos/4323e67d-8b10-939f-2b66-e877d7d10e2c/stream.mkv", "video_stream")]
    [InlineData("/Videos/4323e67d8b10939f2b66e877d7d10e2c/master.m3u8", "hls")]
    [InlineData("/Videos/4323e67d8b10939f2b66e877d7d10e2c/hls1/main/0.mp4", "hls")]
    [InlineData("/Audio/4323e67d8b10939f2b66e877d7d10e2c/universal", "audio_stream")]
    [InlineData("/Items/4323e67d8b10939f2b66e877d7d10e2c/PlaybackInfo", "playback_info")]
    [InlineData("/LiveStreams/Open", "live_stream_open")]
    [InlineData("/Items/4323e67d8b10939f2b66e877d7d10e2c", null)]
    [InlineData("/Users/x/Items", null)]
    [InlineData(null, null)]
    public void PlaybackRoute_ClassifiesOnlyPlaybackRequests(string? path, string? expected)
        => Assert.Equal(expected, ClientErrorMetrics.PlaybackRoute(path));

    [Theory]
    [InlineData("Jellyfin for Android", "android")]
    [InlineData("Android TV", "android_tv")]
    [InlineData("Jellyfin Web", "web")]
    [InlineData("Jellyfin Xbox", "xbox")]
    [InlineData("jellyfin-uwp", "xbox")]
    [InlineData("Swiftfin iOS", "swiftfin")]
    [InlineData("Something Odd", "other")]
    [InlineData(null, "unknown")]
    public void NormaliseClient_IsBounded(string? client, string expected)
        => Assert.Equal(expected, ClientErrorMetrics.NormaliseClient(client));

    [Fact]
    public void ParseAuthorization_ReadsClientAndDevice()
    {
        var (client, device) = ClientErrorMetrics.ParseAuthorization("MediaBrowser Client=\"Jellyfin for Android\", Device=\"S62%20Pro\", DeviceId=\"x\", Version=\"2.7.3\", Token=\"secret\"");
        Assert.Equal("Jellyfin for Android", client);
        Assert.Equal("S62 Pro", device);
    }

    [Fact]
    public void Observer_PlaybackError_UsesClaims_AndRedactsCredentials()
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "GET";
        ctx.Request.Path = "/Videos/4323e67d8b10939f2b66e877d7d10e2c/stream";
        ctx.Request.QueryString = new QueryString("?static=true&MediaSourceId=abc&api_key=SECRET");
        ctx.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim("Jellyfin-Client", "Jellyfin for Android"),
            new Claim("Jellyfin-Device", "S62 Pro"),
        }));
        var observer = new PlaybackErrorObserver(_ => System.Threading.Tasks.Task.CompletedTask, NullLogger<PlaybackErrorObserver>.Instance);

        Assert.Equal("video_stream", observer.Observe(ctx, 400));
        Assert.Equal(("Jellyfin for Android", "S62 Pro"), PlaybackErrorObserver.ClientOf(ctx));
        Assert.Equal("?static=true&MediaSourceId=abc&api_key=REDACTED", PlaybackErrorObserver.RedactQuery(ctx.Request.QueryString.Value));

        ctx.Request.Path = "/Users/x/Items";
        Assert.Null(observer.Observe(ctx, 500));
    }

    [Fact]
    public void Report_RouteLabels_AndPerDeviceBudget()
    {
        Assert.Equal("video", PhantomLibraryClientErrorsController.RouteOf("#/video?id=1"));
        Assert.Equal("details", PhantomLibraryClientErrorsController.RouteOf("#/details?id=1"));
        Assert.Equal("other", PhantomLibraryClientErrorsController.RouteOf(null));

        var device = "budget-test-" + Guid.NewGuid();
        var t = new DateTimeOffset(2026, 12, 14, 6, 0, 5, TimeSpan.Zero);
        for (var i = 0; i < 30; i++)
        {
            Assert.True(PhantomLibraryClientErrorsController.TakeBudget(device, t));
        }

        Assert.False(PhantomLibraryClientErrorsController.TakeBudget(device, t));
        Assert.True(PhantomLibraryClientErrorsController.TakeBudget(device, t.AddMinutes(1)));
    }
}
