using System;
using UnityEngine;

namespace HypaCore.Offline
{
    /// <summary>
    /// Reports whether the device currently has network connectivity and raises <see cref="OnlineChanged"/> on transitions.
    /// </summary>
    public interface INetworkMonitor
    {
        bool IsOnline { get; }
        event Action<bool> OnlineChanged;
    }

    /// <summary>
    /// Unity-backed connectivity monitor. Reads <see cref="Application.internetReachability"/> and, on WebGL, also accepts
    /// browser <c>online</c>/<c>offline</c> events via <see cref="SetBrowserOnline"/>. Polls periodically while playing and
    /// notifies subscribers only when the effective online state transitions.
    /// </summary>
    public sealed class UnityNetworkMonitor : INetworkMonitor
    {
        readonly Func<NetworkReachability> _reachability;
        bool? _browserOnline;
        bool _isOnline;
        NetworkMonitorRunner _runner;

        public bool IsOnline => _isOnline;
        public event Action<bool> OnlineChanged;

        public UnityNetworkMonitor(Func<NetworkReachability> reachabilityProvider = null)
        {
            _reachability = reachabilityProvider ?? (() => Application.internetReachability);
            _isOnline = ComputeOnline();
        }

        /// <summary>
        /// Hook for WebGL JS <c>window.online</c>/<c>window.offline</c> events (or editor simulation).
        /// Immediately updates <see cref="IsOnline"/> and fires <see cref="OnlineChanged"/> on transition.
        /// </summary>
        public void SetBrowserOnline(bool online)
        {
            _browserOnline = online;
            Poll();
        }

        /// <summary>Clears any browser online/offline override so reachability is read from Unity alone.</summary>
        public void ClearBrowserOverride()
        {
            _browserOnline = null;
            Poll();
        }

        /// <summary>Re-evaluates connectivity and raises <see cref="OnlineChanged"/> if the state changed.</summary>
        public bool Poll()
        {
            var next = ComputeOnline();
            if (next == _isOnline) return false;
            _isOnline = next;
            OnlineChanged?.Invoke(_isOnline);
            return true;
        }

        /// <summary>Ensures a lightweight background runner polls connectivity while the app is playing.</summary>
        public void EnsurePolling(float intervalSeconds = 1f)
        {
            if (!Application.isPlaying || _runner != null) return;
            var go = new GameObject("HypaNetworkMonitor") { hideFlags = HideFlags.HideAndDontSave };
            UnityEngine.Object.DontDestroyOnLoad(go);
            _runner = go.AddComponent<NetworkMonitorRunner>();
            _runner.Init(this, intervalSeconds);
        }

        /// <summary>Stops and destroys the background polling runner if one was started.</summary>
        public void StopPolling()
        {
            if (_runner == null) return;
            var go = _runner.gameObject;
            _runner = null;
            if (go != null) UnityEngine.Object.Destroy(go);
        }

        bool ComputeOnline()
        {
            var reachable = _reachability() != NetworkReachability.NotReachable;
            return _browserOnline.HasValue ? (_browserOnline.Value && reachable) : reachable;
        }
    }

    sealed class NetworkMonitorRunner : MonoBehaviour
    {
        UnityNetworkMonitor _monitor;
        float _interval = 1f;
        float _nextPoll;

        internal void Init(UnityNetworkMonitor monitor, float intervalSeconds)
        {
            _monitor = monitor;
            _interval = Mathf.Max(0.2f, intervalSeconds);
            _nextPoll = Time.unscaledTime + _interval;
        }

        /// <summary>Optional SendMessage target for WebGL JS bridges ("1"/"true" = online, anything else = offline).</summary>
        public void OnBrowserOnline(string value)
        {
            if (_monitor == null) return;
            var online = string.Equals(value, "1", StringComparison.Ordinal)
                || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
            _monitor.SetBrowserOnline(online);
        }

        void Update()
        {
            if (_monitor == null || Time.unscaledTime < _nextPoll) return;
            _nextPoll = Time.unscaledTime + _interval;
            _monitor.Poll();
        }
    }

    /// <summary>
    /// Deterministic <see cref="INetworkMonitor"/> for unit tests and editor offline simulation.
    /// </summary>
    public sealed class FakeNetworkMonitor : INetworkMonitor
    {
        bool _isOnline;

        public bool IsOnline => _isOnline;
        public event Action<bool> OnlineChanged;

        public FakeNetworkMonitor(bool initialOnline = true)
        {
            _isOnline = initialOnline;
        }

        /// <summary>Transitions connectivity state. Raises <see cref="OnlineChanged"/> only if the value actually changes.</summary>
        public void SetOnline(bool online)
        {
            if (_isOnline == online) return;
            _isOnline = online;
            OnlineChanged?.Invoke(_isOnline);
        }
    }

    /// <summary>
    /// Global access point for the active <see cref="INetworkMonitor"/>.
    /// </summary>
    public static class NetworkMonitor
    {
        static INetworkMonitor _current;

        public static INetworkMonitor Current => _current ?? (_current = CreateDefault());

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void InitializeOnLoad() => _ = Current;

        /// <summary>Replaces <see cref="Current"/> (e.g. with a <see cref="FakeNetworkMonitor"/> in tests). Pass null to restore default.</summary>
        public static void Override(INetworkMonitor monitor) => _current = monitor;

        /// <summary>Convenience bridge for WebGL JS online/offline events when <see cref="Current"/> is a <see cref="UnityNetworkMonitor"/>.</summary>
        public static void SetBrowserOnline(bool online)
        {
            if (Current is UnityNetworkMonitor unity) unity.SetBrowserOnline(online);
        }

        static INetworkMonitor CreateDefault()
        {
            var monitor = new UnityNetworkMonitor();
            if (Application.isPlaying) monitor.EnsurePolling();
            return monitor;
        }
    }
}
