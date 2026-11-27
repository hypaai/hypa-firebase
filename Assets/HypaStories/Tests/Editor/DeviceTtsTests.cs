using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using HypaCore.Offline;
using NUnit.Framework;
using UnityEngine;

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
            public Exception PrepareException;
            public Func<string, StoryLanguage, SpeechLine> PrepareResult;

            public Task<SpeechLine> PrepareAsync(string text, StoryLanguage language, CancellationToken ct)
            {
                PrepareCount++;
                LastPreparedText = text;
                LastPreparedLanguage = language;
                if (PrepareException != null) return Task.FromException<SpeechLine>(PrepareException);
                if (PrepareResult != null) return Task.FromResult(PrepareResult(text, language));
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
        public void TearDown()
        {
            DeviceTts.Override(null);
            NetworkMonitor.Override(null);
        }

        // ---------- DeviceTtsLocale ----------

        [Test]
        public void DeviceTtsLocale_MapsStoryLanguagesStrictlyWithoutEnglishFallback()
        {
            Assert.AreEqual("en-US", DeviceTtsLocale.ForLanguageCode("en"));
            Assert.AreEqual("fr-FR", DeviceTtsLocale.ForLanguageCode("fr"));
            Assert.AreEqual("es-ES", DeviceTtsLocale.ForLanguageCode("es"));
            Assert.AreEqual("sw-KE", DeviceTtsLocale.ForLanguageCode("sw"));
            Assert.AreEqual("ha-NG", DeviceTtsLocale.ForLanguageCode("ha"));
            Assert.AreEqual("ig-NG", DeviceTtsLocale.ForLanguageCode("ig"));
            Assert.AreEqual("yo-NG", DeviceTtsLocale.ForLanguageCode("yo"));
            Assert.AreEqual("pcm-NG", DeviceTtsLocale.ForLanguageCode("pcm"));

            // Labels, diacritics, case-insensitive, trimmed
            Assert.AreEqual("en-US", DeviceTtsLocale.ForLanguageCode("English"));
            Assert.AreEqual("fr-FR", DeviceTtsLocale.ForLanguageCode(" FR "));
            Assert.AreEqual("es-ES", DeviceTtsLocale.ForLanguageCode("Spanish"));
            Assert.AreEqual("sw-KE", DeviceTtsLocale.ForLanguageCode("Swahili"));
            Assert.AreEqual("ha-NG", DeviceTtsLocale.ForLanguageCode("Hausa"));
            Assert.AreEqual("ig-NG", DeviceTtsLocale.ForLanguageCode("Igbo"));
            Assert.AreEqual("yo-NG", DeviceTtsLocale.ForLanguageCode("Yoruba"));
            Assert.AreEqual("yo-NG", DeviceTtsLocale.ForLanguageCode("Yorùbá"));
            Assert.AreEqual("pcm-NG", DeviceTtsLocale.ForLanguageCode("Pidgin"));

            // Unknown/blank NEVER silently map to en-US
            Assert.AreEqual("", DeviceTtsLocale.ForLanguageCode(null));
            Assert.AreEqual("", DeviceTtsLocale.ForLanguageCode(""));
            Assert.AreEqual("", DeviceTtsLocale.ForLanguageCode("   "));
            Assert.AreEqual("", DeviceTtsLocale.ForLanguageCode("unknown"));
        }

        // ---------- DeviceTts static & NoDeviceTts ----------

        [Test]
        public void DeviceTts_EditorDefaultIsNoDeviceTts_AndOverrideWorks()
        {
            Assert.IsInstanceOf<NoDeviceTts>(DeviceTts.Current);
            Assert.IsFalse(DeviceTts.Current.Available);
            Assert.IsFalse(DeviceTts.Current.IsSpeaking);
            Assert.IsFalse(DeviceTts.Current.SupportsLanguage("en-US"));

            var fake = new FakeDeviceTts();
            DeviceTts.Override(fake);
            Assert.AreSame(fake, DeviceTts.Current);
            Assert.IsTrue(DeviceTts.Current.Available);
            Assert.IsTrue(DeviceTts.Current.SupportsLanguage("en-US"));
            Assert.IsFalse(DeviceTts.Current.SupportsLanguage("yo-NG"));

            DeviceTts.Override(null);
            Assert.IsInstanceOf<NoDeviceTts>(DeviceTts.Current);
        }

        // ---------- FakeDeviceTts ----------

        [Test]
        public void FakeDeviceTts_SpeakStopCancelAndStrictLanguageGate()
        {
            var fake = new FakeDeviceTts { AutoComplete = false };
            Assert.IsTrue(fake.Available);
            Assert.IsFalse(fake.IsSpeaking);

            // Unsupported language is rejected without speaking
            var unsupportedTask = fake.SpeakAsync("Báwo ni", "yo-NG", CancellationToken.None);
            Assert.IsTrue(unsupportedTask.IsCompletedSuccessfully);
            Assert.IsFalse(fake.IsSpeaking);
            Assert.AreEqual(0, fake.Spoken.Count);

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
        public async Task OfflineAnswerSpeech_OfflineMode_UsesDeviceTtsForSupportedLanguage()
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
        public async Task OfflineAnswerSpeech_OfflineMode_UnsupportedLanguageFallsToSilentNeverEnglish()
        {
            var online = new StubOnlineSpeech();
            var device = new FakeDeviceTts { AutoComplete = true }; // default supports en-US, fr-FR, es-ES only
            var deviceVoiceEvents = new List<bool>();
            TimeSpan? waited = null;

            var speech = new OfflineAnswerSpeech(
                online,
                device,
                useDeviceVoice: () => true,
                onDeviceVoiceChanged: active => deviceVoiceEvents.Add(active),
                clockMs: () => 10.0,
                delayAsync: (d, ct) => { waited = d; return Task.CompletedTask; });

            var yo = StoryLanguages.Find("yo");
            var line = await speech.PrepareAsync("Dodo sá lọ sínú igbó.", yo, CancellationToken.None);
            await speech.PlayAsync(line, null, CancellationToken.None);

            Assert.AreEqual(0, device.Spoken.Count, "Must NOT substitute en-US when yo-NG is unsupported.");
            CollectionAssert.AreEqual(new[] { false }, deviceVoiceEvents);
            Assert.IsTrue(waited.HasValue, "Must fall back to Tier 5 silent caption timing.");
        }

        [Test]
        public async Task OfflineAnswerSpeech_OfflineMode_AfricanLanguageSpokenOnlyWhenDeviceSupportsExactLocale()
        {
            var online = new StubOnlineSpeech();
            var device = new FakeDeviceTts { AutoComplete = true };
            device.SupportedLocales.Add("yo-NG");

            var speech = new OfflineAnswerSpeech(online, device, useDeviceVoice: () => true, clockMs: () => 10.0);

            var yo = StoryLanguages.Find("yo");
            var line = await speech.PrepareAsync("Dodo sá lọ sínú igbó.", yo, CancellationToken.None);
            await speech.PlayAsync(line, null, CancellationToken.None);

            Assert.AreEqual(1, device.Spoken.Count);
            Assert.AreEqual("yo-NG", device.LastLocale);
        }

        [Test]
        public async Task OfflineAnswerSpeech_OnlineCloudFailure_FallsBackToSameLanguageDeviceTtsOrSilent()
        {
            var failingOnline = new StubOnlineSpeech { PrepareException = new Exception("503 upstream") };
            var device = new FakeDeviceTts { AutoComplete = true };
            TimeSpan? waited = null;

            var speech = new OfflineAnswerSpeech(
                failingOnline,
                device,
                useDeviceVoice: () => false,
                clockMs: () => 50.0,
                delayAsync: (d, ct) => { waited = d; return Task.CompletedTask; });

            // Supported language (es) -> Tier 4 DeviceTts
            var esLine = await speech.PrepareAsync("El fuego arde.", StoryLanguages.Find("es"), CancellationToken.None);
            await speech.PlayAsync(esLine, null, CancellationToken.None);
            Assert.AreEqual(1, device.Spoken.Count);
            Assert.AreEqual("es-ES", device.LastLocale);
            Assert.IsFalse(waited.HasValue);

            // Unsupported language (pcm) -> Tier 5 Silent (never English!)
            var pcmLine = await speech.PrepareAsync("Di fire dey burn.", StoryLanguages.Find("pcm"), CancellationToken.None);
            await speech.PlayAsync(pcmLine, null, CancellationToken.None);
            Assert.AreEqual(1, device.Spoken.Count);
            Assert.IsTrue(waited.HasValue);
        }

        [Test]
        public async Task OfflineAnswerSpeech_DeviceTtsError_FallsThroughCleanlyToSilent()
        {
            var online = new StubOnlineSpeech();
            var device = new FakeDeviceTts { SpeakException = new InvalidOperationException("audio focus lost") };
            var deviceVoiceEvents = new List<bool>();
            TimeSpan? waited = null;

            var speech = new OfflineAnswerSpeech(
                online,
                device,
                useDeviceVoice: () => true,
                onDeviceVoiceChanged: active => deviceVoiceEvents.Add(active),
                clockMs: () => 100.0,
                delayAsync: (d, ct) => { waited = d; return Task.CompletedTask; });

            var line = await speech.PrepareAsync("The night grew quiet.", StoryLanguages.Find("en"), CancellationToken.None);
            await speech.PlayAsync(line, null, CancellationToken.None);

            Assert.IsTrue(waited.HasValue, "Must fall through to Tier 5 silent timing when DeviceTts throws.");
            CollectionAssert.AreEqual(new[] { true, false }, deviceVoiceEvents);
            Assert.IsFalse(speech.IsSpeaking);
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

        // ---------- StoryVoice (Narration Tiers 4 -> 5) ----------

        [Test]
        public async Task StoryVoice_CloudFailure_FallsBackToSameLanguageDeviceTts_AndSupportsSkipAndStop()
        {
            var go = new GameObject("TestStoryVoice");
            try
            {
                var voice = go.AddComponent<StoryVoice>();
                var device = new FakeDeviceTts { AutoComplete = false };
                voice.DeviceTtsOverride = device;
                voice.TtsAvailableOverride = () => true;
                voice.IsOnlineOverride = () => true;
                voice.RetryDelayMs = 0;
                voice.FetchOverride = (_, __, ___) => Task.FromException<AudioClip>(new Exception("cloud down"));

                var en = StoryLanguages.Find("en");
                var line = await voice.PrepareAsync("Long ago by the river.", en, CancellationToken.None);
                Assert.IsNull(line.Clip);
                Assert.AreEqual("en-US", line.DeviceLocale);

                var playTask = voice.PlayAsync(line, null, CancellationToken.None);
                Assert.IsTrue(voice.IsSpeaking);
                Assert.IsTrue(device.IsSpeaking);
                Assert.AreEqual("en-US", device.LastLocale);

                voice.SkipCurrent();
                await playTask;
                Assert.IsFalse(voice.IsSpeaking);
                Assert.IsFalse(device.IsSpeaking);
                Assert.GreaterOrEqual(device.StopCount, 1);

                // StopAll also stops Tier 4 device playback cleanly
                var playTask2 = voice.PlayAsync(line, null, CancellationToken.None);
                Assert.IsTrue(voice.IsSpeaking);
                voice.StopAll();
                await playTask2;
                Assert.IsFalse(voice.IsSpeaking);
                Assert.IsFalse(device.IsSpeaking);
            }
            finally { UnityEngine.Object.DestroyImmediate(go); }
        }

        [Test]
        public async Task StoryVoice_CloudFailure_UnsupportedLanguageFallsToSilentNeverEnglish()
        {
            var go = new GameObject("TestStoryVoiceSilent");
            try
            {
                var voice = go.AddComponent<StoryVoice>();
                var device = new FakeDeviceTts { AutoComplete = true }; // en-US, fr-FR, es-ES only
                TimeSpan? silentDelay = null;
                voice.DeviceTtsOverride = device;
                voice.TtsAvailableOverride = () => true;
                voice.IsOnlineOverride = () => true;
                voice.RetryDelayMs = 0;
                voice.FetchOverride = (_, __, ___) => Task.FromException<AudioClip>(new Exception("cloud down"));
                voice.SilentDelayOverride = (d, ct) => { silentDelay = d; return Task.CompletedTask; };

                var yo = StoryLanguages.Find("yo");
                var line = await voice.PrepareAsync("Láti ìgbà láéláé.", yo, CancellationToken.None);
                Assert.IsNull(line.Clip);
                Assert.IsNull(line.DeviceLocale, "Must NOT set en-US when yo-NG is unsupported on device.");

                await voice.PlayAsync(line, null, CancellationToken.None);
                Assert.AreEqual(0, device.Spoken.Count);
                Assert.IsTrue(silentDelay.HasValue, "Must fall back to Tier 5 silent caption timing.");
                Assert.IsFalse(voice.IsSpeaking);
            }
            finally { UnityEngine.Object.DestroyImmediate(go); }
        }

        [Test]
        public async Task StoryVoice_Offline_SkipsCloudAndUsesSameLanguageDeviceTts()
        {
            var go = new GameObject("TestStoryVoiceOffline");
            try
            {
                var voice = go.AddComponent<StoryVoice>();
                var device = new FakeDeviceTts { AutoComplete = true };
                var fetchCalls = 0;
                voice.DeviceTtsOverride = device;
                voice.TtsAvailableOverride = () => true;
                voice.IsOnlineOverride = () => false;
                voice.FetchOverride = (_, __, ___) => { fetchCalls++; return Task.FromResult<AudioClip>(null); };

                var fr = StoryLanguages.Find("fr");
                var line = await voice.PrepareAsync("Il était une fois.", fr, CancellationToken.None);
                Assert.AreEqual(0, fetchCalls, "Offline narration must not call cloud TTS.");
                Assert.AreEqual("fr-FR", line.DeviceLocale);

                await voice.PlayAsync(line, null, CancellationToken.None);
                Assert.AreEqual(1, device.Spoken.Count);
                Assert.AreEqual("fr-FR", device.LastLocale);
            }
            finally { UnityEngine.Object.DestroyImmediate(go); }
        }
    }
}
