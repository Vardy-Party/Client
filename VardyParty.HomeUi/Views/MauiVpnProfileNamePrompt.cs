using VardyParty.Ports;

namespace VardyParty.HomeUi.Views;

/// <summary>A text box over the page, for a profile that carries no name.</summary>
public sealed class MauiVpnProfileNamePrompt : IVpnProfileNamePrompt
{
    public Task<string?> AskAsync(string suggestion, CancellationToken cancellationToken) =>
        MainThread.InvokeOnMainThreadAsync(async () =>
        {
            var page = Application.Current?.Windows.FirstOrDefault()?.Page;
            return page is null
                ? null
                : (string?)await page.DisplayPromptAsync(
                    "Name this profile",
                    "The name is shown in your saved profiles.",
                    maxLength: SavedVpnProfile.MaxNameLength,
                    initialValue: suggestion);
        });
}
