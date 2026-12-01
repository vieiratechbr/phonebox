using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace PhoneBox.Agent;

/// <summary>
/// The phone's camera as a Windows webcam ("PhoneBox Camera"), while the panel stays on the phone's screen.
/// <list type="number">
/// <item>softcam.dll (next to the agent, registered once with regsvr32) is a DirectShow camera that apps list; this
///   agent feeds it frames through <see cref="Softcam"/>.</item>
/// <item>Only while an app watches that camera, the agent starts the same scrcpy-server 5.0.1 the phone mic uses, with
///   the phone's camera as its video source, H.264 and no metadata: after the dummy byte the socket carries a plain
///   Annex-B stream.</item>
/// <item>ffmpeg turns that stream into BGR frames of the configured size, which go to the camera.</item>
/// </list>
/// The phone's camera is off while no app watches (after <see cref="PhoneCamConfig.IdleStopMs"/>).
/// </summary>
public sealed class PhoneCam : BackgroundService
{
    internal const int ReadTimeoutMs = 5000;
    public static readonly string[] Orientations = ["0", "90", "180", "270", "flip0", "flip90", "flip180", "flip270"];

    private readonly ConfigStore _cfg;
    private readonly AdbReverse _adb;
    private readonly ILogger<PhoneCam> _log;
    private readonly HashSet<string> _pushed = [];

    private volatile string _state = "off";
    private volatile string? _problem;
    private volatile string? _lastFfmpeg;
    private volatile string? _lastError;
    private long _bytesFromPhone, _frames, _sessions;

    public PhoneCam(ConfigStore cfg, AdbReverse adb, ILogger<PhoneCam> log)
    {
        _cfg = cfg; _adb = adb; _log = log;
    }

    /// <summary>For GET /api/phone-cam.</summary>
    public object Snapshot()
    {
        var c = _cfg.Get().PhoneCam;
        return new
        {
            state = _state, problem = _problem, c.Enabled, c.Size, c.Fps, c.Orientation, c.Facing, c.Backend, softcam = File.Exists(Softcam.DllPath), host = File.Exists(WindowsCamSink.HostPath),
            ffmpeg = FindFfmpeg(), sessions = Interlocked.Read(ref _sessions), bytesFromPhone = Interlocked.Read(ref _bytesFromPhone),
            frames = Interlocked.Read(ref _frames), lastFfmpeg = _lastFfmpeg, lastError = _lastError,
        };
    }

    private void SetState(string state, string? problem = null)
    {
        if (_state != state || _problem != problem)
        {
            if (problem is not null && problem != _problem) _log.LogWarning("phone cam: {State} ({Problem})", state, problem);
            else if (_state != state) _log.LogInformation("phone cam: {State}", state);
        }
        _state = state; _problem = problem;
    }

    // ------------------------------------------------------------ settings helpers
    /// <summary>"1920x1080": both numbers multiples of 4 (softcam's rule), 64 to 4096.</summary>
    public static bool TryParseSize(string? value, out int width, out int height)
    {
        width = height = 0;
        var parts = (value ?? "").Split('x');
        return parts.Length == 2 && int.TryParse(parts[0], out width) && int.TryParse(parts[1], out height)
            && width is >= 64 and <= 4096 && height is >= 64 and <= 4096 && width % 4 == 0 && height % 4 == 0;
    }

    /// <summary>The frame size apps see: the camera size, turned a quarter for 90 and 270.</summary>
    internal static (int Width, int Height) OutputSize(PhoneCamConfig c)
    {
        TryParseSize(c.Size, out var w, out var h);
        return c.Orientation.EndsWith("90", StringComparison.Ordinal) || c.Orientation.EndsWith("270", StringComparison.Ordinal) ? (h, w) : (w, h);
    }

    /// <summary>The adb shell line that starts the server with the camera as its video source (values checked in Config).</summary>
    internal static string ServerCommand(int scid, PhoneCamConfig c) =>
        $"CLASSPATH={ScrcpyAudio.RemotePath} app_process / com.genymobile.scrcpy.Server {ScrcpyAudio.Version} scid={scid:x8} log_level=info"
        + " video=true audio=false control=false video_source=camera video_codec=h264"
        + $" camera_facing={c.Facing} camera_size={c.Size} camera_fps={c.Fps} video_bit_rate={c.BitRate}"
        + $" capture_orientation={c.Orientation} tunnel_forward=true"
        + " send_device_meta=false send_frame_meta=false send_stream_meta=false cleanup=false power_on=false";

