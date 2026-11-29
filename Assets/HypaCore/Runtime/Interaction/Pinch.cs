using System;
using System.Collections.Generic;
using UnityEngine;

namespace HypaCore
{
    /// <summary>A pointer that can pinch: a tracked hand or a controller on Quest, the mouse in the editor.</summary>
    public interface IPinchInput
    {
        bool IsPinching { get; }
        /// <summary>Pointer ray starting AT the hand/controller (the pointer adds its own reach behind it).</summary>
        bool TryGetRay(out Ray ray);
        /// <summary>Small feedback on hover; no-op where unsupported.</summary>
        void Pulse();
    }

    public enum PinchKind { None, Short, Long }

    /// <summary>
    /// Raw pinch state to gestures. Short = released before <see cref="LongPressSeconds"/>; Long fires once as soon as
    /// the hold passes the threshold (no Short on that release). While <paramref name="canFireLong"/> is false the
    /// long pinch waits (it fires later if the hold continues and the flag comes back). Pure, unit tested.
    /// </summary>
    public sealed class PinchTracker
    {
        public float LongPressSeconds = 0.6f;
        bool _down, _longFired;
        double _downAt;

        public PinchKind Update(bool isPinching, double now, bool canFireLong = true)
        {
            if (isPinching && !_down) { _down = true; _longFired = false; _downAt = now; return PinchKind.None; }
            if (isPinching)
            {
                if (!_longFired && canFireLong && now - _downAt >= LongPressSeconds) { _longFired = true; return PinchKind.Long; }
                return PinchKind.None;
            }
            if (_down) { _down = false; return _longFired ? PinchKind.None : PinchKind.Short; }
            return PinchKind.None;
        }

        public void Reset() { _down = false; _longFired = false; }
    }

    /// <summary>
    /// Decides which target a gesture belongs to. A gesture belongs to the target under the ray when the pinch
    /// started, so a hand that drifts during the pinch still hits what it aimed at. Refinements that make buttons
    /// reliable with real hands and the simulator (whose pinch animation shifts the ray as the click lands):
    /// - a pinch that starts on nothing actionable (a card's background, empty space) goes to the button the ray was on
    ///   within the last <see cref="RecentSeconds"/>, the one the user was aiming at;
    /// - a short pinch that started on a card's background and is released over a button goes to that button (one that
    ///   started on empty space does not: a drifting hand must not pick up a word label in the room);
    /// - a long pinch only fires while the ray is on its target (or on nothing), so sliding never triggers one;
    /// - a short pinch released over a target that accepts slides (a menu item) picks that target.
    /// A pinch that starts on one button never jumps to another. Pure, unit tested.
    /// </summary>
    public sealed class PinchRouter<T> where T : class
    {
        readonly PinchTracker _tracker = new PinchTracker();
        public float LongPressSeconds { get => _tracker.LongPressSeconds; set => _tracker.LongPressSeconds = value; }
        /// <summary>How long a button the ray has just left still counts as the one being aimed at.</summary>
        public double RecentSeconds = 0.35;
        T _pressed, _recent; bool _was; double _recentAt = double.NegativeInfinity;

        /// <summary>The target the current pinch started on (null between pinches).</summary>
        public T Pressed => _pressed;

        public PinchKind Update(bool pinching, double now, T hit, Func<T, bool> acceptsSlide, out T target, Func<T, bool> actionable = null)
        {
            bool Acts(T t) => t != null && (actionable == null || actionable(t));
            if (!pinching && Acts(hit)) { _recent = hit; _recentAt = now; }
            if (pinching && !_was)
                _pressed = !Acts(hit) && _recent != null && now - _recentAt <= RecentSeconds ? _recent : hit;
            var onPressed = hit == null || hit == _pressed || !Acts(hit);
            var kind = _tracker.Update(pinching, now, canFireLong: onPressed);
            target = _pressed;
            if (kind == PinchKind.Short && Acts(hit) && hit != _pressed)
            {
                if (_pressed != null && !Acts(_pressed)) target = hit; // started on a card's background, released on a button
                else if (acceptsSlide != null && acceptsSlide(hit)) target = hit;
            }
            if (!pinching) _pressed = null;
            _was = pinching;
            return kind;
        }

        /// <summary>
        /// Abandons the pinch without a tap. A second finger has landed, so the one already down must not take the tap
        /// and must not stay held while the new finger starts its own.
        /// </summary>
        public void Drop()
        {
            _tracker.Reset();
            _pressed = null;
            _was = false;
            _recent = null;
            _recentAt = double.NegativeInfinity;
        }
    }

