using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;

using Windows.Storage.Streams;

namespace InstantTeleprompter;

internal enum VideoKind { Camera, Window, Display }
internal sealed record VideoTarget(string Name, VideoKind Kind, nint Handle = 0, string? Camera = null);
internal sealed record VideoPicture(BitmapSource Bitmap, int Width, int Height);

internal sealed class VideoInput : IDisposable
{
    private readonly SemaphoreSlim capture = new(1);
    private CancellationTokenSource? active;
    private VideoPicture? latest;
    private int generation;

    public static async Task<VideoTarget[]> List(VideoKind kind)
    {
        if (kind == VideoKind.Camera)
        {
            var groups = await MediaFrameSourceGroup.FindAllAsync();
            return groups.Where(x => x.SourceInfos.Any(info => info.SourceKind == MediaFrameSourceKind.Color))
                .Select(x => new VideoTarget(x.DisplayName, kind, Camera: x.Id)).ToArray();
        }

        List<VideoTarget> list = [];
        if (kind == VideoKind.Window)
        {
            Native.EnumWindows((handle, _) =>
            {
                if (!Native.IsWindowVisible(handle) || Native.IsIconic(handle)) return true;
                Native.GetWindowThreadProcessId(handle, out uint pid);
                if (pid == Environment.ProcessId) return true;
                var text = new StringBuilder(512);
                if (Native.GetWindowText(handle, text, text.Capacity) > 0)
                    list.Add(new VideoTarget(text.ToString(), kind, handle));
                return true;
            }, 0);
        }
        else
        {
            Native.EnumDisplayMonitors(0, 0, (monitor, _, _, _) =>
            {
                if (Native.Bounds(monitor) is { } rect)
                    list.Add(new VideoTarget($"显示器 {list.Count + 1} · {rect.Width}×{rect.Height}", kind, monitor));
                return true;
            }, 0);
        }
        return [.. list];
    }

