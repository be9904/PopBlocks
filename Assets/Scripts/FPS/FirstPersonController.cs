// FirstPersonController.cs
// First-person player for the desktop scene (PopBlocks_FPS): walk around the life-size pop-up room.
//
// Controls: the gamepad (a PS5 DualSense) moves the player. Keyboard + mouse movement is off by default
// (keyboardMouseControls); the keyboard still types prompts (Enter) and toggles the panels (L, F1), and the mouse
// stays free for clicking the prompt bar.
//  - While the prompt bar is open (PromptBar.IsTyping) the gamepad does not move the player.
//  - Gamepad: left stick walks, click L3 (left stick) to run, X (Cross) jumps,
//    right stick looks around, Create goes back to the start point.
//    Square / Circle turn the object you stand next to (BlockRotator).
//  - With keyboardMouseControls on: click the Game view to capture the mouse, Esc to release it,
//    WASD or arrow keys walk, hold Shift to run, Space jumps, mouse looks around, Backspace goes back to the start.
//    L3 is a toggle by default: one click starts running, it stops when you stop moving or click again.
//    Turn off L3 Run Toggle to run only while L3 is held.
//    DualSenseSupport adds light bar, rumble and touchpad extras; it is added by itself (autoAddDualSenseSupport).
//
// Real scale: 1 Unity unit = 1 m. The defaults are an average adult: eye height 1.6 m, body 1.75 m tall
// with a 0.3 m radius, walking at 1.4 m/s (normal walking pace), running at 3 m/s, jumping 0.4 m high.
// The camera is a child of this object; ApplyBody() puts it at eyeHeight above the feet.

using UnityEngine;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

[RequireComponent(typeof(CharacterController))]
public class FirstPersonController : MonoBehaviour
{
    [Header("Body (meters)")]
    [Tooltip("Camera height above the floor (average adult eye height is about 1.5 to 1.7 m)")]
    public float eyeHeight = 1.6f;
    [Tooltip("Height of the collision capsule (the person's height)")]
    public float bodyHeight = 1.75f;
    [Tooltip("Radius of the collision capsule (about half the shoulder width)")]
    public float bodyRadius = 0.3f;

    [Header("Walk and run (meters per second)")]
    public float walkSpeed = 1.4f;
    [Tooltip("Speed while running (hold Shift, or click L3 on a gamepad)")]
    public float runSpeed = 3.0f;
    [Tooltip("How quickly the speed changes on the ground (m/s²)")]
    public float acceleration = 10f;
    [Tooltip("Share of the ground acceleration you keep in the air (0 = no steering while jumping)")]
    [Range(0f, 1f)] public float airControl = 0.3f;
    [Tooltip("On: one L3 click starts running until you stop moving or click again. Off: run while L3 is held")]
    public bool l3RunToggle = true;

    [Header("Jump")]
    [Tooltip("Space on the keyboard, X (Cross) on a DualSense, A on an Xbox pad")]
    public bool enableJump = true;
    [Tooltip("Jump height in meters (a standing adult jump is about 0.3 to 0.5 m)")]
    public float jumpHeight = 0.4f;
    public float gravity = -9.81f;
    [Tooltip("A jump pressed this many seconds before landing still happens")]
    public float jumpBuffer = 0.12f;
    [Tooltip("You can still jump this many seconds after walking off an edge")]
    public float coyoteTime = 0.1f;

    [Header("Look")]
    [Tooltip("The camera (a child of this object). Empty = the first Camera in the children")]
    public Transform cameraTransform;
    [Tooltip("Degrees per mouse pixel")]
    public float mouseSensitivity = 0.1f;
    [Tooltip("Degrees per second with the right stick pushed all the way")]
    public float gamepadLookSpeed = 150f;
    public bool invertY = false;
    [Tooltip("How far up or down you can look (degrees)")]
    public float pitchLimit = 85f;
    [Tooltip("Capture the mouse as soon as Play starts (only with Keyboard Mouse Controls)")]
    public bool lockCursorOnStart = true;

