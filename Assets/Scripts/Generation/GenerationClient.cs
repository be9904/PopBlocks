// GenerationClient.cs
// Unity side of the AI generation pipeline (see docs/PIPELINE.md).
//
//   prompt (BlockBoardReceiver.PromptReceived, the debug panel, or your own UI calling Generate)
//     -> POST /jobs to python/genserver/genserver.py  (prompt + current board + block roles)
//     -> poll GET /jobs/<id> about once a second
//     -> each finished object: download the mesh (.glb, or .fbx when the server converts) or the shape program (.json).
//        In the Editor the .glb / .fbx is also saved in Assets/Generated/Runs/<run>/ and imported (glTFast imports
//        .glb with its textures), and the object is made from that asset. In a built player the .glb is loaded
//        directly with glTFast (an .fbx cannot be loaded there).
//     -> build a hidden template GameObject per block TYPE (e.g. "R1k")
//     -> BlockBoardSpawner.SetGeneratedPrefab(id, template): every cell with that block shows it,
//        and blocks placed or moved later use it too (no new generation needed).
//
// The blocks on the board when a prompt is sent are the scene's blocks (BlockBoardSpawner.RegisterBoard): a block
// put down later that was not there shows nothing and is not generated. Lifted scene blocks float and move to
// where they are put down (see BlockBoardSpawner). With the spawner's Only Registered Blocks off, a block type placed
// after the prompt that has no object yet is generated in the same style (generateNewTypes).
// Mesh objects (.glb / .fbx) get GeneratedLook: metallic 0, brighter colour from dark photos, neon glow (see that file).
// Saved runs: every .glb / .fbx kept in Assets/Generated/Runs/<run>/ can be shown again without the server:
// mock mode loads Mock Run Folder, and in Play mode right-click this component > Load saved run... picks any run
// (LoadSavedRun). Each saved object gets <message id>_<block>_info.json next to it (label, real height), and each
// finished prompt <message id>_scene.json (prompt text, TRELLIS / TRELLIS.2, colours, objects): SavedScenes() lists
// them by prompt text and LoadSavedScene shows one again (PromptQueuePanel > Saved scenes).
// Prompts queue up: Generate / Enqueue add them to Queue and they run one after the other, each with the server
// address and mode that were set when it was queued (so two servers, e.g. TRELLIS and TRELLIS.2, can take turns).
// The queue starts empty in every Play session and holds at most Max Queue prompts waiting or generating; more are
// refused and not sent. Cancel stops a waiting prompt (it is never sent) or the generating one (its server job too,
// POST /cancel).
// Background generation (any mode or server): a saved scene (or a finished prompt) can be shown while a prompt is
// generating. The prompt then goes on out of sight: its objects are made, saved and kept, but the board keeps showing
// the chosen scene, and the prompts after it also run out of sight until the queue is empty. ShowEntry on a Done
// prompt shows its objects at once (kept in memory; older ones load from the project), ShowEntry on the generating
// prompt shows it live again. Inside: two SceneStates, view (what the board shows) and work (what the running prompt
// fills); they are the same object while a prompt is watched live.
// A new scene (prompt or saved scene) starts empty: the previous scene's objects go, and block types without an object
// in the new scene show a plain white cube (BlockBoardSpawner.SetScenePlaceholders).
// Only one job runs at a time; a new prompt replaces the old one.

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.Serialization;
#if UNITY_EDITOR
using UnityEditor;
#endif

public class GenerationClient : MonoBehaviour
{
    // New modes go at the end: scenes store the number, so the order of the existing ones must not change.
    public enum Mode { photoreal, claude, mock, mock_glb, layout }

    [Tooltip("Most prompts waiting or generating at once. More are refused (not sent to the server) until one ends " +
             "or is cancelled.")]
    [Min(1)] public int maxQueue = 3;

    [Serializable]
    public class BlockRole
    {
        public string id;     // block type from the firmware, e.g. "R1k"
        public string role;   // what it stands for, e.g. "house" (a hint for the AI; may be empty)
        public BlockRole(string id, string role) { this.id = id; this.role = role; }
    }

    [Serializable]
    public class ObjectInfo
    {
        public string id, role, status, stage, kind, label, error;
        public string messageId;   // the request that makes this object (see GeneratedObjectInfo)
        public bool cached;
        public string assetPath;   // the saved .glb / .fbx in the project (Editor), for the scene record
        public float heightM;
    }

    /// <summary>One prompt in the queue. state: Waiting, Generating, Done, Failed or Stopped.</summary>
    [Serializable]
    public class QueuedPrompt
    {
        public string prompt, messageId, serverUrl, engine = "", state = "Waiting", error;
        public Mode mode;
        public int ready, total;
        public SavedScene scene;   // set: show this saved scene again instead of generating
        public SavedScene saved;   // where its objects are saved (Done), to show it again
        [NonSerialized] internal object result;   // its SceneState when it finished out of sight (shown at once)
    }

    /// <summary>A scene saved in the project (a message in Assets/Generated/Runs/&lt;run&gt;), listed by its prompt text.</summary>
    [Serializable]
    public class SavedScene
    {
        public string prompt, engine, messageId, folder, when, title;
        public string floor = "", wall = "";   // "#rrggbb" or ""
    }

    [Header("Server (python/genserver/genserver.py)")]
    [Tooltip("Where prompts go. Through an SSH tunnel: http://127.0.0.1:<the tunnel's local port>, for example " +
             "http://127.0.0.1:64123 for  ssh -N -L 64123:<container IP>:8765 user@server. Server on this PC: http://127.0.0.1:8765. " +
             "\"127.0.0.1:64123\" works too. Can be changed during Play (used from the next prompt). " +
             "Right-click this component > Check server (/health) to test it.")]
    public string serverUrl = "http://127.0.0.1:64123";
    [Tooltip("The TRELLIS button in the prompt bar sets Server Url to this: the genserver running TRELLIS (v1), " +
             "e.g. ssh -L 64123:<container IP>:8765")]
    public string trellisServerUrl = "http://127.0.0.1:64123";
    [Tooltip("The TRELLIS.2 button in the prompt bar sets Server Url to this: the genserver running TRELLIS.2, " +
             "e.g. ssh -L 64122:<container IP>:8766")]
    public string trellis2ServerUrl = "http://127.0.0.1:64122";
    [Tooltip("layout = FLUX photo of the space drawn from the board layout (blocks as coloured boxes), each block type's " +
             "object cut out of it and made 3D with TRELLIS (GPU server). photoreal = FLUX + TRELLIS from text only. " +
             "claude = Claude API shape programs. mock = the objects saved in Mock Run Folder (no server; empty folder = the " +
             "server's fake objects). mock_glb = fake GLB objects from the server")]
    public Mode mode = Mode.layout;
    [Tooltip("Optional Claude model id, e.g. claude-opus-5-5. Empty = the server's default")]
    public string claudeModel = "";

    [Header("Board")]
    public BlockBoardReceiver receiver;
    public BlockBoardSpawner spawner;
    [Tooltip("Cell size sent to the AI (m). 0 = use the spawner's cellSize")]
    public float cellSizeOverride = 0f;
    [Tooltip("Tallest object the AI may make (m)")]
    public float maxHeight = 1.8f;

    [Header("When to generate")]
    [Tooltip("Generate when a prompt arrives from the receiver (board, replay file or UI)")]
    public bool generateOnPrompt = true;
    [Tooltip("After a prompt, a newly placed block type without an object is generated in the same style. Only when the " +
             "spawner's Only Registered Blocks is off (by default blocks that were not on the board at the prompt show nothing)")]
    public bool generateNewTypes = true;
    [Tooltip("Also generate the types in 'roles' that are not on the board yet")]
    public bool includeAllRoles = false;
    [Tooltip("What each block type stands for. Placeholder table from docs/SCENARIOS.md; change freely")]
    public List<BlockRole> roles = new List<BlockRole>
    {
        new BlockRole("R1k", "house"), new BlockRole("R2k2", "tree"), new BlockRole("R3k3", "lamp"),
        new BlockRole("R4k7", "bookshelf"), new BlockRole("R10k", "character"), new BlockRole("R22k", "path"),
        new BlockRole("R47k", "water"), new BlockRole("R100k", "rock"),
    };

    [Header("Looks")]
    [Tooltip("Template materials for shape programs (URP Lit). Empty = created from the URP Lit shader")]
    public Material matteMaterial;
    public Material metalMaterial;
    [Tooltip("Should be a Transparent URP Lit material")]
    public Material glassMaterial;
    public Material emitMaterial;
    [Tooltip("Turn GLB meshes about Y before fitting. glTF assets face +Z; 180 makes them face the person")]
    public float glbYawDegrees = 180f;
    [Tooltip("Part of the cell footprint a GLB mesh may use")]
    [Range(0.3f, 1f)] public float glbFill = 0.9f;
    [Tooltip("Editor only: keep every .glb / .fbx the server sends in the project (Save Folder) and make the object from " +
             "that asset. Off = load .glb files directly with glTFast, like a built player")]
    public bool saveInProject = true;
    [Tooltip("Project folder for the saved .glb / .fbx files: <folder>/<run>/<message id>_<block>.glb, " +
             "one <run> folder per prompt + board layout (same name as the server's out/runs/<run>/). Must start with Assets/")]
    [FormerlySerializedAs("fbxFolder")]
    public string saveFolder = "Assets/Generated/Runs";
    [Tooltip("Turn FBX meshes about Y before fitting (the server's .fbx files face +Z like the .glb ones)")]
    public float fbxYawDegrees = 180f;
    [Tooltip("Optional: gets the floor colour of the generated scene")]
    public Renderer floorRenderer;
    [Tooltip("How mesh objects (.glb / .fbx) are adjusted for the scene's lights: metallic, brightness, neon glow")]
    public GeneratedLookSettings look = new GeneratedLookSettings();

    [Header("Saved runs (no server)")]
    [Tooltip("mock mode loads the objects saved in this run folder instead of asking the server (one per block type on " +
             "the board, the newest message's file when there are several). Empty = the server's mock objects")]
    public string mockRunFolder = "Assets/Generated/Runs/minimalist-white-coffee-bean-and-equipme__8blocks-7ead5a";
    [Tooltip("Height (m) for saved objects that have no height saved with them (runs saved before the _info.json " +
             "files): the cell size still limits wide objects")]
    public float savedDefaultHeight = 1.0f;

