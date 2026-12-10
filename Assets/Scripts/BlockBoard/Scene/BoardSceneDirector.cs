// BoardSceneDirector.cs
// Turns the blocks on the board into a 3D pop-up interior from a text prompt. The board is the room floor
// (entrance at R1, walls behind R6 and along C1, as python/blockstage); the blocks become furniture.
//
//  - Before generation every block shows as a plain block.
//  - Confirm a new prompt: the whole board is generated as one scene. Every block gets its own object, designed
//    with its neighbours (paths and water join across cells, houses in a row form a street, trees a grove,
//    objects face what they belong to). When generation finishes, the plain blocks turn into those objects.
//  - Confirm the same prompt: the scene is kept. Objects stay as they are and follow their blocks; only blocks
//    that are still plain (added since) are generated, to fit the existing scene.
//  - Regenerate: generate the whole board again for the same prompt.
//  - What each block id stands for comes from Block Roles (Inspector). Both generators use it.
//  - Moving a block moves its object (it keeps its look); lifting a block lifts the object, and if no block of
//    that id is put down again within liftSeconds it is removed. Every change goes into the history, which is
//    saved to a session JSON file after each Confirm.
//
// Block input comes from BlockBoardReceiver: the real board, BlockBoardReplay, or BlockBoardMouseEditor.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

public class BoardSceneDirector : MonoBehaviour
{
    public enum GeneratorKind { Offline, ClaudeCli }

    [Serializable]
    public class BlockRole
    {
        public string id;
        [Tooltip("What this block stands for, e.g. \"house\", \"bus stop\", \"fountain\"")]
        public string role;
    }

    [Header("Links (empty = found automatically)")]
    public BlockBoardReceiver receiver;
    public BlockBoardSpawner spawner;
    public Camera sceneCamera;
    public Light sun;

    [Header("What each block stands for")]
    public List<BlockRole> blockRoles = DefaultRoles();

    [Header("Generation")]
    public GeneratorKind generator = GeneratorKind.Offline;
    [Tooltip("\"claude\" = Claude Code on PATH, or else the copy bundled with the Claude desktop app. Or a full path to claude.exe")]
    public string claudeCommand = "claude";
    [Tooltip("Empty = the CLI's default model")]
    public string claudeModel = "";
    [Tooltip("Reuse a Claude result for the same prompt and the same board (files in <project>/BoardConcepts)")]
    public bool useConceptCache = true;

    [Header("Behaviour")]
    public string startPrompt = "";
    public bool liveFollow = true;
    [Tooltip("A lifted object waits this long for a block of the same id to be put down elsewhere (= a move)")]
    public float liftSeconds = 4f;
    [Tooltip("Prompts from scenario files (BlockBoardReplay) are confirmed automatically")]
    public bool confirmScenarioPrompts = true;
    public bool showPanel = true;

    // ------------------------------------------------------------ public state

    public BoardConcept Concept { get; private set; }
    public string ConfirmedPrompt { get; private set; }
    public int Step { get; private set; }
    public bool IsGenerating { get { return cli != null && cli.IsRunning; } }
    public List<Record> History { get { return history; } }
    public string SessionFile { get; private set; }

    [Serializable]
    public class Record
    {
        public int step;          // confirms so far (0 = before the first confirm)
        public float time;        // seconds since Play
        public string kind;       // place, move, remove, generate, add, keep
        public string id;         // block id
        public string label;      // what the block is now (plain block / generated label)
        public string from;       // cell, e.g. "R1C1" (move, remove)
        public string to;         // cell (place, move)
        public string prompt;     // generate / add / keep: the prompt

        public override string ToString()
        {
            switch (kind)
            {
                case "place": return "+ " + id + " on " + to;
                case "remove": return "- " + id + " " + label + " from " + from;
                case "move": return "> " + id + " " + label + " " + from + " -> " + to;
                case "generate": return "* new scene \"" + label + "\" for \"" + prompt + "\"";
                case "add": return "* " + label + " added to the scene";
                case "keep": return "= same prompt: scene kept";
                case "block": return "* " + to + " regenerated as " + label + " (\"" + prompt + "\")";
                default: return kind;
            }
        }
    }

    // ------------------------------------------------------------ internals

    class Item
    {
        public string id;
        public GameObject go;
        public ConceptObject obj;     // null = plain block (not generated yet)
        public int row, col;
        public float bornAt;
        public bool lifted;
        public float liftedAt;
        public string Label { get { return obj != null && !string.IsNullOrEmpty(obj.label) ? obj.label : "plain block"; } }
    }

