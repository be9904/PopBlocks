// DualSenseSupport.cs
// PS5 DualSense (and PS4 DualShock 4) controller support for the desktop FPS scene.
//
// No extra plugin is needed: the Input System package already in the project has a DualSense driver
// (DualSenseGamepadHID), and FirstPersonController reads any gamepad, so the controller works together
// with the keyboard and mouse as soon as it is plugged in. This component adds the PlayStation extras:
//  - Console log when a gamepad connects or disconnects: [Gamepad] DualSense (DualSense Wireless Controller) connected
//  - Light bar shows the board: blue = board connected, amber = waiting for the board.
//    A placed block flashes green, a removed block red, an unknown block purple.
//  - A short rumble when a block is placed or removed.
//  - Touchpad press shows or hides the status panel (BoardStatusHud).
// Light bar and rumble work over USB only; Unity does not support them over Bluetooth (input still works).
//
// FirstPersonController adds this component by itself when the scene has none (autoAddDualSenseSupport).

using UnityEngine;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.DualShock;
#endif

public class DualSenseSupport : MonoBehaviour
{
    [Tooltip("Empty = the first BlockBoardReceiver in the scene")]
    public BlockBoardReceiver receiver;
    [Tooltip("Empty = the first BoardStatusHud in the scene")]
    public BoardStatusHud hud;

    [Header("Feedback")]
    public bool lightBar = true;
    public bool rumble = true;
    [Range(0f, 1f)] public float rumbleStrength = 0.35f;
    public float rumbleSeconds = 0.12f;
    public float flashSeconds = 0.4f;

    [Header("Light bar colors")]
    public Color connectedColor = new Color(0.10f, 0.35f, 1.00f);
    public Color waitingColor = new Color(1.00f, 0.45f, 0.00f);
    public Color placedColor = new Color(0.10f, 1.00f, 0.25f);
    public Color removedColor = new Color(1.00f, 0.10f, 0.10f);
    public Color unknownColor = new Color(0.70f, 0.20f, 1.00f);

#if ENABLE_INPUT_SYSTEM
    DualShockGamepad pad;   // the PlayStation controller in use (DualSense or DualShock 4), or null
    float rumbleUntil;
    bool rumbling;
    float flashUntil;
    Color flashColor;
    Color lastSent;
    bool sentColor;

    /// <summary>The PlayStation controller in use, or null.</summary>
    public DualShockGamepad Pad { get { return pad; } }

    void OnEnable()
    {
        if (receiver == null) receiver = FindFirstObjectByType<BlockBoardReceiver>();
        if (hud == null) hud = FindFirstObjectByType<BoardStatusHud>();
        if (receiver != null)
        {
            receiver.BlockPlaced += OnPlaced;
            receiver.BlockRemoved += OnRemoved;
            receiver.UnknownBlock += OnUnknown;
        }
        InputSystem.onDeviceChange += OnDeviceChange;

        foreach (Gamepad g in Gamepad.all)
            Debug.Log("[Gamepad] " + Describe(g) + " found");
        PickPad();
    }

    void OnDisable()
    {
        InputSystem.onDeviceChange -= OnDeviceChange;
        if (receiver != null)
        {
            receiver.BlockPlaced -= OnPlaced;
            receiver.BlockRemoved -= OnRemoved;
            receiver.UnknownBlock -= OnUnknown;
        }
        if (pad != null && pad.added)
        {
            pad.SetMotorSpeeds(0f, 0f);
            if (lightBar) pad.SetLightBarColor(new Color(0f, 0f, 0.6f));   // back to a plain blue
        }
        pad = null;
    }

    void OnDeviceChange(InputDevice device, InputDeviceChange change)
    {
        if (!(device is Gamepad)) return;
        switch (change)
        {
            case InputDeviceChange.Added:
            case InputDeviceChange.Reconnected:
                Debug.Log("[Gamepad] " + Describe(device) + " connected");
                break;
            case InputDeviceChange.Removed:
            case InputDeviceChange.Disconnected:
                Debug.Log("[Gamepad] " + Describe(device) + " disconnected");
                if (device == pad) pad = null;
                break;
            default:
                return;
        }
        PickPad();
    }

    /// <summary>"DualSense (DualSense Wireless Controller)" etc.</summary>
    public static string Describe(InputDevice d)
    {
        string kind = d is DualSenseGamepadHID ? "DualSense" : d is DualShockGamepad ? "DualShock" : "Gamepad";
        return kind + " (" + d.displayName + ")";
    }

    // Prefer the gamepad used last (Gamepad.current) if it is a PlayStation controller.
    void PickPad()
    {
        DualShockGamepad best = null;
        foreach (Gamepad g in Gamepad.all)
        {
            DualShockGamepad ds = g as DualShockGamepad;
            if (ds == null || !ds.added) continue;
            best = ds;
            if (g == Gamepad.current) break;
        }
        if (best != pad)
        {
            pad = best;
            sentColor = false;   // send the light bar color again to the new controller
        }
    }

    void Update()
    {
        if (pad == null || !pad.added) return;
        if (Gamepad.current != pad && Gamepad.current is DualShockGamepad) PickPad();

        if (hud != null && pad.touchpadButton.wasPressedThisFrame) hud.show = !hud.show;

        float now = Time.unscaledTime;
        if (rumbling && now >= rumbleUntil)
        {
            pad.SetMotorSpeeds(0f, 0f);
            rumbling = false;
        }
        if (lightBar)
        {
            Color c = now < flashUntil ? flashColor
                    : (receiver != null && receiver.IsConnected ? connectedColor : waitingColor);
            if (!sentColor || c != lastSent)
            {
                pad.SetLightBarColor(c);
                lastSent = c;
                sentColor = true;
            }
        }
    }

    void OnPlaced(BlockEvent e) { Feedback(placedColor, 0.3f, 1f); }      // short high buzz
    void OnRemoved(BlockEvent e) { Feedback(removedColor, 1f, 0.3f); }    // short low thud
    void OnUnknown(BlockEvent e) { Feedback(unknownColor, 1f, 1f); }

    void Feedback(Color color, float low, float high)
    {
        if (pad == null || !pad.added) return;
        float now = Time.unscaledTime;
        flashColor = color;
        flashUntil = now + flashSeconds;
        if (rumble && rumbleStrength > 0f)
        {
            pad.SetMotorSpeeds(low * rumbleStrength, high * rumbleStrength);
            rumbling = true;
            rumbleUntil = now + rumbleSeconds;
        }
    }
#endif
}
