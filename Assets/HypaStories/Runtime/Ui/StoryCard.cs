using System;
using HypaCore;
using TMPro;
using UnityEngine;

namespace HypaStories
{
    public enum OfflineCardState
    {
        NotDownloaded,
        Downloading,
        Downloaded,
        Failed,
    }

    /// <summary>
    /// Procedural radial progress ring rendered into a small RGBA32 texture on a <see cref="KitIcon"/>,
    /// so it uses the existing <c>HypaStories/UIIcon</c> shader and fades automatically with <see cref="KitGroup"/>.
    /// </summary>
    public sealed class OfflineProgressRing : MonoBehaviour
    {
        const int TexSize = 64;
        KitIcon _icon;
        Texture2D _tex;
        Color32[] _pixels;
        int _lastSteps = -1;

        public void Init(KitIcon icon)
        {
            _icon = icon;
            _tex = new Texture2D(TexSize, TexSize, TextureFormat.RGBA32, false)
            {
                name = "OfflineProgressRing",
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
            };
            _pixels = new Color32[TexSize * TexSize];
            SetProgress(0f);
        }

        public void SetProgress(float progress01)
        {
            if (_tex == null || _icon == null) return;
            var clamped = Mathf.Clamp01(progress01);
            var steps = Mathf.RoundToInt(clamped * 100f);
            if (steps == _lastSteps) return;
            _lastSteps = steps;

            const float center = (TexSize - 1) * 0.5f;
            const float outerR = TexSize * 0.45f;
            const float innerR = TexSize * 0.29f;
            const float aa = 1.25f;
            var sweep = clamped * Mathf.PI * 2f;

            var track = (Color32)new Color(KitTheme.Dim.r, KitTheme.Dim.g, KitTheme.Dim.b, 0.30f);
            var fill = (Color32)KitTheme.Ember;

            for (var y = 0; y < TexSize; y++)
            {
                var dy = y - center;
                for (var x = 0; x < TexSize; x++)
                {
                    var dx = x - center;
                    var r = Mathf.Sqrt(dx * dx + dy * dy);
                    var ringA = Mathf.Clamp01((outerR - r) / aa) * Mathf.Clamp01((r - innerR) / aa);
                    if (ringA <= 0.001f)
                    {
                        _pixels[y * TexSize + x] = new Color32(0, 0, 0, 0);
                        continue;
                    }

                    // Clockwise from 12 o'clock (top = +y in Unity Texture2D)
                    var angle = Mathf.Atan2(dx, dy);
                    if (angle < 0f) angle += Mathf.PI * 2f;
                    var filled = clamped >= 0.999f || (clamped > 0.001f && angle <= sweep);
                    var src = filled ? fill : track;
                    _pixels[y * TexSize + x] = new Color32(src.r, src.g, src.b, (byte)Mathf.RoundToInt(src.a * ringA));
                }
            }

            _tex.SetPixels32(_pixels);
            _tex.Apply(false, false);
            _icon.Color = Color.white;
            _icon.SetIcon(_tex);
        }

        void OnDestroy()
        {
            if (_tex != null)
            {
                if (Application.isPlaying) Destroy(_tex);
                else DestroyImmediate(_tex);
            }
        }
    }

    /// <summary>
    /// One story card (port of the prototype's card.js): the art quad with the card shader (ripples, parallax, sheen, tilt
    /// under the pinch ray), the eyebrow, title, description and its button, and the pinch target. Whoever owns the card
    /// places its <see cref="Root"/> and calls <see cref="Aim"/> and <see cref="Animate"/> each frame: the campfire's row
    /// (<see cref="StoryListView"/>) and the cards over the hut's household items (<c>HutVisit</c>) are the same card.
    /// </summary>
    public sealed class StoryCard
    {
        public const float W = 0.42f, H = 0.63f;

