using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HypaCore;
using HypaCore.Hybrid;
using NUnit.Framework;
using UnityEngine;

namespace HypaStories.Tests
{
    /// <summary>
    /// The participant (not the host) asks a question in a Story Circle: the real guest StoryPlayer, AskFlow and CircleSession over a
    /// fake room. The question must reach the answer, the answer must be spoken on the asker's device and sent to the host, and the
    /// story must carry on afterwards. Same wiring as StoryApp.NewCircleAsync.
    /// </summary>
    public class GuestAsksTests
    {
        sealed class Speech : IStorySpeech, ISharedSpeech
        {
            public readonly List<string> Prepared = new List<string>(), Played = new List<string>(), PreparedShared = new List<string>();
            public Task<SpeechLine> PrepareAsync(string text, StoryLanguage language, CancellationToken ct) { Prepared.Add(text); return Task.FromResult(new SpeechLine { Text = text }); }
            public Task<SpeechLine> PrepareSharedAsync(string text, StoryLanguage language, CancellationToken ct) { PreparedShared.Add(text); return Task.FromResult(new SpeechLine { Text = text }); }
            public Task PlayAsync(SpeechLine line, Action<double> onStart, CancellationToken ct) { Played.Add(line.Text); onStart?.Invoke(0); return Task.CompletedTask; }
            public void SkipCurrent() { }
            public void StopAll() { }
        }

        sealed class Session : IListenSession
        {
            public Task<ListenResult> Result { get; set; } = new TaskCompletionSource<ListenResult>().Task;
            public void Stop() { }
            public void Cancel() { }
        }

        sealed class Mic : IListener
        {
            public int Starts;
            public IListenSession Listen(StoryLanguage language, Action<float> onLevel) { Starts++; return new Session(); }
        }

        sealed class Qa : IStoryQa
        {
            public string Mode => "fake";
            public int Asked;
            public Task AnswerAsync(QaRequest req, Action<string, int, bool> onSentence, CancellationToken ct)
            {
                Asked++;
                onSentence("Dodo is a creature the town fears.", 0, false);
                onSentence("Nobody dares to meet it.", 1, true);
                return Task.CompletedTask;
            }
        }

        sealed class View : IAskView
        {
            public readonly List<AskState> States = new List<AskState>();
            public void SetState(AskState state, string text) => States.Add(state);
            public void SetLevel(float level01) { }
            public void SetQuestion(string text) { }
            public void SetAnswer(string text) { }
            public void SetSuggestions(string[] questions) { }
        }

        static readonly StoryLanguage En = StoryLanguages.Find("en");

        FakeRoomServer _server;
        FakeRoomSync _aliceRoom, _bobRoom;
        CircleSession _alice, _bob;
        StoryPlayer _hostStory, _guestStory;
        Speech _hostSpeech, _guestSpeech;
        Mic _guestMic;
        Qa _guestQa;
        View _guestView;
        AskFlow _guestAsk, _askUnderTest;
        GameObject _go;
        string _code;

        static void Run(Task t) => t.GetAwaiter().GetResult();
        static T Run<T>(Task<T> t) => t.GetAwaiter().GetResult();

        [SetUp] public void SetUp()
        {
            var was = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(null);
            _go = new GameObject("voices");
            _server = new FakeRoomServer { Now = () => 5_000_000 };
            _aliceRoom = new FakeRoomSync(_server, "alice");
            _bobRoom = new FakeRoomSync(_server, "bob");
            _hostSpeech = new Speech(); _guestSpeech = new Speech();
            Func<int, CancellationToken, Task> delay = (ms, ct) => Task.CompletedTask;
            _alice = new CircleSession(_aliceRoom, "alice", _hostSpeech, () => En, delay, n => 0);
            _bob = new CircleSession(_bobRoom, "bob", _guestSpeech, () => En, delay, n => 0);

            var story = StoryLibrary.Find("seven-hot-stones");
            _hostStory = new StoryPlayer(_go.AddComponent<StoryVoice>());
            _guestStory = new StoryPlayer(_go.AddComponent<StoryVoice>());
            _hostStory.Load(story, En); _guestStory.Load(story, En);

            // the guest's AskFlow, wired as StoryApp.NewCircleAsync does
            _guestMic = new Mic(); _guestQa = new Qa(); _guestView = new View();
            _guestAsk = new AskFlow(_guestStory, _guestSpeech, _guestMic, _guestQa, _guestView, () => En, on => { }, () => 0, n => 0);
            _guestAsk.Sentence += (i, text, last) => _bob.OnLocalSentence(i, text, last);
            _guestAsk.Ended += () => _bob.OnLocalAskEnded();
            _askUnderTest = _guestAsk;
            _bob.BeginAsk += () =>
            {
                var started = _askUnderTest.BeginAsync();
                if (started.IsCompleted && _askUnderTest.State == AskState.Idle) _bob.OnLocalAskEnded();
            };
            _bob.CancelAsk += () => _askUnderTest.Cancel();

            _code = Run(_alice.CreateAsync("seven-hot-stones", "en", new RoomPlayer { name = "Alice", platform = Platforms.Web }));
            _hostStory.Live = true; _hostStory.Running = true;
            _alice.AttachStory(_hostStory);
            Run(_bob.JoinAsync(_code, new RoomPlayer { name = "Bob", platform = Platforms.Web }));
            _guestStory.Live = true;
            _guestStory.StartFollowing();
            _bob.AttachStory(_guestStory);
            SynchronizationContext.SetSynchronizationContext(was);
        }

