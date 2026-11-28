using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HypaCore.Hybrid;
using Newtonsoft.Json.Linq;

namespace HypaFirebase.Rest
{
    /// <summary>
    /// The identity Story Circle rooms use over REST (<see cref="RestRoomSync"/>, <see cref="RestRealtimeDatabase"/>). Normally the
    /// signed-in user. When that user's ID token can't be had (no sign-in at all, an expired or revoked session, a deleted or
    /// disabled account, no answer) or the database refuses it, the room uses the account's circle identity instead: a separate
    /// anonymous Firebase user, one per account on this device (its refresh token kept by <see cref="CircleRefreshTokenStore"/>),
    /// so a circle can always be made. The player's own session, progress and profile are never touched.
    /// <see cref="Identity"/> says who is in use and which account it stands for; <see cref="RestRoomSync"/> records that in
    /// <c>circleLinks/{uid}</c> for the server. The choice is made when a room is created or joined
    /// (<see cref="SignInAnonymouslyAsync"/>) and kept for that room. A failed App Check token is not fatal here: the request
    /// goes without it and the database decides.
    /// </summary>
    public sealed class RestCircleAuth : IHypaAuth
    {
        /// <summary>Where the circle identities' refresh tokens are kept, by account (apart from the player's own).</summary>
        public const string RefreshKey = "hypa.firebase.circleRefreshTokens";
        static readonly TimeSpan TokenTimeout = TimeSpan.FromSeconds(10);

        readonly IHypaAuth _user;
        readonly Func<string, IAuthSession> _newCircle;
        readonly Dictionary<string, IAuthSession> _circles = new Dictionary<string, IAuthSession>();
        readonly object _lock = new object();
        readonly TimeSpan _timeout;
        readonly string _defaultAccountType;
        volatile RoomIdentity _identity;
        volatile IAuthSession _circle; // the session behind _identity when it is a circle identity

        /// <param name="user">The player's own auth.</param>
        /// <param name="newCircle">Makes the circle session for an account uid ("" when nobody is signed in), with its own refresh token.</param>
        /// <param name="defaultAccountType">The account type when no token says otherwise (<see cref="RestHypaAuth"/> users are always anonymous).</param>
        public RestCircleAuth(IHypaAuth user, Func<string, IAuthSession> newCircle, string defaultAccountType = RoomAccountTypes.Unknown, TimeSpan? timeout = null)
        {
            _user = user ?? throw new ArgumentNullException(nameof(user));
            _newCircle = newCircle ?? throw new ArgumentNullException(nameof(newCircle));
            _defaultAccountType = RoomAccountTypes.Valid(defaultAccountType) ? defaultAccountType : RoomAccountTypes.Unknown;
            _timeout = timeout ?? TokenTimeout;
            _user.UidChanged += uid => { if (!UsingCircleIdentity) UidChanged?.Invoke(uid); };
        }

        /// <summary>Who rooms use now, and who that stands for; null before the first <see cref="SignInAnonymouslyAsync"/>.</summary>
        public RoomIdentity Identity => _identity?.Copy();
        /// <summary>True while rooms use a circle identity instead of the signed-in user.</summary>
        public bool UsingCircleIdentity => _identity != null && _identity.Fallback;
        public string Uid => _identity != null ? _identity.Uid : _user.Uid;
        public event Action<string> UidChanged;

        /// <summary>
        /// Picks the identity for the next room and returns its uid: the signed-in user if an ID token can be had for them now,
        /// otherwise their circle identity. Throws only if neither can sign in (no network, or Firebase Auth refusing everyone).
        /// </summary>
        public async Task<string> SignInAnonymouslyAsync()
        {
            var account = _user.Uid;
            try
            {
                if (string.IsNullOrEmpty(account)) account = await Timed(_user.SignInAnonymouslyAsync(), "signing in").ConfigureAwait(false);
            }
            catch (Exception e)
            {
                UnityEngine.Debug.LogWarning($"Hypa: sign-in for the circle failed ({Describe(e)}).");
                account = _user.Uid;
            }
            if (string.IsNullOrEmpty(account)) return await UseCircleIdentityAsync(RoomFallbackReasons.NoSignIn).ConfigureAwait(false);

            string reason;
            try
            {
                var token = await Timed(_user.IdTokenAsync(), "fetching the sign-in token").ConfigureAwait(false);
                if (!string.IsNullOrEmpty(token))
                {
                    _identity = RoomIdentity.Own(account, AccountTypeOf(token) ?? _defaultAccountType);
                    _circle = null;
                    return account;
                }
                reason = RoomFallbackReasons.TokenFailed;
            }
            catch (TimeoutException) { reason = RoomFallbackReasons.TokenTimeout; }
            catch (Exception e)
            {
                UnityEngine.Debug.LogWarning($"Hypa: the signed-in user's token can't be used for the circle ({Describe(e)}).");
                reason = RoomFallbackReasons.TokenFailed;
            }
            return await UseCircleIdentityAsync(reason).ConfigureAwait(false);
        }