    public void Start(VideoTarget target, Action<string> report)
    {
        Stop();
        var id = Volatile.Read(ref generation);
        var dispatcher = Dispatcher.CurrentDispatcher;
        var token = new CancellationTokenSource();
        active = token;
        void Publish(VideoPicture? value)
        {
            if (id == Volatile.Read(ref generation)) Volatile.Write(ref latest, value);
        }
        void Note(string value)
        {
            if (id == Volatile.Read(ref generation)) report(value);
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await capture.WaitAsync(token.Token).ConfigureAwait(false);
                try
                {
                    if (target.Kind == VideoKind.Camera)
                        await dispatcher.InvokeAsync(() => Camera(target, Publish, Note, token.Token)).Task.Unwrap();
                    else await Desktop(target, Publish, Note, token.Token);
                }
                finally { capture.Release(); }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception e) { Publish(null); Note(e.Message); }
            finally { token.Dispose(); }
        });
    }

    public VideoPicture? Read() => Volatile.Read(ref latest);

    public void Stop()
    {
        Interlocked.Increment(ref generation);
        try { active?.Cancel(); }
        catch (ObjectDisposedException) { }
        active = null;
        Volatile.Write(ref latest, null);
    }

    private static async Task Camera(VideoTarget target, Action<VideoPicture?> frame, Action<string> report, CancellationToken token)
    {
        using var camera = new MediaCapture();
        var group = await MediaFrameSourceGroup.FromIdAsync(target.Camera);
        if (group is null) throw new InvalidOperationException("所选摄像头已断开。");
        await camera.InitializeAsync(new MediaCaptureInitializationSettings
        {
            SourceGroup = group, StreamingCaptureMode = StreamingCaptureMode.Video,
            MemoryPreference = MediaCaptureMemoryPreference.Cpu, SharingMode = MediaCaptureSharingMode.SharedReadOnly
        });
        var source = camera.FrameSources.Values.FirstOrDefault(x => x.Info.SourceKind == MediaFrameSourceKind.Color)
            ?? throw new InvalidOperationException("此设备没有可用的视频流。");
        token.ThrowIfCancellationRequested();
        using var reader = await camera.CreateFrameReaderAsync(source, MediaEncodingSubtypes.Bgra8);
        reader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;
        long received = 0, handled = 0;
        var time = System.Diagnostics.Stopwatch.StartNew();
        int reading = 0;
        reader.FrameArrived += (sender, _) =>
        {
            if (token.IsCancellationRequested || Interlocked.Exchange(ref reading, 1) != 0) return;
            try
            {
                using var packet = sender.TryAcquireLatestFrame();
                using var software = packet?.VideoMediaFrame?.SoftwareBitmap;
                if (software is null || time.ElapsedMilliseconds - handled < 26) return;
                handled = time.ElapsedMilliseconds;
                using var pixels = SoftwareBitmap.Convert(software, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore);
                var stride = checked(pixels.PixelWidth * 4);
                var bytes = new byte[checked(stride * pixels.PixelHeight)];
                var buffer = new Windows.Storage.Streams.Buffer((uint)bytes.Length);
                pixels.CopyToBuffer(buffer);
                using var data = DataReader.FromBuffer(buffer);
                data.ReadBytes(bytes);
                Interlocked.Increment(ref received);
                frame(MakePicture(pixels.PixelWidth, pixels.PixelHeight, bytes));
            }
            catch (Exception) when (token.IsCancellationRequested) { }
            catch (Exception e) { report($"视频帧不可用 · {e.Message}"); }
            finally { Volatile.Write(ref reading, 0); }
        };
        var started = await reader.StartAsync();
        if (started != MediaFrameReaderStartStatus.Success) throw new InvalidOperationException($"无法启动摄像头 · {started}");
        try
        {
            while (true)
            {
                await Task.Delay(1000, token);
                long count = Interlocked.Exchange(ref received, 0);
                if (count == 0) frame(null);
                report(count > 0 ? $"{target.Name} · {count} 帧/秒" : "无信号，请检查设备或摄像头权限");
            }
        }
        finally { await reader.StopAsync(); }
    }

    private static async Task Desktop(VideoTarget target, Action<VideoPicture?> frame, Action<string> report, CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(66));
        int count = 0;
        var measure = System.Diagnostics.Stopwatch.StartNew();
        while (await timer.WaitForNextTickAsync(token))
        {
            Native.Rect? rect;
            nint window = 0;
            if (target.Kind == VideoKind.Window)
            {
                window = target.Handle;
                rect = Native.IsWindowVisible(window) && !Native.IsIconic(window) && Native.GetWindowRect(window, out var bounds)
                    ? bounds : null;
            }
            else rect = Native.Bounds(target.Handle);
            var capture = rect is { Width: > 0, Height: > 0 } r ? Native.Grab(r, window) : null;
            frame(capture);
            if (capture != null) count++;
            if (measure.Elapsed.TotalSeconds >= 1)
            {
                report(count == 0 ? "来源不可见或无信号" : $"{capture?.Width}×{capture?.Height} · {count / measure.Elapsed.TotalSeconds:0} 帧/秒");
                measure.Restart(); count = 0;
            }
        }
    }

    private static VideoPicture MakePicture(int width, int height, byte[] bytes)
    {
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, bytes, width * 4);
        bitmap.Freeze();
        return new VideoPicture(bitmap, width, height);
    }

    public void Dispose() => Stop();

    public static bool ExcludeFromDisplayCapture(nint window, bool exclude) =>
        window == 0 || Native.SetWindowDisplayAffinity(window, exclude ? 0x11u : 0);

    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        internal struct Rect
        {
            internal int Left, Top, Right, Bottom;
            internal readonly int Width => Right - Left;
            internal readonly int Height => Bottom - Top;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MonitorInfo { internal uint Size; internal Rect Monitor, Work; internal uint Flags; }

        [StructLayout(LayoutKind.Sequential)]
        private struct BitmapInfo
        {
            internal uint Size;
            internal int Width, Height;
            internal ushort Planes, Bits;
            internal uint Compression, ImageSize;
            internal int XPixelsPerMeter, YPixelsPerMeter;
            internal uint ColorsUsed, ColorsImportant;
        }

        internal delegate bool WindowCallback(nint handle, nint parameter);
        internal delegate bool MonitorCallback(nint monitor, nint hdc, nint rect, nint parameter);
        [DllImport("user32.dll")] internal static extern bool EnumWindows(WindowCallback callback, nint parameter);
        [DllImport("user32.dll")] internal static extern bool EnumDisplayMonitors(nint hdc, nint rect, MonitorCallback callback, nint data);
        [DllImport("user32.dll")] internal static extern bool IsWindowVisible(nint window);
        [DllImport("user32.dll")] internal static extern bool IsIconic(nint window);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern int GetWindowText(nint window, StringBuilder text, int count);
        [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(nint window, out uint pid);
        [DllImport("user32.dll")] internal static extern bool GetWindowRect(nint window, out Rect rect);
        [DllImport("user32.dll")] internal static extern bool SetWindowDisplayAffinity(nint window, uint flags);
        [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
        [DllImport("user32.dll")] private static extern nint GetDC(nint window);
        [DllImport("user32.dll")] private static extern nint GetWindowDC(nint window);
        [DllImport("user32.dll")] private static extern int ReleaseDC(nint window, nint dc);
        [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
        [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint dc, in BitmapInfo info, uint colors, out nint data, nint section, uint offset);
        [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint item);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint item);
        [DllImport("gdi32.dll")] private static extern bool StretchBlt(nint target, int x, int y, int width, int height,
            nint source, int left, int top, int sourceWidth, int sourceHeight, uint operation);

        internal static Rect? Bounds(nint monitor)
        {
            var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
            return GetMonitorInfo(monitor, ref info) ? info.Monitor : null;
        }

        internal static VideoPicture? Grab(Rect rect, nint window)
        {
            double scale = Math.Min(1, Math.Min(1920d / rect.Width, 1080d / rect.Height));
            int width = Math.Max(1, (int)(rect.Width * scale)), height = Math.Max(1, (int)(rect.Height * scale));
            nint screen = window == 0 ? GetDC(0) : GetWindowDC(window);
            if (screen == 0) return null;
            nint memory = 0, dib = 0, previous = 0;
            try
            {
                memory = CreateCompatibleDC(screen);
                if (memory == 0) return null;
                var info = new BitmapInfo { Size = (uint)Marshal.SizeOf<BitmapInfo>(), Width = width, Height = -height, Planes = 1, Bits = 32 };
                dib = CreateDIBSection(memory, info, 0, out nint data, 0, 0);
                if (dib == 0) return null;
                previous = SelectObject(memory, dib);
                if (previous == 0 || previous == -1) return null;
                if (!StretchBlt(memory, 0, 0, width, height, screen, window == 0 ? rect.Left : 0,
                                window == 0 ? rect.Top : 0, rect.Width, rect.Height, 0x00CC0020)) return null;
                var bytes = new byte[checked(width * height * 4)];
                Marshal.Copy(data, bytes, 0, bytes.Length);
                return MakePicture(width, height, bytes);
            }
            finally
            {
                if (previous != 0 && previous != -1) SelectObject(memory, previous);
                if (dib != 0) DeleteObject(dib);
                if (memory != 0) DeleteDC(memory);
                ReleaseDC(window, screen);
            }
        }
    }
}