    /// <summary>
    /// Somewhere the hand's ray should show although nothing under it is pinchable: a whole panel round its buttons, or a
    /// thing a game aims at with its own ray (a drum skin). No Collider: it is found by ray maths, so it never takes a
    /// pinch from a button. Active zones count; disabled or hidden ones do not.
    /// </summary>
    public sealed class PointerZone : MonoBehaviour
    {
        internal static readonly List<PointerZone> All = new List<PointerZone>();
        /// <summary>0: the object's local unit square (x and y from -0.5 to 0.5, scaled with it). Above 0: a ball of this many metres.</summary>
        public float Radius;
        /// <summary>Null = always. Otherwise only while this says the zone can be seen (a panel faded out does not count).</summary>
        public Func<bool> Shown;
        /// <summary>Metres the ray must start from the zone: a hand right at a drum is striking it, not aiming, and draws no ray.</summary>
        public float MinReach;

        void OnEnable() => All.Add(this);
        void OnDisable() => All.Remove(this);

        internal bool Hit(Ray ray, float max, out Vector3 point)
        {
            point = default;
            if (Shown != null && !Shown()) return false;
            if ((transform.position - ray.origin).sqrMagnitude < MinReach * MinReach) return false;
            if (Radius > 0f)
            {
                var along = Vector3.Dot(transform.position - ray.origin, ray.direction);
                if (along < 0f || along > max) return false;
                point = ray.GetPoint(along);
                return (point - transform.position).sqrMagnitude <= Radius * Radius;
            }
            var n = transform.forward;
            var facing = Vector3.Dot(n, ray.direction);
            if (Mathf.Abs(facing) < 1e-4f) return false;
            var t = Vector3.Dot(transform.position - ray.origin, n) / facing;
            if (t < 0f || t > max) return false;
            point = ray.GetPoint(t);
            var local = transform.InverseTransformPoint(point);
            return Mathf.Abs(local.x) <= 0.5f && Mathf.Abs(local.y) <= 0.5f;
        }
    }

    /// <summary>Anything a pinch ray can hit. Needs a Collider.</summary>
    public sealed class PinchTarget : MonoBehaviour
    {
        public Action<PinchKind> OnPinch;
        public Action<bool> OnHover;
        /// <summary>
        /// A pinch that started elsewhere and is released over this target counts as a short pinch on it (menu items:
        /// pinch the launcher, slide onto an item, release). Off for things a drifting hand must not pick by accident.
        /// </summary>
        public bool AcceptsSlide;
        /// <summary>Loading (see <see cref="Ui.SetBusy"/>): pinches are ignored until the work finishes.</summary>
        public bool Busy;

        Renderer _r; Color _base; bool _baseSet;
        public void SetColor(Color? c)
        {
            if (_r == null) _r = GetComponent<Renderer>();
            if (_r == null) return;
            if (!_baseSet) { _base = _r.material.color; _baseSet = true; }
            _r.material.color = c ?? _base;
        }
    }

    /// <summary>Picks the input for this platform. HypaCore.Quest registers the hand-tracking factory on device.</summary>
    public static class HypaInput
    {
        public static Func<IPinchInput> DeviceFactory;
        /// <summary>
        /// In the editor the mouse aims. With no XR device the left button pinches; with the Meta XR Simulator (or
        /// Link) running, a tracked hand's pinch works too (see <see cref="EditorXrInput"/>). Set false to use the
        /// device's own pointer in the editor, as on the headset.
        /// </summary>
        public static bool MouseInEditor = true;

        /// <summary>
        /// Whether a tracked hand's own pinch counts. On by default everywhere: in the Meta XR Simulator's hand mode a
        /// mouse click arrives as a hand pinch. K in the editor turns it off (debugging only).
        /// </summary>
        public static bool HandPinches = true;

        enum Kind { Mouse, Device, EditorXr }
        static IPinchInput _current; static Kind _kind;

        public static IPinchInput Current
        {
            get
            {
                // Re-check each call: the XR session can start after the first frame.
                var want = DeviceFactory == null || (Application.isEditor && MouseInEditor && !UnityEngine.XR.XRSettings.isDeviceActive) ? Kind.Mouse
                    : Application.isEditor && MouseInEditor ? Kind.EditorXr
                    : Kind.Device;
                if (_current != null && _kind == want) return _current;
                _kind = want;
                return _current = want == Kind.Mouse ? new MouseInput()
                    : want == Kind.EditorXr ? new EditorXrInput(DeviceFactory())
                    : DeviceFactory();
            }
        }
        public static void Reset() => _current = null;