        /// <summary>
        /// Switches rooms to the signed-in account's circle identity (signing it in, or in again if its saved session is gone) and
        /// returns its uid. <paramref name="reason"/> is one of <see cref="RoomFallbackReasons"/>.
        /// </summary>
        public async Task<string> UseCircleIdentityAsync(string reason)
        {
            var account = _user.Uid;
            var accountType = _identity != null && !_identity.Fallback && _identity.Uid == account ? _identity.AccountType : _defaultAccountType;
            var circle = CircleFor(account);
            await Timed(circle.SignInAnonymouslyAsync(CancellationToken.None), "signing in to the circle").ConfigureAwait(false);
            try { await Timed(circle.GetIdTokenAsync(false, CancellationToken.None), "fetching the circle token").ConfigureAwait(false); }
            catch (Exception e)
            {
                UnityEngine.Debug.LogWarning($"Hypa: the saved circle sign-in is no longer valid ({Describe(e)}); signing in again.");
                circle.SignOut();
                await Timed(circle.SignInAnonymouslyAsync(CancellationToken.None), "signing in to the circle").ConfigureAwait(false);
            }
            var id = RoomIdentity.Circle(circle.UserId, account, accountType, reason);
            _circle = circle;
            _identity = id;
            UnityEngine.Debug.LogWarning("Hypa: the circle uses its own identity: " + id + ".");
            return id.Uid;
        }

        IAuthSession CircleFor(string account)
        {
            var key = account ?? "";
            lock (_lock)
            {
                if (!_circles.TryGetValue(key, out var session)) _circles[key] = session = _newCircle(key);
                return session;
            }
        }

        public Task<string> IdTokenAsync()
        {
            var circle = _circle;
            return UsingCircleIdentity && circle != null ? circle.GetIdTokenAsync(false, CancellationToken.None) : _user.IdTokenAsync();
        }

        public async Task<string> AppCheckTokenAsync()
        {
            try { return await _user.AppCheckTokenAsync().ConfigureAwait(false); }
            catch (Exception e)
            {
                UnityEngine.Debug.LogWarning($"Hypa: no App Check token for the circle ({Describe(e)}); sending without it.");
                return null;
            }
        }

        public Task LinkGoogleAsync() => _user.LinkGoogleAsync();
        public Task LinkAppleAsync() => _user.LinkAppleAsync();

        /// <summary>
        /// The account type from an ID token's <c>firebase.sign_in_provider</c> claim, or null if it can't be read. The token is
        /// decoded here only, never verified (the server does that) and never logged.
        /// </summary>
        public static string AccountTypeOf(string idToken)
        {
            try
            {
                var parts = idToken?.Split('.');
                if (parts == null || parts.Length < 2) return null;
                var payload = parts[1].Replace('-', '+').Replace('_', '/');
                payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
                var claims = JObject.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(payload)));
                var provider = (string)claims["firebase"]?["sign_in_provider"];
                return string.IsNullOrEmpty(provider) ? null : RoomAccountTypes.FromProvider(provider);
            }
            catch (Exception) { return null; }
        }

        async Task Timed(Task task, string what)
        {
            if (await Task.WhenAny(task, Task.Delay(_timeout)).ConfigureAwait(false) != task) throw new TimeoutException(what + " took too long.");
            await task.ConfigureAwait(false);
        }

        async Task<T> Timed<T>(Task<T> task, string what)
        {
            await Timed((Task)task, what).ConfigureAwait(false);
            return task.Result;
        }

        // The error type and Firebase's code only: never a token.
        static string Describe(Exception e) => e is HypaFirebaseException f ? f.StatusCode + " " + f.Message : e.GetType().Name;
    }

    /// <summary>
    /// The circle identities' refresh tokens, one per account, all under <see cref="RestCircleAuth.RefreshKey"/> as a JSON map
    /// (account uid, or "" for no sign-in, to refresh token). One key, so the PlayerPrefs store can read it at start-up.
    /// </summary>
    public sealed class CircleRefreshTokenStore : IRefreshTokenStore
    {
        static readonly object Lock = new object();
        readonly IKeyValueStore _store;
        readonly string _account;

        public CircleRefreshTokenStore(IKeyValueStore store, string account)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _account = account ?? "";
        }

        public string Load() { lock (Lock) return (string)Read()[_account]; }

        public void Save(string refreshToken)
        {
            lock (Lock)
            {
                var all = Read();
                all[_account] = refreshToken;
                _store.Set(RestCircleAuth.RefreshKey, all.ToString(Newtonsoft.Json.Formatting.None));
            }
        }

        public void Clear()
        {
            lock (Lock)
            {
                var all = Read();
                if (all.Remove(_account)) _store.Set(RestCircleAuth.RefreshKey, all.ToString(Newtonsoft.Json.Formatting.None));
            }
        }

        JObject Read()
        {
            var text = _store.Get(RestCircleAuth.RefreshKey);
            if (string.IsNullOrEmpty(text)) return new JObject();
            try { return JToken.Parse(text) as JObject ?? new JObject(); }
            catch (Exception) { return new JObject(); } // unreadable: start again rather than fail the circle
        }
    }
}
