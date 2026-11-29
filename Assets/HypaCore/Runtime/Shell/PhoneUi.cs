using System.Runtime.InteropServices;

namespace HypaCore
{
    /// <summary>
    /// Phones and tablets, including the web app in a phone or tablet browser. The panels were drawn for a headset
    /// at arm's length, where a pinch ray can hit a small control. On a hand-held screen that same control is only a
    /// few millimetres of glass, so the camera narrows a little and the panels and buttons grow. Quest and a desktop
    /// browser stay as they are.
    /// </summary>
    public static class PhoneUi
    {
        /// <summary>Vertical field of view for a hand-held screen. The shell camera is 90°. Narrower than that, on top of <see cref="Panel"/>, pushes the lower controls off the screen.</summary>
        public const float Fov = 75f;
        /// <summary>Scale on a head-locked story panel. 1 on Quest and a desktop browser.</summary>
        public const float Panel = 1.42f;
        /// <summary>Home card scale, in place of the headset's "as it would look at 0.6 m".</summary>
        public const float Shell = 1.5f;

#if UNITY_WEBGL && !UNITY_EDITOR
        [DllImport("__Internal")] static extern int HypaPhoneViewport();
        static int _web = -1;
#endif

        /// <summary>For tests and editor previews: forces the hand-held layout on (true) or off (false). Null (always, in a build): the platform decides.</summary>
        public static bool? Override;

        public static bool Active => Override ?? Platform;

        static bool Platform =>
#if UNITY_EDITOR
            false;
#elif UNITY_IOS || (UNITY_ANDROID && HYPA_FLAT)
            true;
#elif UNITY_WEBGL
            WebHandheld();
#else
            false;
#endif

#if UNITY_WEBGL && !UNITY_EDITOR
        /// <summary>A finger on a phone or tablet page. A mouse on a desktop, even in a narrow window, is not.</summary>
        static bool WebHandheld()
        {
            if (_web < 0) _web = HypaPhoneViewport();
            return _web == 1;
        }
#endif
    }
}
