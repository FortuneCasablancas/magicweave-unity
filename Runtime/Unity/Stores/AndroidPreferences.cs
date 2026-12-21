#if UNITY_ANDROID && !UNITY_EDITOR
using UnityEngine;

namespace Magicweave
{
    /// <summary>
    /// <see cref="IKeyValueStore"/> over the current activity's <c>SharedPreferences("magicweave", MODE_PRIVATE)</c> (the ciphertext, never the
    /// session). <c>Set</c> and <c>Remove</c> use <c>commit()</c>, which writes before it returns, not <c>apply()</c>. Main thread; every Java
    /// object is disposed.
    /// </summary>
    internal sealed class AndroidPreferences : IKeyValueStore
    {
        private const string FileName = "magicweave";
        private const int ModePrivate = 0; // android.content.Context.MODE_PRIVATE

        public string Get(string key)
        {
            using (var prefs = Open())
            {
                if (!prefs.Call<bool>("contains", key)) return null;
                return prefs.Call<string>("getString", key, ""); // an empty default avoids a null argument
            }
        }

        public void Set(string key, string value)
        {
            using (var prefs = Open())
            using (var editor = prefs.Call<AndroidJavaObject>("edit"))
            {
                using (editor.Call<AndroidJavaObject>("putString", key, value)) { }
                if (!editor.Call<bool>("commit")) throw new TokenStoreException("SharedPreferences did not keep the write.");
            }
        }

        public void Remove(string key)
        {
            using (var prefs = Open())
            using (var editor = prefs.Call<AndroidJavaObject>("edit"))
            {
                using (editor.Call<AndroidJavaObject>("remove", key)) { }
                if (!editor.Call<bool>("commit")) throw new TokenStoreException("SharedPreferences did not keep the removal.");
            }
        }

        private static AndroidJavaObject Open()
        {
            using (var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
            using (var activity = player.GetStatic<AndroidJavaObject>("currentActivity"))
            {
                if (activity == null) throw new TokenStoreException("There is no current Android activity to open SharedPreferences with.");
                return activity.Call<AndroidJavaObject>("getSharedPreferences", FileName, ModePrivate);
            }
        }
    }
}
#endif
