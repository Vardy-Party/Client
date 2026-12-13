using System;

namespace VardyParty
{
    // Simple static holder for IServiceProvider so platform code can resolve app services.
    public static class AppServiceProvider
    {
        public static IServiceProvider? ServiceProvider { get; set; }

        /// <summary>
        /// The registered <typeparamref name="T"/>, or null when the provider is
        /// not built yet or the lookup fails. For platform overlays that must
        /// never throw while drawing.
        /// </summary>
        public static T? TryGet<T>()
            where T : class
        {
            try
            {
                return ServiceProvider?.GetService(typeof(T)) as T;
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                return null;
            }
        }

        /// <summary>The VPN exit description service shared by the Windows and Android overlays.</summary>
        public static VardyParty.Ports.IVpnExitDescriber? VpnExitDescriber => TryGet<VardyParty.Ports.IVpnExitDescriber>();
    }
}
