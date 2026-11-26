using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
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

        // ---------- DeviceSpeechLocale ----------

        [TestCase("en", "en-US")]
        [TestCase("fr", "fr-FR")]
        [TestCase("es", "es-ES")]
        [TestCase("sw", "sw-KE")]
        [TestCase("yo", "yo-NG")]
        [TestCase("ha", "ha-NG")]
        [TestCase("ig", "ig-NG")]
        [TestCase("pcm", "en-NG")]
        [TestCase("YO", "yo-NG")]
        [TestCase("  fr ", "fr-FR")]
        [TestCase("", "en-US")]
        [TestCase(null, "en-US")]
        [TestCase("zz", "en-US")]
        public void DeviceSpeechLocale_MapsExpectedBcp47Codes(string code, string expected)
        {
            Assert.AreEqual(expected, DeviceSpeechLocale.ForLanguageCode(code));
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
        public async Task HybridListener_WhenOfflineAndAvailable_UsesOnDeviceSpeechRecognizer()
        {
            var online = new FakeOnlineListener("online answer");
            var onDevice = new FakeDeviceSpeechRecognizer
            {
                Available = true,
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
        public async Task HybridListener_WhenOfflineLocaleUnsupported_FallsBackToEnglishOnce()
        {
            var online = new FakeOnlineListener("unused");
            var onDevice = new FakeDeviceSpeechRecognizer
            {
                Available = true,
                Transcript = "Why did Dodo come?",
            };
            onDevice.UnsupportedLocales.Add("yo-NG");

            var hybrid = new HybridListener(online, onDevice, () => false, clockMs: () => 3000.0);

            var session = hybrid.Listen(StoryLanguages.Find("yo"), _ => { });
            var result = await session.Result;

            Assert.AreEqual(0, online.ListenCount);
            CollectionAssert.AreEqual(new[] { "yo-NG", "en-US" }, onDevice.RequestedLocales);
            Assert.AreEqual("Why did Dodo come?", result.Transcript);
            Assert.IsTrue(result.Spoke);
        }

        [Test]
        public void HybridListener_WhenOfflineEnglishAlsoUnsupported_DoesNotRetryInfinitely()
        {
            var onDevice = new FakeDeviceSpeechRecognizer { Available = true };
            onDevice.UnsupportedLocales.Add("en-US");

            var hybrid = new HybridListener(new FakeOnlineListener("unused"), onDevice, () => false, clockMs: () => 3000.0);
            var session = hybrid.Listen(StoryLanguages.Find("en"), _ => { });

            Assert.ThrowsAsync<DeviceSpeechLocaleUnavailableException>(async () => await session.Result);
            CollectionAssert.AreEqual(new[] { "en-US" }, onDevice.RequestedLocales);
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

        sealed class ImmediateSession : IListenSession
        {
            public Task<ListenResult> Result { get; }
            public ImmediateSession(ListenResult r) => Result = Task.FromResult(r);
            public void Stop() { }
            public void Cancel() { }
        }
    }
}