    [Header("Debug")]
    [Tooltip("Print the server's answers to the Console: its reply to a prompt and each progress message")]
    public bool logServerMessages = true;

    [Header("Timing")]
    public float pollInterval = 1f;
    public int requestTimeoutSeconds = 15;

    // ------------------------------------------------------------ events and state

    /// <summary>A job was sent. Argument: the prompt.</summary>
    public event Action<string> Started;
    /// <summary>An object is ready: block type id and its template (the spawner already uses it).</summary>
    public event Action<string, GameObject> ObjectReady;
    /// <summary>The job finished (some objects may have failed, see Objects).</summary>
    public event Action<string> Finished;
    /// <summary>The job could not run (server down, bad request, no API key ...).</summary>
    public event Action<string> Failed;
    /// <summary>The scene's floor / wall colours changed (null = none: the room goes back to its own colours).
    /// PopBlocksRoom paints its floor and walls with them.</summary>
    public event Action<Color?, Color?> SceneColorsChanged;

    public string Status { get; private set; }
    public bool IsBusy { get { return running != null; } }
    /// <summary>Prompt of the scene the board shows.</summary>
    public string CurrentPrompt { get { return view.prompt; } }
    /// <summary>Message id of the shown scene, e.g. p1208-213405 (sent to the server and put on the objects it makes).</summary>
    public string CurrentMessageId { get { return view.messageId; } }
    public string Title { get { return view.title; } }
    public Color? FloorColor { get; private set; }
    public Color? WallColor { get; private set; }
    public string LastJobId { get; private set; }
    /// <summary>The objects of the scene the board shows.</summary>
    public List<ObjectInfo> Objects { get { return view.objects; } }
    /// <summary>What made the shown scene's objects, as the server says: TRELLIS, TRELLIS.2, mock ...</summary>
    public string CurrentEngine { get { return view.engine; } }
    /// <summary>All prompts of this Play session, in order (the queue and its history).</summary>
    public List<QueuedPrompt> Queue { get { return queue; } }
    /// <summary>The prompt being generated or shown now, or null.</summary>
    public QueuedPrompt CurrentEntry { get { return current; } }
    /// <summary>Prompts waiting or generating (at most maxQueue).</summary>
    public int ActiveCount
    {
        get
        {
            int n = 0;
            foreach (var q in queue) if (q.state == "Waiting" || q.state == "Generating") n++;
            return n;
        }
    }
    /// <summary>True when no more prompts are taken (ActiveCount reached maxQueue).</summary>
    public bool QueueFull { get { return ActiveCount >= Mathf.Max(1, maxQueue); } }
    /// <summary>Why the last Enqueue / Retry / LoadSavedScene was refused (queue full, busy).</summary>
    public string LastRefusal { get; private set; }

    /// <summary>The prompt (or saved scene) the board shows, or null.</summary>
    public QueuedPrompt ShownEntry { get { return view.entry; } }
    /// <summary>The prompt generating out of sight (the board shows another scene), or null.</summary>
    public QueuedPrompt BackgroundEntry { get { return current != null && work != view ? current : null; } }

    /// <summary>True when ShowEntry can show this prompt: the generating one (live again) or a Done one.</summary>
    public bool CanShow(QueuedPrompt q)
    {
        if (q == null) return false;
        if (q == current) return work != view;
        return q.state == "Done" && (q.result != null || q.saved != null) && view.entry != q;
    }

    /// <summary>Shows a prompt's scene on the board: the generating one live again, a Done one from memory (or from
    /// the project). A prompt that is generating out of sight goes on.</summary>
    public bool ShowEntry(QueuedPrompt q)
    {
        if (!CanShow(q)) return false;
        if (q == current)   // watch it live again
        {
            ShowView(work);
            followLive = true;
            if (logServerMessages) Debug.Log("[Generation] showing \"" + q.prompt + "\" live again");
            return true;
        }
        var kept = q.result as SceneState;
        if (kept != null)
        {
            if (current != null && work == view) Detach();
            q.result = null;   // the board owns it now
            ShowView(kept);
            if (logServerMessages) Debug.Log("[Generation] showing \"" + q.prompt + "\" (made " + (current != null ? "while another prompt generates" : "out of sight") + ")");
            return true;
        }
        return LoadSavedScene(q.saved) != null;
    }

    // a scene: its objects, their templates and the scene's look. view = on the board, work = filled by the running prompt
    class SceneState
    {
        public readonly List<ObjectInfo> objects = new List<ObjectInfo>();
        public readonly Dictionary<string, GameObject> templates = new Dictionary<string, GameObject>();
        public readonly Dictionary<string, string> templatePrompt = new Dictionary<string, string>();
        public string prompt, messageId, title, engine;
        public Color? floor, wall;
        public QueuedPrompt entry;
    }

    SceneState view = new SceneState(), work;
    bool followLive = true;   // a prompt that starts is shown live (false: the board shows something else)
    Coroutine viewLoading;     // a saved scene loading onto the board (beside a running prompt)
    int viewGen;

    readonly List<QueuedPrompt> queue = new List<QueuedPrompt>();
    QueuedPrompt current;
    readonly Dictionary<string, string> engineOfServer = new Dictionary<string, string>();   // url -> /health engine
    readonly HashSet<string> probing = new HashSet<string>();
    readonly HashSet<string> reachable = new HashSet<string>(), unreachable = new HashSet<string>();   // last /health

    /// <summary>0: Server Url is the TRELLIS server, 1: the TRELLIS.2 server, -1: another address.</summary>
    public int ServerChoice
    {
        get
        {
            string u = NormalizeUrl(serverUrl);
            return u == NormalizeUrl(trellisServerUrl) ? 0 : u == NormalizeUrl(trellis2ServerUrl) ? 1 : -1;
        }
    }

    /// <summary>The TRELLIS (0) or TRELLIS.2 (1) server for the next prompts; asks it which engine it runs.
    /// Prompts already queued keep their server.</summary>
    public void ChooseServer(int choice)
    {
        string url = NormalizeUrl(choice == 1 ? trellis2ServerUrl : trellisServerUrl);
        if (string.IsNullOrEmpty(url)) return;
        serverUrl = url;
        CheckServerEngine(url, true);
        Debug.Log("[Generation] next prompts go to " + (choice == 1 ? "TRELLIS.2" : "TRELLIS") + " at " + url);
    }

    /// <summary>What the last /health of this server said: "checking", "unreachable", "ready" (with engine, e.g.
    /// TRELLIS.2; "" from an older genserver that does not say) or "" (not checked yet).</summary>
    public string ServerState(string url, out string engine)
    {
        url = NormalizeUrl(url);
        if (!engineOfServer.TryGetValue(url, out engine)) engine = "";
        if (probing.Contains(url)) return "checking";
        if (unreachable.Contains(url)) return "unreachable";
        return reachable.Contains(url) ? "ready" : "";
    }

    /// <summary>Asks a server for /health (engine name, reachable). again = false: only when not known or it was
    /// unreachable last time.</summary>
    public void CheckServerEngine(string url, bool again)
    {
        url = NormalizeUrl(url);
        if (string.IsNullOrEmpty(url) || probing.Contains(url) || !Application.isPlaying) return;
        if (!again && reachable.Contains(url)) return;
        probing.Add(url);   // "checking" from now on
        StartCoroutine(ProbeEngine(url));
    }
    Mode activeMode;          // mode and server of the prompt that is running (set when it was queued)
    string activeBaseUrl;
    List<SavedScene> savedScenes;
    bool savedScenesDirty = true;

    readonly Dictionary<GameObject, List<UnityEngine.Object>> lookAssets = new Dictionary<GameObject, List<UnityEngine.Object>>();
    readonly HashSet<string> waitingTypes = new HashSet<string>();
    ShapeMaterials materials;
    Transform templateRoot;
    Coroutine running;
    int generation;
    string styleJobId;

    /// <summary>serverUrl cleaned up: "127.0.0.1:64123" → "http://127.0.0.1:64123", no trailing slash.</summary>
    public string ServerBaseUrl { get { return NormalizeUrl(serverUrl); } }

    // the server of the prompt that is running (its Server Url when it was queued)
    string JobBaseUrl { get { return string.IsNullOrEmpty(activeBaseUrl) ? ServerBaseUrl : activeBaseUrl; } }

    public static string NormalizeUrl(string url)
    {
        url = (url ?? "").Trim().TrimEnd('/');
        if (url.Length > 0 && !url.Contains("://")) url = "http://" + url;
        return url;
    }

    /// <summary>
    /// Asks the server for /health (3 s timeout) and logs the answer. Works in Edit and Play mode.
    /// Inspector: right-click the Generation Client component > Check server (/health).
    /// </summary>
    [ContextMenu("Check server (/health)")]
    public void CheckServer()
    {
        string url = ServerBaseUrl + "/health";
        try
        {
            var req = (System.Net.HttpWebRequest)System.Net.WebRequest.Create(url);
            req.Timeout = 3000;
            req.ReadWriteTimeout = 3000;
            req.Proxy = null;
            using (var resp = (System.Net.HttpWebResponse)req.GetResponse())
            using (var reader = new System.IO.StreamReader(resp.GetResponseStream()))
            {
                string body = reader.ReadToEnd();
                if (body.Length > 400) body = body.Substring(0, 400) + " ...";
                Debug.Log("[Generation] server OK at " + ServerBaseUrl + "\n" + body);
            }
        }
        catch (Exception e)
        {
            Debug.LogWarning("[Generation] server not reachable at " + url + ": " + e.Message +
                             "\nIs genserver.py running, and is the SSH tunnel open on this port?");
        }
    }

    /// <summary>Template of a block type, or null.</summary>
    public GameObject GetTemplate(string id)
    {
        GameObject g;
        return view.templates.TryGetValue(id, out g) ? g : null;
    }

    float CellSize
    {
        get
        {
            if (cellSizeOverride > 0f) return cellSizeOverride;
            return spawner != null && spawner.cellSize > 0f ? spawner.cellSize : 0.6f;
        }
    }

