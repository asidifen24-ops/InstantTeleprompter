using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace InstantTeleprompter;

internal sealed partial class MainWindow
{
    private readonly SpeechModels models;
    private readonly SpeechInput speech = new();
    private readonly StackPanel speechOptions = new();
    private readonly TextBlock modelLabel = new() { TextWrapping = TextWrapping.Wrap };
    private readonly ProgressBar inputLevel = new() { Minimum = -65, Maximum = 0, Value = -65, Height = 5 };
    private readonly TextBlock speechPreview = new() { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.DimGray, MaxHeight = 80 };
    private CancellationTokenSource? modelDownload;
    private SpeechPlan? speechPlan;
    private Passage? speechActiveRange;
    private double? speechTarget;
    private int speechRun;
    private string speechStatus = "已暂停";

    private readonly VideoInput video = new();
    private readonly Image videoPreview = new() { Stretch = Stretch.Uniform, MaxHeight = 140 };
    private readonly TextBlock videoStatus = new() { Text = "未采集", TextWrapping = TextWrapping.Wrap };
    private readonly ComboBox sources = new() { DisplayMemberPath = "Name", MinHeight = 24 };
    private VideoKind videoKind;
    private VideoTarget? currentVideo;
    private VideoPicture? displayed;
    private int catalogVersion;
    private int videoRun;

    private UIElement BuildSpeechSettings()
    {
        speechOptions.Visibility = session.Data.Speech ? Visibility.Visible : Visibility.Collapsed;
        speechOptions.Children.Add(Options("识别语言", ["三语自动", "普通话", "粤语", "英语"], (int)session.Data.Language, value =>
        {
            TakeOver();
            session.Data.Language = (SpeechLanguage)value;
            RefreshModel();
            MarkDirty();
        }));
        var list = SpeechInput.Ports();
        speechOptions.Children.Add(Options("麦克风", ["系统默认", .. list], Math.Clamp(session.Data.Microphone + 1, 0, list.Length), value =>
        {
            TakeOver(); session.Data.Microphone = value - 1; MarkDirty();
        }));
        speechOptions.Children.Add(Options("灵敏度", ["稳定", "均衡", "灵敏"], (int)session.Data.Sensitivity, value =>
        {
            session.Data.Sensitivity = (Sensitivity)value;
            if (session.Playing) ConfigureSpeech();
            MarkDirty();
        }));
        var actions = new WrapPanel();
        actions.Children.Add(MakeButton("安装 / 修复模型", () => _ = DownloadSpeechModel()));
        actions.Children.Add(MakeButton("取消下载", () => modelDownload?.Cancel()));
        speechOptions.Children.Add(modelLabel);
        speechOptions.Children.Add(actions);
        speechOptions.Children.Add(inputLevel);
        speechOptions.Children.Add(new Expander { Header = "识别诊断", Content = speechPreview, Margin = new Thickness(0, 4, 0, 4) });
        RefreshModel();
        return speechOptions;
    }

    private void RefreshModel() => modelLabel.Text = $"{models.Label(session.Data.Language)} · " +
        (models.Present(session.Data.Language) ? "模型已在本机" : "首次下载后离线使用");

    private async Task DownloadSpeechModel()
    {
        if (modelDownload != null) return;
        TakeOver();
        var language = session.Data.Language;
        using var operation = new CancellationTokenSource();
        modelDownload = operation;
        modelLabel.Text = $"联网下载 {models.Label(language)}";
        try
        {
            await models.Install(language, new Progress<double>(value =>
            {
                if (ReferenceEquals(modelDownload, operation) && language == session.Data.Language)
                    modelLabel.Text = $"正在下载 · {value:P0}";
            }), operation.Token);
            RefreshModel();
        }
        catch (OperationCanceledException) { RefreshModel(); }
        catch (Exception error) { modelLabel.Text = error.Message; }
        finally { if (ReferenceEquals(modelDownload, operation)) modelDownload = null; }
    }

    private SpeechPlan NewSpeechPlan() => new(session.Data.Text, session.Data.Anchor, session.Data.Language, session.Data.Sensitivity);

    private void ConfigureSpeech()
    {
        speechPlan = NewSpeechPlan();
        speech.Update(speechPlan);
    }

