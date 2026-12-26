using Android.App;
using Android.Content;
using Android.OS;
using Android.Provider;
using VardyParty.HomeUi.Views;

namespace VardyParty.Platforms.Android;

/// <summary>
/// Opens Android's file browser for a profile. MAUI's FilePicker wraps the request in an
/// app chooser, where a phone can offer its photo gallery; this asks the documents UI
/// directly, starting in Downloads.
/// </summary>
internal static class AndroidDocumentPicker
{
    private const int RequestCode = 0x5650;
    private const string Downloads = "content://com.android.providers.downloads.documents/root/downloads";

    private static TaskCompletionSource<global::Android.Net.Uri?>? _pending;

    public static async Task<PickedProfileFile?> OpenAsync(CancellationToken cancellationToken)
    {
        var activity = Microsoft.Maui.ApplicationModel.Platform.CurrentActivity
            ?? throw new PlatformNotSupportedException("No activity to choose a file from.");

        var intent = new Intent(Intent.ActionOpenDocument);
        intent.AddCategory(Intent.CategoryOpenable);
        intent.SetType("*/*");
        if (OperatingSystem.IsAndroidVersionAtLeast(26))
        {
            intent.PutExtra(DocumentsContract.ExtraInitialUri, global::Android.Net.Uri.Parse(Downloads));
        }

        _pending?.TrySetResult(null);
        var pending = new TaskCompletionSource<global::Android.Net.Uri?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _pending = pending;
        try
        {
            activity.StartActivityForResult(intent, RequestCode);
        }
        catch (ActivityNotFoundException)
        {
            throw new PlatformNotSupportedException("This device has no file browser.");
        }

        var uri = await pending.Task.WaitAsync(cancellationToken);
        if (uri is null)
        {
            return null;
        }

        var stream = activity.ContentResolver?.OpenInputStream(uri) ?? throw new IOException("The file could not be opened.");
        return new PickedProfileFile(stream, NameOf(activity, uri));
    }

    private static string? NameOf(Activity activity, global::Android.Net.Uri uri)
    {
        try
        {
            using var cursor = activity.ContentResolver?.Query(uri, [IOpenableColumns.DisplayName], null, null, null);
            return cursor?.MoveToFirst() == true ? cursor.GetString(0) : null;
        }
        catch (Java.Lang.Exception)
        {
            // Some providers will not say; the viewer is asked for a name instead.
            return null;
        }
    }

    /// <summary>Called by the main activity; ignores results that are not ours.</summary>
    public static void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        if (requestCode == RequestCode)
        {
            _pending?.TrySetResult(resultCode == Result.Ok ? data?.Data : null);
        }
    }
}