        [TearDown] public void TearDown()
        {
            _alice.Dispose(); _bob.Dispose();
            UnityEngine.Object.DestroyImmediate(_go);
        }

        [Test] public void TheParticipantAsks_TheirDeviceAnswersAndSendsItToTheHost_AndTheStoryCarriesOn()
        {
            var was = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(null);
            try
            {
                Assert.IsTrue(_guestStory.CanAsk, "a following guest can ask");
                Assert.IsTrue(_bob.RequestAsk());
                Assert.AreEqual("bob", _bob.Turn);
                Assert.AreEqual(1, _guestMic.Starts, "the guest's microphone opened");
                Assert.AreEqual(AskState.Listening, _guestAsk.State);
                Assert.IsTrue(_guestStory.Asking, "the guest's story stopped for the question");

                _guestAsk.SubmitText("Who is Dodo?"); // a suggested question, as the panel offers
                SpinUntil(() => _guestAsk.State == AskState.Idle);

                Assert.AreEqual(1, _guestQa.Asked, "Hypa was asked the question once");
                CollectionAssert.Contains(_guestView.States, AskState.Answering, "the storyteller answered");
                CollectionAssert.Contains(_guestSpeech.Played, "Dodo is a creature the town fears.", "and spoke it on the asker's own device");
                CollectionAssert.Contains(_guestSpeech.Played, "Nobody dares to meet it.");
                CollectionAssert.AreEqual(new[] { "Dodo is a creature the town fears.", "Nobody dares to meet it." }, _hostSpeech.PreparedShared, "the host plays the guest's clips");
                Assert.IsNull(_alice.Turn, "the turn is over");
                Assert.IsFalse(_guestStory.Asking, "the guest's story is back to following");
            }
            finally { SynchronizationContext.SetSynchronizationContext(was); }
        }


        // ---------- with the real voices and the shared room ----------

        StoryVoice RealVoice(string who, List<string> asked)
        {
            var child = new GameObject(who);
            child.transform.SetParent(_go.transform);
            var v = child.AddComponent<StoryVoice>();
            v.Init(child.transform);
            v.ForceTts = true;
            v.SpeakOverride = (text, label, voice, model, ct) =>
            {
                asked.Add(who + ": " + text);
                return Task.FromResult(new HypaSpeech
                {
                    AudioBytes = Encoding.UTF8.GetBytes("take " + asked.Count + ": " + text), Mime = "audio/wav", Provider = "hypaai", Model = "orpheus",
                    Voice = string.IsNullOrEmpty(voice) ? "Auto-" + who : voice,
                });
            };
            v.ClipLoader = async (speech, ct) =>
            {
                var bytes = await HypaAudioPlayer.BytesAsync(speech, ct);
                return AudioClip.Create(Encoding.UTF8.GetString(bytes), 800, 1, 8000, false);
            };
            return v;
        }

