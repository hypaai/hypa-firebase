using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HypaCore.Offline;
using NUnit.Framework;
using UnityEngine;

namespace HypaStories.Tests
{
    /// <summary>
    /// HYP-207 Scope 6: NetworkMonitor transitions, FormatBytes helpers, and OfflineSettingsView / controller delete &amp; refresh logic.
    /// </summary>
    public class OfflineUiTests
    {
        static void Run(Task task) => task.GetAwaiter().GetResult();

        sealed class FakeOfflineStorageViewModel : IOfflineStorageViewModel
        {
            public long MaxBytes { get; set; } = 300L * 1024 * 1024;
            public readonly List<OfflineStoryItem> Items = new List<OfflineStoryItem>();
            public int GetTotalCalls { get; private set; }
            public int ListCalls { get; private set; }
            public int DeleteCalls { get; private set; }
            public int DeleteAllCalls { get; private set; }
            public Exception FailNext;

            public Task<long> GetTotalBytesAsync(CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                ThrowIfFailed();
                GetTotalCalls++;
                long sum = 0;
                foreach (var item in Items) sum += item.Bytes;
                return Task.FromResult(sum);
            }

            public Task<IReadOnlyList<OfflineStoryItem>> ListDownloadedAsync(CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                ThrowIfFailed();
                ListCalls++;
                return Task.FromResult<IReadOnlyList<OfflineStoryItem>>(Items.ToArray());
            }

            public Task DeleteAsync(string storyId, string langCode, CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                ThrowIfFailed();
                DeleteCalls++;
                Items.RemoveAll(i => i.StoryId == storyId && i.LangCode == langCode);
                return Task.CompletedTask;
            }

            public Task DeleteAllAsync(CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                ThrowIfFailed();
                DeleteAllCalls++;
                Items.Clear();
                return Task.CompletedTask;
            }

            void ThrowIfFailed()
            {
                if (FailNext == null) return;
                var ex = FailNext;
                FailNext = null;
                throw ex;
            }
        }

        [TearDown]
        public void TearDown()
        {
            NetworkMonitor.Override(null);
        }

        // ---------- FakeNetworkMonitor & NetworkMonitor ----------

        [Test]
        public void FakeNetworkMonitor_FiresOnlineChangedOnlyOnTransitions()
        {
            var monitor = new FakeNetworkMonitor(initialOnline: true);
            var events = new List<bool>();
            monitor.OnlineChanged += events.Add;

            Assert.IsTrue(monitor.IsOnline);

            monitor.SetOnline(true); // no-op
            Assert.AreEqual(0, events.Count);

            monitor.SetOnline(false);
            Assert.IsFalse(monitor.IsOnline);
            Assert.AreEqual(new[] { false }, events.ToArray());

            monitor.SetOnline(false); // no-op
            Assert.AreEqual(1, events.Count);

            monitor.SetOnline(true);
            Assert.IsTrue(monitor.IsOnline);
            Assert.AreEqual(new[] { false, true }, events.ToArray());
        }

        [Test]
        public void NetworkMonitor_OverrideReplacesCurrentAndCanBeReset()
        {
            var fake = new FakeNetworkMonitor(initialOnline: false);
            NetworkMonitor.Override(fake);

            Assert.AreSame(fake, NetworkMonitor.Current);
            Assert.IsFalse(NetworkMonitor.Current.IsOnline);

            NetworkMonitor.Override(null);
            Assert.AreNotSame(fake, NetworkMonitor.Current);
            Assert.IsInstanceOf<UnityNetworkMonitor>(NetworkMonitor.Current);
        }

        [Test]
        public void UnityNetworkMonitor_PollsReachabilityAndHonorsBrowserOverride()
        {
            var reach = NetworkReachability.ReachableViaLocalAreaNetwork;
            var monitor = new UnityNetworkMonitor(() => reach);
            var events = new List<bool>();
            monitor.OnlineChanged += events.Add;

            Assert.IsTrue(monitor.IsOnline);

            // Browser goes offline (WebGL navigator.onLine = false)
            monitor.SetBrowserOnline(false);
            Assert.IsFalse(monitor.IsOnline);
            Assert.AreEqual(new[] { false }, events.ToArray());

            // Browser comes back online
            monitor.SetBrowserOnline(true);
            Assert.IsTrue(monitor.IsOnline);
            Assert.AreEqual(new[] { false, true }, events.ToArray());

            // Underlying reachability drops
            reach = NetworkReachability.NotReachable;
            Assert.IsTrue(monitor.Poll());
            Assert.IsFalse(monitor.IsOnline);
            Assert.AreEqual(new[] { false, true, false }, events.ToArray());

            // Clearing browser override while still unreachable keeps it offline
            monitor.ClearBrowserOverride();
            Assert.IsFalse(monitor.IsOnline);
            Assert.AreEqual(3, events.Count);

            // Reachability returns
            reach = NetworkReachability.ReachableViaCarrierDataNetwork;
            Assert.IsTrue(monitor.Poll());
            Assert.IsTrue(monitor.IsOnline);
            Assert.AreEqual(new[] { false, true, false, true }, events.ToArray());
        }

