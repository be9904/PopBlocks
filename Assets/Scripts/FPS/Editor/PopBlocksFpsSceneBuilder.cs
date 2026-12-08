// PopBlocksFpsSceneBuilder.cs (Editor only)
// Menu: PopBlocks > Open FPS Scene, PopBlocks > Rebuild FPS Scene
//
// Builds Assets/Scenes/PopBlocks_FPS.unity, a desktop first-person scene for testing with the real board:
//  - Room (PopBlocksRoom): a life-size pop-up store, 1 Unity unit = 1 m. Board cell 1.5 m, so the
//    board area is 6 m (C1..C4) x 9 m (R1..R6); the room adds aisles: about 7.6 m x 11.8 m, 3 m ceiling.
//    Floor tiles are 0.75 m (2 per cell) as a size reference.
//  - Player (FirstPersonController): CharacterController 1.75 m tall, camera at eye height 1.6 m,
//    standing in the entrance aisle in front of R1 and facing R6.
//  - BlockBoard: BlockBoardReceiver listening on Wi-Fi (UDP 5005, Log Events on → Console),
//    BoardStatusHud (connection + last events on screen, F1), BoardDebugWindow (signal details + 6x4 grid, L),
//    DualSenseSupport (PS5 controller extras), PromptBar (Enter: type a prompt) + GenerationClient
//    (layout mode: objects from a FLUX photo of the board layout, final 8 pop-up roles, 2.8 m height limit),
//    BlockBoardReplay (off; for tests without a board).
//  - BoardArea: grid and labels on the floor, BlockBoardSpawner (a cube per block until AI objects are set),
//    SpawnedObjectColliders so the player bumps into the objects.
// Materials and the floor texture are saved in Assets/PopBlocks/FPS (created once, then reused, so edits stay).

using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

public static class PopBlocksFpsSceneBuilder
{
    const string ScenePath = "Assets/Scenes/PopBlocks_FPS.unity";
    const string AssetDir = "Assets/PopBlocks/FPS";
    const string ScenarioPath = "Assets/BlockBoardScenarios/scenario1_cozy_book_popup.txt";

    /// <summary>One board cell on the room floor, in meters.</summary>
    public const float CellSize = 1.5f;

    [MenuItem("PopBlocks/Open FPS Scene")]
    public static void OpenScene()
    {
        if (AssetDatabase.LoadAssetAtPath<SceneAsset>(ScenePath) != null)
        {
            if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
            EditorSceneManager.OpenScene(ScenePath);
            return;
        }
        Build(false);
    }

    [MenuItem("PopBlocks/Rebuild FPS Scene")]
    public static void RebuildScene()
    {
        Build(true);
    }

    /// <summary>
    /// Adds PromptBar and a GenerationClient (Server Url in its Inspector) to the BlockBoard object
    /// of the open scene, without rebuilding it. Save the scene afterwards.
    /// </summary>
    [MenuItem("PopBlocks/Add Prompt Bar to Open Scene")]
    public static void AddPromptBarToOpenScene()
    {
        if (EditorApplication.isPlaying)
        {
            EditorUtility.DisplayDialog("Add Prompt Bar", "Stop Play first; changes made during Play are not kept.", "OK");
            return;
        }
        var receiver = Object.FindFirstObjectByType<BlockBoardReceiver>();
        if (receiver == null)
        {
            EditorUtility.DisplayDialog("Add Prompt Bar", "The open scene has no BlockBoardReceiver (BlockBoard object).", "OK");
            return;
        }
        GameObject go = receiver.gameObject;

        var gen = Object.FindFirstObjectByType<GenerationClient>();
        if (gen == null)
        {
            gen = Undo.AddComponent<GenerationClient>(go);
            gen.receiver = receiver;
            gen.spawner = Object.FindFirstObjectByType<BlockBoardSpawner>();
            gen.mode = GenerationClient.Mode.layout;
            gen.maxHeight = 2.8f;
            gen.roles = PromptBar.PopupRoles();
            EditorUtility.SetDirty(gen);
        }
        var bar = Object.FindFirstObjectByType<PromptBar>();
        if (bar == null)
        {
            bar = Undo.AddComponent<PromptBar>(go);
            bar.receiver = receiver;
            bar.client = gen;
            bar.player = Object.FindFirstObjectByType<FirstPersonController>();
            EditorUtility.SetDirty(bar);
        }
        EditorSceneManager.MarkSceneDirty(go.scene);
        Selection.activeGameObject = bar.gameObject;
        Debug.Log("[PopBlocks] Prompt Bar and Generation Client are on '" + bar.gameObject.name +
                  "'. Set Generation Client > Server Url (e.g. http://127.0.0.1:64123), then save the scene (Ctrl+S).");
    }

