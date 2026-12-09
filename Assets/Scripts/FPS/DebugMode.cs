// DebugMode.cs
// One switch for everything that is only for testing. L on the keyboard (or Options on a DualSense) turns it
// on and off (BoardDebugWindow listens for the key). On shows:
//  - the board debug window (top right),
//  - the floor visuals of the board area: outline, cell grid and cell labels R1C1 ... (BlockBoardArea),
//  - the status panel at the top left (BoardStatusHud: board connection, events, controls),
//  - the server address field in the prompt bar.
// Off when Play starts, unless BoardDebugWindow > Show is on. Every change is logged ([Debug] debug mode on / off).

using System;
using UnityEngine;

public static class DebugMode
{
    public static bool On { get; private set; }

    /// <summary>Raised after every change, with the new state.</summary>
    public static event Action<bool> Changed;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics()   // also correct with "Enter Play Mode Options" (no domain reload)
    {
        On = false;
        Changed = null;
    }

    public static void Set(bool on, string source = null)
    {
        On = on;
        foreach (BlockBoardArea area in FindAreas()) area.SetVisualsVisible(on);
        if (Changed != null) Changed(on);
        Debug.Log("[Debug] debug mode " + (on ? "on" : "off") + (string.IsNullOrEmpty(source) ? "" : " (" + source + ")") +
                  ": board debug window, status panel, floor grid and labels, server address in the prompt bar");
    }

    public static void Toggle(string source)
    {
        Set(!On, source);
    }

    static BlockBoardArea[] FindAreas()
    {
#if UNITY_2023_1_OR_NEWER
        return UnityEngine.Object.FindObjectsByType<BlockBoardArea>(FindObjectsSortMode.None);
#else
        return UnityEngine.Object.FindObjectsOfType<BlockBoardArea>();
#endif
    }
}
