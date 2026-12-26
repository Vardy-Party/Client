using Android.App;
using Android.Content.PM;
using Android.OS;
using Android.Util;
using Android.Views;
using Android.Widget;
using AndroidX.Activity;
using AndroidX.Camera.Core;
using AndroidX.Camera.Core.ResolutionSelector;
using AndroidX.Camera.Lifecycle;
using AndroidX.Core.Content;
using Java.Util.Concurrent;
using VardyParty.HomeUi.Views;

namespace VardyParty.Platforms.Android;

/// <summary>
/// Full-screen camera that closes on the first QR code. Frames are decoded in memory and
/// dropped: there is no image capture use case, nothing is written, and the decoded text
/// is handed back in process (not through an intent) and never logged.
/// </summary>
[Activity(
    Name = "com.vardyparty.QrScanActivity",
    Theme = "@android:style/Theme.Black.NoTitleBar",
    Exported = false,
    // The natural orientation, where the preview texture needs no rotation of its own.
    ScreenOrientation = ScreenOrientation.Nosensor,
    ExcludeFromRecents = true,
    ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize)]
public sealed class QrScanActivity : ComponentActivity
{
    private const string Tag = "QrScan";

    private static TaskCompletionSource<string?>? _pending;

    private IExecutorService? _analysisThread;
    private bool _failed;

    /// <summary>The task the next scan completes: the code's text, or null when closed without one.</summary>
    internal static Task<string?> Expect()
    {
        _pending?.TrySetResult(null);
        _pending = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        return _pending.Task;
    }

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        // The code on screen is a private key: keep it out of screenshots and recordings.
        Window?.AddFlags(WindowManagerFlags.Secure);

