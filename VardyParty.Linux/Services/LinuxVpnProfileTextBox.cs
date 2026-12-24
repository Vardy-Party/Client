using System;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Input;
using IValueProvider = Avalonia.Automation.Provider.IValueProvider;

namespace VardyParty.Linux.Services;

/// <summary>
/// The text box behind the profile box (Client#323). It keeps the real text, but nothing outside the app reads it
/// from here: screen readers get the profile as drawn, keys as dots, and input methods are not connected to it.
/// </summary>
public sealed class LinuxVpnProfileTextBox : TextBox
{
    public LinuxVpnProfileTextBox()
    {
        // An input method is handed the text around the cursor, and can keep or suggest it. The box takes plain
        // keystrokes and pastes without one.
        AddHandler(
            InputElement.TextInputMethodClientRequestedEvent,
            (_, e) => e.Client = null,
            handledEventsToo: true);
    }

    protected override Type StyleKeyOverride => typeof(TextBox);

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    /// <summary>
    /// Avalonia's own text box peer hands out <see cref="TextBox.Text"/> as it is, both when asked and in its change
    /// notices. This one only ever hands out the redacted text.
    /// </summary>
    private sealed class Peer : ControlAutomationPeer, IValueProvider
    {
        public Peer(LinuxVpnProfileTextBox owner)
            : base(owner)
        {
            owner.PropertyChanged += (_, e) =>
            {
                if (e.Property == TextProperty)
                {
                    RaisePropertyChangedEvent(
                        ValuePatternIdentifiers.ValueProperty,
                        LinuxVpnProfileRedaction.Redact(e.OldValue as string),
                        LinuxVpnProfileRedaction.Redact(e.NewValue as string));
                }
            };
        }

        public bool IsReadOnly => Box.IsReadOnly;

        public string Value => LinuxVpnProfileRedaction.Redact(Box.Text);

        private TextBox Box => (TextBox)Owner;

        public void SetValue(string? value) => Box.Text = value;

        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Edit;

        protected override string? GetPlaceholderTextCore() => Box.PlaceholderText;
    }
}