    /// <summary>
    /// Low delay without "-fflags nobuffer": with it ffmpeg reads a live H.264 pipe but never outputs a frame (checked
    /// with a paced stream). Timestamps are passed through: the phone sets the pace.
    /// </summary>
    internal static string[] FfmpegArgs(int width, int height, string pixelFormat = "bgr24", bool fit = false) =>
    [
        "-hide_banner", "-loglevel", "error",
        "-flags", "low_delay", "-probesize", "32", "-analyzeduration", "0",
        "-f", "h264", "-i", "pipe:0",
        // fit: a fixed-size camera (Windows) shows a portrait picture whole, with bars at the sides
        "-vf", fit ? $"scale={width}:{height}:force_original_aspect_ratio=decrease,pad={width}:{height}:(ow-iw)/2:(oh-ih)/2" : $"scale={width}:{height}",
        "-fps_mode", "passthrough", "-pix_fmt", pixelFormat, "-f", "rawvideo", "pipe:1",
    ];

    // ------------------------------------------------------------ the loop
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return;
        ICamSink? sink = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var c = _cfg.Get().PhoneCam;
                if (!c.Enabled)
                {
                    sink?.Dispose(); sink = null;
                    SetState("off");
                    await Delay(2000, ct);
                    continue;
                }
                var want = SinkKey(c);
                if (sink is not null && sink.Key != want) { sink.Dispose(); sink = null; }
                if (sink is null)
                {
                    try { sink = UseSoftcam(c) ? SoftcamSink.Open(OutputSize(c)) : new WindowsCamSink(_log); }
                    catch (Exception ex) { SetState("no-camera", ex.Message); await Delay(10_000, ct); continue; }
                }
                if (sink.Problem is { } problem) { SetState("no-camera", problem); await Delay(3000, ct); continue; }

                if (!sink.Watched) { SetState("idle"); await Delay(300, ct); continue; }

                var serial = _adb.DeviceList.FirstOrDefault();
                var adb = AdbReverse.FindAdb(_cfg.Get().AdbPath);
                var ffmpeg = FindFfmpeg();
                if (serial is null || adb is null || ffmpeg is null)
                {
                    SetState("waiting", serial is null ? "no phone on USB" : adb is null ? "adb not found" : "ffmpeg not found (winget install Gyan.FFmpeg)");
                    await Delay(2000, ct);
                    continue;
                }

