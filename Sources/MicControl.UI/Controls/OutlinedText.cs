using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace MicControl.Controls;

/// <summary>
/// Text with a dark outline around each letter, drawn the way game overlays (Discord's included) keep translucent text
/// readable: the fill fades with <see cref="FillOpacity"/> while the outline, drawn only outside the letters, fades less
/// (<see cref="OutlineOpacity"/>), so the letter shapes stay clear over any background.
/// </summary>
public sealed class OutlinedText : Control
{
    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<OutlinedText, string?>(nameof(Text));

    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        TextElement.ForegroundProperty.AddOwner<OutlinedText>();

    public static readonly StyledProperty<FontFamily> FontFamilyProperty =
        TextElement.FontFamilyProperty.AddOwner<OutlinedText>();

    public static readonly StyledProperty<double> FontSizeProperty =
        TextElement.FontSizeProperty.AddOwner<OutlinedText>();

    public static readonly StyledProperty<FontWeight> FontWeightProperty =
        TextElement.FontWeightProperty.AddOwner<OutlinedText>();

    public static readonly StyledProperty<IBrush?> OutlineProperty =
        AvaloniaProperty.Register<OutlinedText, IBrush?>(nameof(Outline), Brushes.Black);

    /// <summary>Width of the outline outside the letters, in device-independent pixels.</summary>
    public static readonly StyledProperty<double> OutlineWidthProperty =
        AvaloniaProperty.Register<OutlinedText, double>(nameof(OutlineWidth), 1.5);

    public static readonly StyledProperty<double> FillOpacityProperty =
        AvaloniaProperty.Register<OutlinedText, double>(nameof(FillOpacity), 1);

    public static readonly StyledProperty<double> OutlineOpacityProperty =
        AvaloniaProperty.Register<OutlinedText, double>(nameof(OutlineOpacity), 1);

    static OutlinedText()
    {
        AffectsMeasure<OutlinedText>(TextProperty, FontFamilyProperty, FontSizeProperty, FontWeightProperty, OutlineWidthProperty);
        AffectsRender<OutlinedText>(ForegroundProperty, OutlineProperty, FillOpacityProperty, OutlineOpacityProperty);
    }

    public string? Text { get => GetValue(TextProperty); set => SetValue(TextProperty, value); }

    public IBrush? Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    public FontFamily FontFamily { get => GetValue(FontFamilyProperty); set => SetValue(FontFamilyProperty, value); }

    public double FontSize { get => GetValue(FontSizeProperty); set => SetValue(FontSizeProperty, value); }

    public FontWeight FontWeight { get => GetValue(FontWeightProperty); set => SetValue(FontWeightProperty, value); }

    public IBrush? Outline { get => GetValue(OutlineProperty); set => SetValue(OutlineProperty, value); }

    public double OutlineWidth { get => GetValue(OutlineWidthProperty); set => SetValue(OutlineWidthProperty, value); }

    public double FillOpacity { get => GetValue(FillOpacityProperty); set => SetValue(FillOpacityProperty, value); }

    public double OutlineOpacity { get => GetValue(OutlineOpacityProperty); set => SetValue(OutlineOpacityProperty, value); }

    private FormattedText? Format() => string.IsNullOrEmpty(Text)
        ? null
        : new FormattedText(Text, CultureInfo.CurrentUICulture, FlowDirection, new Typeface(FontFamily, FontStyle.Normal, FontWeight), FontSize, Foreground);

    protected override Size MeasureOverride(Size availableSize)
    {
        var text = Format();
        var pad = OutlineWidth * 2;
        return text is null ? default : new Size(text.WidthIncludingTrailingWhitespace + pad, text.Height + pad);
    }

    public override void Render(DrawingContext context)
    {
        var text = Format();
        if (text?.BuildGeometry(new Point(OutlineWidth, OutlineWidth)) is not { } letters)
        {
            return;
        }

        // The outline only outside the letters: the stroke's inner half would darken a translucent fill from inside.
        if (Outline is { } outline && OutlineWidth > 0)
        {
            var pen = new Pen(Brushes.Black, OutlineWidth * 2, lineJoin: PenLineJoin.Round);
            var ring = new CombinedGeometry(GeometryCombineMode.Exclude, letters.GetWidenedGeometry(pen), letters);
            using (context.PushOpacity(OutlineOpacity))
            {
                context.DrawGeometry(outline, null, ring);
            }
        }

        using (context.PushOpacity(FillOpacity))
        {
            context.DrawGeometry(Foreground, null, letters);
        }
    }
}