    static void Build(bool ask)
    {
        if (ask && AssetDatabase.LoadAssetAtPath<SceneAsset>(ScenePath) != null &&
            !EditorUtility.DisplayDialog("Rebuild FPS Scene",
                ScenePath + " will be built again from scratch. Changes you made to it by hand are lost.",
                "Rebuild", "Cancel"))
            return;
        if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;

        EnsureFolder(AssetDir);
        Texture2D floorTex = FloorTexture();
        Material floorMat = MaterialAsset("Floor", Color.white, floorTex, 0.25f);
        Material wallMat = MaterialAsset("Wall", new Color(0.93f, 0.91f, 0.87f), null, 0.1f);
        Material ceilMat = MaterialAsset("Ceiling", new Color(0.96f, 0.96f, 0.95f), null, 0.05f);

        var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

        // ---- light: one sun and a soft ambient. The room shell does not block the sun (PopBlocksRoom.shellCastsShadows).
        RenderSettings.ambientMode = AmbientMode.Trilight;
        RenderSettings.ambientSkyColor = new Color(0.62f, 0.64f, 0.68f);
        RenderSettings.ambientEquatorColor = new Color(0.50f, 0.48f, 0.45f);
        RenderSettings.ambientGroundColor = new Color(0.30f, 0.28f, 0.26f);
        var sunGo = new GameObject("Sun");
        var sun = sunGo.AddComponent<Light>();
        sun.type = LightType.Directional;
        sun.color = new Color(1f, 0.96f, 0.9f);
        sun.intensity = 1.2f;
        sun.shadows = LightShadows.Soft;
        sunGo.transform.rotation = Quaternion.Euler(60f, -30f, 0f);
        RenderSettings.sun = sun;

        // ---- board input: Wi-Fi receiver (logs to the Console), on-screen status, replay for tests without a board
        var boardGo = new GameObject("BlockBoard");
        var receiver = boardGo.AddComponent<BlockBoardReceiver>();
        receiver.useNetwork = true;
        receiver.espAddress = "";
        receiver.logEvents = true;
        receiver.logRawMessages = false;
        var replay = boardGo.AddComponent<BlockBoardReplay>();
        replay.receiver = receiver;
        replay.scenario = AssetDatabase.LoadAssetAtPath<TextAsset>(ScenarioPath);
        replay.loop = true;
        replay.enabled = false;
        var hud = boardGo.AddComponent<BoardStatusHud>();
        hud.receiver = receiver;
        boardGo.AddComponent<BoardDebugWindow>().receiver = receiver;   // L: signal debug window
        var pad = boardGo.AddComponent<DualSenseSupport>();   // PS5 controller extras: log, light bar, rumble
        pad.receiver = receiver;
        pad.hud = hud;

        // ---- board area on the room floor (origin = front-left corner of R1C1 = world origin)
        var areaGo = new GameObject("BoardArea");
        var area = areaGo.AddComponent<BlockBoardArea>();
        area.cellWorldSize = CellSize;
        area.placeOnStart = false;
        area.replaceWithRKey = false;   // the room is fixed; R must not move the area
        area.standingMargin = 0f;
        area.zoneColor = new Color(0f, 0f, 0f, 0f);
        area.areaColor = new Color(1f, 0.55f, 0.15f, 0.7f);
        area.lineWidth = 0.025f;
        area.showGrid = true;
        area.showLabels = true;
        var spawner = areaGo.AddComponent<BlockBoardSpawner>();
        spawner.receiver = receiver;
        spawner.cellSize = CellSize;
        spawner.cubeIfNoPrefab = true;
        area.spawner = spawner;
        areaGo.AddComponent<SpawnedObjectColliders>().spawner = spawner;

        // ---- prompt → AI objects: PromptBar (Enter) sends the prompt, GenerationClient asks genserver.py
        var gen = boardGo.AddComponent<GenerationClient>();
        gen.receiver = receiver;
        gen.spawner = spawner;
        gen.mode = GenerationClient.Mode.layout;
        gen.maxHeight = 2.8f;
        gen.roles = PromptBar.PopupRoles();
        var promptBar = boardGo.AddComponent<PromptBar>();
        promptBar.receiver = receiver;
        promptBar.client = gen;

        // ---- room
        var roomGo = new GameObject("Room");
        var room = roomGo.AddComponent<PopBlocksRoom>();
        room.area = area;
        room.floorMaterial = floorMat;
        room.wallMaterial = wallMat;
        room.ceilingMaterial = ceilMat;
        room.Build();

        // ---- first-person player
        var playerGo = new GameObject("Player");
        playerGo.AddComponent<CharacterController>();
        var camGo = new GameObject("Main Camera");
        camGo.tag = "MainCamera";
        camGo.transform.SetParent(playerGo.transform, false);
        var cam = camGo.AddComponent<Camera>();
        cam.fieldOfView = 60f;                              // vertical; about 90 degrees across on a 16:9 screen
        cam.nearClipPlane = 0.05f;
        cam.farClipPlane = 100f;
        cam.stereoTargetEye = StereoTargetEyeMask.None;     // always the monitor, even if an XR runtime starts
        camGo.AddComponent<AudioListener>();
        var fps = playerGo.AddComponent<FirstPersonController>();
        fps.cameraTransform = camGo.transform;
        fps.ApplyBody();
        playerGo.transform.SetPositionAndRotation(room.EntrancePoint(), Quaternion.Euler(0f, room.EntranceYaw(), 0f));
        room.player = fps;
        promptBar.player = fps;

        EnsureFolder("Assets/Scenes");
        EditorSceneManager.SaveScene(scene, ScenePath);
        Selection.activeGameObject = boardGo;
        Debug.Log("[PopBlocks] FPS scene ready: " + ScenePath + " (cell " + CellSize + " m, room " +
                  room.FloorRectLocal.width.ToString("0.0") + " x " + room.FloorRectLocal.height.ToString("0.0") +
                  " m). Press Play, click the Game view, walk with WASD. Board messages appear in the Console.");
    }

