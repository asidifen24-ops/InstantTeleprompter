using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace InstantTeleprompter;

internal sealed partial class MainWindow : Window
{
    private static readonly Brush PanelBrush = ReaderSurface.Brush("#F1F4F8", Colors.WhiteSmoke);
    private static readonly Brush Ink = ReaderSurface.Brush("#182438", Colors.Black);
    private static readonly Brush SecondaryInk = ReaderSurface.Brush("#54667E", Colors.DimGray);
    private static readonly Brush Accent = ReaderSurface.Brush("#235FCF", Colors.RoyalBlue);

    private readonly Session session;
    private readonly ReaderSurface editor = new(editing: true);
    private readonly TextBlock status = new() { Foreground = SecondaryInk };
    private readonly TextBlock wordCount = new() { Foreground = SecondaryInk };
    private readonly DispatcherTimer saveTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private readonly DispatcherTimer playbackTimer = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly Button openPrompt;
    private readonly Button play;
    private readonly Button full;
    private readonly Button fill;
    private Slider? fontSlider;
    private TextBox? foregroundBox;
    private TextBox? backgroundBox;
    private PrompterWindow? prompter;
    private Size geometry;
    private double logicalY;
    private double startY;
    private double endY;
    private TimeSpan lastTick;
    private bool layoutPending;
    private bool dirty;
    private bool replacingPrompter;

    private Appearance Settings => session.Data.Appearance;

    public MainWindow(Session session)
    {
        this.session = session;
        models = new SpeechModels(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                             "InstantTeleprompter", "SpeechModels"));
        Title = "即时提词";
        Width = 1100;
        Height = 735;
        MinWidth = 855;
        MinHeight = 495;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = PanelBrush;
        Foreground = Ink;
        geometry = new Size(680, 540);

        openPrompt = MakeButton("打开提词窗口", ToggleWindow, primary: true);
        play = MakeButton("开始", TogglePlay, primary: true);
        fill = MakeButton("铺满屏幕", () =>
        {
            if (prompter != null) prompter.SetMode(prompter.Mode == ScreenMode.Fill ? ScreenMode.Free : ScreenMode.Fill);
            RefreshLabels();
        });
        full = MakeButton("全屏", ToggleFull);
        Content = BuildLayout();

