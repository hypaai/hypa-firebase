using System.Collections.Generic;
using HypaCore.Hybrid;

namespace HypaStories
{
    /// <summary>
    /// The offer to go back into a Story Circle you left. It is made only when someone else was still in the room as you left
    /// (a room you were alone in closes when you go), it is optional (take it, turn it down, or ignore it), and it lapses when
    /// the room's two hours are up. Times are this device's clock in Unix ms.
    /// </summary>
    public sealed class CircleRejoin
    {
        long _until;

        /// <summary>The code you can rejoin, or null.</summary>
        public string Code { get; private set; }

        /// <summary>
        /// Called as you leave. Offers <paramref name="code"/> if another player is online in <paramref name="players"/>;
        /// <paramref name="createdAtMs"/> is when the room was made (0 if unknown: two hours from now). Returns whether it offered.
        /// </summary>
        public bool Offer(string code, IReadOnlyDictionary<string, RoomPlayer> players, string myUid, long createdAtMs, long nowMs)
        {
            Code = null;
            if (RoomCode.Normalize(code) == null || !AnyoneElse(players, myUid)) return false;
            var ends = (createdAtMs > 0 ? createdAtMs : nowMs) + RoomCode.LifetimeMs;
            if (nowMs >= ends) return false;
            Code = RoomCode.Normalize(code);
            _until = ends;
            return true;
        }

        /// <summary>The code still on offer at <paramref name="nowMs"/>, or null once it has lapsed.</summary>
        public string Available(long nowMs)
        {
            if (Code != null && nowMs >= _until) Code = null;
            return Code;
        }

        /// <summary>Taken, turned down, or replaced by another circle.</summary>
        public void Clear() => Code = null;

        /// <summary>Whether a player other than <paramref name="myUid"/> is online.</summary>
        public static bool AnyoneElse(IReadOnlyDictionary<string, RoomPlayer> players, string myUid)
        {
            if (players == null) return false;
            foreach (var p in players) if (p.Key != myUid && p.Value != null && p.Value.online) return true;
            return false;
        }
    }
}
