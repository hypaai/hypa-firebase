using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using HypaCore;
using HypaCore.Hybrid;
using NUnit.Framework;

namespace HypaStories.Tests
{
    /// <summary>Leaving a Story Circle and coming back while a friend is still there: the offer, and the story on both devices.</summary>
    public class CircleRejoinTests
    {
        // ---------- the offer ----------

        static Dictionary<string, RoomPlayer> Players(params (string uid, bool online)[] list)
        {
            var d = new Dictionary<string, RoomPlayer>();
            for (var i = 0; i < list.Length; i++) d[list[i].uid] = new RoomPlayer { name = list[i].uid, seat = i, online = list[i].online };
            return d;
        }

        const long Now = 10_000_000;

        [Test] public void Offered_WhenAFriendIsStillThere()
        {
            var r = new CircleRejoin();
            Assert.IsTrue(r.Offer("bcdfg", Players(("me", true), ("friend", true)), "me", Now - 60_000, Now));
            Assert.AreEqual("BCDFG", r.Available(Now), "shown as typed codes are: upper case");
        }

        [Test] public void NotOffered_WhenYouWereAlone()
        {
            var r = new CircleRejoin();
            Assert.IsFalse(r.Offer("BCDFG", Players(("me", true)), "me", Now, Now), "a room you were alone in closes as you go");
            Assert.IsNull(r.Available(Now));
        }

        [Test] public void NotOffered_WhenTheOnlyFriendHadDropped()
        {
            var r = new CircleRejoin();
            Assert.IsFalse(r.Offer("BCDFG", Players(("me", true), ("friend", false)), "me", Now, Now));
        }

        [Test] public void NotOffered_ForNoPlayersOrABadCode()
        {
            var r = new CircleRejoin();
            Assert.IsFalse(r.Offer("BCDFG", null, "me", Now, Now));
            Assert.IsFalse(r.Offer("AEIOU", Players(("me", true), ("friend", true)), "me", Now, Now));
            Assert.IsFalse(r.Offer(null, Players(("me", true), ("friend", true)), "me", Now, Now));
            var withNull = Players(("me", true));
            withNull["ghost"] = null;
            Assert.IsFalse(r.Offer("BCDFG", withNull, "me", Now, Now));
        }

        [Test] public void Lapses_WhenTheRoomsTwoHoursAreUp()
        {
            var r = new CircleRejoin();
            r.Offer("BCDFG", Players(("me", true), ("friend", true)), "me", Now, Now);
            Assert.AreEqual("BCDFG", r.Available(Now + RoomCode.LifetimeMs - 1));
            Assert.IsNull(r.Available(Now + RoomCode.LifetimeMs));
            Assert.IsNull(r.Code, "gone for good");
        }

        [Test] public void NotOffered_ForARoomAlreadyPastItsTime()
        {
            var r = new CircleRejoin();
            Assert.IsFalse(r.Offer("BCDFG", Players(("me", true), ("friend", true)), "me", Now - RoomCode.LifetimeMs, Now));
        }

        [Test] public void AnUnknownStart_GivesTwoHoursFromNow()
        {
            var r = new CircleRejoin();
            r.Offer("BCDFG", Players(("me", true), ("friend", true)), "me", 0, Now);
            Assert.AreEqual("BCDFG", r.Available(Now + RoomCode.LifetimeMs - 1));
        }

        [Test] public void IsOptional_TurningItDownClearsIt_AndANewLeaveReplacesIt()
        {
            var r = new CircleRejoin();
            r.Offer("BCDFG", Players(("me", true), ("friend", true)), "me", Now, Now);
            r.Clear();
            Assert.IsNull(r.Available(Now));
            r.Offer("BCDFG", Players(("me", true), ("friend", true)), "me", Now, Now);
            r.Offer("HJKLM", Players(("me", true), ("friend", true)), "me", Now, Now);
            Assert.AreEqual("HJKLM", r.Available(Now));
            r.Offer("NPQRS", Players(("me", true)), "me", Now, Now);
            Assert.IsNull(r.Available(Now), "leaving a circle with nobody left drops the old offer too");
        }

