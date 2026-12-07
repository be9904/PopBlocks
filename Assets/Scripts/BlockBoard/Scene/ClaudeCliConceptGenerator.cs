// ClaudeCliConceptGenerator.cs
// Asks Claude for a pop-up interior through the Claude Code command-line tool (`claude -p`), following
// python/blockstage/gen.py: no API key in Unity, it uses the account `claude` is logged in with.
//
//  - Start():      the whole board (or only some cells) as one scene, like gen.py "scene".
//  - StartBlock(): one cell from its own prompt, reusing the scene's colours, like gen.py "block".
//  - Every answer is checked with ShapeValidator (port of shapes.validate). Pieces that leave their cell are sent
//    back with the problem list, up to `retries` times, like gen.py validated() / fix_block().
//
// Needs Claude Code logged in once (run `claude` in a terminal, or the copy bundled with the Claude desktop app).
// Runs on a background thread; poll IsRunning / Result / Error / Phase from Update.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

public class ClaudeCliConceptGenerator
{
    public string cliPath = "claude";
    public string model = "";          // empty = the CLI's default model
    public int timeoutSeconds = 600;
    public int retries = 2;            // fix rounds for pieces that leave their cell (gen.py: retries=2)
    public string workingDirectory = "";

    public const float CellW = BoardConcept.CellFrame, CellD = BoardConcept.CellFrame, MaxH = BoardConcept.MaxFrameHeight;

    volatile bool running;
    volatile BoardConcept result;
    volatile string error;
    volatile string phase = "";
    DateTime started;
    Thread thread;
    readonly List<Process> processes = new List<Process>();
    volatile bool cancelled;

    public bool IsRunning { get { return running; } }
    public BoardConcept Result { get { return result; } }
    public string Error { get { return error; } }
    public string Phase { get { return phase; } }
    public float Elapsed { get { return running ? (float)(DateTime.Now - started).TotalSeconds : 0f; } }

    string[,] grid;
    string prompt;

    /// <summary>
    /// The board grid ([row, col] = block id) as one scene. onlyCells = null: every occupied cell; otherwise only
    /// those cells, designed to fit <paramref name="existing"/> (the scene already on screen).
    /// </summary>
    public void Start(string prompt, string[,] grid, List<string> onlyCells = null, BoardConcept existing = null)
    {
        Begin(prompt, grid);
        var targets = Targets(grid, onlyCells);
        string request = BuildRequest(prompt, this.grid, onlyCells, existing);
        thread = new Thread(() => Run(() => SceneJob(request, targets))) { IsBackground = true, Name = "ClaudeScene" };
        thread.Start();
    }

    /// <summary>One cell from its own prompt (text), fitting the existing scene (gen.py "block").</summary>
    public void StartBlock(string scenePrompt, string[,] grid, string cell, string text, BoardConcept existing)
    {
        Begin(scenePrompt, grid);
        string request = BuildBlockRequest(scenePrompt, this.grid, cell, text, existing);
        thread = new Thread(() => Run(() => BlockJob(request, cell, text))) { IsBackground = true, Name = "ClaudeBlock" };
        thread.Start();
    }

    void Begin(string prompt, string[,] grid)
    {
        if (running) throw new InvalidOperationException("Already generating");
        result = null;
        error = null;
        cancelled = false;
        running = true;
        started = DateTime.Now;
        this.prompt = prompt;
        this.grid = (string[,])grid.Clone();
    }

    public void Cancel()
    {
        cancelled = true;
        lock (processes)
            foreach (var p in processes)
                try { if (!p.HasExited) p.Kill(); } catch (Exception) { }
    }

    void Run(Func<BoardConcept> job)
    {
        try { result = job(); }
        catch (Exception e) { error = cancelled ? "Cancelled" : e.Message; }
        finally { running = false; }
    }

    // ------------------------------------------------------------ jobs