        [Test] public void TheParticipantAsks_WithTheSharedVoice_TheyAreAnsweredInTheStorysVoice_AndTheHostHearsIt()
        {
            var was = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(null);
            HypaAudioPlayer.RunInline = true;
            try
            {
                var asked = new List<string>();
                var hostVoice = RealVoice("host", asked);
                var guestVoice = RealVoice("guest", asked);
                var polls = new List<TaskCompletionSource<bool>>();
                Func<int, CancellationToken, Task> poll = (ms, ct) => { var t = new TaskCompletionSource<bool>(); polls.Add(t); return t.Task; };
                hostVoice.Share = new VoiceShare(_aliceRoom, poll);
                guestVoice.Share = new VoiceShare(_bobRoom, poll);
                var hostPlayer = new StoryPlayer(hostVoice); var guestPlayer = new StoryPlayer(guestVoice);
                var story = StoryLibrary.Find("seven-hot-stones");
                hostPlayer.Load(story, En); guestPlayer.Load(story, En);
                // the story opens on both: the host asks for the opening line and the fixed lines and shares them; the guest asks ahead
                Run(hostPlayer.PrepareAsync(CancellationToken.None));
                Run(guestPlayer.PrepareAsync(CancellationToken.None));
                var hostCalls = asked.Count;
                Assert.IsTrue(asked.All(a => a.StartsWith("host: ")), "the guest asks Hypa for nothing when the story opens");
                foreach (var t in polls.ToArray()) { polls.Remove(t); t.TrySetResult(true); }

                // the guest's question, on the real voices and the shared room
                var hostSession = _alice; var guestSession = _bob;
                var ask = new AskFlow(guestPlayer, guestVoice, _guestMic, _guestQa, _guestView, () => En, on => { }, () => 0, n => 0);
                ask.Sentence += (i, text, last) => guestSession.OnLocalSentence(i, text, last);
                ask.Ended += () => guestSession.OnLocalAskEnded();
                _askUnderTest = ask; // the session's Begin/Cancel handlers (set up in SetUp) now drive this flow
                guestPlayer.Live = true; guestPlayer.StartFollowing();
                guestSession.AttachStory(guestPlayer);

                Assert.IsTrue(guestSession.RequestAsk());
                ask.SubmitText("Who is Dodo?");
                // the room's clip lookups answer as time passes (the fake poll waits for us)
                void Pump() { foreach (var t in polls.ToArray()) { polls.Remove(t); t.TrySetResult(true); } }
                // the answer is spoken (asked of Hypa) on the guest's own device in the room's voice. Playing a clip to its end needs a
                // running audio engine, which a batch-mode edit test has not got, so this stops once the answer's sentences are made.
                SpinUntil(() => { Pump(); return asked.Count(x => x.StartsWith("guest: ")) >= 2; });

                Assert.AreEqual(1, _guestQa.Asked, "Hypa was asked the question");
                var answerCalls = asked.Skip(hostCalls).ToList();
                CollectionAssert.Contains(answerCalls, "guest: Dodo is a creature the town fears.", "the guest's device spoke the answer's first sentence");
                CollectionAssert.Contains(answerCalls, "guest: Nobody dares to meet it.");
                Assert.AreEqual("bob", guestSession.Turn, "their turn is still on while the storyteller speaks the answer");
                ask.Cancel(); // (the end of the question needs the clips to play out; the fake-speech test above covers it)
            }
            finally { HypaAudioPlayer.RunInline = false; SynchronizationContext.SetSynchronizationContext(was); }
        }


        [Test] public void TheHostAsksFirst_ThenTheParticipantAsks_AndIsAnsweredToo()
        {
            var was = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(null);
            try
            {
                // the host's own AskFlow, wired the same way
                var hostMic = new Mic(); var hostQa = new Qa(); var hostView = new View();
                var hostAsk = new AskFlow(_hostStory, _hostSpeech, hostMic, hostQa, hostView, () => En, on => { }, () => 0, n => 0);
                hostAsk.Sentence += (i, text, last) => _alice.OnLocalSentence(i, text, last);
                hostAsk.Ended += () => _alice.OnLocalAskEnded();
                _alice.BeginAsk += () => { var started = hostAsk.BeginAsync(); if (started.IsCompleted && hostAsk.State == AskState.Idle) _alice.OnLocalAskEnded(); };
                var shown = new List<string>();
                _bob.AnswerShown += text => shown.Add(text ?? "<end>");

                // 1. the host asks, the participant hears the answer
                Assert.IsTrue(_alice.RequestAsk());
                Assert.AreEqual("alice", _bob.Turn, "the participant sees whose turn it is");
                hostAsk.SubmitText("Who is Dodo?");
                SpinUntil(() => hostAsk.State == AskState.Idle && _bob.Turn == null);
                CollectionAssert.AreEqual(new[] { "Dodo is a creature the town fears.", "Nobody dares to meet it." }, _guestSpeech.PreparedShared);
                SpinUntil(() => shown.Contains("<end>"));
                Assert.AreEqual("<end>", shown[shown.Count - 1], "the participant's view of the host's question ended");

                // 2. now the participant asks
                Assert.IsTrue(_bob.RequestAsk(), "the participant may ask now");
                Assert.AreEqual("bob", _bob.Turn);
                Assert.AreEqual(AskState.Listening, _guestAsk.State, "their microphone is open");
                _guestAsk.SubmitText("Who is Dodo?");
                SpinUntil(() => _guestAsk.State == AskState.Idle);
                Assert.AreEqual(1, _guestQa.Asked, "Hypa was asked the participant's question");
                CollectionAssert.Contains(_guestView.States, AskState.Answering, "and answered");
                CollectionAssert.Contains(_guestSpeech.Played, "Dodo is a creature the town fears.");
                SpinUntil(() => _alice.Turn == null);
                Assert.IsNull(_alice.Turn);
            }
            finally { SynchronizationContext.SetSynchronizationContext(was); }
        }

        static void SpinUntil(Func<bool> done, int seconds = 5)
        {
            var until = DateTime.UtcNow.AddSeconds(seconds);
            while (!done() && DateTime.UtcNow < until) Thread.Sleep(5);
        }
    }
}