        // ---------- FormatBytes & usage helpers ----------

        [TestCase(-10L, "0 B")]
        [TestCase(0L, "0 B")]
        [TestCase(1L, "1 B")]
        [TestCase(512L, "512 B")]
        [TestCase(1023L, "1023 B")]
        [TestCase(1024L, "1 KB")]
        [TestCase(1536L, "1.5 KB")]
        [TestCase(1024L * 1024L, "1 MB")]
        [TestCase(44564480L, "42.5 MB")]
        [TestCase(300L * 1024L * 1024L, "300 MB")]
        [TestCase(1024L * 1024L * 1024L, "1 GB")]
        [TestCase(1610612736L, "1.5 GB")]
        public void FormatBytes_FormatsHumanReadableUnits(long bytes, string expected)
        {
            Assert.AreEqual(expected, OfflineSettingsView.FormatBytes(bytes));
        }

        [Test]
        public void FormatUsageSummary_And_UsageRatio_ComputeExpectedValues()
        {
            const long max = 300L * 1024 * 1024;
            const long used = 44564480L; // 42.5 MB

            Assert.AreEqual("42.5 MB / 300 MB used", OfflineSettingsView.FormatUsageSummary(used, max));
            Assert.AreEqual("42.5 MB used", OfflineSettingsView.FormatUsageSummary(used, 0));

            Assert.AreEqual(0f, OfflineSettingsView.UsageRatio(0, max), 1e-6f);
            Assert.AreEqual(0.5f, OfflineSettingsView.UsageRatio(max / 2, max), 1e-5f);
            Assert.AreEqual(1f, OfflineSettingsView.UsageRatio(max * 2, max), 1e-6f);
            Assert.AreEqual(0f, OfflineSettingsView.UsageRatio(used, 0), 1e-6f);
        }

        // ---------- OfflineSettingsController (view-model refresh & delete logic) ----------

        [Test]
        public void OfflineSettingsController_RefreshesDeletesSingleAndDeletesAll()
        {
            var vm = new FakeOfflineStorageViewModel { MaxBytes = 300L * 1024 * 1024 };
            vm.Items.Add(new OfflineStoryItem("seven-hot-stones", "Seven Hot Stones", "yo", "Yoruba", 10L * 1024 * 1024, true));
            vm.Items.Add(new OfflineStoryItem("eshu-crossroads", "Eshu at the Crossroads", "en", "English", 20L * 1024 * 1024, false));

            var controller = new OfflineSettingsController(vm);
            var changeCount = 0;
            controller.Changed += () => changeCount++;

            // Initial refresh
            Run(controller.RefreshAsync());
            Assert.AreEqual(30L * 1024 * 1024, controller.UsedBytes);
            Assert.AreEqual(2, controller.Items.Count);
            Assert.IsFalse(controller.IsEmpty);
            Assert.IsFalse(controller.IsBusy);
            Assert.AreEqual("30 MB / 300 MB used", controller.SummaryText);
            Assert.AreEqual(0.1f, controller.UsageFraction, 1e-5f);
            Assert.GreaterOrEqual(changeCount, 2);

            // Delete a single story-language entry -> automatically refreshes
            Run(controller.DeleteAsync("seven-hot-stones", "yo"));
            Assert.AreEqual(1, vm.DeleteCalls);
            Assert.AreEqual(1, controller.Items.Count);
            Assert.AreEqual("eshu-crossroads", controller.Items[0].StoryId);
            Assert.AreEqual(20L * 1024 * 1024, controller.UsedBytes);
            Assert.AreEqual("20 MB / 300 MB used", controller.SummaryText);

            // Delete all -> automatically refreshes to empty state
            Run(controller.DeleteAllAsync());
            Assert.AreEqual(1, vm.DeleteAllCalls);
            Assert.AreEqual(0, controller.Items.Count);
            Assert.IsTrue(controller.IsEmpty);
            Assert.AreEqual(0L, controller.UsedBytes);
            Assert.AreEqual("0 B / 300 MB used", controller.SummaryText);
            Assert.AreEqual(0f, controller.UsageFraction, 1e-6f);
        }

        [Test]
        public void OfflineSettingsController_CapturesErrorsAndClearsBusyFlag()
        {
            var vm = new FakeOfflineStorageViewModel { FailNext = new InvalidOperationException("disk full") };
            var controller = new OfflineSettingsController(vm);

            Assert.DoesNotThrow(() => Run(controller.RefreshAsync()));
            Assert.IsFalse(controller.IsBusy);
            Assert.AreEqual("disk full", controller.ErrorMessage);

            // Subsequent refresh succeeds and clears the error
            Run(controller.RefreshAsync());
            Assert.IsNull(controller.ErrorMessage);
            Assert.IsTrue(controller.IsEmpty);
        }
    }
}