        var root = new FrameLayout(this);
        var preview = new TextureView(this);
        root.AddView(preview, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent, GravityFlags.Center));
        var hint = new TextView(this)
        {
            Text = "Point the camera at a WireGuard QR code. Press Back to cancel.",
            TextSize = 16,
            Gravity = GravityFlags.Center,
        };
        hint.SetTextColor(global::Android.Graphics.Color.White);
        hint.SetBackgroundColor(global::Android.Graphics.Color.Argb(160, 0, 0, 0));
        hint.SetPadding(32, 32, 32, 64);
        root.AddView(hint, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Bottom));
        SetContentView(root);

        _analysisThread = Executors.NewSingleThreadExecutor();
        var providerFuture = ProcessCameraProvider.GetInstance(this);
        providerFuture.AddListener(
            new Java.Lang.Runnable(() => StartCamera(() => providerFuture.Get() as ProcessCameraProvider, preview)),
            ContextCompat.GetMainExecutor(this)!);
    }

    private void StartCamera(Func<ProcessCameraProvider?> ready, TextureView view)
    {
        try
        {
            var provider = ready();
            if (provider is null || IsFinishing || IsDestroyed)
            {
                return;
            }

            var preview = new Preview.Builder().Build()!;
            preview.SetSurfaceProvider(
                ContextCompat.GetMainExecutor(this)!, new TexturePreview(view, ContextCompat.GetMainExecutor(this)!));

            var resolution = new ResolutionSelector.Builder()
                .SetResolutionStrategy(new ResolutionStrategy(
                    new global::Android.Util.Size(1280, 720),
                    ResolutionStrategy.FallbackRuleClosestHigherThenLower))!
                .Build()!;
            var analysis = new ImageAnalysis.Builder()
                .SetResolutionSelector(resolution)!
                .SetBackpressureStrategy(ImageAnalysis.StrategyKeepOnlyLatest)!
                .Build()!;
            analysis.SetAnalyzer(_analysisThread!, new FrameAnalyzer(OnCode));

            provider.UnbindAll();
            provider.BindToLifecycle(this, CameraSelector.DefaultBackCamera!, preview, analysis);
        }
        catch (Exception ex)
        {
            Log.Warn(Tag, $"Camera start failed ({ex.GetType().Name})");
            _failed = true;
            _pending?.TrySetException(new InvalidOperationException("The camera could not be started."));
            Finish();
        }
    }

    private void OnCode(string text)
    {
        _pending?.TrySetResult(text);

        // Also with nobody waiting (the app was restarted under the camera): close either way.
        RunOnUiThread(Finish);
    }

    protected override void OnDestroy()
    {
        if (IsFinishing && !_failed)
        {
            _pending?.TrySetResult(null);
        }

        _analysisThread?.Shutdown();
        base.OnDestroy();
    }

    /// <summary>Feeds the camera preview into a TextureView, keeping the picture's shape.</summary>
    private sealed class TexturePreview(TextureView view, IExecutor main)
        : Java.Lang.Object, Preview.ISurfaceProvider, TextureView.ISurfaceTextureListener
    {
        private SurfaceRequest? _request;

        public void OnSurfaceRequested(SurfaceRequest? request)
        {
            _request = request;
            view.SurfaceTextureListener = this;
            Provide();
        }

        public void OnSurfaceTextureAvailable(global::Android.Graphics.SurfaceTexture surface, int width, int height) =>
            Provide();

        public void OnSurfaceTextureSizeChanged(global::Android.Graphics.SurfaceTexture surface, int width, int height)
        {
        }

        public bool OnSurfaceTextureDestroyed(global::Android.Graphics.SurfaceTexture surface) => true;

        public void OnSurfaceTextureUpdated(global::Android.Graphics.SurfaceTexture surface)
        {
        }

        private void Provide()
        {
            if (_request is not { } request || view.SurfaceTexture is not { } texture)
            {
                return;
            }

            _request = null;
            var size = request.Resolution!;
            texture.SetDefaultBufferSize(size.Width, size.Height);
            KeepShape(size.Width, size.Height);
            var surface = new Surface(texture);
            request.ProvideSurface(surface, main, new ReleaseSurface(surface));
        }

        /// <summary>Fits the picture inside the screen without stretching it.</summary>
        private void KeepShape(int bufferWidth, int bufferHeight)
        {
            if (view.Parent is not global::Android.Views.View parent || parent.Width == 0 || parent.Height == 0)
            {
                return;
            }

            var longSide = Math.Max(bufferWidth, bufferHeight);
            var shortSide = Math.Min(bufferWidth, bufferHeight);
            var portrait = parent.Height > parent.Width;
            var aspectWidth = portrait ? shortSide : longSide;
            var aspectHeight = portrait ? longSide : shortSide;
            var scale = Math.Min((double)parent.Width / aspectWidth, (double)parent.Height / aspectHeight);
            view.LayoutParameters = new FrameLayout.LayoutParams(
                (int)(aspectWidth * scale), (int)(aspectHeight * scale), GravityFlags.Center);
        }
    }

    private sealed class ReleaseSurface(Surface surface) : Java.Lang.Object, AndroidX.Core.Util.IConsumer
    {
        public void Accept(Java.Lang.Object? result) => surface.Release();
    }

    private sealed class FrameAnalyzer(Action<string> found) : Java.Lang.Object, ImageAnalysis.IAnalyzer
    {
        public global::Android.Util.Size? DefaultTargetResolution => null;

        public void Analyze(IImageProxy? image)
        {
            if (image is null)
            {
                return;
            }
            
            try
            {
                var plane = image.GetPlanes()![0];
                var buffer = plane.Buffer!;
                var bytes = new byte[buffer.Remaining()];
                buffer.Get(bytes);
                var text = QrFrameDecoder.Decode(bytes, plane.RowStride, image.Width, image.Height);
                Array.Clear(bytes);
                if (text is not null)
                {
                    found(text);
                }
            }
            catch (Exception ex)
            {
                Log.Warn(Tag, $"Frame skipped ({ex.GetType().Name})");
            }
            finally
            {
                image.Close();
            }
        }
    }
}
