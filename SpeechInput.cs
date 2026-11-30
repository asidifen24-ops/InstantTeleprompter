using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Threading.Channels;
using NAudio.Wave;
using NAudio;

using SherpaOnnx;

namespace InstantTeleprompter;

internal sealed record SpeechPlan(string Document, int Anchor, SpeechLanguage Language, Sensitivity Sensitivity);
internal sealed record SpeechReport(SpeechPlan Plan, double Level, bool Voice, string Result, SpeechLocation? Location);

internal sealed class SpeechInput : IDisposable
{
    private readonly SemaphoreSlim hardware = new(1);
    private volatile SpeechPlan? plan;
    private CancellationTokenSource? active;
    private int epoch;

    public static string[] Ports()
    {
        try { return Enumerable.Range(0, WaveInEvent.DeviceCount).Select(i => WaveInEvent.GetCapabilities(i).ProductName).ToArray(); }
        catch (MmException) { return []; }
    }

    public void Update(SpeechPlan value) => plan = value;

    public void Start(SpeechModels models, SpeechPlan start, int device, Action<SpeechReport> report, Action<string> status)
    {
        Stop();
        var owned = new CancellationTokenSource();
        active = owned;
        var id = Volatile.Read(ref epoch);
        plan = start;
        _ = Task.Run(async () =>
        {
            try
            {
                await hardware.WaitAsync(owned.Token).ConfigureAwait(false);
                try { await Run(models, start.Language, device, Send, Note, owned.Token).ConfigureAwait(false); }
                finally { hardware.Release(); }
            }
            catch (OperationCanceledException) when (owned.IsCancellationRequested) { }
            catch (Exception e) { Note(e.Message); }
            finally { owned.Dispose(); }
        });

        void Send(SpeechReport value) { if (id == Volatile.Read(ref epoch)) report(value); }
        void Note(string value) { if (id == Volatile.Read(ref epoch)) status(value); }
    }

    public void Stop()
    {
        Interlocked.Increment(ref epoch);
        try { active?.Cancel(); }
        catch (ObjectDisposedException) { }
        active = null;
    }

