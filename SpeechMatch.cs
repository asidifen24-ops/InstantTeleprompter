using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace InstantTeleprompter;

public enum SpeechLanguage { Auto, Mandarin, Cantonese, English }
public enum Sensitivity { Stable, Balanced, Responsive }
public readonly record struct SpeechLocation(int Offset, int End, double Score, bool Finished);

internal sealed class SpeechMatch
{
    private readonly record struct Token(string Word, int Start, int End)
    {
        public bool Latin => Word[0] is >= 'a' and <= 'z';
    }

    private static readonly Regex Words = new(@"[a-z0-9]+(?:'[a-z]+)?|\p{IsCJKUnifiedIdeographs}", RegexOptions.Compiled);
    private static readonly Dictionary<string, string> Colloquial = new()
    {
        ["我哋"] = "我们", ["你哋"] = "你们", ["佢哋"] = "他们", ["而家"] = "现在",
        ["点解"] = "为何", ["唔系"] = "不是", ["唔係"] = "不是", ["冇"] = "无", ["嘅"] = "的", ["喺"] = "在"
    };
    private readonly Token[] plain;
    private readonly Token[] spoken;
    private readonly SpeechLanguage language;
    private readonly Sensitivity sensitivity;
    private (int Start, int End, string Text)? last;

    public SpeechMatch(string script, SpeechLanguage language, Sensitivity sensitivity)
    {
        this.language = language;
        this.sensitivity = sensitivity;
        plain = Tokens(script);
        spoken = language is SpeechLanguage.Auto or SpeechLanguage.Cantonese ? Alternatives(plain) : plain;
    }

    public SpeechLocation? Match(string hypothesis, int anchor, bool final)
    {
        var words = Tokens(hypothesis).TakeLast(32).ToArray();
        var latin = words.Count(x => x.Latin);
        if (language == SpeechLanguage.English && latin * 2 < words.Length ||
            language is SpeechLanguage.Mandarin or SpeechLanguage.Cantonese && latin * 2 > words.Length) return null;
        var required = sensitivity switch { Sensitivity.Stable => 5, Sensitivity.Responsive => 3, _ => 4 };
        if (latin == words.Length) required = Math.Max(2, required - 1);
        if (words.Length < required) return null;

        var best = Find(words, plain, anchor, required, 0);
        if (language is SpeechLanguage.Auto or SpeechLanguage.Cantonese)
        {
            var alternate = Find(Alternatives(words), spoken, anchor, required, .035);
            if (alternate.HasValue && (!best.HasValue || alternate.Value.Weight > best.Value.Weight)) best = alternate;
        }
        if (best is null && words.Length > 9) best = Find(words.TakeLast(9).ToArray(), plain, anchor, required + 1, .05);
        if (best is not { } next || next.End <= anchor) { last = null; return null; }
        bool stable = last is { } p && p.Text != hypothesis && Math.Abs(p.Start - next.Start) <= 6 && p.End <= next.End;
        last = (next.Start, next.End, hypothesis);
        if (!final && !stable && (next.Distance > 12 || next.Score < .91 || next.Exact < required + (sensitivity == Sensitivity.Stable ? 1 : 0))) return null;
        return new SpeechLocation(next.Offset, next.End, next.Score, final && plain.Length > 0 && next.End == plain[^1].End);
    }