    // ------------------------------------------------------------ assets

    static void EnsureFolder(string path)
    {
        if (AssetDatabase.IsValidFolder(path)) return;
        string parent = Path.GetDirectoryName(path).Replace('\\', '/');
        EnsureFolder(parent);
        AssetDatabase.CreateFolder(parent, Path.GetFileName(path));
    }

    static Texture2D FloorTexture()
    {
        string path = AssetDir + "/FloorTile.asset";
        var tex = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
        if (tex != null) return tex;
        tex = PopBlocksRoom.MakeTileTexture(256);
        AssetDatabase.CreateAsset(tex, path);
        return tex;
    }

    /// <summary>Loads Assets/PopBlocks/FPS/name.mat, or creates it once (later rebuilds keep your edits).</summary>
    static Material MaterialAsset(string name, Color color, Texture2D tex, float smoothness)
    {
        string path = AssetDir + "/" + name + ".mat";
        var m = AssetDatabase.LoadAssetAtPath<Material>(path);
        if (m != null) return m;
        m = new Material(PopBlocksRoom.LitShader());
        m.color = color;
        if (tex != null) m.mainTexture = tex;
        if (m.HasProperty("_Smoothness")) m.SetFloat("_Smoothness", smoothness);
        AssetDatabase.CreateAsset(m, path);
        return m;
    }
}