    BoardConcept SceneJob(string request, List<string> targets)
    {
        phase = "designing " + targets.Count + " piece(s)";
        var concept = ParseConcept(Ask(request));
        concept.prompt = prompt;
        concept.name = OfflineConceptGenerator.Slug(prompt);
        concept.generator = "claude CLI (" + (string.IsNullOrEmpty(model) ? "default model" : model) + ")";
        concept.blockW = CellW; concept.blockD = CellD; concept.maxHeight = MaxH;
        concept.layout = OfflineConceptGenerator.LayoutText(grid);

        // keep only the requested cells, with the block id from the board
        var missing = new List<string>();
        foreach (var cell in targets)
        {
            var o = concept.Get(cell);
            if (o == null || o.parts.Count == 0) { missing.Add(cell); continue; }
            int r, c;
            BoardCoordinates.TryParseLabel(cell, out r, out c);
            o.id = grid[r, c];
        }
        foreach (var key in new List<string>(concept.cells.Keys)) if (!targets.Contains(key)) concept.cells.Remove(key);

        int stillBad = FixPieces(concept, targets);

        // cells Claude left out get the offline piece, so every block still turns into something
        if (missing.Count > 0)
        {
            var fallback = OfflineConceptGenerator.Generate(prompt, grid, missing);
            foreach (var kv in fallback.cells) concept.cells[kv.Key] = kv.Value;
            concept.generator += ", " + missing.Count + " cell(s) offline";
        }
        if (stillBad > 0) concept.generator += ", " + stillBad + " piece(s) still leave their cell";
        return concept;
    }

    BoardConcept BlockJob(string request, string cell, string text)
    {
        phase = "designing " + cell;
        var obj = ParseObject(MiniJson.Obj(MiniJson.Parse(Json(Ask(request)))));
        int r, c;
        BoardCoordinates.TryParseLabel(cell, out r, out c);
        obj.id = grid[r, c];
        if (string.IsNullOrEmpty(obj.prompt)) obj.prompt = text;
        var concept = new BoardConcept
        {
            prompt = prompt, generator = "claude CLI (" + (string.IsNullOrEmpty(model) ? "default model" : model) + ")",
            blockW = CellW, blockD = CellD, maxHeight = MaxH,
        };
        concept.cells[cell] = obj;
        int stillBad = FixPieces(concept, new List<string> { cell });
        if (stillBad > 0) concept.generator += ", still leaves its cell";
        return concept;
    }

    /// <summary>
    /// gen.py validated(): pieces whose parts leave the cell are sent back with the problems, up to `retries`
    /// rounds (the pieces of one round are asked in parallel). Returns how many pieces still have problems.
    /// </summary>
    int FixPieces(BoardConcept concept, List<string> cells)
    {
        var bad = new Dictionary<string, List<string>>();
        foreach (var cell in cells)
        {
            var o = concept.Get(cell);
            if (o == null) continue;
            var problems = ShapeValidator.Validate(o.parts, CellW, CellD, MaxH);
            if (problems.Count > 0) bad[cell] = problems;
        }
        for (int round = 1; round <= retries && bad.Count > 0 && !cancelled; round++)
        {
            phase = "fixing " + bad.Count + " piece(s) that leave their cell (round " + round + " of " + retries + ")";
            var tasks = new Dictionary<string, Task<ConceptObject>>();
            foreach (var kv in bad)
            {
                string cell = kv.Key;
                var o = concept.Get(cell);
                string req = BuildFixRequest(prompt, grid, cell, o, kv.Value);
                tasks[cell] = Task.Run(() => ParseObject(MiniJson.Obj(MiniJson.Parse(Json(Ask(req))))));
            }
            var next = new Dictionary<string, List<string>>();
            foreach (var kv in tasks)
            {
                ConceptObject fixedObj;
                try { fixedObj = kv.Value.Result; }
                catch (Exception) { next[kv.Key] = bad[kv.Key]; continue; }   // keep the previous version
                var old = concept.Get(kv.Key);
                fixedObj.id = old.id;
                if (string.IsNullOrEmpty(fixedObj.label)) fixedObj.label = old.label;
                if (string.IsNullOrEmpty(fixedObj.prompt)) fixedObj.prompt = old.prompt;
                if (!fixedObj.hasYaw) fixedObj.yaw = old.yaw;
                concept.cells[kv.Key] = fixedObj;
                var problems = ShapeValidator.Validate(fixedObj.parts, CellW, CellD, MaxH);
                if (problems.Count > 0) next[kv.Key] = problems;
            }
            bad = next;
        }
        return bad.Count;
    }

