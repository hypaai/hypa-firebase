using HypaCore;
using NUnit.Framework;
using UnityEngine;

namespace HypaStories.Tests
{
    /// <summary>
    /// Phones scale every panel up (<see cref="PhoneUi.Panel"/>) and raise the campfire's row, so panels placed for the headset met:
    /// the Story Circle card over the row, the rejoin bar over the title, the hut's languages on the door row and over her, the
    /// circle bar across the story cards. These hold the phone places apart, and Quest and a desktop browser exactly as they were.
    /// </summary>
    public class PhoneLayoutTests
    {
        [TearDown] public void TearDown() => PhoneUi.Override = null;

        static float VisibleHalf(float distance) => distance * Mathf.Tan(PhoneUi.Fov / 2f * Mathf.Deg2Rad);

        /// <summary>The row's bottom edge, brought out to <paramref name="distance"/> so it lines up on screen.</summary>
        static float RowBottomAt(float distance) => (SplashView.RowHeight - PlaceButtons.Height / 2f * PhoneUi.Panel) * distance / SplashView.RowDistance;

        [Test] public void OnAPhone_TheStoryCircleCard_ClearsTheRowsLine_AndStaysOnScreen()
        {
            PhoneUi.Override = true;
            var half = CircleView.CardH / 2f * PhoneUi.Panel;
            var bottom = CircleView.FollowHeight - half;
            Assert.GreaterOrEqual(bottom, SplashView.PromptTop + 0.01f, "the card's bottom edge is over 'Pinch the fire, or'");
            Assert.Less(CircleView.FollowHeight + half, VisibleHalf(SplashView.RowDistance), "and its top is on the screen");
        }

        [Test] public void OnAPhone_TheRejoinBar_IsUnderTheRow_NotOverTheTitle_AndOnScreen()
        {
            PhoneUi.Override = true;
            var h = StoryApp.RejoinBarHeight(atCamp: true);
            var half = StoryApp.RejoinBarPhoneH / 2f * PhoneUi.Panel;
            Assert.LessOrEqual(h + half, RowBottomAt(1f) - 0.02f, "under the row");
            Assert.Greater(h - half, -VisibleHalf(1f), "on the screen");
            Assert.AreEqual(0.17f, StoryApp.RejoinBarHeight(atCamp: false), "on the story list it keeps its place");
        }

        [Test] public void OnAPhone_TheHutsLanguages_AreUnderTheDoorRow_AndOnScreen()
        {
            PhoneUi.Override = true;
            var h = HutVisit.LanguagesHeight;
            var top = h + HutVisit.PhoneGlassH / 2f * PhoneUi.Panel;
            Assert.LessOrEqual(top, RowBottomAt(HutVisit.LanguagesDistance) - 0.01f, "under the row at the door");
            Assert.Less(h, -0.22f - 0.1f, "and well below where they covered her and the item cards");
            Assert.Greater(h - (HutVisit.PhoneChipRow + HutVisit.PhoneGlassH / 2f) * PhoneUi.Panel, -VisibleHalf(HutVisit.LanguagesDistance), "the glass is on the screen");
        }

        [Test] public void OnAPhone_TheCircleBar_StepsBesideTheStoryList_AndKeepsItsPlaceOverAStory()
        {
            PhoneUi.Override = true;
            var list = StoryApp.CodeChipPlace(onList: true);
            Assert.Less(list.yaw, -30f, "round to the left, beside the cards");
            Assert.Less(list.height, -0.1f, "and under them");
            var halfWidthDeg = Mathf.Atan(StoryApp.CodeChipPhoneW / 2f * PhoneUi.Panel) * Mathf.Rad2Deg;
            var hfovHalf = Mathf.Atan(Mathf.Tan(PhoneUi.Fov / 2f * Mathf.Deg2Rad) * 16f / 9f) * Mathf.Rad2Deg;
            Assert.Less(-list.yaw + halfWidthDeg, hfovHalf, "inside a 16:9 phone's width");
            Assert.AreEqual((0.17f, 0f), StoryApp.CodeChipPlace(onList: false));
        }

        [Test] public void OnAPhone_TheItemCards_StepAside_OnlyWhileAStoryPanelShows()
        {
            Assert.IsTrue(HutVisit.CardsStepAside(phone: true, telling: true, panelShown: true));
            Assert.IsFalse(HutVisit.CardsStepAside(phone: true, telling: true, panelShown: false), "the panel put down: they come back");
            Assert.IsFalse(HutVisit.CardsStepAside(phone: true, telling: false, panelShown: true));
            Assert.IsFalse(HutVisit.CardsStepAside(phone: false, telling: true, panelShown: true), "never on Quest or the web");
        }

        [Test] public void OnQuestAndTheWeb_NothingMoves()
        {
            PhoneUi.Override = false;
            Assert.AreEqual(0f, CircleView.FollowHeight);
            Assert.AreEqual(0.17f, StoryApp.RejoinBarHeight(atCamp: true));
            Assert.AreEqual(-0.22f, HutVisit.LanguagesHeight);
            Assert.AreEqual((0.17f, 0f), StoryApp.CodeChipPlace(onList: true));
            Assert.AreEqual(-0.34f, SplashView.RowHeight);
        }
    }
}
