namespace Magicweave
{
    /// <summary>The names the token stores keep a session under. One prefix everywhere (Godot's stores use it too), so a game's own keys never collide.</summary>
    internal static class StoreKeys
    {
        public const string Prefix = "magicweave:";

        /// <exception cref="MagicweaveException"><c>invalid_configuration</c>: the key is null or empty.</exception>
        public static string For(string key)
        {
            if (string.IsNullOrEmpty(key))
                throw new MagicweaveException(0, ErrorCodes.InvalidConfiguration, "A token store needs a key.",
                    "Pass a short name for this game, for example TokenStores.Platform(\"my-game\").");
            return Prefix + key;
        }
    }
}
