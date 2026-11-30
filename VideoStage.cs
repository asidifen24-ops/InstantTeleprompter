using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace InstantTeleprompter;

internal sealed class VideoStage : Grid
{
    private readonly Image picture = new() { Stretch = Stretch.Uniform, IsHitTestVisible = false };
    private readonly VideoGuides guides = new() { IsHitTestVisible = false };
    private readonly TextBlock noSignal = new()
    {
        Text = "无信号", Foreground = Brushes.LightGray, HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false
    };
    private readonly Grid video = new() { Background = Brushes.Black, ClipToBounds = true, IsHitTestVisible = false };
    private readonly Border mask = new() { IsHitTestVisible = false };
    private readonly ReaderSurface text;

    public VideoStage(ReaderSurface text)
    {
        this.text = text;
        ClipToBounds = true;
        video.Children.Add(picture);
        video.Children.Add(noSignal);
        video.Children.Add(guides);
        Children.Add(video);
        Children.Add(mask);
        Children.Add(text);
    }

    public void Frame(VideoPicture? frame)
    {
        picture.Source = frame?.Bitmap;
        noSignal.Visibility = frame == null ? Visibility.Visible : Visibility.Hidden;
        guides.Frame = frame;
        guides.InvalidateVisual();
    }

    public static Size TextSize(Size output, VideoSettings state)
    {
        if (state.Mode != OutputMode.Split) return output;
        double share = Math.Clamp(state.Share, .2, .8);
        return state.Direction < 2 ? new Size(Math.Max(40, output.Width * (1 - share)), output.Height) :
            new Size(output.Width, Math.Max(40, output.Height * (1 - share)));
    }

    public void Apply(VideoSettings state)
    {
        video.Visibility = state.Mode is OutputMode.Text or OutputMode.Desktop ? Visibility.Collapsed : Visibility.Visible;
        text.Visibility = state.Mode == OutputMode.Video ? Visibility.Collapsed : Visibility.Visible;
        ColumnDefinitions.Clear();
        RowDefinitions.Clear();
        SetColumn(video, 0); SetColumn(text, 0);
        SetRow(video, 0); SetRow(text, 0);
        if (state.Mode == OutputMode.Split)
        {
            double share = Math.Clamp(state.Share, .2, .8);
            bool leading = state.Direction is 0 or 2;
            double first = leading ? share : 1 - share;
            if (state.Direction < 2)
            {
                ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(first, GridUnitType.Star) });
                ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1 - first, GridUnitType.Star) });
                SetColumn(video, leading ? 0 : 1);
                SetColumn(text, leading ? 1 : 0);
            }
            else
            {
                RowDefinitions.Add(new RowDefinition { Height = new GridLength(first, GridUnitType.Star) });
                RowDefinitions.Add(new RowDefinition { Height = new GridLength(1 - first, GridUnitType.Star) });
                SetRow(video, leading ? 0 : 1);
                SetRow(text, leading ? 1 : 0);
            }
        }
        bool layered = state.Mode is OutputMode.Overlay or OutputMode.Desktop;
        mask.Visibility = layered ? Visibility.Visible : Visibility.Collapsed;
        var opacity = state.Mode == OutputMode.Desktop ? state.DesktopMask : state.Mask;
        mask.Background = new SolidColorBrush(Color.FromArgb((byte)Math.Clamp((int)(255 * opacity), 0, 255), 0, 0, 0));
        if (layered) text.Background = Brushes.Transparent;
        text.Opacity = layered ? state.TextOpacity : 1;
        picture.Stretch = state.Fit switch { 1 => Stretch.UniformToFill, 2 => Stretch.None, _ => Stretch.Uniform };
        picture.LayoutTransform = new RotateTransform(state.Rotation * 90);
        picture.RenderTransformOrigin = new Point(.5, .5);
        picture.RenderTransform = new ScaleTransform(state.MirrorX ? -1 : 1, state.MirrorY ? -1 : 1);
        guides.Settings = state;
        guides.InvalidateVisual();
    }

    private sealed class VideoGuides : FrameworkElement
    {
        public VideoSettings? Settings { get; set; }
        public VideoPicture? Frame { get; set; }

        protected override void OnRender(DrawingContext dc)
        {
            if (Settings is not { } settings || Frame is not { } frame ||
                ActualWidth < 1 || ActualHeight < 1) return;
            double width = frame.Width, height = frame.Height;
            if (settings.Rotation % 2 != 0) (width, height) = (height, width);
            double scale = settings.Fit switch
            {
                1 => Math.Max(ActualWidth / width, ActualHeight / height),
                2 => 1,
                _ => Math.Min(ActualWidth / width, ActualHeight / height)
            };
            width = Math.Min(ActualWidth, width * scale); height = Math.Min(ActualHeight, height * scale);
            var area = new Rect((ActualWidth - width) / 2, (ActualHeight - height) / 2, width, height);
            var pen = new Pen(new SolidColorBrush(Color.FromArgb(180, 255, 255, 255)), 1);
            dc.PushClip(new RectangleGeometry(area));
            if (settings.Grid)
            {
                for (int i = 1; i <= 2; i++)
                {
                    double x = area.Left + width * i / 3.0, y = area.Top + height * i / 3.0;
                    dc.DrawLine(pen, new Point(x, area.Top), new Point(x, area.Bottom));
                    dc.DrawLine(pen, new Point(area.Left, y), new Point(area.Right, y));
                }
            }
            if (settings.Cross)
            {
                double x = area.Left + width / 2, y = area.Top + height / 2, arm = Math.Min(width, height) / 13;
                dc.DrawLine(pen, new Point(x - arm, y), new Point(x + arm, y));
                dc.DrawLine(pen, new Point(x, y - arm), new Point(x, y + arm));
            }
            if (settings.SafeFrame > 0)
            {
                double ratio = new[] { 1d, 16d / 9, 9d / 16, 4d / 3, 1d, 2.35 }[settings.SafeFrame];
                double ww = Math.Min(width * .9, height * .9 * ratio), hh = ww / ratio;
                dc.DrawRectangle(null, pen, new Rect(area.Left + (width - ww) / 2, area.Top + (height - hh) / 2, ww, hh));
            }
            dc.Pop();
        }
    }
}
