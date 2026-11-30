using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HypaCore.Hybrid;
using HypaFirebase.Rest;
using Newtonsoft.Json.Linq;

namespace HypaFirebase.Tests
{
    /// <summary>The player's own auth, scripted.</summary>
    sealed class FakeUserAuth : IHypaAuth
    {
        public string Uid { get; set; } = "player";
        /// <summary>What sign-in does when nobody is signed in: null leaves Uid null and throws.</summary>
        public string SignsInAs;
        public Func<Task<string>> Token = () => Task.FromResult("player-token");
        public Func<Task<string>> AppCheck = () => Task.FromResult("app-check");
        public int Links;
        public event Action<string> UidChanged;
        public void Change(string uid) { Uid = uid; UidChanged?.Invoke(uid); }
        public Task<string> SignInAnonymouslyAsync()
        {
            if (Uid != null) return Task.FromResult(Uid);
            if (SignsInAs == null) throw new HypaFirebaseException(400, "ADMIN_ONLY_OPERATION");
            Uid = SignsInAs;
            return Task.FromResult(Uid);
        }
        public Task LinkGoogleAsync() { Links++; return Task.CompletedTask; }
        public Task LinkAppleAsync() { Links++; return Task.CompletedTask; }
        public Task<string> IdTokenAsync() => Token();
        public Task<string> AppCheckTokenAsync() => AppCheck();
    }

    /// <summary>One circle session per account, made by <see cref="FakeCircles.New"/>.</summary>
    sealed class FakeCircleSession : IAuthSession
    {
        readonly string _account;
        public string UserId { get; private set; }
        public bool IsSignedIn => UserId != null;
        public bool Dead, FailSignIn;
        public int SignIns, SignOuts;
        public event Action Changed { add { } remove { } }
        public FakeCircleSession(string account) { _account = account; }
        public Task SignInAnonymouslyAsync(CancellationToken ct)
        {
            if (FailSignIn) throw new HypaFirebaseException(400, "OPERATION_NOT_ALLOWED");
            if (UserId == null) { SignIns++; UserId = "circle-" + (_account == "" ? "none" : _account) + "-" + SignIns; Dead = false; }
            return Task.CompletedTask;
        }
        public Task<string> GetIdTokenAsync(bool forceRefresh, CancellationToken ct)
        {
            if (UserId == null) throw new InvalidOperationException("Not signed in.");
            return Dead ? throw new HypaFirebaseException(400, "TOKEN_EXPIRED") : Task.FromResult(UserId + "-token");
        }
        public void SignOut() { SignOuts++; UserId = null; }
    }

    sealed class FakeCircles
    {
        public readonly Dictionary<string, FakeCircleSession> Made = new Dictionary<string, FakeCircleSession>();
        public bool FailSignIn;
        public IAuthSession New(string account)
        {
            var s = new FakeCircleSession(account) { FailSignIn = FailSignIn };
            Made[account] = s;
            return s;
        }
    }

    /// <summary>A Realtime Database over HTTP, in memory, enough for <see cref="RestRoomSync"/>: room creates are refused where a room is.</summary>
    sealed class FakeRtdb : HttpMessageHandler
    {
        public JObject Root = new JObject();
        /// <summary>Tokens answered with 401, as for a token the database will not take.</summary>
        public readonly HashSet<string> RefusedTokens = new HashSet<string>();
        /// <summary>Paths (starts) answered with 401 for everyone.</summary>
        public readonly List<string> RefusedPaths = new List<string>();
        /// <summary>Tokens answered with 503, as for a network that fails.</summary>
        public readonly HashSet<string> BrokenTokens = new HashSet<string>();
        public readonly List<(string Method, string Path, string Token)> Requests = new List<(string, string, string)>();
        public long Now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        readonly object _lock = new object();

        public static FirebaseRestConfig Config => new FirebaseRestConfig("KEY", "demo-hypa", "app", null, "https://db.test");

        public JToken At(string path)
        {
            lock (_lock)
            {
                JToken node = Root;
                foreach (var part in Split(path)) { node = (node as JObject)?[part]; if (node == null) return null; }
                return node;
            }
        }

        public void Seed(string path, JToken value) { lock (_lock) Put(path, value); }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri;
            var path = uri.AbsolutePath.Substring(1);
            path = path.EndsWith(".json") ? path.Substring(0, path.Length - 5) : path;
            var token = Uri.UnescapeDataString(uri.Query.TrimStart('?').Split('&').First(p => p.StartsWith("auth=")).Substring(5));
            var body = request.Content == null ? null : await request.Content.ReadAsStringAsync();
            lock (_lock) Requests.Add((request.Method.Method, path, token));

            if (request.Headers.Accept.Any(a => a.MediaType == "text/event-stream"))
            {
                await Task.Delay(Timeout.Infinite, ct); // a stream with nothing to say, open until the room is left
                throw new OperationCanceledException(ct);
            }
            if (BrokenTokens.Contains(token)) return Reply(HttpStatusCode.ServiceUnavailable, "{\"error\":\"Unavailable\"}");
            if (RefusedTokens.Contains(token) || RefusedPaths.Any(p => path.StartsWith(p))) return Reply(HttpStatusCode.Unauthorized, "{\"error\":\"Permission denied\"}");

            lock (_lock)
            {
                switch (request.Method.Method)
                {
                    case "GET":
                        return Reply(HttpStatusCode.OK, (At(path) ?? JValue.CreateNull()).ToString(Newtonsoft.Json.Formatting.None));
                    case "PUT":
                        var parts = Split(path);
                        if (parts.Length == 2 && parts[0] == "rooms" && At(path) != null) return Reply(HttpStatusCode.Unauthorized, "{\"error\":\"Permission denied\"}");
                        var value = Fill(JToken.Parse(body));
                        Put(path, value);
                        return Reply(HttpStatusCode.OK, value.ToString(Newtonsoft.Json.Formatting.None));
                    case "DELETE":
                        Put(path, null);
                        return Reply(HttpStatusCode.OK, "null");
                    default:
                        return Reply(HttpStatusCode.BadRequest, "{\"error\":\"unsupported\"}");
                }
            }
        }

        JToken Fill(JToken t)
        {
            if (t is JObject o)
            {
                if (o.Count == 1 && (string)o[".sv"] == "timestamp") return new JValue(Now);
                var copy = new JObject();
                foreach (var p in o) copy[p.Key] = Fill(p.Value);
                return copy;
            }
            return t;
        }

        void Put(string path, JToken value)
        {
            var parts = Split(path);
            var node = Root;
            for (var i = 0; i < parts.Length - 1; i++)
            {
                if (!(node[parts[i]] is JObject next)) { if (value == null) return; node[parts[i]] = next = new JObject(); }
                node = next;
            }
            if (value == null || value.Type == JTokenType.Null) node.Remove(parts[parts.Length - 1]);
            else node[parts[parts.Length - 1]] = value;
        }

        static string[] Split(string path) => path.Trim('/').Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
        static HttpResponseMessage Reply(HttpStatusCode status, string json) => new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    static class Jwt
    {
        /// <summary>An unsigned ID token carrying only <c>firebase.sign_in_provider</c> (the auth reads it, never verifies it).</summary>
        public static string WithProvider(string provider)
        {
            string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            var claims = provider == null ? "{\"sub\":\"x\"}" : "{\"sub\":\"x\",\"firebase\":{\"sign_in_provider\":\"" + provider + "\"}}";
            return B64("{\"alg\":\"RS256\"}") + "." + B64(claims) + ".sig";
        }
    }
}
