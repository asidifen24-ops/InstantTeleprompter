using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace InstantTeleprompter;

public sealed class Appearance
{
    public double FontSize { get; set; } = 64;
    public int Weight { get; set; } = 2;
    public double LineSpacing { get; set; } = 12;
    public double ParagraphSpacing { get; set; }
    public double Left { get; set; } = 36;
    public double Right { get; set; } = 36;
    public double Top { get; set; } = 24;
    public double Bottom { get; set; } = 24;
    public double Reference { get; set; } = .5;
    public double Speed { get; set; } = 55;
    public int Alignment { get; set; }
    public string Background { get; set; } = "#000000";
    public string Foreground { get; set; } = "#FFFFFF";
    public bool MirrorX { get; set; }
    public bool MirrorY { get; set; }
    public bool Guide { get; set; }
    public bool Highlight { get; set; } = true;
    public bool DimRead { get; set; } = true;

    public void Normalize()
    {
        FontSize = Math.Clamp(FontSize, 18, 160);
        Weight = Math.Clamp(Weight, 0, 3);
        LineSpacing = Math.Clamp(LineSpacing, 0, 64);
        ParagraphSpacing = Math.Clamp(ParagraphSpacing, 0, 90);
        Left = Math.Clamp(Left, 0, 160);
        Right = Math.Clamp(Right, 0, 160);
        Top = Math.Clamp(Top, 0, 160);
        Bottom = Math.Clamp(Bottom, 0, 160);
        Reference = Math.Clamp(Reference, .1, .9);
        Speed = Math.Clamp(Speed, 10, 240);
        Alignment = Math.Clamp(Alignment, 0, 2);
    }
}

public sealed record Placement(double Left, double Top, double Width, double Height);

public enum OutputMode { Text, Video, Overlay, Split, Desktop }

public sealed class VideoSettings
{
    public OutputMode Mode { get; set; }
    public int Direction { get; set; }
    public double Share { get; set; } = .5;
    public double Mask { get; set; } = .35;
    public double DesktopMask { get; set; }
    public double TextOpacity { get; set; } = 1;
    public int Fit { get; set; }
    public int Rotation { get; set; }
    public bool MirrorX { get; set; }
    public bool MirrorY { get; set; }
    public bool Pin { get; set; }
    public bool Grid { get; set; }
    public bool Cross { get; set; }
    public int SafeFrame { get; set; }

    public void Normalize()
    {
        if (!Enum.IsDefined(Mode)) Mode = OutputMode.Text;
        Direction = Math.Clamp(Direction, 0, 3);
        Share = Math.Clamp(Share, .2, .8);
        Mask = Math.Clamp(Mask, 0, 1);
        DesktopMask = Math.Clamp(DesktopMask, 0, 1);
        TextOpacity = Math.Clamp(TextOpacity, 0, 1);
        Fit = Math.Clamp(Fit, 0, 2);
        Rotation = Math.Clamp(Rotation, 0, 3);
        SafeFrame = Math.Clamp(SafeFrame, 0, 5);
    }
}

public sealed class SessionData
{
    public string Text { get; set; } = "";
    public int Anchor { get; set; }
    public bool Automatic { get; set; }
    public bool Speech { get; set; }
    public SpeechLanguage Language { get; set; }
    public Sensitivity Sensitivity { get; set; } = Sensitivity.Balanced;
    public int Microphone { get; set; } = -1;
    public VideoSettings Video { get; set; } = new();
    public Appearance Appearance { get; set; } = new();
    public Placement? Prompt { get; set; }
}

public readonly record struct Passage(int Start, int End);

public sealed class Session
{
    private static readonly Regex Sentences = new(@"[^。！？!?\n]+[。！？!?]*|[。！？!?]+", RegexOptions.Compiled);
    private readonly string path;
    private bool preserveUnreadable;
    private int[] graphemes = [];
    private Passage[] passages = [];

    public SessionData Data { get; private set; } = new();
    public IReadOnlyList<Passage> Passages => passages;
    public int CharacterCount { get; private set; }
    public bool Playing { get; private set; }
    public string SaveError { get; private set; } = "";

