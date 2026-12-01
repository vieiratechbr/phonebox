using PhoneBox.Agent;
using Xunit;

public sealed class PhoneCamTests
{
    [Theory]
    [InlineData("1920x1080", true)]
    [InlineData("1280x720", true)]
    [InlineData("1080x1920", true)]
    [InlineData("1918x1080", false)]   // softcam wants multiples of 4
    [InlineData("1920x1080; rm -rf /", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void SizesAreCheckedBeforeTheyReachTheShell(string? size, bool ok) =>
        Assert.Equal(ok, PhoneCam.TryParseSize(size, out _, out _));

    [Theory]
    [InlineData("0", 1920, 1080)]
    [InlineData("180", 1920, 1080)]
    [InlineData("90", 1080, 1920)]
    [InlineData("flip270", 1080, 1920)]
    public void QuarterTurnsSwapTheOutputSize(string orientation, int width, int height) =>
        Assert.Equal((width, height), PhoneCam.OutputSize(new PhoneCamConfig { Size = "1920x1080", Orientation = orientation }));

    [Fact]
    public void ServerCommandAsksForAPlainH264CameraStream()
    {
        var cmd = PhoneCam.ServerCommand(0x1234, new PhoneCamConfig());
        Assert.StartsWith($"CLASSPATH={ScrcpyAudio.RemotePath} app_process / com.genymobile.scrcpy.Server {ScrcpyAudio.Version} scid=00001234", cmd);
        foreach (var part in new[] { "video_source=camera", "camera_facing=front", "camera_size=1920x1080", "camera_fps=30", "audio=false",
                     "control=false", "video_codec=h264", "send_frame_meta=false", "send_stream_meta=false", "send_device_meta=false" })
            Assert.Contains(" " + part, cmd);
        Assert.DoesNotContain("send_dummy_byte=false", cmd); // Connect waits for it
    }

    [Fact]
    public void FfmpegDecodesALivePipeWithoutNoBuffer()
    {
        // "-fflags nobuffer" made ffmpeg read the phone's stream and never output a frame
        var args = PhoneCam.FfmpegArgs(1920, 1080);
        Assert.DoesNotContain("nobuffer", string.Join(' ', args));
        Assert.Contains("pipe:0", string.Join(' ', args));
        Assert.Contains("bgr24", string.Join(' ', args));
    }

    [Fact]
    public void TheWindowsCameraGetsNv12WithBarsInsteadOfStretching()
    {
        var args = string.Join(' ', PhoneCam.FfmpegArgs(1920, 1080, "nv12", fit: true));
        Assert.Contains("force_original_aspect_ratio=decrease,pad=1920:1080", args);
        Assert.Contains("-pix_fmt nv12", args);
        Assert.Equal("windows", new PhoneCamConfig().Backend);
        Assert.Equal("windows", PhoneCam.SinkKey(new PhoneCamConfig { Size = "1280x720" })); // fixed size: no new camera
        Assert.Equal("softcam 1280x720 0", PhoneCam.SinkKey(new PhoneCamConfig { Backend = "softcam", Size = "1280x720" }));
    }

    [Fact]
    public void BadSettingsAreReplacedWhenLoaded()
    {
        var path = Path.Combine(Path.GetTempPath(), $"phonecam-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, """{ "phoneCam": { "facing": "front;reboot", "size": "abc", "orientation": "45", "fps": 999, "bitRate": 1, "backend": "x" } }""");
        try
        {
            var c = new ConfigStore(path).Get().PhoneCam;
            Assert.Equal("front", c.Facing);
            Assert.Equal("1920x1080", c.Size);
            Assert.Equal("0", c.Orientation);
            Assert.Equal(60, c.Fps);
            Assert.Equal(500_000, c.BitRate);
            Assert.Equal("windows", c.Backend);
        }
        finally { File.Delete(path); }
    }
}
