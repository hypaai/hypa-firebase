using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using HypaCore;
using HypaCore.Hybrid;
using HypaCore.Offline;
using NUnit.Framework;

namespace HypaStories.Tests
{
    public class OfflineQuestionsTests
    {
        [TearDown]
        public void TearDown()
        {
            DeviceSpeechRecognizer.Override(null);
            WebQuestionInput.Override(null);
        }

        // ---------- DeviceSpeechLocale (strict same-language, never maps African/unknown to en-US) ----------

        [TestCase("en", "en-US")]
        [TestCase("English", "en-US")]
        [TestCase("fr", "fr-FR")]
        [TestCase("French", "fr-FR")]
        [TestCase("es", "es-ES")]
        [TestCase("Spanish", "es-ES")]
        [TestCase("sw", "sw-KE")]
        [TestCase("Swahili", "sw-KE")]
        [TestCase("yo", "yo-NG")]
        [TestCase("Yoruba", "yo-NG")]
        [TestCase("Yorùbá", "yo-NG")]
        [TestCase("ha", "ha-NG")]
        [TestCase("Hausa", "ha-NG")]
        [TestCase("ig", "ig-NG")]
        [TestCase("Igbo", "ig-NG")]
        [TestCase("pcm", "pcm-NG")]
        [TestCase("Pidgin", "pcm-NG")]
        [TestCase("YO", "yo-NG")]
        [TestCase("  fr ", "fr-FR")]
        [TestCase("", "")]
        [TestCase(null, "")]
        [TestCase("zz", "")]
        public void DeviceSpeechLocale_MapsExactBcp47CodesWithoutEnglishFallback(string code, string expected)
        {
            Assert.AreEqual(expected, DeviceSpeechLocale.ForLanguageCode(code));
        }

        // ---------- Strict same-language DeviceSpeechRecognizer.SupportsLanguage ----------

        [Test]
        public void FakeDeviceSpeechRecognizer_SupportsLanguage_StrictlyChecksLocaleWithNoEnglishFallback()
        {
            var onDevice = new FakeDeviceSpeechRecognizer
            {
                Available = true,
                SupportedLocales = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "en-US", "fr-FR", "es-ES" },
            };

            Assert.IsTrue(onDevice.SupportsLanguage("en-US"));
            Assert.IsTrue(onDevice.SupportsLanguage("fr-FR"));
            Assert.IsFalse(onDevice.SupportsLanguage("yo-NG"));
            Assert.IsFalse(onDevice.SupportsLanguage("ha-NG"));
            Assert.IsFalse(onDevice.SupportsLanguage("ig-NG"));
            Assert.IsFalse(onDevice.SupportsLanguage("pcm-NG"));
            Assert.IsFalse(onDevice.SupportsLanguage(""));
            Assert.IsFalse(onDevice.SupportsLanguage(null));

            // Direct RecognizeOnceAsync on an unsupported African locale must fail cleanly and NEVER retry with en-US.
            Assert.ThrowsAsync<DeviceSpeechLocaleUnavailableException>(async () =>
                await onDevice.RecognizeOnceAsync("yo-NG", null, null, CancellationToken.None));
            CollectionAssert.AreEqual(new[] { "yo-NG" }, onDevice.RequestedLocales);
        }

        [Test]
        public void NoDeviceSpeechRecognizer_SupportsLanguage_AlwaysFalse()
        {
            var none = new NoDeviceSpeechRecognizer();
            Assert.IsFalse(none.Available);
            Assert.IsFalse(none.SupportsLanguage("en-US"));
            Assert.IsFalse(none.SupportsLanguage("yo-NG"));
        }

        // ---------- HybridListener routing ----------

        [Test]
        public async Task HybridListener_WhenOnline_DelegatesToOnlineListenerAndForwardsPartials()
        {
            var online = new FakeOnlineListener("online answer");
            var onDevice = new FakeDeviceSpeechRecognizer { Available = true, Transcript = "offline answer" };
            var hybrid = new HybridListener(online, onDevice, () => true, clockMs: () => 1000.0);

            var partials = new List<string>();
            hybrid.SetPartialHandler(p => partials.Add(p));

            var session = hybrid.Listen(StoryLanguages.Find("yo"), _ => { });
            var result = await session.Result;

            Assert.AreEqual(1, online.ListenCount);
            Assert.AreEqual("online answer", result.Transcript);
            Assert.IsEmpty(onDevice.RequestedLocales);
            CollectionAssert.AreEqual(new[] { "online partial" }, partials);
        }

