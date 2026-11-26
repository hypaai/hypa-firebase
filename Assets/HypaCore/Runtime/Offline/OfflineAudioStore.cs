namespace HypaCore.Offline
{
    /// <summary>
    /// Static accessor for the active <see cref="IOfflineAudioStore"/>.
    /// WebGL builds use <see cref="WebOfflineAudioStore"/> (Browser Cache API);
    /// Native and Editor builds use <see cref="FileOfflineAudioStore"/>.
    /// </summary>
    public static class OfflineAudioStore
    {
        static IOfflineAudioStore _current;

        public static IOfflineAudioStore Current => _current ?? (_current = Create());

        /// <summary>Overrides the active store (for tests or custom configurations). Pass <c>null</c> to reset.</summary>
        public static void Override(IOfflineAudioStore store) => _current = store;

        static IOfflineAudioStore Create()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            return new WebOfflineAudioStore();
#else
            return new FileOfflineAudioStore();
#endif
        }
    }
}