    private async Task Run(SpeechModels models, SpeechLanguage language, int device, Action<SpeechReport> report,
        Action<string> status, CancellationToken token)
    {
        status("正在校验并加载离线模型…");
        await models.Validate(language, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (WaveInEvent.DeviceCount == 0) throw new InvalidOperationException("未发现可用麦克风。");
        var directory = models.PathFor(language);
        var config = new OnlineRecognizerConfig();
        config.FeatConfig.SampleRate = 16000;
        config.FeatConfig.FeatureDim = 80;
        config.ModelConfig.Tokens = Path.Combine(directory, "tokens.txt");
        config.ModelConfig.Provider = "cpu";
        config.ModelConfig.NumThreads = 2;
        config.ModelConfig.Debug = 0;
        config.EnableEndpoint = 1;
        config.Rule1MinTrailingSilence = 2.2f;
        config.Rule2MinTrailingSilence = .85f;
        config.Rule3MinUtteranceLength = 18;
        if (language == SpeechLanguage.English)
        {
            config.ModelConfig.Transducer.Encoder = Path.Combine(directory, "encoder.int8.onnx");
            config.ModelConfig.Transducer.Decoder = Path.Combine(directory, "decoder.int8.onnx");
            config.ModelConfig.Transducer.Joiner = Path.Combine(directory, "joiner.int8.onnx");
            config.DecodingMethod = "modified_beam_search";
            config.MaxActivePaths = 4;
        }
        else
        {
            config.ModelConfig.Paraformer.Encoder = Path.Combine(directory, "encoder.int8.onnx");
            config.ModelConfig.Paraformer.Decoder = Path.Combine(directory, "decoder.int8.onnx");
            config.DecodingMethod = "greedy_search";
        }

        var detection = new VadModelConfig();
        detection.SampleRate = 16000;
        detection.NumThreads = 1;
        detection.Provider = "cpu";
        detection.SileroVad.Model = Path.Combine(directory, "silero_vad.onnx");
        detection.SileroVad.WindowSize = 512;
        detection.SileroVad.Threshold = .52f;
        detection.SileroVad.MinSpeechDuration = .16f;
        detection.SileroVad.MinSilenceDuration = .22f;
        detection.SileroVad.MaxSpeechDuration = 14;
        using var recognizer = new OnlineRecognizer(config);
        using var vad = new VoiceActivityDetector(detection, 20);
        var stream = recognizer.CreateStream();
        using var capture = new WaveInEvent
        {
            DeviceNumber = Math.Clamp(device, -1, WaveInEvent.DeviceCount - 1),
            WaveFormat = new WaveFormat(16000, 16, 1), BufferMilliseconds = 32, NumberOfBuffers = 3,
        };
        var input = Channel.CreateBounded<(float[] Samples, long Time)>(new BoundedChannelOptions(36)
        {
            FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = true
        });
        capture.DataAvailable += (_, e) =>
        {
            if (token.IsCancellationRequested || e.BytesRecorded < 2) return;
            var samples = new float[e.BytesRecorded / 2];
            for (int i = 0; i < samples.Length; i++)
                samples[i] = BinaryPrimitives.ReadInt16LittleEndian(e.Buffer.AsSpan(i * 2, 2)) / 32768f;
            input.Writer.TryWrite((samples, Stopwatch.GetTimestamp()));
        };
        capture.RecordingStopped += (_, e) => input.Writer.TryComplete(e.Exception ??
            (token.IsCancellationRequested ? null : new IOException("麦克风已停止。请检查设备及 Windows 麦克风权限。")));
        try
        {
            token.ThrowIfCancellationRequested();
            capture.StartRecording();
            status("等待朗读");
            SpeechPlan? current = null;
            SpeechMatch? matcher = null;
            int anchor = 0;
            string last = "";
            var timer = Stopwatch.StartNew();
            long lastMeter = -200, previousBlock = 0;
            long minimumSampleTime = 0;
            bool voiced = false;
            int quiet = 0;
            await foreach (var block in input.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                var requested = plan;
                if (requested == null) continue;
                if (!ReferenceEquals(requested, current))
                {
                    current = requested;
                    matcher = new SpeechMatch(current.Document, current.Language, current.Sensitivity);
                    anchor = current.Anchor;
                    stream.Dispose();
                    stream = recognizer.CreateStream();
                    vad.Reset();
                    voiced = false; quiet = 0; last = "";
                    minimumSampleTime = Stopwatch.GetTimestamp();
                }
                if (block.Time < minimumSampleTime) continue;
                if (previousBlock > 0 && Stopwatch.GetElapsedTime(previousBlock, block.Time).TotalMilliseconds > 300)
                {
                    stream.Dispose();
                    stream = recognizer.CreateStream();
                    vad.Reset();
                    voiced = false; quiet = 0; last = "";
                }
                previousBlock = block.Time;
                var pcm = block.Samples;
                vad.AcceptWaveform(pcm);
                bool talking = vad.IsSpeechDetected();
                if (talking) { voiced = true; quiet = 0; }
                else quiet = Math.Min(32000, quiet + pcm.Length);
                while (!vad.IsEmpty()) { voiced = true; vad.Pop(); }
                stream.AcceptWaveform(16000, pcm);
                while (recognizer.IsReady(stream))
                {
                    token.ThrowIfCancellationRequested();
                    recognizer.Decode(stream);
                }
                bool final = recognizer.IsEndpoint(stream);
                string text = recognizer.GetResult(stream).Text.Trim();
                bool changed = text != last;
                SpeechLocation? match = null;
                if ((changed || final) && !string.IsNullOrWhiteSpace(text) && voiced && (talking || final && quiet <= 16000))
                {
                    match = matcher?.Match(text, anchor, final);
                    if (match is { } marker) anchor = Math.Max(anchor, marker.Offset);
                }
                last = text;
                if (final)
                {
                    recognizer.Reset(stream);
                    voiced = talking; last = "";
                }
                if (changed || match != null || timer.ElapsedMilliseconds - lastMeter >= 125)
                {
                    lastMeter = timer.ElapsedMilliseconds;
                    double power = pcm.Average(x => (double)x * x);
                    report(new SpeechReport(current, Math.Max(-90, 10 * Math.Log10(Math.Max(1e-10, power))),
                        talking, changed ? text : "", match));
                }
            }
        }
        finally
        {
            try { capture.StopRecording(); }
            catch (InvalidOperationException) { }
            stream.Dispose();
        }
    }

    public void Dispose() => Stop();
}