    // ------------------------------------------------------------ lifecycle

    void Awake()
    {
        Status = "idle";
        materials = new ShapeMaterials { matte = matteMaterial, metal = metalMaterial, glass = glassMaterial, emit = emitMaterial };
        var holder = new GameObject("GeneratedTemplates");
        holder.transform.SetParent(transform, false);
        holder.SetActive(false);   // templates stay hidden; the spawner shows copies on the cells
        templateRoot = holder.transform;
        work = view;
    }

    void OnEnable()
    {
#if UNITY_2023_1_OR_NEWER
        if (receiver == null) receiver = FindFirstObjectByType<BlockBoardReceiver>();
        if (spawner == null) spawner = FindFirstObjectByType<BlockBoardSpawner>();
#else
        if (receiver == null) receiver = FindObjectOfType<BlockBoardReceiver>();
        if (spawner == null) spawner = FindObjectOfType<BlockBoardSpawner>();
#endif
        if (receiver != null)
        {
            receiver.PromptReceived += OnPrompt;
            receiver.BlockPlaced += OnPlaced;
        }
    }

    void OnDisable()
    {
        if (receiver != null)
        {
            receiver.PromptReceived -= OnPrompt;
            receiver.BlockPlaced -= OnPlaced;
        }
    }

    void OnDestroy()
    {
        if (materials != null) materials.Clear();
    }

    void OnPrompt(string text)
    {
        if (generateOnPrompt && !string.IsNullOrEmpty(text)) Generate(text);
    }

    void OnPlaced(BlockEvent e)
    {
        if (spawner != null && spawner.RegisteredOnly) return;   // not a block of this scene: shows nothing
        if (work != view) return;   // the board shows another scene than the one being made
        if (!generateNewTypes || string.IsNullOrEmpty(work.prompt) || e.id == "?" || string.IsNullOrEmpty(e.id)) return;
        string p;
        if (work.templatePrompt.TryGetValue(e.id, out p) && p == work.prompt) return;   // already has this style
        if (IsPending(e.id)) return;
        waitingTypes.Add(e.id);
        if (running == null) StartFollowUp();
    }

    bool IsPending(string id)
    {
        foreach (var o in work.objects)
            if (o.id == id && (o.status == "pending" || o.status == "running")) return true;
        return waitingTypes.Contains(id);
    }

    // ------------------------------------------------------------ public API

    /// <summary>Queues a prompt (see Enqueue): objects for every block type on the board when it starts.</summary>
    public void Generate(string prompt)
    {
        Enqueue(prompt);
    }

    /// <summary>Adds a prompt to the queue. Prompts run one after the other, each with the Server Url and Mode set
    /// now; the board is read when it starts.</summary>
    public QueuedPrompt Enqueue(string prompt)
    {
        if (string.IsNullOrEmpty(prompt) || prompt.Trim().Length == 0) return null;
        var q = new QueuedPrompt { prompt = prompt.Trim(), serverUrl = serverUrl, mode = mode };
        return AddToQueue(q);
    }

    /// <summary>Shows a saved scene (from SavedScenes, or a Done prompt) on the board, from the project. Not a queue
    /// entry. A prompt that is generating goes on out of sight (see ShowEntry to watch it again).</summary>
    public QueuedPrompt LoadSavedScene(SavedScene scene)
    {
        if (scene == null || string.IsNullOrEmpty(scene.folder)) return null;
        if (current != null && work == view) Detach();   // the prompt goes on out of sight
        if (current == null && running != null) CancelRunning();   // a follow-up of the scene that leaves the board
        var s = new SceneState { prompt = scene.prompt, messageId = NewMessageId(), engine = scene.engine ?? "",
                                 title = string.IsNullOrEmpty(scene.title) ? scene.prompt : scene.title,
                                 floor = ParseHex(scene.floor), wall = ParseHex(scene.wall) };
        var q = new QueuedPrompt { prompt = scene.prompt, serverUrl = serverUrl, mode = Mode.mock, engine = scene.engine ?? "",
                                   scene = scene, state = "Generating", messageId = s.messageId };
        s.entry = q;
        ShowView(s);
        if (logServerMessages && current != null)
            Debug.Log("[Generation] showing the saved scene \"" + scene.prompt + "\"; \"" + current.prompt + "\" goes on in the background");
        StartSavedRun(scene.folder, null, scene, s, false);
        return q;
    }

    // the running prompt leaves the board: it keeps its own scene (objects stay, hidden), the board gets a new one
    void Detach()
    {
        if (spawner != null) spawner.ClearGeneratedPrefabs();   // its templates stay, the cells go back to cubes
        view = new SceneState();
        followLive = false;
    }

    // a scene goes onto the board: the one shown before goes (unless the running prompt still fills it)
    void ShowView(SceneState s)
    {
        CancelViewLoad();
        bool jobRunning = current != null || running != null;
        if (view != s && !(jobRunning && view == work)) DestroyScene(view);
        else if (spawner != null) spawner.ClearGeneratedPrefabs();
        view = s;
        if (!jobRunning) work = view;   // follow-ups (block types placed later) belong to the scene on the board
        if (spawner != null)
        {
            spawner.SetScenePlaceholders(true);
            spawner.RegisterBoard();
            foreach (var kv in s.templates) spawner.SetGeneratedPrefab(kv.Key, kv.Value);
        }
        SetSceneColors(s.floor, s.wall);
    }

    // its templates go (from the board too when it is shown)
    void DestroyScene(SceneState s)
    {
        if (s == null) return;
        if (s == view && spawner != null) spawner.ClearGeneratedPrefabs();
        foreach (var g in s.templates.Values) DestroyTemplate(g);
        s.templates.Clear();
        s.templatePrompt.Clear();
    }

    void CancelViewLoad()
    {
        viewGen++;
        if (viewLoading != null) StopCoroutine(viewLoading);
        viewLoading = null;
    }

    /// <summary>Cancels a prompt. Waiting: it leaves the queue (it was never sent). Generating: it stops now, the server
    /// is told to stop its job (POST /cancel), objects already shown stay, and the next prompt starts.</summary>
    public void Cancel(QueuedPrompt q)
    {
        if (q == null) return;
        if (q.state == "Waiting")
        {
            queue.Remove(q);
            if (logServerMessages) Debug.Log("[Generation] removed from the queue (not sent): \"" + q.prompt + "\"");
            return;
        }
        if (q != current) return;
        StopCurrent("Cancelled", "cancelled");
        Status = "cancelled: " + q.prompt;
        if (logServerMessages) Debug.Log("[Generation] cancelled \"" + q.prompt + "\" (message " + q.messageId + ")");
    }

    // the running prompt stops: its coroutine, its server job, its objects that were not made
    void StopCurrent(string state, string why)
    {
        var q = current;
        bool server = q != null && q.scene == null && running != null &&
                      !(q.mode == Mode.mock && !string.IsNullOrEmpty(mockRunFolder));
        string baseUrl = JobBaseUrl, rid = q != null ? q.messageId : null;
        CancelRunning();
        waitingTypes.Clear();
        foreach (var o in work.objects)
            if (o.status == "pending" || o.status == "running") { o.status = "cancelled"; o.error = why; }
        EndEntry(state, why);
        if (server && !string.IsNullOrEmpty(rid) && Application.isPlaying) StartCoroutine(SendCancel(baseUrl, rid));
    }

