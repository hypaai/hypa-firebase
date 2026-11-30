using HypaCore;
using NUnit.Framework;
using TMPro;
using UnityEngine;

namespace HypaStories.Tests
{
    /// <summary>
    /// Phones scale every panel up (<see cref="PhoneUi.Panel"/>) and raise the campfire's row, so panels placed for the headset met:
    /// the Story Circle card over the row, the rejoin bar over the title and the cards, the hut's languages on the door row and over
    /// the item cards, the circle bar and the room note across the story list, the elder in front of his list. These hold the phone
    /// places apart, and Quest and a desktop browser exactly as they were.
    /// </summary>
    public class PhoneLayoutTests
    {
        [TearDown] public void TearDown() => PhoneUi.Override = null;

        static float VisibleHalf(float distance) => distance * Mathf.Tan(PhoneUi.Fov / 2f * Mathf.Deg2Rad);
        static float HalfWidthDeg16x9 => Mathf.Atan(Mathf.Tan(PhoneUi.Fov / 2f * Mathf.Deg2Rad) * 16f / 9f) * Mathf.Rad2Deg;

        /// <summary>The row's bottom edge, brought out to <paramref name="distance"/> so it lines up on screen.</summary>
        static float RowBottomAt(float distance) => (SplashView.RowHeight - PlaceButtons.Height / 2f * PhoneUi.Panel) * distance / SplashView.RowDistance;

        [Test] public void OnAPhone_TheStoryCircleCard_ClearsTheRowsLine_AndStaysOnScreen()
        {
            PhoneUi.Override = true;
            var half = CircleView.CardH / 2f * PhoneUi.Panel;
            Assert.GreaterOrEqual(CircleView.FollowHeight - half, SplashView.PromptTop + 0.01f, "the card's bottom edge is over 'Pinch the fire, or'");
            Assert.Less(CircleView.FollowHeight + half, VisibleHalf(SplashView.RowDistance), "and its top is on the screen");
        }

        [Test] public void OnAPhone_TheRejoinBar_IsUnderTheRowAtTheFire_AndBesideTheCardsOnTheList()
        {
            PhoneUi.Override = true;
            var fire = StoryApp.RejoinBarPlace(atCamp: true, onList: false);
            var half = StoryApp.RejoinBarPhoneH / 2f * PhoneUi.Panel;
            Assert.LessOrEqual(fire.height + half, RowBottomAt(1f) - 0.02f, "under the row");
            Assert.Greater(fire.height - half, -VisibleHalf(1f), "on the screen");
            Assert.AreEqual(StoryApp.BesideListPlace(true), StoryApp.RejoinBarPlace(atCamp: false, onList: true), "on the list: beside the cards");
            var halfWidthDeg = Mathf.Atan(StoryApp.RejoinBarPhoneW / 2f * PhoneUi.Panel) * Mathf.Rad2Deg;
            Assert.Less(-StoryApp.BesideListPlace(true).yaw + halfWidthDeg, HalfWidthDeg16x9, "inside a 16:9 phone's width");
        }

        [Test] public void OnAPhone_TheRoomNote_SitsAboveTheBarBesideTheList_NotOnThePager()
        {
            PhoneUi.Override = true;
            var note = StoryApp.RoomNotePlace(onList: true);
            var chip = StoryApp.BesideListPlace(true);
            Assert.AreEqual(chip.yaw, note.yaw);
            Assert.Greater(note.height - 0.04f * PhoneUi.Panel, chip.height + StoryApp.RejoinBarPhoneH / 2f * PhoneUi.Panel, "above the bar");
            Assert.Less(note.width, 0.4f, "and wrapped to the bar's width");
            Assert.AreEqual((-0.12f, 0f, 0.7f), StoryApp.RoomNotePlace(onList: false), "elsewhere it keeps its place");
        }

        [Test] public void OnAPhone_AtTheHutDoor_TheChipsAreUnderTheRow_WithAGap_AndCentredOnIt()
        {
            PhoneUi.Override = true;
            var center = PlaceButtons.CenterX(PlaceIds.Hut, back: true);
            Assert.Less(center, -0.05f, "Back and Campfire make the row reach further left than right");
            var door = HutVisit.LanguagesLayout(true, atDoor: true, center);
            var top = door.height + HutVisit.PhoneGlassH / 2f * PhoneUi.Panel;
            Assert.LessOrEqual(top, RowBottomAt(HutVisit.LanguagesDistance) - 0.04f, "a gap under the row");
            Assert.AreEqual(Mathf.Atan2(center * PhoneUi.Panel, SplashView.RowDistance) * Mathf.Rad2Deg, door.yaw, 1e-4f, "turned to the row's middle");
            Assert.AreEqual(0f, door.chipsX);
        }

