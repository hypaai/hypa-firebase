using System;
using System.Collections.Generic;
using HypaCore;
using TMPro;
using UnityEngine;

namespace HypaStories
{
    /// <summary>
    /// The story player (the prototype's #play panel): a glass panel just below eye level, in front of you, so the storyteller stays in
    /// view above it. The line being spoken is large, its words lighting up with the voice, with the lines before and after faded.
    /// Progress, previous / play-pause / next and Ask along the bottom. While a question is open the script gives way to the Q&amp;A:
    /// state and mic level, "You asked", the answer in the story's accent colour, and suggested questions (no microphone or no key).
    /// When the story has ended, Try Hypa Translate sits in the panel and opens the translation there.
    /// </summary>
    public sealed class PlayerView : IAskView
    {
        const float W = 0.68f;
        /// <summary>
        /// The panel's height. Taller on a phone: its controls are bigger there (a finger, not a pinch ray), and in the headset's height
        /// they touched the bottom edge and the next line ran into the progress bar. Quest and a desktop browser keep 0.42.
        /// </summary>
        static float H => PhoneUi.Active ? PhoneHeight : 0.42f;
        public const float PhoneHeight = 0.47f;
        /// <summary>On a phone: where the hint's text starts from the panel's left edge, and how wide it is (it ends before skip-back).</summary>
        const float HintPhoneLeft = 0.058f, HintPhoneW = 0.13f;
        public const float Width = W;

        public readonly Transform Root;
        public readonly KitGroup Fade;
        public readonly FollowView Follow;
        /// <summary>Everything on the panel except its hide / show icon: what goes when you hide it. Add panel buttons here.</summary>
        public readonly Transform Body;
        /// <summary>The panel is tucked away, so it doesn't sit in front of the fire; only its show icon is left.</summary>
        public bool Hidden { get; private set; }
        readonly KitButton _hide;
        Vector3 _hideAt;
        readonly TextMeshPro _kicker, _title, _prev, _line, _next, _time, _hint, _state, _question, _answer;
        readonly Transform _lines, _qa;
        readonly KitPanel _fill, _level;
        readonly KitButton _pause, _ask, _sound, _tryOffer;
        readonly KitButton _skipBack, _skipForward;
        readonly TextMeshPro _tip;
        bool _othersQuestion;
        readonly KitIcon _hintIcon;
        readonly List<KitButton> _suggestions = new List<KitButton>();
        readonly Action<string> _pick;
        readonly Action _tryHypa, _askTap;
        bool _asking, _translateOpen, _offer;
        string _cornerLabel;
        StoryInfo _story;
        StoryLanguage _lang;
        string[] _asks = new string[0];
        string _pauseState;
        int _shownWords = -1, _shownLine = -2;
        static readonly Color Unlit = new Color(1f, 0.97f, 0.92f, 0.55f);

