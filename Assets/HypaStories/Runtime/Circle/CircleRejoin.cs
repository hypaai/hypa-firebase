using System;
using System.Collections.Generic;
using System.Globalization;
using HypaCore.Hybrid;

namespace HypaStories
{
    /// <summary>
    /// The offer to go back into a Story Circle. Made when you leave while someone else is still in the room (a room you were
    /// alone in closes when you go), and kept on the device while you are in a circle, so a reload or a crash offers the way
    /// back too. It is optional (take it, turn it down, or ignore it) and lapses when the room's two hours are up. Times are
    /// this device's clock in Unix ms. Every change goes to <c>persist</c> ("CODE|untilMs", or null when there is no offer).
    /// </summary>
    public sealed class CircleRejoin
    {
        readonly Action<string> _persist;
        long _until;

        public CircleRejoin(Action<string> persist = null) { _persist = persist; }

        /// <summary>The code you can rejoin, or null.</summary>
        public string Code { get; private set; }

        /// <summary>
        /// Called as you leave. Offers <paramref name="code"/> if another player is online in <paramref name="players"/>;
        /// <paramref name="createdAtMs"/> is when the room was made (0 if unknown: two hours from now). Returns whether it offered.
        /// </summary>
        public bool Offer(string code, IReadOnlyDictionary<string, RoomPlayer> players, string myUid, long createdAtMs, long nowMs)
        {
            if (!AnyoneElse(players, myUid)) { Set(null, 0); return false; }
            return Remember(code, createdAtMs, nowMs);
        }

        /// <summary>
        /// The circle you are in now, kept so that a reload or a crash can offer it back (whether anyone is still there is checked
        /// when you rejoin). Returns false, and keeps nothing, for a code that can't be one or a room past its time.
        /// </summary>
        public bool Remember(string code, long createdAtMs, long nowMs)
        {
            var normalized = RoomCode.Normalize(code);
            var ends = (createdAtMs > 0 ? createdAtMs : nowMs) + RoomCode.LifetimeMs;
            if (normalized == null || nowMs >= ends) { Set(null, 0); return false; }
            Set(normalized, ends);
            return true;
        }

        /// <summary>Takes back what <c>persist</c> was given last time (at launch). A lapsed or unreadable record is dropped.</summary>
        public bool Restore(string saved, long nowMs)
        {
            if (string.IsNullOrEmpty(saved)) { Code = null; return false; }
            var parts = saved.Split('|');
            if (parts.Length == 2 && RoomCode.Normalize(parts[0]) is string code
                && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var until) && nowMs < until
                && until - nowMs <= RoomCode.LifetimeMs)
            {
                Code = code;
                _until = until;
                return true;
            }
            Set(null, 0);
            return false;
        }

        /// <summary>The code still on offer at <paramref name="nowMs"/>, or null once it has lapsed.</summary>
        public string Available(long nowMs)
        {
            if (Code != null && nowMs >= _until) Set(null, 0);
            return Code;
        }

        /// <summary>Taken, turned down, ended, or replaced by another circle.</summary>
        public void Clear() { if (Code != null) Set(null, 0); }

        /// <summary>Whether a player other than <paramref name="myUid"/> is online.</summary>
        public static bool AnyoneElse(IReadOnlyDictionary<string, RoomPlayer> players, string myUid)
        {
            if (players == null) return false;
            foreach (var p in players) if (p.Key != myUid && p.Value != null && p.Value.online) return true;
            return false;
        }

        void Set(string code, long until)
        {
            Code = code;
            _until = until;
            _persist?.Invoke(code == null ? null : code + "|" + until.ToString(CultureInfo.InvariantCulture));
        }
    }
}
