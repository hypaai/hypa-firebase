using System;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using HypaCore.Hybrid;
using HypaFirebase.Rest;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace HypaFirebase.Tests
{
    /// <summary>
    /// Which identity a Story Circle uses over REST, and who it is traced to: every way the player's token can fail, anonymous or
    /// linked, and the circle identity's own edge cases.
    /// </summary>
    public class RestCircleAuthTests
    {
        static T Run<T>(Task<T> t) => t.GetAwaiter().GetResult();
        static void Run(Task t) => t.GetAwaiter().GetResult();
        static void ExpectWarning(string pattern) => LogAssert.Expect(LogType.Warning, new Regex(pattern));

        FakeUserAuth _user;
        FakeCircles _circles;
        RestCircleAuth Auth(string defaultType = RoomAccountTypes.Anonymous, TimeSpan? timeout = null)
            => new RestCircleAuth(_user, _circles.New, defaultType, timeout);

        [SetUp] public void SetUp() { _user = new FakeUserAuth(); _circles = new FakeCircles(); }

        // ---------- the player's own identity ----------

        [Test] public void AWorkingAnonymousSignIn_IsWhatTheRoomUses_TracedToItself()
        {
            var auth = Auth();
            Assert.AreEqual("player", Run(auth.SignInAnonymouslyAsync()));
            var id = auth.Identity;
            Assert.IsFalse(id.Fallback);
            Assert.AreEqual("player", id.Uid);
            Assert.AreEqual("player", id.Account);
            Assert.AreEqual(RoomAccountTypes.Anonymous, id.AccountType);
            Assert.IsNull(id.Reason);
            Assert.AreEqual("player-token", Run(auth.IdTokenAsync()));
            Assert.IsEmpty(_circles.Made, "no circle identity is made when it is not needed");
        }

        [Test] public void TheAccountType_ComesFromTheToken_WhenItSaysSo()
        {
            _user.Token = () => Task.FromResult(Jwt.WithProvider("google.com"));
            var auth = Auth(RoomAccountTypes.Anonymous);
            Run(auth.SignInAnonymouslyAsync());
            Assert.AreEqual(RoomAccountTypes.Linked, auth.Identity.AccountType, "the token beats the default");

            _user.Token = () => Task.FromResult(Jwt.WithProvider("anonymous"));
            Run(auth.SignInAnonymouslyAsync());
            Assert.AreEqual(RoomAccountTypes.Anonymous, auth.Identity.AccountType);

            _user.Token = () => Task.FromResult(Jwt.WithProvider("custom"));
            Run(auth.SignInAnonymouslyAsync());
            Assert.AreEqual(RoomAccountTypes.Linked, auth.Identity.AccountType, "a custom-token sign-in (Quest pairing) is a real account");
        }

        [Test] public void AnUnreadableToken_KeepsTheDefaultType()
        {
            _user.Token = () => Task.FromResult("not-a-jwt");
            var auth = Auth(RoomAccountTypes.Unknown);
            Run(auth.SignInAnonymouslyAsync());
            Assert.AreEqual(RoomAccountTypes.Unknown, auth.Identity.AccountType);
            Assert.IsFalse(auth.Identity.Fallback, "a token the client cannot read is still a token: the database decides");
        }

        [TestCase("google.com", RoomAccountTypes.Linked)]
        [TestCase("apple.com", RoomAccountTypes.Linked)]
        [TestCase("password", RoomAccountTypes.Linked)]
        [TestCase("anonymous", RoomAccountTypes.Anonymous)]
        [TestCase(null, null)]
        public void AccountTypeOf_ReadsTheSignInProvider(string provider, string expected)
            => Assert.AreEqual(expected, RestCircleAuth.AccountTypeOf(Jwt.WithProvider(provider)));

        [TestCase(null)]
        [TestCase("")]
        [TestCase("one-part")]
        [TestCase("a.%%%.c")]
        [TestCase("a.bm90IGpzb24.c")] // "not json"
        public void AccountTypeOf_SurvivesGarbage(string token) => Assert.IsNull(RestCircleAuth.AccountTypeOf(token));

        // ---------- every way the player's token can fail ----------

        [Test] public void ADeadToken_FallsBackToTheAccountsCircleIdentity_TracedToTheAccount()
        {
            _user.Token = () => throw new HypaFirebaseException(400, "USER_DISABLED");
            var auth = Auth();
            ExpectWarning("token can't be used");
            ExpectWarning("circle uses its own identity: circle identity circle-player-1 for player \\(anonymous, token_failed\\)");
            Assert.AreEqual("circle-player-1", Run(auth.SignInAnonymouslyAsync()));
            var id = auth.Identity;
            Assert.IsTrue(id.Fallback);
            Assert.AreEqual("circle-player-1", id.Uid);
            Assert.AreEqual("player", id.Account, "traced to the player");
            Assert.AreEqual(RoomAccountTypes.Anonymous, id.AccountType);
            Assert.AreEqual(RoomFallbackReasons.TokenFailed, id.Reason);
            Assert.AreEqual("circle-player-1-token", Run(auth.IdTokenAsync()));
            Assert.AreEqual("player", _user.Uid, "the player's own sign-in is untouched");
        }

        [Test] public void ALinkedPlayersDeadToken_IsTracedAsLinked()
        {
            var auth = Auth();
            _user.Token = () => Task.FromResult(Jwt.WithProvider("google.com"));
            Run(auth.SignInAnonymouslyAsync()); // the token was good once: the account is known to be linked
            _user.Token = () => throw new HypaFirebaseException(400, "TOKEN_EXPIRED");
            ExpectWarning("token can't be used");
            ExpectWarning("circle uses its own identity");
            Run(auth.SignInAnonymouslyAsync());
            Assert.AreEqual(RoomAccountTypes.Linked, auth.Identity.AccountType);
            Assert.AreEqual("player", auth.Identity.Account);
        }

        [Test] public void AnEmptyToken_FallsBack()
        {
            _user.Token = () => Task.FromResult("");
            var auth = Auth();
            ExpectWarning("circle uses its own identity");
            Run(auth.SignInAnonymouslyAsync());
            Assert.AreEqual(RoomFallbackReasons.TokenFailed, auth.Identity.Reason);
        }

        [Test] public void ANullToken_FallsBack()
        {
            _user.Token = () => Task.FromResult<string>(null);
            var auth = Auth();
            ExpectWarning("circle uses its own identity");
            Run(auth.SignInAnonymouslyAsync());
            Assert.IsTrue(auth.Identity.Fallback);
        }

        [Test] public void NotSignedIn_ThrowsInsideTheTokenCall_FallsBack()
        {
            _user.Token = () => throw new InvalidOperationException("Not signed in.");
            var auth = Auth();
            ExpectWarning("token can't be used");
            ExpectWarning("circle uses its own identity");
            Run(auth.SignInAnonymouslyAsync());
            Assert.AreEqual(RoomFallbackReasons.TokenFailed, auth.Identity.Reason);
        }

        [Test] public void ATokenTaskThatFaults_FallsBack()
        {
            _user.Token = () => Task.FromException<string>(new System.Net.Http.HttpRequestException("offline"));
            var auth = Auth();
            ExpectWarning("token can't be used for the circle \\(HttpRequestException\\)");
            ExpectWarning("circle uses its own identity");
            Run(auth.SignInAnonymouslyAsync());
            Assert.IsTrue(auth.Identity.Fallback);
        }

        [Test] public void ATokenThatNeverComes_TimesOut_AndFallsBack()
        {
            _user.Token = () => new TaskCompletionSource<string>().Task;
            var auth = Auth(timeout: TimeSpan.FromMilliseconds(50));
            ExpectWarning("circle uses its own identity");
            Run(auth.SignInAnonymouslyAsync());
            Assert.AreEqual(RoomFallbackReasons.TokenTimeout, auth.Identity.Reason);
            Assert.AreEqual("player", auth.Identity.Account);
        }

        [Test] public void NobodySignedIn_ButSignInWorks_UsesTheNewUser()
        {
            _user.Uid = null; _user.SignsInAs = "fresh";
            var auth = Auth();
            Assert.AreEqual("fresh", Run(auth.SignInAnonymouslyAsync()));
            Assert.IsFalse(auth.Identity.Fallback);
        }

        [Test] public void NoSignInAtAll_StillGetsACircleIdentity_TracedToNoAccount()
        {
            _user.Uid = null; // and sign-in fails
            var auth = Auth();
            ExpectWarning("sign-in for the circle failed");
            ExpectWarning("circle uses its own identity: circle identity circle-none-1 for no account \\(none, no_sign_in\\)");
            Assert.AreEqual("circle-none-1", Run(auth.SignInAnonymouslyAsync()));
            var id = auth.Identity;
            Assert.IsNull(id.Account);
            Assert.AreEqual(RoomAccountTypes.None, id.AccountType);
            Assert.AreEqual(RoomFallbackReasons.NoSignIn, id.Reason);
        }

        [Test] public void ASignInThatNeverComes_CountsAsNoSignIn()
        {
            var never = new FakeUserAuthNeverSignsIn();
            var auth = new RestCircleAuth(never, _circles.New, RoomAccountTypes.Anonymous, TimeSpan.FromMilliseconds(50));
            ExpectWarning("sign-in for the circle failed \\(TimeoutException\\)");
            ExpectWarning("circle uses its own identity");
            Run(auth.SignInAnonymouslyAsync());
            Assert.AreEqual(RoomFallbackReasons.NoSignIn, auth.Identity.Reason);
        }

        [Test] public void TheDatabaseRefusingThePlayer_IsRecordedAsRefused()
        {
            var auth = Auth();
            Run(auth.SignInAnonymouslyAsync());
            ExpectWarning("circle uses its own identity");
            Run(auth.UseCircleIdentityAsync(RoomFallbackReasons.Refused));
            Assert.AreEqual(RoomFallbackReasons.Refused, auth.Identity.Reason);
            Assert.AreEqual("player", auth.Identity.Account);
            Assert.AreEqual(RoomAccountTypes.Anonymous, auth.Identity.AccountType, "the type learned from the player's own identity is kept");
        }

        // ---------- the circle identity ----------

        [Test] public void EachAccount_HasItsOwnCircleIdentity_AndKeepsIt()
        {
            _user.Token = () => throw new HypaFirebaseException(400, "TOKEN_EXPIRED");
            var auth = Auth();
            for (var i = 0; i < 3; i++) { ExpectWarning("token can't be used"); ExpectWarning("circle uses its own identity"); }

            Assert.AreEqual("circle-player-1", Run(auth.SignInAnonymouslyAsync()));
            Assert.AreEqual("circle-player-1", Run(auth.SignInAnonymouslyAsync()), "the same account comes back as the same circle identity");
            _user.Uid = "someone-else";
            Assert.AreEqual("circle-someone-else-1", Run(auth.SignInAnonymouslyAsync()), "another account on the device never shares it");
            Assert.AreEqual(2, _circles.Made.Count);
            Assert.AreEqual("someone-else", auth.Identity.Account);
        }

        [Test] public void ADeadCircleSession_SignsInAgain()
        {
            var auth = Auth();
            Run(auth.SignInAnonymouslyAsync());
            ExpectWarning("circle uses its own identity");
            Run(auth.UseCircleIdentityAsync(RoomFallbackReasons.Refused));
            _circles.Made["player"].Dead = true;
            ExpectWarning("saved circle sign-in is no longer valid");
            ExpectWarning("circle uses its own identity");
            Assert.AreEqual("circle-player-2", Run(auth.UseCircleIdentityAsync(RoomFallbackReasons.Refused)));
            Assert.AreEqual(1, _circles.Made["player"].SignOuts);
        }

        [Test] public void WhenTheCircleCantSignInEither_TheErrorReachesTheCaller()
        {
            _user.Token = () => throw new HypaFirebaseException(400, "TOKEN_EXPIRED");
            _circles.FailSignIn = true;
            var auth = Auth();
            ExpectWarning("token can't be used");
            var e = Assert.Throws<HypaFirebaseException>(() => Run(auth.SignInAnonymouslyAsync()));
            Assert.AreEqual("OPERATION_NOT_ALLOWED", e.Message);
            Assert.IsNull(auth.Identity, "no identity is claimed when none works");
        }

        [Test] public void ThePlayerComingBack_IsUsedForTheNextRoom()
        {
            _user.Token = () => throw new InvalidOperationException("Not signed in.");
            var auth = Auth();
            ExpectWarning("token can't be used");
            ExpectWarning("circle uses its own identity");
            Run(auth.SignInAnonymouslyAsync());
            _user.Token = () => Task.FromResult("player-token");
            Assert.AreEqual("player", Run(auth.SignInAnonymouslyAsync()));
            Assert.IsFalse(auth.UsingCircleIdentity);
            Assert.AreEqual("player-token", Run(auth.IdTokenAsync()));
        }

        [Test] public void Identity_IsACopy()
        {
            var auth = Auth();
            Run(auth.SignInAnonymouslyAsync());
            auth.Identity.Uid = "tampered";
            Assert.AreEqual("player", auth.Identity.Uid);
        }

        [Test] public void BeforeAnyRoom_UidIsThePlayers_AndThereIsNoIdentity()
        {
            var auth = Auth();
            Assert.AreEqual("player", auth.Uid);
            Assert.IsNull(auth.Identity);
            Assert.IsFalse(auth.UsingCircleIdentity);
        }

        [Test] public void UidChanges_AreForwarded_OnlyWhileThePlayerIsInUse()
        {
            var auth = Auth();
            var seen = 0; auth.UidChanged += _ => seen++;
            _user.Change("player");
            Assert.AreEqual(1, seen);
            Run(auth.SignInAnonymouslyAsync());
            ExpectWarning("circle uses its own identity");
            Run(auth.UseCircleIdentityAsync(RoomFallbackReasons.Refused));
            _user.Change("player");
            Assert.AreEqual(1, seen, "the room's uid did not change");
        }

        [Test] public void Linking_IsThePlayersAccount()
        {
            var auth = Auth();
            Run(auth.LinkGoogleAsync());
            Run(auth.LinkAppleAsync());
            Assert.AreEqual(2, _user.Links);
        }

        // ---------- App Check ----------

        [Test] public void AWorkingAppCheckToken_IsPassedOn()
            => Assert.AreEqual("app-check", Run(Auth().AppCheckTokenAsync()));

        [Test] public void AFailedAppCheckToken_IsSentWithout_NotThrown()
        {
            _user.AppCheck = () => throw new HypaFirebaseException(403, "App attestation failed.");
            ExpectWarning("sending without it");
            Assert.IsNull(Run(Auth().AppCheckTokenAsync()));
        }

        [Test] public void NoAppCheckAtAll_IsNull()
        {
            _user.AppCheck = () => Task.FromResult<string>(null);
            Assert.IsNull(Run(Auth().AppCheckTokenAsync()));
        }

        // ---------- the circle identities' refresh tokens ----------

        [Test] public void RefreshTokens_AreKeptPerAccount_UnderOneKey()
        {
            var kv = new MemoryKeyValueStore();
            var a = new CircleRefreshTokenStore(kv, "alice");
            var b = new CircleRefreshTokenStore(kv, "bob");
            var none = new CircleRefreshTokenStore(kv, null);
            a.Save("ra"); b.Save("rb"); none.Save("rn");
            Assert.AreEqual("ra", new CircleRefreshTokenStore(kv, "alice").Load(), "comes back after a restart");
            Assert.AreEqual("rb", b.Load());
            Assert.AreEqual("rn", new CircleRefreshTokenStore(kv, "").Load(), "no sign-in is the empty account");
            a.Clear();
            Assert.IsNull(a.Load());
            Assert.AreEqual("rb", b.Load(), "clearing one account leaves the others");
            Assert.AreEqual(1, kv.Values.Count);
            Assert.IsTrue(kv.Values.ContainsKey(RestCircleAuth.RefreshKey));
        }

        [Test] public void RefreshTokens_SurviveAnUnreadableStore()
        {
            var kv = new MemoryKeyValueStore();
            kv.Set(RestCircleAuth.RefreshKey, "{not json");
            var a = new CircleRefreshTokenStore(kv, "alice");
            Assert.IsNull(a.Load());
            a.Save("ra");
            Assert.AreEqual("ra", a.Load());
            kv.Set(RestCircleAuth.RefreshKey, "[1,2]");
            Assert.IsNull(a.Load(), "not a map: nothing saved");
            a.Clear(); // nothing to clear: no throw
        }

        [Test] public void TheCircleRefreshToken_NeverReplacesThePlayers()
        {
            var kv = new MemoryKeyValueStore();
            new PlayerPrefsRefreshTokenStore(kv).Save("player-refresh");
            new CircleRefreshTokenStore(kv, "player").Save("circle-refresh");
            Assert.AreEqual("player-refresh", new PlayerPrefsRefreshTokenStore(kv).Load());
            Assert.AreNotEqual(PlayerPrefsRefreshTokenStore.Key, RestCircleAuth.RefreshKey);
        }

        sealed class FakeUserAuthNeverSignsIn : IHypaAuth
        {
            public string Uid => null;
            public event Action<string> UidChanged { add { } remove { } }
            public Task<string> SignInAnonymouslyAsync() => new TaskCompletionSource<string>().Task;
            public Task LinkGoogleAsync() => Task.CompletedTask;
            public Task LinkAppleAsync() => Task.CompletedTask;
            public Task<string> IdTokenAsync() => throw new InvalidOperationException("Not signed in.");
            public Task<string> AppCheckTokenAsync() => Task.FromResult<string>(null);
        }
    }
}