        /// <summary>True when the mouse is doing the aiming (no hand ray drawn, no reach behind the hand).</summary>
        public static bool AimsWithMouse(IPinchInput input) => input is MouseInput || (input is EditorXrInput e && !e.HandRay);
    }

    /// <summary>Mouse as a hand: ray through the cursor, left button = pinch.</summary>
    public sealed class MouseInput : IPinchInput
    {
        /// <summary>The phone touch that owns the pinch, or <see cref="int.MinValue"/> when none does. A desktop cursor leaves this unset and pinches with the mouse button. On a phone the finger that landed owns it, including a thumb alone on the walk stick.</summary>
        public int PinchFinger => _pinchFinger;
        int _pinchFinger = int.MinValue;
        bool _pinching, _aimed;
        Vector3 _aim;

        public bool IsPinching
        {
            get
            {
                Resolve();
                return _pinching;
            }
        }
        public bool TryGetRay(out Ray ray)
        {
            Resolve();
            var cam = Camera.main;
            if (cam == null || !_aimed) { ray = default; return false; }
            ray = cam.ScreenPointToRay(_aim, Camera.MonoOrStereoscopicEye.Mono);
            return true;
        }
        public void Pulse() { }

        /// <summary>
        /// Where the pointer is aiming, and which finger is pinching. A desktop cursor aims even while the button is up.
        /// On a phone the last touch stays in <see cref="Input.mousePosition"/> after the finger lifts, so a resting finger
        /// aims at nothing. A finger that just landed takes the aim from one already down (a thumb on the walk stick),
        /// and that older finger does not take it back when the new one lifts.
        /// </summary>
        void Resolve()
        {
            if (!PhoneUi.Active)
            {
                _pinchFinger = int.MinValue;
                _aimed = true;
                _aim = Input.mousePosition;
                _pinching = Input.GetMouseButton(0);
                return;
            }

            var beganId = int.MinValue;
            var beganAt = Vector2.zero;
            var heldAt = Vector2.zero;
            var held = false;
            for (var i = 0; i < Input.touchCount; i++)
            {
                var t = Input.GetTouch(i);
                if (t.phase == TouchPhase.Ended || t.phase == TouchPhase.Canceled) continue;
                if (t.phase == TouchPhase.Began) { beganId = t.fingerId; beganAt = t.position; } // the last one in the list: the newest
                if (t.fingerId == _pinchFinger) { held = true; heldAt = t.position; }
            }

            if (beganId != int.MinValue && beganId != _pinchFinger)
            {
                _pinchFinger = beganId;
                _aimed = true; _aim = beganAt; _pinching = true;
                return;
            }
            if (held)
            {
                _aimed = true; _aim = heldAt; _pinching = true;
                return;
            }

            _pinchFinger = int.MinValue;
            _pinching = false;
            _aimed = false;
            // A phone that reports no touches still aims while the mouse button is down.
            if (Input.touchCount == 0 && Input.GetMouseButton(0))
            {
                _aimed = true;
                _aim = Input.mousePosition;
                _pinching = true;
            }
        }
    }

    /// <summary>
    /// Editor with the XR Simulator: the tracked hand aims (its ray is drawn, as on the headset) and either its pinch
    /// or the left mouse button pinches. With <see cref="HandAims"/> off, or no hand tracked, the mouse aims instead:
    /// webcam-tracked hands pinch well but can't hold a ray on a 4 cm button, while the mouse aims precisely.
    /// </summary>
    public sealed class EditorXrInput : IPinchInput
    {
        /// <summary>Editor only: false = the mouse aims instead of the hand. Lens toggles this with P.</summary>
        public static bool HandAims = true;

        readonly IPinchInput _device; readonly MouseInput _mouse = new MouseInput();
        public EditorXrInput(IPinchInput device) { _device = device; }
        public bool IsPinching => _mouse.IsPinching || (_device != null && _device.IsPinching);
        /// <summary>
        /// True when the hand is aiming right now (tracked, with a pointer pose, and the mouse button is up). A mouse
        /// click is a pinch aimed by the mouse: it lands where the cursor is, not where the hand happens to point.
        /// </summary>
        public bool HandRay => HandAims && !_mouse.IsPinching && _device != null && _device.TryGetRay(out _);
        public bool TryGetRay(out Ray ray)
        {
            if (HandRay && _device.TryGetRay(out ray)) return true;
            return _mouse.TryGetRay(out ray);
        }
        public void Pulse() { }
    }