        [Test] public void AnyoneElse_IgnoresYouAndTheOffline()
        {
            Assert.IsTrue(CircleRejoin.AnyoneElse(Players(("me", true), ("friend", true)), "me"));
            Assert.IsFalse(CircleRejoin.AnyoneElse(Players(("me", true), ("friend", false)), "me"));
            Assert.IsFalse(CircleRejoin.AnyoneElse(Players(), "me"));
            Assert.IsFalse(CircleRejoin.AnyoneElse(null, "me"));
            Assert.IsTrue(CircleRejoin.AnyoneElse(Players(("friend", true)), null), "no uid yet: anyone online counts");
        }

        // ---------- leaving and coming back ----------

        sealed class FakeStory : ICircleNarration
        {
            public int LineIndex { get; set; }
            public int LineCount { get; set; } = 20;
            public bool Paused { get; set; }
            public bool Ended { get; set; }
            public bool Narrating { get; set; }
            public bool Following { get; set; }
            public Func<int, CancellationToken, Task> LineGate { get; set; }
            public event Action UserPaused { add { } remove { } }
            public readonly List<string> Calls = new List<string>();
            public void FollowTo(int line) { Calls.Add("follow " + line); LineIndex = line; }
            public void Pause() => Calls.Add("pause");
            public void Interrupt() => Calls.Add("interrupt");
            public void Resume(int line) => Calls.Add("resume " + line);
            public void Reach(int line) { LineIndex = line; LineGate?.Invoke(line, CancellationToken.None).GetAwaiter().GetResult(); }
        }

        sealed class FakeSpeech : IStorySpeech
        {
            public Task<SpeechLine> PrepareAsync(string text, StoryLanguage language, CancellationToken ct) => Task.FromResult(new SpeechLine { Text = text });
            public Task PlayAsync(SpeechLine line, Action<double> onStart, CancellationToken ct) => Task.CompletedTask;
            public void SkipCurrent() { }
            public void StopAll() { }
        }

        static T Run<T>(Task<T> t) => t.GetAwaiter().GetResult();
        static void Run(Task t) => t.GetAwaiter().GetResult();
        static readonly StoryLanguage En = StoryLanguages.Find("en");
        static readonly RoomPlayer AlicePlayer = new RoomPlayer { name = "Alice", platform = Platforms.Web };
        static readonly RoomPlayer BobPlayer = new RoomPlayer { name = "Bob", platform = Platforms.Quest };

        FakeRoomServer _server;
        long _now;

        [SetUp] public void SetUp() { _now = 5_000_000; _server = new FakeRoomServer { Now = () => _now }; }

        CircleSession Session(FakeRoomSync room, string uid) => new CircleSession(room, uid, new FakeSpeech(), () => En, (ms, ct) => Task.CompletedTask, n => 0);

        [Test] public void AGuestWhoLeaves_CanComeBack_AndPicksUpTheCurrentLine()
        {
            var aliceRoom = new FakeRoomSync(_server, "alice");
            var bobRoom = new FakeRoomSync(_server, "bob");
            var alice = Session(aliceRoom, "alice");
            var aliceStory = new FakeStory();
            var code = Run(alice.CreateAsync("kings-drum", "en", AlicePlayer));
            alice.AttachStory(aliceStory);

            var bob = Session(bobRoom, "bob");
            Run(bob.JoinAsync(code, BobPlayer));
            bob.AttachStory(new FakeStory());
            aliceStory.Reach(3);

            var offer = new CircleRejoin();
            Assert.IsTrue(offer.Offer(bob.Code, bob.Players, bob.Uid, bob.Info.createdAt, _now), "Alice is still there");
            Run(bob.LeaveAsync());
            bob.Dispose();
            Assert.IsFalse(alice.Players.ContainsKey("bob"));
            aliceStory.Reach(6); // the story goes on without him

            var back = Session(bobRoom, "bob"); // the app makes a new session for every circle
            var seen = new List<IReadOnlyDictionary<string, RoomPlayer>>();
            back.PlayersChanged += seen.Add;
            var info = Run(back.JoinAsync(offer.Available(_now), BobPlayer));
            Assert.AreEqual("alice", info.host);
            Assert.IsFalse(back.IsHost);
            Assert.IsTrue(CircleRejoin.AnyoneElse(back.Players, back.Uid), "he sees Alice again");
            Assert.IsTrue(alice.Players.ContainsKey("bob"), "and she sees him");
            var bobStory = new FakeStory();
            back.AttachStory(bobStory);
            CollectionAssert.AreEqual(new[] { "follow 6" }, bobStory.Calls, "straight to where the story is now");
        }

