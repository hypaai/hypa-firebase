using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using HypaCore.Offline;
using NUnit.Framework;

namespace HypaStories.Tests
{
    public class DeviceTtsTests
    {
        sealed class StubOnlineSpeech : IStorySpeech
        {
            public int PrepareCount;
            public int PlayCount;
            public int SkipCount;
            public int StopCount;
            public string LastPreparedText;
            public StoryLanguage LastPreparedLanguage;

            public Task<SpeechLine> PrepareAsync(string text, StoryLanguage language, CancellationToken ct)
            {
                PrepareCount++;
                LastPreparedText = text;
                LastPreparedLanguage = language;
                return Task.FromResult(new SpeechLine { Text = text, Seconds = 0.5f });
            }

            public Task PlayAsync(SpeechLine line, Action<double> onStart, CancellationToken ct)
            {
                PlayCount++;
                onStart?.Invoke(123.0);
                return Task.CompletedTask;
            }

            public void SkipCurrent() => SkipCount++;
            public void StopAll() => StopCount++;
        }

        [TearDown]
        public void TearDown() => DeviceTts.Override(null);

        // ---------- DeviceTtsLocale ----------

        [Test]
        public void DeviceTtsLocale_MapsStoryLanguagesAndNigerianFallbacks()
        {
            Assert.AreEqual("en-US", DeviceTtsLocale.ForLanguageCode("en"));
            Assert.AreEqual("fr-FR", DeviceTtsLocale.ForLanguageCode("fr"));
            Assert.AreEqual("es-ES", DeviceTtsLocale.ForLanguageCode("es"));
            Assert.AreEqual("sw-KE", DeviceTtsLocale.ForLanguageCode("sw"));

            // On-device answers for Nigerian languages are in English per HYP-207
            Assert.AreEqual("en-US", DeviceTtsLocale.ForLanguageCode("yo"));
            Assert.AreEqual("en-US", DeviceTtsLocale.ForLanguageCode("ha"));
            Assert.AreEqual("en-US", DeviceTtsLocale.ForLanguageCode("ig"));
            Assert.AreEqual("en-US", DeviceTtsLocale.ForLanguageCode("pcm"));

            // Case-insensitive, trimmed, and safe default
            Assert.AreEqual("fr-FR", DeviceTtsLocale.ForLanguageCode(" FR "));
            Assert.AreEqual("sw-KE", DeviceTtsLocale.ForLanguageCode("Swahili"));
            Assert.AreEqual("en-US", DeviceTtsLocale.ForLanguageCode(null));
            Assert.AreEqual("en-US", DeviceTtsLocale.ForLanguageCode(""));
            Assert.AreEqual("en-US", DeviceTtsLocale.ForLanguageCode("unknown"));
        }

        // ---------- DeviceTts static & NoDeviceTts ----------

        [Test]
        public void DeviceTts_EditorDefaultIsNoDeviceTts_AndOverrideWorks()
        {
            Assert.IsInstanceOf<NoDeviceTts>(DeviceTts.Current);
            Assert.IsFalse(DeviceTts.Current.Available);
            Assert.IsFalse(DeviceTts.Current.IsSpeaking);

            var fake = new FakeDeviceTts();
            DeviceTts.Override(fake);
            Assert.AreSame(fake, DeviceTts.Current);
            Assert.IsTrue(DeviceTts.Current.Available);

            DeviceTts.Override(null);
            Assert.IsInstanceOf<NoDeviceTts>(DeviceTts.Current);
        }

        // ---------- FakeDeviceTts ----------

        [Test]
        public void FakeDeviceTts_SpeakStopAndCancel()
        {
            var fake = new FakeDeviceTts { AutoComplete = false };
            Assert.IsTrue(fake.Available);
            Assert.IsFalse(fake.IsSpeaking);

            // Speak & Stop
            var speakTask = fake.SpeakAsync("Hello campfire", "en-US", CancellationToken.None);
            Assert.IsTrue(fake.IsSpeaking);
            Assert.IsFalse(speakTask.IsCompleted);
            Assert.AreEqual("Hello campfire", fake.LastText);
            Assert.AreEqual("en-US", fake.LastLocale);

            fake.Stop();
            Assert.IsFalse(fake.IsSpeaking);
            Assert.IsTrue(speakTask.IsCompletedSuccessfully);
            Assert.AreEqual(1, fake.StopCount);

            // Speak & CancellationToken cancel
            using var cts = new CancellationTokenSource();
            var cancelTask = fake.SpeakAsync("Bonjour", "fr-FR", cts.Token);
            Assert.IsTrue(fake.IsSpeaking);
            cts.Cancel();
            Assert.IsFalse(fake.IsSpeaking);
            Assert.IsTrue(cancelTask.IsCanceled);
            Assert.AreEqual(2, fake.StopCount);
        }

        // ---------- OfflineAnswerSpeech ----------

        [Test]
        public async Task OfflineAnswerSpeech_OnlineMode_DelegatesToOnlineAndClearsDeviceVoice()
        {
            var online = new StubOnlineSpeech();
            var device = new FakeDeviceTts();
            var deviceVoiceEvents = new List<bool>();

            var speech = new OfflineAnswerSpeech(
                online,
                device,
                useDeviceVoice: () => false,
                onDeviceVoiceChanged: active => deviceVoiceEvents.Add(active));

            var en = StoryLanguages.Find("en");
            var line = await speech.PrepareAsync("The lion waited by the fire.", en, CancellationToken.None);
            var startedAt = -1.0;
            await speech.PlayAsync(line, t => startedAt = t, CancellationToken.None);

            Assert.AreEqual(1, online.PrepareCount);
            Assert.AreEqual(1, online.PlayCount);
            Assert.AreEqual(123.0, startedAt);
            Assert.AreEqual(0, device.Spoken.Count);
            Assert.IsNotEmpty(deviceVoiceEvents);
            Assert.IsTrue(deviceVoiceEvents.TrueForAll(v => v == false));
        }