        public readonly StoryInfo Story;
        public readonly Transform Root;
        public readonly Renderer Art;
        public readonly Collider Hit;
        public readonly KitGroup Text;
        public float Hover, HoverTarget, Reveal, Press, TiltX, TiltY;
        public Vector2 Pointer = new Vector2(0.5f, 0.35f), PointerTarget = new Vector2(0.5f, 0.35f);
        /// <summary>
        /// A picture of what the card is about (with alpha), shown instead of the story's <see cref="StoryInfo.Theme"/> art: the
        /// hut's household items. Null (the campfire's stories) keeps the theme.
        /// </summary>
        public Texture Picture;

        /// <summary>Invoked when the user activates the card's "Make available offline" control.</summary>
        public Action OnOfflineDownload;
        public OfflineCardState OfflineState { get; private set; } = OfflineCardState.NotDownloaded;
        public float OfflineProgress { get; private set; }
        public bool IsOffline { get; private set; }

        readonly MaterialPropertyBlock _mpb = new MaterialPropertyBlock();
        readonly GameObject _offlineRoot;
        readonly KitButton _offlineButton;
        readonly GameObject _progressBadge;
        readonly OfflineProgressRing _progressRing;
        readonly TextMeshPro _progressLabel;
        readonly GameObject _readyBadge;
        readonly GameObject _offlineHintBadge;

        static readonly int HoverId = Shader.PropertyToID("_Hover"), PressId = Shader.PropertyToID("_Press"), RevealId = Shader.PropertyToID("_Reveal"),
            DimId = Shader.PropertyToID("_Dim"), ThemeId = Shader.PropertyToID("_Theme"), PointerId = Shader.PropertyToID("_Pointer"),
            PictureId = Shader.PropertyToID("_Picture");
        const float PictureTheme = 2f;

        /// <summary>The material every card of a view shares (per-card values go through a property block).</summary>
        public static Material NewMaterial(StoryAssets a) => new Material(a.card) { name = "Story Card" };