        [Test] public void AHostWhoLeaves_HandsTheRoomOver_AndComesBackAsAGuest()
        {
            var aliceRoom = new FakeRoomSync(_server, "alice");
            var bobRoom = new FakeRoomSync(_server, "bob");
            var alice = Session(aliceRoom, "alice");
            var aliceStory = new FakeStory();
            var code = Run(alice.CreateAsync("kings-drum", "en", AlicePlayer));
            alice.AttachStory(aliceStory);
            var bob = Session(bobRoom, "bob");
            var bobStory = new FakeStory();
            Run(bob.JoinAsync(code, BobPlayer));
            bob.AttachStory(bobStory);
            aliceStory.Reach(4);

            Run(alice.LeaveAsync());
            alice.Dispose();
            Assert.IsTrue(bob.IsHost, "the friend who stayed takes the room");
            bobStory.Reach(8);

            var back = Session(aliceRoom, "alice");
            var info = Run(back.JoinAsync(code, AlicePlayer));
            Assert.AreEqual("bob", info.host);
            Assert.IsFalse(back.IsHost, "she comes back as a guest");
            Assert.AreEqual(0, back.Players["alice"].seat, "into the seat she left free");
            var story = new FakeStory();
            back.AttachStory(story);
            Assert.IsTrue(story.Following);
            CollectionAssert.AreEqual(new[] { "follow 8" }, story.Calls);
        }

        [Test] public void TheLastPlayerLeaving_ClosesTheRoom_SoThereIsNothingToRejoin()
        {
            var aliceRoom = new FakeRoomSync(_server, "alice");
            var alice = Session(aliceRoom, "alice");
            var code = Run(alice.CreateAsync("kings-drum", "en", AlicePlayer));
            var offer = new CircleRejoin();
            Assert.IsFalse(offer.Offer(alice.Code, alice.Players, alice.Uid, alice.Info.createdAt, _now));
            Run(alice.LeaveAsync());
            var back = Session(aliceRoom, "alice");
            Assert.AreEqual(RoomError.NotFound, Assert.Throws<RoomException>(() => Run(back.JoinAsync(code, AlicePlayer))).Error);
        }

        [Test] public void ComingBackAfterTheFriendLeftToo_FindsTheRoomGone()
        {
            var aliceRoom = new FakeRoomSync(_server, "alice");
            var bobRoom = new FakeRoomSync(_server, "bob");
            var alice = Session(aliceRoom, "alice");
            var code = Run(alice.CreateAsync("kings-drum", "en", AlicePlayer));
            var bob = Session(bobRoom, "bob");
            Run(bob.JoinAsync(code, BobPlayer));
            var offer = new CircleRejoin();
            Assert.IsTrue(offer.Offer(bob.Code, bob.Players, bob.Uid, bob.Info.createdAt, _now));
            Run(bob.LeaveAsync());
            Run(alice.LeaveAsync()); // alone now: the room closes
            Assert.AreEqual(RoomError.NotFound, Assert.Throws<RoomException>(() => Run(Session(bobRoom, "bob").JoinAsync(offer.Code, BobPlayer))).Error);
        }

