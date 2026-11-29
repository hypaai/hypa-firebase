using System;
using UnityEngine;

namespace HypaStories
{
    /// <summary>
    /// The finger that is playing, not the thumb on the walk stick. On a touch screen
    /// <see cref="Input.mousePosition"/> follows the first finger, so a thumb on the stick would steal a held stone.
    /// This follows one finger by id and leaves the stick alone. With no touches, the mouse is the pointer.
    /// </summary>
    public sealed class PlayPointer
    {
        int _finger = int.MinValue;

        public bool Down { get; private set; }
        public bool Began { get; private set; }
        public bool Ended { get; private set; }
        /// <summary>The press started on a control or the walk stick, so the game should ignore it.</summary>
        public bool Ignored { get; private set; }
        public Vector2 Start { get; private set; }
        public Vector2 Position { get; private set; }
        public Vector2 Swipe => Position - Start;

        public void Update(Func<Vector2, bool> ignore)
        {
            Began = false;
            Ended = false;
            if (Input.touchCount > 0) Touches(ignore);
            else Mouse(ignore);
        }

        void Touches(Func<Vector2, bool> ignore)
        {
            Touch? mine = null;
            for (var i = 0; i < Input.touchCount; i++)
            {
                var t = Input.GetTouch(i);
                if (t.fingerId == _finger) { mine = t; break; }
            }
            if (mine == null && _finger == int.MinValue)
            {
                for (var i = 0; i < Input.touchCount; i++)
                {
                    var t = Input.GetTouch(i);
                    if (t.phase != TouchPhase.Began || ignore(t.position)) continue;
                    mine = t;
                    break;
                }
            }
            if (mine == null)
            {
                if (_finger != int.MinValue)
                {
                    Ended = !Ignored;
                    Down = false;
                    _finger = int.MinValue;
                }
                return;
            }
            var touch = mine.Value;
            Position = touch.position;
            if (touch.phase == TouchPhase.Began)
            {
                _finger = touch.fingerId;
                Start = Position;
                Down = true;
                Began = true;
                Ignored = ignore(Position);
            }
            else if (touch.phase == TouchPhase.Ended || touch.phase == TouchPhase.Canceled)
            {
                Ended = true;
                Down = false;
                _finger = int.MinValue;
            }
            else Down = true;
        }

        void Mouse(Func<Vector2, bool> ignore)
        {
            // The touches went without an end. Forget that finger: ids are reused, and the next touch with its id may be
            // the thumb on the stick.
            _finger = int.MinValue;
            var down = Input.GetMouseButton(0);
            Position = Input.mousePosition;
            if (down && !Down)
            {
                Start = Position;
                Down = true;
                Began = true;
                Ignored = ignore(Position);
            }
            else if (!down && Down)
            {
                Ended = true;
                Down = false;
            }
        }
    }
}
