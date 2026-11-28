using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using HypaCore.Hybrid;
using NUnit.Framework;

namespace HypaStories.Tests
{
    /// <summary>
    /// A Story Circle and its game race when a player is in the room as a circle identity (their token failed): the story, the
    /// turns and the race all follow the room's uid, never the signed-in one.
    /// </summary>
    public class CircleIdentityTests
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
            public void FollowTo(int line) { Calls.Add("follow " + line); LineIndex = line; }
            public void Pause() => Calls.Add("pause");
            public void Interrupt() => Calls.Add("interrupt");
            public void Resume(int line) => Calls.Add("resume " + line);
            public void Reach(int line) { LineIndex = line; LineGate?.Invoke(line, CancellationToken.None).GetAwaiter().GetResult(); }
        }

        sealed class FakeSpeech : IStorySpeech
        {
            public readonly List<string> Spoken = new List<string>();
            public Task<SpeechLine> PrepareAsync(string text, StoryLanguage language, CancellationToken ct) => Task.FromResult(new SpeechLine { Text = text });
            public Task PlayAsync(SpeechLine line, Action<double> onStart, CancellationToken ct) { Spoken.Add(line.Text); return Task.CompletedTask; }
            public void SkipCurrent() { }
            public void StopAll() { }
        }

        static T Run<T>(Task<T> t) => t.GetAwaiter().GetResult();
        static void Run(Task t) => t.GetAwaiter().GetResult();
        static readonly StoryLanguage En = StoryLanguages.Find("en");
        static readonly Func<int, CancellationToken, Task> NoWait = (ms, ct) => Task.CompletedTask;

        long _now;
        FakeRoomServer _server;

        [SetUp] public void SetUp() { _now = 5_000_000; _server = new FakeRoomServer { Now = () => _now }; }

        FakeRoomSync CircleRoom(string circleUid, string account, string type = RoomAccountTypes.Anonymous, string reason = RoomFallbackReasons.TokenFailed)
            => new FakeRoomSync(_server, identity: RoomIdentity.Circle(circleUid, account, type, reason));

        [Test] public void AHostOnACircleIdentity_HostsUnderIt_AndTheGuestSeesIt()
        {
            var aliceRoom = CircleRoom("circle-alice", "alice");
            var alice = new CircleSession(aliceRoom, "alice", new FakeSpeech(), () => En, NoWait, n => 0);
            var bob = new CircleSession(new FakeRoomSync(_server, "bob"), "bob", new FakeSpeech(), () => En, NoWait, n => 0);

            var code = Run(alice.CreateAsync("kings-drum", "en", new RoomPlayer { name = "Alice", platform = Platforms.Web }));
            Assert.AreEqual("circle-alice", alice.Uid, "the room's uid, not the signed-in one");
            Assert.AreEqual("circle-alice", alice.Info.host);
            Assert.IsTrue(alice.IsHost);

            var info = Run(bob.JoinAsync(code, new RoomPlayer { name = "Bob", platform = Platforms.Android }));
            Assert.AreEqual("circle-alice", info.host);
            Assert.IsTrue(bob.Players.ContainsKey("circle-alice"));
            Assert.AreEqual("Alice", bob.Players["circle-alice"].name, "the friend still sees the player's name");
            Assert.IsFalse(bob.Players.ContainsKey("alice"));

            var room = alice.Room.Identity;
            Assert.AreEqual("alice", room.Account, "traceable to the signed-in account");
            Assert.AreEqual(RoomFallbackReasons.TokenFailed, room.Reason);
        }

        [Test] public void TheStoryAndTurns_FollowTheCircleIdentity()
        {
            var bobVoice = new FakeSpeech();
            var aliceVoice = new FakeSpeech();
            var alice = new CircleSession(new FakeRoomSync(_server, "alice"), "alice", aliceVoice, () => En, NoWait, n => 0);
            var bob = new CircleSession(CircleRoom("circle-bob", "bob", RoomAccountTypes.Linked, RoomFallbackReasons.Refused), "bob", bobVoice, () => En, NoWait, n => 0);
            var aliceStory = new FakeStory(); var bobStory = new FakeStory();

            var code = Run(alice.CreateAsync("kings-drum", "en", new RoomPlayer { name = "Alice", platform = Platforms.Web }));
            alice.AttachStory(aliceStory);
            Run(bob.JoinAsync(code, new RoomPlayer { name = "Bob", platform = Platforms.Quest }));
            bob.AttachStory(bobStory);
            Assert.IsTrue(bobStory.Following);

            aliceStory.Reach(3);
            CollectionAssert.Contains(bobStory.Calls, "follow 3", "the guest on a circle identity follows the story");

            Assert.IsTrue(bob.RequestAsk());
            Assert.AreEqual("circle-bob", alice.Turn, "the host sees the turn under the room's uid");
            Assert.AreEqual("circle-bob", bob.Turn, "and so does the asker: it is their own turn");
            Assert.IsFalse(alice.RequestAsk(), "the turn is locked to the circle identity");

            bob.OnLocalSentence(0, "The drum was a gift.", true);
            CollectionAssert.AreEqual(new[] { "The drum was a gift." }, aliceVoice.Spoken, "the answer reaches the other player");
            CollectionAssert.IsEmpty(bobVoice.Spoken, "the asker does not hear their own answer twice");
        }

        [Test] public void ASessionWithNoSignedInUid_StillWorks_OnTheCircleIdentity()
        {
            var room = CircleRoom("circle-none", null, RoomAccountTypes.None, RoomFallbackReasons.NoSignIn);
            var s = new CircleSession(room, null, new FakeSpeech(), () => En, NoWait, n => 0);
            Assert.AreEqual("circle-none", s.Uid, "the room's uid fills in for the missing sign-in");
            Run(s.CreateAsync("kings-drum", "en", new RoomPlayer { name = "Friend", platform = Platforms.Web }));
            Assert.IsTrue(s.IsHost);
            Assert.AreEqual("circle-none", s.Info.host);
            Assert.IsNull(s.Room.Identity.Account);
            Assert.AreEqual(RoomAccountTypes.None, s.Room.Identity.AccountType);
        }

        [Test] public void TheHandover_GoesToTheCircleIdentity()
        {
            var alice = new CircleSession(new FakeRoomSync(_server, "alice"), "alice", new FakeSpeech(), () => En, NoWait, n => 0);
            var bob = new CircleSession(CircleRoom("circle-bob", "bob"), "bob", new FakeSpeech(), () => En, NoWait, n => 0);
            var code = Run(alice.CreateAsync("kings-drum", "en", new RoomPlayer { name = "Alice", platform = Platforms.Web }));
            Run(bob.JoinAsync(code, new RoomPlayer { name = "Bob", platform = Platforms.Quest }));
            Run(alice.LeaveAsync());
            Assert.IsTrue(bob.IsHost, "the circle identity takes the room");
            Assert.AreEqual("circle-bob", bob.Info.host);
        }

        // ---------- the race ----------

        [Test] public void TheRace_CountsTheCircleIdentityAsYou()
        {
            var aliceRoom = CircleRoom("circle-alice", "alice");
            var bobRoom = new FakeRoomSync(_server, "bob");
            long local = 0;
            var alice = new GameRace(aliceRoom, "alice", localMs: () => local);
            var bob = new GameRace(bobRoom, "bob", localMs: () => local);
            var code = Run(aliceRoom.CreateAsync("seven-hot-stones", "en", new RoomPlayer { name = "Ada", platform = Platforms.Web }));
            Run(bobRoom.JoinAsync(code, new RoomPlayer { name = "Bayo", platform = Platforms.Android }));

            alice.Start();
            _now = alice.StartAtServerMs;
            alice.Tick(); bob.Tick();
            alice.Report(10);

            var mine = alice.Standings()[0];
            Assert.AreEqual("circle-alice", mine.Uid, "your own standing is under the room's uid");
            Assert.AreEqual("Ada", mine.Name);
            Assert.AreEqual(10, bob.Standings()[1].Score, "the other player sees the circle identity's score");
            Assert.AreEqual("circle-alice", bob.Standings()[1].Uid);

            alice.Finish(70, 52_000);
            bob.Finish(60, 41_000);
            Assert.IsTrue(alice.Result.YouWon, "a win by the circle identity is your win");
            Assert.AreEqual("circle-alice", bob.Result.WinnerUid);
            Assert.AreEqual("Ada", bob.Result.WinnerName);
            Assert.IsFalse(bob.Result.YouWon);
        }

        [Test] public void TheRace_UsesTheRoomsUid_AsSoonAsTheRoomHasOne()
        {
            var race = new GameRace(CircleRoom("circle-alice", "alice"), "alice");
            Assert.AreEqual("circle-alice", race.Standings()[0].Uid);
        }
    }
}