        [Test] public void LeavingAndComingBack_SeveralTimes_KeepsWorking()
        {
            var aliceRoom = new FakeRoomSync(_server, "alice");
            var bobRoom = new FakeRoomSync(_server, "bob");
            var alice = Session(aliceRoom, "alice");
            var code = Run(alice.CreateAsync("kings-drum", "en", AlicePlayer));
            for (var i = 0; i < 3; i++)
            {
                var bob = Session(bobRoom, "bob");
                Run(bob.JoinAsync(code, BobPlayer));
                Assert.IsTrue(alice.Players.ContainsKey("bob"), "round " + i);
                Run(bob.LeaveAsync());
                bob.Dispose();
                Assert.IsFalse(alice.Players.ContainsKey("bob"));
            }
        }

        [Test] public void AHostComingBackToARoomUnderWay_CarriesOnFromItsLine_InsteadOfRestarting()
        {
            var aliceRoom = new FakeRoomSync(_server, "alice");
            var bobRoom = new FakeRoomSync(_server, "bob");
            var alice = Session(aliceRoom, "alice");
            var aliceStory = new FakeStory();
            var code = Run(alice.CreateAsync("kings-drum", "en", AlicePlayer));
            alice.AttachStory(aliceStory);
            var bob = Session(bobRoom, "bob");
            var bobStory = new FakeStory();
            Run(bob.JoinAsync(code, BobPlayer));
            bob.AttachStory(bobStory);
            aliceStory.Reach(7);

            // Alice's app comes back to the room still as its host (nobody took it): her story starts at line 0
            var again = Session(new FakeRoomSync(_server, "alice"), "alice");
            Run(again.JoinAsync(code, AlicePlayer));
            Assert.IsTrue(again.IsHost);
            var restarted = new FakeStory();
            again.AttachStory(restarted);
            CollectionAssert.AreEqual(new[] { "follow 7" }, restarted.Calls, "the room's line, not the start");
            bobStory.Calls.Clear();
            restarted.Reach(8);
            CollectionAssert.AreEqual(new[] { "follow 8" }, bobStory.Calls, "and leads on from there");
        }

        [Test] public void AHostsStartingRoom_NeverJumps()
        {
            var alice = Session(new FakeRoomSync(_server, "alice"), "alice");
            var story = new FakeStory();
            Run(alice.CreateAsync("kings-drum", "en", AlicePlayer));
            alice.AttachStory(story);
            story.Reach(0); story.Reach(1); story.Reach(2);
            CollectionAssert.IsEmpty(story.Calls, "a host's own clock never moves its own story");
        }

        [Test] public void AHostCatchingUp_DoesNotAnnounceAnOlderLine()
        {
            var aliceRoom = new FakeRoomSync(_server, "alice");
            var bobRoom = new FakeRoomSync(_server, "bob");
            var alice = Session(aliceRoom, "alice");
            var aliceStory = new FakeStory();
            var code = Run(alice.CreateAsync("kings-drum", "en", AlicePlayer));
            alice.AttachStory(aliceStory);
            var bob = Session(bobRoom, "bob");
            var bobStory = new FakeStory();
            Run(bob.JoinAsync(code, BobPlayer));
            bob.AttachStory(bobStory);
            aliceStory.Reach(5);

            var again = Session(new FakeRoomSync(_server, "alice"), "alice");
            Run(again.JoinAsync(code, AlicePlayer));
            var story = new FakeStory { LineIndex = 9 }; // somehow further on: nothing to catch up
            again.AttachStory(story);
            CollectionAssert.IsEmpty(story.Calls);
        }
    }

    /// <summary>In a Story Circle the host leads: a guest cannot pause, resume or skip, and always hears the story where the host is.</summary>
    public class GuestFollowsTheHostTests
    {
        sealed class FakeStory : ICircleNarration
        {
            public int LineIndex { get; set; }
            public int LineCount { get; set; } = 20;
            public bool Paused { get; set; }
            public bool Ended { get; set; }
            public bool Narrating { get; set; }
            public bool Following { get; set; }
            public Func<int, CancellationToken, Task> LineGate { get; set; }
            public event Action UserPaused;
            public readonly List<string> Calls = new List<string>();
            public void FollowTo(int line) { Calls.Add("follow " + line); LineIndex = line; Paused = false; }
            public void Pause() { Calls.Add("pause"); Paused = true; }
            public void Interrupt() { Calls.Add("interrupt"); Paused = true; }
            public void Resume(int line) { Calls.Add("resume " + line); Paused = false; }
            public void PauseByUser() { Paused = true; UserPaused?.Invoke(); }
            public void Reach(int line) { LineIndex = line; LineGate?.Invoke(line, CancellationToken.None).GetAwaiter().GetResult(); }
        }

