using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;

namespace InstantTeleprompter;

internal enum ScreenMode { Free, Fill, Full }

internal sealed class PrompterWindow : Window
{
    private readonly WindowChrome chrome = new()
    {
        CaptionHeight = 0,
        CornerRadius = new CornerRadius(0),
        GlassFrameThickness = new Thickness(0),
        ResizeBorderThickness = new Thickness(7),
        UseAeroCaptionButtons = false,
    };
    private Point pressPoint;
    private bool pressed;
    private bool dragged;
    private Placement? freePlacement;
    private HwndSource? source;

    public ReaderSurface Surface { get; } = new(editing: false);
    public VideoStage Stage { get; }
    public nint Hwnd => Handle;
    public bool DesktopOverlay { get; }
    public ScreenMode Mode { get; private set; }
    public event Action? Toggle;
    public event Action? PlacementChanged;

    public PrompterWindow(Placement? placement, bool desktopOverlay)
    {
        Title = "即时提词 · 提词窗口";
        Width = 680;
        Height = 540;
        MinWidth = 160;
        MinHeight = 100;
        WindowStyle = WindowStyle.None;
        DesktopOverlay = desktopOverlay;
        AllowsTransparency = desktopOverlay;
        ResizeMode = ResizeMode.CanResize;
        Background = desktopOverlay ? Brushes.Transparent : Brushes.Black;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Stage = new VideoStage(Surface);
        Content = Stage;
        WindowChrome.SetWindowChrome(this, chrome);
        SourceInitialized += (_, _) =>
        {
            source = (HwndSource)PresentationSource.FromVisual(this);
            source.AddHook(WindowMessage);
            if (placement != null) SetVisiblePlacement(placement);
        };
        Closed += (_, _) =>
        {
            source?.RemoveHook(WindowMessage);
            source = null;
        };
        LocationChanged += (_, _) => PlacementChanged?.Invoke();
        SizeChanged += (_, _) => PlacementChanged?.Invoke();
        PreviewMouseLeftButtonDown += (_, e) =>
        {
            pressPoint = e.GetPosition(this);
            pressed = true;
            dragged = false;
        };
        PreviewMouseMove += (_, e) =>
        {
            if (!pressed || dragged || e.LeftButton != MouseButtonState.Pressed) return;
            Point p = e.GetPosition(this);
            if (Math.Abs(p.X - pressPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(p.Y - pressPoint.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            dragged = true;
            if (Mode == ScreenMode.Free)
            {
                try { DragMove(); }
                catch (InvalidOperationException) { }
                pressed = false;
            }
        };
        PreviewMouseLeftButtonUp += (_, _) =>
        {
            if (pressed && !dragged) Toggle?.Invoke();
            pressed = false;
        };
    }

    private IntPtr Handle => new WindowInteropHelper(this).Handle;

    public Placement? Geometry()
    {
        if (Mode != ScreenMode.Free) return freePlacement;
        return Handle != IntPtr.Zero && Native.GetWindowRect(Handle, out var rectangle) ? rectangle.Position : null;
    }

    public void SetMode(ScreenMode mode)
    {
        if (Mode == mode || Handle == IntPtr.Zero) return;
        if (Mode == ScreenMode.Free) freePlacement = Geometry();
        Mode = mode;
        Topmost = mode == ScreenMode.Full;
        chrome.ResizeBorderThickness = mode == ScreenMode.Free ? new Thickness(7) : new Thickness(0);
        if (mode == ScreenMode.Free)
        {
            if (freePlacement != null) SetVisiblePlacement(freePlacement);
        }
        else
        {
            var screen = Native.MonitorBounds(Handle);
            Native.Apply(Handle, (mode == ScreenMode.Full ? screen.Monitor : screen.Work).Position);
        }
    }

    private void SetVisiblePlacement(Placement placement)
    {
        if (!double.IsFinite(placement.Left) || !double.IsFinite(placement.Top) ||
            !double.IsFinite(placement.Width) || !double.IsFinite(placement.Height) ||
            Math.Abs(placement.Left) > 100000 || Math.Abs(placement.Top) > 100000) return;
        Native.Rect work = Native.MonitorBounds(placement).Work;
        if (work.Right <= work.Left || work.Bottom <= work.Top) return;
        var width = Math.Clamp(placement.Width, Math.Min(160, work.Right - work.Left), work.Right - work.Left);
        var height = Math.Clamp(placement.Height, Math.Min(100, work.Bottom - work.Top), work.Bottom - work.Top);
        Native.Apply(Handle, new Placement(Math.Clamp(placement.Left, work.Left, work.Right - width),
                                           Math.Clamp(placement.Top, work.Top, work.Bottom - height), width, height));
    }

    private IntPtr WindowMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == 0x007E)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!IsVisible) return;
                if (Mode == ScreenMode.Free && Geometry() is { } rectangle) SetVisiblePlacement(rectangle);
                else
                {
                    var screen = Native.MonitorBounds(Handle);
                    Native.Apply(Handle, (Mode == ScreenMode.Full ? screen.Monitor : screen.Work).Position);
                }
            }));
        }
        return IntPtr.Zero;
    }

    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        internal struct Rect
        {
            public int Left, Top, Right, Bottom;
            public readonly Placement Position => new(Left, Top, Right - Left, Bottom - Top);
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct Info
        {
            public uint Size;
            public Rect Monitor, Work;
            public uint Flags;
        }

        [DllImport("user32.dll")] internal static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromRect(ref Rect rect, uint flags);
        [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(IntPtr monitor, ref Info info);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

        internal static Info MonitorBounds(IntPtr handle) => ReadMonitor(MonitorFromWindow(handle, 2));

        internal static Info MonitorBounds(Placement p)
        {
            var rect = new Rect { Left = (int)p.Left, Top = (int)p.Top, Right = (int)(p.Left + p.Width), Bottom = (int)(p.Top + p.Height) };
            return ReadMonitor(MonitorFromRect(ref rect, 2));
        }

        private static Info ReadMonitor(IntPtr handle)
        {
            var result = new Info { Size = (uint)Marshal.SizeOf<Info>() };
            GetMonitorInfo(handle, ref result);
            return result;
        }

        internal static void Apply(IntPtr handle, Placement geometry) =>
            SetWindowPos(handle, IntPtr.Zero, (int)geometry.Left, (int)geometry.Top,
                (int)geometry.Width, (int)geometry.Height, 0x0014);
    }
}