    private void StartSpeech()
    {
        if (modelDownload != null || !models.Present(session.Data.Language))
        {
            session.Pause();
            speechStatus = modelDownload != null ? "请等待模型下载完成" : "请先安装所选离线模型";
            RefreshLabels();
            return;
        }
        int run = ++speechRun;
        speechPlan = NewSpeechPlan();
        speechStatus = "正在连接麦克风";
        speech.Start(models, speechPlan, session.Data.Microphone, report => _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (run != speechRun || !session.Playing || !ReferenceEquals(report.Plan, speechPlan)) return;
            inputLevel.Value = Math.Clamp(report.Level, -65, 0);
            if (!string.IsNullOrWhiteSpace(report.Result)) speechPreview.Text = report.Result;
            speechStatus = report.Voice ? "正在听取朗读 · 等待匹配" : "等待朗读";
            if (report.Location is { } marker && marker.Offset >= session.Data.Anchor && marker.End <= session.Data.Text.Length)
            {
                session.Locate(marker.Offset, takeOver: false);
                speechActiveRange = new Passage(marker.Offset, marker.End);
                speechTarget = Math.Clamp(editor.RowCenter(marker.Offset), startY, endY);
                Paint();
                MarkDirty();
                speechStatus = $"正在跟读 · 匹配 {marker.Score:P0}";
                if (marker.Finished)
                {
                    session.Pause();
                    StopSpeech("朗读完成", keepTarget: true);
                }
            }
            RefreshLabels();
        })), message => _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (run != speechRun) return;
            bool failure = message != "等待朗读" && !message.StartsWith("正在", StringComparison.Ordinal);
            if (failure) { session.Pause(); StopSpeech(message); }
            else speechStatus = message;
            RefreshLabels();
        })));
    }

    private void StopSpeech(string message = "已暂停", bool keepTarget = false)
    {
        speechRun++;
        speech.Stop();
        speechPlan = null;
        speechStatus = message;
        if (!keepTarget) { speechTarget = null; speechActiveRange = null; }
        inputLevel.Value = -65;
        speechPreview.Text = "";
    }

    private void TakeOver()
    {
        bool speaking = session.Playing && session.Data.Speech;
        session.Pause();
        StopSpeech(speaking ? "手动接管 · 点击继续" : "已暂停");
    }

    private UIElement BuildVideoSettings()
    {
        var panel = new StackPanel();
        panel.Children.Add(Options("合成模式", ["纯提词", "纯监看", "视频叠字", "分屏", "桌面透明叠字"], (int)session.Data.Video.Mode, value =>
        {
            session.Data.Video.Mode = (OutputMode)value;
            if (session.Data.Video.Mode is OutputMode.Text or OutputMode.Desktop) StopVideo();
            if (session.Data.Video.Mode == OutputMode.Video && session.Data.Speech) TakeOver();
            if (prompter != null && prompter.DesktopOverlay != (session.Data.Video.Mode == OutputMode.Desktop))
            {
                if (prompter.Geometry() is { } placement) session.Data.Prompt = placement;
                replacingPrompter = true;
                try { prompter.Close(); ToggleWindow(); }
                finally { replacingPrompter = false; }
            }
            StyleVideo();
        }));
        panel.Children.Add(Options("来源类型", ["摄像头 / 采集卡", "应用窗口", "显示器"], 0, i =>
        {
            videoKind = (VideoKind)i;
            StopVideo();
            _ = RefreshSources();
        }));
        panel.Children.Add(sources);
        var commands = new WrapPanel();
        commands.Children.Add(MakeButton("刷新设备", () => _ = RefreshSources()));
        commands.Children.Add(MakeButton("开始采集", StartVideo));
        commands.Children.Add(MakeButton("关闭采集", StopVideo));
        panel.Children.Add(commands);
        panel.Children.Add(videoStatus);
        panel.Children.Add(videoPreview);
        var state = session.Data.Video;
        panel.Children.Add(Group("画面调整", false,
            Options("分屏方向", ["左视频", "右视频", "上视频", "下视频"], state.Direction, value => { state.Direction = value; StyleVideo(); }),
            SliderRow("视频区域 %", 20, 80, state.Share * 100, value => { state.Share = value / 100; StyleVideo(); }),
            SliderRow("遮罩 %", 0, 100, state.Mask * 100, value => { state.Mask = value / 100; StyleVideo(); }),
            SliderRow("桌面遮罩 %", 0, 100, state.DesktopMask * 100, value => { state.DesktopMask = value / 100; StyleVideo(); }),
            SliderRow("文字透明度 %", 0, 100, state.TextOpacity * 100, value => { state.TextOpacity = value / 100; StyleVideo(); }),
            Options("适配", ["完整", "填满", "原始大小"], state.Fit, value => { state.Fit = value; StyleVideo(); }),
            Options("视频旋转", ["0°", "90°", "180°", "270°"], state.Rotation, value => { state.Rotation = value; StyleVideo(); }),
            Check("视频水平镜像", state.MirrorX, value => { state.MirrorX = value; StyleVideo(); }),
            Check("视频垂直镜像", state.MirrorY, value => { state.MirrorY = value; StyleVideo(); }),
            Check("置顶提词窗口", state.Pin, value => { state.Pin = value; StyleVideo(); }),
            Check("九宫格", state.Grid, value => { state.Grid = value; StyleVideo(); }),
            Check("中心十字", state.Cross, value => { state.Cross = value; StyleVideo(); }),
            Options("安全框", ["关", "16:9", "9:16", "4:3", "1:1", "2.35:1"], state.SafeFrame, value => { state.SafeFrame = value; StyleVideo(); })));
        var group = new Expander { Header = "视频监看", Content = panel, Margin = new Thickness(0, 9, 0, 2) };
        group.Expanded += (_, _) => { if (sources.Items.Count == 0) _ = RefreshSources(); };
        return group;
    }

    private async Task RefreshSources()
    {
        int request = ++catalogVersion;
        sources.ItemsSource = null;
        try
        {
            var items = await VideoInput.List(videoKind);
            if (request != catalogVersion) return;
            sources.ItemsSource = items;
            sources.SelectedIndex = items.Length == 0 ? -1 : 0;
            if (items.Length == 0) videoStatus.Text = "未发现可用来源";
            else if (currentVideo == null) videoStatus.Text = "选择来源后开始采集";
        }
        catch (Exception error) { if (request == catalogVersion) videoStatus.Text = error.Message; }
    }

    private void StartVideo()
    {
        if (sources.SelectedItem is not VideoTarget selected) return;
        if (session.Data.Video.Mode is OutputMode.Text or OutputMode.Desktop)
        {
            videoStatus.Text = "请先选择纯监看、视频叠字或分屏";
            return;
        }
        StopVideo();
        int run = ++videoRun;
        currentVideo = selected;
        if (selected.Kind == VideoKind.Display && !ApplyCapturePrivacy())
        {
            videoStatus.Text = "系统无法排除本应用窗口，显示器采集已停止";
            currentVideo = null;
            ApplyCapturePrivacy();
            return;
        }
        ApplyCapturePrivacy();
        videoStatus.Text = "正在连接视频…";
        video.Start(selected, value => _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (run == videoRun) videoStatus.Text = value;
        })));
    }

    private void StopVideo()
    {
        videoRun++;
        video.Stop();
        currentVideo = null;
        ApplyCapturePrivacy();
        videoStatus.Text = "未采集";
        UpdateFrame();
    }

    private bool ApplyCapturePrivacy()
    {
        bool exclude = currentVideo?.Kind == VideoKind.Display;
        return VideoInput.ExcludeFromDisplayCapture(new WindowInteropHelper(this).Handle, exclude) &
               VideoInput.ExcludeFromDisplayCapture(prompter?.Hwnd ?? 0, exclude);
    }

    private void UpdateFrame()
    {
        var frame = video.Read();
        if (ReferenceEquals(frame, displayed)) return;
        displayed = frame;
        videoPreview.Source = frame?.Bitmap;
        prompter?.Stage.Frame(frame);
    }

    private void StyleVideo()
    {
        if (prompter != null) ResizePrompt();
        Reflow();
        MarkDirty();
        RefreshLabels();
    }
}