    // POST /cancel {"request_id"}: genserver stops the job of this message (and its follow-ups)
    IEnumerator SendCancel(string baseUrl, string messageId)
    {
        using (var req = new UnityWebRequest(baseUrl + "/cancel", "POST"))
        {
            req.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(
                PopJson.Serialize(new Dictionary<string, object> { { "request_id", messageId } })));
            req.downloadHandler = new DownloadHandlerBuffer();
            req.SetRequestHeader("Content-Type", "application/json");
            req.timeout = 10;
            string sendError;
            var op = Send(req, out sendError);
            if (op == null) { Debug.LogWarning("[Generation] cancel not sent: " + sendError); yield break; }
            yield return op;
            if (req.result == UnityWebRequest.Result.Success)
            {
                if (logServerMessages) Debug.Log("[Generation] server cancelled message " + messageId + ": " + req.downloadHandler.text);
            }
            else if (req.responseCode == 404)
                Debug.LogWarning("[Generation] the server at " + baseUrl + " has no /cancel (older genserver: pull and restart " +
                                 "it). Its job for " + messageId + " runs on until it ends, and the next prompt waits behind it.");
            else
                Debug.LogWarning("[Generation] cancel of " + messageId + " failed: " + req.error);
        }
    }

    /// <summary>Sends a finished prompt again (same text, server and mode), for objects that failed. Leave the board as
    /// it was: the server then takes the objects it already made from its cache and makes only the missing ones (from
    /// the object pictures it already cut out, so TRELLIS only).</summary>
    public QueuedPrompt Retry(QueuedPrompt q)
    {
        if (q == null || q.scene != null || string.IsNullOrEmpty(q.prompt)) return null;
        return AddToQueue(new QueuedPrompt { prompt = q.prompt, serverUrl = q.serverUrl, mode = q.mode });
    }

    /// <summary>Takes a prompt that has not started out of the queue.</summary>
    public void RemoveFromQueue(QueuedPrompt q)
    {
        if (q != null && q.state == "Waiting") queue.Remove(q);
    }

    /// <summary>Label for a queue entry: TRELLIS, TRELLIS.2, mock, saved ... ("" while not known yet).</summary>
    public string EngineOf(QueuedPrompt q)
    {
        if (q == null) return "";
        if (!string.IsNullOrEmpty(q.engine)) return q.engine;
        if (q.scene != null) return "saved";
        if (q.mode == Mode.mock || q.mode == Mode.mock_glb) return "mock";
        if (q.mode == Mode.claude) return "Claude shapes";
        string e;
        return engineOfServer.TryGetValue(NormalizeUrl(q.serverUrl), out e) ? e : "";
    }

    // which engine a server uses (its /health "engine"), so waiting prompts show TRELLIS or TRELLIS.2
    IEnumerator ProbeEngine(string baseUrl)
    {
        probing.Add(baseUrl);
        bool ok = false;
        using (var req = UnityWebRequest.Get(baseUrl + "/health"))
        {
            req.timeout = 5;
            string sendError;
            var op = Send(req, out sendError);
            if (op != null)
            {
                yield return op;
                if (req.result == UnityWebRequest.Result.Success)
                {
                    ok = true;
                    string engine = null;
                    try { engine = PopJson.Str(PopJson.Parse(req.downloadHandler.text), "engine", ""); }
                    catch (Exception) { engine = null; }
                    if (!string.IsNullOrEmpty(engine)) engineOfServer[baseUrl] = engine;
                }
            }
        }
        if (ok) { reachable.Add(baseUrl); unreachable.Remove(baseUrl); }
        else { unreachable.Add(baseUrl); reachable.Remove(baseUrl); }
        probing.Remove(baseUrl);
    }

    QueuedPrompt AddToQueue(QueuedPrompt q)
    {
        if (QueueFull)
        {
            LastRefusal = "the queue is full (" + ActiveCount + " / " + Mathf.Max(1, maxQueue) +
                          "): wait for a prompt to finish or cancel one";
            Debug.LogWarning("[Generation] not sent: \"" + q.prompt + "\" (" + LastRefusal + ")");
            return null;
        }
        LastRefusal = null;
        bool idle = current == null && running == null;
        foreach (var x in queue) idle &= x.state != "Waiting";
        if (idle) followLive = true;   // a new prompt while nothing runs: shown live (it replaces the scene on the board)
        queue.Add(q);
        if (q.scene == null && (q.mode == Mode.layout || q.mode == Mode.photoreal))
        {
            string url = NormalizeUrl(q.serverUrl);
            if (!string.IsNullOrEmpty(url) && !engineOfServer.ContainsKey(url) && !probing.Contains(url) && Application.isPlaying)
                StartCoroutine(ProbeEngine(url));
        }
        int ahead = -1;
        foreach (var x in queue) if (x.state == "Waiting" || x.state == "Generating") ahead++;
        if (logServerMessages)
            Debug.Log("[Generation] queued " + (q.scene != null ? "saved scene " : "") + "\"" + q.prompt + "\"" +
                      (ahead > 0 ? " (" + ahead + " before it)" : ""));
        if (running == null && current == null) StartNext();
        return q;
    }

    void Update()
    {
        if (current != null)
        {
            int ready = 0;
            foreach (var o in work.objects) if (o.status == "loaded") ready++;
            current.ready = ready;
            current.total = work.objects.Count;
            if (running == null && waitingTypes.Count == 0 && current.state == "Generating")   // ended without a result
                EndEntry(work.objects.Count > 0 && ready > 0 ? "Done" : "Failed", ready > 0 ? null : Status);
        }
        if (current == null && running == null && waitingTypes.Count == 0) StartNext();
    }

    void StartNext()
    {
        foreach (var q in queue)
            if (q.state == "Waiting") { StartPrompt(q); return; }
    }

    void StartPrompt(QueuedPrompt q)
    {
        CancelRunning();   // a follow-up of the scene before
        current = q;
        q.state = "Generating";
        activeMode = q.mode;
        activeBaseUrl = NormalizeUrl(string.IsNullOrEmpty(q.serverUrl) ? serverUrl : q.serverUrl);
        q.messageId = NewMessageId();
        currentRun = null;   // set by the server's answer
        followUps = 0;
        styleJobId = null;
        waitingTypes.Clear();
        var s = new SceneState { prompt = q.prompt, messageId = q.messageId, engine = q.engine ?? "", entry = q };
        if (followLive)
        {
            // shown live: nothing of the previous scene stays; blocks without an object in this one are white.
            // The colours stay until the server sends the new ones.
            s.floor = view.floor;
            s.wall = view.wall;
            work = s;
            ShowView(s);
        }
        else work = s;   // out of sight: the board keeps showing what the user chose
        if (q.scene != null)
        {
            StartSavedRun(q.scene.folder, null, q.scene, work, true);
            return;
        }
        var ids = new List<string>();
        foreach (var e in BoardBlocks()) if (!ids.Contains(e.id)) ids.Add(e.id);
        if (includeAllRoles || ids.Count == 0)
            foreach (var r in roles) if (r != null && !string.IsNullOrEmpty(r.id) && !ids.Contains(r.id)) ids.Add(r.id);
        if (activeMode == Mode.mock && !string.IsNullOrEmpty(mockRunFolder))
        {
            q.saved = new SavedScene { folder = AssetFolder(mockRunFolder), prompt = q.prompt, engine = "" };
            StartSavedRun(mockRunFolder, ids, null, work, true);   // mock: the objects of a saved run, no server
            return;
        }
        StartJob(ids, false);
    }

    // the running prompt ended: Done, Failed or Stopped
    void EndEntry(string state, string error)
    {
        if (current == null) return;
        var q = current;
        current = null;
        int ready = 0;
        foreach (var o in work.objects) if (o.status == "loaded") ready++;
        q.ready = ready;
        q.total = work.objects.Count;
        if (state == "Done" && ready == 0 && q.total > 0) { state = "Failed"; error = error ?? "no object could be loaded"; }
        q.state = state;
        q.error = error;
        if (q.scene != null) q.saved = q.scene;
        if (state == "Done" && q.scene == null) WriteSceneRecord(q, work);
        if (q.saved != null && string.IsNullOrEmpty(q.saved.engine)) q.saved.engine = q.engine;
        if (work != view)   // made out of sight: kept to be shown at once (ShowEntry), else it goes
        {
            if (state == "Done") KeepResult(q, work);
            else DestroyScene(work);
            work = view;
            bool waiting = false;
            foreach (var x in queue) waiting |= x.state == "Waiting";
            if (!waiting) followLive = true;   // the queue is done: the next prompt sent is shown live
            if (logServerMessages) Debug.Log("[Generation] \"" + q.prompt + "\" " + state.ToLowerInvariant() + " out of sight" + (state == "Done" ? ": click it in the queue to show it" : ""));
        }
        for (int i = 0; queue.Count > 30 && i < queue.Count; )   // keep the history short (active ones stay)
        {
            if (queue[i].state != "Waiting" && queue[i].state != "Generating") { DropResult(queue[i]); queue.RemoveAt(i); }
            else i++;
        }
        savedScenesDirty = true;
    }

    // a prompt made out of sight keeps its objects in memory (the newest Keep Results; older ones load from the project)
    void KeepResult(QueuedPrompt q, SceneState s)
    {
        q.result = s;
        int kept = 0;
        for (int i = queue.Count - 1; i >= 0; i--)
            if (queue[i].result != null && ++kept > 3) DropResult(queue[i]);
    }

    void DropResult(QueuedPrompt q)
    {
        var s = q.result as SceneState;
        q.result = null;
        if (s != null && s != view && s != work) DestroyScene(s);
    }

    // ------------------------------------------------------------ saved runs

    /// <summary>
    /// Shows the objects saved in a run folder (Assets/Generated/Runs/&lt;run&gt;) again, without the server: one per
    /// block type, from the newest message in the folder. Like a prompt, the blocks on the board become the scene's
    /// blocks. Works in Play mode.
    /// </summary>
    public void LoadSavedRun(string folder)
    {
        if (string.IsNullOrEmpty(folder)) return;
        folder = AssetFolder(folder);
        LoadSavedScene(new SavedScene { folder = folder, prompt = PromptFromRun(Path.GetFileName(folder)), engine = "" });
    }

    [ContextMenu("Load saved run...")]
    void LoadSavedRunMenu()
    {
#if UNITY_EDITOR
        if (!Application.isPlaying) { Debug.LogWarning("[Generation] Load saved run works in Play mode"); return; }
        string start = Path.Combine(ProjectRoot(), (saveFolder ?? "Assets").Replace('/', Path.DirectorySeparatorChar));
        string picked = EditorUtility.OpenFolderPanel("Saved run (a folder in " + saveFolder + ")", start, "");
        if (!string.IsNullOrEmpty(picked)) LoadSavedRun(picked);
#endif
    }

    // isJob: a prompt in mock mode (fills work, runs as the queue's job); else a saved scene onto the board (view),
    // which can load while a prompt generates out of sight
    void StartSavedRun(string folder, List<string> ids, SavedScene scene, SceneState s, bool isJob)
    {
        if (isJob) CancelRunning();
        else CancelViewLoad();
        folder = AssetFolder(folder);
        string only = scene != null ? scene.messageId : null;   // null = the newest file of each block type
        if (ids == null)
        {
            ids = new List<string>(SavedRunFiles(folder, only).Keys);
            ids.Sort();
        }
        if (isJob) currentRequestId = s.messageId;
        s.objects.Clear();
        foreach (var id in ids) s.objects.Add(new ObjectInfo { id = id, role = RoleOf(id), status = "pending", messageId = s.messageId });
        if (scene != null && isJob)
        {
            s.title = string.IsNullOrEmpty(scene.title) ? scene.prompt : scene.title;
            s.floor = ParseHex(scene.floor);
            s.wall = ParseHex(scene.wall);
            if (s == view) SetSceneColors(s.floor, s.wall);
        }
        if (isJob) running = StartCoroutine(LoadRun(folder, ids, generation, only, s, true));
        else viewLoading = StartCoroutine(LoadRun(folder, ids, viewGen, only, s, false));
    }

    bool Alive(int gen, bool isJob) { return isJob ? gen == generation : gen == viewGen; }

    // the status line follows the running prompt; a saved scene loading beside it does not take it over
    void SetStatus(string text, bool isJob)
    {
        if (isJob || current == null) Status = text;
    }

    // a saved scene on the board finished loading
    void EndView(SceneState s, string state, string error)
    {
        var q = s.entry;
        if (q == null) return;
        int ready = 0;
        foreach (var o in s.objects) if (o.status == "loaded") ready++;
        q.ready = ready;
        q.total = s.objects.Count;
        q.state = state;
        q.error = error;
        q.saved = q.scene;
    }

    IEnumerator LoadRun(string folder, List<string> ids, int gen, string only, SceneState s, bool isJob)
    {
        string run = Path.GetFileName(folder);
        if (string.IsNullOrEmpty(s.title)) s.title = run;
        SetStatus("loading the saved run " + run, isJob);
        if (logServerMessages) Debug.Log("[Generation] loading saved objects from " + folder + (only != null ? " (message " + only + ")" : "") + " (no server)");
        if (isJob && Started != null) Started(s.prompt);
        Dictionary<string, string> messageOf;
        var files = SavedRunFiles(folder, out messageOf, only);
        if (files.Count == 0)
        {
            string why = "no .glb / .fbx in " + folder + " (Generation Client > Mock Run Folder, or Load saved run...)";
            if (isJob) Fail(why, gen);
            else
            {
                Debug.LogWarning("[Generation] " + why);
                EndView(s, "Failed", why);
                viewLoading = null;
            }
            yield break;
        }
        int loaded = 0;
        foreach (string id in ids)
        {
            ObjectInfo info = s.objects.Find(o => o.id == id);
            string path;
            if (!files.TryGetValue(id, out path))
            {
                info.status = "failed";
                info.error = "no saved object for this block type in " + run;
                if (logServerMessages) Debug.Log("[Generation] " + id + ": " + info.error);
                continue;
            }
            info.status = "running";
            info.messageId = messageOf[id];
            string label, prompt;
            float height;
            SavedInfo(folder, path, messageOf[id], id, out label, out prompt, out height);
            info.label = label;
            GameObject model = null;
            string error = null;
#if UNITY_EDITOR
            var asset = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            if (asset != null) model = InstantiateAsset(asset);
#endif
            if (model == null && path.EndsWith(".glb", StringComparison.OrdinalIgnoreCase) && GlbObjectLoader.IsAvailable)
            {
                byte[] data = null;
                try { data = File.ReadAllBytes(Path.Combine(ProjectRoot(), path)); }
                catch (Exception e) { error = e.Message; }
                if (data != null)
                {
                    yield return GlbObjectLoader.Load(data, path, templateRoot, (go, err) => { model = go; error = err; });
                    if (!Alive(gen, isJob)) { if (model != null) Destroy(model); yield break; }
                }
            }
            if (model == null)
            {
                info.status = "failed";
                info.error = error ?? ("could not load " + path);
                Debug.LogWarning("[Generation] " + id + ": " + info.error);
                continue;
            }
            bool fbx = path.EndsWith(".fbx", StringComparison.OrdinalIgnoreCase);
            if (height <= 0f && logServerMessages)
                Debug.Log("[Generation] " + id + ": no height saved with " + Path.GetFileName(path) + ", shown " +
                          savedDefaultHeight.ToString("0.##") + " m tall (Saved Default Height)");
            var template = GlbObjectLoader.WrapAndFit(model, "Saved_" + info.messageId + "_" + id + "_" + label, templateRoot,
                                                      CellSize, maxHeight, glbFill, fbx ? fbxYawDegrees : glbYawDegrees,
                                                      height > 0f ? height : savedDefaultHeight);
            info.assetPath = path;
            info.heightM = height;
            if (string.IsNullOrEmpty(s.engine))
            {
                s.engine = EngineOfFile(Path.Combine(ProjectRoot(), path));
                if (isJob && current != null) current.engine = s.engine;
                if (s.entry != null && string.IsNullOrEmpty(s.entry.engine)) s.entry.engine = s.engine;
            }
            InstallTemplate(info, template, prompt, fbx ? "fbx" : "glb", path, path, "saved run", s);
            loaded++;
            SetStatus("loading the saved run " + run + ": " + loaded + " / " + ids.Count, isJob);
            yield return null;
            if (!Alive(gen, isJob)) yield break;
        }
        string done = "done: saved run " + run + " (" + loaded + " / " + ids.Count + ")";
        SetStatus(done, isJob);
        if (logServerMessages) Debug.Log("[Generation] " + done);
        if (isJob)
        {
            EndEntry(loaded > 0 ? "Done" : "Failed", loaded > 0 ? null : "nothing loaded from " + run);
            if (Finished != null) Finished("saved run");
            running = null;
        }
        else
        {
            EndView(s, loaded > 0 ? "Done" : "Failed", loaded > 0 ? null : "nothing loaded from " + run);
            viewLoading = null;
        }
    }

    /// <summary>Block id -> newest saved .glb / .fbx in the folder (files are named &lt;message id&gt;_&lt;block&gt;.glb).</summary>
    public static Dictionary<string, string> SavedRunFiles(string folder, string onlyMessage = null)
    {
        Dictionary<string, string> messageOf;
        return SavedRunFiles(folder, out messageOf, onlyMessage);
    }

    // onlyMessage: just that message's files (and its follow-ups, <message id>-1 ...)
    static Dictionary<string, string> SavedRunFiles(string folder, out Dictionary<string, string> messageOf,
                                                    string onlyMessage = null)
    {
        var best = new Dictionary<string, string>();
        messageOf = new Dictionary<string, string>();
        folder = AssetFolder(folder);
        string full = Path.Combine(ProjectRoot(), folder);
        if (!Directory.Exists(full)) return best;
        foreach (string f in Directory.GetFiles(full))
        {
            string ext = Path.GetExtension(f).ToLowerInvariant();
            if (ext != ".glb" && ext != ".fbx") continue;
            string stem = Path.GetFileNameWithoutExtension(f);
            int cut = stem.IndexOf('_');
            if (cut <= 0 || cut == stem.Length - 1) continue;
            string msg = stem.Substring(0, cut), id = stem.Substring(cut + 1);
            if (!string.IsNullOrEmpty(onlyMessage) && msg != onlyMessage && !msg.StartsWith(onlyMessage + "-")) continue;
            string had;
            if (messageOf.TryGetValue(id, out had) && string.CompareOrdinal(msg, had) <= 0) continue;   // keep the newest
            best[id] = folder + "/" + Path.GetFileName(f);
            messageOf[id] = msg;
        }
        return best;
    }

    // Label, prompt and real height of a saved object: from its _info.json, else from the server's
    // <message id>_objects.json when it was copied into the folder, else none (height 0).
    void SavedInfo(string folder, string path, string msg, string id, out string label, out string prompt, out float height)
    {
        label = "";
        prompt = "";
        height = 0f;
        string full = Path.Combine(ProjectRoot(), path);
        string side = Path.Combine(Path.GetDirectoryName(full), Path.GetFileNameWithoutExtension(full) + "_info.json");
        string list = Path.Combine(ProjectRoot(), folder, msg + "_objects.json");
        try
        {
            if (File.Exists(side))
            {
                object o = PopJson.Parse(File.ReadAllText(side));
                label = PopJson.Str(o, "label", "");
                prompt = PopJson.Str(o, "prompt", "");
                height = (float)PopJson.Num(o, "height_m", 0);
            }
            else if (File.Exists(list))
            {
                var o = PopJson.Obj(PopJson.Obj(PopJson.Parse(File.ReadAllText(list)), "objects"), id);
                if (o != null)
                {
                    label = PopJson.Str(o, "label", "");
                    prompt = PopJson.Str(o, "prompt", "");
                    height = (float)PopJson.Num(o, "height_m", 0);
                }
            }
        }
        catch (Exception e) { Debug.LogWarning("[Generation] could not read the info of " + path + ": " + e.Message); }
    }

    // writes <file>_info.json next to a saved .glb / .fbx, so LoadSavedRun knows its label and real height
    void WriteSavedInfo(string assetPath, ObjectInfo info, string prompt, string objectPrompt, float height)
    {
        if (string.IsNullOrEmpty(assetPath)) return;
        try
        {
            string full = Path.Combine(ProjectRoot(), assetPath);
            string side = Path.Combine(Path.GetDirectoryName(full), Path.GetFileNameWithoutExtension(full) + "_info.json");
            var d = new Dictionary<string, object>
            {
                { "block", info.id }, { "label", info.label ?? "" }, { "prompt", objectPrompt ?? "" }, { "height_m", height },
                { "message_id", info.messageId ?? "" }, { "scene_prompt", prompt ?? "" }, { "mode", activeMode.ToString() },
                { "engine", CurrentEngine ?? "" },
                { "file", Path.GetFileName(assetPath) },
            };
            File.WriteAllText(side, PopJson.Serialize(d));
#if UNITY_EDITOR
            string sideAsset = assetPath.Substring(0, assetPath.Length - Path.GetExtension(assetPath).Length) + "_info.json";
            AssetDatabase.ImportAsset(sideAsset);
#endif
        }
        catch (Exception e) { Debug.LogWarning("[Generation] could not write the info next to " + assetPath + ": " + e.Message); }
    }

    // ------------------------------------------------------------ saved scenes (by prompt text)

    /// <summary>Scenes saved in the project, newest first: one per finished prompt (its _scene.json), and one per
    /// message in older run folders (prompt text from the folder name). Cached; refreshed after each prompt.</summary>
    public List<SavedScene> SavedScenes(bool refresh = false)
    {
        if (savedScenes == null || refresh || savedScenesDirty)
        {
            savedScenesDirty = false;
            savedScenes = ScanSavedScenes(SaveRoot());
        }
        return savedScenes;
    }

    static List<SavedScene> ScanSavedScenes(string root)
    {
        var list = new List<SavedScene>();
        string full = Path.Combine(ProjectRoot(), root);
        if (!Directory.Exists(full)) return list;
        foreach (string dir in Directory.GetDirectories(full))
        {
            string folder = root + "/" + Path.GetFileName(dir);
            var recorded = new HashSet<string>();
            foreach (string f in Directory.GetFiles(dir, "*_scene.json"))
            {
                try
                {
                    object o = PopJson.Parse(File.ReadAllText(f));
                    var sc = new SavedScene
                    {
                        prompt = PopJson.Str(o, "prompt", ""), engine = PopJson.Str(o, "engine", ""),
                        messageId = PopJson.Str(o, "message_id", ""), title = PopJson.Str(o, "title", ""),
                        floor = PopJson.Str(o, "floor", ""), wall = PopJson.Str(o, "wall", ""), folder = folder,
                    };
                    sc.when = WhenOf(sc.messageId);
                    list.Add(sc);
                    recorded.Add(sc.messageId);
                }
                catch (Exception e) { Debug.LogWarning("[Generation] could not read " + f + ": " + e.Message); }
            }
            var older = new Dictionary<string, string>();   // message id -> engine (runs without _scene.json)
            foreach (string f in Directory.GetFiles(dir))
            {
                string ext = Path.GetExtension(f).ToLowerInvariant();
                if (ext != ".glb" && ext != ".fbx") continue;
                string stem = Path.GetFileNameWithoutExtension(f);
                int cut = stem.IndexOf('_');
                if (cut <= 0) continue;
                string msg = BaseMessage(stem.Substring(0, cut)), had;
                if (recorded.Contains(msg) || (older.TryGetValue(msg, out had) && had != "")) continue;
                older[msg] = EngineOfFile(f);   // "" (an .fbx, or cannot tell): the next file of the message may tell
            }
            foreach (var kv in older)
                list.Add(new SavedScene { prompt = PromptFromRun(Path.GetFileName(dir)), engine = kv.Value,
                                          messageId = kv.Key, folder = folder, when = WhenOf(kv.Key) });
        }
        list.Sort((a, b) => string.CompareOrdinal(b.messageId ?? "", a.messageId ?? ""));
        return list;
    }

    // <run folder>/<message id>_scene.json: what a finished prompt made (Editor, objects saved in the project)
    void WriteSceneRecord(QueuedPrompt q, SceneState sc)
    {
#if UNITY_EDITOR
        if (!saveInProject || string.IsNullOrEmpty(currentRun) || string.IsNullOrEmpty(q.messageId)) return;
        var objs = new Dictionary<string, object>();
        foreach (var o in sc.objects)
            if (o.status == "loaded" && !string.IsNullOrEmpty(o.assetPath))
                objs[o.id] = new Dictionary<string, object> { { "file", Path.GetFileName(o.assetPath) }, { "label", o.label ?? "" }, { "height_m", o.heightM } };
        if (objs.Count == 0) return;
        try
        {
            string folder = SaveRoot() + "/" + SafeName(currentRun);
            string name = q.messageId + "_scene.json";
            var d = new Dictionary<string, object>
            {
                { "prompt", q.prompt }, { "message_id", q.messageId }, { "mode", q.mode.ToString() }, { "engine", q.engine ?? "" },
                { "title", sc.title ?? "" }, { "server", q.serverUrl ?? "" }, { "saved_at", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") },
                { "floor", sc.floor.HasValue ? "#" + ColorUtility.ToHtmlStringRGB(sc.floor.Value) : "" },
                { "wall", sc.wall.HasValue ? "#" + ColorUtility.ToHtmlStringRGB(sc.wall.Value) : "" },
                { "objects", objs },
            };
            File.WriteAllText(Path.Combine(ProjectRoot(), folder, name), PopJson.Serialize(d));
            AssetDatabase.ImportAsset(folder + "/" + name);
            q.saved = new SavedScene { prompt = q.prompt, engine = q.engine, messageId = q.messageId, folder = folder,
                                       title = sc.title ?? "", when = WhenOf(q.messageId),
                                       floor = (string)d["floor"], wall = (string)d["wall"] };
            if (logServerMessages) Debug.Log("[Generation] scene saved: " + folder + "/" + name);
        }
        catch (Exception e) { Debug.LogWarning("[Generation] could not save the scene record: " + e.Message); }
#endif
    }

    // "p1210-144409-1" -> "p1210-144409": follow-ups belong to their prompt
    static string BaseMessage(string msg)
    {
        var m = Regex.Match(msg ?? "", @"^(p\d{4}-\d{6}[a-z]?)");
        return m.Success ? m.Groups[1].Value : msg;
    }

    // "p1210-144409" -> "12-10 14:44"
    static string WhenOf(string msg)
    {
        var m = Regex.Match(msg ?? "", @"^p(\d{2})(\d{2})-(\d{2})(\d{2})");
        return m.Success ? m.Groups[1].Value + "-" + m.Groups[2].Value + " " + m.Groups[3].Value + ":" + m.Groups[4].Value : "";
    }

    // "cozy-warm-book-cafe__8blocks-476c24" -> "cozy warm book cafe"
    static string PromptFromRun(string run)
    {
        int cut = (run ?? "").IndexOf("__", StringComparison.Ordinal);
        return (cut > 0 ? run.Substring(0, cut) : run ?? "").Replace('-', ' ');
    }

    /// <summary>TRELLIS.2 writes a metallic / roughness texture, TRELLIS v1 only a colour texture: a guess for files
    /// saved without a scene record. "" when it cannot tell.</summary>
    public static string EngineOfFile(string fullPath)
    {
        if (string.IsNullOrEmpty(fullPath) || !fullPath.EndsWith(".glb", StringComparison.OrdinalIgnoreCase)) return "";
        try
        {
            using (var fs = File.OpenRead(fullPath))
            using (var br = new BinaryReader(fs))
            {
                if (br.ReadUInt32() != 0x46546C67) return "";   // "glTF"
                br.ReadUInt32();
                br.ReadUInt32();
                int len = (int)br.ReadUInt32();
                br.ReadUInt32();
                if (len <= 0 || len > 32 * 1024 * 1024) return "";
                string json = Encoding.UTF8.GetString(br.ReadBytes(len));
                return json.Contains("metallicRoughnessTexture") ? "TRELLIS.2" : "TRELLIS";
            }
        }
        catch (Exception) { return ""; }
    }

    static Color? ParseHex(string hex)
    {
        Color c;
        return !string.IsNullOrEmpty(hex) && ColorUtility.TryParseHtmlString(hex, out c) ? c : (Color?)null;
    }

    // saveFolder cleaned up, under Assets/
    string SaveRoot()
    {
        string root = (saveFolder ?? "").Trim().Replace('\\', '/').TrimEnd('/');
        return root == "Assets" || root.StartsWith("Assets/") ? root : "Assets/Generated/Runs";
    }

    static string ProjectRoot()
    {
        return Path.GetDirectoryName(Application.dataPath);
    }

    // "E:/PopBlocks/Assets/Generated/Runs/x" or "Assets\Generated\Runs\x/" -> "Assets/Generated/Runs/x"
    static string AssetFolder(string folder)
    {
        string f = (folder ?? "").Trim().Replace('\\', '/').TrimEnd('/');
        string root = ProjectRoot().Replace('\\', '/').TrimEnd('/') + "/";
        if (f.StartsWith(root, StringComparison.OrdinalIgnoreCase)) f = f.Substring(root.Length);
        return f;
    }

    /// <summary>Generate the given block types in the style of the current prompt.</summary>
    public void GenerateTypes(IEnumerable<string> ids)
    {
        foreach (var id in ids) if (!string.IsNullOrEmpty(id) && id != "?") waitingTypes.Add(id);
        if (running == null) StartFollowUp();
    }

    /// <summary>Remove all generated objects; the spawner goes back to its prefabs / cubes.</summary>
    public void ClearGenerated()
    {
        if (current != null) StopCurrent("Stopped", "cleared");   // its server job is cancelled too
        CancelRunning();
        CancelViewLoad();
        queue.RemoveAll(q => q.state == "Waiting");   // not sent yet
        DestroyScene(view);
        view = new SceneState();
        work = view;
        followLive = true;
        if (spawner != null)
        {
            spawner.SetScenePlaceholders(false);
            spawner.ClearRegistration();
        }
        waitingTypes.Clear();
        Status = "idle";
        if (FloorColor.HasValue || WallColor.HasValue)
        {
            FloorColor = null;
            WallColor = null;
            if (SceneColorsChanged != null) SceneColorsChanged(null, null);
        }
    }

    // ------------------------------------------------------------ jobs

    void StartFollowUp()
    {
        if (string.IsNullOrEmpty(work.prompt) || waitingTypes.Count == 0 || work != view) return;
        var ids = new List<string>(waitingTypes);
        waitingTypes.Clear();
        StartJob(ids, true);
    }

    void CancelRunning()
    {
        generation++;
        if (running != null) StopCoroutine(running);
        running = null;
    }

    // ---- message ids: p<month><day>-<hour><minute><second>, readable and in time order
    string currentRequestId;
    int followUps;
    string currentRun;   // server folder name for this prompt + layout, e.g. cozy-coffee-shop__4blocks-3f2a9c
    static string lastIdBase;
    static int sameSecond;

    static string NewMessageId()
    {
        string id = "p" + DateTime.Now.ToString("MMdd-HHmmss");
        if (id == lastIdBase) return id + (char)('a' + Mathf.Min(sameSecond++, 25));   // more prompts in one second: ...a, ...b
        lastIdBase = id;
        sameSecond = 0;
        return id;
    }

    void StartJob(List<string> ids, bool followUp)
    {
        if (ids.Count == 0) { Status = "nothing to generate (no blocks on the board)"; return; }
        CancelRunning();
        if (string.IsNullOrEmpty(work.messageId)) work.messageId = NewMessageId();
        // follow-ups (block types placed later, same style) keep the prompt's id with a number
        currentRequestId = followUp ? work.messageId + "-" + (++followUps) : work.messageId;
        if (!followUp) work.objects.Clear();
        work.objects.RemoveAll(o => ids.Contains(o.id));
        foreach (var id in ids) work.objects.Add(new ObjectInfo { id = id, role = RoleOf(id), status = "pending", messageId = currentRequestId });
        running = StartCoroutine(RunJob(BuildRequest(ids, followUp), generation));
    }

    string RoleOf(string id)
    {
        foreach (var r in roles) if (r != null && r.id == id) return r.role ?? "";
        return "";
    }

    List<BlockEvent> BoardBlocks()
    {
        var list = new List<BlockEvent>();
        if (receiver == null) return list;
        foreach (var e in receiver.GetAllBlocks())
            if (!string.IsNullOrEmpty(e.id) && e.id != "?") list.Add(e);
        return list;
    }

    string BuildRequest(List<string> ids, bool followUp)
    {
        var blocks = new List<object>();
        foreach (var e in BoardBlocks())
            blocks.Add(new Dictionary<string, object> { { "row", e.row }, { "col", e.col }, { "id", e.id } });
        var types = new List<object>();
        foreach (var id in ids) types.Add(new Dictionary<string, object> { { "id", id }, { "role", RoleOf(id) } });
        var body = new Dictionary<string, object>
        {
            { "prompt", work.prompt }, { "mode", activeMode.ToString() },
            { "rows", receiver != null && receiver.Rows > 0 ? receiver.Rows : 6 },
            { "cols", receiver != null && receiver.Cols > 0 ? receiver.Cols : 4 },
            { "cell_size", CellSize }, { "max_height", maxHeight },
            { "blocks", blocks }, { "types", types }, { "request_id", currentRequestId ?? "" },
        };
        if (!string.IsNullOrEmpty(claudeModel)) body["model"] = claudeModel;
        if (followUp && !string.IsNullOrEmpty(styleJobId)) body["style_of"] = styleJobId;
        return PopJson.Serialize(body);
    }

    IEnumerator RunJob(string requestJson, int gen)
    {
        string prompt = work.prompt;
        Status = "sending request";
        if (logServerMessages)
            Debug.Log("[Generation] sending message " + currentRequestId + " to " + JobBaseUrl + "/jobs (mode " + activeMode + "): " + prompt);
        if (Started != null) Started(prompt);
        string baseUrl = JobBaseUrl;

        string jobId = null;
        using (var req = new UnityWebRequest(baseUrl + "/jobs", "POST"))
        {
            req.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(requestJson));
            req.downloadHandler = new DownloadHandlerBuffer();
            req.SetRequestHeader("Content-Type", "application/json");
            req.timeout = requestTimeoutSeconds;
            string sendError;
            var op = Send(req, out sendError);
            if (op == null) { Fail(sendError, gen); yield break; }
            yield return op;
            if (gen != generation) yield break;
            if (req.result == UnityWebRequest.Result.ProtocolError)
            {
                Fail("server refused the request (" + req.responseCode + "): " + ServerError(req), gen);
                yield break;
            }
            if (req.result != UnityWebRequest.Result.Success)
            {
                Fail(UnreachableMessage(baseUrl, req.error), gen);
                yield break;
            }
            object accepted = PopJson.Parse(req.downloadHandler.text);
            jobId = PopJson.Str(accepted, "job_id");
            NoteEngine(PopJson.Str(accepted, "engine", ""));
            currentRun = PopJson.Str(accepted, "run", "");
            string reply = PopJson.Str(accepted, "reply", "");
            if (string.IsNullOrEmpty(reply)) reply = "job " + jobId + " accepted";   // older genserver without "reply"
            Status = reply;
            if (logServerMessages) Debug.Log("[Generation] server: " + reply);
        }
        LastJobId = jobId;
        if (styleJobId == null) styleJobId = jobId;
        var handled = new HashSet<string>();
        string lastServerMessage = null;
        var loggedPictures = new HashSet<string>();

        while (true)
        {
            object job = null;
            using (var req = UnityWebRequest.Get(baseUrl + "/jobs/" + jobId))
            {
                req.timeout = requestTimeoutSeconds;
                string sendError;
                var op = Send(req, out sendError);
                if (op == null) { Fail(sendError, gen); yield break; }
                yield return op;
                if (gen != generation) yield break;
                if (req.result == UnityWebRequest.Result.Success)
                {
                    try { job = PopJson.Parse(req.downloadHandler.text); }
                    catch (Exception e) { Debug.LogWarning("[Generation] bad job JSON: " + e.Message); }
                }
                else Debug.LogWarning("[Generation] poll failed: " + req.error);
            }
            if (job != null)
            {
                NoteEngine(PopJson.Str(job, "engine", ""));
                ApplyScene(job);
                LogScenePictures(job, loggedPictures);
                Status = PopJson.Str(job, "message", "");
                if (logServerMessages && !string.IsNullOrEmpty(Status) && Status != lastServerMessage)
                {
                    lastServerMessage = Status;
                    Debug.Log("[Generation] server (" + jobId + "): " + Status);
                }
                foreach (object o in PopJson.List(job, "objects") ?? new List<object>())
                {
                    var info = UpdateInfo(o);
                    if (info == null || info.status != "done" || handled.Contains(info.id)) continue;
                    handled.Add(info.id);
                    yield return LoadObject(o, info, prompt, gen);
                    if (gen != generation) yield break;
                }
                string st = PopJson.Str(job, "status");
                if (st == "done" || st == "error")
                {
                    Status = st == "done" ? "done: " + (work.title ?? prompt) : "failed: " + PopJson.Str(job, "error", "");
                    EndEntry(st == "done" ? "Done" : "Failed", st == "done" ? null : PopJson.Str(job, "error", "job failed"));
                    if (st == "error" && Failed != null) Failed(PopJson.Str(job, "error", "job failed"));
                    if (Finished != null) Finished(jobId);
                    break;
                }
            }
            yield return new WaitForSeconds(pollInterval);
            if (gen != generation) yield break;
        }
        running = null;
        if (waitingTypes.Count > 0) StartFollowUp();   // types placed while this job was running
    }

    ObjectInfo UpdateInfo(object o)
    {
        string id = PopJson.Str(o, "id");
        ObjectInfo info = work.objects.Find(x => x.id == id);
        if (info == null) return null;
        if (info.status != "loaded" && info.status != "failed") info.status = PopJson.Str(o, "status", info.status);
        info.stage = PopJson.Str(o, "stage");
        info.kind = PopJson.Str(o, "kind");
        info.label = PopJson.Str(o, "label", info.label);
        info.cached = PopJson.Num(o, "cached") > 0;
        if (PopJson.Has(o, "error")) info.error = PopJson.Str(o, "error");
        return info;
    }

    // Links to the pictures the server made for this job (layout drawing, scene photo, concept photo), once each.
    // They open in a browser on this PC while the SSH tunnel is open.
    void LogScenePictures(object job, HashSet<string> logged)
    {
        if (!logServerMessages) return;
        var urls = PopJson.Obj(job, "scene_urls");
        if (urls == null) return;
        string[,] names = { { "layout_jpg", "board layout drawing" }, { "scene_jpg", "scene photo (FLUX)" }, { "concept_jpg", "concept photo (FLUX)" } };
        for (int i = 0; i < names.GetLength(0); i++)
        {
            string key = names[i, 0];
            if (logged.Contains(key) || !PopJson.Has(urls, key)) continue;
            logged.Add(key);
            Debug.Log("[Generation] " + names[i, 1] + ": " + PopJson.Str(urls, key));
        }
    }

    void ApplyScene(object job)
    {
        string title = PopJson.Str(job, "title");
        if (!string.IsNullOrEmpty(title)) work.title = title;
        var env = PopJson.Obj(job, "env");
        if (env == null) return;
        Color? floor = work.floor, wall = work.wall;
        if (PopJson.Has(env, "floor")) floor = GenShapeBuilder.ParseColor(PopJson.Str(env, "floor"));
        if (PopJson.Has(env, "wall")) wall = GenShapeBuilder.ParseColor(PopJson.Str(env, "wall"));
        if (SameColor(floor, work.floor) && SameColor(wall, work.wall)) return;
        if (logServerMessages)
            Debug.Log("[Generation] floor / wall colours: " + PopJson.Str(env, "floor", "-") + " / " + PopJson.Str(env, "wall", "-") +
                      (work == view ? "" : " (out of sight)"));
        work.floor = floor;
        work.wall = wall;
        if (work == view) SetSceneColors(floor, wall);
    }

    void NoteEngine(string engine)
    {
        if (string.IsNullOrEmpty(engine) || engine == work.engine) return;
        work.engine = engine;
        if (current != null) current.engine = engine;
        if ((activeMode == Mode.layout || activeMode == Mode.photoreal) && !string.IsNullOrEmpty(activeBaseUrl))
            engineOfServer[activeBaseUrl] = engine;
    }

    void SetSceneColors(Color? floor, Color? wall)
    {
        if (SameColor(floor, FloorColor) && SameColor(wall, WallColor)) return;
        FloorColor = floor;
        WallColor = wall;
        if (floorRenderer != null && FloorColor.HasValue)
        {
            var m = floorRenderer.material;   // instance, so the shared asset is not changed
            if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", FloorColor.Value);
            else m.color = FloorColor.Value;
        }
        if (SceneColorsChanged != null) SceneColorsChanged(FloorColor, WallColor);
    }

    static bool SameColor(Color? a, Color? b)
    {
        if (a.HasValue != b.HasValue) return false;
        if (!a.HasValue) return true;
        Color x = a.Value, y = b.Value;
        return Mathf.Abs(x.r - y.r) < 0.002f && Mathf.Abs(x.g - y.g) < 0.002f && Mathf.Abs(x.b - y.b) < 0.002f;
    }

    IEnumerator LoadObject(object o, ObjectInfo info, string prompt, int gen)
    {
        var urls = PopJson.Obj(o, "urls");
        string kind = PopJson.Str(o, "kind");
        string name = "Gen_" + (string.IsNullOrEmpty(info.messageId) ? "" : info.messageId + "_") + info.id + "_" + (info.label ?? "");
        string sourceFile = "";
        string assetPath = "";
        GameObject template = null;
        string error = null;

        if (urls != null && PopJson.Has(urls, "fbx"))
        {
#if UNITY_EDITOR
            byte[] data = null;
            string url = PopJson.Str(urls, "fbx");
            sourceFile = url;
            yield return Download(url, (bytes, err) => { data = bytes; error = err; });
            if (gen != generation) yield break;
            GameObject asset = null;
            if (data != null)
            {
                try
                {
                    assetPath = SaveAsset(data, currentRun, url.Substring(url.LastIndexOf('/') + 1));
                    asset = AssetDatabase.LoadAssetAtPath<GameObject>(assetPath);
                    if (asset == null) error = "Unity could not import " + assetPath + " (see the Console for the FBX importer's message)";
                }
                catch (Exception e) { error = "could not save the .fbx in the project: " + e.Message; }
            }
            if (asset != null)
            {
                template = GlbObjectLoader.WrapAndFit(InstantiateAsset(asset), name, templateRoot, CellSize, maxHeight, glbFill,
                                                      fbxYawDegrees, (float)PopJson.Num(o, "height_m", 0));
                if (logServerMessages) Debug.Log("[Generation] " + info.id + " saved in the project: " + assetPath);
            }
#else
            error = "the server sent an .fbx, which only the Unity Editor can import. For a built player start genserver with --no-fbx";
#endif
        }
        else if (kind == "shape" && urls != null && PopJson.Has(urls, "json"))
        {
            string text = null;
            sourceFile = PopJson.Str(urls, "json");
            yield return Download(sourceFile, (bytes, err) =>
            {
                error = err;
                if (bytes != null) text = Encoding.UTF8.GetString(bytes);
            });
            if (gen != generation) yield break;
            if (text != null)
            {
                try
                {
                    var warnings = new List<string>();
                    template = GenShapeBuilder.Build(text, name, materials.Get, warnings);
                    template.transform.SetParent(templateRoot, false);
                    foreach (var w in warnings) Debug.LogWarning("[Generation] " + info.id + ": " + w);
                }
                catch (Exception e) { error = "shape program could not be built: " + e.Message; }
            }
        }
        else if (urls != null && PopJson.Has(urls, "glb") && !GlbObjectLoader.IsAvailable)
        {
            error = "this object is a GLB mesh: install glTFast (Package Manager > Add package by name > com.unity.cloud.gltfast)";
        }
        else if (urls != null && PopJson.Has(urls, "glb"))
        {
            byte[] data = null;
            string url = PopJson.Str(urls, "glb");
            sourceFile = url;
            yield return Download(url, (bytes, err) => { data = bytes; error = err; });
            if (gen != generation) yield break;
            if (data != null)
            {
                GameObject model = null;
#if UNITY_EDITOR
                // keep the .glb in the project: glTFast imports it as a model asset (mesh, textures, materials)
                if (saveInProject)
                {
                    try
                    {
                        assetPath = SaveAsset(data, currentRun, url.Substring(url.LastIndexOf('/') + 1));
                        var asset = AssetDatabase.LoadAssetAtPath<GameObject>(assetPath);
                        if (asset != null) model = InstantiateAsset(asset);
                        else Debug.LogWarning("[Generation] glTFast did not import " + assetPath + "; loading the file directly instead");
                    }
                    catch (Exception e) { Debug.LogWarning("[Generation] could not save the .glb in the project (" + e.Message + "); loading it directly"); }
                }
#endif
                if (model == null)
                {
                    yield return GlbObjectLoader.Load(data, url, templateRoot, (go, err) => { model = go; error = err; });
                    if (gen != generation) { if (model != null) Destroy(model); yield break; }
                }
                if (model != null)
                {
                    error = null;
                    template = GlbObjectLoader.WrapAndFit(model, name, templateRoot, CellSize, maxHeight, glbFill, glbYawDegrees,
                                                          (float)PopJson.Num(o, "height_m", 0));
                    if (logServerMessages && !string.IsNullOrEmpty(assetPath))
                        Debug.Log("[Generation] " + info.id + " saved in the project: " + assetPath);
                }
            }
        }
        else error = "no file for kind '" + kind + "'";

        if (template == null)
        {
            info.status = "failed";
            info.error = error ?? "unknown error";
            Debug.LogWarning("[Generation] " + info.id + " failed: " + info.error);
            yield break;
        }
        if (!string.IsNullOrEmpty(assetPath))   // label and real height, for LoadSavedRun later
            WriteSavedInfo(assetPath, info, prompt, PopJson.Str(o, "prompt", ""), (float)PopJson.Num(o, "height_m", 0));
        info.assetPath = assetPath;
        info.heightM = (float)PopJson.Num(o, "height_m", 0);
        InstallTemplate(info, template, prompt, kind, sourceFile, assetPath, activeMode.ToString(), work);
    }

    // the object becomes its block type's template in scene sc: look, tag; on the board (spawner, events) when sc is shown
    void InstallTemplate(ObjectInfo info, GameObject template, string prompt, string kind, string sourceFile,
                         string assetPath, string modeName, SceneState sc)
    {
        if (kind != "shape")   // TRELLIS meshes: metallic 0, brighter colour, neon glow (see GeneratedLook.cs)
        {
            string lookNote;
            lookAssets[template] = GeneratedLook.Apply(template, look, out lookNote);
            if (logServerMessages) Debug.Log("[Generation] " + info.id + " look: " + lookNote);
        }
        // which message made it: visible in the Inspector of the template and of every copy on the cells
        var tag = template.GetComponent<GeneratedObjectInfo>();
        if (tag == null) tag = template.AddComponent<GeneratedObjectInfo>();
        tag.messageId = info.messageId;
        tag.prompt = prompt;
        tag.blockId = info.id;
        tag.label = info.label;
        tag.mode = modeName;
        tag.file = string.IsNullOrEmpty(sourceFile) ? "" : sourceFile.Substring(sourceFile.LastIndexOf('/') + 1);
        tag.assetPath = assetPath;

        GameObject old;
        sc.templates.TryGetValue(info.id, out old);
        sc.templates[info.id] = template;
        sc.templatePrompt[info.id] = prompt;
        info.status = "loaded";
        bool shown = sc == view;
        if (shown && spawner != null) spawner.SetGeneratedPrefab(info.id, template);   // respawns that type's cells
        if (old != null && old != template) DestroyTemplate(old);                      // after its copies are gone
        if (shown && ObjectReady != null) ObjectReady(info.id, template);
    }

    void DestroyTemplate(GameObject g)
    {
        if (g == null) return;
        List<UnityEngine.Object> made;
        if (lookAssets.TryGetValue(g, out made))
        {
            foreach (var o in made) if (o != null) Destroy(o);
            lookAssets.Remove(g);
        }
        Destroy(g);
    }