    [Header("Keyboard and mouse")]
    [Tooltip("Off (default): only the gamepad moves the player; the mouse stays free. On: WASD / Shift / Space / mouse look / Backspace too")]
    public bool keyboardMouseControls = false;

    [Header("Gamepad")]
    [Tooltip("Add DualSenseSupport (Console log, light bar, rumble) when the scene has none")]
    public bool autoAddDualSenseSupport = true;
    [Tooltip("Add BlockRotator (Square / Circle turn the object you stand next to) when the scene has none")]
    public bool autoAddBlockRotator = true;
    [Tooltip("Add FpsRendering (this scene's render pipeline, reflection probe updates, no Rendering Debugger) when the scene has none")]
    public bool autoAddFpsRendering = true;

    /// <summary>False = the player ignores keyboard, mouse and gamepad (gravity still works). PromptBar sets it while typing.</summary>
    public bool InputEnabled { get; set; } = true;

    /// <summary>True while the player runs (Shift held, or L3 run on).</summary>
    public bool IsRunning { get; private set; }
    /// <summary>True while the feet are on the ground.</summary>
    public bool IsGrounded { get; private set; }

    CharacterController cc;
    Vector3 horizontalVelocity;
    float verticalVelocity;
    float yaw;
    float pitch;
    Vector3 spawnPosition;
    float spawnYaw;
    bool stickRun;              // L3 run is on (toggle mode)
    float stickIdleTime;        // seconds the left stick has been near the center
    float jumpPressedAt = -10f;
    float lastGroundedAt = -10f;

    public bool CursorLocked { get { return Cursor.lockState == CursorLockMode.Locked; } }

    void Awake()
    {
        cc = GetComponent<CharacterController>();
        if (cameraTransform == null)
        {
            Camera cam = GetComponentInChildren<Camera>();
            if (cam != null) cameraTransform = cam.transform;
        }
        ApplyBody();
        yaw = transform.eulerAngles.y;
        if (cameraTransform != null)
        {
            float p = cameraTransform.localEulerAngles.x;
            pitch = p > 180f ? p - 360f : p;
        }
        spawnPosition = transform.position;
        spawnYaw = yaw;
        if (autoAddDualSenseSupport && FindFirstObjectByType<DualSenseSupport>() == null)
            gameObject.AddComponent<DualSenseSupport>();
        if (autoAddFpsRendering && FindFirstObjectByType<FpsRendering>() == null)
            gameObject.AddComponent<FpsRendering>();
        if (autoAddBlockRotator && FindFirstObjectByType<BlockRotator>() == null)
        {
            var rotator = gameObject.AddComponent<BlockRotator>();
            if (cameraTransform != null) rotator.viewer = cameraTransform.GetComponent<Camera>();
        }
    }

    void Start()
    {
        SetCursorLocked(keyboardMouseControls && lockCursorOnStart);
    }

    void OnDisable()
    {
        SetCursorLocked(false);
    }

    void OnValidate()
    {
        bodyRadius = Mathf.Max(0.05f, bodyRadius);
        bodyHeight = Mathf.Max(bodyHeight, bodyRadius * 2f);
        eyeHeight = Mathf.Clamp(eyeHeight, 0.2f, bodyHeight);
        jumpHeight = Mathf.Max(0f, jumpHeight);
        gravity = Mathf.Min(-0.1f, gravity);
    }

    void Update()
    {
        bool active = InputEnabled && !PromptBar.IsTyping;
        if (active)
        {
            if (keyboardMouseControls) UpdateCursor();
            else if (CursorLocked) SetCursorLocked(false);
            Look();
        }
        Move(active);
        if (transform.position.y < -20f || (active && ResetPressed())) TeleportTo(spawnPosition, spawnYaw);
    }

    // ------------------------------------------------------------ public API