                try { await RunSession(adb, ffmpeg, serial, c, sink, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    _lastError = $"{DateTime.Now:HH:mm:ss} {ex.Message}";
                    SetState("error", ex.Message);
                    await Delay(3000, ct);
                }
            }
        }
        finally
        {
            sink?.Dispose();
        }
    }

    /// <summary>What the sink depends on: a change makes a new one.</summary>
    internal static string SinkKey(PhoneCamConfig c) => UseSoftcam(c) ? $"softcam {c.Size} {c.Orientation}" : "windows";

    /// <summary>The DirectShow camera when asked for, or when this build came without the Windows 11 one.</summary>
    internal static bool UseSoftcam(PhoneCamConfig c) =>
        c.Backend == "softcam" || (OperatingSystem.IsWindows() && !File.Exists(WindowsCamSink.HostPath) && File.Exists(Softcam.DllPath));

    private string? FindFfmpeg()
    {
        if (CameraFeeds.FindFfmpeg(_cfg.Get().Cameras.Ffmpeg) is { } found) return found;
        // winget puts its link here; an agent started before the install does not have it in PATH yet
        var links = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Links", "ffmpeg.exe");
        return File.Exists(links) ? links : null;
    }

    /// <summary>One camera run: server, tunnel, ffmpeg, frames, until no app has watched for a while or something ends.</summary>
    private async Task RunSession(string adb, string ffmpegPath, string serial, PhoneCamConfig c, ICamSink sink, CancellationToken ct)
    {
        var (width, height) = sink.Size;
        SetState("connecting");
        Interlocked.Increment(ref _sessions);
        _lastFfmpeg = null;
        await EnsureServer(adb, serial, ct);

        var scid = RandomNumberGenerator.GetInt32(0, int.MaxValue);
        var port = UsbLink.FreeLoopbackPort();
        await AdbReverse.Adb(adb, $"-s {serial} forward tcp:{port} localabstract:{ScrcpyAudio.SocketName(scid)}", ct);
        Process? server = null, ffmpeg = null;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            server = StartServer(adb, serial, scid, c);
            using var socket = await Connect(port, server, stop.Token);
            using var video = new NetworkStream(socket, ownsSocket: false);

            var psi = new ProcessStartInfo(ffmpegPath)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
                RedirectStandardError = true, WorkingDirectory = AppPaths.NeutralCwd,
            };
            foreach (var a in FfmpegArgs(width, height, sink.PixelFormat, sink.Fit)) psi.ArgumentList.Add(a);
            ffmpeg = Process.Start(psi) ?? throw new IOException("could not start ffmpeg");
            if (OperatingSystem.IsWindows()) JobObject.Track(ffmpeg);
            ffmpeg.ErrorDataReceived += (_, e) =>
            {
                if (string.IsNullOrWhiteSpace(e.Data)) return;
                _lastFfmpeg = e.Data.Trim();
                _log.LogWarning("phone cam ffmpeg: {Line}", _lastFfmpeg);
            };
            ffmpeg.BeginErrorReadLine();

            // phone -> ffmpeg; when either side ends, the frame loop below ends too
            var pump = Task.Run(async () =>
            {
                var buffer = new byte[64 * 1024];
                var input = ffmpeg.StandardInput.BaseStream;
                try
                {
                    int n;
                    while ((n = await video.ReadAsync(buffer, stop.Token)) > 0)
                    {
                        await input.WriteAsync(buffer.AsMemory(0, n), stop.Token);
                        await input.FlushAsync(stop.Token);
                        Interlocked.Add(ref _bytesFromPhone, n);
                    }
                }
                catch { }
                finally { try { ffmpeg.StandardInput.Close(); } catch { } }
            }, CancellationToken.None);

            var frame = new byte[sink.FrameBytes];
            var output = ffmpeg.StandardOutput.BaseStream;
            var watchedAt = Environment.TickCount64;
            var checkedAt = 0L;
            var frames = 0L;
            while (!stop.IsCancellationRequested)
            {
                if (!await ReadExactly(output, frame, stop.Token))
                {
                    throw new IOException(_lastFfmpeg is { } why ? "ffmpeg stopped: " + why : "the video from the phone ended");
                }
                sink.Write(frame);
                Interlocked.Increment(ref _frames);
                if (++frames == 1) SetState("live");

                var now = Environment.TickCount64;
                if (now - checkedAt >= 1000)
                {
                    checkedAt = now;
                    var cur = _cfg.Get().PhoneCam;
                    if (!cur.Enabled || SinkKey(cur) != sink.Key || cur.Size != c.Size || cur.Fps != c.Fps || cur.Orientation != c.Orientation || cur.Facing != c.Facing
                        || cur.BitRate != c.BitRate || _adb.DeviceList.FirstOrDefault() != serial) break;
                    if (sink.Watched) watchedAt = now;
                    else if (now - watchedAt >= cur.IdleStopMs) { _log.LogInformation("phone cam: no app is watching; camera off"); break; }
                }
            }
            stop.Cancel();
            await Task.WhenAny(pump, Task.Delay(2000, CancellationToken.None));
        }
        finally
        {
            stop.Cancel();
            if (ffmpeg is not null)
            {
                try { if (!ffmpeg.HasExited) ffmpeg.Kill(); } catch { }
                ffmpeg.Dispose();
            }
            if (server is not null)
            {
                // as in PhoneMic: the local adb shell is never killed; the phone's server ends when its socket closes,
                // and one that still runs is ended on the phone
                if (!await Exited(server, 1500))
                {
                    try { await AdbReverse.Adb(adb, $"-s {serial} shell pkill -f '[s]cid={scid:x8}'", CancellationToken.None, anyExit: true); } catch { }
                    await Exited(server, 3000);
                }
                server.Dispose();
            }
            try { await AdbReverse.Adb(adb, $"-s {serial} forward --remove tcp:{port}", CancellationToken.None, anyExit: true); } catch { }
            sink.Blank();
            if (_state is "live" or "connecting") SetState("idle");
        }
    }

    private Process StartServer(string adb, string serial, int scid, PhoneCamConfig c)
    {
        var psi = new ProcessStartInfo(adb)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = AppPaths.NeutralCwd,
        };
        foreach (var a in new[] { "-s", serial, "shell", ServerCommand(scid, c) }) psi.ArgumentList.Add(a);
        var p = Process.Start(psi) ?? throw new IOException("could not start adb");
        void Log(string? line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            if (line.Contains("ERROR", StringComparison.Ordinal) || line.Contains("Exception", StringComparison.Ordinal))
                _log.LogWarning("phone cam server: {Line}", line.Trim());
            else _log.LogDebug("phone cam server: {Line}", line.Trim());
        }
        p.OutputDataReceived += (_, e) => Log(e.Data);
        p.ErrorDataReceived += (_, e) => Log(e.Data);
        p.BeginOutputReadLine(); p.BeginErrorReadLine();
        return p;
    }

    /// <summary>The scrcpy-server 5.0.1 on the phone (the jar the phone mic uses); downloaded from GitHub once if missing.</summary>
    private async Task EnsureServer(string adb, string serial, CancellationToken ct)
    {
        if (_pushed.Contains(serial)) return;
        var mic = _cfg.Get().PhoneMic;
        var local = new[] { mic.ServerPath, PhoneDeviceSetup.ManagedServerPath(_cfg), Path.Combine(AppContext.BaseDirectory, "scrcpy-server") }
            .FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p) && PhoneMic.IsOfficialServer(p));
        if (local is null)
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(1) };
            var bytes = await http.GetByteArrayAsync(PhoneDeviceSetup.ServerUrl, ct);
            if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != ScrcpyAudio.ServerSha256)
                throw new InvalidDataException("the downloaded scrcpy-server is not the official 5.0.1");
            local = PhoneDeviceSetup.ManagedServerPath(_cfg);
            await File.WriteAllBytesAsync(local + ".part", bytes, ct);
            File.Move(local + ".part", local, overwrite: true);
            _log.LogInformation("phone cam: scrcpy-server 5.0.1 downloaded");
        }
        var remote = await AdbReverse.Adb(adb, $"-s {serial} shell sha256sum {ScrcpyAudio.RemotePath}", ct, anyExit: true);
        if (!remote.StartsWith(ScrcpyAudio.ServerSha256, StringComparison.OrdinalIgnoreCase))
        {
            var psi = new ProcessStartInfo(adb);
            foreach (var a in new[] { "-s", serial, "push", local, ScrcpyAudio.RemotePath }) psi.ArgumentList.Add(a);
            var r = await ToolProcess.RunAsync(psi, TimeSpan.FromSeconds(30), ct);
            if (r.ExitCode != 0) throw new IOException("could not copy scrcpy-server to the phone");
            _log.LogInformation("phone cam: scrcpy-server copied to {Device}", serial);
        }
        _pushed.Add(serial);
    }

    /// <summary>As in PhoneMic: adb accepts a forward at once, so a connection counts only once the dummy byte arrives.</summary>
    private static async Task<Socket> Connect(int port, Process server, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + 10_000;
        var one = new byte[1];
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (server.HasExited) throw new IOException("the phone's camera server exited before accepting (is the camera in use?)");
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, port), ct);
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                wait.CancelAfter(1500);
                if (await socket.ReceiveAsync(one, SocketFlags.None, wait.Token) == 1) return socket;
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException && !ct.IsCancellationRequested) { }
            socket.Dispose();
            if (Environment.TickCount64 > deadline) throw new IOException("the phone's camera server did not answer");
            await Task.Delay(100, ct);
        }
    }

    /// <summary>Reads exactly the buffer; false on a clean end before the first byte.</summary>
    private async Task<bool> ReadExactly(Stream stream, Memory<byte> buffer, CancellationToken ct)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(ReadTimeoutMs);
            int n;
            try { n = await stream.ReadAsync(buffer[read..], wait.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new IOException("no picture for 5 s" + (_lastFfmpeg is { } why ? " (ffmpeg: " + why + ")" : ""));
            }
            if (n == 0)
            {
                if (read == 0) return false;
                throw new IOException("the stream ended mid-frame");
            }
            read += n;
        }
        return true;
    }

    private static async Task<bool> Exited(Process p, int ms)
    {
        try
        {
            using var wait = new CancellationTokenSource(ms);
            await p.WaitForExitAsync(wait.Token);
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (InvalidOperationException) { return true; }
    }

    private static async Task Delay(int ms, CancellationToken ct)
    {
        try { await Task.Delay(ms, ct); } catch (OperationCanceledException) { }
    }
}

