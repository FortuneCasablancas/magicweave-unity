namespace Magicweave
{
    internal static class SdkInfo
    {
        // Must equal "version" in package.json.
        public const string Version = "2.2.0";

        public const string Name = "magicweave-unity";

        // The x-mw-sdk header value, sent on every request.
        public const string Header = Name + "/" + Version;
    }
}