#if UNITY_EDITOR
    /// <summary>Writes a .glb / .fbx into saveFolder/run/ and imports it now. Returns the asset path (Assets/...).</summary>
    string SaveAsset(byte[] data, string run, string fileName)
    {
        string root = (saveFolder ?? "").Trim().Replace('\\', '/').TrimEnd('/');
        if (root != "Assets" && !root.StartsWith("Assets/")) root = "Assets/Generated/Runs";
        string folder = EnsureAssetFolder(root + "/" + SafeName(string.IsNullOrEmpty(run) ? "unsorted" : run));
        string path = folder + "/" + SafeName(fileName);
        string full = Path.Combine(Path.GetDirectoryName(Application.dataPath), path);
        File.WriteAllBytes(full, data);
        AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
        return path;
    }

    /// <summary>A copy of an imported model under an extra parent, so the model's own root transform stays as imported
    /// (an FBX from Blender often has a rotation on its root, e.g. -90 on X).</summary>
    GameObject InstantiateAsset(GameObject asset)
    {
        var holder = new GameObject(asset.name);
        holder.transform.SetParent(templateRoot, false);
        Instantiate(asset, holder.transform, false).name = asset.name;
        return holder;
    }

    static string EnsureAssetFolder(string path)
    {
        string current = "Assets";
        foreach (string part in path.Split('/'))
        {
            if (part == "Assets" || part.Length == 0) continue;
            string next = current + "/" + part;
            if (!AssetDatabase.IsValidFolder(next)) AssetDatabase.CreateFolder(current, part);
            current = next;
        }
        return current;
    }

    static string SafeName(string name)
    {
        var sb = new StringBuilder();
        foreach (char c in name) sb.Append(Array.IndexOf(Path.GetInvalidFileNameChars(), c) >= 0 || c == '/' ? '_' : c);
        return sb.ToString();
    }
