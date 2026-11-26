using System;
using HypaCore.Offline;
using TMPro;
using UnityEngine;

namespace HypaStories
{
    /// <summary>
    /// Slim, diegetic pill banner in the warm campfire palette that floats above the active panel
    /// (or follows the viewer via <see cref="FollowView"/>) whenever <see cref="INetworkMonitor.IsOnline"/> is false.
    /// Automatically hides when connectivity returns.
    /// </summary>
    public sealed class OfflineBannerView : IDisposable
    {
        public const string DefaultMessage = "Offline · cached voice & on-device mode";

        const float W = 0.44f;
        const float H = 0.044f;
        const int BannerOrderBoost = 15;

        public readonly Transform Root;
        public readonly KitGroup Fade;
        public readonly FollowView Follow;

        readonly INetworkMonitor _monitor;
        readonly TextMeshPro _label;
        bool _disposed;
        bool _anchored;

        public bool IsVisible { get; private set; }
        public string Message { get; private set; }

        public OfflineBannerView(Transform uiRoot, INetworkMonitor monitor = null, string message = DefaultMessage)
        {
            _monitor = monitor ?? NetworkMonitor.Current;
            Message = string.IsNullOrEmpty(message) ? DefaultMessage : message;

            Root = new GameObject("Offline Banner").transform;
            Root.SetParent(uiRoot, false);
            Follow = Root.gameObject.AddComponent<FollowView>();
            Follow.Distance = 1.05f;
            Follow.Height = 0.24f;
            Follow.Threshold = 30f;

            var prevBoost = Kit.OrderBoost;
            Kit.OrderBoost = prevBoost + BannerOrderBoost;
            try
            {
                var emberBorder = new Color(KitTheme.Ember.r, KitTheme.Ember.g, KitTheme.Ember.b, 0.45f);
                var pill = Kit.Panel(Root, "Pill", new Vector3(0f, 0f, 0.004f), new Vector2(W, H), H * 0.5f,
                    KitTheme.GlassTop, KitTheme.GlassBottom, emberBorder, 10, 0.25f);
                pill.Glow = new Color(KitTheme.Ember.r, KitTheme.Ember.g, KitTheme.Ember.b, 0.14f);
                pill.Apply();

                Kit.Panel(Root, "Dot", new Vector3(-W / 2f + 0.024f, 0f, 0f), new Vector2(0.009f, 0.009f), 0.0045f,
                    KitTheme.Ember, KitTheme.EmberDeep, KitTheme.Clear, 12, 0f);

                _label = Kit.Text(Root, Message, 0.0145f, new Vector3(0.012f, 0f, 0f), new Vector2(W - 0.056f, H),
                    KitTheme.Paper, TextAlignmentOptions.Left, KitFont.Ui, 12, false);
                _label.overflowMode = TextOverflowModes.Ellipsis;
            }
            finally
            {
                Kit.OrderBoost = prevBoost;
            }

            Fade = Root.gameObject.AddComponent<KitGroup>();
            Fade.Refresh();

            _monitor.OnlineChanged += OnOnlineChanged;
            SetVisible(!_monitor.IsOnline);
        }

        /// <summary>Updates the banner text.</summary>
        public void SetMessage(string message)
        {
            Message = string.IsNullOrEmpty(message) ? DefaultMessage : message;
            if (_label != null) _label.text = Message;
        }

        /// <summary>
        /// Anchors the banner directly above an active panel (disabling <see cref="FollowView"/> while anchored).
        /// Call <see cref="DetachToFollow"/> to return to free-floating <see cref="FollowView"/> mode.
        /// </summary>
        public void AttachTo(Transform anchor, Vector3 localOffset)
        {
            if (anchor == null) return;
            _anchored = true;
            Follow.enabled = false;
            Root.SetParent(anchor, false);
            Root.localPosition = localOffset;
            Root.localRotation = Quaternion.identity;
        }

        /// <summary>Returns the banner to <paramref name="uiRoot"/> with <see cref="FollowView"/> active.</summary>
        public void DetachToFollow(Transform uiRoot)
        {
            _anchored = false;
            Root.SetParent(uiRoot, false);
            Follow.enabled = true;
            if (IsVisible) Follow.Snap();
        }

        /// <summary>Polls the underlying monitor (if applicable) and synchronizes visibility.</summary>
        public void Refresh()
        {
            if (_disposed) return;
            if (_monitor is UnityNetworkMonitor unity) unity.Poll();
            SetVisible(!_monitor.IsOnline);
        }

        void OnOnlineChanged(bool online)
        {
            if (_disposed) return;
            SetVisible(!online);
        }

        void SetVisible(bool visible)
        {
            IsVisible = visible;
            Fade.Set(visible ? 1f : 0f);
            if (visible && !_anchored && Follow != null && Follow.enabled)
                Follow.Snap();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _monitor.OnlineChanged -= OnOnlineChanged;
        }
    }
}