/// <summary>
/// The Softcam sender API (https://github.com/tshino/softcam, MIT), built by this fork's workflow as softcam.dll with the
/// name "PhoneBox Camera". Frames are 24-bit BGR, top row first, width × height × 3 bytes.
/// </summary>
internal static class Softcam
{
    private const string Dll = "softcam.dll";
    public static string DllPath => Path.Combine(AppContext.BaseDirectory, Dll);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr scCreateCamera(int width, int height, float framerate);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void scDeleteCamera(IntPtr camera);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void scSendFrame(IntPtr camera, byte[] imageBits);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool scIsConnected(IntPtr camera);

    /// <summary>Framerate 0: every frame goes out at once (the phone sets the pace).</summary>
    public static IntPtr Create(int width, int height) => scCreateCamera(width, height, 0f);
    public static void Delete(IntPtr camera) => scDeleteCamera(camera);
    public static void Send(IntPtr camera, byte[] frame) => scSendFrame(camera, frame);
    public static bool IsConnected(IntPtr camera) => scIsConnected(camera);
}

/// <summary>Where the camera frames go: a virtual camera apps can open.</summary>
internal interface ICamSink : IDisposable
{
    string Key { get; }
    (int Width, int Height) Size { get; }
    /// <summary>ffmpeg's -pix_fmt for the frames <see cref="Write"/> takes.</summary>
    string PixelFormat { get; }
    int FrameBytes { get; }
    /// <summary>Scale keeping the picture's shape (bars) instead of stretching it to <see cref="Size"/>.</summary>
    bool Fit { get; }
    /// <summary>An app is reading the camera now.</summary>
    bool Watched { get; }
    /// <summary>Why the camera is not available, or null.</summary>
    string? Problem { get; }
    void Write(byte[] frame);
    /// <summary>Black, while no picture comes.</summary>
    void Blank();
}

