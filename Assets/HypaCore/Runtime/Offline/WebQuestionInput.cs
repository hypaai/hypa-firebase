using System;
using UnityEngine;

namespace HypaCore.Offline
{
    /// <summary>
    /// WebGL HTML text input overlay for asking questions when offline (or when voice capture is unavailable on Web).
    /// Non-WebGL platforms default to <see cref="NoWebQuestionInput"/>.
    /// </summary>
    public interface IWebQuestionInput
    {
        bool Supported { get; }
        void Show(string placeholder, Action<string> onSubmit);
        void Hide();
    }

    /// <summary>Global access point for the active <see cref="IWebQuestionInput"/>.</summary>
    public static class WebQuestionInput
    {
        static IWebQuestionInput _override;
        static IWebQuestionInput _default;

        public static IWebQuestionInput Current => _override ?? (_default ??= CreateDefault());

        /// <summary>Replace the active web question input (pass null to restore the platform default).</summary>
        public static void Override(IWebQuestionInput input) => _override = input;

        static IWebQuestionInput CreateDefault()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            return new WebGlQuestionInput();
#else
            return new NoWebQuestionInput();
#endif
        }
    }

    /// <summary>No-op implementation for native platforms and the Unity Editor.</summary>
    public sealed class NoWebQuestionInput : IWebQuestionInput
    {
        public bool Supported => false;
        public void Show(string placeholder, Action<string> onSubmit) { }
        public void Hide() { }
    }

    /// <summary>In-memory fake for EditMode tests.</summary>
    public sealed class FakeWebQuestionInput : IWebQuestionInput
    {
        Action<string> _onSubmit;

        public bool Supported { get; set; } = true;
        public bool IsVisible { get; private set; }
        public string LastPlaceholder { get; private set; }
        public int ShowCount { get; private set; }
        public int HideCount { get; private set; }

        public void Show(string placeholder, Action<string> onSubmit)
        {
            if (!Supported) return;
            ShowCount++;
            LastPlaceholder = placeholder;
            _onSubmit = onSubmit;
            IsVisible = true;
        }

        public void Hide()
        {
            HideCount++;
            IsVisible = false;
            _onSubmit = null;
        }

        /// <summary>Simulate the user typing a question and pressing Enter / Send.</summary>
        public void SimulateSubmit(string text)
        {
            if (!IsVisible) return;
            var cb = _onSubmit;
            IsVisible = false;
            _onSubmit = null;
            var trimmed = text?.Trim();
            if (!string.IsNullOrEmpty(trimmed)) cb?.Invoke(trimmed);
        }

        /// <summary>Simulate the user pressing Escape to dismiss the overlay.</summary>
        public void SimulateCancel()
        {
            if (!IsVisible) return;
            IsVisible = false;
            _onSubmit = null;
        }
    }

#if UNITY_WEBGL && !UNITY_EDITOR
    internal sealed class WebQuestionInputRunner : MonoBehaviour
    {
        public const string ObjectName = "HypaWebQuestionInputRunner";
        static WebQuestionInputRunner _instance;
        Action<string> _onSubmit;

        public static WebQuestionInputRunner Ensure()
        {
            if (_instance != null) return _instance;
            var go = new GameObject(ObjectName);
            go.hideFlags = HideFlags.HideAndDontSave;
            DontDestroyOnLoad(go);
            _instance = go.AddComponent<WebQuestionInputRunner>();
            return _instance;
        }

        public void Bind(Action<string> onSubmit) => _onSubmit = onSubmit;
        public void Clear() => _onSubmit = null;

        public void OnWebQuestionSubmitted(string text)
        {
            WebGLInput.captureAllKeyboardInput = true;
            var cb = _onSubmit;
            _onSubmit = null;
            var trimmed = text?.Trim();
            if (!string.IsNullOrEmpty(trimmed)) cb?.Invoke(trimmed);
        }

        public void OnWebQuestionCancelled(string _)
        {
            WebGLInput.captureAllKeyboardInput = true;
            _onSubmit = null;
        }
    }

    /// <summary>WebGL implementation backed by <c>Assets/Plugins/WebGL/HypaWebQuestionInput.jslib</c>.</summary>
    public sealed class WebGlQuestionInput : IWebQuestionInput
    {
        [System.Runtime.InteropServices.DllImport("__Internal")]
        static extern void HypaWebQuestionInput_Show(string gameObjectName, string placeholder);

        [System.Runtime.InteropServices.DllImport("__Internal")]
        static extern void HypaWebQuestionInput_Hide();

        public bool Supported => true;

        public void Show(string placeholder, Action<string> onSubmit)
        {
            WebGLInput.captureAllKeyboardInput = false;
            var runner = WebQuestionInputRunner.Ensure();
            runner.Bind(onSubmit);
            HypaWebQuestionInput_Show(WebQuestionInputRunner.ObjectName, placeholder ?? "Ask the storyteller…");
        }

        public void Hide()
        {
            WebGLInput.captureAllKeyboardInput = true;
            WebQuestionInputRunner.Ensure().Clear();
            HypaWebQuestionInput_Hide();
        }
    }
#endif
}