    /// <summary>
    /// One per app (persists across scenes). Raycasts the pinch ray every frame, sends hover enter/exit and pinch
    /// gestures to the PinchTarget under the ray. Modes never poll input themselves.
    /// On a phone or the web it runs before gameplay and the walk controls, so <see cref="Hover"/> and <see cref="Pressed"/>
    /// are this frame's finger when a stone, a hat or a drum asks whether the press landed on a button. Quest keeps the
    /// unset order: Meta refreshes the hand in Update, and an earlier pointer would aim with the previous frame's pose.
    /// </summary>
#if HYPA_FLAT
    [DefaultExecutionOrder(-100)]
#endif
    public sealed class PinchPointer : MonoBehaviour
    {
        public static PinchPointer Instance { get; private set; }
        public float MaxDistance = 5f;
        /// <summary>
        /// Hand/controller rays are cast from this far behind the hand: seated UI sits within arm's reach, often level
        /// with the hand, and a ray starting at the fingertips would skip anything at or just behind them.
        /// </summary>
        public float BackReach = 0.25f;
        const float IdleRayLength = 1.2f;
        /// <summary>Seconds the ray stays after it leaves a button, so it does not flicker at a button's edge.</summary>
        const float Linger = 0.3f;
        float _lastOnTarget = float.NegativeInfinity;
        readonly PinchRouter<PinchTarget> _router = new PinchRouter<PinchTarget>();
        PinchTarget _hover;
        int _contact = int.MinValue;
        LineRenderer _line; Transform _cursor; Renderer _cursorR;

        /// <summary>The target under the ray right now (null = nothing pinchable).</summary>
        public PinchTarget Hover => _hover;
        /// <summary>True while a pinch is held.</summary>
        public bool IsPinching => _wasPinching;
        /// <summary>The target the current pinch started on (null between pinches, or if it started on nothing).</summary>
        public PinchTarget Pressed => _router.Pressed;

        public static PinchPointer EnsureExists()
        {
            if (Instance != null) return Instance;
            var go = new GameObject("Hypa Pinch Pointer");
            DontDestroyOnLoad(go);
            return go.AddComponent<PinchPointer>();
        }

        void Awake()
        {
            if (Instance != null && Instance != this) { Destroy(gameObject); return; }
            Instance = this;
        }

        void Update()
        {
            if (Application.isEditor && Input.GetKeyDown(KeyCode.K))
            {
                HypaInput.HandPinches = !HypaInput.HandPinches;
                Debug.Log("[Hypa pinch] hand pinches " + (HypaInput.HandPinches ? "on" : "off"));
            }
            var input = HypaInput.Current;
            var device = !HypaInput.AimsWithMouse(input);
            PinchTarget hit = null;
            var hasRay = input.TryGetRay(out var ray);
            var hitPoint = Vector3.zero; var hitSomething = false;
            if (hasRay)
            {
                var back = device ? BackReach : 0f;
                var cast = new Ray(ray.origin - ray.direction * back, ray.direction);
                if (Cast(cast, MaxDistance + back, out var h, out hit)) { hitPoint = h.point; hitSomething = true; }
            }
            // The ray only shows where it can be used: on a button, over a panel (see PointerZone), on something a game aims at,
            // or holding a pinch that started on a button. Resting hands, punches and drum strikes draw nothing.
            var zone = false;
            if (hasRay && hit == null && _router.Pressed == null)
            {
                var back = device ? BackReach : 0f;
                var cast = new Ray(ray.origin - ray.direction * back, ray.direction);
                var near = hitSomething ? Vector3.Distance(cast.origin, hitPoint) : MaxDistance + back;
                foreach (var z in PointerZone.All)
                    if (z.Hit(cast, near, out var at)) { zone = true; near = Vector3.Distance(cast.origin, at); hitPoint = at; hitSomething = true; }
            }
            if (hit != null || zone || _router.Pressed != null) _lastOnTarget = Time.unscaledTime;
            var useful = Time.unscaledTime - _lastOnTarget <= Linger;
            DrawPointer(device && hasRay && useful, ray, hitSomething, hitPoint, hit != null, input.IsPinching);

            if (hit != _hover)
            {
                if (_hover != null) _hover.OnHover?.Invoke(false);
                _hover = hit;
                if (_hover != null) { _hover.OnHover?.Invoke(true); input.Pulse(); }
            }

            if (input is MouseInput mouse)
            {
                var finger = mouse.PinchFinger;
                // A newer finger landed while an older one is still down: drop the old pinch without a tap.
                if (_contact != int.MinValue && finger != int.MinValue && finger != _contact) _router.Drop();
                _contact = finger;
            }

            var pinching = input.IsPinching;
            var kind = _router.Update(pinching, Time.realtimeSinceStartupAsDouble, hit, t => t.AcceptsSlide, out var target, t => t.OnPinch != null && !t.Busy);
            if (kind != PinchKind.None && target != null && !target.Busy) target.OnPinch?.Invoke(kind);
            if (Application.isEditor && pinching != _wasPinching)
                Debug.Log($"[Hypa pinch] {(pinching ? "down" : "up")} via {input.GetType().Name}" +
                          $"{(input is EditorXrInput e ? (e.HandRay ? " (hand ray)" : " (mouse ray)") : "")}, ray={hasRay}, " +
                          $"over={(hit != null ? hit.transform.parent.name : hitSomething ? "collider without target" : "nothing")}" +
                          $"{(kind != PinchKind.None ? $", gesture={kind} -> {(target != null ? target.transform.parent.name : "none")}" : "")}");
            _wasPinching = pinching;
        }

