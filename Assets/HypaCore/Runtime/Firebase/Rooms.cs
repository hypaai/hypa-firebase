using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace HypaCore.Hybrid
{
    /// <summary>Realtime Database <c>rooms/{code}</c> (docs/contracts.md, section 4).</summary>
    [Serializable]
    public sealed class RoomInfo
    {
        public string host;
        public string storyId;
        public string language;
        /// <summary>See <see cref="RoomStates"/>.</summary>
        public string state;
        /// <summary>Server time, Unix ms.</summary>
        public long createdAt;
    }

    /// <summary><c>rooms/{code}/clock</c>. The host writes it; everyone plays the story from it.</summary>
    [Serializable]
    public sealed class RoomClock
    {
        public int lineIndex;
        /// <summary>When <see cref="lineIndex"/> started, in server time (Unix ms).</summary>
        public long startedAtServerMs;
        public bool paused;

        /// <summary>How far into the current line the story is, in ms, given the server's time now.</summary>
        public long ElapsedMs(long serverNowMs) => paused ? 0 : Math.Max(0, serverNowMs - startedAtServerMs);
    }

    /// <summary><c>rooms/{code}/players/{uid}</c>. Each player writes only their own.</summary>
    [Serializable]
    public sealed class RoomPlayer
    {
        public string name;
        /// <summary>See <see cref="Platforms"/>.</summary>
        public string platform;
        /// <summary>0 to <see cref="RoomSeats.MaxPlayers"/> - 1. Seat 0 is the host's when the room is made; a seat stays with its player when the room is handed over.</summary>
        public int seat;
        /// <summary>
        /// Cleared by the server when the connection drops (<c>onDisconnect</c>). Where there is no <c>onDisconnect</c> (REST) the
        /// implementation keeps <c>players/{uid}/lastSeen</c> fresh, and reports a player whose <c>lastSeen</c> is more than
        /// <see cref="RoomPresence.TimeoutMs"/> old as offline here.
        /// </summary>
        public bool online;
        public bool handUp;
    }

    /// <summary>
    /// <c>rooms/{code}/poses/{uid}</c>: head and both hands, each <c>[x, y, z, qx, qy, qz, qw]</c> in the room's space, sent at most
    /// 10 times a second. A hand that isn't tracked is an empty array.
    /// </summary>
    [Serializable]
    public sealed class PoseFrame
    {
        public float[] h = new float[0];
        public float[] l = new float[0];
        public float[] r = new float[0];
        /// <summary>Sender's server time, Unix ms (to drop stale frames).</summary>
        public long t;

        public const int Length = 7;
        /// <summary>Minimum time between two frames (10 Hz).</summary>
        public const int IntervalMs = 100;

        public static float[] Pack(float x, float y, float z, float qx, float qy, float qz, float qw) => new[] { x, y, z, qx, qy, qz, qw };
        public static bool Valid(float[] part) => part != null && (part.Length == 0 || part.Length == Length);
    }

    /// <summary>
    /// <c>rooms/{code}/answers/{n}</c>: one sentence of the answer to a player's question, written by the player whose hand is up (the
    /// asker), so the other player can speak it too. <c>n</c> counts up through the room; the implementation picks it. The question
    /// itself is never sent.
    /// </summary>
    [Serializable]
    public sealed class RoomAnswer
    {
        /// <summary>Who asked and answered (the sender).</summary>
        public string uid;
        /// <summary>Which question of the room's story this answers, from 0.</summary>
        public int q;
        /// <summary>This sentence's place in the answer, from 0.</summary>
        public int i;
        /// <summary>One sentence, 1 to <see cref="MaxTextLength"/> characters.</summary>
        public string text;
        /// <summary>True on the answer's last sentence.</summary>
        public bool last;

        public const int MaxTextLength = 1000;
    }

    /// <summary>
    /// A spoken line shared with the room (<c>rooms/{code}/audio/{key}</c>, with its details also in <c>audioIndex/{key}</c>): the
    /// device that asked for the speech publishes the clip once, and every other device plays those same bytes instead of asking
    /// for speech again, so both players hear one voice. A clip is never rewritten: the first one published under a key stays.
    /// </summary>
    [Serializable]
    public sealed class RoomAudio
    {
        /// <summary>See <see cref="RoomAudioKey"/>.</summary>
        public string key;
        /// <summary>Who made it (the sender); set by the implementation.</summary>
        public string uid;
        /// <summary>The language code the line is spoken in.</summary>
        public string lang;
        /// <summary>The audio's type, e.g. "audio/wav" or "audio/mpeg".</summary>
        public string mime;
        /// <summary>The model that spoke ("provider/model") and its voice: a device that has to speak this language asks for the same.</summary>
        public string model, voice;
        public int sampleRate;
        /// <summary>The audio's size in bytes.</summary>
        public int bytes;
        /// <summary>Server time the clip was published, Unix ms; set by the server.</summary>
        public long at;
        /// <summary>The audio, base64. Null in a listing (<see cref="IRoomSync.ListAudioAsync"/>): fetch it with <see cref="IRoomSync.GetAudioAsync"/>.</summary>
        public string data;
    }

    /// <summary>Keys and limits for <see cref="RoomAudio"/>.</summary>
    public static class RoomAudioKey
    {
        public const int KeyLength = 20;
        /// <summary>The biggest base64 string a clip may carry (about 7.5 MB of audio, over a minute of speech). The Firebase JS SDK refuses a string over 10,485,760 bytes.</summary>
        public const int MaxDataLength = 10_000_000;
        static readonly Regex Pattern = new Regex("^[0-9a-f]{" + KeyLength + "}$");

        /// <summary>The key for a line: the same text in the same language is the same key on every device.</summary>
        public static string For(string language, string text)
        {
            using (var sha = SHA256.Create())
            {
                var hash = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes((language ?? "") + "\n" + (text ?? "")));
                var chars = new char[KeyLength];
                for (var i = 0; i < KeyLength; i++) chars[i] = "0123456789abcdef"[(i % 2 == 0 ? hash[i / 2] >> 4 : hash[i / 2]) & 0xF];
                return new string(chars);
            }
        }

        public static bool Valid(string key) => key != null && Pattern.IsMatch(key);

        /// <summary>What a clip needs to be published: a key, some audio and a type.</summary>
        public static bool Publishable(RoomAudio a)
            => a != null && Valid(a.key) && !string.IsNullOrEmpty(a.data) && a.data.Length <= MaxDataLength && !string.IsNullOrEmpty(a.mime);

        /// <summary>Throws what <see cref="IRoomSync.PublishAudioAsync"/> promises for a clip the room would refuse.</summary>
        public static void Require(RoomAudio a)
        {
            if (a != null && a.data != null && a.data.Length > MaxDataLength) throw new RoomException(RoomError.AudioTooLarge, "That clip is too large to share.");
            if (!Publishable(a)) throw new ArgumentException("A shared clip needs a key, audio and a type.");
        }
    }

    /// <summary>The database's JSON for a <see cref="RoomAudio"/>, shared by the web and REST clients.</summary>
    public static class RoomAudioJson
    {
        /// <summary>What a player writes: everything but the sender and the time, which the writer adds. <paramref name="withData"/> false is the listing entry.</summary>
        public static JObject Write(RoomAudio a, bool withData)
        {
            var json = new JObject
            {
                ["lang"] = a.lang ?? "", ["mime"] = a.mime, ["model"] = a.model ?? "", ["voice"] = a.voice ?? "", ["sampleRate"] = Math.Max(0, a.sampleRate),
                ["bytes"] = Math.Max(1, a.bytes),
            };
            if (withData) json["data"] = a.data;
            return json;
        }

        /// <summary>A clip from the database (or the bridge). Null if it is not an object.</summary>
        public static RoomAudio Read(string key, JToken t)
        {
            if (!(t is JObject o)) return null;
            return new RoomAudio
            {
                key = (string)o["key"] ?? key, uid = (string)o["uid"], lang = (string)o["lang"], mime = (string)o["mime"], model = (string)o["model"],
                voice = (string)o["voice"], sampleRate = (int?)o["sampleRate"] ?? 0, bytes = (int?)o["bytes"] ?? 0, at = (long?)o["at"] ?? 0, data = (string)o["data"],
            };
        }

        /// <summary>A listing: an object of entries by key, or an array of entries that carry their key.</summary>
        public static IReadOnlyDictionary<string, RoomAudio> ReadAll(JToken t)
        {
            var all = new Dictionary<string, RoomAudio>();
            if (t is JObject o)
                foreach (var pair in o) { var a = Read(pair.Key, pair.Value); if (a != null) all[pair.Key] = a; }
            else if (t is JArray list)
                foreach (var item in list) { var a = Read(null, item); if (a?.key != null) all[a.key] = a; }
            return all;
        }
    }

    /// <summary>Seats at the fire.</summary>
    public static class RoomSeats
    {
        /// <summary>Players in a room (G09: 2; P06 raises it to 8, with the <c>seat</c> rule in database.rules.json).</summary>
        public const int MaxPlayers = 2;
        public static bool Valid(int seat) => seat >= 0 && seat < MaxPlayers;
    }

    /// <summary>How long a player may stay silent before the room treats them as gone.</summary>
    public static class RoomPresence
    {
        /// <summary>A player with no heartbeat (<c>lastSeen</c>) for this long is offline; the rules let the next player take the room then.</summary>
        public const long TimeoutMs = 10_000;
        /// <summary>How often a client without <c>onDisconnect</c> refreshes <c>lastSeen</c>.</summary>
        public const long HeartbeatMs = 3_000;

        /// <summary>
        /// Whether a player is still here. <paramref name="online"/> is the stored flag (<c>onDisconnect</c> clears it). A client with no
        /// <c>onDisconnect</c> (REST on a phone or Quest) also writes <paramref name="lastSeen"/>; once that is older than
        /// <see cref="TimeoutMs"/> the player is gone even if the flag is still true. <paramref name="serverNowMs"/> of
        /// <see cref="long.MaxValue"/> skips the heartbeat check. A player with no <paramref name="lastSeen"/> relies on the flag alone.
        /// </summary>
        public static bool IsOnline(bool online, long? lastSeen, long serverNowMs)
        {
            if (!online) return false;
            if (!lastSeen.HasValue || serverNowMs == long.MaxValue) return true;
            return serverNowMs - lastSeen.Value <= TimeoutMs;
        }
    }

    /// <summary>Who takes the room when its host goes (docs/contracts.md, section 4). The rules accept any online player, the first write wins.</summary>
    public static class RoomHandover
    {
        /// <summary>
        /// The player who should take the room: the online player other than the host with the lowest seat, or null if there is none.
        /// Every client works this out the same way, so the right one tries first. A host that is not in <paramref name="players"/>
        /// or is offline is gone.
        /// </summary>
        public static string NextHost(IReadOnlyDictionary<string, RoomPlayer> players, string hostUid)
        {
            string next = null;
            var seat = int.MaxValue;
            foreach (var pair in players)
            {
                if (pair.Key == hostUid || pair.Value == null || !pair.Value.online) continue;
                if (pair.Value.seat < seat || (pair.Value.seat == seat && string.CompareOrdinal(pair.Key, next) < 0)) { next = pair.Key; seat = pair.Value.seat; }
            }
            return next;
        }

        /// <summary>True when the host is missing from the room or offline, so another player may take it.</summary>
        public static bool HostGone(IReadOnlyDictionary<string, RoomPlayer> players, string hostUid)
            => hostUid != null && (!players.TryGetValue(hostUid, out var host) || host == null || !host.online);
    }

    /// <summary>What happens to the room when a player leaves.</summary>
    public static class RoomLeave
    {
        /// <summary>
        /// Whether anyone other than <paramref name="uid"/> still holds a seat, online or not. A host leaving closes the room only
        /// when nobody does: a friend who dropped for a moment (a page reload, a tunnel) can still come back and take the room.
        /// Rooms nobody returns to are removed by the scheduled cleanup after two hours.
        /// </summary>
        public static bool OthersSeated(IReadOnlyDictionary<string, RoomPlayer> players, string uid)
        {
            if (players == null) return false;
            foreach (var p in players) if (p.Key != uid && p.Value != null) return true;
            return false;
        }
    }

    /// <summary><c>rooms/{code}/game/{uid}</c>.</summary>
    [Serializable]
    public sealed class GameResult
    {
        public long startedAt;
        public long finishedMs;
        public int score;
    }

    public static class RoomStates
    {
        public const string Lobby = "lobby", Story = "story", Game = "game";
        public static bool Valid(string state) => state == Lobby || state == Story || state == Game;
    }

    public static class Platforms
    {
        public const string Quest = "quest", Android = "android", Ios = "ios", Web = "web", Editor = "editor";
    }

    /// <summary>
    /// Room codes: 5 letters from 20 consonants (no vowels, so a code never spells a word, and no Y), about 3.2 million codes.
    /// Codes are typed on a headset, so they are shown and compared in upper case. Rooms expire after <see cref="LifetimeMs"/>.
    /// </summary>
    public static class RoomCode
    {
        public const string Alphabet = "BCDFGHJKLMNPQRSTVWXZ";
        public const int Length = 5;
        public const long LifetimeMs = 2L * 60 * 60 * 1000;
        static readonly Regex Pattern = new Regex("^[" + Alphabet + "]{" + Length + "}$");

        public static string New()
        {
            var bytes = new byte[Length];
            var chars = new char[Length];
            using (var rng = RandomNumberGenerator.Create())
            {
                for (int i = 0; i < Length; i++)
                {
                    // 240 is the largest multiple of 20 below 256: rejecting the rest keeps every letter equally likely
                    do rng.GetBytes(bytes, i, 1); while (bytes[i] >= 240);
                    chars[i] = Alphabet[bytes[i] % Alphabet.Length];
                }
            }
            return new string(chars);
        }

        /// <summary>Upper-cases and trims what was typed; null if it can't be a code.</summary>
        public static string Normalize(string typed)
        {
            var code = (typed ?? "").Trim().ToUpperInvariant();
            return Pattern.IsMatch(code) ? code : null;
        }

        public static bool IsExpired(long createdAtMs, long serverNowMs) => serverNowMs - createdAtMs > LifetimeMs;

        /// <summary>Where a share link points when the app is not itself a web page (the web build on Firebase Hosting).</summary>
        public const string DefaultSite = "https://hypa-firebase.web.app";

        /// <summary>The share link for a room: <c>{site}/circle/ABCDE</c>.</summary>
        public static string Link(string site, string code) => (string.IsNullOrEmpty(site) ? DefaultSite : site.TrimEnd('/')) + "/circle/" + code;

        /// <summary>The room code in a share link (<c>…/circle/ABCDE</c>, or <c>?circle=ABCDE</c>), or null.</summary>
        public static string FromLink(string url)
        {
            if (string.IsNullOrEmpty(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
            var path = uri.AbsolutePath.TrimEnd('/');
            var i = path.LastIndexOf("/circle/", StringComparison.OrdinalIgnoreCase);
            if (i >= 0) return Normalize(path.Substring(i + "/circle/".Length));
            foreach (var part in uri.Query.TrimStart('?').Split('&'))
                if (part.StartsWith("circle=", StringComparison.OrdinalIgnoreCase)) return Normalize(Uri.UnescapeDataString(part.Substring(7)));
            return null;
        }

        /// <summary>The site of a web page's URL (scheme and host), for a share link from the page itself.</summary>
        public static string SiteOf(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == "http" || uri.Scheme == "https")
            ? uri.GetLeftPart(UriPartial.Authority) : null;
    }

    /// <summary>What kind of account a room identity stands for (<see cref="RoomIdentity.AccountType"/>).</summary>
    public static class RoomAccountTypes
    {
        /// <summary>An anonymous Firebase user (every player starts as one).</summary>
        public const string Anonymous = "anonymous";
        /// <summary>A user linked to Google, Apple or another provider, or signed in with a custom token.</summary>
        public const string Linked = "linked";
        /// <summary>The device had no sign-in at all, so the circle identity stands for nobody known.</summary>
        public const string None = "none";
        /// <summary>Signed in, but the kind could not be read (no token to read it from).</summary>
        public const string Unknown = "unknown";

        public static bool Valid(string type) => type == Anonymous || type == Linked || type == None || type == Unknown;

        /// <summary>The type for a token's <c>firebase.sign_in_provider</c> claim: "anonymous", anything else is linked, none is unknown.</summary>
        public static string FromProvider(string provider)
            => string.IsNullOrEmpty(provider) ? Unknown : provider == "anonymous" ? Anonymous : Linked;
    }

    /// <summary>Why a room uses the circle identity instead of the signed-in user (<see cref="RoomIdentity.Reason"/>).</summary>
    public static class RoomFallbackReasons
    {
        /// <summary>Nobody is signed in on the device, and signing in failed.</summary>
        public const string NoSignIn = "no_sign_in";
        /// <summary>The user is signed in but their ID token could not be fetched (expired or revoked session, deleted or disabled account).</summary>
        public const string TokenFailed = "token_failed";
        /// <summary>Fetching the user's ID token never finished.</summary>
        public const string TokenTimeout = "token_timeout";
        /// <summary>The database refused the user's token.</summary>
        public const string Refused = "refused";
        /// <summary>A room write as the user never finished (a token the database would not take, so it waited).</summary>
        public const string WriteTimeout = "write_timeout";

        public static bool Valid(string reason) => reason == NoSignIn || reason == TokenFailed || reason == TokenTimeout || reason == Refused || reason == WriteTimeout;
    }

    /// <summary>
    /// Who this client is in a room, and who it stands for, so every room entry can be traced to the player (docs/contracts.md,
    /// section 4, "Room identity"). When <see cref="Fallback"/> is false, <see cref="Uid"/> is the player's own uid. When it is true,
    /// <see cref="Uid"/> is the circle identity, and <c>circleLinks/{Uid}</c> records <see cref="Account"/>, <see cref="AccountType"/>
    /// and <see cref="Reason"/> for the server.
    /// </summary>
    [Serializable]
    public sealed class RoomIdentity
    {
        /// <summary>The uid in the room.</summary>
        public string Uid;
        /// <summary>The player's own uid, signed in on this device; null when there was no sign-in at all.</summary>
        public string Account;
        /// <summary>See <see cref="RoomAccountTypes"/>.</summary>
        public string AccountType = RoomAccountTypes.Unknown;
        /// <summary>True when <see cref="Uid"/> is the circle identity, not the player's own.</summary>
        public bool Fallback;
        /// <summary>See <see cref="RoomFallbackReasons"/>; null when <see cref="Fallback"/> is false.</summary>
        public string Reason;

        public static RoomIdentity Own(string uid, string accountType) => new RoomIdentity { Uid = uid, Account = uid, AccountType = accountType ?? RoomAccountTypes.Unknown };

        public static RoomIdentity Circle(string circleUid, string account, string accountType, string reason) => new RoomIdentity
        {
            Uid = circleUid, Account = string.IsNullOrEmpty(account) ? null : account,
            AccountType = string.IsNullOrEmpty(account) ? RoomAccountTypes.None : accountType ?? RoomAccountTypes.Unknown,
            Fallback = true, Reason = reason,
        };

        public RoomIdentity Copy() => new RoomIdentity { Uid = Uid, Account = Account, AccountType = AccountType, Fallback = Fallback, Reason = Reason };

        /// <summary>For logs: the uids and the reason, never a token.</summary>
        public override string ToString() => Fallback
            ? $"circle identity {Uid} for {(Account ?? "no account")} ({AccountType}, {Reason})"
            : $"{Uid} ({AccountType})";
    }

    /// <summary>
    /// <c>circleLinks/{circleUid}</c>: written by a circle identity about itself each time a room falls back to it, and read only
    /// on the server (Functions, the console), to trace a room's player to their account.
    /// </summary>
    public static class CircleLinks
    {
        public const string Path = "circleLinks";
        public const int MaxAccountLength = 128;
    }

    /// <summary>
    /// <see cref="AudioRefused"/>: the database will not carry shared clips for this room (rules without <c>audio</c>/<c>audioIndex</c>,
    /// e.g. not yet deployed). Each device then speaks for itself.
    /// </summary>
    public enum RoomError { NotFound, Full, Expired, NotHost, NotInRoom, NotYourTurn, AudioTooLarge, AudioRefused }

    public sealed class RoomException : Exception
    {
        public RoomError Error { get; }
        public RoomException(RoomError error, string message) : base(message) { Error = error; }
    }
}