        public PlayerView(Transform uiRoot, Action prev, Action pause, Action next, Action tryHypa, Action askTap,
            Action back, Action toggleSound, Action<string> pickQuestion, Action toggleRoom = null)
        {
            _pick = pickQuestion; _tryHypa = tryHypa; _askTap = askTap;
            Root = new GameObject("Player").transform;
            Root.SetParent(uiRoot, false);
            Follow = Root.gameObject.AddComponent<FollowView>();
            // about 24° below the eyes: its top edge stays under the storyteller's head whether you sit or stand
            Follow.Distance = 0.9f; Follow.Height = PhoneUi.Active ? -0.285f : -0.4f; // (a phone's taller panel is raised so its bottom edge stays where it was) Follow.Threshold = 30f;
            Kit.Glass(Root, "Panel", new Vector3(0f, 0f, 0.006f), new Vector2(W, H), 0.04f);

            // header: back, title, sound
            var phone = PhoneUi.Active;
            float corner = phone ? 0.08f : 0.056f;
            Kit.Button(Root, new Vector3(-W / 2f + (phone ? 0.06f : 0.05f), H / 2f - 0.05f, 0f), new Vector2(corner, corner), null, "arrow-left", KitStyle.Ghost, back);
            _sound = Kit.Button(Root, new Vector3(W / 2f - (phone ? 0.06f : 0.05f), H / 2f - 0.05f, 0f), new Vector2(corner, corner), null, "volume-2", KitStyle.Ghost, toggleSound);
            _kicker = Kit.Text(Root, "", 0.0115f, new Vector3(0f, H / 2f - 0.036f, 0f), new Vector2(0.46f, 0.02f), KitTheme.Ember, TextAlignmentOptions.Center, KitFont.UiBold);
            _kicker.characterSpacing = 14f;
            _title = Kit.Text(Root, "", 0.026f, new Vector3(0f, H / 2f - 0.064f, 0f), new Vector2(0.46f, 0.035f), KitTheme.Paper, TextAlignmentOptions.Center, KitFont.Serif, 12, false);
            Kit.Panel(Root, "Rule", new Vector3(0f, H / 2f - 0.095f, 0.002f), new Vector2(W - 0.08f, 0.0012f), 0.0006f,
                KitTheme.Hairline, KitTheme.Hairline, KitTheme.Clear, 11, 0f);

            // the script
            _lines = new GameObject("Lines").transform;
            _lines.SetParent(Root, false);
            _prev = Kit.Text(_lines, "", 0.019f, new Vector3(0f, 0.065f, 0f), new Vector2(0.58f, 0.03f), KitTheme.Faint, TextAlignmentOptions.Bottom, KitFont.SerifItalic);
            _line = Kit.Text(_lines, "", 0.034f, new Vector3(0f, 0.005f, 0f), new Vector2(0.6f, 0.09f), KitTheme.Paper, TextAlignmentOptions.Center, KitFont.Serif);
            _next = Kit.Text(_lines, "", 0.019f, new Vector3(0f, -0.058f, 0f), new Vector2(0.58f, 0.03f), KitTheme.Faint, TextAlignmentOptions.Top, KitFont.SerifItalic);

            // the question
            _qa = new GameObject("Q&A").transform;
            _qa.SetParent(Root, false);
            Kit.Icon(_qa, "mic", new Vector3(0f, 0.1f, 0f), 0.022f, KitTheme.Ember);
            _state = Kit.Text(_qa, "", 0.016f, new Vector3(0f, 0.074f, 0f), new Vector2(0.58f, 0.025f), KitTheme.Dim, TextAlignmentOptions.Center, KitFont.UiBold);
            _level = Kit.Panel(_qa, "Level", new Vector3(0f, 0.058f, 0f), new Vector2(0.002f, 0.004f), 0.002f, KitTheme.Ember, KitTheme.Ember, KitTheme.Clear, 12, 0f);
            _question = Kit.Text(_qa, "", 0.016f, new Vector3(0f, 0.036f, 0f), new Vector2(0.58f, 0.03f), KitTheme.Dim, TextAlignmentOptions.Center, KitFont.Ui);
            _answer = Kit.Text(_qa, "", 0.03f, new Vector3(0f, -0.01f, 0f), new Vector2(0.6f, 0.07f), KitTheme.Ember, TextAlignmentOptions.Center, KitFont.Serif);
            for (var i = 0; i < 3; i++)
            {
                KitButton b = null;
                b = Kit.Button(_qa, new Vector3((i - 1) * 0.212f, -0.012f, 0f), new Vector2(0.204f, 0.048f), "…", null, KitStyle.Ghost,
                    () => { if (!string.IsNullOrEmpty(b.Label.text)) _pick(b.Label.text); }, null, 0.0122f);
                // questions run long (French, Spanish): two lines, shrinking if they still don't fit
                b.Label.textWrappingMode = TextWrappingModes.Normal;
                b.Label.enableAutoSizing = true;
                b.Label.fontSizeMax = b.Label.fontSize;
                b.Label.fontSizeMin = b.Label.fontSize * 0.75f;
                b.Label.lineSpacing = -20f;
                _suggestions.Add(b);
            }

            // progress
            var y = -H / 2f + 0.105f;
            Kit.Panel(Root, "Track", new Vector3(0f, y, 0.002f), new Vector2(W - 0.1f, 0.006f), 0.003f,
                new Color(1f, 1f, 1f, 0.12f), new Color(1f, 1f, 1f, 0.12f), KitTheme.Clear, 11, 0f);
            _fill = Kit.Panel(Root, "Fill", new Vector3(0f, y, 0f), new Vector2(0.01f, 0.006f), 0.003f, KitTheme.Ember, KitTheme.EmberDeep, KitTheme.Clear, 12, 0f);
            _time = Kit.Text(Root, "", 0.0115f, new Vector3(W / 2f - 0.1f, y + (phone ? 0.018f : -0.017f), 0f), new Vector2(0.15f, 0.02f), KitTheme.Dim, TextAlignmentOptions.Right);

            // transport, Ask, and the raise-a-hand hint. On a phone the row sits below the progress bar, and Ask stays clear of the time.
            var cy = -H / 2f + (phone ? 0.045f : 0.052f);
            float skip = phone ? 0.08f : 0.056f, pauseS = phone ? 0.09f : 0.07f, gap = phone ? 0.1f : 0.075f;
            _skipBack = Kit.Button(Root, new Vector3(-gap, cy, 0f), new Vector2(skip, skip), null, "skip-back", KitStyle.Ghost, prev);
            _pause = Kit.Button(Root, new Vector3(0f, cy, 0f), new Vector2(pauseS, pauseS), null, "pause", KitStyle.Primary, pause);
            _skipForward = Kit.Button(Root, new Vector3(gap, cy, 0f), new Vector2(skip, skip), null, "skip-forward", KitStyle.Ghost, next);
            // why a disabled control does nothing (a guest in a Story Circle), just above the progress bar
            _tip = Kit.Text(Root, "", 0.0145f, new Vector3(0f, -H / 2f + 0.127f, 0f), new Vector2(0.44f, 0.022f), KitTheme.Ember, TextAlignmentOptions.Center, KitFont.UiBold);
            // made with the longest word it shows ("Speak", while translating) so the label never runs into the icon
            _ask = Kit.Button(Root, new Vector3(W / 2f - 0.1f, cy, 0f), new Vector2(0.14f, phone ? 0.064f : 0.056f), "Speak", "mic", KitStyle.Primary, () => _askTap(), null, phone ? 0.022f : 0.02f);
            _ask.SetLabel("Ask");
            // only at the end of a campfire story: opens Hypa Translate in this same panel. A panel made without it (the hut's)
            // has no such button at all
            if (tryHypa != null)
            {
                _tryOffer = Kit.Button(Root, new Vector3(0f, -0.074f, -0.012f), new Vector2(0.36f, 0.04f), "Try Hypa Translate", "languages", KitStyle.Primary, () => _tryHypa(), null, 0.015f);
                _tryOffer.gameObject.SetActive(false);
            }
            // on a phone the hint is narrower, so "Circle ABCDE · raise a hand to ask" wraps before the bigger skip-back button
            _hintIcon = Kit.Icon(Root, "hand", new Vector3(-W / 2f + (phone ? 0.04f : 0.05f), cy, 0f), 0.024f, KitTheme.Dim);
            _hint = Kit.Text(Root, "", 0.0145f, phone ? new Vector3(-W / 2f + HintPhoneLeft + HintPhoneW / 2f, cy, 0f) : new Vector3(-W / 2f + 0.145f, cy, 0f),
                new Vector2(phone ? HintPhoneW : 0.16f, 0.05f), KitTheme.Dim, TextAlignmentOptions.Left);

            // 3K: below the panel, so it never crowds the transport. "In my room" brings the fire into your real room; again, back to the forest.
            if (toggleRoom != null)
            {
                // made with the longer of its two labels: Kit sizes the label beside the icon once, so "Back to the forest" ran into the house
                _room = Kit.Button(Root, new Vector3(0f, -H / 2f - (phone ? 0.062f : 0.05f), 0f), new Vector2(0.3f, 0.052f), BackToForest, "house", KitStyle.Ghost, toggleRoom, null, 0.017f);
                _room.SetLabel(InMyRoom);
            }

            // everything so far goes into the body, so one switch hides the whole panel and leaves only its show icon
            Body = new GameObject("Body").transform;
            Body.SetParent(Root, false);
            var parts = new List<Transform>();
            foreach (Transform c in Root) if (c != Body) parts.Add(c);
            foreach (var c in parts) c.SetParent(Body, false);
            // hide: a small tab on the panel's top edge, clear of the title; shown again from the same tab low down, where the
            // panel's lower edge was, out of the fire's way
            _hideAt = new Vector3(0f, H / 2f + 0.012f, -0.002f);
            _hide = Kit.Button(Root, _hideAt, Vector2.one * (phone ? 0.07f : 0.046f), null, "chevron-down", KitStyle.Ghost, () => SetHidden(!Hidden));

            Fade = Root.gameObject.AddComponent<KitGroup>();
            SetState(AskState.Idle, "");
            Fade.Refresh();
        }

