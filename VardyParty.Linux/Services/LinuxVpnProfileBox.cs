using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using VardyParty.Ports;
using Border = Avalonia.Controls.Border;

namespace VardyParty.Linux.Services;

/// <summary>
/// The dialog's profile box (Client#301, #320). A profile holds a PrivateKey, so the box draws the keys as dots,
/// whether they were typed, pasted or read from a file, will not copy or cut anything out, and keeps them from
/// screen readers and input methods (Client#323).
/// The rest of the profile is shown as written. The line under it says which profile is loaded. Avalonia only, so it
/// is tested headless.
/// </summary>
public static class LinuxVpnProfileBox
{
    public static TextBox Create(TextBlock note, IVpnProfileValidator? validator)
    {
        var box = new LinuxVpnProfileTextBox
        {
            AcceptsReturn = true,
            IsUndoEnabled = false,
            TextWrapping = TextWrapping.Wrap,
            Height = 260,
            PlaceholderText = "Paste the WireGuard file here ([Interface] and [Peer]), or choose a file or QR image.",
            Template = new FuncControlTemplate<TextBox>(Build),
        };
        box.CopyingToClipboard += (_, e) => e.Handled = true;
        box.CuttingToClipboard += (_, e) => e.Handled = true;
        box.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty)
            {
                note.Text = LinuxVpnProfileDialogPolicy.Summary(box.Text, validator);
            }
        };
        return box;
    }

    /// <summary>
    /// The text box's usual parts, with <see cref="LinuxVpnProfilePresenter"/> as the part that draws the text. The
    /// part names are the theme's, so its colours and focus border still apply.
    /// </summary>
    private static Control Build(TextBox box, INameScope scope)
    {
        var presenter = new LinuxVpnProfilePresenter { Name = "PART_TextPresenter" };
        Follow(presenter, TextPresenter.TextProperty, box, TextBox.TextProperty);
        Follow(presenter, TextPresenter.CaretIndexProperty, box, TextBox.CaretIndexProperty);
        Follow(presenter, TextPresenter.SelectionStartProperty, box, TextBox.SelectionStartProperty);
        Follow(presenter, TextPresenter.SelectionEndProperty, box, TextBox.SelectionEndProperty);
        Follow(presenter, TextPresenter.TextWrappingProperty, box, TextBox.TextWrappingProperty);
        Follow(presenter, TextPresenter.SelectionBrushProperty, box, TextBox.SelectionBrushProperty);
        Follow(presenter, TextPresenter.SelectionForegroundBrushProperty, box, TextBox.SelectionForegroundBrushProperty);
        Follow(presenter, TextPresenter.CaretBrushProperty, box, TextBox.CaretBrushProperty);

        var hint = new TextBlock { Name = "PART_Watermark", TextWrapping = TextWrapping.Wrap, Opacity = 0.5 };
        Follow(hint, TextBlock.TextProperty, box, TextBox.PlaceholderTextProperty);
        hint.Bind(
            Visual.IsVisibleProperty,
            box.GetObservable(TextBox.TextProperty, text => string.IsNullOrEmpty(text)),
            BindingPriority.Template);

        var content = new Panel { Children = { hint, presenter } };
        Follow(content, Layoutable.MarginProperty, box, TemplatedControl.PaddingProperty);
        var scroll = new ScrollViewer { Name = "PART_ScrollViewer", Content = content };

        var border = new Border { Name = "PART_BorderElement", Child = scroll };
        Follow(border, Border.BackgroundProperty, box, TemplatedControl.BackgroundProperty);
        Follow(border, Border.BorderBrushProperty, box, TemplatedControl.BorderBrushProperty);
        Follow(border, Border.BorderThicknessProperty, box, TemplatedControl.BorderThicknessProperty);
        Follow(border, Border.CornerRadiusProperty, box, TemplatedControl.CornerRadiusProperty);

        presenter.RegisterInNameScope(scope);
        scroll.RegisterInNameScope(scope);
        border.RegisterInNameScope(scope);
        return border;
    }

    private static void Follow<T>(AvaloniaObject target, AvaloniaProperty<T> property, TextBox box, AvaloniaProperty<T> source) =>
        target.Bind(property, box.GetObservable(source), BindingPriority.Template);
}
