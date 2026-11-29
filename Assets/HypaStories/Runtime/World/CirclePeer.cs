using TMPro;
using UnityEngine;

namespace HypaStories
{
    /// <summary>
    /// The other player at the fire (Story Circle, G09): the storyteller's stand-in body in that player's colour, seated on a log
    /// beside the fire, with a name tag. The head follows the player's head (on a phone or the web, where the camera looks), and on
    /// Quest the hands follow theirs, played back smoothly by <see cref="PoseTrack"/>. Poses are in the camp's space, where a
    /// seated player faces the fire along +z, so a head turned towards their fire turns towards this one.
    /// <para>While a race is on (<see cref="SetPlaying"/>) the figure gets up from the log and stands <see cref="GameFloor"/> away to
    /// the side, playing its own copy of the game: it walks where that player walks, facing where they face, so you see your friend far
    /// off playing too, not sitting at the fire.</para>
    /// </summary>
    public sealed class CirclePeer : MonoBehaviour
    {
        /// <summary>Where the other player sits, in the camp's space (the fire is at the origin, you sit at <see cref="CampWorld.StorySeat"/>).</summary>
        public static readonly Vector3 Spot = new Vector3(-1.9f, 0f, 1.1f);
        /// <summary>One colour per seat.</summary>
        public static readonly Color[] SeatColours = { new Color(0.22f, 0.42f, 0.66f), new Color(0.5f, 0.3f, 0.62f) };

        /// <summary>
        /// Where the friend's own seat lands while they play, in the camp's space: well to the side of yours, so their game is
        /// seen from afar. Their walking is added to it. In your room, where there is less space, it is nearer.
        /// </summary>
        public static readonly Vector3 GameFloor = new Vector3(-8f, 0f, CampWorld.StorySeat.z);
        public static readonly Vector3 GameFloorInRoom = new Vector3(-3f, 0f, CampWorld.StorySeat.z);
        /// <summary>How far the body is raised when they stand (the log is gone and legs take its place).</summary>
        const float Lift = 0.42f;
        /// <summary>How fast the figure crosses to and from the game (m/s), so it is seen to walk, not to jump.</summary>
        const float WalkSpeed = 3.2f;

        const float SeatTop = 0.36f;
        static readonly Vector3 HeadRest = new Vector3(0f, SeatTop + 0.78f, 0f);

        public readonly PoseTrack Track = new PoseTrack();
        public Transform Head { get; private set; }
        Transform _left, _right, _tag, _body;
        GameObject _log, _thighs, _shins, _legs;
        Vector3 _seatPos;
        Quaternion _seatRot;
        bool _playing, _room;
        /// <summary>This figure is up and playing, away from the fire.</summary>
        public bool Playing => _playing;
        Vector3 Rest => HeadRest + (_playing ? Vector3.up * Lift : Vector3.zero);
        TextMeshPro _name;
        Material _cloth;
        Color _colour;
        bool _away;

        public static CirclePeer Create(Transform world, Material lit, Color colour, string name)
        {
            var go = new GameObject("Circle Player");
            go.transform.SetParent(world, false);
            go.transform.localPosition = Spot;
            var toFire = -new Vector3(Spot.x, 0f, Spot.z);
            go.transform.localRotation = Quaternion.LookRotation(toFire, Vector3.up);
            var peer = go.AddComponent<CirclePeer>();
            peer._seatPos = go.transform.localPosition; peer._seatRot = go.transform.localRotation;
            peer.Build(lit, colour, name);
            return peer;
        }

        void Build(Material lit, Color colour, string playerName)
        {
            _colour = colour;
            var cloth = _cloth = new Material(lit) { color = colour };
            var skin = new Material(lit) { color = new Color(0.45f, 0.3f, 0.22f) };
            var wood = new Material(lit) { color = new Color(0.23f, 0.16f, 0.11f) };
            GameObject Part(PrimitiveType type, string n, Transform parent, Vector3 pos, Vector3 scale, Material mat, Quaternion? rot = null)
            {
                var g = GameObject.CreatePrimitive(type);
                g.name = n;
                if (Application.isPlaying) Destroy(g.GetComponent<Collider>()); else DestroyImmediate(g.GetComponent<Collider>()); // (the tests build it in edit mode)
                g.transform.SetParent(parent, false);
                g.transform.localPosition = pos; g.transform.localScale = scale;
                if (rot.HasValue) g.transform.localRotation = rot.Value;
                g.GetComponent<Renderer>().sharedMaterial = mat;
                return g;
            }
            // the same stand-in body as the storyteller's (Storyteller.BuildFigure), in this player's colour
            _log = Part(PrimitiveType.Cylinder, "Log", transform, new Vector3(0, SeatTop / 2f, -0.05f), new Vector3(SeatTop, 0.85f, SeatTop), wood, Quaternion.Euler(0, 0, 90));
            _body = Part(PrimitiveType.Capsule, "Body", transform, new Vector3(0, SeatTop + 0.33f, 0), new Vector3(0.38f, 0.33f, 0.26f), cloth).transform;
            _thighs = Part(PrimitiveType.Cube, "Thighs", transform, new Vector3(0, SeatTop + 0.06f, 0.2f), new Vector3(0.34f, 0.13f, 0.42f), cloth);
            _shins = Part(PrimitiveType.Cube, "Shins", transform, new Vector3(0, SeatTop / 2f, 0.38f), new Vector3(0.3f, SeatTop, 0.12f), cloth);
            // standing: two legs from the ground up to the body (shown instead of the log, thighs and shins)
            _legs = Part(PrimitiveType.Cube, "Legs", transform, new Vector3(0, (SeatTop + Lift) / 2f, 0), new Vector3(0.3f, SeatTop + Lift, 0.16f), cloth);
            _legs.SetActive(false);
            Head = new GameObject("Head").transform;
            Head.SetParent(transform, false);
            Head.localPosition = Rest;
            Part(PrimitiveType.Sphere, "Skull", Head, Vector3.zero, new Vector3(0.2f, 0.24f, 0.21f), skin);
            Part(PrimitiveType.Cube, "Nose", Head, new Vector3(0f, 0f, 0.11f), new Vector3(0.03f, 0.04f, 0.03f), skin); // shows which way they look
            _left = Part(PrimitiveType.Sphere, "Left Hand", transform, Vector3.zero, Vector3.one * 0.08f, skin).transform;
            _right = Part(PrimitiveType.Sphere, "Right Hand", transform, Vector3.zero, Vector3.one * 0.08f, skin).transform;
            _left.gameObject.SetActive(false); _right.gameObject.SetActive(false);

            _tag = new GameObject("Name Tag").transform;
            _tag.SetParent(transform, false);
            _tag.localPosition = Rest + Vector3.up * 0.28f;
            _name = Kit.Text(_tag, "", 0.07f, Vector3.zero, new Vector2(1.4f, 0.12f), KitTheme.Paper, TextAlignmentOptions.Center, KitFont.UiBold);
            SetPlayer(playerName, false);
        }

