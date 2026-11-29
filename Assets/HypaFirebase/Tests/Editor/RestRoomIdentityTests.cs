using System;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using HypaCore.Hybrid;
using HypaFirebase.Rest;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace HypaFirebase.Tests
{
    /// <summary>
    /// <see cref="RestRoomSync"/> against an in-memory database: the circle is made whatever happens to the player's token, and
    /// every circle identity is traced to the player's account in <c>circleLinks</c>.
    /// </summary>
    public class RestRoomIdentityTests
    {
        static T Run<T>(Task<T> t) => t.GetAwaiter().GetResult();
        static void Run(Task t) => t.GetAwaiter().GetResult();
        static void ExpectWarning(string pattern) => LogAssert.Expect(LogType.Warning, new Regex(pattern));

        FakeUserAuth _user;
        FakeCircles _circles;
        FakeRtdb _db;
        RestCircleAuth _auth;
        RestRoomSync _room;
        SynchronizationContext _context;
        static readonly RoomPlayer Ada = new RoomPlayer { name = "Ada", platform = Platforms.Quest };

        [SetUp] public void SetUp()
        {
            _context = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(null); // blocking tests: let awaits resume on the pool
            _user = new FakeUserAuth();
            _circles = new FakeCircles();
            _db = new FakeRtdb();
            _auth = new RestCircleAuth(_user, _circles.New, RoomAccountTypes.Anonymous, TimeSpan.FromMilliseconds(200));
            _room = NewRoom(_auth);
        }

        RestRoomSync NewRoom(IHypaAuth auth) => new RestRoomSync(new RestRealtimeDatabase(FakeRtdb.Config, auth, _db), auth);

        [TearDown] public void TearDown()
        {
            if (_room.Code != null) Run(_room.LeaveAsync());
            SynchronizationContext.SetSynchronizationContext(_context);
        }

        JObject Link(string uid) => _db.At("circleLinks/" + uid) as JObject;

        void SeedRoom(string code, string host = "friend", long? createdAt = null, params string[] seated)
        {
            _db.Seed("rooms/" + code, new JObject
            {
                ["host"] = host, ["storyId"] = "s1", ["language"] = "yo", ["state"] = "lobby", ["createdAt"] = createdAt ?? _db.Now - 1000,
                ["players"] = new JObject(seated.Select((uid, i) => new JProperty(uid, new JObject { ["name"] = uid, ["platform"] = "web", ["seat"] = i, ["online"] = true }))),
            });
        }

        // ---------- create ----------

        [Test] public void SharedAudioTheRulesRefuse_IsReportedAsAudioRefused_SoTheDeviceSpeaksForItself()
        {
            var code = Run(_room.CreateAsync("s1", "yo", Ada));
            _db.RefusedPaths.Add("rooms/" + code + "/audio"); // the live rules before audio/audioIndex are deployed (covers audioIndex)
            var list = Assert.Throws<RoomException>(() => Run(_room.ListAudioAsync()));
            Assert.AreEqual(RoomError.AudioRefused, list.Error);
            var get = Assert.Throws<RoomException>(() => Run(_room.GetAudioAsync("0123456789abcdef0123")));
            Assert.AreEqual(RoomError.AudioRefused, get.Error);
            var put = Assert.Throws<RoomException>(() => Run(_room.PublishAudioAsync(new RoomAudio
            {
                key = "0123456789abcdef0123", lang = "yo", mime = "audio/wav", bytes = 4, data = "AAAA",
            })));
            Assert.AreEqual(RoomError.AudioRefused, put.Error);
        }

        [Test] public void Create_AsAWorkingPlayer_IsThePlayer_AndRecordsNoLink()
        {
            var code = Run(_room.CreateAsync("s1", "yo", Ada));
            Assert.AreEqual("player", (string)_db.At($"rooms/{code}/host"));
            Assert.AreEqual("Ada", (string)_db.At($"rooms/{code}/players/player/name"));
            Assert.AreEqual("player", _room.Uid);
            Assert.IsFalse(_room.Identity.Fallback);
            Assert.AreEqual("player", _room.Identity.Account);
            Assert.IsTrue(_room.IsHost);
            Assert.IsNull(_db.At("circleLinks"), "a player in their own name needs no link");
            _room.Identity.Uid = "tampered";
            Assert.AreEqual("player", _room.Uid, "Identity is a copy");
        }

        [Test] public void Create_WithADeadToken_IsMadeAsTheCircleIdentity_AndLinkedToTheAccount()
        {
            _user.Token = () => throw new HypaFirebaseException(400, "TOKEN_EXPIRED");
            ExpectWarning("token can't be used");
            ExpectWarning("circle uses its own identity");
            var code = Run(_room.CreateAsync("s1", "yo", Ada));

            Assert.AreEqual("circle-player-1", (string)_db.At($"rooms/{code}/host"));
            Assert.AreEqual("Ada", (string)_db.At($"rooms/{code}/players/circle-player-1/name"), "the room still shows the player's name");
            Assert.IsTrue(_room.IsHost);
            var link = Link("circle-player-1");
            Assert.AreEqual("player", (string)link["account"], "traced to the player");
            Assert.AreEqual("anonymous", (string)link["accountType"]);
            Assert.AreEqual("token_failed", (string)link["reason"]);
            Assert.AreEqual("quest", (string)link["platform"]);
            Assert.AreEqual(_db.Now, (long)link["at"], "server time");
            Assert.IsTrue(_db.Requests.Where(r => r.Path.StartsWith("rooms/")).All(r => r.Token == "circle-player-1-token"), "the dead token is never sent");
        }

        [Test] public void Create_ForALinkedAccount_IsLinkedAsLinked()
        {
            _user.Token = () => Task.FromResult(Jwt.WithProvider("google.com"));
            _db.RefusedTokens.Add(Jwt.WithProvider("google.com"));
            ExpectWarning("database refused the signed-in user \\(401\\)");
            ExpectWarning("circle uses its own identity");
            Run(_room.CreateAsync("s1", "yo", Ada));
            var link = Link(_room.Uid);
            Assert.AreEqual("linked", (string)link["accountType"]);
            Assert.AreEqual("refused", (string)link["reason"]);
            Assert.AreEqual("player", (string)link["account"]);
        }

        [Test] public void Create_RefusedForEveryCode_IsRetriedAsTheCircleIdentity()
        {
            _db.RefusedTokens.Add("player-token");
            ExpectWarning("database refused the signed-in user \\(401\\)");
            ExpectWarning("circle uses its own identity");
            var code = Run(_room.CreateAsync("s1", "yo", Ada));
            Assert.AreEqual(5, _db.Requests.Count(r => r.Method == "PUT" && r.Token == "player-token"), "five codes were tried first");
            Assert.AreEqual("circle-player-1", (string)_db.At($"rooms/{code}/host"));
            Assert.AreEqual(RoomFallbackReasons.Refused, _room.Identity.Reason);
        }

        [Test] public void Create_WithNoSignInAtAll_IsMade_AndLinkedToNoAccount()
        {
            _user.Uid = null;
            ExpectWarning("sign-in for the circle failed");
            ExpectWarning("circle uses its own identity");
            var code = Run(_room.CreateAsync("s1", "yo", Ada));
            Assert.AreEqual("circle-none-1", (string)_db.At($"rooms/{code}/host"));
            var link = Link("circle-none-1");
            Assert.IsNull(link["account"]);
            Assert.AreEqual("none", (string)link["accountType"]);
            Assert.AreEqual("no_sign_in", (string)link["reason"]);
        }

        [Test] public void Create_WhenTheTokenNeverComes_IsMade()
        {
            _user.Token = () => new TaskCompletionSource<string>().Task;
            ExpectWarning("circle uses its own identity");
            Run(_room.CreateAsync("s1", "yo", Ada));
            Assert.AreEqual("token_timeout", (string)Link(_room.Uid)["reason"]);
        }

        [Test] public void Create_StillWorks_WhenTheLinkCantBeWritten()
        {
            _user.Token = () => throw new HypaFirebaseException(400, "TOKEN_EXPIRED");
            _db.RefusedPaths.Add("circleLinks/");
            ExpectWarning("token can't be used");
            ExpectWarning("circle uses its own identity");
            ExpectWarning("circle link was not recorded");
            var code = Run(_room.CreateAsync("s1", "yo", Ada));
            Assert.AreEqual("circle-player-1", (string)_db.At($"rooms/{code}/host"));
        }

        [Test] public void Create_ANetworkFailure_IsNotMistakenForARefusal()
        {
            _db.BrokenTokens.Add("player-token");
            var e = Assert.Throws<HypaFirebaseException>(() => Run(_room.CreateAsync("s1", "yo", Ada)));
            Assert.AreEqual(503, e.StatusCode);
            Assert.IsEmpty(_circles.Made, "no circle identity for a network that is down: it would fail the same way");
            Assert.IsNull(_room.Code);
        }

        [Test] public void Create_WhenTheCircleIdentityIsRefusedToo_Fails()
        {
            _user.Token = () => throw new HypaFirebaseException(400, "TOKEN_EXPIRED");
            _db.RefusedTokens.Add("circle-player-1-token");
            ExpectWarning("token can't be used");
            ExpectWarning("circle uses its own identity");
            ExpectWarning("circle link was not recorded");
            Assert.Throws<HypaFirebaseException>(() => Run(_room.CreateAsync("s1", "yo", Ada)));
            Assert.IsNull(_room.Code);
        }

        [Test] public void Create_WithAPlainAuth_HasNoFallback()
        {
            var room = NewRoom(_user);
            _db.RefusedTokens.Add("player-token");
            Assert.Throws<HypaFirebaseException>(() => Run(room.CreateAsync("s1", "yo", Ada)));
            Assert.IsEmpty(_circles.Made);
            Assert.AreEqual("player", room.Identity.Uid);
            Assert.AreEqual(RoomAccountTypes.Unknown, room.Identity.AccountType);
        }

        [Test] public void TheNextRoom_GoesBackToThePlayer_OnceTheirTokenWorks()
        {
            _user.Token = () => throw new HypaFirebaseException(400, "TOKEN_EXPIRED");
            ExpectWarning("token can't be used");
            ExpectWarning("circle uses its own identity");
            Run(_room.CreateAsync("s1", "yo", Ada));
            Run(_room.LeaveAsync());

            _user.Token = () => Task.FromResult("player-token");
            var code = Run(_room.CreateAsync("s1", "yo", Ada));
            Assert.AreEqual("player", (string)_db.At($"rooms/{code}/host"));
            Assert.IsFalse(_room.Identity.Fallback);
        }

        [Test] public void Leaving_UsesTheRoomsIdentity()
        {
            _user.Token = () => throw new HypaFirebaseException(400, "TOKEN_EXPIRED");
            ExpectWarning("token can't be used");
            ExpectWarning("circle uses its own identity");
            var code = Run(_room.CreateAsync("s1", "yo", Ada));
            Run(_room.LeaveAsync());
            Assert.IsNull(_db.At("rooms/" + code), "the host alone closes the room as the identity that made it");
            Assert.IsNotNull(Link("circle-player-1"), "the link outlives the room, for tracing later");
        }

        // ---------- join ----------

        [Test] public void Join_AsAWorkingPlayer()
        {
            SeedRoom("HJKLM", "friend", null, "friend");
            var info = Run(_room.JoinAsync("hjklm", Ada));
            Assert.AreEqual("friend", info.host);
            Assert.AreEqual(1, (int)_db.At("rooms/HJKLM/players/player/seat"));
            Assert.IsFalse(_room.IsHost);
            Assert.IsNull(_db.At("circleLinks"));
        }

        [Test] public void Join_WithADeadToken_JoinsAsTheCircleIdentity_AndLinksIt()
        {
            SeedRoom("HJKLM", "friend", null, "friend");
            _user.Token = () => throw new HypaFirebaseException(400, "USER_NOT_FOUND");
            ExpectWarning("token can't be used");
            ExpectWarning("circle uses its own identity");
            Run(_room.JoinAsync("HJKLM", Ada));
            Assert.AreEqual(1, (int)_db.At("rooms/HJKLM/players/circle-player-1/seat"));
            Assert.AreEqual("player", (string)Link("circle-player-1")["account"]);
        }

        [Test] public void Join_RefusedRead_IsRetriedAsTheCircleIdentity()
        {
            SeedRoom("HJKLM", "friend", null, "friend");
            _db.RefusedTokens.Add("player-token");
            ExpectWarning("database refused the signed-in user \\(401\\)");
            ExpectWarning("circle uses its own identity");
            Run(_room.JoinAsync("HJKLM", Ada));
            Assert.AreEqual("refused", (string)Link(_room.Uid)["reason"]);
            Assert.IsNull(_db.At("rooms/HJKLM/players/player"), "the refused player left nothing behind");
        }

        [Test] public void Join_AMissingRoom_IsNotFound_WithoutAFallback()
        {
            var e = Assert.Throws<RoomException>(() => Run(_room.JoinAsync("NPQRS", Ada)));
            Assert.AreEqual(RoomError.NotFound, e.Error);
            Assert.IsEmpty(_circles.Made);
        }

        [Test] public void Join_AMissingRoom_AsTheCircleIdentity_IsStillNotFound()
        {
            _user.Token = () => throw new HypaFirebaseException(400, "TOKEN_EXPIRED");
            ExpectWarning("token can't be used");
            ExpectWarning("circle uses its own identity");
            var e = Assert.Throws<RoomException>(() => Run(_room.JoinAsync("NPQRS", Ada)));
            Assert.AreEqual(RoomError.NotFound, e.Error);
        }

        [Test] public void Join_AFullRoom_IsFull_WhoeverAsks()
        {
            SeedRoom("HJKLM", "friend", null, "friend", "other");
            _user.Token = () => throw new HypaFirebaseException(400, "TOKEN_EXPIRED");
            ExpectWarning("token can't be used");
            ExpectWarning("circle uses its own identity");
            Assert.AreEqual(RoomError.Full, Assert.Throws<RoomException>(() => Run(_room.JoinAsync("HJKLM", Ada))).Error);
        }

        [Test] public void Join_AnExpiredRoom_IsExpired_AndLeavesNoSeat()
        {
            SeedRoom("HJKLM", "friend", _db.Now - RoomCode.LifetimeMs - 60_000, "friend");
            Assert.AreEqual(RoomError.Expired, Assert.Throws<RoomException>(() => Run(_room.JoinAsync("HJKLM", Ada))).Error);
            Assert.IsNull(_db.At("rooms/HJKLM/players/player"));
        }

        [Test] public void Join_ACodeThatCantBeOne_IsNotFound_BeforeAnySignIn()
        {
            Assert.AreEqual(RoomError.NotFound, Assert.Throws<RoomException>(() => Run(_room.JoinAsync("AEIOU", Ada))).Error);
            Assert.IsEmpty(_db.Requests);
        }

        [Test] public void Rejoining_AsTheSameCircleIdentity_KeepsTheSeat()
        {
            _user.Token = () => throw new HypaFirebaseException(400, "TOKEN_EXPIRED");
            SeedRoom("HJKLM", "friend", null, "friend");
            for (var i = 0; i < 2; i++) { ExpectWarning("token can't be used"); ExpectWarning("circle uses its own identity"); }
            Run(_room.JoinAsync("HJKLM", Ada));
            Run(_room.LeaveAsync());
            _db.Seed("rooms/HJKLM/players/circle-player-1", new JObject { ["name"] = "Ada", ["platform"] = "quest", ["seat"] = 1, ["online"] = false });
            Run(_room.JoinAsync("HJKLM", Ada));
            Assert.AreEqual(1, (int)_db.At("rooms/HJKLM/players/circle-player-1/seat"), "same account, same circle identity, same seat");
        }

        // ---------- the App Check header ----------

        [Test] public void AFailedAppCheckToken_StillMakesTheCircle()
        {
            _user.AppCheck = () => throw new HypaFirebaseException(403, "App attestation failed.");
            ExpectWarning("sending without it");
            var code = Run(_room.CreateAsync("s1", "yo", Ada));
            Assert.AreEqual("player", (string)_db.At($"rooms/{code}/host"));
            Assert.IsFalse(_room.Identity.Fallback, "App Check is the database's call, not a reason to change identity");
        }
            // ---------- leaving and coming back ----------

        void SeedLeftAsHost(string code, bool friendOnline = true)
        {
            // the room just after the player left as its host: their entry is gone, "host" still names them until the friend takes it
            _db.Seed("rooms/" + code, new JObject
            {
                ["host"] = "player", ["storyId"] = "s1", ["language"] = "yo", ["state"] = "story", ["createdAt"] = _db.Now - 1000,
                ["players"] = new JObject { ["friend"] = new JObject { ["name"] = "F", ["platform"] = "web", ["seat"] = 1, ["online"] = friendOnline } },
            });
        }

        [Test] public void AGuestWhoLeft_CanRejoin_IntoTheSameSeat()
        {
            SeedRoom("HJKLM", "friend", null, "friend");
            Run(_room.JoinAsync("HJKLM", Ada));
            Run(_room.LeaveAsync());
            Assert.IsNull(_db.At("rooms/HJKLM/players/player"), "leaving freed the seat");
            Assert.IsNotNull(_db.At("rooms/HJKLM"), "the friend keeps the room");
            var info = Run(_room.JoinAsync("HJKLM", Ada));
            Assert.AreEqual("friend", info.host);
            Assert.AreEqual(1, (int)_db.At("rooms/HJKLM/players/player/seat"));
        }

        [Test] public void LeftAsHost_RejoiningWaitsForTheFriendToTakeTheRoom_AndComesBackAsAGuest()
        {
            SeedLeftAsHost("HJKLM");
            _room.RejoinHandoverWaitMs = 3000;
            var handover = Task.Run(async () => { await Task.Delay(150); _db.Seed("rooms/HJKLM/host", "friend"); });
            var info = Run(_room.JoinAsync("HJKLM", Ada));
            Run(handover);
            Assert.AreEqual("friend", info.host);
            Assert.IsFalse(_room.IsHost);
            Assert.AreEqual(0, (int)_db.At("rooms/HJKLM/players/player/seat"), "the seat left free");
            Assert.IsTrue(_db.Requests.Count(r => r.Method == "GET" && r.Path == "rooms/HJKLM/host") >= 2, "it looked again");
        }

        [Test] public void LeftAsHost_WhenNobodyTakesTheRoom_ComesBackAsItsHost()
        {
            SeedLeftAsHost("HJKLM");
            _room.RejoinHandoverWaitMs = 200;
            ExpectWarning("nobody took the room you left");
            var info = Run(_room.JoinAsync("HJKLM", Ada));
            Assert.AreEqual("player", info.host);
            Assert.IsTrue(_room.IsHost);
        }

        [Test] public void LeftAsHost_TheRoomClosingWhileWaiting_IsNotFound()
        {
            SeedLeftAsHost("HJKLM");
            _room.RejoinHandoverWaitMs = 3000;
            var close = Task.Run(async () => { await Task.Delay(150); _db.Seed("rooms/HJKLM/host", null); });
            Assert.AreEqual(RoomError.NotFound, Assert.Throws<RoomException>(() => Run(_room.JoinAsync("HJKLM", Ada))).Error);
            Run(close);
            Assert.IsNull(_room.Code);
        }

        [Test] public void LeftAsHost_WithTheFriendOffline_DoesNotWait()
        {
            SeedLeftAsHost("HJKLM", friendOnline: false);
            _room.RejoinHandoverWaitMs = 60_000;
            var started = DateTime.UtcNow;
            Run(_room.JoinAsync("HJKLM", Ada));
            Assert.Less((DateTime.UtcNow - started).TotalSeconds, 10, "nobody to hand over to: no wait");
            Assert.IsTrue(_room.IsHost);
        }

        [Test] public void AHostWhoWasAlone_LeavesNothingToRejoin()
        {
            var code = Run(_room.CreateAsync("s1", "yo", Ada));
            Run(_room.LeaveAsync());
            Assert.IsNull(_db.At("rooms/" + code));
            Assert.AreEqual(RoomError.NotFound, Assert.Throws<RoomException>(() => Run(_room.JoinAsync(code, Ada))).Error);
        }

        [Test] public void Rejoining_AsTheCircleIdentity_WaitsForTheHandoverToo()
        {
            _user.Token = () => throw new HypaFirebaseException(400, "TOKEN_EXPIRED");
            _db.Seed("rooms/HJKLM", new JObject
            {
                ["host"] = "circle-player-1", ["storyId"] = "s1", ["language"] = "yo", ["state"] = "story", ["createdAt"] = _db.Now - 1000,
                ["players"] = new JObject { ["friend"] = new JObject { ["name"] = "F", ["platform"] = "web", ["seat"] = 1, ["online"] = true } },
            });
            _room.RejoinHandoverWaitMs = 3000;
            ExpectWarning("token can't be used");
            ExpectWarning("circle uses its own identity");
            var handover = Task.Run(async () => { await Task.Delay(150); _db.Seed("rooms/HJKLM/host", "friend"); });
            Run(_room.JoinAsync("HJKLM", Ada));
            Run(handover);
            Assert.IsFalse(_room.IsHost);
            Assert.AreEqual("circle-player-1", _room.Uid);
        }
            [Test] public void TheHost_PicksAnotherStory_ForTheRoom()
        {
            var code = Run(_room.CreateAsync("s1", "yo", Ada));
            Run(_room.SetStoryAsync("drum", "en"));
            Assert.AreEqual("drum", (string)_db.At($"rooms/{code}/storyId"));
            Assert.AreEqual("en", (string)_db.At($"rooms/{code}/language"));
        }

        [Test] public void AGuest_CannotPickTheStory()
        {
            SeedRoom("HJKLM", "friend", null, "friend");
            Run(_room.JoinAsync("HJKLM", Ada));
            Assert.AreEqual(RoomError.NotHost, Assert.Throws<RoomException>(() => Run(_room.SetStoryAsync("drum", "en"))).Error);
            Assert.AreEqual("s1", (string)_db.At("rooms/HJKLM/storyId"));
        }
    }
}