    /// <summary>Applies eyeHeight, bodyHeight and bodyRadius to the CharacterController and the camera.</summary>
    public void ApplyBody()
    {
        if (cc == null) cc = GetComponent<CharacterController>();
        if (cc != null)
        {
            cc.height = bodyHeight;
            cc.radius = bodyRadius;
            cc.center = new Vector3(0f, bodyHeight * 0.5f, 0f);   // this transform = the feet
            cc.stepOffset = Mathf.Min(0.3f, bodyHeight * 0.5f);
            cc.slopeLimit = 45f;
            cc.skinWidth = Mathf.Max(0.01f, bodyRadius * 0.1f);
            cc.minMoveDistance = 0f;
        }
        if (cameraTransform != null) cameraTransform.localPosition = new Vector3(0f, eyeHeight, 0f);
    }

    /// <summary>
    /// Moves the player (feet) to a world position, facing yawDegrees, looking straight ahead.
    /// makeSpawn = true also makes it the point Backspace goes back to.
    /// </summary>
    public void TeleportTo(Vector3 feet, float yawDegrees, bool makeSpawn = false)
    {
        bool wasEnabled = cc != null && cc.enabled;
        if (cc != null) cc.enabled = false;   // a CharacterController ignores position changes while enabled
        transform.position = feet;
        yaw = yawDegrees;
        pitch = 0f;
        transform.rotation = Quaternion.Euler(0f, yaw, 0f);
        if (cameraTransform != null) cameraTransform.localRotation = Quaternion.identity;
        horizontalVelocity = Vector3.zero;
        verticalVelocity = 0f;
        stickRun = false;
        if (cc != null) cc.enabled = wasEnabled;
        if (makeSpawn)
        {
            spawnPosition = feet;
            spawnYaw = yawDegrees;
        }
    }

    public void SetCursorLocked(bool locked)
    {
        Cursor.lockState = locked ? CursorLockMode.Locked : CursorLockMode.None;
        Cursor.visible = !locked;
    }

    // ------------------------------------------------------------ input

    void UpdateCursor()
    {
#if ENABLE_INPUT_SYSTEM
        Keyboard k = Keyboard.current;
        Mouse m = Mouse.current;
        if (k != null && k.escapeKey.wasPressedThisFrame) SetCursorLocked(false);
        else if (!CursorLocked && m != null && m.leftButton.wasPressedThisFrame
                 && !ScreenUi.ContainsScreenPoint(m.position.ReadValue())) SetCursorLocked(true);   // clicks on panels stay there
#else
        if (Input.GetKeyDown(KeyCode.Escape)) SetCursorLocked(false);
        else if (!CursorLocked && Input.GetMouseButtonDown(0) && !ScreenUi.ContainsScreenPoint(Input.mousePosition)) SetCursorLocked(true);
#endif
    }

    bool ResetPressed()
    {
#if ENABLE_INPUT_SYSTEM
        Keyboard k = Keyboard.current;
        Gamepad g = Gamepad.current;
        return (keyboardMouseControls && k != null && k.backspaceKey.wasPressedThisFrame) ||
               (g != null && g.selectButton.wasPressedThisFrame);
#else
        return keyboardMouseControls && Input.GetKeyDown(KeyCode.Backspace);
#endif
    }

    void Look()
    {
        Vector2 d = Vector2.zero;   // degrees to turn this frame
#if ENABLE_INPUT_SYSTEM
        Mouse m = Mouse.current;
        if (keyboardMouseControls && m != null && CursorLocked) d += m.delta.ReadValue() * mouseSensitivity;
        Gamepad g = Gamepad.current;
        if (g != null) d += g.rightStick.ReadValue() * (gamepadLookSpeed * Time.deltaTime);
#else
        if (keyboardMouseControls && CursorLocked) d += new Vector2(Input.GetAxisRaw("Mouse X"), Input.GetAxisRaw("Mouse Y")) * (mouseSensitivity * 20f);
#endif
        yaw += d.x;
        pitch = Mathf.Clamp(pitch + (invertY ? d.y : -d.y), -pitchLimit, pitchLimit);
        transform.rotation = Quaternion.Euler(0f, yaw, 0f);
        if (cameraTransform != null) cameraTransform.localRotation = Quaternion.Euler(pitch, 0f, 0f);
    }