        sealed class FakeSpeech : IStorySpeech
        {
            public Task<SpeechLine> PrepareAsync(string text, StoryLanguage language, CancellationToken ct) => Task.FromResult(new SpeechLine { Text = text });
            public Task PlayAsync(SpeechLine line, Action<double> onStart, CancellationToken ct) => Task.CompletedTask;
            public void SkipCurrent() { }
            public void StopAll() { }
        }

        static T Run<T>(Task<T> t) => t.GetAwaiter().GetResult();
        static readonly StoryLanguage En = StoryLanguages.Find("en");

        long _now;
        CircleSession _host, _guest;
        FakeStory _hostStory, _guestStory;

        [SetUp] public void SetUp()
        {
            _now = 5_000_000;
            var server = new FakeRoomServer { Now = () => _now };
            Func<int, CancellationToken, Task> noWait = (ms, ct) => Task.CompletedTask;
            _host = new CircleSession(new FakeRoomSync(server, "host"), "host", new FakeSpeech(), () => En, noWait, n => 0);
            _guest = new CircleSession(new FakeRoomSync(server, "guest"), "guest", new FakeSpeech(), () => En, noWait, n => 0);
            var code = Run(_host.CreateAsync("kings-drum", "en", new RoomPlayer { name = "H", platform = Platforms.Web }));
            _hostStory = new FakeStory();
            _host.AttachStory(_hostStory);
            Run(_guest.JoinAsync(code, new RoomPlayer { name = "G", platform = Platforms.Quest }));
            _guestStory = new FakeStory();
            _guest.AttachStory(_guestStory);
        }

        [Test] public void AGuestWhoseStoryStoppedHere_CatchesUpWithTheHost()
        {
            _hostStory.Reach(3);
            _guestStory.Pause(); // the app went to the background
            _hostStory.Reach(4); _hostStory.Reach(5);
            _guestStory.Calls.Clear();
            _guest.CatchUp();
            CollectionAssert.AreEqual(new[] { "follow 5" }, _guestStory.Calls, "where the host is now, not where the guest stopped");
            Assert.IsFalse(_guestStory.Paused);
        }

        [Test] public void CatchingUp_WithNothingNew_StillPlaysTheHostsLine()
        {
            _hostStory.Reach(3);
            _guestStory.Pause();
            _guestStory.Calls.Clear();
            _guest.CatchUp(); // the clock has not changed since the guest stopped: it must still be applied
            CollectionAssert.AreEqual(new[] { "follow 3" }, _guestStory.Calls);
        }

        [Test] public void CatchingUp_WhileTheHostHasPaused_StaysPaused()
        {
            _hostStory.Reach(3);
            _hostStory.PauseByUser();
            _guestStory.Calls.Clear();
            _guest.CatchUp();
            CollectionAssert.AreEqual(new[] { "pause" }, _guestStory.Calls, "only the host can resume");
        }

        [Test] public void TheHostsPauseAndResume_CarryTheGuest()
        {
            _hostStory.Reach(2);
            _hostStory.PauseByUser();
            Assert.IsTrue(_guestStory.Paused);
            _now += 3000;
            _hostStory.Reach(2); // the host resumes: the line is announced again
            Assert.IsFalse(_guestStory.Paused);
            Assert.AreEqual("follow 2", _guestStory.Calls[_guestStory.Calls.Count - 1]);
        }

        [Test] public void AGuestPausingOnTheirOwn_DoesNotPauseTheHost()
        {
            _hostStory.Reach(2);
            _guestStory.PauseByUser(); // were it possible: nothing goes to the room
            Assert.IsFalse(_hostStory.Paused);
            _hostStory.Calls.Clear();
            _hostStory.Reach(3);
            CollectionAssert.IsEmpty(_hostStory.Calls, "the host carries on");
        }

