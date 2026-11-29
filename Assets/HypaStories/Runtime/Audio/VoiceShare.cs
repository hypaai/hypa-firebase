using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HypaCore;
using HypaCore.Hybrid;
using UnityEngine;

namespace HypaStories
{
    /// <summary>
    /// One voice for a Story Circle. Both players must hear the same speech, so a line is asked of Hypa text-to-speech once, on the
    /// device that needs it first (the host for the story, the asker for an answer), and that device puts the clip in the room
    /// (<see cref="IRoomSync.PublishAudioAsync"/>). The other device plays those bytes: it never asks for the line itself, unless
    /// the clip has not come in time (<see cref="StoryVoice"/> decides when). A clip's key is its language and text, so a clip
    /// is found the same way on every device, in the same room, whoever is host.
    /// <para>The clips also say which model and voice spoke, so a device that has to speak asks for that same voice
    /// (<see cref="VoiceFor"/>), whatever Auto would have picked for it.</para>
    /// <para>Looking for a clip is one listing a moment, whatever number of lines are waited for, then a fetch of each that
    /// appeared: no stream of its own, and a dropped connection only means the next look.</para>
    /// </summary>
    public sealed class VoiceShare : IDisposable
    {
        /// <summary>How often the room is looked at while clips are awaited, then how often once <see cref="FastRounds"/> found nothing.</summary>
        public const int PollMs = 350, SlowPollMs = 1200, FastRounds = 15;

        readonly IRoomSync _room;
        readonly Func<int, CancellationToken, Task> _delay;
        readonly CancellationTokenSource _life = new CancellationTokenSource();
        readonly object _gate = new object();
        readonly Dictionary<string, TaskCompletionSource<RoomAudio>> _waiting = new Dictionary<string, TaskCompletionSource<RoomAudio>>();
        readonly Dictionary<string, RoomAudio> _known = new Dictionary<string, RoomAudio>();
        readonly HashSet<string> _logged = new HashSet<string>();
        bool _polling, _disposed;
        int _idle;
        readonly TaskCompletionSource<bool> _refused = new TaskCompletionSource<bool>();

        /// <summary>
        /// The room will not carry clips (its database rules have no audio paths, e.g. not deployed yet). Learnt from the first refused
        /// read or write; from then on every device speaks for itself and nothing waits for a clip from the room.
        /// </summary>
        public bool Refused => _refused.Task.IsCompleted;

        /// <summary>Completes when <see cref="Refused"/> becomes true (never faults).</summary>
        public Task RefusedTask => _refused.Task;

        /// <summary>Notes the refusal once, and lets go of every line waiting for a clip so it is spoken here at once.</summary>
        void MarkRefused(Exception e)
        {
            if (!_refused.TrySetResult(true)) return;
            Debug.LogWarning("Hypa Stories: the room does not accept shared voice (" + e.Message + "); each device speaks the story itself. "
                + "Deploy the database rules with audio and audioIndex to share one voice.");
            TaskCompletionSource<RoomAudio>[] all;
            lock (_gate) { all = _waiting.Values.ToArray(); _waiting.Clear(); }
            foreach (var wait in all) wait.TrySetException(e);
        }

        static bool IsRefusal(Exception e) => e is RoomException r && r.Error == RoomError.AudioRefused;

        /// <param name="delay">For tests; defaults to <see cref="HypaAsync.Delay"/>.</param>
        public VoiceShare(IRoomSync room, Func<int, CancellationToken, Task> delay = null)
        {
            _room = room ?? throw new ArgumentNullException(nameof(room));
            _delay = delay ?? ((ms, ct) => HypaAsync.Delay(ms, ct));
        }

        public bool InRoom => _room.Code != null;
        /// <summary>In a room, and not its host: the host's device makes the story's speech, this one plays it.</summary>
        public bool IsGuest => InRoom && !_room.IsHost;

        /// <summary>The room has this clip (listed, or published from here).</summary>
        public bool Has(string key) { lock (_gate) return _known.ContainsKey(key); }

        /// <summary>
        /// The voice the room's clips in this language were spoken in: the earliest one published, so every device agrees on it.
        /// Null when the room has no clip in the language yet, or its clips don't say.
        /// </summary>
        public VoiceOption VoiceFor(string lang)
        {
            lock (_gate)
            {
                RoomAudio first = null;
                foreach (var a in _known.Values)
                {
                    if (a.lang != lang || string.IsNullOrEmpty(a.model) || string.IsNullOrEmpty(a.voice)) continue;
                    if (first == null || (a.at > 0 ? a.at : long.MaxValue) < (first.at > 0 ? first.at : long.MaxValue)
                        || (a.at == first.at && string.CompareOrdinal(a.key, first.key) < 0)) first = a;
                }
                return first == null ? null : new VoiceOption { Model = first.model, Voice = first.voice };
            }
        }

        /// <summary>Reads the room's listing (what clips there are and their voices) without waiting for a particular one.</summary>
        public async Task RefreshAsync()
        {
            try { Learn(await _room.ListAudioAsync()); }
            catch (Exception e) when (IsRefusal(e)) { MarkRefused(e); throw; }
        }

        /// <summary>
        /// <see cref="RefreshAsync"/> that never throws, for a story that was just opened: a host that rejoins, or takes over, then
        /// knows which lines the room already has and takes them instead of asking for them again.
        /// </summary>
        public async Task RefreshQuietlyAsync()
        {
            if (!InRoom) return;
            try { await RefreshAsync(); }
            catch (Exception e) when (!(e is OperationCanceledException)) { LogOnce("couldn't read the room's voice (" + e.GetType().Name + ")"); }
        }