        [Test] public void OnAPhone_InsideTheHut_TheChipsAndTalkSitLow_SideBySide_AndOnScreen()
        {
            PhoneUi.Override = true;
            var inside = HutVisit.LanguagesLayout(true, atDoor: false, 0f);
            var door = HutVisit.LanguagesLayout(true, atDoor: true, 0f);
            Assert.Less(inside.height, door.height - 0.05f, "lower than at the door, under the item cards on the shelves");
            Assert.AreEqual(0f, inside.yaw);
            var rows = (StoryLanguages.All.Length + 3) / 4;
            var bottom = inside.height - ((rows - 1) * HutVisit.PhoneChipRow + HutVisit.PhoneGlassH / 2f) * PhoneUi.Panel;
            Assert.Greater(bottom, -VisibleHalf(HutVisit.LanguagesDistance), "the glass is on the screen");
            Assert.Greater(inside.talk.x - HutVisit.PhoneTalkW / 2f, inside.chipsX + HutVisit.PhoneGlassW / 2f, "Talk with her is beside the chips, not on them");
            var halfW = (inside.talk.x + HutVisit.PhoneTalkW / 2f) * PhoneUi.Panel;
            Assert.Less(Mathf.Atan2(halfW, HutVisit.LanguagesDistance) * Mathf.Rad2Deg, HalfWidthDeg16x9, "inside a 16:9 phone's width");
            var left = inside.chipsX - HutVisit.PhoneGlassW / 2f;
            var right = inside.talk.x + HutVisit.PhoneTalkW / 2f;
            Assert.AreEqual(-left, right, 1e-5f, "the pair is centred");
        }

        [Test] public void TheCircleBar_SitsInTheTopLeftCornerOfTheScreen_InsideTheSafeArea()
        {
            var size = new Vector2(StoryApp.CodeChipPhoneW, StoryApp.CodeChipPhoneH);
            var full = new Rect(0f, 0f, 1f, 1f);
            var (local, scale) = ScreenCorner.FlatCorner(75f, 19.5f / 9f, full, size, PhoneUi.Panel, 1f);
            var halfH = Mathf.Tan(37.5f * Mathf.Deg2Rad);
            var halfW = halfH * 19.5f / 9f;
            Assert.AreEqual(PhoneUi.Panel, scale, 1e-5f, "a landscape phone has room for it at full size");
            Assert.Less(local.x, -halfW / 2f, "in the left half");
            Assert.Greater(local.y, halfH / 2f, "in the top half");
            Assert.Greater(local.x - size.x * scale / 2f, -halfW, "its left edge on the screen");
            Assert.Less(local.y + size.y * scale / 2f, halfH, "its top edge on the screen");
            Assert.AreEqual(1f, local.z);

            // a notch on the left: the safe area starts 6% in, and the bar moves in with it
            var notch = ScreenCorner.FlatCorner(75f, 19.5f / 9f, new Rect(0.06f, 0f, 0.94f, 1f), size, PhoneUi.Panel, 1f);
            Assert.Greater(notch.local.x - size.x * notch.scale / 2f, -halfW + 2f * halfW * 0.06f, "clear of the notch");
        }

        [Test] public void APhoneHeldUpright_KeepsTheCircleBarOnScreen_AndATooWidePanelIsDrawnSmaller()
        {
            var halfW = Mathf.Tan(37.5f * Mathf.Deg2Rad) * 9f / 19.5f;
            var phoneBar = new Vector2(StoryApp.CodeChipPhoneW, StoryApp.CodeChipPhoneH);
            var (local, scale) = ScreenCorner.FlatCorner(75f, 9f / 19.5f, new Rect(0f, 0f, 1f, 1f), phoneBar, PhoneUi.Panel, 1f);
            Assert.GreaterOrEqual(local.x - phoneBar.x * scale / 2f, -halfW - 1e-5f);
            Assert.LessOrEqual(local.x + phoneBar.x * scale / 2f, halfW + 1e-5f, "the two-row bar fits upright, both edges on the screen");

            var wide = new Vector2(StoryApp.CodeChipW, StoryApp.CodeChipH); // the one-row bar, at a phone's scale
            var w = ScreenCorner.FlatCorner(75f, 9f / 19.5f, new Rect(0f, 0f, 1f, 1f), wide, PhoneUi.Panel, 1f);
            Assert.Less(w.scale, PhoneUi.Panel, "too wide at full size: drawn smaller");
            Assert.LessOrEqual(w.local.x + wide.x * w.scale / 2f, halfW + 1e-5f, "and it fits");
        }

