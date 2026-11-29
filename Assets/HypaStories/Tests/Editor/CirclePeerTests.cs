using HypaCore.Hybrid;
using NUnit.Framework;
using UnityEngine;

namespace HypaStories.Tests
{
    /// <summary>
    /// The other player's figure in a Story Circle: seated on its log while listening, and during a race standing far off, playing
    /// its own copy of the game where that player walks and faces, then back on the log.
    /// </summary>
    public class CirclePeerTests
    {
        GameObject _world;
        CirclePeer _peer;

        [SetUp] public void SetUp()
        {
            // as CircleControlsTests: the project's assets with no icon textures
            var assets = Object.Instantiate(UnityEditor.AssetDatabase.LoadAssetAtPath<StoryAssets>("Assets/HypaStories/StoryAssets.asset"));
            assets.icons = new Texture2D[0];
            Kit.Init(assets);
            _world = new GameObject("World");
            _peer = CirclePeer.Create(_world.transform, new Material(Shader.Find("Standard")), Color.blue, "Ada");
        }

        [TearDown] public void TearDown() => Object.DestroyImmediate(_world);

        static PoseFrame Pose(long t, float x, float z, float yawDegrees)
        {
            var q = Quaternion.Euler(0f, yawDegrees, 0f);
            return new PoseFrame { h = PoseFrame.Pack(x, 1.5f, z, q.x, q.y, q.z, q.w), t = t };
        }

        bool Shown(string part) => _peer.transform.Find(part).gameObject.activeSelf;

        [Test] public void ListeningTheFigureSitsOnItsLogBesideTheFire()
        {
            Assert.IsFalse(_peer.Playing);
            Assert.IsTrue(Shown("Log"));
            Assert.IsTrue(Shown("Thighs"));
            Assert.IsFalse(Shown("Legs"));
            Assert.AreEqual(CirclePeer.Spot, _peer.transform.localPosition);
        }

        [Test] public void WhenTheRaceIsOn_TheFigureGetsUp_AndWalksOutToPlayFarOff()
        {
            _peer.Track.Push(Pose(1000, 0f, CampWorld.StorySeat.z, 0f));
            _peer.SetPlaying(true);
            Assert.IsTrue(_peer.Playing);
            Assert.IsFalse(Shown("Log"), "no longer sitting");
            Assert.IsFalse(Shown("Thighs"));
            Assert.IsFalse(Shown("Shins"));
            Assert.IsTrue(Shown("Legs"), "standing");

            _peer.Tick(1000 + PoseTrack.DelayMs, null, 0f); // a long enough step: arrived
            Assert.AreEqual(CirclePeer.GameFloor, _peer.transform.localPosition, "their own seat, far to the side of yours");
            Assert.Greater(Vector3.Distance(_peer.transform.localPosition, CirclePeer.Spot), 5f, "far off, not at the fire");
            Assert.Greater(Vector3.Distance(_peer.transform.localPosition, CampWorld.StorySeat), 5f, "and away from you");
        }

        [Test] public void TheFigureWalksWhereThePlayerWalks_AndFacesWhereTheyFace()
        {
            _peer.Track.Push(Pose(1000, 1.5f, CampWorld.StorySeat.z + 2f, 90f));
            _peer.SetPlaying(true);
            _peer.Tick(1000 + PoseTrack.DelayMs, null, 0f);
            var at = _peer.transform.localPosition;
            Assert.AreEqual(CirclePeer.GameFloor.x + 1.5f, at.x, 1e-3);
            Assert.AreEqual(CirclePeer.GameFloor.z + 2f, at.z, 1e-3);
            Assert.AreEqual(0f, at.y, 1e-3, "on the ground");
            Assert.AreEqual(90f, _peer.transform.localEulerAngles.y, 0.5f);
        }

        [Test] public void TheFigureIsSeenToWalkOutRatherThanJump()
        {
            _peer.Track.Push(Pose(1000, 0f, CampWorld.StorySeat.z, 0f));
            _peer.SetPlaying(true);
            _peer.Tick(1000 + PoseTrack.DelayMs, null, 0.1f);
            var step = Vector3.Distance(_peer.transform.localPosition, CirclePeer.Spot);
            Assert.That(step, Is.InRange(0.1f, 1f), "a step of a tenth of a second");
            for (var i = 0; i < 100; i++) _peer.Tick(1000 + PoseTrack.DelayMs, null, 0.1f);
            Assert.AreEqual(CirclePeer.GameFloor, _peer.transform.localPosition);
        }

        [Test] public void WhenTheRaceIsOver_TheFigureSitsBackOnItsLog()
        {
            _peer.Track.Push(Pose(1000, 2f, CampWorld.StorySeat.z, 40f));
            _peer.SetPlaying(true);
            _peer.Tick(1000 + PoseTrack.DelayMs, null, 0f);
            _peer.SetPlaying(false);
            Assert.IsFalse(_peer.Playing);
            Assert.IsTrue(Shown("Log"));
            Assert.IsTrue(Shown("Thighs"));
            Assert.IsFalse(Shown("Legs"));
            Assert.AreEqual(CirclePeer.Spot, _peer.transform.localPosition);
            _peer.Tick(1000 + PoseTrack.DelayMs, null, 0f);
            Assert.AreEqual(CirclePeer.Spot, _peer.transform.localPosition, "seated, it stays where the log is");
        }

        [Test] public void InYourRoom_FarOffIsNearer()
        {
            _peer.Track.Push(Pose(1000, 0f, CampWorld.StorySeat.z, 0f));
            _peer.SetPlaying(true, inRoom: true);
            _peer.Tick(1000 + PoseTrack.DelayMs, null, 0f);
            Assert.AreEqual(CirclePeer.GameFloorInRoom, _peer.transform.localPosition);
        }

        [Test] public void BeforeTheirFirstPose_TheFigureStillStandsAtItsPlace()
        {
            _peer.SetPlaying(true);
            _peer.Tick(5000, null, 0f);
            Assert.AreEqual(CirclePeer.GameFloor, _peer.transform.localPosition);
        }

        [Test] public void SettingTheSameStateAgain_ChangesNothing()
        {
            _peer.SetPlaying(false);
            Assert.AreEqual(CirclePeer.Spot, _peer.transform.localPosition);
            _peer.Track.Push(Pose(1000, 0f, CampWorld.StorySeat.z, 0f));
            _peer.SetPlaying(true);
            _peer.Tick(1000 + PoseTrack.DelayMs, null, 0f);
            var at = _peer.transform.localPosition;
            _peer.SetPlaying(true); // every frame
            Assert.AreEqual(at, _peer.transform.localPosition);
        }
    }
}