        void Learn(IReadOnlyDictionary<string, RoomAudio> list)
        {
            lock (_gate) foreach (var pair in list) _known[pair.Key] = pair.Value;
        }

        /// <summary>Puts a clip in the room. Never throws for a clip that is already there. Throws what <see cref="IRoomSync.PublishAudioAsync"/> does.</summary>
        public async Task PublishAsync(RoomAudio audio)
        {
            if (Refused) return; // nobody can read it: don't spend the upload
            try { await _room.PublishAudioAsync(audio); }
            catch (Exception e) when (IsRefusal(e)) { MarkRefused(e); return; }
            lock (_gate)
            {
                if (_known.ContainsKey(audio.key)) return;
                _known[audio.key] = new RoomAudio
                {
                    key = audio.key, lang = audio.lang, mime = audio.mime, model = audio.model, voice = audio.voice, sampleRate = audio.sampleRate,
                    bytes = audio.bytes, at = _room.ServerTimeMs, uid = _room.Uid,
                };
            }
        }

        /// <summary>
        /// Completes with a clip as soon as the room has it (it does not time out: the caller decides how long to wait). Cancelled by
        /// <see cref="CancelWaits"/> (a story ended) and <see cref="Dispose"/>. Everyone waiting for a key shares one task.
        /// </summary>
        public Task<RoomAudio> WaitFor(string key)
        {
            lock (_gate)
            {
                if (_life.IsCancellationRequested) return Cancelled();
                if (Refused) { var no = new TaskCompletionSource<RoomAudio>(); no.SetException(new RoomException(RoomError.AudioRefused, "The room does not accept shared audio.")); return no.Task; }
                if (_waiting.TryGetValue(key, out var existing)) return existing.Task;
                var wait = new TaskCompletionSource<RoomAudio>();
                _waiting[key] = wait;
                _idle = 0;
                if (!_polling) { _polling = true; _ = PollAsync(); }
                return wait.Task;
            }
        }

        static Task<RoomAudio> Cancelled()
        {
            var t = new TaskCompletionSource<RoomAudio>();
            t.SetCanceled();
            return t.Task;
        }

        /// <summary>Stops waiting for every clip (the story they belong to is over).</summary>
        public void CancelWaits()
        {
            TaskCompletionSource<RoomAudio>[] all;
            lock (_gate) { all = _waiting.Values.ToArray(); _waiting.Clear(); }
            foreach (var wait in all) wait.TrySetCanceled();
        }

        async Task PollAsync()
        {
            while (true)
            {
                lock (_gate)
                {
                    if (_waiting.Count == 0 || _life.IsCancellationRequested || !InRoom) { _polling = false; break; }
                }
                var found = false;
                try { found = await LookAsync(); }
                catch (OperationCanceledException) when (_life.IsCancellationRequested) { lock (_gate) _polling = false; return; }
                catch (Exception e) when (IsRefusal(e)) { MarkRefused(e); lock (_gate) _polling = false; return; }
                catch (Exception e) { LogOnce("couldn't look for the room's voice (" + e.GetType().Name + "); will keep trying"); }
                _idle = found ? 0 : _idle + 1;
                try { await _delay(_idle < FastRounds ? PollMs : SlowPollMs, _life.Token); }
                catch (OperationCanceledException) { lock (_gate) _polling = false; return; }
            }
            if (!InRoom) CancelWaits(); // left the room: nobody is going to send these
        }

        /// <summary>One look: list the room, fetch each awaited clip that is there. True if one arrived.</summary>
        async Task<bool> LookAsync()
        {
            var list = await _room.ListAudioAsync();
            Learn(list);
            string[] wanted;
            lock (_gate) wanted = _waiting.Keys.Where(list.ContainsKey).ToArray();
            var found = false;
            foreach (var key in wanted)
            {
                RoomAudio audio;
                try { audio = await _room.GetAudioAsync(key); }
                catch (Exception e) when (IsRefusal(e)) { throw; }
                catch (Exception e) when (!(e is OperationCanceledException)) { LogOnce("couldn't fetch a shared clip (" + e.GetType().Name + "); will keep trying"); continue; }
                if (audio == null || string.IsNullOrEmpty(audio.data)) continue;
                TaskCompletionSource<RoomAudio> wait;
                lock (_gate)
                {
                    _known[key] = new RoomAudio
                    {
                        key = key, lang = audio.lang, mime = audio.mime, model = audio.model, voice = audio.voice, sampleRate = audio.sampleRate, bytes = audio.bytes, at = audio.at, uid = audio.uid,
                    };
                    if (_waiting.TryGetValue(key, out wait)) _waiting.Remove(key);
                }
                wait?.TrySetResult(audio);
                found = true;
            }
            return found;
        }

        /// <summary>Logs a problem once, not on every look.</summary>
        void LogOnce(string message)
        {
            bool first;
            lock (_gate) first = _logged.Add(message);
            if (first) Debug.LogWarning("Hypa Stories: " + message);
        }

        public void Dispose()
        {
            lock (_gate) { if (_disposed) return; _disposed = true; }
            _life.Cancel();
            CancelWaits();
            _life.Dispose();
        }
    }
}