/// <summary>The DirectShow camera (softcam.dll): seen by OBS, Zoom, browsers; not by Store apps such as WhatsApp.</summary>
internal sealed class SoftcamSink : ICamSink
{
    private IntPtr _camera;
    private readonly byte[] _black;

    private SoftcamSink(IntPtr camera, (int, int) size)
    {
        _camera = camera; Size = size; _black = new byte[FrameBytes];
        Softcam.Send(_camera, _black);
    }

    public static SoftcamSink Open((int Width, int Height) size)
    {
        if (!File.Exists(Softcam.DllPath)) throw new FileNotFoundException("softcam.dll is not next to PhoneBoxAgent.exe");
        var camera = Softcam.Create(size.Width, size.Height);
        // another sender holds the camera (an agent that is still closing): it goes away with its process
        if (camera == IntPtr.Zero) throw new IOException("another program is sending to the virtual camera");
        return new SoftcamSink(camera, size);
    }

    public string Key => $"softcam {Size.Width}x{Size.Height}";
    public (int Width, int Height) Size { get; }
    public string PixelFormat => "bgr24";
    public int FrameBytes => Size.Width * Size.Height * 3;
    public bool Fit => false;
    public bool Watched => _camera != IntPtr.Zero && Softcam.IsConnected(_camera);
    public string? Problem => null;
    public void Write(byte[] frame) => Softcam.Send(_camera, frame);
    public void Blank() => Softcam.Send(_camera, _black);

    public void Dispose()
    {
        if (_camera != IntPtr.Zero) Softcam.Delete(_camera);
        _camera = IntPtr.Zero;
    }
}

/// <summary>
/// The Windows 11 camera (Media Foundation): seen by every app, Store apps such as WhatsApp and Camera included.
/// PhoneBoxCamHost.exe keeps it registered while the agent runs; its media source (PhoneBoxCamSource.dll, registered in
/// Program Files by phonecam-install.ps1) runs in Windows' Frame Server and reads the frames this sink writes into the
/// shared memory "Global\PhoneBoxCamFrames" (layout in phonecam/vcam/VCamSampleSource/MediaStream.cpp).
/// </summary>
internal sealed class WindowsCamSink : ICamSink
{
    public const int Width = 1920, Height = 1080;
    private const int HeaderBytes = 64;
    private const int OffsetSequence = 16, OffsetReaderTick = 24, OffsetWriterTick = 32;
    private const string MapName = @"Global\PhoneBoxCamFrames";
    public static string HostPath => Path.Combine(AppContext.BaseDirectory, "PhoneBoxCamHost.exe");

    private readonly ILogger _log;
    private Process? _host;
    private long _hostRetryAt;
    private string? _problem;
    private System.IO.MemoryMappedFiles.MemoryMappedFile? _map;
    private System.IO.MemoryMappedFiles.MemoryMappedViewAccessor? _view;
    private IntPtr _base;
    private long _sequence;
    private long _mapTriedAt;
    private readonly byte[] _black;