        /// <param name="quad">A <see cref="W"/> x <see cref="H"/> quad, shared by the view's cards.</param>
        /// <param name="action">The button's words ("Begin story").</param>
        /// <param name="onCard">A short pinch on the card itself.</param>
        /// <param name="onButton">The button pressed.</param>
        /// <param name="onOfflineDownload">Optional callback for the card's offline download control. When null, the control starts hidden until configured.</param>
        public StoryCard(Transform parent, StoryInfo st, Material cardMat, Mesh quad, string action, string icon, Action onCard, Action onButton,
            Action onOfflineDownload = null)
        {
            Story = st;
            OnOfflineDownload = onOfflineDownload;
            Root = new GameObject("Card " + st.Id).transform;
            Root.SetParent(parent, false);
            var art = new GameObject("Art");
            art.transform.SetParent(Root, false);
            art.transform.localPosition = new Vector3(0, 0, 0.004f);
            art.AddComponent<MeshFilter>().sharedMesh = quad;
            Art = art.AddComponent<MeshRenderer>();
            Art.sharedMaterial = cardMat;
            Art.sortingOrder = 10;
            Hit = art.AddComponent<BoxCollider>();
            ((BoxCollider)Hit).size = new Vector3(W, H, 0.02f);
            var pt = art.AddComponent<PinchTarget>();
            pt.OnHover = on => HoverTarget = on ? 1f : 0f;
            pt.OnPinch = k => { if (k == PinchKind.Short) onCard?.Invoke(); };

            var text = new GameObject("Text").transform;
            text.SetParent(Root, false);
            const float x0 = -0.18f, w = 0.36f;
            var eyebrow = Kit.Text(text, st.Eyebrow.ToUpperInvariant(), 0.0125f, new Vector3(x0 + w / 2f, -0.035f, 0f), new Vector2(w, 0.02f), st.Accent,
                TextAlignmentOptions.Left, KitFont.UiBold);
            eyebrow.characterSpacing = 12f;
            Kit.Text(text, st.Title.Replace('\n', ' '), 0.04f, new Vector3(x0 + w / 2f, -0.09f, 0f), new Vector2(w, 0.09f), KitTheme.Paper,
                TextAlignmentOptions.BottomLeft, KitFont.Serif).lineSpacing = -18f;
            Kit.Text(text, st.Desc, 0.0165f, new Vector3(x0 + w / 2f, -0.18f, 0f), new Vector2(w, 0.08f), new Color(0.92f, 0.89f, 0.84f, 0.92f),
                TextAlignmentOptions.TopLeft);
            Kit.Button(text, new Vector3(0f, -0.268f, -0.002f), new Vector2(0.21f, 0.056f), action, icon, KitStyle.Primary, onButton);

            // Offline download control in the upper-right header area (clear of eyebrow/title/desc/Begin story).
            _offlineRoot = new GameObject("OfflineControl");
            _offlineRoot.transform.SetParent(text, false);
            _offlineRoot.transform.localPosition = new Vector3(0f, 0.264f, -0.002f);

            _offlineButton = Kit.Button(_offlineRoot.transform, new Vector3(0.058f, 0f, 0f), new Vector2(0.245f, 0.038f),
                "Make available offline", "chevron-down", KitStyle.Ghost, () => OnOfflineDownload?.Invoke(), null, 0.0128f);
            _offlineButton.Flat = true;

            _progressBadge = new GameObject("OfflineProgress");
            _progressBadge.transform.SetParent(_offlineRoot.transform, false);
            _progressBadge.transform.localPosition = new Vector3(0.115f, 0f, 0f);
            Kit.Panel(_progressBadge.transform, "bg", Vector3.zero, new Vector2(0.13f, 0.038f), 0.019f,
                KitTheme.GlassTop, KitTheme.GlassBottom, new Color(KitTheme.Ember.r, KitTheme.Ember.g, KitTheme.Ember.b, 0.45f), 11, 0.18f);
            var ringIcon = Kit.Icon(_progressBadge.transform, "", new Vector3(-0.038f, 0f, 0f), 0.026f, Color.white, 12);
            _progressRing = ringIcon.gameObject.AddComponent<OfflineProgressRing>();
            _progressRing.Init(ringIcon);
            _progressLabel = Kit.Text(_progressBadge.transform, "0%", 0.013f, new Vector3(0.018f, 0f, 0f), new Vector2(0.075f, 0.034f),
                KitTheme.Paper, TextAlignmentOptions.Center, KitFont.UiBold, 12, false);

            _readyBadge = new GameObject("OfflineReady");
            _readyBadge.transform.SetParent(_offlineRoot.transform, false);
            _readyBadge.transform.localPosition = new Vector3(0.098f, 0f, 0f);
            Kit.Panel(_readyBadge.transform, "bg", Vector3.zero, new Vector2(0.165f, 0.038f), 0.019f,
                KitTheme.GlassTop, KitTheme.GlassBottom, new Color(KitTheme.Ember.r, KitTheme.Ember.g, KitTheme.Ember.b, 0.55f), 11, 0.18f);
            Kit.Icon(_readyBadge.transform, "check", new Vector3(-0.058f, 0f, 0f), 0.020f, KitTheme.Ember, 12);
            Kit.Text(_readyBadge.transform, "Offline ready", 0.013f, new Vector3(0.014f, 0f, 0f), new Vector2(0.12f, 0.034f),
                KitTheme.Paper, TextAlignmentOptions.Center, KitFont.UiBold, 12, false);

            _offlineHintBadge = new GameObject("OfflineHint");
            _offlineHintBadge.transform.SetParent(_offlineRoot.transform, false);
            _offlineHintBadge.transform.localPosition = new Vector3(0.045f, 0f, 0f);
            Kit.Panel(_offlineHintBadge.transform, "bg", Vector3.zero, new Vector2(0.27f, 0.036f), 0.018f,
                KitTheme.GlassTop, KitTheme.GlassBottom, KitTheme.Hairline, 11, 0.15f);
            Kit.Text(_offlineHintBadge.transform, "Download for offline voice", 0.0125f, Vector3.zero, new Vector2(0.25f, 0.032f),
                KitTheme.Dim, TextAlignmentOptions.Center, KitFont.Ui, 12, false);

            Text = text.gameObject.AddComponent<KitGroup>();
            Text.Refresh();

            _offlineRoot.SetActive(onOfflineDownload != null);
            ApplyOfflineVisuals();
        }