        /// <summary>Hides the panel (only a small show icon stays, low and out of the fire's way) or brings it back.</summary>
        public void SetHidden(bool hidden)
        {
            if (hidden == Hidden) return;
            Hidden = hidden;
            Body.gameObject.SetActive(!hidden);
            _hide.transform.localPosition = hidden ? new Vector3(0f, -H / 2f + 0.035f, 0f) : _hideAt;
            if (_hide.Icon != null) _hide.Icon.transform.localRotation = Quaternion.Euler(0f, 0f, hidden ? 180f : 0f); // a chevron up: show
            _hide.Style = hidden ? KitStyle.Primary : KitStyle.Ghost; // solid while it's all there is, so it shows against the fire
            _hide.Selected = false;
            Fade.Refresh();
        }

        /// <summary>Something new is waiting on a hidden panel (the story ended: Try Hypa, or a game): its show icon glows.</summary>
        public void Nudge(bool on) { if (Hidden || !on) _hide.Selected = on && Hidden; }

        public void Load(StoryInfo story, StoryLanguage lang)
        {
            _story = story; _lang = lang;
            SetHidden(false); // a new story starts with its panel showing
            _kicker.text = story.Eyebrow.ToUpperInvariant(); _kicker.color = story.Accent;
            _title.text = story.Title.Replace('\n', ' ');
            _answer.color = story.Accent;
            _prev.text = _next.text = _line.text = "";
            _shownLine = -2; _shownWords = -1;
            SetProgress(0f, 0f);
            SetPauseLabel("Pause");
            SetNote("");
            Fade.Refresh();
        }