    // ------------------------------------------------------------ the CLI

    /// <summary>
    /// "claude" when it is on PATH; otherwise the newest copy bundled with the Claude desktop app
    /// (%LOCALAPPDATA%\Claude-Data\*\claude-code\&lt;version&gt;\*\claude.exe), so app updates do not break it.
    /// Any other value (a full path) is used as is.
    /// </summary>
    public static string ResolveCommand(string cliPath)
    {
        if (!string.IsNullOrEmpty(cliPath) && cliPath != "claude") return cliPath;
        try
        {
            string path = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var dir in path.Split(System.IO.Path.PathSeparator))
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                foreach (var name in new[] { "claude.exe", "claude.cmd", "claude" })
                    if (System.IO.File.Exists(System.IO.Path.Combine(dir.Trim(), name))) return "claude";
            }
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string data = System.IO.Path.Combine(local, "Claude-Data");
            if (System.IO.Directory.Exists(data))
            {
                string best = null;
                DateTime bestTime = DateTime.MinValue;
                foreach (var exe in System.IO.Directory.GetFiles(data, "claude.exe", System.IO.SearchOption.AllDirectories))
                {
                    if (exe.IndexOf("claude-code", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    DateTime t = System.IO.File.GetLastWriteTime(exe);
                    if (t > bestTime) { best = exe; bestTime = t; }
                }
                if (best != null) return best;
            }
        }
        catch (Exception) { }
        return "claude";
    }

