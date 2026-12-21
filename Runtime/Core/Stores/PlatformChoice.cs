namespace Magicweave
{
    internal enum StoreKind
    {
        PlayerPrefs,
        Browser,
        AndroidKeystore,
    }

    /// <summary>Which store <c>TokenStores.Platform</c> picks. Pure: the Unity side reads the platform and the API level.</summary>
    internal static class PlatformChoice
    {
        /// <summary>Android's first <c>KeyGenParameterSpec</c> (API 23, Android 6.0); Unity 6's own minimum.</summary>
        public const int KeystoreMinApi = 23;

        /// <summary>The store for a platform. <paramref name="androidApi"/> is <c>Build.VERSION.SDK_INT</c>, or 0 when it is not known (then PlayerPrefs, with a report).</summary>
        public static StoreKind Choose(bool android, bool webgl, int androidApi, out bool reportFallback)
        {
            reportFallback = false;
            if (android)
            {
                if (androidApi >= KeystoreMinApi) return StoreKind.AndroidKeystore;
                reportFallback = true;
                return StoreKind.PlayerPrefs;
            }
            return webgl ? StoreKind.Browser : StoreKind.PlayerPrefs;
        }
    }
}