        [Test]
        public async Task OfflineAnswerSpeech_OfflineMode_UsesDeviceTtsAndFiresDeviceVoiceChanged()
        {
            var online = new StubOnlineSpeech();
            var device = new FakeDeviceTts { AutoComplete = false };
            var deviceVoiceEvents = new List<bool>();
            var startedAt = -1.0;

            var speech = new OfflineAnswerSpeech(
                online,
                device,
                useDeviceVoice: () => true,
                onDeviceVoiceChanged: active => deviceVoiceEvents.Add(active),
                clockMs: () => 456.0);

            var fr = StoryLanguages.Find("fr");
            var line = await speech.PrepareAsync("Le feu brille dans la nuit.", fr, CancellationToken.None);

            Assert.AreEqual(0, online.PrepareCount, "Offline mode must not call online speech prepare.");

            var playTask = speech.PlayAsync(line, t => startedAt = t, CancellationToken.None);

            Assert.IsTrue(speech.IsSpeaking);
            Assert.IsTrue(device.IsSpeaking);
            Assert.AreEqual(456.0, startedAt);
            Assert.AreEqual(1, device.Spoken.Count);
            Assert.AreEqual("Le feu brille dans la nuit.", device.LastText);
            Assert.AreEqual("fr-FR", device.LastLocale);
            CollectionAssert.AreEqual(new[] { true }, deviceVoiceEvents);

            device.CompleteCurrent();
            await playTask;

            Assert.IsFalse(speech.IsSpeaking);
            Assert.AreEqual(0, online.PlayCount);
        }

        [Test]
        public async Task OfflineAnswerSpeech_OfflineMode_NigerianLanguageUsesEnglishLocale()
        {
            var online = new StubOnlineSpeech();
            var device = new FakeDeviceTts { AutoComplete = true };
            var speech = new OfflineAnswerSpeech(online, device, useDeviceVoice: () => true, clockMs: () => 10.0);

            var yo = StoryLanguages.Find("yo");
            var line = await speech.PrepareAsync("Dodo ran into the forest.", yo, CancellationToken.None);
            await speech.PlayAsync(line, null, CancellationToken.None);

            Assert.AreEqual(1, device.Spoken.Count);
            Assert.AreEqual("en-US", device.LastLocale);
        }

        [Test]
        public async Task OfflineAnswerSpeech_UnavailableDeviceTts_FallsBackToSilentTiming()
        {
            var online = new StubOnlineSpeech();
            var device = new FakeDeviceTts { Available = false };
            var deviceVoiceEvents = new List<bool>();
            TimeSpan? waited = null;
            var startedAt = -1.0;

            var speech = new OfflineAnswerSpeech(
                online,
                device,
                useDeviceVoice: () => true,
                onDeviceVoiceChanged: active => deviceVoiceEvents.Add(active),
                clockMs: () => 789.0,
                delayAsync: (d, ct) => { waited = d; return Task.CompletedTask; });

            const string text = "The seven stones were hot.";
            var line = await speech.PrepareAsync(text, StoryLanguages.Find("en"), CancellationToken.None);
            await speech.PlayAsync(line, t => startedAt = t, CancellationToken.None);

            Assert.AreEqual(0, online.PrepareCount);
            Assert.AreEqual(0, online.PlayCount);
            Assert.AreEqual(0, device.Spoken.Count);
            Assert.AreEqual(789.0, startedAt);
            CollectionAssert.AreEqual(new[] { false }, deviceVoiceEvents);
            Assert.IsTrue(waited.HasValue);
            Assert.AreEqual(StoryVoice.Silent(text).Seconds, (float)waited.Value.TotalSeconds, 1e-4f);
            Assert.IsFalse(speech.IsSpeaking);
        }

        [Test]
        public async Task OfflineAnswerSpeech_SkipCurrentAndStopAll_StopDeviceTts()
        {
            var online = new StubOnlineSpeech();
            var device = new FakeDeviceTts { AutoComplete = false };
            var speech = new OfflineAnswerSpeech(online, device, useDeviceVoice: () => true, clockMs: () => 1.0);
            var en = StoryLanguages.Find("en");

            // SkipCurrent stops active device TTS and resolves PlayAsync cleanly
            var line1 = await speech.PrepareAsync("First sentence.", en, CancellationToken.None);
            var play1 = speech.PlayAsync(line1, null, CancellationToken.None);
            Assert.IsTrue(speech.IsSpeaking);

            speech.SkipCurrent();
            await play1;
            Assert.IsFalse(speech.IsSpeaking);
            Assert.IsFalse(device.IsSpeaking);
            Assert.GreaterOrEqual(device.StopCount, 1);
            Assert.AreEqual(1, online.SkipCount);

            // StopAll stops active device TTS and resolves PlayAsync cleanly
            var line2 = await speech.PrepareAsync("Second sentence.", en, CancellationToken.None);
            var play2 = speech.PlayAsync(line2, null, CancellationToken.None);
            Assert.IsTrue(speech.IsSpeaking);

            var stopsBefore = device.StopCount;
            speech.StopAll();
            await play2;
            Assert.IsFalse(speech.IsSpeaking);
            Assert.IsFalse(device.IsSpeaking);
            Assert.Greater(device.StopCount, stopsBefore);
            Assert.AreEqual(1, online.StopCount);
        }
    }
}