        [Test] public void CatchUp_DoesNothing_ForTheHost_OrOutsideARoom()
        {
            _hostStory.Reach(4);
            _hostStory.Calls.Clear();
            _host.CatchUp();
            CollectionAssert.IsEmpty(_hostStory.Calls);
            Run(_guest.LeaveAsync().ContinueWith(_ => 0));
            _guestStory.Calls.Clear();
            _guest.CatchUp();
            CollectionAssert.IsEmpty(_guestStory.Calls);
        }

        [Test] public void CatchUp_WaitsWhileTheGuestIsAsking()
        {
            _hostStory.Reach(3);
            Assert.IsTrue(_guest.RequestAsk());
            _guestStory.Calls.Clear();
            _guest.CatchUp();
            CollectionAssert.DoesNotContain(_guestStory.Calls, "follow 3", "the question comes first; the story is picked up after it");
        }

        // ---------- the controls ----------

        static (KitButton button, PinchTarget target, Func<int> presses) Button()
        {
            var go = new UnityEngine.GameObject("button");
            var b = go.AddComponent<KitButton>();
            var t = go.AddComponent<PinchTarget>();
            typeof(KitButton).GetMethod("Init", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).Invoke(b, new object[] { t });
            var n = 0;
            b.OnPress = () => n++;
            return (b, t, () => n);
        }

        [Test] public void ADisabledButton_IgnoresPinches_AndWorksAgainWhenEnabled()
        {
            var (b, t, presses) = Button();
            Assert.IsTrue(b.Interactable, "buttons start enabled");
            t.OnPinch(PinchKind.Short);
            Assert.AreEqual(1, presses());
            b.Interactable = false;
            t.OnPinch(PinchKind.Short);
            t.OnPinch(PinchKind.Long);
            Assert.AreEqual(1, presses(), "a guest's pause, resume and skip do nothing");
            b.Interactable = true;
            t.OnPinch(PinchKind.Short);
            Assert.AreEqual(2, presses());
            UnityEngine.Object.DestroyImmediate(b.gameObject);
        }

        [Test] public void Disabling_Twice_KeepsTheIconsOwnAlpha()
        {
            var (b, _, _) = Button();
            b.Interactable = false;
            b.Interactable = false;
            b.Interactable = true;
            Assert.IsTrue(b.Interactable);
            UnityEngine.Object.DestroyImmediate(b.gameObject);
        }
    }

    /// <summary>The offer survives a reload: it is kept on the device while you are in a circle and offered again at launch.</summary>
    public class CircleRejoinAfterReloadTests
    {
        const long Now = 10_000_000;
        string _saved = "untouched";
        CircleRejoin New() => new CircleRejoin(s => _saved = s);
        static Dictionary<string, RoomPlayer> WithFriend() => new Dictionary<string, RoomPlayer>
        {
            ["me"] = new RoomPlayer { online = true }, ["friend"] = new RoomPlayer { online = true },
        };

        [Test] public void BeingInACircle_IsKept_AndAReloadOffersItBack()
        {
            New().Remember("bcdfg", Now - 60_000, Now);
            Assert.AreEqual("BCDFG|" + (Now - 60_000 + RoomCode.LifetimeMs), _saved);
            var afterReload = New();
            Assert.IsTrue(afterReload.Restore(_saved, Now + 5_000));
            Assert.AreEqual("BCDFG", afterReload.Available(Now + 5_000));
        }

        [Test] public void TurningItDown_OrTheRoomEnding_ForgetsIt_OnTheDeviceToo()
        {
            var r = New();
            r.Remember("BCDFG", Now, Now);
            r.Clear();
            Assert.IsNull(_saved);
            Assert.IsFalse(New().Restore(_saved, Now));
        }