        /// <summary>Updates the card's offline badge/button state.</summary>
        public void SetOfflineState(OfflineCardState state, float progress, bool isOffline)
        {
            OfflineState = state;
            OfflineProgress = Mathf.Clamp01(progress);
            IsOffline = isOffline;
            if (_offlineRoot != null) _offlineRoot.SetActive(true);
            ApplyOfflineVisuals();
        }

        void ApplyOfflineVisuals()
        {
            if (_offlineRoot == null) return;
            var showProgress = OfflineState == OfflineCardState.Downloading;
            var showReady = OfflineState == OfflineCardState.Downloaded;
            var showOfflineHint = !showProgress && !showReady && IsOffline;
            var showButton = !showProgress && !showReady && !IsOffline;

            _offlineButton.gameObject.SetActive(showButton);
            _progressBadge.SetActive(showProgress);
            _readyBadge.SetActive(showReady);
            _offlineHintBadge.SetActive(showOfflineHint);

            if (showButton)
            {
                var failed = OfflineState == OfflineCardState.Failed;
                _offlineButton.SetLabel(failed ? "Retry offline" : "Make available offline");
                _offlineButton.SetIcon(failed ? "rotate-ccw" : "chevron-down");
            }
            else if (showProgress)
            {
                _progressRing.SetProgress(OfflineProgress);
                _progressLabel.text = Mathf.RoundToInt(OfflineProgress * 100f) + "%";
            }
        }

        /// <summary>0 = hidden (melted into its light), 1 = shown.</summary>
        public void SetReveal(float v)
        {
            Reveal = v;
            Text.Set(Mathf.Clamp01(v * 1.5f - 0.3f));
        }

        /// <summary>The pointer's hit on the card, for its shader (the pinch ray stands in for the prototype's mouse).</summary>
        public void Aim(bool hasRay, Ray ray)
        {
            if (!hasRay || HoverTarget <= 0f) return;
            if (!Hit.Raycast(new Ray(ray.origin - ray.direction * 0.25f, ray.direction), out var h, 12f)) return;
            var local = Art.transform.InverseTransformPoint(h.point);
            PointerTarget = new Vector2(local.x / W + 0.5f, local.y / H + 0.5f);
        }

        /// <summary>
        /// Eases hover, pointer, press and tilt, tilts the art and feeds the shader. <paramref name="dim"/> is how far the card is
        /// from being the focused one (0 = focused, 1 = a neighbour).
        /// </summary>
        public void Animate(float dt, bool snap, float dim)
        {
            float K(float rate) => snap ? 1f : 1f - Mathf.Exp(-rate * dt);
            Hover += (HoverTarget * (1f - dim) - Hover) * K(6f);
            Pointer = Vector2.Lerp(Pointer, PointerTarget, K(10f));
            Press = Mathf.Max(0f, Press - dt * 0.8f);
            TiltX += (-(Pointer.y - 0.5f) * 0.22f * Hover - TiltX) * K(7f);
            TiltY += ((Pointer.x - 0.5f) * 0.30f * Hover - TiltY) * K(7f);
            Art.transform.localRotation = Quaternion.Euler(-TiltX * Mathf.Rad2Deg * 0.5f, TiltY * Mathf.Rad2Deg * 0.5f, 0f);

            Art.GetPropertyBlock(_mpb);
            _mpb.SetFloat(ThemeId, Picture != null ? PictureTheme : Story.Theme);
            if (Picture != null) _mpb.SetTexture(PictureId, Picture);
            _mpb.SetFloat(HoverId, Hover);
            _mpb.SetFloat(PressId, Press);
            _mpb.SetFloat(RevealId, Reveal);
            _mpb.SetFloat(DimId, dim);
            _mpb.SetVector(PointerId, new Vector4(Pointer.x, Pointer.y, 0f, 0f));
            Art.SetPropertyBlock(_mpb);
        }
    }
}