    /// <summary>gen.py ask_claude(): send the request on stdin to `claude -p`, return its text answer.</summary>
    string Ask(string request)
    {
        if (cancelled) throw new Exception("Cancelled");
        string cmd = ResolveCommand(cliPath);
        string args = "-p --output-format text" + (string.IsNullOrEmpty(model) ? "" : " --model " + model);
        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        bool windows = Environment.OSVersion.Platform == PlatformID.Win32NT;
        bool plainName = cmd.IndexOf('\\') < 0 && cmd.IndexOf('/') < 0 && !cmd.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
        if (windows && plainName)
        {
            // "claude" may be claude.exe (native installer) or claude.cmd (npm); cmd.exe finds either on PATH
            psi.FileName = "cmd.exe";
            psi.Arguments = "/c " + cmd + " " + args;
        }
        else
        {
            psi.FileName = cmd;
            psi.Arguments = args;
        }
        if (!string.IsNullOrEmpty(workingDirectory)) psi.WorkingDirectory = workingDirectory;

        var process = Process.Start(psi);
        lock (processes) processes.Add(process);
        try
        {
            var errText = new StringBuilder();
            process.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (errText) errText.AppendLine(e.Data); };
            process.BeginErrorReadLine();

            byte[] bytes = Encoding.UTF8.GetBytes(request);
            process.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
            process.StandardInput.Close();

            var readTask = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(timeoutSeconds * 1000))
            {
                try { process.Kill(); } catch (Exception) { }
                throw new Exception("Claude did not answer within " + timeoutSeconds + " s");
            }
            string output = readTask.Result;
            if (cancelled) throw new Exception("Cancelled");
            try   // the last request and answer, for debugging (in Unity: Application.temporaryCachePath)
            {
                if (!string.IsNullOrEmpty(workingDirectory))
                {
                    System.IO.File.WriteAllText(System.IO.Path.Combine(workingDirectory, "claude_last_request.txt"), request, Encoding.UTF8);
                    System.IO.File.WriteAllText(System.IO.Path.Combine(workingDirectory, "claude_last_answer.txt"), output, Encoding.UTF8);
                }
            }
            catch (Exception) { }
            if (process.ExitCode != 0)
            {
                string msg;
                lock (errText) msg = errText.ToString().Trim();
                if (string.IsNullOrEmpty(msg)) msg = output.Trim();
                if (msg.Contains("Not logged in"))
                    msg = "Claude Code is installed but not logged in. Run 'claude' in a terminal once and log in (/login). " + msg;
                else if (msg.Contains("is not recognized") || msg.Contains("not found"))
                    msg = "The 'claude' command was not found. Install Claude Code and log in once (run 'claude' in a terminal). " + msg;
                throw new Exception(msg.Length > 400 ? msg.Substring(0, 400) : msg);
            }
            return output;
        }
        finally
        {
            lock (processes) processes.Remove(process);
            try { process.Dispose(); } catch (Exception) { }
        }
    }

    static string Json(string output)
    {
        string json = MiniJson.ExtractObject(output);
        if (json == null) throw new Exception("No JSON in Claude's answer: " + (output.Length > 300 ? output.Substring(0, 300) : output));
        return json;
    }

    static BoardConcept ParseConcept(string output) { return BoardConcept.FromJson(Json(output)); }

    static ConceptObject ParseObject(Dictionary<string, object> o)
    {
        if (o == null) throw new Exception("The answer is not a JSON object");
        var obj = new ConceptObject
        {
            label = MiniJson.Str(o, "label"),
            prompt = MiniJson.Str(o, "prompt"),
            yaw = MiniJson.Num(o, "yaw", 0f),
            hasYaw = MiniJson.Get(o, "yaw") != null,
            parts = MiniJson.List(MiniJson.Get(o, "parts")),
        };
        if (obj.parts == null || obj.parts.Count == 0) throw new Exception("The answer has no parts");
        return obj;
    }

    static List<string> Targets(string[,] grid, List<string> onlyCells)
    {
        var list = new List<string>();
        for (int r = 0; r < grid.GetLength(0); r++)
            for (int c = 0; c < grid.GetLength(1); c++)
            {
                if (string.IsNullOrEmpty(grid[r, c])) continue;
                string cell = BoardCoordinates.CellLabel(r, c);
                if (onlyCells == null || onlyCells.Contains(cell)) list.Add(cell);
            }
        return list;
    }

    // ------------------------------------------------------------ requests (adapted from python/blockstage/gen.py)

    const string Spec = @"Shape program spec (what you write for each cell):
Each block stands on one board cell. The cell is the object's footprint, w x d = 0.8 x 0.8 m; the object may be any
height up to 2.4 m (a rug is flat, a bench is low, a shelf is tall). A shape program is a JSON list of primitive parts.
Local frame of the cell:
- origin = centre of the cell, on the floor
- x along width (-0.4 ... +0.4), y along depth (-0.4 ... +0.4), z up (0 ... 2.4)
- before yaw, +x points to the C4 side, +y to the back wall (R6), and the front of the object faces local -y (toward R1, the entrance)
- every part must stay inside the cell and below the max height (a few cm tolerance)

Parts:
| t   | fields | meaning |
| box | p centre, s [sx,sy,sz] full sizes | cuboid |
| cyl | p centre, r radius, h length, optional r2 (radius at the +axis end; 0 = cone), optional axis ""x""/""y""/""z"" (default ""z"") | cylinder / cone / tapered leg |
| sph | p centre, r radius, optional s [sx,sy,sz] scale -> ellipsoid | sphere |
| tor | p centre, R ring radius, r tube radius, optional arc degrees (default 360) | torus lying in the local XY plane, arc starts at +x and runs counter-clockwise. ""rot"":[90,0,0] stands it up in the XZ plane, so arc 180 becomes an arch |