        /// <summary>The name on the tag, and whether the player has dropped out (the figure greys while they are away).</summary>
        public void SetPlayer(string playerName, bool away)
        {
            _away = away;
            _name.text = string.IsNullOrEmpty(playerName) ? "Friend" : playerName;
            if (away) _name.text += "  (away)";
            _cloth.color = away ? Color.Lerp(_colour, Color.gray, 0.7f) : _colour;
        }

        /// <summary>
        /// A race is on (or over): the figure stands up and goes to play far off, or sits back on its log. Idempotent, so it can be
        /// called every frame. <paramref name="inRoom"/>: the camp is in your own room, where "far off" is nearer.
        /// </summary>
        public void SetPlaying(bool on, bool inRoom = false)
        {
            _room = inRoom;
            if (on == _playing) return;
            _playing = on;
            _log.SetActive(!on); _thighs.SetActive(!on); _shins.SetActive(!on); _legs.SetActive(on);
            _body.localPosition = new Vector3(0f, SeatTop + 0.33f + (on ? Lift : 0f), 0f);
            Head.localPosition = Rest;
            _tag.localPosition = Rest + Vector3.up * 0.28f;
            if (!on)
            {
                transform.localPosition = _seatPos; transform.localRotation = _seatRot;
                Head.localRotation = Quaternion.identity;
            }
            else transform.localPosition = _seatPos; // they walk out from the fire (Tick)
        }

        /// <summary>
        /// Where the friend stands while they play, in the camp's space: their own place in their camp (their head's position),
        /// moved over to the far side so their copy of the game is seen from afar.
        /// </summary>
        public static Vector3 GamePosition(Vector3 theirHead, bool inRoom)
            => (inRoom ? GameFloorInRoom : GameFloor) + new Vector3(theirHead.x, 0f, theirHead.z - CampWorld.StorySeat.z);

        /// <summary>Plays the pose back at <paramref name="serverNowMs"/> and turns the name tag to <paramref name="viewer"/>.</summary>
        public void Tick(long serverNowMs, Transform viewer, float dt = 0f)
        {
            if (!_away && Track.Sample(serverNowMs, out var head, out var left, out var right) && head.Tracked)
            {
                var e = head.Rotation.eulerAngles;
                float Wrap(float a) => a > 180f ? a - 360f : a;
                if (_playing)
                {
                    // standing at their own game: where they walk, facing where they face (the body takes the turn, the head the nod)
                    var goal = GamePosition(head.Position, _room);
                    transform.localPosition = dt > 0f ? Vector3.MoveTowards(transform.localPosition, goal, WalkSpeed * dt) : goal;
                    transform.localRotation = Quaternion.Euler(0f, e.y, 0f);
                    Head.localRotation = Quaternion.Euler(Mathf.Clamp(Wrap(e.x), -50f, 50f), 0f, Mathf.Clamp(Wrap(e.z), -30f, 30f));
                }
                else
                {
                    // a head that nods and turns, kept within what a neck does
                    Head.localRotation = Quaternion.Euler(Mathf.Clamp(Wrap(e.x), -50f, 50f), Mathf.Clamp(Wrap(e.y), -80f, 80f), Mathf.Clamp(Wrap(e.z), -30f, 30f));
                }
                Hand(_left, left, head);
                Hand(_right, right, head);
            }
            else if (_playing)
            {
                // no pose yet: stand at their place in the game, facing the way they face at the start
                var goal = GamePosition(new Vector3(0f, 0f, CampWorld.StorySeat.z), _room);
                transform.localPosition = dt > 0f ? Vector3.MoveTowards(transform.localPosition, goal, WalkSpeed * dt) : goal;
            }
            if (viewer != null) StoryUi.Face(_tag, viewer.position);
        }

        void Hand(Transform hand, PosePart part, PosePart head)
        {
            hand.gameObject.SetActive(part.Tracked);
            if (!part.Tracked) return;
            // where the hand is from their head, placed from this figure's head (bodies at a fire are about the same size)
            var offset = part.Position - head.Position;
            if (offset.sqrMagnitude > 1.2f * 1.2f) offset = offset.normalized * 1.2f;
            // standing, the figure is turned to face where its player faces, and the hand offset is in the camp's space
            hand.localPosition = Rest + (_playing ? Quaternion.Inverse(transform.localRotation) * offset : offset);
        }
    }
}