        string Line(int i)
        {
            var caps = _story?.Timeline?.Captions;
            return caps != null && i >= 0 && i < caps.Length ? caps[i].TextFor(_lang.Code) : "";
        }

        /// <summary>The words of line <paramref name="index"/> light up in step with the story clock (a pure function of it).</summary>
        public void ShowLine(int index, float T)
        {
            var caps = _story.Timeline.Captions;
            var text = Line(Mathf.Max(index, 0));
            var lit = index < 0 ? 0 : StoryDirector.WordsShown(caps[index], T, StoryUi.WordCount(text));
            if (index == _shownLine && lit == _shownWords) return;
            if (index != _shownLine)
            {
                _prev.text = Line(index - 1);
                _next.text = Line(Mathf.Max(index, 0) + 1);
            }
            _shownLine = index; _shownWords = lit;
            _line.text = StoryUi.Reveal(text, lit, 0, KitTheme.Paper, Unlit);
        }

        public void SetProgress(float T, float duration)
        {
            var k = duration > 0f ? Mathf.Clamp01(T / duration) : 0f;
            var full = W - 0.1f;
            var w = Mathf.Max(full * k, 0.006f);
            _fill.transform.localPosition = new Vector3(-full / 2f + w / 2f, _fill.transform.localPosition.y, 0f);
            _fill.Resize(new Vector2(w, 0.006f));
            _time.text = duration > 0f ? $"{Fmt(T)} / {Fmt(duration)}" : "";
        }