Common optional fields on every part:
- c: colour ""#rrggbb"" (required in practice)
- m: material hint: ""matte"" (default), ""metal"", ""glass"", ""emit"" (self-lit: signs, lamps, neon)
- rot: [rx, ry, rz] Euler degrees, applied X then Y then Z about the part centre (after axis)
- rep: repeat: {""n"": 5, ""d"": [dx,dy,dz]} makes n copies, copy i shifted by i*d. A list of two such objects makes a grid.";

    // gen.py RULES, for cells
    const string Rules = @"Rules:
- Output ONE JSON object and nothing else (no prose, no markdown fence). Do not use any tools.
- Coordinates are metres in the cell's local frame described in the spec. Every part must stay inside the cell's footprint and below its max height. Pick a realistic height for the object (do not stretch everything to the max).
- Model the object so it is recognisable from its silhouette: 6-25 parts per cell (use rep for repeated elements such as slats, shelves, legs, products).
- Parts must touch each other or the floor (nothing floating), and the object should span most of the cell's width so the block reads as a stand-in for it.
- Use a coherent palette of 5-7 colours for the whole scene; use ""emit"" for lights and signs, ""metal""/""glass"" where natural.
- Rotation field is rot (never r, which is a radius).";

    const string Integration = @"Make it ONE designed interior, not separate objects. Use where each block stands and who its neighbours are:
- Against a wall (R6 = back wall, C1 = left wall): the piece backs onto the wall and faces into the room
  (shelving, displays, photo backdrops, signage belong there). Keep the entrance side (R1) open and inviting.
- Neighbours of the same kind join into one piece: counters into one long counter, shelves into a shelving wall,
  seats into a sofa or bench, tables into one long display table, plants into a planter row. Joined pieces must reach the
  shared edge (x or y = +-0.4) at the same height and depth, so they read as one object.
- Things relate to each other: seating faces the table, counter or photo spot next to it; a lamp stands at the edge next to
  what it lights; a display figure stands in front of the display it presents and faces visitors; counters face the room.
- Orientation: give every piece a yaw in degrees, counter-clockwise seen from above: yaw 0 = its front faces R1 (the entrance),
  90 = front faces the C4 side (right), 180 = faces R6 (the back wall), 270 = faces the C1 side (the left wall).
  A piece against the back wall has yaw 0, against the left wall yaw 90.
