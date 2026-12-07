// BlockBoardSpawner.cs
// Listens to BlockBoardReceiver and spawns an object on the cell where a block is placed,
// and destroys it when the block is lifted. It is an example and a starting point for the
// coordinate mapping; change OnPlaced / OnRemoved to fit the game.
//
// Coordinates (same as PROTOCOL.md)
//  - boardOrigin = front-left outer corner of the board (outer corner of cell R1C1)
//  - +X = C1 → C4 (right), +Z = R1 → R6 (away from the user), +Y = up
//  - center of cell (row, col) = ((col + 0.5) * cellSize, 0, (row + 0.5) * cellSize) in boardOrigin space
//  - move, rotate or scale boardOrigin and the whole virtual board follows (useful for AR later)
//  - the math lives in BoardCoordinates.cs; this class adds the boardOrigin transform

using System;
using System.Collections.Generic;
using UnityEngine;

public class BlockBoardSpawner : MonoBehaviour
{
    [Tooltip("Leave empty to look on this GameObject, then in the scene")]
    public BlockBoardReceiver receiver;

    [Tooltip("Empty transform at the board's front-left corner (outer corner of R1C1). Empty = this transform")]
    public Transform boardOrigin;

    [Tooltip("Length of one cell side in Unity units. To match the real board (AR), use the real cell pitch in meters")]
    public float cellSize = 1f;

    [Tooltip("Height above the board surface for spawned objects")]
    public float heightOffset = 0f;

    [Serializable]
    public class BlockPrefab
    {
        public string id;          // e.g. "R10k" (name in the firmware's BLOCKS table)
        public GameObject prefab;  // spawned when this block is placed
    }

    [Tooltip("Prefab for each block id")]
    public List<BlockPrefab> prefabs = new List<BlockPrefab>();

    [Tooltip("Prefab for unknown blocks (?). Empty = gray cube")]
    public GameObject unknownPrefab;

    [Tooltip("Show a colored cube for ids without a prefab")]
    public bool cubeIfNoPrefab = true;

    readonly Dictionary<int, GameObject> spawned = new Dictionary<int, GameObject>();

    Transform Origin { get { return boardOrigin != null ? boardOrigin : transform; } }
    int RowCount { get { return receiver != null && receiver.Rows > 0 ? receiver.Rows : 6; } }
    int ColCount { get { return receiver != null && receiver.Cols > 0 ? receiver.Cols : 4; } }

    /// <summary>Rows / columns in use (from the board once it said hello, else 6 x 4).</summary>
    public int Rows { get { return RowCount; } }
    public int Cols { get { return ColCount; } }

    /// <summary>The transform that defines board space (boardOrigin, or this transform).</summary>
    public Transform BoardSpace { get { return Origin; } }

    /// <summary>Rotation that lines an object up with the board (+Z toward R6, +X toward C4).</summary>
    public Quaternion BoardRotation { get { return Origin.rotation; } }

    /// <summary>Cell center in boardOrigin space, lifted by heightOffset.</summary>
    public Vector3 CellToLocal(int row, int col)
    {
        return BoardCoordinates.CellCenterLocal(row, col, cellSize, heightOffset);
    }

    /// <summary>Cell center in world space.</summary>
    public Vector3 CellToWorld(int row, int col)
    {
        return Origin.TransformPoint(CellToLocal(row, col));
    }

    /// <summary>Cell center in world space from a printed label such as "R1C3". False if the label is not on the board.</summary>
    public bool TryLabelToWorld(string label, out Vector3 world)
    {
        int row, col;
        world = Vector3.zero;
        if (!BoardCoordinates.TryParseLabel(label, out row, out col) || !BoardCoordinates.IsInside(row, col, RowCount, ColCount))
            return false;
        world = CellToWorld(row, col);
        return true;
    }

    /// <summary>
    /// World position → board cell (for clicks, raycasts, snapping).
    /// Returns false if the point is outside the board. Height above the board is ignored.
    /// </summary>
    public bool TryWorldToCell(Vector3 world, out int row, out int col)
    {
        return BoardCoordinates.TryLocalToCell(Origin.InverseTransformPoint(world), cellSize, RowCount, ColCount, out row, out col);
    }