        static string Fmt(float s) => $"{Mathf.FloorToInt(s / 60f)}:{Mathf.FloorToInt(s % 60f):00}";

        /// <summary>
        /// Play/pause and skipping, on or off. Off for a guest in a Story Circle: the host leads, and the guest hears the story
        /// where the host is.
        /// </summary>
        public void SetTransport(bool enabled)
        {
            _pause.Interactable = enabled;
            _skipBack.Interactable = enabled;
            _skipForward.Interactable = enabled;
        }

        public bool TransportEnabled => _pause.Interactable;

        /// <summary>
        /// The Ask button, on or off. Off in a Story Circle while another player's question is on: one question at a time, so Hypa is
        /// never asked twice for the same moment of the story.
        /// </summary>
        public void SetAskEnabled(bool enabled) => _ask.Interactable = enabled;

        public bool AskEnabled => _ask.Interactable;

        /// <summary>What a tap on the disabled Ask button does (shows who is asking, with <see cref="ShowTip"/>).</summary>
        public void SetAskBlocked(Action blocked) => _ask.OnBlocked = blocked;

        /// <summary>What a tap on a disabled play/pause or skip does (shows why, with <see cref="ShowTip"/>).</summary>
        public void SetTransportBlocked(Action blocked)
        {
            _pause.OnBlocked = blocked;
            _skipBack.OnBlocked = blocked;
            _skipForward.OnBlocked = blocked;
        }

        /// <summary>A short line above the controls (empty hides it).</summary>
        public void ShowTip(string text) => _tip.text = text ?? "";
        public string Tip => _tip.text;

        /// <summary>
        /// Another player's question in a Story Circle: the Q&amp;A shows on this device too, with who asked. The question itself
        /// stays on the asker's device (the room never carries it); the answer appears here as it is spoken.
        /// </summary>
        public void ShowOthersQuestion(string name, bool answering)
        {
            var who = string.IsNullOrWhiteSpace(name) ? "Your friend" : name;
            _othersQuestion = true;
            _othersAnswering = answering;
            SetState(answering ? AskState.Answering : AskState.Thinking, answering ? who + " asked a question" : who + " is asking…");
            _question.text = answering ? "Answering " + who : "Listening to " + who;
            if (!answering) _answer.text = "";
            // their answer being spoken here can be skipped (this device's sentence only); while they are still asking there is nothing to skip
            if (!_translateOpen) SetCorner(answering ? "Skip" : "Ask", answering ? "skip-forward" : "mic");
        }

        /// <summary>The other player's question is over: back to the story.</summary>
        public void EndOthersQuestion()
        {
            if (!_othersQuestion) return;
            _othersQuestion = false;
            _othersAnswering = false;
            SetState(AskState.Idle, "");
            _question.text = "";
            _answer.text = "";
        }

        public bool ShowingOthersQuestion => _othersQuestion;

        /// <summary>Another player's answer is being spoken here: the corner button reads Skip and skips the sentence being said.</summary>
        public bool OthersAnswering => _othersQuestion && _othersAnswering;
        bool _othersAnswering;

        /// <summary>"Pause" / "Resume" / "Replay": the big round button shows pause, play or replay.</summary>
        public void SetPauseLabel(string s)
        {
            if (s == _pauseState) return;
            _pauseState = s;
            _pause.SetIcon(s == "Pause" ? "pause" : s == "Replay" ? "rotate-ccw" : "play");
        }