#endif

    IEnumerator Download(string url, Action<byte[], string> done)
    {
        using (var req = UnityWebRequest.Get(url))
        {
            req.timeout = Math.Max(requestTimeoutSeconds, 60);
            string sendError;
            var op = Send(req, out sendError);
            if (op == null) { done(null, sendError); yield break; }
            yield return op;
            if (req.result != UnityWebRequest.Result.Success) done(null, "download failed: " + req.error + " (" + url + ")");
            else done(req.downloadHandler.data, null);
        }
    }

    string UnreachableMessage(string baseUrl, string error)
    {
        string hint = (error ?? "").IndexOf("timeout", StringComparison.OrdinalIgnoreCase) >= 0
            ? "No answer within " + requestTimeoutSeconds + " s. The SSH tunnel is probably stuck, closed or points to the " +
              "wrong address. Restart it:  ssh -N -o ServerAliveInterval=30 -L <port>:<container IP>:8765 user@server  " +
              "then right-click Generation Client > Check server (/health); the genserver window should print '<- GET /health'."
            : "Is genserver.py running, and is the SSH tunnel open on this port? " +
              "Right-click Generation Client > Check server (/health) to test.";
        return "server not reachable at " + baseUrl + " (" + error + "). " + hint;
    }

    const string InsecureHttpHint =
        "Unity blocks plain http:// requests in this project. Edit > Project Settings > Player > Other Settings > " +
        "Configuration > Allow downloads over HTTP > Always allowed (genserver and the SSH tunnel use http://)";

    // SendWebRequest throws (instead of failing the request) when the project does not allow plain http://.
    // Catching it here turns the crash into a readable status and Console message.
    static UnityWebRequestAsyncOperation Send(UnityWebRequest req, out string error)
    {
        error = null;
        try { return req.SendWebRequest(); }
        catch (InvalidOperationException e)
        {
            error = e.Message.IndexOf("Insecure", StringComparison.OrdinalIgnoreCase) >= 0 ? InsecureHttpHint : e.Message;
            return null;
        }
    }

    void Fail(string message, int gen)
    {
        if (gen != generation) return;
        Status = "failed: " + message;
        foreach (var o in work.objects)
            if (o.status == "pending" || o.status == "running") { o.status = "failed"; o.error = message; }
        Debug.LogWarning("[Generation] " + message);
        running = null;
        EndEntry("Failed", message);
        if (Failed != null) Failed(message);
    }

    static string ServerError(UnityWebRequest req)
    {
        try
        {
            string text = req.downloadHandler != null ? req.downloadHandler.text : null;
            return string.IsNullOrEmpty(text) ? "" : PopJson.Str(PopJson.Parse(text), "error", text);
        }
        catch (Exception) { return ""; }
    }
}
