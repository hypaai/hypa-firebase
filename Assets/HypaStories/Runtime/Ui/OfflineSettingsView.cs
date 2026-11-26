using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using TMPro;
using UnityEngine;

namespace HypaStories
{
    /// <summary>
    /// Represents a single downloaded story-language entry in offline storage.
    /// </summary>
    public sealed class OfflineStoryItem
    {
        public string StoryId { get; }
        public string Title { get; }
        public string LangCode { get; }
        public string LangName { get; }
        public long Bytes { get; }
        public bool Complete { get; }

        public OfflineStoryItem(string storyId, string title, string langCode, string langName, long bytes, bool complete = true)
        {
            StoryId = storyId ?? "";
            Title = title ?? "";
            LangCode = langCode ?? "";
            LangName = langName ?? "";
            Bytes = bytes < 0 ? 0 : bytes;
            Complete = complete;
        }
    }

    /// <summary>
    /// Storage view-model contract for <see cref="OfflineSettingsView"/>.
    /// Decoupled from the concrete audio store so it wires cleanly to Scope 2's <c>IOfflineAudioStore</c> on integration.
    /// </summary>
    public interface IOfflineStorageViewModel
    {
        long MaxBytes { get; }
        Task<long> GetTotalBytesAsync(CancellationToken ct);
        Task<IReadOnlyList<OfflineStoryItem>> ListDownloadedAsync(CancellationToken ct);
        Task DeleteAsync(string storyId, string langCode, CancellationToken ct);
        Task DeleteAllAsync(CancellationToken ct);
    }

    /// <summary>
    /// Pure async state &amp; command controller for <see cref="OfflineSettingsView"/>.
    /// Handles refresh, single-item delete, and delete-all flows with serialized execution so UI tests
    /// can exercise all logic without requiring scene shaders or fonts.
    /// </summary>
    public sealed class OfflineSettingsController
    {
        readonly IOfflineStorageViewModel _model;
        readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);

        public long UsedBytes { get; private set; }
        public long MaxBytes => _model.MaxBytes;
        public IReadOnlyList<OfflineStoryItem> Items { get; private set; } = Array.Empty<OfflineStoryItem>();
        public bool IsBusy { get; private set; }
        public bool IsEmpty => Items.Count == 0;
        public string ErrorMessage { get; private set; }

        public string SummaryText => OfflineSettingsView.FormatUsageSummary(UsedBytes, MaxBytes);
        public float UsageFraction => OfflineSettingsView.UsageRatio(UsedBytes, MaxBytes);

        public event Action Changed;

        public OfflineSettingsController(IOfflineStorageViewModel model)
        {
            _model = model ?? throw new ArgumentNullException(nameof(model));
        }

