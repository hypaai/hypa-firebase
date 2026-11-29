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
    /// One voice for a Story Circle: a line is asked of Hypa once, and the other player plays that same clip. A fake Hypa counts the
    /// calls and names each take after the call that made it, so "the same voice" is "the same clip name".
    /// </summary>
    public class SharedVoiceTests
    {
        static readonly StoryLanguage Yo = StoryLanguages.Find("yo");
        const string LineA = "Ní ìgbà kan rí, igbó kan wà.", LineB = "Ìjàpá sì jáde.", LineC = "Wọ́n jọ lọ sí odò.";

        sealed class Ask { public string Who, Text, Voice, Model; }

        FakeRoomServer _server;
        FakeRoomSync _aliceRoom, _bobRoom;
        StoryVoice _alice, _bob;
        VoiceShare _aliceShare, _bobShare;
        GameObject _go;
        string _code;
        readonly List<Ask> _asked = new List<Ask>();
        readonly List<(int ms, TaskCompletionSource<bool> done)> _timers = new List<(int, TaskCompletionSource<bool>)>();
        readonly List<TaskCompletionSource<bool>> _alicePolls = new List<TaskCompletionSource<bool>>(), _bobPolls = new List<TaskCompletionSource<bool>>();

        static void Inline(Action body)
        {
            var was = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(null);
            try { body(); } finally { SynchronizationContext.SetSynchronizationContext(was); }
        }

        static T Run<T>(Task<T> t) => t.GetAwaiter().GetResult();
        static void Run(Task t) => t.GetAwaiter().GetResult();

        [SetUp] public void SetUp()
        {
            HypaAudioPlayer.RunInline = true; // no worker threads: every step finishes on this thread
            _asked.Clear(); _timers.Clear(); _alicePolls.Clear(); _bobPolls.Clear();
            _server = new FakeRoomServer { Now = () => 5_000_000 };
            _aliceRoom = new FakeRoomSync(_server, "alice");
            _bobRoom = new FakeRoomSync(_server, "bob");
            _go = new GameObject("voices");
            _alice = Voice("alice"); _bob = Voice("bob");
            _aliceShare = new VoiceShare(_aliceRoom, PollDelay(_alicePolls));
            _bobShare = new VoiceShare(_bobRoom, PollDelay(_bobPolls));
        }

        [TearDown] public void TearDown()
        {
            HypaAudioPlayer.RunInline = false;
            _aliceShare.Dispose(); _bobShare.Dispose();
            UnityEngine.Object.DestroyImmediate(_go);
        }

        StoryVoice Voice(string who)
        {
            var child = new GameObject(who);
            child.transform.SetParent(_go.transform);
            var v = child.AddComponent<StoryVoice>();
            v.Init(child.transform);
            v.ForceTts = true;
            v.SpeakOverride = (text, label, voice, model, ct) =>
            {
                _asked.Add(new Ask { Who = who, Text = text, Voice = voice, Model = model });
                var take = _asked.Count;
                return Task.FromResult(new HypaSpeech
                {
                    AudioBytes = Encoding.UTF8.GetBytes($"take {take}: {text}"), Mime = "audio/wav", Provider = "hypaai", Model = "orpheus",
                    Voice = string.IsNullOrEmpty(voice) ? "Auto-" + who : voice,
                });
            };
            // a clip named after its audio, so two devices playing "the same clip" is two equal names
            v.ClipLoader = async (speech, ct) =>
            {
                var bytes = await HypaAudioPlayer.BytesAsync(speech, ct);
                return AudioClip.Create(Encoding.UTF8.GetString(bytes), 800, 1, 8000, false);
            };
            v.DelayFn = (ms, ct) => { var t = new TaskCompletionSource<bool>(); _timers.Add((ms, t)); return t.Task; };
            return v;
        }

        static Func<int, CancellationToken, Task> PollDelay(List<TaskCompletionSource<bool>> into) => (ms, ct) =>
        {
            var t = new TaskCompletionSource<bool>();
            into.Add(t);
            return t.Task;
        };

        /// <summary>One more look at the room by this device (the poll timer fires).</summary>
        static void Pump(List<TaskCompletionSource<bool>> polls)
        {
            var due = polls.ToArray();
            polls.Clear();
            foreach (var t in due) t.TrySetResult(true);
        }

        /// <summary>A wait of this length runs out.</summary>
        void Fire(int ms)
        {
            foreach (var t in _timers.Where(x => x.ms == ms).ToArray()) { _timers.Remove(t); t.done.TrySetResult(true); }
        }

        void HostAndGuest()
        {
            _code = Run(_aliceRoom.CreateAsync("kings-drum", "yo", new RoomPlayer { name = "Alice", platform = Platforms.Web }));
            Run(_bobRoom.JoinAsync(_code, new RoomPlayer { name = "Bob", platform = Platforms.Android }));
            _alice.Share = _aliceShare;
            _bob.Share = _bobShare;
        }

        static string Name(SpeechLine line) => line.Clip != null ? line.Clip.name : null;

        // ---------- one call, one voice ----------

        [Test] public void TheHostAsksHypaOnce_AndTheGuestPlaysTheSameClip() => Inline(() =>
        {
            HostAndGuest();
            var host = Run(_alice.PrepareNarrationAsync(LineA, Yo, CancellationToken.None));
            Assert.AreEqual(1, _aliceRoom.AudioPublished, "the host holds the line until its clip is in the room");

            var guestTask = _bob.PrepareNarrationAsync(LineA, Yo, CancellationToken.None);
            Assert.IsTrue(guestTask.IsCompleted, "the clip was there: no waiting");
            var guest = Run(guestTask);

            Assert.AreEqual(1, _asked.Count, "Hypa was asked once, by the host");
            Assert.AreEqual("alice", _asked[0].Who);
            Assert.IsNotNull(host.Clip);
            Assert.AreEqual(Name(host), Name(guest), "both play the same take");
        });

        [Test] public void AGuestThatAsksAhead_NeverCallsHypa_AndGetsTheClipWhenTheHostHasIt() => Inline(() =>
        {
            HostAndGuest();
            _bob.Prefetch(LineA, Yo);
            var guestTask = _bob.PrepareNarrationAsync(LineA, Yo, CancellationToken.None);
            Assert.IsFalse(guestTask.IsCompleted, "the host has not spoken it yet");
            Assert.AreEqual(0, _asked.Count, "a guest does not ask Hypa for the host's line");

            var host = Run(_alice.PrepareNarrationAsync(LineA, Yo, CancellationToken.None));
            Pump(_bobPolls); // the guest's next look at the room
            Assert.IsTrue(guestTask.IsCompleted);
            Assert.AreEqual(Name(host), Name(Run(guestTask)));
            Assert.AreEqual(1, _asked.Count);
        });

        [Test] public void EveryLineOfTheStory_IsOneCall_AndTheSameOnBothDevices() => Inline(() =>
        {
            HostAndGuest();
            var lines = new[] { LineA, LineB, LineC };
            foreach (var l in lines) _bob.Prefetch(l, Yo); // the guest asks ahead, as StoryPlayer does
            var guest = lines.Select(l => _bob.PrepareNarrationAsync(l, Yo, CancellationToken.None)).ToArray();
            var host = lines.Select(l => Run(_alice.PrepareNarrationAsync(l, Yo, CancellationToken.None))).ToArray();
            Pump(_bobPolls);
            Assert.IsTrue(guest.All(g => g.IsCompleted));
            CollectionAssert.AreEqual(host.Select(Name).ToArray(), guest.Select(g => Name(Run(g))).ToArray());
            Assert.AreEqual(3, _asked.Count, "three lines, three calls, all from the host");
            Assert.IsTrue(_asked.All(a => a.Who == "alice"));
        });

        [Test] public void AGuestWithoutAProxy_StillPlaysTheHostsClip() => Inline(() =>
        {
            HostAndGuest();
            _bob.ForceTts = false;
            var host = Run(_alice.PrepareNarrationAsync(LineA, Yo, CancellationToken.None));
            var guest = Run(_bob.PrepareNarrationAsync(LineA, Yo, CancellationToken.None));
            Assert.AreEqual(Name(host), Name(guest));
            Assert.AreEqual(1, _asked.Count);
        });

        [Test] public void ListensToRoom_IsTrueOnlyForTheGuest()
        {
            HostAndGuest();
            Assert.IsFalse(_alice.ListensToRoom);
            Assert.IsTrue(_bob.ListensToRoom);
            _server.Disconnect(_code, "alice"); // the host goes: the guest takes the room
            Assert.IsFalse(_bob.ListensToRoom);
        }

        // ---------- answers ----------

        [Test] public void AnAnswerIsAskedOfHypaByTheAskersDevice_AndPlayedFromItsClipByTheOther() => Inline(() =>
        {
            HostAndGuest();
            const string sentence = "The drum was a gift.";
            var forHost = _alice.PrepareSharedAsync(sentence, Yo, CancellationToken.None); // the host hears the guest's answer
            Assert.IsFalse(forHost.IsCompleted);
            var asker = Run(_bob.PrepareAsync(sentence, Yo, CancellationToken.None)); // the guest asked: their device speaks it
            Pump(_alicePolls);
            Assert.IsTrue(forHost.IsCompleted);
            Assert.AreEqual(Name(asker), Name(Run(forHost)));
            Assert.AreEqual(1, _asked.Count);
            Assert.AreEqual("bob", _asked[0].Who);
        });

        [Test] public void TheHostAsks_AndTheGuestPlaysTheHostsClip() => Inline(() =>
        {
            HostAndGuest();
            var forGuest = _bob.PrepareSharedAsync("Because it rained.", Yo, CancellationToken.None);
            var asker = Run(_alice.PrepareAsync("Because it rained.", Yo, CancellationToken.None));
            Pump(_bobPolls);
            Assert.AreEqual(Name(asker), Name(Run(forGuest)));
            Assert.AreEqual(1, _asked.Count);
        });

        // ---------- the voice, whoever speaks ----------

        [Test] public void AGuestThatHasToSpeak_SpeaksInTheRoomsVoice_NotWhateverAutoPicks() => Inline(() =>
        {
            HostAndGuest();
            Run(_alice.PrepareNarrationAsync(LineA, Yo, CancellationToken.None)); // the room's voice: hypaai/orpheus "Auto-alice"
            var stuck = _bob.PrepareNarrationAsync(LineB, Yo, CancellationToken.None); // the host never makes this one
            Assert.IsFalse(stuck.IsCompleted);
            Assert.AreEqual(1, _asked.Count, "no call from the guest while it still may come");

            Fire(StoryVoice.ReceiveWaitMs); // it did not come
            Assert.IsTrue(stuck.IsCompleted);
            Assert.AreEqual(2, _asked.Count);
            Assert.AreEqual("bob", _asked[1].Who);
            Assert.AreEqual("Auto-alice", _asked[1].Voice, "the voice the room's clips were spoken in");
            Assert.AreEqual("hypaai/orpheus", _asked[1].Model);
            Assert.IsNotNull(Run(stuck).Clip, "never left silent");
        });

        [Test] public void ARoomClipThatLandsWhileTheGuestSpeaksIt_IsTheOneUsed() => Inline(() =>
        {
            HostAndGuest();
            Run(_alice.PrepareNarrationAsync(LineA, Yo, CancellationToken.None));
            var stuck = _bob.PrepareNarrationAsync(LineB, Yo, CancellationToken.None);
            var slow = new TaskCompletionSource<HypaSpeech>();
            _bob.SpeakOverride = (t, l, v, m, ct) => { _asked.Add(new Ask { Who = "bob", Text = t, Voice = v, Model = m }); return slow.Task; };
            Fire(StoryVoice.ReceiveWaitMs); // the guest starts to speak it itself ...
            Assert.IsFalse(stuck.IsCompleted);
            var host = Run(_alice.PrepareNarrationAsync(LineB, Yo, CancellationToken.None)); // ... and then the host's clip arrives
            Pump(_bobPolls);
            Assert.IsTrue(stuck.IsCompleted);
            Assert.AreEqual(Name(host), Name(Run(stuck)), "both play the host's take");
        });

        [Test] public void AHostThatTakesOver_FindsWhatTheOldHostSaid_AndKeepsItsVoice() => Inline(() =>
        {
            HostAndGuest();
            Run(_alice.PrepareNarrationAsync(LineA, Yo, CancellationToken.None));
            Run(_alice.PrepareNarrationAsync(LineB, Yo, CancellationToken.None));
            Assert.AreEqual(2, _asked.Count);

            _server.Disconnect(_code, "alice"); // the host's connection drops: the guest is the host now
            Assert.IsTrue(_bobRoom.IsHost);
            _bob.NewSession(); // the story is opened here: the room's clips are listed
            var again = Run(_bob.PrepareNarrationAsync(LineB, Yo, CancellationToken.None));
            Assert.IsNotNull(again.Clip);
            Assert.AreEqual(2, _asked.Count, "a line the room already has is not asked for again");

            Run(_bob.PrepareNarrationAsync(LineC, Yo, CancellationToken.None)); // a new line: this device speaks it
            Assert.AreEqual(3, _asked.Count);
            Assert.AreEqual("bob", _asked[2].Who);
            Assert.AreEqual("Auto-alice", _asked[2].Voice, "in the voice the story has been told in");
            Assert.AreEqual("hypaai/orpheus", _asked[2].Model);
        });

        [Test] public void TheRoomsVoiceIsTheEarliestClip_SoEveryDeviceAgrees()
        {
            HostAndGuest();
            Run(_aliceRoom.PublishAudioAsync(Clip("aaaaaaaaaaaaaaaaaaaa", "yo", "m/two", "Two")));
            _server.Now = () => 5_000_500;
            Run(_bobRoom.PublishAudioAsync(Clip("bbbbbbbbbbbbbbbbbbbb", "yo", "m/one", "One")));
            Run(_aliceShare.RefreshAsync());
            Run(_bobShare.RefreshAsync());
            Assert.AreEqual("m/two", _aliceShare.VoiceFor("yo").Model);
            Assert.AreEqual("m/two", _bobShare.VoiceFor("yo").Model);
            Assert.IsNull(_aliceShare.VoiceFor("en"));
        }

        // ---------- when sharing fails ----------

        [Test] public void AClipTheHostCannotShare_IsStillPlayedByTheHost_AndTheGuestSpeaksItAfterTheWait() => Inline(() =>
        {
            HostAndGuest();
            _aliceRoom.AudioOffline = true; // the host's connection to the room's audio is down
            var host = Run(_alice.PrepareNarrationAsync(LineA, Yo, CancellationToken.None));
            Assert.IsNotNull(host.Clip, "the host's own line is never held up by a share that fails");
            Assert.AreEqual(0, _aliceRoom.AudioPublished);

            var guest = _bob.PrepareNarrationAsync(LineA, Yo, CancellationToken.None);
            Assert.IsFalse(guest.IsCompleted);
            Fire(StoryVoice.ReceiveWaitMs);
            Assert.IsTrue(guest.IsCompleted);
            Assert.IsNotNull(Run(guest).Clip, "the guest is not left silent");
            Assert.AreEqual(2, _asked.Count);
        });

        [Test] public void AGuestWhoseLookFails_KeepsLooking_AndGetsTheClipWhenTheRoomAnswersAgain() => Inline(() =>
        {
            HostAndGuest();
            _bobRoom.AudioOffline = true;
            var guest = _bob.PrepareNarrationAsync(LineA, Yo, CancellationToken.None);
            Run(_alice.PrepareNarrationAsync(LineA, Yo, CancellationToken.None));
            Pump(_bobPolls);
            Assert.IsFalse(guest.IsCompleted, "still offline");
            _bobRoom.AudioOffline = false;
            Pump(_bobPolls);
            Assert.IsTrue(guest.IsCompleted);
            Assert.AreEqual(1, _asked.Count, "no call was made while it waited");
        });

        [Test] public void ALineTheGuestStopsWaitingFor_DoesNotSpeakAfterTheStoryEnds() => Inline(() =>
        {
            HostAndGuest();
            using (var cts = new CancellationTokenSource())
            {
                var stuck = _bob.PrepareNarrationAsync(LineB, Yo, cts.Token);
                cts.Cancel();
                Assert.IsTrue(stuck.IsCanceled || stuck.IsFaulted);
                // the story ends (a new one opens: StoryVoice.Reset drops the room's waits); only cancelling the line would not stop
                // it, since the host naming the next line cancels it too, and the guest must still speak a line that never came
                _bobShare.CancelWaits();
                Fire(StoryVoice.ReceiveWaitMs);
                Assert.AreEqual(0, _asked.Count, "nothing is asked of Hypa for a story that is over");
            }
        });

        // ---------- alone ----------


        // ---------- a room that refuses clips (rules not deployed), and a guest whose line keeps being restarted ----------

        [Test] public void WhenTheRoomRefusesClips_TheGuestSpeaksTheStoryItself_AtOnce() => Inline(() =>
        {
            _aliceRoom.AudioRefused = true; _bobRoom.AudioRefused = true; // the live rules before audio/audioIndex are deployed
            HostAndGuest();
            var host = Run(_alice.PrepareNarrationAsync(LineA, Yo, CancellationToken.None));
            Assert.IsNotNull(host.Clip, "the host still speaks its line");
            Assert.IsTrue(_aliceShare.Refused, "and learns the room carries no voice");

            var guestTask = _bob.PrepareNarrationAsync(LineA, Yo, CancellationToken.None);
            Pump(_bobPolls); // its first look is refused
            Assert.IsTrue(guestTask.IsCompleted, "no 8 s wait for a clip that cannot come");
            var guest = Run(guestTask);
            Assert.IsNotNull(guest.Clip, "the participant hears the line");
            Assert.IsTrue(_bobShare.Refused);
            Assert.AreEqual(new[] { "alice", "bob" }, _asked.Select(a => a.Who).ToArray(), "each device asks Hypa for itself, as before shared voice");
            Assert.IsFalse(_bob.ListensToRoom, "nothing more is waited for from the room");

            var next = _bob.PrepareNarrationAsync(LineB, Yo, CancellationToken.None);
            Assert.IsTrue(next.IsCompleted, "later lines are spoken straight away");
            Assert.IsNotNull(Run(next).Clip);
        });

        [Test] public void WhenTheRoomRefusesClips_AnotherPlayersAnswerIsSpokenHere_NotWaitedFor() => Inline(() =>
        {
            _aliceRoom.AudioRefused = true; _bobRoom.AudioRefused = true;
            HostAndGuest();
            Run(_alice.PrepareNarrationAsync(LineA, Yo, CancellationToken.None)); // the host learns the refusal
            var relayed = _alice.PrepareSharedAsync(LineC, Yo, CancellationToken.None);
            Assert.IsTrue(relayed.IsCompleted, "no 40 s wait");
            Assert.IsNotNull(Run(relayed).Clip);
        });

        [Test] public void AGuestsLineThatIsRestartedByEachNewLine_StillGetsSpoken_WhenTheClipNeverComes() => Inline(() =>
        {
            HostAndGuest();
            // the host's clip never reaches the room (an upload that failed): the guest's wait starts when the line is first wanted
            _bob.Prefetch(LineA, Yo);
            for (var restart = 0; restart < 3; restart++)
            {
                // the host names the next line: the guest's wait for this one is cancelled and asked for again
                using (var cts = new CancellationTokenSource())
                {
                    var t = _bob.PrepareNarrationAsync(LineA, Yo, cts.Token);
                    Pump(_bobPolls);
                    cts.Cancel();
                    Assert.IsTrue(t.IsCanceled || t.IsCompleted);
                }
            }
            Assert.AreEqual(0, _asked.Count, "the guest hasn't spoken it yet: the clip may still come");
            Fire(StoryVoice.ReceiveWaitMs); // 8 s after the line was first wanted, however many times it was restarted
            Assert.AreEqual(1, _asked.Count(a => a.Who == "bob"), "the guest asks Hypa itself, once");
            var line = _bob.PrepareNarrationAsync(LineA, Yo, CancellationToken.None);
            Assert.IsTrue(line.IsCompleted, "and the next time the line is played it is ready");
            Assert.IsNotNull(Run(line).Clip);
        });

        [Test] public void AloneNothingChanges_OneCallPerLine_ThenTheCache() => Inline(() =>
        {
            var line = Run(_alice.PrepareNarrationAsync(LineA, Yo, CancellationToken.None));
            var again = Run(_alice.PrepareNarrationAsync(LineA, Yo, CancellationToken.None));
            Assert.AreEqual(1, _asked.Count);
            Assert.AreEqual(Name(line), Name(again));
        });

        [Test] public void LeavingTheCircle_ForgetsTheLines_SoTheStoryCarriesOnInItsOwnVoice() => Inline(() =>
        {
            HostAndGuest();
            Run(_alice.PrepareNarrationAsync(LineA, Yo, CancellationToken.None));
            _alice.Share = null;
            Run(_alice.PrepareNarrationAsync(LineA, Yo, CancellationToken.None));
            Assert.AreEqual(2, _asked.Count);
            Assert.AreEqual(1, _aliceRoom.AudioPublished, "nothing more goes to the room");
        });

        // ---------- VoiceShare ----------

        [Test] public void EveryoneWaitingForAClip_SharesOneTask_AndLeavingTheStoryStopsTheWait() => Inline(() =>
        {
            HostAndGuest();
            var key = RoomAudioKey.For("yo", LineA);
            var a = _bobShare.WaitFor(key);
            Assert.AreSame(a, _bobShare.WaitFor(key));
            _bobShare.CancelWaits();
            Assert.IsTrue(a.IsCanceled);
            var b = _bobShare.WaitFor(key);
            Assert.AreNotSame(a, b, "a new story waits afresh");
            _bobShare.Dispose();
            Assert.IsTrue(b.IsCanceled);
            Assert.IsTrue(_bobShare.WaitFor(key).IsCanceled, "a share that is gone waits for nothing");
        });

        [Test] public void AShareWhoseRoomWasLeft_StopsWaiting() => Inline(() =>
        {
            HostAndGuest();
            var wait = _bobShare.WaitFor(RoomAudioKey.For("yo", LineA));
            Run(_bobRoom.LeaveAsync());
            Pump(_bobPolls);
            Assert.IsTrue(wait.IsCanceled, "nobody is going to send it");
        });

        // ---------- the contract, on the fake ----------

        static RoomAudio Clip(string key, string lang, string model, string voice, string data = "AAAA") => new RoomAudio
        {
            key = key, lang = lang, mime = "audio/wav", model = model, voice = voice, sampleRate = 24000, bytes = 3, data = data,
        };

        [Test] public void ARoomKeepsTheFirstClipPublishedUnderAKey_AndListsItWithoutItsAudio()
        {
            HostAndGuest();
            const string key = "0123456789abcdef0123";
            Run(_aliceRoom.PublishAudioAsync(Clip(key, "yo", "m/one", "One", "AAAA")));
            Run(_bobRoom.PublishAudioAsync(Clip(key, "yo", "m/two", "Two", "BBBB")));
            Assert.AreEqual("AAAA", Run(_bobRoom.GetAudioAsync(key)).data);
            Assert.AreEqual("alice", Run(_bobRoom.GetAudioAsync(key)).uid, "set by the room, not by the sender");
            var list = Run(_bobRoom.ListAudioAsync());
            Assert.AreEqual(1, list.Count);
            Assert.IsNull(list[key].data);
            Assert.AreEqual("m/one", list[key].model);
            Assert.IsNull(Run(_bobRoom.GetAudioAsync("ffffffffffffffffffff")));
            Assert.IsNull(Run(_bobRoom.GetAudioAsync(null)));
        }

        [Test] public void AClipTheRoomWouldRefuse_IsRefusedHere()
        {
            HostAndGuest();
            var big = Clip("0123456789abcdef0123", "yo", "m", "v", new string('A', RoomAudioKey.MaxDataLength + 1));
            Assert.AreEqual(RoomError.AudioTooLarge, Assert.Throws<RoomException>(() => Run(_aliceRoom.PublishAudioAsync(big))).Error);
            Assert.Throws<ArgumentException>(() => Run(_aliceRoom.PublishAudioAsync(Clip("NOT-A-KEY", "yo", "m", "v"))));
            Assert.Throws<ArgumentException>(() => Run(_aliceRoom.PublishAudioAsync(Clip("0123456789abcdef0123", "yo", "m", "v", ""))));
            Assert.Throws<ArgumentException>(() => Run(_aliceRoom.PublishAudioAsync(null)));
            var lone = new FakeRoomSync(_server, "eve");
            Assert.AreEqual(RoomError.NotInRoom, Assert.Throws<RoomException>(() => Run(lone.PublishAudioAsync(Clip("0123456789abcdef0123", "yo", "m", "v")))).Error);
        }

        [Test] public void AClipKey_IsTheSameOnEveryDevice_ForTheSameLanguageAndText_AndOtherwiseNot()
        {
            var key = RoomAudioKey.For("yo", LineA);
            Assert.IsTrue(RoomAudioKey.Valid(key));
            Assert.AreEqual(RoomAudioKey.KeyLength, key.Length);
            Assert.AreEqual(key, RoomAudioKey.For("yo", LineA));
            Assert.AreNotEqual(key, RoomAudioKey.For("en", LineA));
            Assert.AreNotEqual(key, RoomAudioKey.For("yo", LineB));
            Assert.AreNotEqual(RoomAudioKey.For("a", "bc"), RoomAudioKey.For("ab", "c"), "the language and text do not run together");
            Assert.IsFalse(RoomAudioKey.Valid(key.ToUpperInvariant()));
            Assert.IsFalse(RoomAudioKey.Valid(null));
            Assert.IsFalse(RoomAudioKey.Valid("short"));
        }

        [Test] public void TheJsonOfAClip_RoundTrips_AndAListingMayBeAnObjectOrAnArray()
        {
            var clip = Clip("0123456789abcdef0123", "yo", "hypaai/orpheus", "Ada");
            var json = RoomAudioJson.Write(clip, true);
            Assert.AreEqual("AAAA", (string)json["data"]);
            Assert.IsNull(RoomAudioJson.Write(clip, false)["data"], "a listing entry carries no audio");
            json["uid"] = "alice"; json["at"] = 99;
            var read = RoomAudioJson.Read(clip.key, json);
            Assert.AreEqual("hypaai/orpheus", read.model);
            Assert.AreEqual("alice", read.uid);
            Assert.AreEqual(99, read.at);
            Assert.AreEqual(clip.key, read.key);

            var asObject = new Newtonsoft.Json.Linq.JObject { [clip.key] = RoomAudioJson.Write(clip, false) };
            var asArray = new Newtonsoft.Json.Linq.JArray(new Newtonsoft.Json.Linq.JObject(RoomAudioJson.Write(clip, false)) { ["key"] = clip.key });
            Assert.AreEqual(1, RoomAudioJson.ReadAll(asObject).Count);
            Assert.AreEqual(1, RoomAudioJson.ReadAll(asArray).Count);
            Assert.AreEqual(0, RoomAudioJson.ReadAll(Newtonsoft.Json.Linq.JValue.CreateNull()).Count);
            Assert.IsNull(RoomAudioJson.Read("k", Newtonsoft.Json.Linq.JValue.CreateNull()));
        }
    }
}