        [Test]
        public async Task HybridListener_WhenOfflineAndLanguageSupported_UsesOnDeviceSpeechRecognizer()
        {
            var online = new FakeOnlineListener("online answer");
            var onDevice = new FakeDeviceSpeechRecognizer
            {
                Available = true,
                SupportedLocales = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "en-US", "fr-FR" },
                Transcript = "What happened to the stones?",
                Partials = new[] { "What happened" },
                Levels = new[] { 0.25f, 0.8f },
            };
            var hybrid = new HybridListener(online, onDevice, () => false, clockMs: () => 2500.0);

            var partials = new List<string>();
            var levels = new List<float>();
            hybrid.SetPartialHandler(p => partials.Add(p));

            var session = hybrid.Listen(StoryLanguages.Find("fr"), l => levels.Add(l));
            var result = await session.Result;

            Assert.AreEqual(0, online.ListenCount);
            CollectionAssert.AreEqual(new[] { "fr-FR" }, onDevice.RequestedLocales);
            Assert.AreEqual("What happened to the stones?", result.Transcript);
            Assert.IsTrue(result.Spoke);
            Assert.IsFalse(result.Typed);
            Assert.AreEqual(0.8f, result.Peak, 1e-4f);
            CollectionAssert.AreEqual(new[] { "What happened" }, partials);
            Assert.IsTrue(levels.Count >= 2);
        }

        [Test]
        public void HybridListener_WhenOfflineLocaleUnsupported_ThrowsInvalidOperationExceptionWithNoEnglishFallback()
        {
            var online = new FakeOnlineListener("unused");
            var onDevice = new FakeDeviceSpeechRecognizer
            {
                Available = true,
                SupportedLocales = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "en-US", "fr-FR" },
                Transcript = "should never be called",
            };

            var hybrid = new HybridListener(online, onDevice, () => false, clockMs: () => 3000.0);

            Assert.Throws<InvalidOperationException>(() => hybrid.Listen(StoryLanguages.Find("yo"), _ => { }));
            Assert.Throws<InvalidOperationException>(() => hybrid.Listen(StoryLanguages.Find("pcm"), _ => { }));
            Assert.AreEqual(0, online.ListenCount);
            Assert.IsEmpty(onDevice.RequestedLocales);
        }

        [Test]
        public void HybridListener_WhenOfflineAndDeviceUnavailable_ThrowsInvalidOperationExceptionForSuggestionFallback()
        {
            var online = new FakeOnlineListener("unused");
            var unavailable = new NoDeviceSpeechRecognizer();
            var webInput = new FakeWebQuestionInput();
            var hybrid = new HybridListener(online, unavailable, () => false, webInput, clockMs: () => 1000.0);

            Assert.IsFalse(unavailable.Available);
            Assert.AreSame(webInput, hybrid.WebInput);
            Assert.Throws<InvalidOperationException>(() => hybrid.Listen(StoryLanguages.Find("en"), _ => { }));
            Assert.AreEqual(0, online.ListenCount);
        }

        [Test]
        public void HybridListener_StopAndCancel_ForwardToOnDeviceRecognizer()
        {
            var tcs = new TaskCompletionSource<string>();
            var onDevice = new FakeDeviceSpeechRecognizer
            {
                Available = true,
                OnRecognize = (locale, onLevel, onPartial, ct) => tcs.Task,
            };
            var hybrid = new HybridListener(new FakeOnlineListener("unused"), onDevice, () => false, clockMs: () => 1000.0);

            var session = hybrid.Listen(StoryLanguages.Find("en"), _ => { });
            session.Stop();
            session.Cancel();

            Assert.AreEqual(1, onDevice.StopCount);
            Assert.AreEqual(1, onDevice.CancelCount);
            Assert.IsFalse(session.Result.IsCompleted);
        }

        // ---------- Tier 5: AskFlow never hangs on "Listening..." when offline STT unsupported or cloud STT fails ----------

        [Test]
        public async Task AskFlow_WhenOfflineLanguageUnsupported_FallsThroughToTier5AndAcceptsTypedOrSuggestedQuestion()
        {
            var webInput = new FakeWebQuestionInput();
            WebQuestionInput.Override(webInput);

            var onDevice = new FakeDeviceSpeechRecognizer
            {
                Available = true,
                SupportedLocales = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "en-US" },
            };
            var hybrid = new HybridListener(new FakeOnlineListener("unused"), onDevice, () => false, webInput, clockMs: () => 1000.0);
            var narration = new FakeNarration();
            var speech = new FakeSpeech();
            var qa = new FakeQa("Because the tortoise was clever.");
            var view = new FakeAskView();
            var yoruba = StoryLanguages.Find("yo");

            var ask = new AskFlow(narration, speech, hybrid, qa, view, () => yoruba, _ => { }, () => 1000.0, _ => 0);

            var run = ask.BeginAsync();

            // Must not stay stuck on "Listening...": view shows unavailable message and WebGL text input opens.
            StringAssert.Contains("pick a question", view.LastStateText);
            Assert.IsTrue(webInput.IsVisible);
            Assert.AreEqual(1, webInput.ShowCount);
            Assert.IsEmpty(onDevice.RequestedLocales);

            // Submitting via WebQuestionInput resolves the question and completes cleanly.
            webInput.SimulateSubmit("Why did the tortoise climb?");
            await run;

            Assert.AreEqual("Why did the tortoise climb?", qa.LastQuestion);
            Assert.IsFalse(webInput.IsVisible);
            Assert.AreEqual(AskState.Idle, ask.State);
            Assert.AreEqual(1, narration.ResumeCount);
        }

        [Test]
        public async Task AskFlow_WhenOnlineCloudSttFails_ShowsWebQuestionInputAndAllowsTypingOrPickingChip()
        {
            var webInput = new FakeWebQuestionInput();
            WebQuestionInput.Override(webInput);

            var failingOnline = new FailingOnlineListener(new HypaException(HypaErrorKind.Unavailable, "ASR failed"));
            var hybrid = new HybridListener(failingOnline, new NoDeviceSpeechRecognizer(), () => true, webInput, clockMs: () => 1000.0);
            var narration = new FakeNarration();
            var speech = new FakeSpeech();
            var qa = new FakeQa("The fire keeps the village warm.");
            var view = new FakeAskView();
            var english = StoryLanguages.Find("en");

            var ask = new AskFlow(narration, speech, hybrid, qa, view, () => english, _ => { }, () => 1000.0, _ => 0);

            var run = ask.BeginAsync();

            // Online cloud STT faulted -> AskFlow leaves "Listening..." text, shows WebQuestionInput, waits for Tier 5 input.
            StringAssert.Contains("pick a question", view.LastStateText);
            Assert.IsTrue(webInput.IsVisible);
            Assert.AreEqual(1, webInput.ShowCount);

            // User picks a suggested question chip (or types via WebQuestionInput).
            ask.SubmitText("Why is the fire lit?");
            await run;

            Assert.AreEqual("Why is the fire lit?", qa.LastQuestion);
            Assert.IsFalse(webInput.IsVisible);
            Assert.AreEqual(AskState.Idle, ask.State);
            Assert.AreEqual(1, narration.ResumeCount);
        }

        [Test]
        public async Task AskFlow_WhenCloudTranscriptionIsRejected_UsesOnDeviceTranscript()
        {
            var onDevice = new FakeDeviceSpeechRecognizer { Available = true, Transcript = "Why is the fire lit?" };
            var online = new FailingOnlineListener(new HypaException(HypaErrorKind.Unauthorized, "Sign-in failed", 401));
            var hybrid = new HybridListener(online, onDevice, () => true, clockMs: () => 1000.0);
            var qa = new FakeQa("The fire keeps the village warm.");
            var ask = new AskFlow(new FakeNarration(), new FakeSpeech(), hybrid, qa, new FakeAskView(),
                () => StoryLanguages.Find("en"), _ => { }, () => 1000.0, _ => 0);

            try
            {
                await ask.BeginAsync();
                CollectionAssert.AreEqual(new[] { "en-US" }, onDevice.RequestedLocales);
                Assert.AreEqual("Why is the fire lit?", qa.LastQuestion);
                Assert.AreEqual(AskState.Idle, ask.State);
            }
            finally { NetworkStatus.MarkReachable(); }
        }

        // ---------- FakeWebQuestionInput lifecycle & static overrides ----------

        [Test]
        public void FakeWebQuestionInput_ShowSubmitHideLifecycle()
        {
            var web = new FakeWebQuestionInput();
            WebQuestionInput.Override(web);
            Assert.AreSame(web, WebQuestionInput.Current);
            Assert.IsTrue(web.Supported);
            Assert.IsFalse(web.IsVisible);

            string submitted = null;
            web.Show("Ask in English…", text => submitted = text);
            Assert.IsTrue(web.IsVisible);
            Assert.AreEqual("Ask in English…", web.LastPlaceholder);
            Assert.AreEqual(1, web.ShowCount);

            web.SimulateSubmit("  Who built the hut?  ");
            Assert.IsFalse(web.IsVisible);
            Assert.AreEqual("Who built the hut?", submitted);

            // Submitting while hidden is a no-op
            submitted = null;
            web.SimulateSubmit("ignored");
            Assert.IsNull(submitted);

            // Show then explicit Hide clears visibility and callback
            web.Show("Type a question", text => submitted = text);
            Assert.IsTrue(web.IsVisible);
            web.Hide();
            Assert.IsFalse(web.IsVisible);
            Assert.AreEqual(1, web.HideCount);
            web.SimulateSubmit("ignored after hide");
            Assert.IsNull(submitted);
        }

        [Test]
        public void DeviceSpeechRecognizer_OverrideAndResetToDefault()
        {
            var fake = new FakeDeviceSpeechRecognizer { Available = true };
            DeviceSpeechRecognizer.Override(fake);
            Assert.AreSame(fake, DeviceSpeechRecognizer.Current);

            DeviceSpeechRecognizer.Override(null);
            Assert.IsInstanceOf<NoDeviceSpeechRecognizer>(DeviceSpeechRecognizer.Current);
            Assert.IsFalse(DeviceSpeechRecognizer.Current.Available);
        }

        // ---------- Test doubles ----------

        sealed class FakeOnlineListener : IListener, IPartialListener
        {
            readonly string _transcript;
            Action<string> _partial;
            public int ListenCount { get; private set; }

            public FakeOnlineListener(string transcript) => _transcript = transcript;

            public void SetPartialHandler(Action<string> handler) => _partial = handler;

            public IListenSession Listen(StoryLanguage language, Action<float> onLevel)
            {
                ListenCount++;
                _partial?.Invoke("online partial");
                return new ImmediateSession(new ListenResult
                {
                    Transcript = _transcript,
                    Spoke = true,
                    Peak = 0.5f,
                });
            }
        }

        sealed class FailingOnlineListener : IListener
        {
            readonly Exception _error;
            public FailingOnlineListener(Exception error) => _error = error;

            public IListenSession Listen(StoryLanguage language, Action<float> onLevel)
                => new FaultedSession(_error);
        }

        sealed class ImmediateSession : IListenSession
        {
            public Task<ListenResult> Result { get; }
            public ImmediateSession(ListenResult r) => Result = Task.FromResult(r);
            public void Stop() { }
            public void Cancel() { }
        }

        sealed class FaultedSession : IListenSession
        {
            public Task<ListenResult> Result { get; }
            public FaultedSession(Exception e) => Result = Task.FromException<ListenResult>(e);
            public void Stop() { }
            public void Cancel() { }
        }

        sealed class FakeNarration : INarration
        {
            public bool CanAsk => true;
            public int LineIndex => 2;
            public string StoryId => "test-story";
            public string StorySoFar => "Once upon a time.";
            public string[] Suggestions => new[] { "Why is the fire lit?" };
            public int ResumeCount { get; private set; }
            public void Interrupt() { }
            public void Resume(int lineIndex) => ResumeCount++;
        }

        sealed class FakeSpeech : IStorySpeech
        {
            public Task<SpeechLine> PrepareAsync(string text, StoryLanguage language, CancellationToken ct)
                => Task.FromResult(new SpeechLine { Text = text, Seconds = 0f });
            public Task PlayAsync(SpeechLine line, Action<double> onStart, CancellationToken ct)
            {
                onStart?.Invoke(0);
                return Task.CompletedTask;
            }
            public void SkipCurrent() { }
            public void StopAll() { }
        }

        sealed class FakeQa : IStoryQa
        {
            readonly string _answer;
            public string Mode => "fake";
            public string LastQuestion { get; private set; }
            public FakeQa(string answer) => _answer = answer;

            public Task AnswerAsync(QaRequest req, Action<string, int, bool> onSentence, CancellationToken ct)
            {
                LastQuestion = req.Question;
                onSentence?.Invoke(_answer, 0, true);
                return Task.CompletedTask;
            }
        }

        sealed class FakeAskView : IAskView
        {
            public AskState LastState { get; private set; }
            public string LastStateText { get; private set; }
            public void SetState(AskState state, string text) { LastState = state; LastStateText = text; }
            public void SetLevel(float level01) { }
            public void SetQuestion(string text) { }
            public void SetAnswer(string text) { }
            public void SetSuggestions(string[] questions) { }
        }
    }
}
