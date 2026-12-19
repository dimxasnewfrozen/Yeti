using Yeti.Backend;

namespace Yeti.Client.Tests;

/// <summary>
/// M19 review: a texture handle destroyed while a batch still holds it binds the device's white texture on every device
/// (raylib drew a deleted GL id harmlessly), and Validate still reports it; the transient ring's replaced buffers are
/// destroyed through <c>Destroy</c>, so their dependents (GL: VAOs) go with them.
/// </summary>
public class StaleHandleTests
{
    [Fact]
    public void The_policy_binds_white_for_a_dead_handle_and_keeps_live_and_null_ones()
    {
        var white = new GpuTexture(GpuHandle.Pack(0, 1));
        var texture = new GpuTexture(GpuHandle.Pack(5, 2));
        Assert.Equal(texture, TextureBindingPolicy.Resolve(texture, live: true, white));
        Assert.Equal(white, TextureBindingPolicy.Resolve(texture, live: false, white));
        Assert.Equal(default, TextureBindingPolicy.Resolve(default, live: false, white));
    }

    [Fact]
    public void A_destroyed_texture_binds_white_on_the_recording_device_and_validate_reports_it()
    {
        using var device = new RecordingDevice();
        var warnings = new List<string>();
        device.Warning = warnings.Add;
        var texture = device.CreateTexture(new TextureDesc(4, 4, TextureFormat.Rgba8));
        var commands = device.BeginFrame(64, 64)!;
        device.Destroy(texture); // e.g. EnsureMipmaps replaced it while a 2D batch still held the handle
        commands.BindTextures([new TextureBinding(0, texture), new TextureBinding(1, device.White)]);
        device.EndFrame(commands);

        var bind = Assert.Single(device.Commands, c => c.Kind == RecordedKind.BindTextures);
        Assert.Equal(device.White, bind.Textures[0].Texture);
        Assert.Equal(device.White, bind.Textures[1].Texture);
        Assert.Single(warnings);
        Assert.Contains(device.Validate(), e => e.Rule == GpuRule.InvalidHandle && e.Message.Contains("BindTextures: unit 0", StringComparison.Ordinal));
    }

    [Fact]
    public void A_grown_transient_ring_destroys_its_old_buffers_through_Destroy()
    {
        using var device = new RecordingDevice(new DeviceOptions(TransientRingBytes: 256));
        var commands = device.BeginFrame(64, 64)!;
        var first = commands.Transient(200, BufferUsage.Vertex, out _).Buffer;
        var second = commands.Transient(200, BufferUsage.Vertex, out _).Buffer; // doesn't fit: a second chunk
        Assert.NotEqual(first, second);
        device.EndFrame(commands); // the frame needed two chunks: they are replaced by one big enough

        var destroyed = device.Commands.Where(c => c.Kind == RecordedKind.Destroy).Select(c => c.Handle).ToList();
        Assert.Contains(first.Value, destroyed);
        Assert.Contains(second.Value, destroyed);
        Assert.Empty(device.Validate());
    }
}
