// ScreenUi.cs
// Screen areas covered by the on-screen panels (prompt bar, board debug panel), so that a mouse click
// there goes to the panel instead of capturing the mouse for looking around (FirstPersonController).
// Panels call Set every frame they are drawn and Clear when they are hidden.
// Hidden: all on-screen UI off (U key, see PromptBar; Enter for a prompt brings it back). Every panel's OnGUI
// draws nothing while it is set; the 3D scene (and debug mode's floor grid / NavMesh overlay) stays.

using System.Collections.Generic;
using UnityEngine;

public static class ScreenUi
{
    static readonly Dictionary<object, Rect> rects = new Dictionary<object, Rect>();

    /// <summary>True while all on-screen UI is hidden (U). Panels return from OnGUI at once.</summary>
    public static bool Hidden { get; private set; }

    /// <summary>Hides or shows all on-screen UI.</summary>
    public static void SetHidden(bool hidden)
    {
        if (Hidden == hidden) return;
        Hidden = hidden;
        if (hidden) rects.Clear();   // nothing on screen to click
        Debug.Log("[UI] " + (hidden ? "all on-screen UI hidden (U shows it again)" : "on-screen UI shown (U hides it)"));
    }

    public static void ToggleHidden() { SetHidden(!Hidden); }

    /// <summary>Sets (or moves) the area of a panel, in GUI coordinates (origin top-left).</summary>
    public static void Set(object owner, Rect guiRect) { rects[owner] = guiRect; }

    public static void Clear(object owner) { rects.Remove(owner); }

    /// <summary>True if a screen position (origin bottom-left, like Mouse.position) is over a panel.</summary>
    public static bool ContainsScreenPoint(Vector2 screen)
    {
        if (Hidden) return false;
        Vector2 gui = new Vector2(screen.x, Screen.height - screen.y);
        foreach (Rect r in rects.Values)
            if (r.Contains(gui)) return true;
        return false;
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() { rects.Clear(); Hidden = false; }
}