    /// <summary>World position → nearest cell on the board (clamped to the edge); returns that cell's center in world space.</summary>
    public Vector3 SnapToNearestCell(Vector3 world, out int row, out int col)
    {
        BoardCoordinates.NearestCell(Origin.InverseTransformPoint(world), cellSize, RowCount, ColCount, out row, out col);
        return CellToWorld(row, col);
    }

    /// <summary>The object spawned on that cell, or null.</summary>
    public GameObject GetSpawned(int row, int col)
    {
        GameObject go;
        return spawned.TryGetValue(Key(row, col), out go) ? go : null;
    }

    void OnEnable()
    {
        if (receiver == null) receiver = GetComponent<BlockBoardReceiver>();
#if UNITY_2023_1_OR_NEWER
        if (receiver == null) receiver = FindFirstObjectByType<BlockBoardReceiver>();
#else
        if (receiver == null) receiver = FindObjectOfType<BlockBoardReceiver>();
#endif
        if (receiver == null)
        {
            Debug.LogError("[BlockBoardSpawner] No BlockBoardReceiver found.");
            return;
        }
        receiver.BlockPlaced += OnPlaced;
        receiver.BlockRemoved += OnRemoved;
        receiver.UnknownBlock += OnUnknown;
    }

    void OnDisable()
    {
        if (receiver == null) return;
        receiver.BlockPlaced -= OnPlaced;
        receiver.BlockRemoved -= OnRemoved;
        receiver.UnknownBlock -= OnUnknown;
    }

    // ------------------------------------------------------------ change these for your own placement logic

    void OnPlaced(BlockEvent e)
    {
        Spawn(e.row, e.col, e.id, FindPrefab(e.id));
    }

    void OnUnknown(BlockEvent e)
    {
        Spawn(e.row, e.col, "?", unknownPrefab);
    }

    void OnRemoved(BlockEvent e)
    {
        Despawn(e.row, e.col);
    }

    // ------------------------------------------------------------ internals

    GameObject FindPrefab(string id)
    {
        foreach (var p in prefabs)
            if (p != null && p.id == id) return p.prefab;
        return null;
    }

    void Spawn(int row, int col, string id, GameObject prefab)
    {
        Despawn(row, col);
        GameObject go;
        if (prefab != null)
        {
            go = Instantiate(prefab, Origin);
            go.transform.localPosition = CellToLocal(row, col);
        }
        else if (cubeIfNoPrefab)
        {
            go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.transform.SetParent(Origin, false);
            go.transform.localScale = Vector3.one * (cellSize * 0.8f);
            go.transform.localPosition = CellToLocal(row, col) + Vector3.up * (cellSize * 0.4f);
            var rend = go.GetComponent<Renderer>();
            if (rend != null) rend.material.color = id == "?" ? Color.gray : ColorFor(id);
        }
        else
        {
            return;
        }
        go.transform.localRotation = Quaternion.identity;
        go.name = "Block_" + BlockBoardReceiver.CellName(row, col) + "_" + id;
        spawned[Key(row, col)] = go;
    }

    void Despawn(int row, int col)
    {
        GameObject go;
        if (spawned.TryGetValue(Key(row, col), out go))
        {
            if (go != null) Destroy(go);
            spawned.Remove(Key(row, col));
        }
    }

    static int Key(int row, int col) { return row * 100 + col; }

    static Color ColorFor(string id)
    {
        int h = 0;
        foreach (char ch in id) h = h * 31 + ch;
        return Color.HSVToRGB((Mathf.Abs(h) % 360) / 360f, 0.6f, 0.9f);
    }

    // Draws the cell grid in the Scene view so the virtual board is easy to line up
    void OnDrawGizmos()
    {
        Gizmos.color = new Color(1f, 0.6f, 0.2f, 0.8f);
        for (int r = 0; r < RowCount; r++)
            for (int c = 0; c < ColCount; c++)
                Gizmos.DrawWireCube(CellToWorld(r, c), new Vector3(cellSize, 0.001f, cellSize) * 0.95f);
    }
}