        editor.SetText(session.Data.Text);
        editor.TextCommitted += UpdateText;
        editor.Navigate += Locate;
        editor.PreviewMouseWheel += Wheel;
        editor.Apply(geometry, Settings);
        Loaded += (_, _) => Reflow();
        PreviewKeyDown += (_, e) => Keys(e, inPrompter: false);
        Closing += (_, e) =>
        {
            if (dirty && !session.Save() &&
                MessageBox.Show(this, "文稿未能写入磁盘。仍要退出吗？", Title,
                    MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
            saveTimer.Stop();
            playbackTimer.Stop();
            speech.Dispose();
            video.Dispose();
            modelDownload?.Cancel();
            prompter?.Close();
        };
        saveTimer.Tick += (_, _) =>
        {
            saveTimer.Stop();
            if (dirty) dirty = !session.Save();
            RefreshLabels();
        };
        playbackTimer.Tick += (_, _) =>
        {
            TimeSpan now = clock.Elapsed;
            double elapsed = Math.Clamp((now - lastTick).TotalSeconds, 0, .06);
            lastTick = now;
            if (session.Playing && session.Data.Automatic && !layoutPending) Travel(Settings.Speed * elapsed, manual: false);
            if (!layoutPending && speechTarget is { } destination)
            {
                double difference = destination - logicalY;
                double smoothing = session.Data.Sensitivity switch { Sensitivity.Stable => .16, Sensitivity.Responsive => .07, _ => .11 };
                logicalY += difference * (1 - Math.Exp(-elapsed / smoothing));
                if (Math.Abs(difference) < .5) { logicalY = destination; speechTarget = null; }
                Paint();
            }
            UpdateFrame();
        };
        lastTick = clock.Elapsed;
        playbackTimer.Start();
        RefreshLabels();
    }

    private UIElement BuildLayout()
    {
        var shell = new DockPanel { LastChildFill = true };
        var header = new DockPanel { Margin = new Thickness(17, 11, 17, 10) };
        var title = new TextBlock { Text = "即时提词", FontSize = 19, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(title, Dock.Left);
        header.Children.Add(title);
        var headerButtons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        headerButtons.Children.Add(MakeButton("开源许可", OpenLicenses));
        headerButtons.Children.Add(MakeButton("打开文稿", OpenText));
        headerButtons.Children.Add(openPrompt);
        header.Children.Add(headerButtons);
        DockPanel.SetDock(header, Dock.Top);
        shell.Children.Add(header);

        var footer = new Grid { Margin = new Thickness(12, 8, 12, 10) };
        footer.ColumnDefinitions.Add(new ColumnDefinition());
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var transport = new WrapPanel();
        transport.Children.Add(MakeButton("回开头", () => Locate(0)));
        transport.Children.Add(MakeButton("上一句", () => Step(-1)));
        transport.Children.Add(play);
        transport.Children.Add(MakeButton("下一句", () => Step(1)));
        transport.Children.Add(MakeButton("定位到光标", () => Locate(editor.CaretOffset)));
        var display = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        display.Children.Add(fill);
        display.Children.Add(full);
        Grid.SetColumn(display, 1);
        footer.Children.Add(transport);
        footer.Children.Add(display);
        DockPanel.SetDock(footer, Dock.Bottom);
        shell.Children.Add(footer);

        var statusBar = new DockPanel { Margin = new Thickness(18, 6, 18, 3) };
        statusBar.Children.Add(wordCount);
        DockPanel.SetDock(status, Dock.Right);
        status.HorizontalAlignment = HorizontalAlignment.Right;
        statusBar.Children.Add(status);
        DockPanel.SetDock(statusBar, Dock.Bottom);
        shell.Children.Add(statusBar);

        var content = new Grid { Margin = new Thickness(14, 0, 14, 0) };
        content.ColumnDefinitions.Add(new ColumnDefinition());
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(274) });
        var frame = new Border
        {
            Background = ReaderSurface.Brush("#DCE3EE", Colors.Gainsboro),
            BorderBrush = ReaderSurface.Brush("#CDD6E4", Colors.LightGray),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12),
            Margin = new Thickness(0, 0, 10, 0),
            Child = new Viewbox { Stretch = Stretch.Uniform, Child = editor },
        };
        content.Children.Add(frame);
        var inspector = Inspector();
        Grid.SetColumn(inspector, 1);
        content.Children.Add(inspector);
        shell.Children.Add(content);
        return shell;
    }

    private UIElement Inspector()
    {
        var stack = new StackPanel { Margin = new Thickness(13, 9, 13, 12) };
        stack.Children.Add(new TextBlock { Text = "提词设置", FontWeight = FontWeights.SemiBold, FontSize = 15, Margin = new Thickness(0, 3, 0, 8) });
        stack.Children.Add(Options("模式", ["手动", "匀速滚动", "智能跟读"], session.Data.Speech ? 2 : session.Data.Automatic ? 1 : 0, value =>
        {
            TakeOver();
            session.Data.Automatic = value == 1;
            session.Data.Speech = value == 2;
            speechOptions.Visibility = value == 2 ? Visibility.Visible : Visibility.Collapsed;
            MarkDirty();
            RefreshLabels();
        }));
        stack.Children.Add(BuildSpeechSettings());
        stack.Children.Add(BuildVideoSettings());
        stack.Children.Add(SliderRow("滚动速度", 10, 240, Settings.Speed, value => { Settings.Speed = value; MarkDirty(); }));
        stack.Children.Add(Group("文字与排版", true,
            SliderRow("字号", 18, 160, Settings.FontSize, value => { Settings.FontSize = value; RedrawStyle(); }, slider => fontSlider = slider),
            Options("字重", ["常规", "适中", "半粗", "粗体"], Settings.Weight, value => { Settings.Weight = value; RedrawStyle(); }),
            SliderRow("行距", 0, 64, Settings.LineSpacing, value => { Settings.LineSpacing = value; RedrawStyle(); }),
            SliderRow("段落间距", 0, 90, Settings.ParagraphSpacing, value => { Settings.ParagraphSpacing = value; RedrawStyle(); }),
            Options("对齐", ["左对齐", "居中", "右对齐"], Settings.Alignment, value => { Settings.Alignment = value; RedrawStyle(); })));
        stack.Children.Add(Group("颜色与边距", false,
            MakeButton("黑白反转", ReverseColors),
            ColorEntry("文字颜色", Settings.Foreground, value => { Settings.Foreground = value; RedrawStyle(); }, field => foregroundBox = field),
            ColorEntry("背景颜色", Settings.Background, value => { Settings.Background = value; RedrawStyle(); }, field => backgroundBox = field),
            SliderRow("左边距", 0, 160, Settings.Left, value => { Settings.Left = value; RedrawStyle(); }),
            SliderRow("右边距", 0, 160, Settings.Right, value => { Settings.Right = value; RedrawStyle(); }),
            SliderRow("上边距", 0, 160, Settings.Top, value => { Settings.Top = value; RedrawStyle(); }),
            SliderRow("下边距", 0, 160, Settings.Bottom, value => { Settings.Bottom = value; RedrawStyle(); })));
        stack.Children.Add(Group("阅读辅助与镜像", false,
            SliderRow("阅读位置 %", 10, 90, Settings.Reference * 100, value => { Settings.Reference = value / 100; RedrawStyle(); }),
            Check("显示基准线", Settings.Guide, value => { Settings.Guide = value; RedrawStyle(); }),
            Check("高亮当前句", Settings.Highlight, value => { Settings.Highlight = value; RedrawStyle(); }),
            Check("弱化已读内容", Settings.DimRead, value => { Settings.DimRead = value; RedrawStyle(); }),
            Check("水平镜像", Settings.MirrorX, value => { Settings.MirrorX = value; RedrawStyle(); }),
            Check("垂直镜像", Settings.MirrorY, value => { Settings.MirrorY = value; RedrawStyle(); })));
        return new Border
        {
            Background = Brushes.White,
            BorderBrush = ReaderSurface.Brush("#CDD6E4", Colors.LightGray),
            BorderThickness = new Thickness(1),
            Child = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = stack
            }
        };
    }

    private static Button MakeButton(string text, Action action, bool primary = false)
    {
        var button = new Button
        {
            Content = text,
            MinWidth = 63,
            MinHeight = 33,
            Foreground = primary ? Brushes.White : Ink,
            Background = primary ? Accent : Brushes.White,
            BorderBrush = primary ? Accent : ReaderSurface.Brush("#CDD6E4", Colors.LightGray),
            Margin = new Thickness(3, 2, 3, 2),
            Padding = new Thickness(11, 3, 11, 3),
        };
        button.Click += (_, _) => action();
        return button;
    }

    private static Expander Group(string text, bool open, params UIElement[] input)
    {
        var content = new StackPanel { Margin = new Thickness(1, 4, 1, 4) };
        foreach (var item in input) content.Children.Add(item);
        return new Expander { Header = text, IsExpanded = open, Content = content, Margin = new Thickness(0, 9, 0, 2) };
    }

    private static DockPanel Setting(string label)
    {
        var row = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 4, 0, 4), MinHeight = 23 };
        var text = new TextBlock { Text = label, Width = 78, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(text, Dock.Left);
        row.Children.Add(text);
        return row;
    }

    private static UIElement Options(string label, string[] values, int value, Action<int> changed)
    {
        var row = Setting(label);
        var box = new ComboBox { ItemsSource = values, SelectedIndex = value };
        box.SelectionChanged += (_, _) => { if (box.SelectedIndex >= 0) changed(box.SelectedIndex); };
        row.Children.Add(box);
        return row;
    }

    private static UIElement SliderRow(string label, double min, double max, double value,
                                       Action<double> changed, Action<Slider>? register = null)
    {
        var row = Setting(label);
        var display = new TextBlock { Text = $"{value:0}", Width = 31, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(display, Dock.Right);
        row.Children.Add(display);
        var slider = new Slider { Minimum = min, Maximum = max, Value = value, VerticalAlignment = VerticalAlignment.Center };
        slider.ValueChanged += (_, e) => { display.Text = $"{e.NewValue:0}"; changed(e.NewValue); };
        register?.Invoke(slider);
        row.Children.Add(slider);
        return row;
    }

    private static UIElement Check(string label, bool value, Action<bool> changed)
    {
        var check = new CheckBox { Content = label, IsChecked = value, Margin = new Thickness(1, 5, 1, 5) };
        check.Checked += (_, _) => changed(true);
        check.Unchecked += (_, _) => changed(false);
        return check;
    }

    private static UIElement ColorEntry(string label, string value, Action<string> changed, Action<TextBox> register)
    {
        var row = Setting(label);
        var field = new TextBox { Text = value, MaxLength = 7, VerticalContentAlignment = VerticalAlignment.Center, MinHeight = 25,
                                  ToolTip = "输入十六进制颜色，例如 #FFFFFF" };
        void ApplyColor()
        {
            string candidate = field.Text.Trim();
            if (candidate.Length == 7 && candidate[0] == '#' &&
                candidate.AsSpan(1).ToString().All(Uri.IsHexDigit))
            {
                field.BorderBrush = SystemColors.ControlDarkBrush;
                changed(candidate);
            }
            else field.BorderBrush = Brushes.IndianRed;
        }
        field.LostKeyboardFocus += (_, _) => ApplyColor();
        field.KeyDown += (_, e) => { if (e.Key == Key.Enter) { ApplyColor(); e.Handled = true; } };
        register(field);
        row.Children.Add(field);
        return row;
    }

    private void ToggleWindow()
    {
        if (prompter != null) { prompter.Close(); return; }

        var window = new PrompterWindow(session.Data.Prompt, session.Data.Video.Mode == OutputMode.Desktop);
        prompter = window;
        window.Surface.SetText(session.Data.Text);
        window.Surface.Apply(geometry, Settings);
        window.Toggle += TogglePlay;
        window.PreviewMouseWheel += Wheel;
        window.Surface.IsManipulationEnabled = true;
        window.Surface.ManipulationStarting += (_, e) =>
        {
            e.ManipulationContainer = window;
            e.Mode = ManipulationModes.TranslateY | ManipulationModes.Scale;
            e.Handled = true;
        };
        window.Surface.ManipulationDelta += (_, e) =>
        {
            var delta = e.DeltaManipulation;
            double factor = Math.Sqrt(Math.Max(0, delta.Scale.X * delta.Scale.Y));
            if (double.IsFinite(factor) && factor > 0 && Math.Abs(factor - 1) > .004) Zoom(factor);
            else Travel(-delta.Translation.Y, manual: true);
            e.Handled = true;
        };
        window.PreviewKeyDown += (_, e) => Keys(e, inPrompter: true);
        window.PlacementChanged += ResizePrompt;
        window.Closed += (_, _) =>
        {
            if (!replacingPrompter) TakeOver();
            prompter = null;
            RefreshLabels();
        };
        window.Show();
        window.Stage.Frame(video.Read());
        if (currentVideo?.Kind == VideoKind.Display && !ApplyCapturePrivacy())
        {
            StopVideo();
            videoStatus.Text = "无法排除新打开的提词窗口，已停止采集";
        }
        ResizePrompt();
        Paint();
        Activate();
        RefreshLabels();
    }

    private void ResizePrompt()
    {
        if (prompter == null) return;
        var output = new Size(Math.Max(160, prompter.ActualWidth), Math.Max(100, prompter.ActualHeight));
        var bounds = VideoStage.TextSize(output, session.Data.Video);
        if (prompter.Geometry() is { } placement && session.Data.Prompt != placement)
        {
            session.Data.Prompt = placement;
            MarkDirty();
        }
        if (bounds != geometry) { geometry = bounds; Reflow(); }
        else
        {
            prompter.Surface.Apply(geometry, Settings);
            prompter.Stage.Apply(session.Data.Video);
        }
        prompter.Topmost = prompter.Mode == ScreenMode.Full || session.Data.Video.Pin;
    }

    private void ToggleFull()
    {
        if (prompter != null)
        {
            prompter.SetMode(prompter.Mode == ScreenMode.Full ? ScreenMode.Free : ScreenMode.Full);
            if (prompter.Mode == ScreenMode.Full) prompter.Activate();
        }
        RefreshLabels();
    }

    private void OpenLicenses()
    {
        var assembly = typeof(MainWindow).Assembly;
        var resources = assembly.GetManifestResourceNames()
            .Where(name => name.EndsWith(".LICENSE", StringComparison.Ordinal) || name.Contains(".THIRDPARTY-", StringComparison.Ordinal))
            .OrderBy(name => name, StringComparer.Ordinal);
        var body = new System.Text.StringBuilder();
        foreach (var name in resources)
        {
            using var resource = assembly.GetManifestResourceStream(name);
            if (resource == null) continue;
            using var reader = new StreamReader(resource);
            body.AppendLine(reader.ReadToEnd()).AppendLine();
        }
        var dialog = new Window
        {
            Owner = this, Title = "即时提词 · 开源许可", Width = 710, Height = 530,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new TextBox { Text = body.ToString(), IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                Padding = new Thickness(15), VerticalScrollBarVisibility = ScrollBarVisibility.Auto }
        };
        dialog.ShowDialog();
    }

    private void OpenText()
    {
        var picker = new OpenFileDialog { Filter = "文本文件 (*.txt;*.md)|*.txt;*.md|所有文件 (*.*)|*.*", Title = "打开文稿", CheckFileExists = true };
        if (picker.ShowDialog(this) != true) return;
        try
        {
            var text = Session.NormalizeText(File.ReadAllText(picker.FileName));
            editor.SetText(text);
            UpdateText(text);
            Locate(0);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, "无法读取所选文稿。", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void UpdateText(string text)
    {
        if (!session.SetText(text)) return;
        prompter?.Surface.SetText(session.Data.Text);
        speechActiveRange = null;
        speechTarget = null;
        if (session.Playing && session.Data.Speech) ConfigureSpeech();
        else if (!session.Playing) StopSpeech();
        MarkDirty();
        Reflow();
        RefreshLabels();
    }

    private void Locate(int offset)
    {
        if (session.Data.Speech) TakeOver();
        session.Locate(offset, takeOver: true);
        Reflow();
        MarkDirty();
        RefreshLabels();
    }

    private void Step(int delta)
    {
        if (session.Data.Speech) TakeOver();
        session.Step(delta);
        Reflow();
        MarkDirty();
        RefreshLabels();
    }

    private void TogglePlay()
    {
        if (session.Data.Speech && session.Data.Video.Mode == OutputMode.Video)
        {
            speechStatus = "纯监看期间暂停跟读";
            RefreshLabels();
            return;
        }
        session.Toggle();
        if (session.Data.Speech)
        {
            if (session.Playing) StartSpeech();
            else StopSpeech();
        }
        lastTick = clock.Elapsed;
        RefreshLabels();
    }

    private void Reflow()
    {
        editor.Apply(geometry, Settings);
        prompter?.Surface.Apply(geometry, Settings);
        prompter?.Stage.Apply(session.Data.Video);
        if (layoutPending) return;
        layoutPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            layoutPending = false;
            editor.UpdateLayout();
            editor.MeasureLines();
            prompter?.Surface.UpdateLayout();
            startY = editor.RowCenter(0);
            endY = session.Passages.Count > 0
                ? Math.Max(startY, editor.RowCenter(session.Passages[^1].End - 1)) : startY;
            logicalY = Math.Clamp(editor.RowCenter(session.Data.Anchor), startY, endY);
            speechTarget = null;
            Paint();
        }));
    }

    private void Travel(double delta, bool manual)
    {
        if (session.Passages.Count == 0 || !double.IsFinite(delta) || delta == 0) return;
        if (manual) TakeOver();
        double position = Math.Clamp(logicalY + delta, startY, endY);
        if (!manual && position >= endY) session.Pause();
        if (position != logicalY)
        {
            logicalY = position;
            int next = position >= endY ? session.Passages[^1].End - 1 : editor.ReadingPosition(position);
            if (next != session.Data.Anchor)
            {
                session.Locate(next, takeOver: false);
                MarkDirty();
            }
            Paint();
        }
        RefreshLabels();
    }

    private void Paint()
    {
        var index = session.CurrentPassage;
        Passage? reading = speechActiveRange ?? (index >= 0 ? session.Passages[index] : null);
        editor.Display(logicalY, reading);
        prompter?.Surface.Display(logicalY, reading);
    }

    private void Zoom(double factor)
    {
        double next = Math.Clamp(Settings.FontSize * factor, 18, 160);
        if (next == Settings.FontSize) return;
        if (fontSlider != null) fontSlider.Value = next;
        else { Settings.FontSize = next; RedrawStyle(); }
    }

    private void Wheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta == 0) return;
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0) Zoom(Math.Exp(e.Delta / 120.0 * .09));
        else Travel(-e.Delta / 120.0 * 36, manual: true);
        e.Handled = true;
    }

    private void Keys(KeyEventArgs e, bool inPrompter)
    {
        if (e.Key == Key.Space && inPrompter)
        {
            if (!e.IsRepeat) TogglePlay();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && prompter?.Mode == ScreenMode.Full)
        {
            ToggleFull();
            e.Handled = true;
        }
        else if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            switch (e.Key)
            {
                case Key.OemPlus:
                case Key.Add: Zoom(1.1); e.Handled = true; break;
                case Key.OemMinus:
                case Key.Subtract: Zoom(1 / 1.1); e.Handled = true; break;
                case Key.O when !inPrompter: OpenText(); e.Handled = true; break;
            }
        }
    }

    private void ReverseColors()
    {
        bool light = ReaderSurface.LightBackground(Settings);
        Settings.Background = light ? "#000000" : "#FFFFFF";
        Settings.Foreground = light ? "#FFFFFF" : "#000000";
        if (foregroundBox != null) foregroundBox.Text = Settings.Foreground;
        if (backgroundBox != null) backgroundBox.Text = Settings.Background;
        RedrawStyle();
    }

    private void RedrawStyle() { Reflow(); MarkDirty(); }

    private void MarkDirty()
    {
        dirty = true;
        if (!saveTimer.IsEnabled) saveTimer.Start();
    }

    private void RefreshLabels()
    {
        string nextStatus = session.SaveError.Length > 0 ? session.SaveError :
            session.Data.Speech ? speechStatus :
            session.Playing ? session.Data.Automatic ? "滚动中" : "手动提词" : "已暂停";
        if (status.Text != nextStatus) status.Text = nextStatus;
        var index = session.CurrentPassage;
        string nextCount = index < 0 ? "0 字" : $"{session.CharacterCount:N0} 字  ·  第 {index + 1} / {session.Passages.Count} 句";
        if (wordCount.Text != nextCount) wordCount.Text = nextCount;
        string caption = session.Playing ? "暂停" : session.Data.Anchor > 0 ? "继续" : "开始";
        if (!Equals(play.Content, caption)) play.Content = caption;
        play.IsEnabled = session.Passages.Count > 0;
        openPrompt.Content = prompter != null ? "关闭提词窗口" : "打开提词窗口";
        if (prompter != null) prompter.Topmost = prompter.Mode == ScreenMode.Full || session.Data.Video.Pin;
        full.IsEnabled = fill.IsEnabled = prompter != null;
        full.Content = prompter?.Mode == ScreenMode.Full ? "退出全屏" : "全屏";
        fill.Content = prompter?.Mode == ScreenMode.Fill ? "自由窗口" : "铺满屏幕";
    }
}