    public WindowsCamSink(ILogger log)
    {
        _log = log;
        _black = new byte[FrameBytes];
        Array.Fill(_black, (byte)16, 0, Width * Height);          // Y: black
        Array.Fill(_black, (byte)128, Width * Height, Width * Height / 2); // UV: no colour
    }

    public string Key => "windows";
    public (int Width, int Height) Size => (Width, Height);
    public string PixelFormat => "nv12";
    public int FrameBytes => Width * Height * 3 / 2;
    public bool Fit => true;

    public string? Problem
    {
        get { EnsureHost(); return _problem; }
    }

    public bool Watched
    {
        get
        {
            EnsureHost();
            if (!EnsureMap()) return false;
            var reader = Marshal.ReadInt64(_base + OffsetReaderTick);
            return reader != 0 && Environment.TickCount64 - reader < 1500;
        }
    }

    public void Write(byte[] frame)
    {
        if (!EnsureMap()) return;
        // odd while writing: the source copies again or keeps what it has (see MediaStream.cpp)
        Marshal.WriteInt64(_base + OffsetSequence, ++_sequence * 2 - 1);
        Marshal.Copy(frame, 0, _base + HeaderBytes, Math.Min(frame.Length, FrameBytes));
        Marshal.WriteInt64(_base + OffsetWriterTick, Environment.TickCount64);
        Marshal.WriteInt64(_base + OffsetSequence, _sequence * 2);
    }

    public void Blank() => Write(_black);

    /// <summary>The mapping exists once an app has opened the camera (the source creates it in the Frame Server).</summary>
    private bool EnsureMap()
    {
        if (_view is not null) return true;
        if (!OperatingSystem.IsWindows()) return false;
        var now = Environment.TickCount64;
        if (now - _mapTriedAt < 250) return false;
        _mapTriedAt = now;
        try
        {
            _map = System.IO.MemoryMappedFiles.MemoryMappedFile.OpenExisting(MapName, System.IO.MemoryMappedFiles.MemoryMappedFileRights.ReadWrite);
            _view = _map.CreateViewAccessor(0, HeaderBytes + FrameBytes);
            _base = _view.SafeMemoryMappedViewHandle.DangerousGetHandle() + (nint)_view.PointerOffset;
            _sequence = Marshal.ReadInt64(_base + OffsetSequence) / 2 + 1;
            _log.LogInformation("phone cam: connected to the Windows camera's frame memory");
            return true;
        }
        catch (FileNotFoundException) { return false; } // no app has opened the camera since Windows started
        catch (Exception ex)
        {
            _problem = "cannot open the camera's frame memory: " + ex.Message;
            _view?.Dispose(); _view = null; _map?.Dispose(); _map = null;
            return false;
        }
    }

    /// <summary>Keeps PhoneBoxCamHost.exe running (it registers the camera with Windows while it runs).</summary>
    private void EnsureHost()
    {
        if (_host is { HasExited: false }) return;
        if (_host is not null)
        {
            var code = _host.ExitCode;
            _host.Dispose(); _host = null;
            _problem = code == unchecked((int)0x80040154)
                ? "the camera source is not registered (run phonecam-install.ps1 again)"
                : $"the camera host stopped (0x{code:x8})";
            _log.LogWarning("phone cam: {Problem}", _problem);
            _hostRetryAt = Environment.TickCount64 + 15_000;
        }
        if (Environment.TickCount64 < _hostRetryAt) return;
        if (!File.Exists(HostPath)) { _problem = "PhoneBoxCamHost.exe is not next to PhoneBoxAgent.exe"; _hostRetryAt = Environment.TickCount64 + 15_000; return; }
        try
        {
            var psi = new ProcessStartInfo(HostPath, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture))
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = AppContext.BaseDirectory,
            };
            _host = Process.Start(psi);
            if (_host is not null && OperatingSystem.IsWindows()) JobObject.Track(_host);
            _problem = null;
            _log.LogInformation("phone cam: Windows camera host started");
        }
        catch (Exception ex)
        {
            _problem = "cannot start PhoneBoxCamHost.exe: " + ex.Message;
            _hostRetryAt = Environment.TickCount64 + 15_000;
        }
    }

    public void Dispose()
    {
        if (_host is { HasExited: false }) { try { _host.Kill(); } catch { } }
        _host?.Dispose(); _host = null;
        _view?.Dispose(); _view = null;
        _map?.Dispose(); _map = null;
    }
}
