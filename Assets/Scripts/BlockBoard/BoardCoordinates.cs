// BoardCoordinates.cs
// The one place that defines how board cells map to positions. Pure math, no scene objects,
// so every script (spawner, area, your own game code) gives the same answer.
//
// Board space (same as docs/PROTOCOL.md section 2)
//  - Origin = front-left outer corner of cell R1C1, on the board surface.
//  - +X = C1 → C4 (col 0 → cols-1, left → right as seen from the user)
//  - +Z = R1 → R6 (row 0 → rows-1, nearest the user → farthest)
//  - +Y = up, away from the board surface
//  - Cell (row, col) covers x in [col, col+1) * cellSize and z in [row, row+1) * cellSize.
//  - Cell center = ((col + 0.5) * cellSize, 0, (row + 0.5) * cellSize).
//
// To get world positions, put these "local" positions through the board origin transform
// (TransformPoint / InverseTransformPoint). BlockBoardSpawner does that for you.

using UnityEngine;

public static class BoardCoordinates
{
    public const int DefaultRows = 6;
    public const int DefaultCols = 4;

    // ------------------------------------------------------------ labels and indices

    /// <summary>(row, col) → printed label, e.g. (0, 2) → "R1C3".</summary>
    public static string CellLabel(int row, int col)
    {
        return "R" + (row + 1) + "C" + (col + 1);
    }

    /// <summary>
    /// Printed label → (row, col). Accepts "R1C3", "r1c3" and surrounding spaces.
    /// Does not check the board size; use IsInside for that.
    /// </summary>
    public static bool TryParseLabel(string label, out int row, out int col)
    {
        row = -1;
        col = -1;
        if (string.IsNullOrEmpty(label)) return false;
        string s = label.Trim().ToUpperInvariant();
        if (s.Length < 4 || s[0] != 'R') return false;
        int c = s.IndexOf('C', 1);
        if (c < 2 || c == s.Length - 1) return false;
        int r1, c1;
        if (!int.TryParse(s.Substring(1, c - 1), out r1)) return false;
        if (!int.TryParse(s.Substring(c + 1), out c1)) return false;
        if (r1 < 1 || c1 < 1) return false;
        row = r1 - 1;
        col = c1 - 1;
        return true;
    }

    /// <summary>Index into state.cells: row * cols + col.</summary>
    public static int CellIndex(int row, int col, int cols = DefaultCols)
    {
        return row * cols + col;
    }

    /// <summary>Index into state.cells → (row, col).</summary>
    public static void IndexToCell(int index, int cols, out int row, out int col)
    {
        row = index / cols;
        col = index % cols;
    }

    public static bool IsInside(int row, int col, int rows = DefaultRows, int cols = DefaultCols)
    {
        return row >= 0 && row < rows && col >= 0 && col < cols;
    }

    // ------------------------------------------------------------ cell → board space

    /// <summary>Cell center in board space, lifted by height along +Y.</summary>
    public static Vector3 CellCenterLocal(int row, int col, float cellSize, float height = 0f)
    {
        return new Vector3((col + 0.5f) * cellSize, height, (row + 0.5f) * cellSize);
    }

    /// <summary>Front-left corner of a cell in board space (the cell's own "origin").</summary>
    public static Vector3 CellCornerLocal(int row, int col, float cellSize)
    {
        return new Vector3(col * cellSize, 0f, row * cellSize);
    }

    /// <summary>A flat box covering one cell in board space (thickness along Y).</summary>
    public static Bounds CellBoundsLocal(int row, int col, float cellSize, float thickness = 0f)
    {
        return new Bounds(CellCenterLocal(row, col, cellSize, thickness * 0.5f),
                          new Vector3(cellSize, thickness, cellSize));
    }

    /// <summary>Board size in board space: x = width (C1..C4), y = depth (R1..R6).</summary>
    public static Vector2 BoardSize(int rows, int cols, float cellSize)
    {
        return new Vector2(cols * cellSize, rows * cellSize);
    }

    /// <summary>Board center on the surface, in board space.</summary>
    public static Vector3 BoardCenterLocal(int rows, int cols, float cellSize)
    {
        return new Vector3(cols * cellSize * 0.5f, 0f, rows * cellSize * 0.5f);
    }

    // ------------------------------------------------------------ board space → cell

    /// <summary>
    /// Continuous cell coordinates: x = column, y = row, in cells. (0, 0) is the front-left
    /// corner of R1C1, (0.5, 0.5) its center. Useful for blending between cells.
    /// </summary>
    public static Vector2 LocalToGrid(Vector3 local, float cellSize)
    {
        if (cellSize <= 0f) return Vector2.zero;
        return new Vector2(local.x / cellSize, local.z / cellSize);
    }

    /// <summary>
    /// Board-space point → the cell it lies over (height is ignored).
    /// Returns false (row/col still filled in) if the point is outside the board.
    /// The far edges belong to the last row/column, so the whole board area counts as inside.
    /// </summary>
    public static bool TryLocalToCell(Vector3 local, float cellSize, int rows, int cols, out int row, out int col)
    {
        row = -1;
        col = -1;
        if (cellSize <= 0f || rows <= 0 || cols <= 0) return false;
        float gx = local.x / cellSize;
        float gz = local.z / cellSize;
        col = Mathf.FloorToInt(gx);
        row = Mathf.FloorToInt(gz);
        // Exactly on the far edge (x == width or z == depth): count it as the last cell.
        if (col == cols && Mathf.Approximately(gx, cols)) col = cols - 1;
        if (row == rows && Mathf.Approximately(gz, rows)) row = rows - 1;
        return IsInside(row, col, rows, cols);
    }

    /// <summary>Board-space point → nearest cell on the board (always a valid cell).</summary>
    public static void NearestCell(Vector3 local, float cellSize, int rows, int cols, out int row, out int col)
    {
        if (cellSize <= 0f) { row = 0; col = 0; return; }
        col = Mathf.Clamp(Mathf.FloorToInt(local.x / cellSize), 0, cols - 1);
        row = Mathf.Clamp(Mathf.FloorToInt(local.z / cellSize), 0, rows - 1);
    }
}