    void Move(bool active)
    {
        if (cc == null || !cc.enabled) return;
        float dt = Time.deltaTime;

        // ---- read input (none while typing a prompt: the player only falls / stands)
        Vector2 input = Vector2.zero;
        bool shiftRun = false;
        bool jump = false;
        if (!active) stickRun = false;
        else
        {
#if ENABLE_INPUT_SYSTEM
            Keyboard k = keyboardMouseControls ? Keyboard.current : null;
            if (k != null)
            {
                if (k.wKey.isPressed || k.upArrowKey.isPressed) input.y += 1f;
                if (k.sKey.isPressed || k.downArrowKey.isPressed) input.y -= 1f;
                if (k.dKey.isPressed || k.rightArrowKey.isPressed) input.x += 1f;
                if (k.aKey.isPressed || k.leftArrowKey.isPressed) input.x -= 1f;
                shiftRun = k.leftShiftKey.isPressed || k.rightShiftKey.isPressed;   // hold to run
                jump |= k.spaceKey.wasPressedThisFrame;
            }
            Gamepad g = Gamepad.current;
            if (g != null)
            {
                Vector2 stick = g.leftStick.ReadValue();
                input += stick;
                UpdateStickRun(stick, g.leftStickButton.wasPressedThisFrame, g.leftStickButton.isPressed, dt);
                jump |= g.buttonSouth.wasPressedThisFrame;                         // X (Cross) on a DualSense
            }
            else stickRun = false;
#else
            if (keyboardMouseControls)
            {
                input = new Vector2(Input.GetAxisRaw("Horizontal"), Input.GetAxisRaw("Vertical"));
                shiftRun = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
                jump = Input.GetKeyDown(KeyCode.Space);
            }
#endif
        }
        input = Vector2.ClampMagnitude(input, 1f);

        // ---- ground check, jump (with a short buffer before landing and a short grace after leaving an edge)
        float now = Time.time;
        bool grounded = cc.isGrounded;
        if (grounded) lastGroundedAt = now;
        if (jump) jumpPressedAt = now;
        if (grounded && verticalVelocity < 0f) verticalVelocity = -1f;   // keeps the capsule pressed onto the floor

        if (enableJump && jumpHeight > 0f && verticalVelocity <= 0f
            && now - jumpPressedAt <= jumpBuffer && now - lastGroundedAt <= coyoteTime)
        {
            verticalVelocity = Mathf.Sqrt(2f * jumpHeight * -gravity);
            jumpPressedAt = -10f;
            lastGroundedAt = -10f;   // no second jump from the same ground contact
            grounded = false;
        }
        verticalVelocity += gravity * dt;

        // ---- walk / run
        bool moving = input.sqrMagnitude > 0.01f;
        IsRunning = moving && (shiftRun || stickRun);
        float speed = IsRunning ? runSpeed : walkSpeed;
        Vector3 target = (transform.right * input.x + transform.forward * input.y) * speed;
        float accel = grounded ? acceleration : acceleration * airControl;
        horizontalVelocity = Vector3.MoveTowards(horizontalVelocity, target, accel * dt);

        CollisionFlags hit = cc.Move((horizontalVelocity + Vector3.up * verticalVelocity) * dt);
        if ((hit & CollisionFlags.Above) != 0 && verticalVelocity > 0f) verticalVelocity = 0f;   // bumped the ceiling
        IsGrounded = cc.isGrounded;
    }

    // L3: toggle (default) or hold. In toggle mode running ends by itself once the stick has been
    // near the center for a moment, so you do not keep running after you stop.
    void UpdateStickRun(Vector2 stick, bool clicked, bool held, float dt)
    {
        if (!l3RunToggle)
        {
            stickRun = held;
            return;
        }
        if (clicked)
        {
            stickRun = !stickRun;
            stickIdleTime = 0f;   // a short moment to start moving after the click
        }
        stickIdleTime = stick.sqrMagnitude < 0.04f ? stickIdleTime + dt : 0f;
        if (stickRun && stickIdleTime > 0.3f) stickRun = false;
    }
}