        [Test] public void LeavingACircleYouWereAloneIn_ForgetsIt()
        {
            var r = New();
            r.Remember("BCDFG", Now, Now);
            r.Offer("BCDFG", new Dictionary<string, RoomPlayer> { ["me"] = new RoomPlayer { online = true } }, "me", Now, Now);
            Assert.IsNull(_saved);
        }

        [Test] public void LeavingWhileAFriendStays_KeepsIt()
        {
            var r = New();
            r.Offer("BCDFG", WithFriend(), "me", Now, Now);
            StringAssert.StartsWith("BCDFG|", _saved);
        }

        [Test] public void ALapsedRecord_IsDroppedAtLaunch()
        {
            var r = New();
            Assert.IsFalse(r.Restore("BCDFG|" + Now, Now));
            Assert.IsNull(r.Code);
            Assert.IsNull(_saved, "and removed from the device");
        }

        [Test] public void LapsingLater_ForgetsIt_OnTheDeviceToo()
        {
            var r = New();
            r.Remember("BCDFG", Now, Now);
            Assert.IsNull(r.Available(Now + RoomCode.LifetimeMs));
            Assert.IsNull(_saved);
        }

        [TestCase("")]
        [TestCase(null)]
        [TestCase("BCDFG")]
        [TestCase("BCDFG|soon")]
        [TestCase("AEIOU|99999999999999")]
        [TestCase("BCDFG|1|2")]
        public void AnUnreadableRecord_OffersNothing(string saved)
        {
            var r = New();
            Assert.IsFalse(r.Restore(saved, Now));
            Assert.IsNull(r.Available(Now));
        }

        [Test] public void ARecordFromTheFuture_IsDistrusted()
        {
            var r = New();
            Assert.IsFalse(r.Restore("BCDFG|" + (Now + RoomCode.LifetimeMs + 60_000), Now), "no room lives longer than two hours");
        }

        [Test] public void Restoring_DoesNotWriteBack()
        {
            var r = New();
            _saved = "untouched";
            r.Restore("BCDFG|" + (Now + 1000), Now);
            Assert.AreEqual("untouched", _saved);
        }

        [Test] public void WithNoStorage_ItStillWorks()
        {
            var r = new CircleRejoin();
            Assert.IsTrue(r.Remember("BCDFG", Now, Now));
            r.Clear();
            Assert.IsNull(r.Code);
        }
    }

    /// <summary>Back keeps both players in the circle: the host returns to the list, the guest's story stops, and the next pick plays for both.</summary>
    public class CircleNextStoryTests
    {
        sealed class FakeStory : ICircleNarration
        {
            public int LineIndex { get; set; }
            public int LineCount { get; set; } = 20;
            public bool Paused { get; set; }
            public bool Ended { get; set; }
            public bool Narrating { get; set; }
            public bool Following { get; set; }
            public Func<int, CancellationToken, Task> LineGate { get; set; }
            public event Action UserPaused { add { } remove { } }
            public readonly List<string> Calls = new List<string>();
            public void FollowTo(int line) { Calls.Add("follow " + line); LineIndex = line; Paused = false; }
            public void Pause() { Calls.Add("pause"); Paused = true; }
            public void Interrupt() { Calls.Add("interrupt"); Paused = true; }
            public void Resume(int line) => Calls.Add("resume " + line);
            public void Reach(int line) { LineIndex = line; LineGate?.Invoke(line, CancellationToken.None).GetAwaiter().GetResult(); }
        }

        sealed class FakeSpeech : IStorySpeech
        {
            public Task<SpeechLine> PrepareAsync(string text, StoryLanguage language, CancellationToken ct) => Task.FromResult(new SpeechLine { Text = text });
            public Task PlayAsync(SpeechLine line, Action<double> onStart, CancellationToken ct) => Task.CompletedTask;
            public void SkipCurrent() { }
            public void StopAll() { }
        }

        static T Run<T>(Task<T> t) => t.GetAwaiter().GetResult();
        static void Run(Task t) => t.GetAwaiter().GetResult();
        static readonly StoryLanguage En = StoryLanguages.Find("en");

        long _now;
        CircleSession _host, _guest;
        FakeStory _hostStory, _guestStory;
        readonly List<RoomInfo> _guestInfo = new List<RoomInfo>();