    readonly Dictionary<int, Item> items = new Dictionary<int, Item>();
    readonly List<Item> liftedItems = new List<Item>();
    readonly List<Record> history = new List<Record>();
    string[,] shown;                  // what the scene shows on each cell
    Transform sceneRoot;
    GameObject ground, backWall, leftWall;
    ClaudeCliConceptGenerator cli;
    string generatingPrompt;
    bool generatingFull;
    string generatingBlockText;               // set while one piece is regenerated from its own prompt
    Item selected;                            // selected piece (click it)
    string blockPrompt = "";
    Dictionary<string, Item> generatingFor;   // cell label at request time → the item it is for
    string generatingLayout;
    string promptField = "";
    string status = "";
    bool dirty;
    Vector2 historyScroll;
    Rect panelRect;
    float uiScale = 1f;
    string cacheFolder;

    int Rows { get { return spawner != null ? spawner.Rows : 6; } }
    int Cols { get { return spawner != null ? spawner.Cols : 4; } }
    float CellSize { get { return spawner != null ? spawner.cellSize : 0.6f; } }
    float Scale { get { return CellSize / BoardConcept.CellFrame; } }   // shape programs are written for a 0.8 m cell (blockstage)

    static List<BlockRole> DefaultRoles()
    {
        var list = new List<BlockRole>();
        for (int i = 0; i < BoardBlockIds.Ids.Length; i++) list.Add(new BlockRole { id = BoardBlockIds.Ids[i], role = BoardBlockIds.DefaultRoles[i] });
        return list;
    }

    void ApplyRoles()
    {
        if (blockRoles == null) return;
        foreach (var r in blockRoles) if (r != null) BoardBlockIds.SetRole(r.id, r.role);
    }

    // ------------------------------------------------------------ Unity

    void OnValidate() { ApplyRoles(); }

