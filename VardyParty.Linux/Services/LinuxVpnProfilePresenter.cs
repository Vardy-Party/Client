using Avalonia;
using Avalonia.Controls.Presenters;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Utilities;
using Size = Avalonia.Size;

namespace VardyParty.Linux.Services;

/// <summary>
/// The box's text presenter (Client#320): lays out, and so draws, only the redacted text. The box keeps the real
/// text; an input method's unfinished text is redacted with the line it is being typed into.
/// </summary>
public sealed class LinuxVpnProfilePresenter : TextPresenter
{
    private Size _constraint;

    protected override Size MeasureOverride(Size availableSize)
    {
        // The base class drops its layout here, so the next one reads this width. Do not invalidate the layout
        // as well: that invalidates the measure too, and the box then never grows or scrolls.
        _constraint = availableSize;
        return base.MeasureOverride(availableSize);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        _constraint = finalSize;
        return base.ArrangeOverride(finalSize);
    }

    protected override TextLayout CreateTextLayout()
    {
        var text = Text ?? string.Empty;
        var preedit = PreeditText;
        if (!string.IsNullOrEmpty(preedit))
        {
            text = text.Insert(Math.Clamp(CaretIndex, 0, text.Length), preedit);
        }

        var typeface = new Typeface(FontFamily, FontStyle, FontWeight, FontStretch);
        var from = Math.Min(SelectionStart, SelectionEnd);
        var length = Math.Max(SelectionStart, SelectionEnd) - from;
        ValueSpan<TextRunProperties>[]? selection = length > 0 && SelectionForegroundBrush is { } brush
            ?
            [
                new ValueSpan<TextRunProperties>(from, length, new GenericTextRunProperties(
                    typeface, FontSize, foregroundBrush: brush, fontFeatures: FontFeatures)),
            ]
            : null;

        return new TextLayout(
            LinuxVpnProfileRedaction.Redact(text),
            typeface,
            FontSize,
            Foreground,
            TextAlignment,
            TextWrapping,
            flowDirection: FlowDirection,
            maxWidth: _constraint.Width <= 0 ? double.PositiveInfinity : _constraint.Width,
            maxHeight: double.PositiveInfinity,
            lineHeight: LineHeight,
            letterSpacing: LetterSpacing,
            fontFeatures: FontFeatures,
            textStyleOverrides: selection);
    }
}