    private readonly record struct Cell(double Cost, int Exact, int Start);
    private readonly record struct Candidate(int Start, int Offset, int End, int Distance, int Exact, double Score, double Weight);
    private Candidate? Find(Token[] query, Token[] target, int anchor, int required, double penalty)
    {
        var pivot = Array.BinarySearch(target, new Token("", anchor, anchor), AnchorComparer.Instance);
        if (pivot < 0) pivot = ~pivot;
        int lower = Math.Max(0, pivot - 38), count = Math.Min(target.Length, pivot + 145) - lower;
        if (count <= 0) return null;
        var prev = new Cell[count + 1];
        var next = new Cell[count + 1];
        var ending = new bool[count + 1];
        for (int j = 0; j <= count; j++) prev[j] = new Cell(0, 0, lower + j);
        for (int i = 0; i < query.Length; i++)
        {
            next[0] = new Cell(i + 1, 0, lower);
            for (int j = 1; j <= count; j++)
            {
                var exact = query[i].Word == target[lower + j - 1].Word;
                var diagonal = prev[j - 1] with { Cost = prev[j - 1].Cost + (exact ? 0 : 1),
                    Exact = prev[j - 1].Exact + (exact ? 1 : 0) };
                var skip = next[j - 1] with { Cost = next[j - 1].Cost + .94 };
                var extra = prev[j] with { Cost = prev[j].Cost + .88 };
                next[j] = skip.Cost < diagonal.Cost && skip.Cost < extra.Cost ? skip : extra.Cost < diagonal.Cost ? extra : diagonal;
                if (i == query.Length - 1) ending[j] = exact;
            }
            (prev, next) = (next, prev);
        }
        Candidate? best = null, runner = null;
        var floor = sensitivity switch { Sensitivity.Stable => .84, Sensitivity.Responsive => .71, _ => .77 };
        for (int j = 1; j <= count; j++)
        {
            var cell = prev[j];
            int index = lower + j - 1;
            if (!ending[j] || cell.Exact < required || cell.Start > index) continue;
            int distance = cell.Start - pivot;
            bool far = distance > 18;
            var score = 1 - cell.Cost / query.Length - penalty;
            if (score < floor + (far ? .07 : 0) || (far && cell.Exact < Math.Max(7, required + 3))) continue;
            var end = target[index];
            var candidate = new Candidate(target[cell.Start].Start, end.Start, end.End, distance, cell.Exact, score,
                score - Math.Min(.3, .006 * Math.Abs(distance)) + (end.End <= anchor + 1 ? .03 : 0));
            if (best is null || candidate.Weight > best.Value.Weight) { runner = best; best = candidate; }
            else if (runner is null || candidate.Weight > runner.Value.Weight) runner = candidate;
        }
        if (best is { Distance: > 10 } b && runner is { } r && b.Weight - r.Weight < .04 && Math.Abs(b.Start - r.Start) > 12) return null;
        return best;
    }

    private sealed class AnchorComparer : IComparer<Token>
    {
        public static readonly AnchorComparer Instance = new();
        public int Compare(Token a, Token b) => a.Start.CompareTo(b.Start);
    }

    private static Token[] Alternatives(Token[] tokens)
    {
        var result = new List<Token>(tokens.Length);
        for (int i = 0; i < tokens.Length; i++)
        {
            var t = tokens[i];
            string pair = i + 1 < tokens.Length ? t.Word + tokens[i + 1].Word : "";
            if (Colloquial.TryGetValue(pair, out var changed))
            {
                int end = tokens[++i].End;
                result.AddRange(changed.Select(x => new Token(x.ToString(), t.Start, end)));
            }
            else if (Colloquial.TryGetValue(t.Word, out changed)) result.Add(new Token(changed, t.Start, t.End));
            else result.Add(t);
        }
        return [.. result];
    }

    private static Token[] Tokens(string text)
    {
        var normalized = new StringBuilder();
        var positions = new List<(int Start, int End)>();
        var parts = StringInfo.GetTextElementEnumerator(text);
        while (parts.MoveNext())
        {
            string original = parts.GetTextElement();
            string value = original.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
            if (OperatingSystem.IsWindows() && value.Length == 1 && value[0] >= '\u3400' && value[0] <= '\u9fff')
            {
                var mapped = new StringBuilder(4);
                if (LCMapStringEx("zh-CN", 0x02000000, value, 1, mapped, 4, 0, 0, 0) > 0) value = mapped.ToString();
            }
            normalized.Append(value);
            for (int i = 0; i < value.Length; i++) positions.Add((parts.ElementIndex, parts.ElementIndex + original.Length));
        }
        return Words.Matches(normalized.ToString())
            .Where(x => x.Value is not ("嗯" or "呃" or "um" or "uh"))
            .Select(x => new Token(x.Value, positions[x.Index].Start, positions[x.Index + x.Length - 1].End))
            .ToArray();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int LCMapStringEx(string locale, uint flags, string source, int length,
        StringBuilder target, int capacity, nint version, nint reserved, nint sort);
}