- Parts are rotated by the yaw; write each piece in its own frame (front = -y) and let the yaw turn it.
- Pieces of the same kind in different places should differ (size, details, products) to fit their spot.
- To save output, a cell may reuse another cell's parts: {""id"": ..., ""copy"": ""R2C3"", ""yaw"": 90} (only if it really fits).";

    static string Describe(string[,] g, int r, int c, BoardConcept existing = null)
    {
        string id = g[r, c];
        string cell = BoardCoordinates.CellLabel(r, c);
        string s = cell + " " + id + " (" + BoardBlockIds.Role(id) + ")";
        var o = existing != null ? existing.Get(cell) : null;
        if (o != null && !string.IsNullOrEmpty(o.label)) s += " = " + o.label;
        return s;
    }

    /// <summary>"front: R1C2 R22k (path); back: ..." for one cell (gen.py block_brief, with neighbours).</summary>
    static string Neighbours(string[,] g, int r, int c, BoardConcept existing = null)
    {
        int rows = g.GetLength(0), cols = g.GetLength(1);
        int[][] sides = { new[] { -1, 0 }, new[] { 1, 0 }, new[] { 0, -1 }, new[] { 0, 1 } };
        string[] names = { "front", "back", "left", "right" };
        var nb = new StringBuilder();
        for (int k = 0; k < 4; k++)
        {
            int rr = r + sides[k][0], cc = c + sides[k][1];
            if (k > 0) nb.Append("; ");
            if (rr < 0 || cc < 0 || rr >= rows || cc >= cols)
            {
                string edge = rr < 0 ? "entrance side (open)" : rr >= rows ? "back wall" : cc < 0 ? "left wall" : "open side";
                nb.Append(names[k]).Append(": ").Append(edge);
                continue;
            }
            nb.Append(names[k]).Append(": ").Append(string.IsNullOrEmpty(g[rr, cc]) ? "empty" : Describe(g, rr, cc, existing));
        }
        return nb.ToString();
    }

    static void AppendRoles(StringBuilder sb)
    {
        sb.AppendLine("What each block type stands for (role hints):");
        foreach (var id in BoardBlockIds.Ids) sb.AppendLine("- " + id + ": " + BoardBlockIds.Role(id));
        sb.AppendLine("- ?: a block that is not in the table yet (make something that fits the spot)");
    }

    static string Palette(BoardConcept existing, string exceptCell = null)
    {
        var palette = new SortedSet<string>();
        if (existing != null)
            foreach (var kv in existing.cells)
            {
                if (kv.Key == exceptCell) continue;
                foreach (var p in ShapeProgramBuilder.Expand(kv.Value.parts))
                {
                    string col = MiniJson.Str(p, "c");
                    if (!string.IsNullOrEmpty(col) && palette.Count < 14) palette.Add(col.ToLowerInvariant());
                }
            }
        return string.Join(", ", palette);
    }

    /// <summary>gen.py gen_scene(), for the board: every cell with its neighbours.</summary>
    public static string BuildRequest(string prompt, string[,] grid, List<string> onlyCells, BoardConcept existing)
    {
        int rows = grid.GetLength(0), cols = grid.GetLength(1);
        var sb = new StringBuilder();
        float cw = BoardConcept.CellFrame;
        sb.AppendLine("You design temporary interiors (pop-up stores, exhibition booths). Blocks on a board stand in for furniture/objects.");
        sb.AppendLine("Turn the block layout below into a complete interior for this concept:");
        sb.AppendLine();
        sb.AppendLine("CONCEPT: " + prompt);
        sb.AppendLine();
        sb.AppendLine(string.Format(System.Globalization.CultureInfo.InvariantCulture,
            "Venue: the board is the room floor, {0} x {1} cells of {2} x {2} m = {3:0.0} x {4:0.0} m. Walls: back (behind R{5}) and left (along C1), 3 m high. " +
            "Entrance and viewer: the front (R1 side). The C{6} side is open.", rows, cols, cw, cols * cw, rows * cw, rows, cols));
        sb.AppendLine();
        AppendRoles(sb);
        sb.AppendLine("Every block of a type keeps that function (its role hint), but design each piece for its spot, as a sensible, varied");
        sb.AppendLine("programme for the space (what stands by the entrance, against the walls, in the centre, next to what).");
        sb.AppendLine();
        sb.AppendLine("Board (" + rows + " rows: R1 at the entrance ... R" + rows + " at the back wall; " + cols + " columns: C1 at the left wall ... C" + cols + " right; '.' = empty):");
        sb.AppendLine(OfflineConceptGenerator.LayoutText(grid));
        sb.AppendLine();

        var targets = Targets(grid, onlyCells);
        sb.AppendLine("Cells to design, with their neighbours (front = toward the entrance R1, back = toward R" + rows + "/the back wall, left = toward C1/the left wall, right = toward C" + cols + "):");
        foreach (var cell in targets)
        {
            int r, c;
            BoardCoordinates.TryParseLabel(cell, out r, out c);
            sb.AppendLine("- " + Describe(grid, r, c) + " -- " + Neighbours(grid, r, c, onlyCells != null ? existing : null));
        }
        sb.AppendLine();

        if (existing != null && onlyCells != null)
        {
            sb.AppendLine("The rest of the scene already exists and stays as it is. Match its style and palette, and join its pieces (one long counter, one shelving wall ...):");
            sb.AppendLine("Existing scene \"" + existing.title + "\", floor " + existing.floor + ":");
            foreach (var kv in existing.cells)
            {
                if (targets.Contains(kv.Key)) continue;
                sb.AppendLine("- " + kv.Key + " " + kv.Value.id + ": " + kv.Value.label + " (yaw " + kv.Value.yaw + ")" +
                              (string.IsNullOrEmpty(kv.Value.prompt) ? "" : " -- " + kv.Value.prompt));
            }
            sb.AppendLine("Colours already used (reuse them where it fits): " + Palette(existing));
            sb.AppendLine();
        }

        sb.AppendLine(Integration);
        sb.AppendLine();
        sb.AppendLine(Spec);
        sb.AppendLine();
        sb.AppendLine(Rules);
        sb.AppendLine();
        sb.AppendLine("Return exactly:");
        sb.AppendLine("{\"title\": \"<2-4 word name of the scene, same language as CONCEPT>\",");
        sb.AppendLine(" \"env\": {\"floor\": \"#rrggbb\", \"wall\": \"#rrggbb\", \"sky\": \"#rrggbb\", \"light\": \"#rrggbb\"},");
        sb.AppendLine(" \"cells\": {\"" + (targets.Count > 0 ? targets[0] : "R1C1") + "\": {\"id\": \"<block id>\", \"label\": \"<short name>\", \"prompt\": \"<one line: what it is and how it joins its neighbours>\", \"yaw\": 0, \"parts\": [...]},");
        sb.AppendLine("           ... one entry for each of these cells: " + string.Join(", ", targets) + "}}");
        return sb.ToString();
    }

    /// <summary>gen.py gen_block(): one cell from its own prompt, reusing the scene's colours.</summary>
    public static string BuildBlockRequest(string scenePrompt, string[,] grid, string cell, string text, BoardConcept existing)
    {
        int r, c;
        BoardCoordinates.TryParseLabel(cell, out r, out c);
        var sb = new StringBuilder();
        sb.AppendLine(Spec);
        sb.AppendLine();
        sb.AppendLine(Rules);
        sb.AppendLine();
        sb.AppendLine("Concept of the whole scene: " + scenePrompt);
        string palette = Palette(existing, cell);
        if (palette.Length > 0) sb.AppendLine("Colours already used in this scene (reuse them where it fits): " + palette);
        sb.AppendLine("Cell " + Describe(grid, r, c) + ", footprint w=0.8 d=0.8 m, max height 2.4 m.");
        sb.AppendLine("Its neighbours (keep relating to them; a joined piece meets its neighbour at the shared edge): " + Neighbours(grid, r, c, existing));
        sb.AppendLine("Object to model: " + text);
        sb.AppendLine();
        sb.AppendLine("Return the object as {\"label\": \"<short name>\", \"prompt\": \"<the request, one line>\", \"yaw\": <degrees, 0 = front faces R1>, \"parts\": [...]}.");
        return sb.ToString();
    }

    /// <summary>gen.py fix_block(): ask again for one cell, feeding back the validator's complaints.</summary>
    public static string BuildFixRequest(string scenePrompt, string[,] grid, string cell, ConceptObject obj, List<string> problems)
    {
        int r, c;
        BoardCoordinates.TryParseLabel(cell, out r, out c);
        var sb = new StringBuilder();
        sb.AppendLine(Spec);
        sb.AppendLine();
        sb.AppendLine(Rules);
        sb.AppendLine();
        sb.AppendLine("Concept of the whole scene: " + scenePrompt);
        sb.AppendLine("Cell " + Describe(grid, r, c) + ", footprint w=0.8 d=0.8 m, max height 2.4 m. Neighbours: " + Neighbours(grid, r, c));
        sb.AppendLine("Object to model: " + obj.label + " -- " + obj.prompt);
        sb.AppendLine();
        sb.AppendLine("Your previous shape program had these problems:");
        sb.AppendLine(MiniJson.Serialize(problems, true));
        sb.AppendLine("Previous parts:");
        sb.AppendLine(MiniJson.Serialize(obj.parts));
        sb.AppendLine();
        sb.AppendLine("Return the corrected object as {\"label\": ..., \"prompt\": ..., \"yaw\": " + obj.yaw.ToString(System.Globalization.CultureInfo.InvariantCulture) + ", \"parts\": [...]}.");
        return sb.ToString();
    }
}