        [SetUp] public void SetUp()
        {
            _now = 5_000_000;
            _guestInfo.Clear();
            var server = new FakeRoomServer { Now = () => _now };
            Func<int, CancellationToken, Task> noWait = (ms, ct) => Task.CompletedTask;
            _host = new CircleSession(new FakeRoomSync(server, "host"), "host", new FakeSpeech(), () => En, noWait, n => 0);
            _guest = new CircleSession(new FakeRoomSync(server, "guest"), "guest", new FakeSpeech(), () => En, noWait, n => 0);
            var code = Run(_host.CreateAsync("kings-drum", "en", new RoomPlayer { name = "H", platform = Platforms.Web }));
            _hostStory = new FakeStory();
            _host.AttachStory(_hostStory);
            Run(_host.SetStateAsync(RoomStates.Story));
            Run(_guest.JoinAsync(code, new RoomPlayer { name = "G", platform = Platforms.Quest }));
            _guestStory = new FakeStory();
            _guest.AttachStory(_guestStory);
            _guest.InfoChanged += _guestInfo.Add;
            _hostStory.Reach(6);
        }

        [Test] public void TheHostGoingBack_KeepsBothInTheCircle_AndStopsTheGuestsStory()
        {
            Run(_host.ReturnToListAsync());
            Assert.IsNotNull(_host.Code, "still in the circle");
            Assert.IsNotNull(_guest.Code);
            Assert.AreEqual(RoomStates.Lobby, _guestInfo[_guestInfo.Count - 1].state, "the guest's app goes back to the list on this");
            Assert.AreEqual("pause", _guestStory.Calls[_guestStory.Calls.Count - 1], "the guest's story stops with the host's");
        }

        [Test] public void TheNextStory_StartsForBoth_FromItsFirstLine_NotWhereTheLastOneWas()
        {
            Run(_host.ReturnToListAsync());
            Run(_host.ChangeStoryAsync("seven-hot-stones", "en"));
            Assert.AreEqual("seven-hot-stones", _guestInfo[_guestInfo.Count - 1].storyId, "the guest's app loads the host's pick");
            Assert.AreEqual("seven-hot-stones", _host.Info.storyId);

            var nextHost = new FakeStory();
            _host.AttachStory(nextHost);
            Run(_host.SetStateAsync(RoomStates.Story));
            Assert.AreEqual(RoomStates.Story, _guestInfo[_guestInfo.Count - 1].state);

            var nextGuest = new FakeStory();
            _guest.AttachStory(nextGuest);
            CollectionAssert.DoesNotContain(nextGuest.Calls, "follow 6", "the old story's line never carries over");
            nextHost.Reach(0);
            Assert.AreEqual("follow 0", nextGuest.Calls[nextGuest.Calls.Count - 1]);
            CollectionAssert.IsEmpty(nextHost.Calls, "the host's own story is never moved");
            nextHost.Reach(1);
            Assert.AreEqual("follow 1", nextGuest.Calls[nextGuest.Calls.Count - 1]);
        }

        [Test] public void AGuestCannotGoBackForEveryone_OrPickTheStory()
        {
            Run(_guest.ReturnToListAsync());
            Run(_guest.ChangeStoryAsync("seven-hot-stones", "en"));
            Assert.AreEqual("kings-drum", _host.Info.storyId);
            Assert.AreEqual(RoomStates.Story, _host.Info.state);
            Assert.IsNotNull(_guest.Code, "the guest is still in the circle");
            _hostStory.Reach(7);
            CollectionAssert.DoesNotContain(_guestStory.Calls, "follow 7", "the guest stepped out of the telling: its story is detached");
        }

        [Test] public void AGuestWhoSteppedOut_RejoinsTheTelling_AtTheHostsLine()
        {
            _guest.DetachStory();
            _hostStory.Reach(9);
            var again = new FakeStory();
            _guest.AttachStory(again);
            CollectionAssert.AreEqual(new[] { "follow 9" }, again.Calls);
        }
    }
}