    public Session(string path)
    {
        this.path = path;
        if (File.Exists(path))
        {
            try
            {
                Data = JsonSerializer.Deserialize<SessionData>(File.ReadAllBytes(path)) ?? throw new JsonException();
                Data.Text ??= "";
                Data.Appearance ??= new();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                preserveUnreadable = true;
                SaveError = "上次会话无法读取，原存档已保留";
            }
        }
        Data.Appearance.Normalize();
        Data.Video ??= new();
        Data.Video.Normalize();
        if (!Enum.IsDefined(Data.Language)) Data.Language = SpeechLanguage.Auto;
        if (!Enum.IsDefined(Data.Sensitivity)) Data.Sensitivity = Sensitivity.Balanced;
        IndexText();
        Data.Anchor = ClampAnchor(Data.Anchor);
    }

    public static string NormalizeText(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');

    private void IndexText()
    {
        Data.Text = NormalizeText(Data.Text);
        graphemes = StringInfo.ParseCombiningCharacters(Data.Text);
        CharacterCount = graphemes.Count(index => !char.IsWhiteSpace(Data.Text[index]));
        var found = new List<Passage>();
        foreach (Match match in Sentences.Matches(Data.Text))
        {
            int start = match.Index;
            int end = start + match.Length;
            while (start < end && char.IsWhiteSpace(Data.Text[start])) start++;
            if (start < end) found.Add(new Passage(start, end));
        }
        passages = [.. found];
    }

    private int ClampAnchor(int position)
    {
        if (graphemes.Length == 0) return 0;
        int index = Array.BinarySearch(graphemes, Math.Clamp(position, 0, Data.Text.Length - 1));
        return graphemes[index >= 0 ? index : Math.Max(0, ~index - 1)];
    }

    public int CurrentPassage
    {
        get
        {
            int low = 0, high = passages.Length;
            while (low < high)
            {
                int mid = (low + high) / 2;
                if (passages[mid].End <= Data.Anchor) low = mid + 1;
                else high = mid;
            }
            return Math.Min(low, passages.Length - 1);
        }
    }

    public bool SetText(string value)
    {
        value = NormalizeText(value);
        string previous = Data.Text;
        if (value == previous) return false;

        int limit = Math.Min(previous.Length, value.Length), prefix = 0, suffix = 0;
        while (prefix < limit && previous[prefix] == value[prefix]) prefix++;
        while (suffix < limit - prefix && previous[^(suffix + 1)] == value[^(suffix + 1)]) suffix++;
        int anchor = Data.Anchor;
        bool wasEmpty = passages.Length == 0;
        Data.Text = value;
        IndexText();
        if (wasEmpty) anchor = passages.Length > 0 ? passages[0].Start : 0;
        else if (anchor >= previous.Length - suffix) anchor += value.Length - previous.Length;
        else if (anchor >= prefix) anchor = prefix;

        Data.Anchor = ClampAnchor(anchor);
        if (passages.Length == 0) Pause();
        return true;
    }

    public void Locate(int offset, bool takeOver)
    {
        if (takeOver && (Data.Automatic || Data.Speech)) Pause();
        Data.Anchor = ClampAnchor(offset);
    }

    public void Step(int delta)
    {
        if (passages.Length == 0) return;
        int target = Math.Clamp(CurrentPassage + delta, 0, passages.Length - 1);
        Locate(passages[target].Start, true);
    }

    public void Toggle()
    {
        if (passages.Length > 0) Playing = !Playing;
    }

    public void Pause() => Playing = false;

    public bool Save()
    {
        string? pending = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (preserveUnreadable)
            {
                File.Copy(path, path + ".unreadable-" + Guid.NewGuid().ToString("N"));
                preserveUnreadable = false;
            }
            pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(pending, JsonSerializer.SerializeToUtf8Bytes(Data));
            File.Move(pending, path, overwrite: true);
            SaveError = "";
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            SaveError = "自动保存失败";
            return false;
        }
        finally
        {
            if (pending != null && File.Exists(pending))
            {
                try { File.Delete(pending); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
