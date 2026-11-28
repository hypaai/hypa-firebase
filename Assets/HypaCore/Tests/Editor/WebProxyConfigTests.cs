using System;
using System.Collections.Generic;
using HypaCore.Hybrid;
using NUnit.Framework;

namespace HypaCore.Tests
{
    /// <summary>Which proxy a web page calls: a page on this machine or the local network uses its own origin (the emulators), never the live proxy.</summary>
    public class WebProxyConfigTests
    {
        const string Live = "https://hypa-firebase.web.app";

        [TestCase("http://localhost:5002/", "http://localhost:5002")]
        [TestCase("http://127.0.0.1:5002/circle/BCDFG", "http://127.0.0.1:5002")]
        [TestCase("http://192.168.1.20:5002/", "http://192.168.1.20:5002")]
        [TestCase("http://10.0.0.5:5002/", "http://10.0.0.5:5002")]
        [TestCase("http://172.20.10.6:5002/", "http://172.20.10.6:5002")]
        [TestCase("http://macbook.local:5002/", "http://macbook.local:5002")]
        [TestCase("http://localhost:5002/?firebase=live", "http://localhost:5002")]
        public void ALocalPage_UsesItsOwnOrigin_NotTheLiveProxy(string page, string expected)
        {
            Assert.AreEqual(expected, HypaConfig.WebProxyUrl(page, Live));
            Assert.IsTrue(new HypaConfig(expected).HasProxy, "and the config accepts it");
        }

        [Test] public void TheLiveSite_UsesTheConfiguredProxy()
            => Assert.AreEqual(Live, HypaConfig.WebProxyUrl("https://hypa-firebase.web.app/circle/BCDFG", Live));

        [Test] public void AnotherHttpsSite_WithNoProxyConfigured_UsesItsOwnOrigin()
            => Assert.AreEqual("https://preview.example", HypaConfig.WebProxyUrl("https://preview.example/x", null));

        [Test] public void APublicHttpPage_KeepsTheConfiguredProxy()
            => Assert.AreEqual(Live, HypaConfig.WebProxyUrl("http://public.example/", Live));

        [TestCase(null)]
        [TestCase("")]
        [TestCase("not a url")]
        [TestCase("file:///Users/x/index.html")]
        public void NoUsablePageUrl_KeepsTheConfiguredProxy(string page) => Assert.AreEqual(Live, HypaConfig.WebProxyUrl(page, Live));

        [TestCase("localhost", true)]
        [TestCase("127.0.0.1", true)]
        [TestCase("127.0.0.2", true)]
        [TestCase("10.1.2.3", true)]
        [TestCase("172.16.0.1", true)]
        [TestCase("172.31.255.255", true)]
        [TestCase("192.168.0.9", true)]
        [TestCase("studio.local", true)]
        [TestCase("172.32.0.1", false)]
        [TestCase("172.15.0.1", false)]
        [TestCase("8.8.8.8", false)]
        [TestCase("hypa-firebase.web.app", false)]
        [TestCase("", false)]
        [TestCase(null, false)]
        public void IsLocalHost(string host, bool expected) => Assert.AreEqual(expected, HypaConfig.IsLocalHost(host));

        [TestCase("http://192.168.1.20:5002")]
        [TestCase("http://studio.local:5002")]
        public void TheConfig_AcceptsAnHttpProxyOnTheLocalNetwork(string url) => Assert.IsTrue(new HypaConfig(url).HasProxy);

        [TestCase("http://8.8.8.8")]
        [TestCase("http://hypa-firebase.web.app")]
        public void TheConfig_StillRefusesPlainHttpOnTheInternet(string url) => Assert.Throws<ArgumentException>(() => new HypaConfig(url));
    }

    /// <summary>A host leaving keeps the room open while a friend still holds a seat, even offline (a reload), so they can come back.</summary>
    public class RoomLeaveTests
    {
        static Dictionary<string, RoomPlayer> Seats(params (string uid, bool online)[] list)
        {
            var d = new Dictionary<string, RoomPlayer>();
            foreach (var p in list) d[p.uid] = new RoomPlayer { name = p.uid, online = p.online };
            return d;
        }

        [Test] public void OthersSeated_CountsOfflineFriends()
        {
            Assert.IsTrue(RoomLeave.OthersSeated(Seats(("me", true), ("friend", false)), "me"), "a friend reloading the page");
            Assert.IsTrue(RoomLeave.OthersSeated(Seats(("me", true), ("friend", true)), "me"));
            Assert.IsFalse(RoomLeave.OthersSeated(Seats(("me", true)), "me"));
            Assert.IsFalse(RoomLeave.OthersSeated(Seats(), "me"));
            Assert.IsFalse(RoomLeave.OthersSeated(null, "me"));
            var withNull = Seats(("me", true));
            withNull["ghost"] = null;
            Assert.IsFalse(RoomLeave.OthersSeated(withNull, "me"));
        }

        FakeRoomServer _server;
        FakeRoomSync _alice, _bob;
        long _now = 1_000_000;
        static RoomPlayer Me(string n) => new RoomPlayer { name = n, platform = Platforms.Web };
        static T Run<T>(System.Threading.Tasks.Task<T> t) => t.GetAwaiter().GetResult();
        static void Run(System.Threading.Tasks.Task t) => t.GetAwaiter().GetResult();

        [SetUp] public void SetUp()
        {
            _server = new FakeRoomServer { Now = () => _now };
            _alice = new FakeRoomSync(_server, "alice");
            _bob = new FakeRoomSync(_server, "bob");
        }

        [Test] public void TheHostLeaving_WhileTheFriendIsReloading_KeepsTheRoom_AndTheFriendTakesItOnReturn()
        {
            var code = Run(_alice.CreateAsync("s1", "yo", Me("Alice")));
            Run(_bob.JoinAsync(code, Me("Bob")));
            var bobClosed = 0; _bob.Closed += () => bobClosed++;
            _server.Disconnect(code, "bob"); // Bob reloads his page
            Run(_alice.LeaveAsync());        // and Alice presses Leave meanwhile
            Assert.AreEqual(0, bobClosed, "Bob is not kicked out");

            var bobAgain = new FakeRoomSync(_server, "bob");
            var info = Run(bobAgain.JoinAsync(code, Me("Bob")));
            Assert.IsTrue(bobAgain.IsHost, "he comes back and takes the room Alice left");
            Assert.AreEqual("bob", info.host);
            Assert.AreEqual("bob", Run(new FakeRoomSync(_server, "carol").JoinAsync(code, Me("Carol"))).host, "a newcomer finds Bob hosting");
        }

        [Test] public void TheHostLeaving_Alone_StillClosesTheRoom()
        {
            var code = Run(_alice.CreateAsync("s1", "yo", Me("Alice")));
            Run(_alice.LeaveAsync());
            Assert.AreEqual(RoomError.NotFound, Assert.Throws<RoomException>(() => Run(_bob.JoinAsync(code, Me("Bob")))).Error);
        }

        [Test] public void TheHostPicksAnotherStory_AndTheGuestHearsOfIt()
        {
            var code = Run(_alice.CreateAsync("s1", "yo", Me("Alice")));
            Run(_bob.JoinAsync(code, Me("Bob")));
            RoomInfo seen = null; _bob.RoomChanged += r => seen = r;
            Run(_alice.SetStoryAsync("s2", "en"));
            Assert.AreEqual("s2", seen.storyId);
            Assert.AreEqual("en", seen.language);
            Assert.AreEqual(RoomError.NotHost, Assert.Throws<RoomException>(() => Run(_bob.SetStoryAsync("s3", "en"))).Error, "only the host picks");
        }
    }
}
