using Android.Content;
using Android.Content.PM;
using Microsoft.Maui.ApplicationModel;
using VardyParty.Ports;

namespace VardyParty.Platforms.Android;

/// <summary>Camera facts for <see cref="VardyParty.HomeUi.Views.VpnQrScanner"/>.</summary>
internal sealed class AndroidQrCamera : IQrCamera
{
    public bool IsAvailable =>
        !MauiProgram.IsTv &&
        global::Android.App.Application.Context.PackageManager?.HasSystemFeature(PackageManager.FeatureCameraAny) == true;

    public async Task<bool> RequestPermissionAsync(CancellationToken cancellationToken)
    {
        var status = await MainThread.InvokeOnMainThreadAsync(
            () => Permissions.RequestAsync<Permissions.Camera>());
        cancellationToken.ThrowIfCancellationRequested();
        return status == PermissionStatus.Granted;
    }

    public Task<string?> ReadCodeAsync(CancellationToken cancellationToken)
    {
        var activity = Microsoft.Maui.ApplicationModel.Platform.CurrentActivity
            ?? throw new InvalidOperationException("No activity to open the camera from.");
        var result = QrScanActivity.Expect();
        activity.StartActivity(new Intent(activity, typeof(QrScanActivity)));
        return result.WaitAsync(cancellationToken);
    }
}
