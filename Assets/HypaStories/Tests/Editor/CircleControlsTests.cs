using System;
using HypaCore;
using NUnit.Framework;
using UnityEngine;

namespace HypaStories.Tests
{
    /// <summary>
    /// In a Story Circle: a guest's dimmed play/pause and skip say why when tapped, and another player's question shows on this
    /// device too, with who asked (never the question itself).
    /// </summary>
    public class CircleControlsTests
    {
        GameObject _ui;
        PlayerView _player;
        int _prev, _pause, _next, _blocked, _asked;

        [SetUp] public void SetUp()
        {
            // as SpiritBoxingTests: the project's assets with no icon textures (setting one makes a material, an error in edit mode)
            var assets = UnityEngine.Object.Instantiate(UnityEditor.AssetDatabase.LoadAssetAtPath<StoryAssets>("Assets/HypaStories/StoryAssets.asset"));
            assets.icons = new Texture2D[0];
            Kit.Init(assets);
            _ui = new GameObject("UI");
            _prev = _pause = _next = _blocked = _asked = 0;
            _player = new PlayerView(_ui.transform, () => _prev++, () => _pause++, () => _next++, null, () => _asked++, () => { }, () => { }, q => { });
            _player.SetTransportBlocked(() => _blocked++);
        }

        [TearDown] public void TearDown() => UnityEngine.Object.DestroyImmediate(_ui);

        static void Pinch(KitButton b, PinchKind k = PinchKind.Short) => b.Target.OnPinch(k);

        KitButton[] Transport()
        {
            // the three transport buttons are the ones SetTransport disables
            _player.SetTransport(false);
            var off = Array.FindAll(_ui.GetComponentsInChildren<KitButton>(true), b => !b.Interactable);
            _player.SetTransport(true);
            return off;
        }

        [Test] public void AGuestsTransport_IsDisabled_AndATapSaysWhy_InsteadOfActing()
        {
            var buttons = Transport();
            Assert.AreEqual(3, buttons.Length, "back, play/pause and next");
            _player.SetTransport(false);
            Assert.IsFalse(_player.TransportEnabled);
            foreach (var b in buttons) Pinch(b);
            Assert.AreEqual(3, _blocked, "each tap shows the 'only the host' tooltip");
            Assert.AreEqual(0, _prev + _pause + _next, "and moves nothing");
            Pinch(buttons[0], PinchKind.Long);
            Assert.AreEqual(4, _blocked, "a long press too");
            Pinch(buttons[0], PinchKind.None);
            Assert.AreEqual(4, _blocked, "no press, no tooltip");
        }

        [Test] public void TheHostsTransport_Works_AndNeverShowsTheTooltip()
        {
            var buttons = Transport();
            foreach (var b in buttons) Pinch(b);
            Assert.AreEqual(0, _blocked);
            Assert.AreEqual(3, _prev + _pause + _next);
        }

        [Test] public void TheAskButton_IsDisabledWhileAFriendAsks_AndATapSaysWhy_InsteadOfAsking()
        {
            var busy = 0;
            _player.SetAskBlocked(() => busy++);
            var ask = Array.Find(_ui.GetComponentsInChildren<KitButton>(true), b => b.Label != null && b.Label.text == "Ask");
            Assert.IsNotNull(ask);
            Assert.IsTrue(_player.AskEnabled);

            _player.SetAskEnabled(false);
            Assert.IsFalse(_player.AskEnabled);
            Pinch(ask);
            Assert.AreEqual(1, busy, "the tap says who is asking");
            Assert.AreEqual(0, _asked, "and asks nothing");

            _player.SetAskEnabled(true);
            Pinch(ask);
            Assert.AreEqual(1, busy, "enabled again: no tooltip");
            Assert.AreEqual(1, _asked, "and it asks");
        }

        [Test] public void AFriendsAnswerBeingSpoken_CanBeSkippedHere_ButWhileTheyAreAskingThereIsNothingToSkip()
        {
            _player.ShowOthersQuestion("Ada", answering: false);
            Assert.IsFalse(_player.OthersAnswering);
            Assert.IsNotNull(Array.Find(_ui.GetComponentsInChildren<KitButton>(true), b => b.Label != null && b.Label.text == "Ask"));

            _player.ShowOthersQuestion("Ada", answering: true);
            Assert.IsTrue(_player.OthersAnswering);
            var skip = Array.Find(_ui.GetComponentsInChildren<KitButton>(true), b => b.Label != null && b.Label.text == "Skip");
            Assert.IsNotNull(skip, "the corner button reads Skip while their answer is spoken");
            Pinch(skip);
            Assert.AreEqual(1, _asked, "a tap reaches the app (which skips the sentence being said)");

            _player.EndOthersQuestion();
            Assert.IsFalse(_player.OthersAnswering);
            Assert.IsNotNull(Array.Find(_ui.GetComponentsInChildren<KitButton>(true), b => b.Label != null && b.Label.text == "Ask"), "and back to Ask");
        }

        [Test] public void TheTooltip_ShowsAndClears()
        {
            _player.ShowTip("Only the host can control the story");
            Assert.AreEqual("Only the host can control the story", _player.Tip);
            _player.ShowTip(null);
            Assert.AreEqual("", _player.Tip);
        }

        [Test] public void AFriendsQuestion_ShowsHere_WithWhoAsked()
        {
            _player.ShowOthersQuestion("Ada", answering: false);
            Assert.IsTrue(_player.ShowingOthersQuestion);
            StringAssert.Contains("Ada is asking", Text("State"));
            _player.ShowOthersQuestion("Ada", answering: true);
            _player.SetAnswer("The drum was a gift.");
            StringAssert.Contains("Ada asked a question", Text("State"));
            Assert.AreEqual("The drum was a gift.", Text("Answer"));
            _player.EndOthersQuestion();
            Assert.IsFalse(_player.ShowingOthersQuestion);
            Assert.AreEqual("", Text("Answer"));
        }

        [Test] public void AFriendWithNoName_IsYourFriend()
        {
            _player.ShowOthersQuestion("  ", answering: false);
            StringAssert.Contains("Your friend is asking", Text("State"));
        }

        [Test] public void EndingWhenNoFriendsQuestionIsOn_LeavesTheOwnQuestionAlone()
        {
            _player.SetState(HypaStories.AskState.Thinking, "Thinking…");
            _player.EndOthersQuestion();
            Assert.AreEqual("Thinking…", Text("State"), "this device's own question keeps the panel");
        }

        [Test] public void TheQuestionItself_IsNeverShownForAFriend()
        {
            _player.SetQuestion("You: “why the drum?”");
            _player.ShowOthersQuestion("Ada", answering: true);
            StringAssert.DoesNotContain("drum", Text("Question"), "the room never carries another player's question");
        }

        /// <summary>One of PlayerView's Q&amp;A texts (state, question, answer).</summary>
        string Text(string which)
        {
            var field = typeof(PlayerView).GetField("_" + which.ToLowerInvariant(), System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            return ((TMPro.TextMeshPro)field.GetValue(_player)).text;
        }
    }
}