        [Test] public void OnAPhone_TheItemCards_StepAsideOnlyWhileAStoryPanelShows_AndTipUpFurther()
        {
            Assert.IsTrue(HutVisit.CardsStepAside(phone: true, telling: true, panelShown: true));
            Assert.IsFalse(HutVisit.CardsStepAside(phone: true, telling: true, panelShown: false), "the panel put down: they come back");
            Assert.IsFalse(HutVisit.CardsStepAside(phone: true, telling: false, panelShown: true));
            Assert.IsFalse(HutVisit.CardsStepAside(phone: false, telling: true, panelShown: true), "never on Quest or the web");
            Assert.AreEqual(80f, Mathf.Atan(HutVisit.CardTiltLimit(true)) * Mathf.Rad2Deg, 0.1f);
            Assert.AreEqual(50f, Mathf.Atan(HutVisit.CardTiltLimit(false)) * Mathf.Rad2Deg, 0.1f);
        }

        [Test] public void OnAPhone_APanelThatFollowsYou_DrawsOverTheWorld_ButThingsInTheWorldDoNot()
        {
            var assets = Object.Instantiate(UnityEditor.AssetDatabase.LoadAssetAtPath<StoryAssets>("Assets/HypaStories/StoryAssets.asset"));
            assets.icons = new Texture2D[0];
            Kit.Init(assets);
            var root = new GameObject("t");
            try
            {
                var panel = new GameObject("Panel").transform; panel.SetParent(root.transform);
                var glass = Kit.Glass(panel, "Card", Vector3.zero, new Vector2(0.4f, 0.2f));
                var label = Kit.Text(panel, "Hi", 0.02f, Vector3.zero, new Vector2(0.2f, 0.04f), KitTheme.Paper);
                var inWorld = Kit.Text(root.transform, "Name", 0.02f, Vector3.zero, new Vector2(0.2f, 0.04f), KitTheme.Paper);
                OnTop.Apply(panel);
                Assert.IsTrue(OnTop.IsOnTop(glass.GetComponent<Renderer>().sharedMaterial), "the panel's glass");
                Assert.IsTrue(OnTop.IsOnTop(label.fontSharedMaterial), "and its text");
                Assert.AreEqual((int)UnityEngine.Rendering.CompareFunction.Always, label.fontSharedMaterial.GetInt("unity_GUIZTestMode"));
                Assert.AreEqual((int)UnityEngine.Rendering.CompareFunction.Always, glass.GetComponent<Renderer>().sharedMaterial.GetInt("_ZTest"));
                Assert.IsFalse(OnTop.IsOnTop(inWorld.fontSharedMaterial), "a label out in the world is still hidden behind what is in front of it");
                var before = glass.GetComponent<Renderer>().sharedMaterial;
                OnTop.Apply(panel);
                Assert.AreSame(before, glass.GetComponent<Renderer>().sharedMaterial, "applying again makes no new copy");
            }
            finally { Object.DestroyImmediate(root); }
        }

        [Test] public void OnQuestAndTheWeb_NothingMoves()
        {
            PhoneUi.Override = false;
            Assert.AreEqual(0f, CircleView.FollowHeight);
            Assert.AreEqual((0.17f, 0f), StoryApp.RejoinBarPlace(atCamp: true, onList: false));
            Assert.AreEqual((0.17f, 0f), StoryApp.RejoinBarPlace(atCamp: false, onList: true));
            Assert.AreEqual((0.17f, 0f), StoryApp.BesideListPlace(onList: true));
            Assert.AreEqual((-0.12f, 0f, 0.7f), StoryApp.RoomNotePlace(onList: true));
            var hut = HutVisit.LanguagesLayout(false, atDoor: true, -0.1f);
            Assert.AreEqual(-0.22f, hut.height);
            Assert.AreEqual(0f, hut.yaw);
            Assert.AreEqual(0f, hut.chipsX);
            Assert.AreEqual(0f, hut.talk.x);
            Assert.AreEqual(-0.34f, SplashView.RowHeight);
        }
    }
}
