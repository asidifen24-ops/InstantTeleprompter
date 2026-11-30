using System.IO;
using System.Net.Http;
using System.Security.Cryptography;

namespace InstantTeleprompter;

internal sealed class SpeechModels(string root)
{
    private record Asset(string Name, long Length, string Hash);
    private sealed record Pack(string Directory, string Repository, string Commit, Asset[] Files);
    private const string VadUrl = "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/silero_vad.onnx";
    private static readonly Asset Vad = new("silero_vad.onnx", 643854, "9e2449e1087496d8d4caba907f23e0bd3f78d91fa552479bb9c23ac09cbb1fd6");
    private static readonly Pack Trilingual = new("paraformer-86931b1", "csukuangfj/sherpa-onnx-streaming-paraformer-trilingual-zh-cantonese-en",
        "86931b152d37c908528b44d30b431c24a19770da",
        [
            new("encoder.int8.onnx",166362800,"6047a644b41b236d9d8e89e3b94ef39d1b7037daab028131b722ca52e10b0357"),
            new("decoder.int8.onnx",72062549,"545427acf508452b7d89969be082c8128c681e3432ff43aef09f6159f4b61a7e"),
            new("tokens.txt",81289,"45b31504211675dd52aa88f998a6f6161703a2834e86760c1cda645a22538085"), Vad
        ]);
    private static readonly Pack English = new("zipformer-672fbf1", "csukuangfj/sherpa-onnx-streaming-zipformer-en-2023-06-26",
        "672fbf1b30579d6585301139bb363f42a0ad4a24",
        [
            new("encoder.int8.onnx",71083163,"563fde436d16cf7607cf408cd6b30909819d03162652ef389c2450ced3f45ac1"),
            new("decoder.int8.onnx",1307236,"98da299f471e38bb4e1a8df579b8cc9122d6039576a77e357b3c60f17dd83b02"),
            new("joiner.int8.onnx",259335,"d944208d660d67c8d72cd2acaeac971fa5ceb8c80e76c1968148846fedd6e297"),
            new("tokens.txt",5048,"49e3c2646595fd907228b3c6787069658f67b17377c60aeb8619c4551b2316fb"), Vad
        ]);
    private static readonly HttpClient Http = new(new HttpClientHandler { UseCookies = false }) { Timeout = TimeSpan.FromSeconds(25) };
    private static Pack Select(SpeechLanguage language) => language == SpeechLanguage.English ? English : Trilingual;
    public string PathFor(SpeechLanguage language) => Path.Combine(root, Select(language).Directory);
    public string Label(SpeechLanguage language) => language == SpeechLanguage.English ? "Zipformer INT8 · 73 MB" : "Paraformer INT8 · 239 MB";
    public bool Present(SpeechLanguage language) => Select(language).Files.All(x =>
        File.Exists(Path.Combine(PathFor(language), x.Name)));

    public async Task Validate(SpeechLanguage language, CancellationToken cancellation)
    {
        foreach (var asset in Select(language).Files)
            await Verify(Path.Combine(PathFor(language), asset.Name), asset, cancellation).ConfigureAwait(false);
    }

    private static async Task Verify(string path, Asset asset, CancellationToken cancellation)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length != asset.Length)
            throw new InvalidDataException("模型文件缺失或损坏，请安装或重新下载。");
        await using var source = File.OpenRead(path);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(source, cancellation).ConfigureAwait(false));
        if (!hash.Equals(asset.Hash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("模型 SHA-256 校验失败，请重新下载。");
    }

    public async Task Install(SpeechLanguage language, IProgress<double> progress, CancellationToken cancellation)
    {
        var pack = Select(language);
        string stage = Path.Combine(root, ".download-" + Guid.NewGuid().ToString("N"));
        string destination = PathFor(language);
        string backup = Path.Combine(root, ".previous-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            long total = pack.Files.Sum(x => x.Length), completed = 0;
            foreach (var asset in pack.Files)
            {
                var file = Path.Combine(stage, asset.Name);
                Exception? failure = null;
                foreach (var url in Urls(pack, asset))
                {
                    cancellation.ThrowIfCancellationRequested();
                    try
                    {
                        using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
                        response.EnsureSuccessStatusCode();
                        await using (var source = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false))
                        await using (var target = File.Create(file))
                        {
                            var buffer = new byte[128 * 1024];
                            long received = 0, lastReport = 0;
                            while (true)
                            {
                                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                                var bytes = await source.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
                                if (bytes == 0) break;
                                received += bytes;
                                if (received > asset.Length) throw new InvalidDataException("收到的模型大小不符。");
                                await target.WriteAsync(buffer.AsMemory(0, bytes), cancellation).ConfigureAwait(false);
                                if (received - lastReport >= 512 * 1024)
                                {
                                    progress.Report((double)(completed + received) / total);
                                    lastReport = received;
                                }
                            }
                        }
                        await Verify(file, asset, cancellation).ConfigureAwait(false);
                        completed += asset.Length;
                        progress.Report((double)completed / total);
                        failure = null;
                        break;
                    }
                    catch (Exception e) when (!cancellation.IsCancellationRequested &&
                        e is IOException or HttpRequestException or OperationCanceledException)
                    {
                        failure = e;
                    }
                }
                if (failure != null) throw new IOException($"下载或校验 {asset.Name} 失败。", failure);
            }
            cancellation.ThrowIfCancellationRequested();
            if (Directory.Exists(destination)) Directory.Move(destination, backup);
            try { Directory.Move(stage, destination); }
            catch
            {
                if (Directory.Exists(backup) && !Directory.Exists(destination)) Directory.Move(backup, destination);
                throw;
            }
            if (Directory.Exists(backup)) Directory.Delete(backup, recursive: true);
        }
        finally
        {
            if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true);
        }
    }

    private static IEnumerable<string> Urls(Pack pack, Asset asset)
    {
        if (asset == Vad) { yield return VadUrl; yield break; }
        string name = ReferenceEquals(pack, English) && asset.Name.EndsWith(".onnx", StringComparison.Ordinal)
            ? asset.Name[..asset.Name.IndexOf('.')] + "-epoch-99-avg-1-chunk-16-left-128.int8.onnx"
            : asset.Name;
        yield return $"https://huggingface.co/{pack.Repository}/resolve/{pack.Commit}/{name}";
        yield return $"https://hf-mirror.com/{pack.Repository}/resolve/{pack.Commit}/{name}";
    }
}
