using System.Collections.Generic;
using HypaCore.Offline;
using NUnit.Framework;
using UnityEngine;

namespace HypaStories.Tests
{
    /// <summary>
    /// HYP-207: NetworkMonitor connectivity transition tests.
    /// </summary>
    public class OfflineUiTests
    {
        [TearDown]
        public void TearDown()
        {
            NetworkMonitor.Override(null);
        }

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
    }
}
