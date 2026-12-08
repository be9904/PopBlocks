// ScreenUi.cs
// Screen areas covered by the on-screen panels (prompt bar, board debug panel), so that a mouse click
// there goes to the panel instead of capturing the mouse for looking around (FirstPersonController).
// Panels call Set every frame they are drawn and Clear when they are hidden.

using System.Collections.Generic;
using UnityEngine;

public static class ScreenUi
{
    static readonly Dictionary<object, Rect> rects = new Dictionary<object, Rect>();

    /// <summary>Sets (or moves) the area of a panel, in GUI coordinates (origin top-left).</summary>
    public static void Set(object owner, Rect guiRect) { rects[owner] = guiRect; }

    public static void Clear(object owner) { rects.Remove(owner); }

    /// <summary>True if a screen position (origin bottom-left, like Mouse.position) is over a panel.</summary>
    public static bool ContainsScreenPoint(Vector2 screen)
    {
        Vector2 gui = new Vector2(screen.x, Screen.height - screen.y);
        foreach (Rect r in rects.Values)
            if (r.Contains(gui)) return true;
        return false;
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() { rects.Clear(); }
}
