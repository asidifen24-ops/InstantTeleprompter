using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace InstantTeleprompter;

internal sealed class ReaderSurface : Grid
{
    private readonly Canvas textArea = new() { ClipToBounds = true };
    private readonly RichTextBox box;
    private readonly FlowDocument document = new();
    private readonly Marks marks;
    private readonly bool editing;
    private List<TextSegment> index = [];
    private readonly List<(int Offset, double Center)> lines = [];
    private int textLength;
    private Appearance style = new();
    private Passage? active;
    private bool replacing;
    private bool composing;
    private double topOfText;

    private record TextSegment(int Offset, int Length, TextPointer Pointer, bool IsBreak = false);

    public event Action<string>? TextCommitted;
    public event Action<int>? Navigate;
    public int CaretOffset => OffsetOf(box.CaretPosition);
    public double ReferenceY => textArea.Height * style.Reference;

    public ReaderSurface(bool editing)
    {
        this.editing = editing;
        ClipToBounds = true;
        Background = Brushes.Black;
        box = new RichTextBox(document)
        {
            IsReadOnly = !editing,
            Focusable = editing,
            IsHitTestVisible = editing,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            UndoLimit = 200,
        };
        TextOptions.SetTextFormattingMode(box, TextFormattingMode.Ideal);
        document.PagePadding = new Thickness(0);
        document.ColumnGap = 0;
        document.ColumnWidth = 680;
        document.FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");
        document.IsHyphenationEnabled = false;
        document.IsOptimalParagraphEnabled = false;
        textArea.Children.Add(box);

        marks = new Marks(this) { IsHitTestVisible = false };
        Children.Add(textArea);
        Children.Add(marks);
        Canvas.SetLeft(box, 0);
        Canvas.SetTop(box, 0);
        if (editing)
        {
            box.TextChanged += (_, _) => Commit();
            box.PreviewMouseLeftButtonUp += (_, e) =>
            {
                if (composing) return;
                var point = e.GetPosition(box);
                if (!box.IsArrangeValid) box.UpdateLayout();
                var pointer = box.GetPositionFromPoint(point, snapToText: false);
                if (pointer != null) Navigate?.Invoke(OffsetOf(pointer));
            };
            box.PreviewKeyDown += (_, e) =>
            {
                if (composing || e.Key is not (Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End or Key.Next or Key.Prior)) return;
                var previous = box.CaretPosition;
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() =>
                {
                    if (!composing && box.CaretPosition.CompareTo(previous) != 0) Navigate?.Invoke(CaretOffset);
                }));
            };
            TextCompositionManager.AddPreviewTextInputStartHandler(box, (_, _) => composing = true);
            TextCompositionManager.AddPreviewTextInputUpdateHandler(box, (_, _) => composing = true);
            box.AddHandler(TextCompositionManager.TextInputEvent, new TextCompositionEventHandler((_, _) =>
            {
                if (!composing) return;
                composing = false;
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(Commit));
            }), handledEventsToo: true);
            box.LostKeyboardFocus += (_, _) =>
            {
                if (!composing) return;
                composing = false;
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(Commit));
            };
            DataObject.AddPastingHandler(box, (_, e) =>
            {
                if (e.SourceDataObject.GetDataPresent(DataFormats.UnicodeText))
                    e.FormatToApply = DataFormats.UnicodeText;
                else e.CancelCommand();
            });
            foreach (var command in new[] { EditingCommands.ToggleBold, EditingCommands.ToggleItalic, EditingCommands.ToggleUnderline })
                box.CommandBindings.Add(new CommandBinding(command, (_, e) => e.Handled = true, (_, e) => { e.CanExecute = false; e.Handled = true; }));
        }
    }

    public static SolidColorBrush Brush(string? hex, Color fallback)
    {
        Color color = fallback;
        if (hex is { Length: 7 } && hex[0] == '#' &&
            uint.TryParse(hex.AsSpan(1), System.Globalization.NumberStyles.HexNumber, null, out uint rgb))
            color = Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static double Lightness(Color color)
    {
        static double Linear(byte byteValue)
        {
            double c = byteValue / 255.0;
            return c <= .04045 ? c / 12.92 : Math.Pow((c + .055) / 1.055, 2.4);
        }
        return .2126 * Linear(color.R) + .7152 * Linear(color.G) + .0722 * Linear(color.B);
    }

    public static bool LightBackground(Appearance appearance) =>
        Lightness(Brush(appearance.Background, Colors.Black).Color) > .38;

    public void SetText(string value)
    {
        if (PlainText() == value && document.Blocks.Count > 0)
        {
            Reindex();
            return;
        }

        replacing = true;
        try
        {
            document.Blocks.Clear();
            foreach (string paragraph in value.Split('\n'))
                document.Blocks.Add(new Paragraph(new Run(paragraph)));
            ApplyParagraphSpacing();
            Reindex();
        }
        finally { replacing = false; }
    }

    private void Commit()
    {
        if (replacing || composing) return;
        ApplyParagraphSpacing();
        Reindex();
        TextCommitted?.Invoke(PlainText());
    }

    private string PlainText()
    {
        string text = Session.NormalizeText(new TextRange(document.ContentStart, document.ContentEnd).Text);
        return text.EndsWith('\n') ? text[..^1] : text;
    }

    private void Reindex()
    {
        var next = new List<TextSegment>();
        int offset = 0;
        foreach (Block block in document.Blocks)
        {
            if (block is not Paragraph paragraph) continue;
            var pointer = paragraph.ContentStart;
            while (pointer != null && pointer.CompareTo(paragraph.ContentEnd) < 0)
            {
                var context = pointer.GetPointerContext(LogicalDirection.Forward);
                if (context == TextPointerContext.Text)
                {
                    int length = pointer.GetTextRunLength(LogicalDirection.Forward);
                    if (length > 0)
                    {
                        next.Add(new TextSegment(offset, length, pointer));
                        offset += length;
                    }
                }
                else if (context == TextPointerContext.ElementStart && pointer.GetAdjacentElement(LogicalDirection.Forward) is LineBreak)
                {
                    next.Add(new TextSegment(offset++, 1, pointer, IsBreak: true));
                }
                pointer = pointer.GetNextContextPosition(LogicalDirection.Forward);
            }
            if (paragraph.NextBlock != null)
                next.Add(new TextSegment(offset++, 1, paragraph.ContentEnd, IsBreak: true));
        }
        index = next;
        textLength = offset;
    }

    private TextPointer PointerAt(int offset)
    {
        if (offset >= textLength) return document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
        int low = 0, high = index.Count;
        while (low < high)
        {
            int mid = (low + high) / 2;
            if (index[mid].Offset + index[mid].Length <= offset) low = mid + 1;
            else high = mid;
        }
        if (low >= index.Count) return document.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
        var run = index[low];
        return run.IsBreak ? run.Pointer : run.Pointer.GetPositionAtOffset(Math.Max(0, offset - run.Offset)) ?? run.Pointer;
    }

    private int OffsetOf(TextPointer pointer)
    {
        int low = 0, high = index.Count;
        while (low < high)
        {
            int mid = (low + high) / 2;
            if (index[mid].Pointer.CompareTo(pointer) <= 0) low = mid + 1;
            else high = mid;
        }
        if (low == 0) return 0;
        var run = index[low - 1];
        return run.Offset + Math.Clamp(run.Pointer.GetOffsetToPosition(pointer), 0, run.Length);
    }

    private void ApplyParagraphSpacing()
    {
        var space = new Thickness(0, 0, 0, style.ParagraphSpacing);
        bool previous = replacing;
        replacing = true;
        try
        {
            foreach (Block block in document.Blocks)
                if (block.Margin != space) block.Margin = space;
        }
        finally { replacing = previous; }
    }

    public void Apply(Size size, Appearance appearance)
    {
        style = appearance;
        Width = size.Width;
        Height = size.Height;
        var margins = new Thickness(
            Math.Min(style.Left, Width * .43), Math.Min(style.Top, Height * .43),
            Math.Min(style.Right, Width * .43), Math.Min(style.Bottom, Height * .43));
        textArea.Margin = margins;
        textArea.Width = Math.Max(1, Width - margins.Left - margins.Right);
        textArea.Height = Math.Max(1, Height - margins.Top - margins.Bottom);
        box.Width = textArea.Width;
        document.PageWidth = box.Width;
        document.ColumnWidth = box.Width;
        box.Foreground = Brush(style.Foreground, Colors.White);
        document.Foreground = box.Foreground;
        Background = Brush(style.Background, Colors.Black);
        document.FontSize = style.FontSize;
        document.FontWeight = style.Weight switch
        {
            0 => FontWeights.Normal, 1 => FontWeights.Medium, 3 => FontWeights.Bold, _ => FontWeights.SemiBold,
        };
        document.LineHeight = Math.Max(1, style.FontSize * 1.29 + style.LineSpacing);
        document.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        document.TextAlignment = style.Alignment switch { 1 => TextAlignment.Center, 2 => TextAlignment.Right, _ => TextAlignment.Left };
        bool light = LightBackground(style);
        box.CaretBrush = light ? Brushes.Black : Brushes.White;
        box.SelectionBrush = Brush(light ? "#1376D0" : "#79BCFF", Colors.DodgerBlue);
        box.SelectionOpacity = .6;
        ApplyParagraphSpacing();
        if (!editing)
        {
            RenderTransformOrigin = new Point(.5, .5);
            RenderTransform = new ScaleTransform(style.MirrorX ? -1 : 1, style.MirrorY ? -1 : 1);
        }
        marks.InvalidateVisual();
    }

    public void MeasureLines()
    {
        lines.Clear();
        if (!IsLoaded || textLength == 0) return;
        box.UpdateLayout();
        var line = document.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
        while (line != null && line.CompareTo(document.ContentEnd) < 0)
        {
            var bounds = line.GetCharacterRect(LogicalDirection.Forward);
            if (!bounds.IsEmpty)
            {
                int offset = OffsetOf(line);
                double center = bounds.Y + bounds.Height / 2;
                if (lines.Count == 0 || (offset > lines[^1].Offset && center > lines[^1].Center))
                    lines.Add((offset, center));
            }
            var next = line.GetLineStartPosition(1);
            if (next == null || next.CompareTo(line) <= 0) break;
            line = next;
        }
    }

    private int LineIndex(Func<(int Offset, double Center), bool> precedes)
    {
        int low = 0, high = lines.Count;
        while (low < high)
        {
            int mid = (low + high) / 2;
            if (precedes(lines[mid])) low = mid + 1;
            else high = mid;
        }
        return Math.Max(0, low - 1);
    }

    public double RowCenter(int offset) => lines.Count == 0 ? 0 : lines[LineIndex(line => line.Offset <= offset)].Center;
    public int ReadingPosition(double logicalY) => lines.Count == 0 ? 0 : lines[LineIndex(line => line.Center <= logicalY)].Offset;

    public void Display(double logicalY, Passage? reading)
    {
        double nextTop = ReferenceY - logicalY;
        if (nextTop == topOfText && active == reading) return;
        topOfText = nextTop;
        active = reading;
        Canvas.SetTop(box, topOfText);
        marks.InvalidateVisual();
    }

    private sealed class Marks(ReaderSurface surface) : FrameworkElement
    {
        protected override void OnRender(DrawingContext dc)
        {
            var s = surface.style;
            var margin = surface.textArea.Margin;
            double left = margin.Left, top = margin.Top, width = surface.textArea.Width, height = surface.textArea.Height;
            var color = LightBackground(s) ? Color.FromRgb(115, 61, 6) : Color.FromRgb(255, 218, 114);
            if (s.Guide)
                dc.DrawRectangle(new SolidColorBrush(color), null, new Rect(0, top + surface.ReferenceY - 1, 14, 2));
            if (surface.active is not Passage current || !surface.box.IsLoaded || (!s.DimRead && !s.Highlight)) return;
            var start = surface.PointerAt(current.Start);
            var startRect = start.GetCharacterRect(LogicalDirection.Forward);
            if (startRect.IsEmpty) return;
            double originY = top + surface.topOfText;
            dc.PushClip(new RectangleGeometry(new Rect(left, top, width, height)));
            if (s.DimRead)
            {
                Color background = Brush(s.Background, Colors.Black).Color;
                background.A = 85;
                var dim = new SolidColorBrush(background);
                double y = Math.Clamp(originY + startRect.Y, top, top + height);
                dc.DrawRectangle(dim, null, new Rect(left, top, width, y - top));
                if (startRect.X > 0)
                    dc.DrawRectangle(dim, null, new Rect(left, originY + startRect.Y, Math.Min(width, startRect.X), startRect.Height));
            }
            if (s.Highlight)
            {
                color.A = 70;
                var tint = new SolidColorBrush(color);
                var end = surface.PointerAt(current.End);
                var line = start;
                for (int count = 0; count < 160 && line.CompareTo(end) < 0; count++)
                {
                    var first = line.GetCharacterRect(LogicalDirection.Forward);
                    if (first.IsEmpty || originY + first.Y > top + height) break;
                    var next = line.GetLineStartPosition(1);
                    bool wraps = next != null && next.CompareTo(end) < 0;
                    var last = (wraps ? next! : end).GetCharacterRect(LogicalDirection.Backward);
                    double x1 = Math.Clamp(first.X, 0, width);
                    double x2 = last.IsEmpty || Math.Abs(first.Y - last.Y) > 1 ? width : Math.Clamp(last.Right, 0, width);
                    if (x2 > x1)
                        dc.DrawRectangle(tint, null, new Rect(left + x1, originY + first.Y, x2 - x1, first.Height));
                    if (!wraps || next!.CompareTo(line) <= 0) break;
                    line = next;
                }
            }
            dc.Pop();
        }
    }
}
