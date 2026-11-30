using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HypaCore.Hybrid;
using HypaCore.Hybrid.Web;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace HypaCore.Tests
{
    /// <summary>
    /// <see cref="WebRoomSync"/> takes who it is in the room from firebase-bridge.js (the player, or the circle identity it fell
    /// back to), uses that uid for everything in the room, and keeps the account it stands for.
    /// </summary>
    public class WebRoomIdentityTests
    {
        readonly List<(string method, JToken args)> _calls = new List<(string, JToken)>();
        /// <summary>The JS side: an answer (ok value, or an error code) for each call.</summary>
        Func<string, JToken, (JToken ok, string err)> _js;
        SynchronizationContext _context;
        FakeAuth _auth;
        WebRoomSync _room;

        static readonly RoomPlayer Ada = new RoomPlayer { name = "Ada", platform = Platforms.Web };

        [SetUp] public void SetUp()
        {
            _context = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(null);
            _calls.Clear();
            WebBridge.Send = (id, method, args) =>
            {
                var parsed = JToken.Parse(args);
                _calls.Add((method, parsed));
                var (ok, err) = _js(method, parsed);
                var msg = err == null ? new JObject { ["kind"] = "ok", ["value"] = ok } : new JObject { ["kind"] = "err", ["code"] = err, ["message"] = "failed" };
                msg["id"] = id;
                WebBridge.Receive(msg.ToString());
            };
            WebBridge.Cancel = _ => { };
            _auth = new FakeAuth();
            _auth.SignInAnonymouslyAsync().GetAwaiter().GetResult(); // "fake-uid": the player's own uid
            _room = new WebRoomSync(_auth);
            _js = (m, a) => (null, null);
        }

        [TearDown] public void TearDown() { WebBridge.ResetForTests(); SynchronizationContext.SetSynchronizationContext(_context); }

        static T Run<T>(Task<T> t) => t.GetAwaiter().GetResult();
        static void Run(Task t) => t.GetAwaiter().GetResult();
        static void Event(string name, JToken value) => WebBridge.Receive(new JObject { ["id"] = 0, ["kind"] = "event", ["name"] = name, ["value"] = value }.ToString());
        int Count(string method) => _calls.Count(c => c.method == method);

        static JObject Identity(string uid, string account, string type, bool fallback, string reason = null)
            => new JObject { ["uid"] = uid, ["account"] = account, ["accountType"] = type, ["fallback"] = fallback, ["reason"] = reason };

        static JObject Created(string code, JObject identity) => new JObject
        {
            ["code"] = code, ["uid"] = (string)identity["uid"], ["identity"] = identity, ["host"] = (string)identity["uid"],
            ["storyId"] = "s1", ["language"] = "yo", ["state"] = "lobby", ["createdAt"] = 1,
        };

        static JObject Joined(JObject identity, string host = "friend", int seat = 1) => new JObject
        {
            ["uid"] = (string)identity["uid"], ["identity"] = identity, ["seat"] = seat,
            ["info"] = new JObject { ["host"] = host, ["storyId"] = "s1", ["language"] = "yo", ["state"] = "lobby", ["createdAt"] = 1 },
        };

        // ---------- create ----------

        [Test] public void Create_AsThePlayer_TracesToThemselves()
        {
            _js = (m, a) => m == "roomCreate" ? (Created((string)a["code"], Identity("fake-uid", "fake-uid", "linked", false)), null) : (null, null);
            var code = Run(_room.CreateAsync("s1", "yo", Ada));
            Assert.AreEqual(code, _room.Code);
            Assert.AreEqual("fake-uid", _room.Uid);
            Assert.IsFalse(_room.Identity.Fallback);
            Assert.AreEqual(RoomAccountTypes.Linked, _room.Identity.AccountType);
            Assert.IsTrue(_room.IsHost);
        }

        [Test] public void Create_AsTheCircleIdentity_IsHost_AndTracesToTheAccount()
        {
            _js = (m, a) => m == "roomCreate" ? (Created("ZXCVB", Identity("circle-1", "fake-uid", "anonymous", true, "token_failed")), null) : (null, null);
            var code = Run(_room.CreateAsync("s1", "yo", Ada));
            Assert.AreEqual("ZXCVB", code, "a retry as the circle identity takes the bridge's fresh code");
            Assert.AreEqual("ZXCVB", _room.Code);
            Assert.AreEqual("circle-1", _room.Uid);
            Assert.AreNotEqual(_auth.Uid, _room.Uid);
            Assert.IsTrue(_room.IsHost, "host by the room's uid, not the auth's");
            var id = _room.Identity;
            Assert.IsTrue(id.Fallback);
            Assert.AreEqual("fake-uid", id.Account);
            Assert.AreEqual(RoomAccountTypes.Anonymous, id.AccountType);
            Assert.AreEqual(RoomFallbackReasons.TokenFailed, id.Reason);
        }

        [Test] public void Create_ForNoAccount_IsNone()
        {
            _js = (m, a) => (Created("ZXCVB", Identity("circle-1", null, "none", true, "no_sign_in")), null);
            Run(_room.CreateAsync("s1", "yo", Ada));
            Assert.IsNull(_room.Identity.Account);
            Assert.AreEqual(RoomAccountTypes.None, _room.Identity.AccountType);
        }

        [Test] public void Create_DoesNotSignInFirst_TheBridgePicksTheIdentity()
        {
            _js = (m, a) => (Created((string)a["code"], Identity("fake-uid", "fake-uid", "anonymous", false)), null);
            Run(_room.CreateAsync("s1", "yo", Ada));
            Assert.AreEqual(0, Count("signIn"), "a sign-in that fails must not stop the circle before the bridge tries");
        }

        [Test] public void Create_ATakenCode_TriesAnother()
        {
            var tries = 0;
            _js = (m, a) => ++tries < 3 ? (null, "taken") : (Created((string)a["code"], Identity("fake-uid", "fake-uid", "anonymous", false)), null);
            Run(_room.CreateAsync("s1", "yo", Ada));
            Assert.AreEqual(3, Count("roomCreate"));
            Assert.AreEqual(3, _calls.Select(c => (string)c.args["code"]).Distinct().Count());
        }

        [Test] public void Create_FiveTakenCodes_GivesUp()
        {
            _js = (m, a) => (null, "taken");
            Assert.AreEqual("taken", Assert.Throws<WebBridgeException>(() => Run(_room.CreateAsync("s1", "yo", Ada))).Code);
            Assert.AreEqual(5, Count("roomCreate"));
            Assert.IsNull(_room.Code);
        }

        [TestCase("denied")]
        [TestCase("timeout")]
        [TestCase("not_configured")]
        public void Create_WhenEvenTheCircleIdentityFails_ReportsIt_AndIsNotInARoom(string code)
        {
            _js = (m, a) => (null, code);
            Assert.AreEqual(code, Assert.Throws<WebBridgeException>(() => Run(_room.CreateAsync("s1", "yo", Ada))).Code);
            Assert.AreEqual(1, Count("roomCreate"), "only a taken code is worth another code");
            Assert.IsNull(_room.Code);
            Assert.IsNull(_room.Identity);
        }

        [Test] public void Create_WithAnOlderBridge_FallsBackToWhatItSent()
        {
            _js = (m, a) => (new JObject { ["host"] = "the-host" }, null);
            Run(_room.CreateAsync("s1", "yo", Ada));
            Assert.AreEqual("the-host", _room.Uid);
            Assert.AreEqual(RoomAccountTypes.Unknown, _room.Identity.AccountType);
        }

        [Test] public void Create_WithAnUnknownAccountType_IsUnknown()
        {
            _js = (m, a) => (Created("ZXCVB", Identity("circle-1", "fake-uid", "superuser", true, "refused")), null);
            Run(_room.CreateAsync("s1", "yo", Ada));
            Assert.AreEqual(RoomAccountTypes.Unknown, _room.Identity.AccountType);
        }

        [Test] public void Create_Twice_IsRefused()
        {
            _js = (m, a) => (Created((string)a["code"], Identity("fake-uid", "fake-uid", "anonymous", false)), null);
            Run(_room.CreateAsync("s1", "yo", Ada));
            Assert.Throws<InvalidOperationException>(() => Run(_room.CreateAsync("s1", "yo", Ada)));
        }

        [Test] public void Identity_IsACopy()
        {
            _js = (m, a) => (Created((string)a["code"], Identity("fake-uid", "fake-uid", "anonymous", false)), null);
            Run(_room.CreateAsync("s1", "yo", Ada));
            _room.Identity.Uid = "tampered";
            Assert.AreEqual("fake-uid", _room.Uid);
        }

        // ---------- join ----------

        [Test] public void Join_AsTheCircleIdentity_IsAGuest_UntilTheRoomIsHandedToIt()
        {
            _js = (m, a) => m == "roomJoin" ? (Joined(Identity("circle-1", "fake-uid", "linked", true, "refused")), null) : (null, null);
            var info = Run(_room.JoinAsync("hjklm", Ada));
            Assert.AreEqual("HJKLM", _room.Code);
            Assert.AreEqual("friend", info.host);
            Assert.AreEqual("circle-1", _room.Uid);
            Assert.AreEqual("fake-uid", _room.Identity.Account);
            Assert.IsFalse(_room.IsHost);

            Event("roomHost", "circle-1");
            Assert.IsTrue(_room.IsHost);
        }

        [TestCase("not_found", RoomError.NotFound)]
        [TestCase("full", RoomError.Full)]
        [TestCase("expired", RoomError.Expired)]
        public void Join_RoomErrors_AreRoomErrors(string code, RoomError error)
        {
            _js = (m, a) => (null, code);
            Assert.AreEqual(error, Assert.Throws<RoomException>(() => Run(_room.JoinAsync("HJKLM", Ada))).Error);
            Assert.IsNull(_room.Code);
        }

        [Test] public void Join_RefusedEvenAsTheCircleIdentity_IsAConnectionProblem_NotAMissingRoom()
        {
            _js = (m, a) => (null, "denied");
            Assert.AreEqual("denied", Assert.Throws<WebBridgeException>(() => Run(_room.JoinAsync("HJKLM", Ada))).Code);
        }

        [Test] public void Join_ACodeThatCantBeOne_NeverReachesTheBridge()
        {
            Assert.AreEqual(RoomError.NotFound, Assert.Throws<RoomException>(() => Run(_room.JoinAsync("AEIOU", Ada))).Error);
            Assert.AreEqual(0, _calls.Count);
        }

        // ---------- the room's uid, everywhere ----------

        void JoinAsCircle() { _js = (m, a) => m == "roomJoin" ? (Joined(Identity("circle-1", "fake-uid", "anonymous", true, "token_failed")), null) : (null, null); Run(_room.JoinAsync("HJKLM", Ada)); }

        [Test] public void OwnPoses_AreIgnoredByTheRoomsUid_OthersArrive()
        {
            JoinAsCircle();
            var seen = new List<string>();
            _room.PoseReceived += (uid, _) => seen.Add(uid);
            var pose = new JObject { ["h"] = new JArray(0, 1.6, 0, 0, 0, 0, 1), ["t"] = 5 };
            Event("roomPoses", new JObject { ["circle-1"] = pose, ["fake-uid"] = pose.DeepClone(), ["friend"] = pose.DeepClone() });
            CollectionAssert.DoesNotContain(seen, "circle-1");
            CollectionAssert.Contains(seen, "friend");
            CollectionAssert.Contains(seen, "fake-uid", "the auth uid is just another uid in this room");
        }

        [Test] public void Handover_IsTakenByTheRoomsUid()
        {
            JoinAsCircle();
            Event("roomPlayers", new JObject
            {
                ["friend"] = new JObject { ["name"] = "F", ["platform"] = "web", ["seat"] = 0, ["online"] = false },
                ["circle-1"] = new JObject { ["name"] = "Ada", ["platform"] = "web", ["seat"] = 1, ["online"] = true },
            });
            Assert.AreEqual(1, Count("roomTakeOver"));
        }

        [Test] public void Leaving_AloneAsTheCircleHost_ClosesTheRoom()
        {
            _js = (m, a) => m == "roomCreate" ? (Created("ZXCVB", Identity("circle-1", "fake-uid", "anonymous", true, "token_failed")), null) : (null, null);
            Run(_room.CreateAsync("s1", "yo", Ada));
            Event("roomPlayers", new JObject { ["circle-1"] = new JObject { ["name"] = "Ada", ["platform"] = "web", ["seat"] = 0, ["online"] = true } });
            Run(_room.LeaveAsync());
            Assert.AreEqual(true, (bool)_calls.Last(c => c.method == "roomLeave").args["closeRoom"]);
        }

        [Test] public void EarlyRoomEvents_DuringACircleJoin_AreKept()
        {
            var players = new List<IReadOnlyDictionary<string, RoomPlayer>>();
            _room.PlayersChanged += players.Add;
            _js = (m, a) =>
            {
                if (m != "roomJoin") return (null, null);
                // the JS listeners fire while roomJoin is still running
                Event("roomPlayers", new JObject
                {
                    ["friend"] = new JObject { ["name"] = "F", ["platform"] = "web", ["seat"] = 0, ["online"] = true },
                    ["circle-1"] = new JObject { ["name"] = "Ada", ["platform"] = "web", ["seat"] = 1, ["online"] = true },
                });
                return (Joined(Identity("circle-1", "fake-uid", "anonymous", true, "token_failed")), null);
            };
            Run(_room.JoinAsync("HJKLM", Ada));
            Assert.AreEqual(1, players.Count);
            Assert.IsTrue(players[0].ContainsKey("circle-1"));
        }

        // ---------- leaving and coming back ----------

        static JObject Seated(params (string uid, int seat, bool online)[] list)
        {
            var o = new JObject();
            foreach (var p in list) o[p.uid] = new JObject { ["name"] = p.uid, ["platform"] = "web", ["seat"] = p.seat, ["online"] = p.online };
            return o;
        }

        void JoinWithFriend()
        {
            _js = (m, a) =>
            {
                if (m != "roomJoin") return (null, null);
                Event("roomPlayers", Seated(("friend", 0, true), ("fake-uid", 1, true)));
                return (Joined(Identity("fake-uid", "fake-uid", "anonymous", false)), null);
            };
            Run(_room.JoinAsync("HJKLM", Ada));
        }

        [Test] public void Rejoining_SeesTheFriendAgain_EvenThoughNothingChangedWhileAway()
        {
            JoinWithFriend();
            Run(_room.LeaveAsync());
            Assert.IsNull(_room.Code);

            var seen = new List<IReadOnlyDictionary<string, RoomPlayer>>();
            _room.PlayersChanged += seen.Add; // a new session subscribes for the new visit
            JoinWithFriend(); // the very same players as before
            Assert.AreEqual(1, seen.Count, "the players are news to the new visit (before the fix, nothing was raised)");
            Assert.IsTrue(seen[0].ContainsKey("friend"));
        }

        [Test] public void Rejoining_AfterTheRoomClosedUnderYou_StartsFresh()
        {
            JoinWithFriend();
            var closed = 0;
            _room.Closed += () => closed++;
            Event("roomClosed", null);
            Assert.AreEqual(1, closed);
            Assert.IsNull(_room.Code);
            Assert.IsFalse(_room.IsHost);

            var seen = 0;
            _room.PlayersChanged += _ => seen++;
            JoinWithFriend();
            Assert.AreEqual(1, seen);
        }

        [Test] public void Rejoining_GetsTheFriendsPosesAgain()
        {
            JoinWithFriend();
            var pose = new JObject { ["h"] = new JArray(0, 1.6, 0, 0, 0, 0, 1), ["t"] = 500 };
            var seen = 0;
            _room.PoseReceived += (uid, _) => seen++;
            Event("roomPoses", new JObject { ["friend"] = pose });
            Assert.AreEqual(1, seen);
            Run(_room.LeaveAsync());
            JoinWithFriend();
            Event("roomPoses", new JObject { ["friend"] = pose.DeepClone() }); // the last pose the room holds, replayed on join
            Assert.AreEqual(2, seen, "the replayed pose places the friend at once on the new visit");
        }

        [Test] public void Leaving_TellsTheBridgeToKeepTheRoom_WhenAFriendStays()
        {
            _js = (m, a) =>
            {
                if (m != "roomCreate") return (null, null);
                return (Created("ZXCVB", Identity("fake-uid", "fake-uid", "anonymous", false)), null);
            };
            Run(_room.CreateAsync("s1", "yo", Ada));
            Event("roomPlayers", Seated(("fake-uid", 0, true), ("friend", 1, true)));
            Run(_room.LeaveAsync());
            Assert.AreEqual(false, (bool)_calls.Last(c => c.method == "roomLeave").args["closeRoom"], "the friend takes the room, and you can come back");
        }

        [Test] public void AfterLeaving_TheOldRoomsEventsAreIgnored()
        {
            JoinWithFriend();
            Run(_room.LeaveAsync());
            var raised = 0;
            _room.PlayersChanged += _ => raised++;
            _room.RoomChanged += _ => raised++;
            Event("roomPlayers", Seated(("friend", 0, true)));
            Event("roomHost", "friend");
            Assert.AreEqual(0, raised);
            Assert.AreEqual(0, Count("roomTakeOver"));
        }

        // ---------- the host picks the story; leaving keeps the room for a friend who is away ----------

        void HostWithFriend(bool friendOnline)
        {
            _js = (m, a) => m == "roomCreate" ? (Created("ZXCVB", Identity("fake-uid", "fake-uid", "anonymous", false)), null) : (null, null);
            Run(_room.CreateAsync("s1", "yo", Ada));
            Event("roomPlayers", Seated(("fake-uid", 0, true), ("friend", 1, friendOnline)));
        }

        [Test] public void Leaving_AsHost_WhileTheFriendIsReloading_KeepsTheRoom()
        {
            HostWithFriend(friendOnline: false);
            Run(_room.LeaveAsync());
            Assert.AreEqual(false, (bool)_calls.Last(c => c.method == "roomLeave").args["closeRoom"], "the friend can come back and take it");
        }

        [Test] public void SetStory_AsHost_TellsTheBridge()
        {
            HostWithFriend(friendOnline: true);
            Run(_room.SetStoryAsync("drum", "en"));
            var call = _calls.Last(c => c.method == "roomSetStory");
            Assert.AreEqual("drum", (string)call.args["storyId"]);
            Assert.AreEqual("en", (string)call.args["language"]);
        }

        [Test] public void SetStory_AsAGuest_IsRefused()
        {
            JoinWithFriend();
            Assert.AreEqual(RoomError.NotHost, Assert.Throws<RoomException>(() => Run(_room.SetStoryAsync("drum", "en"))).Error);
            Assert.AreEqual(0, Count("roomSetStory"));
        }

        [Test] public void TheHostsNewStory_ReachesTheGuest()
        {
            JoinWithFriend();
            var seen = new List<RoomInfo>();
            _room.RoomChanged += seen.Add;
            Event("roomStory", "drum");
            Event("roomLanguage", "en");
            Event("roomStory", "drum"); // the same again: no news
            Assert.AreEqual(2, seen.Count);
            Assert.AreEqual("drum", seen[1].storyId);
            Assert.AreEqual("en", seen[1].language);
        }
    }

    /// <summary>The contract types for who is in a room.</summary>
    public class RoomIdentityContractTests
    {
        [Test] public void Own_IsTheAccountItself()
        {
            var id = RoomIdentity.Own("u1", RoomAccountTypes.Linked);
            Assert.AreEqual("u1", id.Account);
            Assert.IsFalse(id.Fallback);
            Assert.IsNull(id.Reason);
            Assert.AreEqual(RoomAccountTypes.Unknown, RoomIdentity.Own("u1", null).AccountType);
        }

        [Test] public void Circle_WithNoAccount_IsNone_WhateverTheTypeSaid()
        {
            var id = RoomIdentity.Circle("c1", "", RoomAccountTypes.Linked, RoomFallbackReasons.NoSignIn);
            Assert.IsNull(id.Account);
            Assert.AreEqual(RoomAccountTypes.None, id.AccountType);
            Assert.IsTrue(id.Fallback);
            Assert.AreEqual(RoomAccountTypes.Unknown, RoomIdentity.Circle("c1", "u1", null, RoomFallbackReasons.Refused).AccountType);
        }

        [Test] public void ToString_NamesUidsAndReason_ForTheLogs()
        {
            Assert.AreEqual("circle identity c1 for u1 (anonymous, token_failed)", RoomIdentity.Circle("c1", "u1", "anonymous", "token_failed").ToString());
            Assert.AreEqual("circle identity c1 for no account (none, no_sign_in)", RoomIdentity.Circle("c1", null, "anonymous", "no_sign_in").ToString());
            Assert.AreEqual("u1 (linked)", RoomIdentity.Own("u1", "linked").ToString());
        }

        [TestCase("anonymous", RoomAccountTypes.Anonymous)]
        [TestCase("google.com", RoomAccountTypes.Linked)]
        [TestCase("custom", RoomAccountTypes.Linked)]
        [TestCase("", RoomAccountTypes.Unknown)]
        [TestCase(null, RoomAccountTypes.Unknown)]
        public void AccountType_FromProvider(string provider, string expected) => Assert.AreEqual(expected, RoomAccountTypes.FromProvider(provider));

        [Test] public void TheValuesMatchTheDatabaseRules()
        {
            var rules = System.IO.File.ReadAllText(System.IO.Path.Combine(UnityEngine.Application.dataPath, "../firebase/database.rules.json"));
            foreach (var t in new[] { RoomAccountTypes.Anonymous, RoomAccountTypes.Linked, RoomAccountTypes.None, RoomAccountTypes.Unknown })
                StringAssert.Contains(t, rules);
            StringAssert.Contains("^(anonymous|linked|none|unknown)$", rules);
            StringAssert.Contains("^(no_sign_in|token_failed|token_timeout|refused|write_timeout)$", rules);
            StringAssert.Contains("\"" + CircleLinks.Path + "\"", rules);
            Assert.IsTrue(RoomFallbackReasons.Valid("write_timeout"));
            Assert.IsFalse(RoomFallbackReasons.Valid("bored"));
            Assert.IsFalse(RoomAccountTypes.Valid("admin"));
        }
    }
}