        public async Task RefreshAsync(CancellationToken ct = default)
        {
            await _gate.WaitAsync(ct);
            try
            {
                IsBusy = true;
                ErrorMessage = null;
                Changed?.Invoke();

                await LoadLockedAsync(ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                ErrorMessage = e.Message;
            }
            finally
            {
                IsBusy = false;
                _gate.Release();
                Changed?.Invoke();
            }
        }

        public async Task DeleteAsync(string storyId, string langCode, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(storyId)) return;
            await _gate.WaitAsync(ct);
            try
            {
                IsBusy = true;
                ErrorMessage = null;
                Changed?.Invoke();

                await _model.DeleteAsync(storyId, langCode ?? "", ct);
                await LoadLockedAsync(ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                ErrorMessage = e.Message;
            }
            finally
            {
                IsBusy = false;
                _gate.Release();
                Changed?.Invoke();
            }
        }

        public async Task DeleteAllAsync(CancellationToken ct = default)
        {
            await _gate.WaitAsync(ct);
            try
            {
                IsBusy = true;
                ErrorMessage = null;
                Changed?.Invoke();

                await _model.DeleteAllAsync(ct);
                await LoadLockedAsync(ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                ErrorMessage = e.Message;
            }
            finally
            {
                IsBusy = false;
                _gate.Release();
                Changed?.Invoke();
            }
        }

        async Task LoadLockedAsync(CancellationToken ct)
        {
            var total = await _model.GetTotalBytesAsync(ct);
            var list = await _model.ListDownloadedAsync(ct);
            UsedBytes = total < 0 ? 0 : total;
            Items = list ?? Array.Empty<OfflineStoryItem>();
        }
    }

    /// <summary>
    /// Campfire-styled <see cref="Kit.Glass"/> overlay panel showing offline storage usage,
    /// downloaded stories with per-item Delete buttons, and a Delete All action.
    /// </summary>
    public sealed class OfflineSettingsView : IDisposable
    {
        public const string EmptyMessage = "No offline stories downloaded yet.";

        const float W = 0.68f;
        const float H = 0.52f;
        const int MaxVisibleRows = 5;
        const float RowHeight = 0.052f;
        const float RowSpacing = 0.058f;
        const int OverlayOrderBoost = 20;

        sealed class RowWidgets
        {
            public Transform Root;
            public TextMeshPro Title;
            public TextMeshPro Meta;
            public KitButton Delete;
            public OfflineStoryItem Bound;
        }

        public readonly Transform Root;
        public readonly KitGroup Fade;
        public readonly FollowView Follow;
        public readonly OfflineSettingsController Controller;

        readonly Action _onClose;
        readonly TextMeshPro _summary;
        readonly TextMeshPro _empty;
        readonly TextMeshPro _pageLabel;
        readonly KitPanel _fill;
        readonly KitButton _deleteAll;
        readonly KitButton _prevPage;
        readonly KitButton _nextPage;
        readonly List<RowWidgets> _rows = new List<RowWidgets>(MaxVisibleRows);
        readonly float _barWidth = W - 0.10f;

        CancellationTokenSource _cts;
        int _page;
        bool _disposed;

        public bool IsOpen { get; private set; }

        public OfflineSettingsView(Transform uiRoot, IOfflineStorageViewModel viewModel, Action onClose = null)
        {
            Controller = new OfflineSettingsController(viewModel);
            _onClose = onClose;

            Root = new GameObject("Offline Settings").transform;
            Root.SetParent(uiRoot, false);
            Follow = Root.gameObject.AddComponent<FollowView>();
            Follow.Distance = 0.95f;
            Follow.Height = -0.06f;
            Follow.Threshold = 32f;

            var prevBoost = Kit.OrderBoost;
            Kit.OrderBoost = prevBoost + OverlayOrderBoost;
            try
            {
                Kit.Glass(Root, "Panel", new Vector3(0f, 0f, 0.006f), new Vector2(W, H), 0.04f);

                // Header
                var kicker = Kit.Text(Root, "DOWNLOADS", 0.011f, new Vector3(-W / 2f + 0.17f, H / 2f - 0.032f, 0f),
                    new Vector2(0.26f, 0.018f), KitTheme.Ember, TextAlignmentOptions.Left, KitFont.UiBold);
                kicker.characterSpacing = 14f;

                Kit.Text(Root, "Offline Storage", 0.025f, new Vector3(-W / 2f + 0.24f, H / 2f - 0.058f, 0f),
                    new Vector2(0.40f, 0.034f), KitTheme.Paper, TextAlignmentOptions.Left, KitFont.Serif, 12, false);

                Kit.Button(Root, new Vector3(W / 2f - 0.048f, H / 2f - 0.048f, 0f), new Vector2(0.048f, 0.048f),
                    null, "x", KitStyle.Ghost, Close);

                Kit.Panel(Root, "Rule", new Vector3(0f, H / 2f - 0.088f, 0.002f), new Vector2(W - 0.08f, 0.0012f), 0.0006f,
                    KitTheme.Hairline, KitTheme.Hairline, KitTheme.Clear, 11, 0f);

                // Storage summary + bar
                var barY = H / 2f - 0.128f;
                _summary = Kit.Text(Root, Controller.SummaryText, 0.0145f, new Vector3(0f, barY + 0.018f, 0f),
                    new Vector2(_barWidth, 0.022f), KitTheme.Dim, TextAlignmentOptions.Left, KitFont.Ui, 12, false);

                Kit.Panel(Root, "StorageTrack", new Vector3(0f, barY, 0.002f), new Vector2(_barWidth, 0.008f), 0.004f,
                    new Color(1f, 1f, 1f, 0.12f), new Color(1f, 1f, 1f, 0.12f), KitTheme.Clear, 11, 0f);
                _fill = Kit.Panel(Root, "StorageFill", new Vector3(-_barWidth / 2f, barY, 0f), new Vector2(0.008f, 0.008f), 0.004f,
                    KitTheme.Ember, KitTheme.EmberDeep, KitTheme.Clear, 12, 0f);

                // Story list rows
                var listTopY = H / 2f - 0.175f;
                for (var i = 0; i < MaxVisibleRows; i++)
                {
                    var rowRoot = new GameObject("Row " + i).transform;
                    rowRoot.SetParent(Root, false);
                    rowRoot.localPosition = new Vector3(0f, listTopY - i * RowSpacing, 0f);

                    Kit.Panel(rowRoot, "RowBg", new Vector3(0f, 0f, 0.003f), new Vector2(W - 0.08f, RowHeight), 0.014f,
                        KitTheme.GhostTop, KitTheme.GhostBottom, KitTheme.Hairline, 11, 0f);

                    var title = Kit.Text(rowRoot, "", 0.0155f, new Vector3(-0.065f, 0.009f, 0f),
                        new Vector2(W - 0.24f, 0.022f), KitTheme.Paper, TextAlignmentOptions.Left, KitFont.UiBold, 12, false);
                    title.overflowMode = TextOverflowModes.Ellipsis;

                    var meta = Kit.Text(rowRoot, "", 0.0125f, new Vector3(-0.065f, -0.011f, 0f),
                        new Vector2(W - 0.24f, 0.02f), KitTheme.Dim, TextAlignmentOptions.Left, KitFont.Ui, 12, false);
                    meta.overflowMode = TextOverflowModes.Ellipsis;

                    RowWidgets row = null;
                    var del = Kit.Button(rowRoot, new Vector3(W / 2f - 0.105f, 0f, 0f), new Vector2(0.098f, 0.034f),
                        "Delete", null, KitStyle.Ghost, () => OnDeleteRow(row), null, 0.0135f);

                    row = new RowWidgets { Root = rowRoot, Title = title, Meta = meta, Delete = del };
                    rowRoot.gameObject.SetActive(false);
                    _rows.Add(row);
                }

                // Empty state
                _empty = Kit.Text(Root, EmptyMessage, 0.018f, new Vector3(0f, -0.02f, 0f),
                    new Vector2(W - 0.12f, 0.05f), KitTheme.Faint, TextAlignmentOptions.Center, KitFont.SerifItalic);

                // Pagination (shown only when > MaxVisibleRows)
                var footY = -H / 2f + 0.044f;
                _prevPage = Kit.Button(Root, new Vector3(-W / 2f + 0.065f, footY, 0f), new Vector2(0.042f, 0.042f),
                    null, "chevron-left", KitStyle.Ghost, () => SetPage(_page - 1));
                _nextPage = Kit.Button(Root, new Vector3(W / 2f - 0.065f, footY, 0f), new Vector2(0.042f, 0.042f),
                    null, "chevron-right", KitStyle.Ghost, () => SetPage(_page + 1));
                _pageLabel = Kit.Text(Root, "", 0.012f, new Vector3(0f, footY + 0.036f, 0f),
                    new Vector2(0.18f, 0.02f), KitTheme.Dim, TextAlignmentOptions.Center, KitFont.Ui, 12, false);

                // Delete all footer button
                _deleteAll = Kit.Button(Root, new Vector3(0f, footY, 0f), new Vector2(0.34f, 0.044f),
                    "Delete all offline stories", null, KitStyle.Ghost, OnDeleteAll, null, 0.0145f);
            }
            finally
            {
                Kit.OrderBoost = prevBoost;
            }

            Fade = Root.gameObject.AddComponent<KitGroup>();
            Fade.Refresh();
            Fade.Set(0f);

            Controller.Changed += Render;
            Render();
        }

        /// <summary>Opens the overlay, snaps it into view, and triggers an asynchronous refresh.</summary>
        public void Open()
        {
            if (_disposed) return;
            IsOpen = true;
            _page = 0;
            Fade.Set(1f);
            Follow.Snap();
            _ = RefreshSafeAsync();
        }

        /// <summary>Closes the overlay and cancels any pending refresh or delete operation.</summary>
        public void Close()
        {
            if (!IsOpen) return;
            IsOpen = false;
            CancelPending();
            Fade.Set(0f);
            _onClose?.Invoke();
        }

        /// <summary>Refreshes storage usage and downloaded story list asynchronously.</summary>
        public Task RefreshAsync(CancellationToken ct = default) => Controller.RefreshAsync(ct);

        /// <summary>Deletes a single downloaded story-language entry and refreshes.</summary>
        public Task DeleteItemAsync(string storyId, string langCode, CancellationToken ct = default)
            => Controller.DeleteAsync(storyId, langCode, ct);

        /// <summary>Deletes all downloaded offline stories and refreshes.</summary>
        public Task DeleteAllAsync(CancellationToken ct = default) => Controller.DeleteAllAsync(ct);

        void OnDeleteRow(RowWidgets row)
        {
            if (row == null || row.Bound == null || Controller.IsBusy) return;
            _ = RunSafeAsync(ct => Controller.DeleteAsync(row.Bound.StoryId, row.Bound.LangCode, ct));
        }

        void OnDeleteAll()
        {
            if (Controller.IsEmpty || Controller.IsBusy) return;
            _ = RunSafeAsync(ct => Controller.DeleteAllAsync(ct));
        }

        void SetPage(int page)
        {
            var pages = PageCount();
            _page = Mathf.Clamp(page, 0, Mathf.Max(0, pages - 1));
            Render();
        }

        int PageCount() => Controller.Items.Count == 0 ? 1 : (Controller.Items.Count + MaxVisibleRows - 1) / MaxVisibleRows;

        async Task RefreshSafeAsync()
        {
            await RunSafeAsync(ct => Controller.RefreshAsync(ct));
        }

        async Task RunSafeAsync(Func<CancellationToken, Task> work)
        {
            CancelPending();
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            try
            {
                await work(ct);
            }
            catch (OperationCanceledException) { }
            catch (Exception e)
            {
                Debug.LogWarning("Hypa Stories: offline settings action failed: " + e.Message);
            }
        }

        void CancelPending()
        {
            if (_cts == null) return;
            try { _cts.Cancel(); }
            catch (ObjectDisposedException) { }
            _cts.Dispose();
            _cts = null;
        }

        void Render()
        {
            if (_disposed || Root == null) return;

            var items = Controller.Items;
            var pages = PageCount();
            if (_page >= pages) _page = Math.Max(0, pages - 1);

            _summary.text = string.IsNullOrEmpty(Controller.ErrorMessage)
                ? Controller.SummaryText
                : $"{Controller.SummaryText} · {Controller.ErrorMessage}";

            var ratio = Controller.UsageFraction;
            var fillW = ratio > 0f ? Mathf.Max(_barWidth * ratio, 0.008f) : 0.0001f;
            _fill.gameObject.SetActive(ratio > 0f);
            _fill.transform.localPosition = new Vector3(-_barWidth / 2f + fillW / 2f, _fill.transform.localPosition.y, 0f);
            _fill.Resize(new Vector2(fillW, 0.008f));

            var start = _page * MaxVisibleRows;
            for (var i = 0; i < _rows.Count; i++)
            {
                var row = _rows[i];
                var idx = start + i;
                var show = idx < items.Count;
                row.Root.gameObject.SetActive(show);
                if (!show)
                {
                    row.Bound = null;
                    continue;
                }
                var item = items[idx];
                row.Bound = item;
                row.Title.text = string.IsNullOrEmpty(item.Title) ? item.StoryId : item.Title.Replace('\n', ' ');
                var lang = string.IsNullOrEmpty(item.LangName) ? item.LangCode : item.LangName;
                var suffix = item.Complete ? "" : " · Incomplete";
                row.Meta.text = $"{lang} · {FormatBytes(item.Bytes)}{suffix}";
                row.Delete.Style = Controller.IsBusy ? KitStyle.Dim : KitStyle.Ghost;
            }

            _empty.gameObject.SetActive(items.Count == 0);
            _deleteAll.Style = (items.Count == 0 || Controller.IsBusy) ? KitStyle.Dim : KitStyle.Ghost;

            var showPaging = pages > 1;
            _prevPage.gameObject.SetActive(showPaging && _page > 0);
            _nextPage.gameObject.SetActive(showPaging && _page < pages - 1);
            _pageLabel.gameObject.SetActive(showPaging);
            if (showPaging) _pageLabel.text = $"Page {_page + 1} / {pages}";

            Fade.Refresh();
            if (IsOpen) Fade.Set(1f);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Controller.Changed -= Render;
            CancelPending();
        }

        // ---------- pure formatting helpers ----------

        /// <summary>Formats a byte count in human-readable units (B, KB, MB, GB) using invariant culture.</summary>
        public static string FormatBytes(long bytes)
        {
            if (bytes <= 0) return "0 B";
            const double kb = 1024d;
            const double mb = kb * 1024d;
            const double gb = mb * 1024d;

            if (bytes < 1024L)
                return bytes.ToString(CultureInfo.InvariantCulture) + " B";
            if (bytes < 1024L * 1024L)
                return (bytes / kb).ToString("0.#", CultureInfo.InvariantCulture) + " KB";
            if (bytes < 1024L * 1024L * 1024L)
                return (bytes / mb).ToString("0.#", CultureInfo.InvariantCulture) + " MB";
            return (bytes / gb).ToString("0.#", CultureInfo.InvariantCulture) + " GB";
        }

        /// <summary>Formats the storage usage summary line, e.g. <c>"42.5 MB / 300 MB used"</c>.</summary>
        public static string FormatUsageSummary(long usedBytes, long maxBytes)
        {
            var used = FormatBytes(usedBytes);
            return maxBytes > 0 ? $"{used} / {FormatBytes(maxBytes)} used" : $"{used} used";
        }

        /// <summary>Returns the clamped [0, 1] storage fill ratio.</summary>
        public static float UsageRatio(long usedBytes, long maxBytes)
        {
            if (maxBytes <= 0 || usedBytes <= 0) return 0f;
            var r = (double)usedBytes / maxBytes;
            if (r >= 1d) return 1f;
            return (float)r;
        }
    }
}
