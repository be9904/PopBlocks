// BlockBoardDemoSceneBuilder.cs (Editor only)
// Menu: PopBlocks > Open Offline Demo Scene, PopBlocks > Open Prompt Scene Test
// Builds (or rebuilds) Assets/Scenes/BlockBoardOfflineDemo.unity: a desktop camera looking down at the
// 6 x 4 board area, the receiver with the network off, and BlockBoardReplay playing scenario 1 on loop.
// Other scenarios: drag a file from Assets/BlockBoardScenarios into BlockBoard > Block Board Replay > Scenario.
// Press Play to watch the blocks appear on their cells. No headset, Wi-Fi or board needed.

using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

public static class BlockBoardDemoSceneBuilder
{
    const string ScenePath = "Assets/Scenes/BlockBoardOfflineDemo.unity";
    const string ScenarioPath = "Assets/BlockBoardScenarios/scenario1_cozy_book_popup.txt";

    [MenuItem("PopBlocks/Open Offline Demo Scene")]
    public static void OpenDemoScene()
    {
        if (AssetDatabase.LoadAssetAtPath<SceneAsset>(ScenePath) != null)
        {
            if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
            EditorSceneManager.OpenScene(ScenePath);
            return;
        }
        BuildDemoScene();
    }

    [MenuItem("PopBlocks/Rebuild Offline Demo Scene")]
    public static void BuildDemoScene()
    {
        if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
        var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

        // Board: 4 x 0.6 m wide (X), 6 x 0.6 m deep (Z), origin at the front-left corner of R1C1.
        const float cell = 0.6f;
        Vector3 boardCenter = BoardCoordinates.BoardCenterLocal(6, 4, cell);

        // Camera: behind the R1 edge (the user's side), looking down at the board.
        var camGo = new GameObject("Main Camera");
        camGo.tag = "MainCamera";
        var cam = camGo.AddComponent<Camera>();
        cam.clearFlags = CameraClearFlags.SolidColor;
        cam.backgroundColor = new Color(0.12f, 0.13f, 0.16f);
        cam.fieldOfView = 55f;
        camGo.transform.position = boardCenter + new Vector3(0f, 4.2f, -3.4f);
        camGo.transform.LookAt(boardCenter);

        var lightGo = new GameObject("Directional Light");
        var light = lightGo.AddComponent<Light>();
        light.type = LightType.Directional;
        light.intensity = 1.2f;
        lightGo.transform.rotation = Quaternion.Euler(50f, -30f, 0f);

        // BlockBoard: receiver (network off) + replay
        var boardGo = new GameObject("BlockBoard");
        var receiver = boardGo.AddComponent<BlockBoardReceiver>();
        receiver.useNetwork = false;
        var replay = boardGo.AddComponent<BlockBoardReplay>();
        replay.receiver = receiver;
        replay.scenario = AssetDatabase.LoadAssetAtPath<TextAsset>(ScenarioPath);
        replay.loop = true;
        if (replay.scenario == null) Debug.LogWarning("[PopBlocks] Scenario not found at " + ScenarioPath + "; assign one on BlockBoard > Block Board Replay.");

        // BoardArea: floor area visuals + spawner, kept at the world origin (no headset to place it from)
        var areaGo = new GameObject("BoardArea");
        var area = areaGo.AddComponent<BlockBoardArea>();
        area.cellWorldSize = cell;
        area.placeOnStart = false;
        var spawner = areaGo.AddComponent<BlockBoardSpawner>();
        spawner.receiver = receiver;
        spawner.cellSize = cell;
        area.spawner = spawner;

        System.IO.Directory.CreateDirectory("Assets/Scenes");
        EditorSceneManager.SaveScene(scene, ScenePath);
        Selection.activeGameObject = boardGo;
        Debug.Log("[PopBlocks] Demo scene ready: " + ScenePath + ". Press Play.");
    }

    // ------------------------------------------------------------ prompt scene test

    const string PromptScenePath = "Assets/Scenes/BlockBoardPromptScene.unity";

    [MenuItem("PopBlocks/Open Prompt Scene Test")]
    public static void OpenPromptScene()
    {
        if (AssetDatabase.LoadAssetAtPath<SceneAsset>(PromptScenePath) != null)
        {
            if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
            EditorSceneManager.OpenScene(PromptScenePath);
            return;
        }
        BuildPromptScene();
    }

    /// <summary>
    /// Desktop scene: edit blocks with the mouse, type a prompt, Confirm, and the board becomes a 3D scene
    /// (BoardSceneDirector). BlockBoardReplay is on the BlockBoard object but disabled; enable it to feed a scenario.
    /// </summary>
    [MenuItem("PopBlocks/Rebuild Prompt Scene Test")]
    public static void BuildPromptScene()
    {
        if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
        var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

        const float cell = 0.6f;
        Vector3 boardCenter = BoardCoordinates.BoardCenterLocal(6, 4, cell);

        // Camera behind the R1 edge; it looks a little left of the board so the board sits right of the panel
        var camGo = new GameObject("Main Camera");
        camGo.tag = "MainCamera";
        var cam = camGo.AddComponent<Camera>();
        cam.clearFlags = CameraClearFlags.SolidColor;
        cam.backgroundColor = new Color(0.12f, 0.13f, 0.16f);
        cam.fieldOfView = 50f;
        camGo.transform.position = boardCenter + new Vector3(-0.9f, 3.6f, -3.3f);
        camGo.transform.LookAt(boardCenter + new Vector3(-0.75f, 0f, 0.2f));

        var lightGo = new GameObject("Directional Light");
        var light = lightGo.AddComponent<Light>();
        light.type = LightType.Directional;
        light.intensity = 1.1f;
        light.shadows = LightShadows.Soft;
        lightGo.transform.rotation = Quaternion.Euler(55f, -35f, 0f);

        var boardGo = new GameObject("BlockBoard");
        var receiver = boardGo.AddComponent<BlockBoardReceiver>();
        receiver.useNetwork = false;
        var replay = boardGo.AddComponent<BlockBoardReplay>();
        replay.receiver = receiver;
        replay.scenario = AssetDatabase.LoadAssetAtPath<TextAsset>(ScenarioPath);
        replay.loop = false;
        replay.enabled = false;

        var areaGo = new GameObject("BoardArea");
        var area = areaGo.AddComponent<BlockBoardArea>();
        area.cellWorldSize = cell;
        area.placeOnStart = false;
        area.showLabels = false;
        var spawner = areaGo.AddComponent<BlockBoardSpawner>();
        spawner.receiver = receiver;
        spawner.cellSize = cell;
        spawner.cubeIfNoPrefab = false;   // the director builds the objects
        area.spawner = spawner;

        var sceneGo = new GameObject("PromptScene");
        var director = sceneGo.AddComponent<BoardSceneDirector>();
        director.receiver = receiver;
        director.spawner = spawner;
        director.sceneCamera = cam;
        director.sun = light;
        var editor = sceneGo.AddComponent<BlockBoardMouseEditor>();
        editor.receiver = receiver;
        editor.spawner = spawner;
        editor.director = director;
        editor.cam = cam;

        System.IO.Directory.CreateDirectory("Assets/Scenes");
        EditorSceneManager.SaveScene(scene, PromptScenePath);
        Selection.activeGameObject = sceneGo;
        Debug.Log("[PopBlocks] Prompt scene ready: " + PromptScenePath + ". Press Play, place blocks with the mouse, type a prompt, Confirm.");
    }
}