        /// <summary>Whether this panel offers Try Hypa at all (the campfire's does; the hut's doesn't).</summary>
        public bool OffersTry => _tryOffer != null;

        /// <summary>The end-of-story button. Hidden while a question or the translation is open. Nothing on a panel without it.</summary>
        public void SetTryOffer(bool on)
        {
            if (_tryOffer == null) return;
            Nudge(on);
            _offer = on;
            _tryOffer.gameObject.SetActive(on && !_translateOpen && !_asking);
        }

        /// <summary>The translation is open in this panel: the script steps aside and the corner button speaks.</summary>
        public void SetTranslateOpen(bool on)
        {
            if (on) SetHidden(false);
            _translateOpen = on;
            _lines.gameObject.SetActive(!on && !_asking);
            _tryOffer?.gameObject.SetActive(!on && _offer && !_asking);
            if (on) SetCorner("Speak", "mic");
            else if (!_asking) SetCorner("Ask", "mic");
        }

        /// <summary>The corner button's words, while translating (Speak / Done).</summary>
        public void SetCorner(string label, string icon)
        {
            if (label == _cornerLabel) return;
            _cornerLabel = label;
            _ask.SetLabel(label);
            _ask.SetIcon(icon);
        }

        public void SetSound(bool muted) => _sound.SetIcon(muted ? "volume-x" : "volume-2");

        const string InMyRoom = "In my room", BackToForest = "Back to the forest";
        KitButton _room;

        /// <summary>The room button shows where you are: lit and "Back to the forest" while the camp is in your room.</summary>
        public void SetRoom(bool inRoom)
        {
            if (_room == null) return;
            _room.SetLabel(inRoom ? BackToForest : InMyRoom);
            _room.Style = inRoom ? KitStyle.Primary : KitStyle.Ghost; // solid ember in the room: a ghost button vanishes against the fire's glow
            _room.Selected = inRoom;
        }

        /// <summary>The hint beside the transport (default: raise a hand to ask). Empty restores the default.</summary>
        public void SetNote(string s)
        {
            _hint.text = string.IsNullOrEmpty(s) ? "Raise a hand to ask" : s;
            _hintIcon.SetIcon(Kit.IconTex(string.IsNullOrEmpty(s) ? "hand" : "message-circle-question-mark"));
        }

        // ---------- IAskView ----------

        public void SetState(AskState state, string text)
        {
            var asking = state != AskState.Idle;
            if (asking && Body != null) SetHidden(false); // a question: the Q&A shows
            _asking = asking;
            _lines.gameObject.SetActive(!asking && !_translateOpen);
            _qa.gameObject.SetActive(asking);
            _tryOffer?.gameObject.SetActive(!asking && !_translateOpen && _offer);
            _state.text = text ?? "";
            var listening = state == AskState.Listening || state == AskState.Interrupt;
            _level.gameObject.SetActive(state == AskState.Listening);
            var qs = listening ? _asks : new string[0];
            for (var i = 0; i < _suggestions.Count; i++)
            {
                var on = i < qs.Length;
                _suggestions[i].gameObject.SetActive(on);
                if (on) _suggestions[i].SetLabel(qs[i]);
            }
            _answer.gameObject.SetActive(!listening);
            if (!_translateOpen)
                SetCorner(state == AskState.Listening ? "Done" : asking ? "Skip" : "Ask",
                    state == AskState.Listening ? "check" : asking ? "skip-forward" : "mic");
            if (!asking) SetLevel(0f);
        }

        public void SetLevel(float level01)
        {
            var w = Mathf.Max(0.002f, 0.16f * Mathf.Clamp01(level01));
            _level.Resize(new Vector2(w, 0.004f));
        }

        public void SetQuestion(string text) => _question.text = text;
        public void SetAnswer(string text) => _answer.text = text;
        public void SetSuggestions(string[] questions) => _asks = questions ?? new string[0];
    }
}
