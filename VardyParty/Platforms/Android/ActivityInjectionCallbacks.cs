#if ANDROID
using System;
using Android.App;
using Application = Android.App.Application;
using Android.OS;

namespace VardyParty.Platforms.Android
{
    class ActivityInjectionCallbacks : Java.Lang.Object, Application.IActivityLifecycleCallbacks
    {
        /// <summary>
        /// Every activity's start/stop. In the background (no started
        /// activity) the TV releases the local-service exit and stops its
        /// own tunnel process; Use VPN stays on and there is no foreground
        /// service. Playback is stopped by the player on OnPause/OnStop.
        /// </summary>
        static readonly VardyParty.Hosting.AppForegroundTracker Foreground = new(OnForegroundChanged);

        static void OnForegroundChanged(bool foreground)
        {
            VardyParty.AppServiceProvider.TryGet<VardyParty.Presentation.PresenceSession>()?.SetForeground(foreground);
            // Games and the LAN local-service are checked on return, without waiting for the VPN (Client#454).
            VardyParty.AppServiceProvider.TryGet<VardyParty.Hosting.AppForegroundRefresh>()?.SetForeground(foreground);

            var vpn = VardyParty.AppServiceProvider.TryGet<VardyParty.Ports.IVpnCoordinator>();
            if (vpn is null)
            {
                return;
            }

            _ = ApplyAsync(vpn, foreground);
        }

        static async System.Threading.Tasks.Task ApplyAsync(VardyParty.Ports.IVpnCoordinator vpn, bool foreground)
        {
            try
            {
                await vpn.SetForegroundAsync(foreground).ConfigureAwait(false);

                // A quick away-and-back can finish these out of order; end on
                // the state the app is actually in.
                var now = Foreground.IsInForeground;
                if (now != foreground)
                {
                    await vpn.SetForegroundAsync(now).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Warn("VardyParty", $"[ActivityInjectionCallbacks] VPN foreground={foreground} failed: {ex.Message}");
            }
        }

        public void OnActivityCreated(Activity activity, Bundle? savedInstanceState)
        {
            try
            {
                AndroidActivityFactory.Inject(activity);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ActivityInjectionCallbacks] Inject failed: {ex.Message}");
            }
        }

        public void OnActivityDestroyed(Activity activity) { }
        public void OnActivityPaused(Activity activity) { }
        public void OnActivityResumed(Activity activity) { }
        public void OnActivitySaveInstanceState(Activity activity, Bundle outState) { }
        public void OnActivityStarted(Activity activity) => Foreground.ActivityStarted();
        public void OnActivityStopped(Activity activity) => Foreground.ActivityStopped(activity.IsChangingConfigurations);
    }
}
#endif