    void Awake()
    {
        if (receiver == null) receiver = FindAnyObjectByType<BlockBoardReceiver>();
        if (spawner == null) spawner = FindAnyObjectByType<BlockBoardSpawner>();
        if (sceneCamera == null) sceneCamera = Camera.main;
        if (sun == null) sun = FindSun();
        cacheFolder = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "BoardConcepts"));
        promptField = startPrompt ?? "";
        ApplyRoles();
    }

    void OnEnable()
    {
        if (receiver == null) return;
        receiver.BlockPlaced += OnBlockEvent;
        receiver.BlockRemoved += OnBlockEvent;
        receiver.UnknownBlock += OnBlockEvent;
        receiver.PromptReceived += OnPrompt;
    }

    void OnDisable()
    {
        if (cli != null) cli.Cancel();
        if (receiver == null) return;
        receiver.BlockPlaced -= OnBlockEvent;
        receiver.BlockRemoved -= OnBlockEvent;
        receiver.UnknownBlock -= OnBlockEvent;
        receiver.PromptReceived -= OnPrompt;
    }

    void Start()
    {
        if (spawner == null || receiver == null)
        {
            Debug.LogError("[BoardScene] Needs a BlockBoardReceiver and a BlockBoardSpawner in the scene.");
            enabled = false;
            return;
        }
        sceneRoot = new GameObject("GeneratedScene").transform;
        sceneRoot.SetParent(spawner.BoardSpace, false);
        shown = new string[Rows, Cols];
        for (int r = 0; r < Rows; r++) for (int c = 0; c < Cols; c++) shown[r, c] = "";
        status = "Place blocks, type a prompt and press Confirm.";
        BuildRoom(new Color(0.62f, 0.6f, 0.57f), new Color(0.85f, 0.85f, 0.83f));   // neutral room until the first scene
        SyncToBoard(true);
        if (!string.IsNullOrEmpty(startPrompt)) Confirm(false);
    }

    void Update()
    {
        if (dirty && liveFollow)
        {
            dirty = false;
            SyncToBoard(false);
        }

        // Lifted objects that were not put down again are removed
        for (int i = liftedItems.Count - 1; i >= 0; i--)
        {
            var it = liftedItems[i];
            if (Time.time - it.liftedAt >= liftSeconds)
            {
                liftedItems.RemoveAt(i);
                AddRecord("remove", it.id, it.Label, Cell(it.row, it.col), null, null);
                if (it.go != null) Destroy(it.go);
            }
        }

        AnimateItems();
        PollGenerator();
    }

    // ------------------------------------------------------------ confirm / generate

    /// <summary>
    /// Confirm the prompt in the text field. New prompt (or force) = generate the whole board;
    /// same prompt = keep the scene and generate only the blocks that are still plain.
    /// </summary>
    public void Confirm(bool forceRegenerate)
    {
        if (IsGenerating) return;
        string prompt = (promptField ?? "").Trim();
        if (prompt.Length == 0) { status = "Type a prompt first."; return; }
        SyncToBoard(true);

        bool samePrompt = Concept != null && ConfirmedPrompt != null && Normalize(prompt) == Normalize(ConfirmedPrompt);
        if (samePrompt && !forceRegenerate)
        {
            var plain = new List<Item>();
            foreach (var it in items.Values) if (it.obj == null) plain.Add(it);
            if (plain.Count == 0)
            {
                Step++;
                AddRecord("keep", null, null, null, null, prompt);
                status = "Same prompt: scene kept.";
                SaveSession();
                return;
            }
            StartGeneration(prompt, false, plain);
            return;
        }
        if (items.Count == 0) { status = "Place some blocks first."; return; }
        StartGeneration(prompt, true, new List<Item>(items.Values));
    }

    // ------------------------------------------------------------ one piece from its own prompt (gen.py "block")

    /// <summary>Select the piece on a cell (the mouse editor calls this on a click). Off the board = deselect.</summary>
    public void Select(int row, int col)
    {
        Item it;
        if (row >= 0 && items.TryGetValue(Key(row, col), out it))
        {
            if (selected != it) blockPrompt = it.obj != null ? it.obj.prompt : "";
            selected = it;
        }
        else { selected = null; }
    }

    /// <summary>The selected piece's cell (it follows the piece when its block moves).</summary>
    public bool HasSelection(out int row, out int col)
    {
        bool ok = selected != null && !selected.lifted && selected.go != null && items.ContainsValue(selected);
        row = ok ? selected.row : -1;
        col = ok ? selected.col : -1;
        return ok;
    }

    /// <summary>Regenerate only the selected piece from its own prompt, keeping the rest of the scene.</summary>
    public void RegenerateSelected()
    {
        int r, c;
        Item it;
        if (IsGenerating || !HasSelection(out r, out c) || !items.TryGetValue(Key(r, c), out it)) return;
        string text = (blockPrompt ?? "").Trim();
        if (text.Length == 0) { status = "Type what the selected piece should become."; return; }
        if (Concept == null || ConfirmedPrompt == null) { status = "Confirm a scene prompt first."; return; }

        string cell = Cell(r, c);
        string[,] grid = CurrentGrid();
        generatingFor = new Dictionary<string, Item> { { cell, it } };
        generatingPrompt = ConfirmedPrompt;
        generatingFull = false;
        generatingBlockText = text;
        if (generator == GeneratorKind.Offline)
        {
            var one = OfflineConceptGenerator.Generate(ConfirmedPrompt + " " + text, grid, new List<string> { cell });
            var o = one.Get(cell);
            if (o != null) o.prompt = text;
            FinishGeneration(one, "offline");
            return;
        }
        cli = new ClaudeCliConceptGenerator
        {
            cliPath = string.IsNullOrEmpty(claudeCommand) ? "claude" : claudeCommand,
            model = claudeModel,
            workingDirectory = Application.temporaryCachePath,
        };
        cli.StartBlock(ConfirmedPrompt, grid, cell, text, ExistingScene());
        status = "Asking Claude for " + cell + "...";
    }

    void StartGeneration(string prompt, bool full, List<Item> targets)
    {
        string[,] grid = CurrentGrid();
        generatingFor = new Dictionary<string, Item>();
        foreach (var it in targets) generatingFor[Cell(it.row, it.col)] = it;
        var cells = new List<string>(generatingFor.Keys);
        generatingPrompt = prompt;
        generatingFull = full;
        generatingBlockText = null;
        generatingLayout = OfflineConceptGenerator.LayoutText(grid);

        if (generator == GeneratorKind.Offline)
        {
            FinishGeneration(OfflineConceptGenerator.Generate(prompt, grid, full ? null : cells), "offline");
            return;
        }
        if (full && useConceptCache)
        {
            var cached = LoadCached(prompt, generatingLayout);
            if (cached != null) { FinishGeneration(cached, "from cache"); return; }
        }
        cli = new ClaudeCliConceptGenerator
        {
            cliPath = string.IsNullOrEmpty(claudeCommand) ? "claude" : claudeCommand,
            model = claudeModel,
            workingDirectory = Application.temporaryCachePath,
        };
        cli.Start(prompt, grid, full ? null : cells, full ? null : ExistingScene());
        status = full ? "Asking Claude for the whole scene..." : "Asking Claude for " + cells.Count + " new piece(s)...";
    }

    void PollGenerator()
    {
        if (cli == null || cli.IsRunning) return;
        if (cli.Result != null)
        {
            if (generatingFull) SaveCached(cli.Result);
            FinishGeneration(cli.Result, "Claude");
        }
        else if (cli.Error != null)
        {
            status = "Claude failed: " + cli.Error + "  (switch Generator to Offline to keep testing)";
            generatingBlockText = null;
            Debug.LogWarning("[BoardScene] " + status);
        }
        cli = null;
    }

    void FinishGeneration(BoardConcept result, string source)
    {
        Step++;
        if (generatingFull)
        {
            Concept = result;
            ConfirmedPrompt = generatingPrompt;
            ApplyEnvironment();
        }
        else
        {
            foreach (var kv in result.cells) Concept.cells[kv.Key] = kv.Value;
        }

        int n = 0;
        foreach (var kv in generatingFor)
        {
            var it = kv.Value;
            var obj = result.Get(kv.Key);
            if (obj == null || it.go == null) continue;       // removed while generating
            it.obj = obj;
            Rebuild(it);
            n++;
        }

        if (generatingFull)
        {
            AddRecord("generate", null, result.title, null, null, generatingPrompt);
            status = "New scene \"" + result.title + "\" (" + source + "): " + n + " pieces";
        }
        else if (generatingBlockText != null)
        {
            string cell = null;
            foreach (var k in generatingFor.Keys) cell = k;
            var o = result.Get(cell);
            AddRecord("block", o != null ? o.id : "", o != null ? o.label : "", null, cell, generatingBlockText);
            status = cell + " is now \"" + (o != null ? o.label : "?") + "\" (" + source + ")" +
                     (result.generator.Contains("still") ? ", but some parts still leave the cell" : "");
            generatingBlockText = null;
        }
        else
        {
            AddRecord("add", null, n + " piece(s)", null, null, generatingPrompt);
            status = "Same prompt: scene kept, " + n + " new piece(s) added (" + source + ")";
        }
        Debug.Log("[BoardScene] " + status);
        generatingFor = null;
        SaveSession();
    }

    /// <summary>The scene on screen as a concept (current cells), for incremental requests.</summary>
    BoardConcept ExistingScene()
    {
        var c = new BoardConcept { title = Concept != null ? Concept.title : "", prompt = ConfirmedPrompt ?? "" };
        if (Concept != null) { c.floor = Concept.floor; c.wall = Concept.wall; c.sky = Concept.sky; c.light = Concept.light; }
        foreach (var it in items.Values) if (it.obj != null) c.cells[Cell(it.row, it.col)] = it.obj;
        return c;
    }

    // ------------------------------------------------------------ board → scene

    void OnBlockEvent(BlockEvent e) { dirty = true; }

    void OnPrompt(string text)
    {
        promptField = text ?? "";
        if (confirmScenarioPrompts && !string.IsNullOrEmpty(promptField)) Confirm(false);
    }

    string[,] CurrentGrid()
    {
        var g = new string[Rows, Cols];
        for (int r = 0; r < Rows; r++) for (int c = 0; c < Cols; c++) g[r, c] = receiver.GetBlock(r, c) ?? "";
        return g;
    }

    /// <summary>
    /// Bring the scene in line with the board. Objects whose block is gone are lifted; a block that appears
    /// takes a lifted object of the same id (a move) or gets a plain block (a place).
    /// finalize = true: objects still lifted are removed now.
    /// </summary>
    void SyncToBoard(bool finalize)
    {
        if (shown == null || receiver == null) return;
        var now = CurrentGrid();

        for (int r = 0; r < Rows; r++)
            for (int c = 0; c < Cols; c++)
            {
                if (shown[r, c] == now[r, c] || shown[r, c] == "") continue;
                Item it;
                int key = Key(r, c);
                if (!items.TryGetValue(key, out it)) continue;
                items.Remove(key);
                it.lifted = true;
                it.liftedAt = Time.time;
                liftedItems.Add(it);
            }

        for (int r = 0; r < Rows; r++)
            for (int c = 0; c < Cols; c++)
            {
                if (shown[r, c] == now[r, c] || now[r, c] == "") continue;
                string id = now[r, c];
                Item best = null;
                int bestDist = int.MaxValue;
                foreach (var l in liftedItems)
                {
                    if (l.id != id) continue;
                    int d = Mathf.Abs(l.row - r) + Mathf.Abs(l.col - c);
                    if (d < bestDist) { best = l; bestDist = d; }
                }
                if (best != null)
                {
                    liftedItems.Remove(best);
                    if (best.row != r || best.col != c) AddRecord("move", id, best.Label, Cell(best.row, best.col), Cell(r, c), null);
                    best.row = r; best.col = c; best.lifted = false;
                    items[Key(r, c)] = best;
                }
                else
                {
                    var it = new Item { id = id, row = r, col = c };
                    Rebuild(it);
                    items[Key(r, c)] = it;
                    AddRecord("place", id, it.Label, null, Cell(r, c), null);
                }
            }

        shown = now;

        if (finalize)
        {
            foreach (var it in liftedItems)
            {
                AddRecord("remove", it.id, it.Label, Cell(it.row, it.col), null, null);
                if (it.go != null) Destroy(it.go);
            }
            liftedItems.Clear();
        }
    }

    /// <summary>(Re)builds an item's object: the generated one, or a plain block. It grows in from zero.</summary>
    void Rebuild(Item it)
    {
        Vector3 pos = BoardCoordinates.CellCenterLocal(it.row, it.col, CellSize);
        if (it.go != null) { pos = it.go.transform.localPosition; Destroy(it.go); }
        ConceptObject obj = it.obj ?? PlainBlock(it.id);
        it.go = ShapeProgramBuilder.Build(obj, Scale, it.id + " " + it.Label + " (" + Cell(it.row, it.col) + ")");
        it.go.transform.SetParent(sceneRoot, false);
        it.go.transform.localPosition = pos;
        it.go.transform.localRotation = Quaternion.Euler(0f, -obj.yaw, 0f);   // yaw is counter-clockwise from above
        it.go.transform.localScale = Vector3.zero;
        it.bornAt = Time.time;
    }

    static ConceptObject PlainBlock(string id)
    {
        var box = new Dictionary<string, object>
        {
            { "t", "box" }, { "p", new List<object> { 0.0, 0.0, 0.27 } },
            { "s", new List<object> { 0.54, 0.54, 0.54 } }, { "c", BoardBlockIds.ColorHex(id) },
        };
        return new ConceptObject { id = id, label = "plain block", parts = new List<object> { box } };
    }

    void AnimateItems()
    {
        float k = 1f - Mathf.Exp(-12f * Time.deltaTime);
        foreach (var it in items.Values) Animate(it, k);
        foreach (var it in liftedItems) Animate(it, k);
    }

    void Animate(Item it, float k)
    {
        if (it.go == null) return;
        var t = it.go.transform;
        Vector3 target = BoardCoordinates.CellCenterLocal(it.row, it.col, CellSize);
        if (it.lifted) target += Vector3.up * (CellSize * (0.6f + 0.05f * Mathf.Sin(Time.time * 4f)));
        t.localPosition = Vector3.Lerp(t.localPosition, target, k);
        float grow = Mathf.Clamp01((Time.time - it.bornAt) / 0.35f);
        float s = Scale * (grow < 1f ? Mathf.SmoothStep(0f, 1f, grow) * (1f + 0.15f * Mathf.Sin(grow * Mathf.PI)) : 1f) * (it.lifted ? 0.85f : 1f);
        t.localScale = Vector3.Lerp(t.localScale, Vector3.one * s, grow < 1f ? 1f : k);
    }

    void ApplyEnvironment()
    {
        if (Concept == null || sceneRoot == null) return;
        Color floor = ShapeProgramBuilder.ParseColor(Concept.floor, new Color(0.75f, 0.68f, 0.55f));
        Color wall = ShapeProgramBuilder.ParseColor(Concept.wall, new Color(0.9f, 0.9f, 0.88f));
        Color sky = ShapeProgramBuilder.ParseColor(Concept.sky, wall);
        Color lightColor = ShapeProgramBuilder.ParseColor(Concept.light, Color.white);

        BuildRoom(floor, wall);

        if (sceneCamera != null)
        {
            sceneCamera.clearFlags = CameraClearFlags.SolidColor;
            sceneCamera.backgroundColor = sky;
        }
        RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Flat;
        RenderSettings.ambientLight = Color.Lerp(wall, Color.gray, 0.4f) * 0.75f;
        if (sun != null) sun.color = lightColor;
    }

    /// <summary>
    /// The room around the blocks, as python/blockstage's venue: the board is the floor, with walls behind R6 (back)
    /// and along C1 (left); the entrance (R1) and the C4 side stay open so the camera can look in.
    /// </summary>
    void BuildRoom(Color floor, Color wall)
    {
        if (sceneRoot == null) return;
        Vector2 size = BoardCoordinates.BoardSize(Rows, Cols, CellSize);   // x = width (C1..C4), y = depth (R1..R6)
        float t = CellSize * 0.08f, hgt = 2.7f * Scale;                  // wall thickness, 2.7 m walls
        if (ground == null) ground = RoomPart("Floor");
        if (backWall == null) backWall = RoomPart("BackWall");
        if (leftWall == null) leftWall = RoomPart("LeftWall");
        ground.transform.localScale = new Vector3(size.x + t, CellSize * 0.05f, size.y + t);
        ground.transform.localPosition = new Vector3(size.x / 2f - t / 2f, -CellSize * 0.026f, size.y / 2f + t / 2f);
        backWall.transform.localScale = new Vector3(size.x + t, hgt, t);
        backWall.transform.localPosition = new Vector3(size.x / 2f - t / 2f, hgt / 2f, size.y + t / 2f);
        leftWall.transform.localScale = new Vector3(t, hgt, size.y + t);
        leftWall.transform.localPosition = new Vector3(-t / 2f, hgt / 2f, size.y / 2f + t / 2f);
        ground.GetComponent<Renderer>().sharedMaterial = ShapeProgramBuilder.MaterialFor("#" + ColorUtility.ToHtmlStringRGB(floor), "matte");
        var wallMat = ShapeProgramBuilder.MaterialFor("#" + ColorUtility.ToHtmlStringRGB(wall), "matte");
        backWall.GetComponent<Renderer>().sharedMaterial = wallMat;
        leftWall.GetComponent<Renderer>().sharedMaterial = wallMat;
    }

    GameObject RoomPart(string name)
    {
        var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
        go.name = name;
        Destroy(go.GetComponent<Collider>());
        go.transform.SetParent(sceneRoot, false);
        return go;
    }

    static Light FindSun()
    {
        if (RenderSettings.sun != null) return RenderSettings.sun;
        var l = FindAnyObjectByType<Light>();
        if (l != null && l.type == LightType.Directional) return l;
        return null;
    }

    // ------------------------------------------------------------ records, files

    void AddRecord(string kind, string id, string label, string from, string to, string prompt)
    {
        var rec = new Record
        {
            step = Step, time = Mathf.Round(Time.time * 10f) / 10f, kind = kind, id = id ?? "",
            label = label ?? "", from = from ?? "", to = to ?? "", prompt = prompt ?? "",
        };
        history.Add(rec);
        Debug.Log("[BoardScene] step " + rec.step + "  " + rec);
    }

    void SaveSession()
    {
        try
        {
            if (SessionFile == null)
            {
                string dir = Path.Combine(Application.persistentDataPath, "BoardSessions");
                Directory.CreateDirectory(dir);
                SessionFile = Path.Combine(dir, "session_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".json");
            }
            var recs = new List<object>();
            foreach (var r in history)
                recs.Add(new Dictionary<string, object>
                {
                    { "step", r.step }, { "time", r.time }, { "kind", r.kind }, { "id", r.id }, { "label", r.label },
                    { "from", r.from }, { "to", r.to }, { "prompt", r.prompt },
                });
            var scene = new Dictionary<string, object>();
            foreach (var it in items.Values)
                scene[Cell(it.row, it.col)] = new Dictionary<string, object> { { "id", it.id }, { "label", it.Label } };
            var roles = new Dictionary<string, object>();
            foreach (var id in BoardBlockIds.Ids) roles[id] = BoardBlockIds.Role(id);
            var root = new Dictionary<string, object>
            {
                { "prompt", ConfirmedPrompt ?? "" }, { "scene", Concept != null ? Concept.title : "" },
                { "generator", Concept != null ? Concept.generator : "" }, { "steps", Step },
                { "roles", roles }, { "cells", scene }, { "records", recs },
            };
            File.WriteAllText(SessionFile, MiniJson.Serialize(root, true), Encoding.UTF8);
        }
        catch (Exception e)
        {
            Debug.LogWarning("[BoardScene] Could not save the session: " + e.Message);
        }
    }

    string CachePath(string prompt, string layout)
    {
        string slug = OfflineConceptGenerator.Slug(prompt);
        if (string.IsNullOrEmpty(slug)) slug = "prompt";
        int h = 17;
        foreach (char ch in Normalize(prompt) + "|" + layout + "|" + RolesKey()) h = h * 31 + ch;
        return Path.Combine(cacheFolder, slug + "_" + (h & 0xffffff).ToString("x6") + ".json");
    }

    static string RolesKey()
    {
        var sb = new StringBuilder();
        foreach (var id in BoardBlockIds.Ids) sb.Append(BoardBlockIds.Role(id)).Append(',');
        return sb.ToString();
    }

    BoardConcept LoadCached(string prompt, string layout)
    {
        try
        {
            string path = CachePath(prompt, layout);
            if (!File.Exists(path)) return null;
            var c = BoardConcept.FromJson(File.ReadAllText(path, Encoding.UTF8));
            return Normalize(c.prompt) == Normalize(prompt) && c.layout == layout ? c : null;
        }
        catch (Exception e)
        {
            Debug.LogWarning("[BoardScene] Cached scene unreadable: " + e.Message);
            return null;
        }
    }

    void SaveCached(BoardConcept c)
    {
        if (!useConceptCache) return;
        try
        {
            Directory.CreateDirectory(cacheFolder);
            File.WriteAllText(CachePath(c.prompt, c.layout), c.ToJson(), Encoding.UTF8);
        }
        catch (Exception e)
        {
            Debug.LogWarning("[BoardScene] Could not cache the scene: " + e.Message);
        }
    }

    static string Normalize(string s)
    {
        if (s == null) return "";
        var sb = new StringBuilder();
        bool space = false;
        foreach (char ch in s.Trim().ToLowerInvariant())
        {
            if (char.IsWhiteSpace(ch)) { space = true; continue; }
            if (space && sb.Length > 0) sb.Append(' ');
            space = false;
            sb.Append(ch);
        }
        return sb.ToString();
    }

    static int Key(int r, int c) { return r * 100 + c; }
    static string Cell(int r, int c) { return BoardCoordinates.CellLabel(r, c); }

    /// <summary>Label of the object on a cell ("plain block" before generation), or "" if none.</summary>
    public string LabelAt(int row, int col)
    {
        Item it;
        return items.TryGetValue(Key(row, col), out it) ? it.Label : "";
    }

    int PlainCount()
    {
        int n = 0;
        foreach (var it in items.Values) if (it.obj == null) n++;
        return n;
    }

    int PendingChanges()
    {
        if (shown == null || receiver == null) return 0;
        int n = 0;
        for (int r = 0; r < Rows; r++) for (int c = 0; c < Cols; c++) if ((receiver.GetBlock(r, c) ?? "") != shown[r, c]) n++;
        return n;
    }

    /// <summary>True if a screen point (pixels, origin bottom-left) is over the panel. The mouse editor ignores clicks there.</summary>
    public bool IsOverPanel(Vector2 screen)
    {
        if (!showPanel) return false;
        var gui = new Vector2(screen.x / uiScale, (Screen.height - screen.y) / uiScale);
        return panelRect.Contains(gui);
    }

    public float UiScale { get { return uiScale; } }

    // ------------------------------------------------------------ panel

    void OnGUI()
    {
        if (!showPanel || ScreenUi.Hidden) return;   // ScreenUi.Hidden: U (all on-screen UI off)
        uiScale = Mathf.Clamp(Screen.height / 820f, 1f, 2.5f);
        GUI.matrix = Matrix4x4.Scale(new Vector3(uiScale, uiScale, 1f));
        float h = Screen.height / uiScale;
        panelRect = new Rect(10, 10, 330, h - 90);
        GUILayout.BeginArea(panelRect, GUI.skin.box);

        GUILayout.Label("<b>PopBlocks · prompt scene</b>", Rich());
        GUILayout.BeginHorizontal();
        GUILayout.Label("Generator", GUILayout.Width(70));
        GUI.enabled = !IsGenerating;
        generator = (GeneratorKind)GUILayout.Toolbar((int)generator, new[] { "Offline", "Claude CLI" });
        GUI.enabled = true;
        GUILayout.EndHorizontal();

        GUILayout.Label("Prompt");
        GUI.SetNextControlName("prompt");
        bool enter = Event.current.type == EventType.KeyDown && (Event.current.keyCode == KeyCode.Return || Event.current.keyCode == KeyCode.KeypadEnter)
                     && GUI.GetNameOfFocusedControl() == "prompt";
        promptField = GUILayout.TextField(promptField ?? "", 200);
        if (enter) { Confirm(false); Event.current.Use(); }

        GUILayout.BeginHorizontal();
        GUI.enabled = !IsGenerating;
        if (GUILayout.Button("Confirm", GUILayout.Height(28))) Confirm(false);
        if (GUILayout.Button("Regenerate", GUILayout.Height(28), GUILayout.Width(90))) Confirm(true);
        GUI.enabled = true;
        if (IsGenerating && GUILayout.Button("Cancel", GUILayout.Height(28), GUILayout.Width(60))) cli.Cancel();
        GUILayout.EndHorizontal();

        liveFollow = GUILayout.Toggle(liveFollow, " Live follow (objects follow the blocks right away)");

        string state = IsGenerating ? "Asking Claude: " + cli.Phase + "... " + cli.Elapsed.ToString("0") + " s (the blocks change when it is done)" : status;
        GUILayout.Label(state, Wrap());
        if (Concept != null && ConfirmedPrompt != null)
            GUILayout.Label("Scene: <b>" + Concept.title + "</b>  ·  step " + Step + "\n<size=10>" + Concept.generator + "</size>", Rich());
        int plain = PlainCount();
        if (plain > 0 && !IsGenerating)
            GUILayout.Label("<color=#ffcc55>" + plain + " plain block(s): press Confirm to generate " + (plain == 1 ? "it" : "them") + "</color>", Rich());
        int pending = PendingChanges();
        if (pending > 0) GUILayout.Label("<color=#ffcc55>" + pending + " board change(s) not shown yet (live follow is off)</color>", Rich());

        // one piece from its own prompt
        int sr, sc;
        if (HasSelection(out sr, out sc))
        {
            GUILayout.Space(4);
            GUILayout.Label("<b>Selected " + Cell(sr, sc) + "</b>  " + selected.id + ": " + selected.Label, Rich());
            GUILayout.Label("<size=10>What should this piece become?</size>", Rich());
            GUI.SetNextControlName("blockPrompt");
            bool enterBlock = Event.current.type == EventType.KeyDown && (Event.current.keyCode == KeyCode.Return || Event.current.keyCode == KeyCode.KeypadEnter)
                              && GUI.GetNameOfFocusedControl() == "blockPrompt";
            blockPrompt = GUILayout.TextField(blockPrompt ?? "", 200);
            if (enterBlock) { RegenerateSelected(); Event.current.Use(); }
            GUILayout.BeginHorizontal();
            GUI.enabled = !IsGenerating && ConfirmedPrompt != null;
            if (GUILayout.Button("Regenerate this piece")) RegenerateSelected();
            GUI.enabled = true;
            if (GUILayout.Button("Deselect", GUILayout.Width(70))) selected = null;
            GUILayout.EndHorizontal();
        }
        else
        {
            GUILayout.Label("<size=10>Click a piece to select it and give it its own prompt.</size>", Rich());
        }

        GUILayout.Space(4);
        GUILayout.Label("History (" + history.Count + ")");
        historyScroll = GUILayout.BeginScrollView(historyScroll, GUILayout.ExpandHeight(true));
        for (int i = history.Count - 1; i >= 0 && i >= history.Count - 200; i--)
        {
            var r = history[i];
            GUILayout.Label("<size=11>" + r.step + " · " + r.time.ToString("0.0") + "s  " + r + "</size>", Rich());
        }
        GUILayout.EndScrollView();

        GUILayout.BeginHorizontal();
        if (GUILayout.Button("Copy history")) GUIUtility.systemCopyBuffer = HistoryText();
        if (SessionFile != null && GUILayout.Button("Copy session path")) GUIUtility.systemCopyBuffer = SessionFile;
        GUILayout.EndHorizontal();
        if (SessionFile != null) GUILayout.Label("<size=10>Saved: " + SessionFile + "</size>", Rich());

        GUILayout.EndArea();
        GUI.matrix = Matrix4x4.identity;
    }

    string HistoryText()
    {
        var sb = new StringBuilder();
        foreach (var r in history) sb.Append(r.step).Append('\t').Append(r.time.ToString("0.0")).Append("s\t").Append(r).AppendLine();
        return sb.ToString();
    }

    static GUIStyle rich, wrap;
    static GUIStyle Rich() { if (rich == null) rich = new GUIStyle(GUI.skin.label) { richText = true, wordWrap = true }; return rich; }
    static GUIStyle Wrap() { if (wrap == null) wrap = new GUIStyle(GUI.skin.label) { wordWrap = true }; return wrap; }
}