        bool _wasPinching;

        /// <summary>The pinchable control under <paramref name="ray"/>, within <see cref="MaxDistance"/>. The same test a finger's first frame uses.</summary>
        public PinchTarget TargetAlong(Ray ray) => Cast(ray, MaxDistance, out _, out var target) ? target : null;

        static bool Cast(Ray ray, float distance, out RaycastHit hit, out PinchTarget target)
        {
            target = null;
            hit = default;
            if (distance <= 0f || !Physics.Raycast(ray, out hit, distance)) return false;
            target = hit.collider.GetComponentInParent<PinchTarget>();
            return true;
        }

        // ---------- Visible pointer (hands and controllers, only near something pinchable; the mouse has its own cursor) ----------

        void DrawPointer(bool show, Ray ray, bool hitSomething, Vector3 hitPoint, bool onTarget, bool pinching)
        {
            if (_line == null) BuildPointer();
            _line.enabled = show;
            _cursor.gameObject.SetActive(show && hitSomething);
            if (!show) return;

            var end = hitSomething ? hitPoint : ray.GetPoint(IdleRayLength);
            // A target just behind the hand (inside BackReach) gets a short stub instead of a line pointing backwards.
            if (Vector3.Dot(end - ray.origin, ray.direction) < 0.02f) end = ray.origin + ray.direction * 0.02f;
            _line.SetPosition(0, ray.origin);
            _line.SetPosition(1, end);
            var col = pinching || onTarget ? Color.white : new Color(1f, 1f, 1f, 0.85f);
            _line.startColor = new Color(col.r, col.g, col.b, 0.45f); // fades in from the hand
            _line.endColor = col;

            if (hitSomething)
            {
                var cam = Camera.main;
                _cursor.position = hitPoint - ray.direction * 0.004f;
                if (cam != null) _cursor.rotation = Quaternion.LookRotation(_cursor.position - cam.transform.position);
                var size = (pinching ? 0.010f : 0.014f) * Mathf.Max(0.6f, Vector3.Distance(ray.origin, hitPoint));
                _cursor.localScale = new Vector3(size, size, 1f);
                _cursorR.material.color = col;
            }
        }

        void BuildPointer()
        {
            var lineGo = new GameObject("Pointer Ray");
            lineGo.transform.SetParent(transform, false);
            _line = lineGo.AddComponent<LineRenderer>();
            _line.positionCount = 2;
            _line.useWorldSpace = true;
            _line.startWidth = 0.005f; _line.endWidth = 0.0035f;
            _line.material = Ui.NewMaterial(Color.white);
            _line.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            _line.receiveShadows = false;
            _line.enabled = false;

            var c = Ui.Disc("Pointer Cursor", transform, Vector3.zero, 0.5f, Color.white, false); // diameter = localScale
            _cursor = c.transform;
            _cursorR = c.GetComponent<Renderer>();
            c.SetActive(false);
        }
    }
}
