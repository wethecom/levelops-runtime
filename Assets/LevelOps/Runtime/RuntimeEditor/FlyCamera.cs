using UnityEngine;
using UnityEngine.InputSystem;

namespace LevelOps
{
    /// <summary>
    /// Runtime spectator / fly camera (new Input System). Hold right mouse to look;
    /// WASD to move, Q/E (or Space/Ctrl) for down/up, Shift to boost, scroll to change
    /// speed. Look is gated behind right-mouse so left-click stays free for painting,
    /// and the cursor only locks while looking so the palette UI remains usable.
    /// Drop this on the Camera you paint with.
    /// </summary>
    [AddComponentMenu("LevelOps/Fly Camera")]
    [RequireComponent(typeof(Camera))]
    public class FlyCamera : MonoBehaviour
    {
        [Header("Movement")]
        [Tooltip("Base movement speed in units/second.")]
        public float moveSpeed = 10f;
        [Tooltip("Speed multiplier while Shift is held.")]
        public float boostMultiplier = 3f;
        [Tooltip("Min / max move speed reachable via the scroll wheel.")]
        public float minSpeed = 1f;
        public float maxSpeed = 200f;
        [Tooltip("How fast the scroll wheel changes move speed.")]
        public float scrollSpeedStep = 2f;
        [Tooltip("Smoothing applied to movement (0 = instant).")]
        [Range(0f, 0.95f)] public float moveSmoothing = 0.1f;

        [Header("Look")]
        [Tooltip("Mouse look sensitivity (degrees per pixel).")]
        public float lookSensitivity = 0.12f;
        [Tooltip("Clamp for vertical look, in degrees.")]
        public float pitchClamp = 89f;
        [Tooltip("Require holding right mouse to rotate. If false, the camera always looks with the mouse.")]
        public bool holdRightMouseToLook = true;
        [Tooltip("Lock & hide the cursor while looking.")]
        public bool lockCursorWhileLooking = true;

        private float _yaw;
        private float _pitch;
        private Vector3 _smoothVel;
        private bool _looking;

        private void OnEnable()
        {
            Vector3 e = transform.eulerAngles;
            _yaw = e.y;
            _pitch = NormalizePitch(e.x);
        }

        private void OnDisable()
        {
            SetLooking(false);
        }

        private static float NormalizePitch(float x)
        {
            // Convert 0..360 euler to -180..180 so clamping behaves.
            if (x > 180f) x -= 360f;
            return x;
        }

        private void Update()
        {
            var keyboard = Keyboard.current;
            var mouse = Mouse.current;
            if (mouse == null) return;

            HandleLookState(mouse);
            if (_looking) HandleLook(mouse);
            HandleSpeed(mouse);
            HandleMove(keyboard);
        }

        private void HandleLookState(Mouse mouse)
        {
            bool wantLook = !holdRightMouseToLook || mouse.rightButton.isPressed;
            if (wantLook != _looking) SetLooking(wantLook);
        }

        private void SetLooking(bool looking)
        {
            _looking = looking;
            if (!lockCursorWhileLooking) return;

            if (looking)
            {
                Cursor.lockState = CursorLockMode.Locked;
                Cursor.visible = false;
            }
            else
            {
                Cursor.lockState = CursorLockMode.None;
                Cursor.visible = true;
            }
        }

        private void HandleLook(Mouse mouse)
        {
            Vector2 delta = mouse.delta.ReadValue();
            _yaw += delta.x * lookSensitivity;
            _pitch -= delta.y * lookSensitivity;
            _pitch = Mathf.Clamp(_pitch, -pitchClamp, pitchClamp);
            transform.rotation = Quaternion.Euler(_pitch, _yaw, 0f);
        }

        private void HandleSpeed(Mouse mouse)
        {
            float scroll = mouse.scroll.ReadValue().y;
            if (Mathf.Abs(scroll) < 0.01f) return;
            // Hold right mouse (looking) so scroll-to-speed doesn't clash with UI / brush radius.
            if (holdRightMouseToLook && !_looking) return;
            moveSpeed = Mathf.Clamp(moveSpeed + Mathf.Sign(scroll) * scrollSpeedStep, minSpeed, maxSpeed);
        }

        private void HandleMove(Keyboard keyboard)
        {
            if (keyboard == null) return;

            Vector3 dir = Vector3.zero;
            if (keyboard.wKey.isPressed) dir += Vector3.forward;
            if (keyboard.sKey.isPressed) dir += Vector3.back;
            if (keyboard.aKey.isPressed) dir += Vector3.left;
            if (keyboard.dKey.isPressed) dir += Vector3.right;

            // Vertical: E / Space up, Q / Ctrl down.
            if (keyboard.eKey.isPressed || keyboard.spaceKey.isPressed) dir += Vector3.up;
            if (keyboard.qKey.isPressed || keyboard.leftCtrlKey.isPressed) dir += Vector3.down;

            float speed = moveSpeed;
            if (keyboard.leftShiftKey.isPressed || keyboard.rightShiftKey.isPressed) speed *= boostMultiplier;

            // Horizontal axes are camera-relative; vertical stays world-up for predictable flying.
            Vector3 world =
                transform.right * dir.x +
                Vector3.up * dir.y +
                transform.forward * dir.z;

            Vector3 target = world.sqrMagnitude > 1f ? world.normalized : world;
            target *= speed;

            // Exponential smoothing toward the target velocity.
            float t = moveSmoothing <= 0f ? 1f : 1f - Mathf.Pow(moveSmoothing, Time.unscaledDeltaTime * 60f);
            _smoothVel = Vector3.Lerp(_smoothVel, target, t);
            transform.position += _smoothVel * Time.unscaledDeltaTime;
        }
    }
}
