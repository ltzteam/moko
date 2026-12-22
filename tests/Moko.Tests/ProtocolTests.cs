using System.Text.Json.Nodes;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class ProtocolTests
{
    [Fact]
    public async Task Native_frames_round_trip_and_reject_invalid_protocol()
    {
        using var stream = new MemoryStream();
        var message = new JsonObject { ["type"] = "observe", ["protocol_version"] = 1, ["request_id"] = "one" };
        await NativeFrames.WriteAsync(stream, message, CancellationToken.None);
        stream.Position = 0;
        var decoded = await NativeFrames.ReadAsync(stream, CancellationToken.None);
        Assert.NotNull(decoded);
        NativeFrames.Validate(decoded);
        Assert.Equal("one", decoded["request_id"]!.GetValue<string>());
        decoded["protocol_version"] = 2;
        Assert.Throws<InvalidDataException>(() => NativeFrames.Validate(decoded));
    }

    [Fact]
    public void Closed_shadow_publish_geometry_targets_only_the_right_button()
    {
        var bounds = BrowserGeometry.ClosedShadowPublishButtonBounds(new Rect(100, 100, 400, 90));

        Assert.Equal(312, bounds.X);
        Assert.Equal(125, bounds.Y);
        Assert.Equal(120, bounds.Width);
        Assert.Equal(40, bounds.Height);
    }

    [Fact]
    public void Retina_scale_is_not_applied_twice_to_macos_points()
    {
        var element = new ElementSnapshot { Bounds = new Rect(20, 30, 100, 40) };
        var window = new BrowserWindowMetrics(100, 200, 1000, 800, 900, 700, 2);
        var point = BrowserGeometry.ElementCenterOnScreen(element, window);
        Assert.Equal(220, point.X);
        Assert.Equal(350, point.Y);
    }
}
