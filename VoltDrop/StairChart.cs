using System.Globalization;
using System.Windows;
using System.Windows.Media;
using VoltDrop.Core;

namespace VoltDrop;

/// <summary>Лестница подбора: каждая ступень — проверенное значение. Итог виден и без цвета: галочка, крестик или минус.</summary>
public sealed class StairChart : FrameworkElement
{
    IReadOnlyList<StepRecord> _steps = [];
    TuneMode _mode;
    int? _current;

    public void Update(IReadOnlyList<StepRecord> steps, TuneMode mode, int? current)
    {
        (_steps, _mode, _current) = (steps, mode, current);
        InvalidateVisual();
    }

    Brush Res(string key) => (Brush)FindResource(key);

    protected override void OnRender(DrawingContext dc)
    {
        if (_steps.Count == 0 && _current is null)
        {
            var empty = Label("Здесь появятся ступени подбора: значение, температура и скорость на каждой", "TextSecondary", 14, ActualWidth);
            dc.DrawText(empty, new Point(0, (ActualHeight - empty.Height) / 2));
            return;
        }

        var count = _steps.Count + (_current is null ? 0 : 1);
        var width = Math.Min(120, ActualWidth / count);
        const double top = 24, footer = 44;
        var drop = count > 1 ? Math.Min(24, (ActualHeight - top - footer) / (count - 1)) : 0;
        var baseScore = _steps.FirstOrDefault()?.Score ?? 0;
        var points = new List<Point>();

        for (var i = 0; i < count; i++)
        {
            var y = top + drop * i;
            points.Add(new Point(i * width, y));
            points.Add(new Point((i + 1) * width, y));
            var center = (i + 0.5) * width;
            var step = i < _steps.Count ? _steps[i] : null;

            var (mark, color) = step?.Outcome switch
            {
                StepOutcome.Ok => ("✓", "Success"),
                StepOutcome.Failed => ("✕", "Danger"),
                StepOutcome.Slower => ("–", "Warning"),
                _ => ("…", "Focus"),
            };
            Centered(dc, Label(mark, color, 14, width), center, y - 20);

            var value = step?.Value ?? _current!.Value;
            Centered(dc, Label(value == 0 ? "завод" : Text.Value(_mode, value), "TextPrimary", 12, width), center, ActualHeight - 36);
            if (step is { Outcome: not StepOutcome.Failed })
            {
                var speed = baseScore > 0 && i > 0 ? $"{(step.Score / baseScore - 1) * 100:+0.0;−0.0;0}%" : "";
                var detail = width >= 84 ? $"{step.MaxTemp}° {speed}" : $"{step.MaxTemp}°";
                Centered(dc, Label(detail.Trim(), "TextSecondary", 12, width), center, ActualHeight - 18);
            }
        }

        var line = new StreamGeometry();
        using (var g = line.Open())
        {
            g.BeginFigure(points[0], false, false);
            g.PolyLineTo(points.Skip(1).ToList(), true, true);
        }
        line.Freeze();
        dc.DrawGeometry(null, new Pen(Res("TextPrimary"), 2) { LineJoin = PenLineJoin.Round }, line);
    }

    static void Centered(DrawingContext dc, FormattedText text, double x, double y) =>
        dc.DrawText(text, new Point(x - text.Width / 2, y));

    FormattedText Label(string text, string brush, double size, double maxWidth)
    {
        var family = (FontFamily)FindResource("Ui");
        return new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
            size, Res(brush), VisualTreeHelper.GetDpi(this).PixelsPerDip)
        {
            MaxTextWidth = Math.Max(1, maxWidth),
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis,
        };
    }
}
