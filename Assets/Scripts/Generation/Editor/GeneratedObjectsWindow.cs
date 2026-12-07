// GeneratedObjectsWindow.cs (Editor only)
// Menu: PopBlocks > Generated Objects...
//
// Turns a generated set in Assets/Generated/<name>/ (made by python/genserver/generate_to_unity.py:
// manifest.json + one .glb per block type) into prefabs and plugs them into a BlockBoardSpawner,
// so every cell with that block id shows the realistic object, in Play mode and in builds.
//
// For each object: the .glb (imported by glTFast) is turned by Yaw (glTF models face +Z, the board's
// front is -Z), scaled to its real height (height_m from Claude) but never wider than the cell,
// centred on the cell and put on the floor, then saved as Assets/Generated/<name>/Prefabs/<id>.prefab.
// Needs the glTFast package (com.unity.cloud.gltfast) so that .glb files import as models.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

public class GeneratedObjectsWindow : EditorWindow
{
    [Serializable]
    class Manifest
    {
        public string prompt, title, mode, job_id, created, concept_image, scene_description;
        public float cell_size, max_height;
        public ManifestObject[] objects;
    }

    [Serializable]
    class ManifestObject
    {
        public string id, role, label, glb, image, prompt, image_prompt;
        public float height_m;
    }

    const string Root = "Assets/Generated";

    // R6k8 / R15k replaced R1k / R2k2 on the real board; scenario files still use the old ids.
    static readonly Dictionary<string, string> Alias = new Dictionary<string, string>
    {
        { "R1k", "R6k8" }, { "R6k8", "R1k" }, { "R2k2", "R15k" }, { "R15k", "R2k2" },
    };

    string[] sets = new string[0];
    int setIndex;
    BlockBoardSpawner spawner;
    float yaw = 180f;
    float fill = 0.9f;
    bool useHeights = true;
    bool addAliases = true;
    Vector2 scroll;
    string report = "";

    [MenuItem("PopBlocks/Generated Objects...")]
    static void Open()
    {
        GetWindow<GeneratedObjectsWindow>("Generated Objects");
    }

    void OnEnable()
    {
        Refresh();
    }

    void Refresh()
    {
        if (Directory.Exists(Root))
        {
            sets = Directory.GetDirectories(Root)
                .Where(d => File.Exists(Path.Combine(d, "manifest.json")))
                .OrderByDescending(d => File.GetLastWriteTimeUtc(Path.Combine(d, "manifest.json")))
                .Select(d => d.Replace('\\', '/'))
                .ToArray();
        }
        else sets = new string[0];
        setIndex = Mathf.Clamp(setIndex, 0, Math.Max(0, sets.Length - 1));
        if (spawner == null) spawner = FindSpawner();
    }

    static BlockBoardSpawner FindSpawner()
    {
#if UNITY_2023_1_OR_NEWER
        return FindFirstObjectByType<BlockBoardSpawner>();
#else
        return FindObjectOfType<BlockBoardSpawner>();
#endif
    }

    void OnGUI()
    {
        EditorGUILayout.LabelField("Generated object sets (" + Root + ")", EditorStyles.boldLabel);
        if (!GlbObjectLoader.IsAvailable)
            EditorGUILayout.HelpBox("glTFast is not installed, so .glb files are not imported.\n" +
                                    "Window > Package Manager > + > Add package by name > com.unity.cloud.gltfast", MessageType.Warning);
        if (sets.Length == 0)
        {
            EditorGUILayout.HelpBox("No sets yet. Run python/genserver/generate_to_unity.py, then press Refresh.", MessageType.Info);
            if (GUILayout.Button("Refresh")) Refresh();
            return;
        }

        setIndex = EditorGUILayout.Popup("Set", setIndex, sets.Select(Path.GetFileName).ToArray());
        string set = sets[setIndex];
        Manifest man = ReadManifest(set);
        if (man != null)
        {
            EditorGUILayout.LabelField("Prompt", man.prompt);
            EditorGUILayout.LabelField("Objects", man.objects != null ? man.objects.Length.ToString() : "0");
            if (!string.IsNullOrEmpty(man.concept_image))
            {
                var tex = AssetDatabase.LoadAssetAtPath<Texture2D>(set + "/" + man.concept_image);
                if (tex != null) GUILayout.Label(tex, GUILayout.MaxHeight(180), GUILayout.MaxWidth(320));
            }
        }

        EditorGUILayout.Space();
        spawner = (BlockBoardSpawner)EditorGUILayout.ObjectField("Spawner", spawner, typeof(BlockBoardSpawner), true);
        yaw = EditorGUILayout.FloatField(new GUIContent("Yaw (degrees)",
            "glTF models face +Z. 180 turns them toward the person at row R1. Change it if objects face away"), yaw);
        fill = EditorGUILayout.Slider(new GUIContent("Footprint fill", "Share of the cell an object may cover"), fill, 0.3f, 1f);
        useHeights = EditorGUILayout.Toggle(new GUIContent("Use real heights",
            "Scale to the height Claude planned (height_m). Off: as tall as the cell and Max Height allow"), useHeights);
        addAliases = EditorGUILayout.Toggle(new GUIContent("Old/new id aliases", "Also map R1k <-> R6k8 and R2k2 <-> R15k"), addAliases);

        using (new EditorGUILayout.HorizontalScope())
        {
            if (GUILayout.Button("Refresh")) Refresh();
            GUI.enabled = spawner != null && man != null;
            if (GUILayout.Button("Make prefabs + apply to spawner")) report = Apply(set, man);
            GUI.enabled = true;
        }
        if (spawner == null) EditorGUILayout.HelpBox("Open a scene with a BlockBoardSpawner (e.g. PopBlocks > Open Offline Demo Scene).", MessageType.Info);

        scroll = EditorGUILayout.BeginScrollView(scroll);
        EditorGUILayout.HelpBox(string.IsNullOrEmpty(report) ? "Ready." : report, MessageType.None);
        EditorGUILayout.EndScrollView();
    }

    static Manifest ReadManifest(string set)
    {
        try { return JsonUtility.FromJson<Manifest>(File.ReadAllText(Path.Combine(set, "manifest.json"))); }
        catch (Exception e) { Debug.LogWarning("[Generated] cannot read manifest in " + set + ": " + e.Message); return null; }
    }

    float CellSize()
    {
        var area = spawner.GetComponent<BlockBoardArea>();
        if (area != null && area.cellWorldSize > 0f) return area.cellWorldSize;
        return spawner.cellSize > 0f ? spawner.cellSize : 0.6f;
    }

    string Apply(string set, Manifest man)
    {
        if (man.objects == null || man.objects.Length == 0) return "The manifest lists no objects.";
        AssetDatabase.Refresh();
        string prefabDir = set + "/Prefabs";
        if (!AssetDatabase.IsValidFolder(prefabDir)) AssetDatabase.CreateFolder(set, "Prefabs");

        float cell = CellSize();
        float maxH = man.max_height > 0f ? man.max_height : 2.4f;
        var lines = new List<string>();
        var made = new Dictionary<string, GameObject>();
        Undo.RecordObject(spawner, "Apply generated objects");

        foreach (var o in man.objects)
        {
            string glbPath = set + "/" + o.glb;
            var model = AssetDatabase.LoadAssetAtPath<GameObject>(glbPath);
            if (model == null)
            {
                lines.Add(o.id + ": " + o.glb + " is not imported as a model (glTFast installed?)");
                continue;
            }
            var root = new GameObject(o.id + " " + o.label);
            var inst = PrefabUtility.InstantiatePrefab(model) as GameObject;
            if (inst == null) inst = Instantiate(model);
            inst.transform.SetParent(root.transform, false);
            inst.transform.localPosition = Vector3.zero;
            inst.transform.localRotation = Quaternion.Euler(0f, yaw, 0f);
            inst.transform.localScale = Vector3.one;

            Bounds b;
            if (!RendererBounds(root, out b))
            {
                lines.Add(o.id + ": the model has no visible mesh");
                DestroyImmediate(root);
                continue;
            }
            float scale;
            Vector3 offset;
            GlbObjectLoader.ComputeFitToHeight(b, cell, useHeights ? o.height_m : 0f, maxH, fill, out scale, out offset);
            inst.transform.localScale = Vector3.one * scale;
            inst.transform.localPosition = offset;

            string prefabPath = prefabDir + "/" + SafeName(o.id) + ".prefab";
            var prefab = PrefabUtility.SaveAsPrefabAsset(root, prefabPath);
            DestroyImmediate(root);
            if (prefab == null)
            {
                lines.Add(o.id + ": could not save " + prefabPath);
                continue;
            }
            made[o.id] = prefab;
            Vector3 size = b.size * scale;
            lines.Add(string.Format("{0}: {1}  ({2:0.00} x {3:0.00} x {4:0.00} m)", o.id, o.label, size.x, size.y, size.z));
        }

        foreach (var kv in made) SetPrefab(kv.Key, kv.Value);
        if (addAliases)
        {
            foreach (var kv in made)
            {
                string other;
                if (Alias.TryGetValue(kv.Key, out other) && !made.ContainsKey(other))
                {
                    SetPrefab(other, kv.Value);
                    lines.Add(other + ": same object as " + kv.Key + " (alias)");
                }
            }
        }
        EditorUtility.SetDirty(spawner);
        EditorSceneManager.MarkSceneDirty(spawner.gameObject.scene);
        AssetDatabase.SaveAssets();
        string head = made.Count + " prefab(s) in " + prefabDir + " are now on " + spawner.name +
                      " (cell " + cell.ToString("0.00") + " m). Save the scene, then press Play.";
        Debug.Log("[Generated] " + head + "\n" + string.Join("\n", lines.ToArray()));
        return head + "\n\n" + string.Join("\n", lines.ToArray());
    }

    void SetPrefab(string id, GameObject prefab)
    {
        foreach (var p in spawner.prefabs)
        {
            if (p != null && p.id == id) { p.prefab = prefab; return; }
        }
        spawner.prefabs.Add(new BlockBoardSpawner.BlockPrefab { id = id, prefab = prefab });
    }

    static bool RendererBounds(GameObject root, out Bounds b)
    {
        b = new Bounds();
        bool any = false;
        foreach (var r in root.GetComponentsInChildren<Renderer>(true))
        {
            if (!any) { b = r.bounds; any = true; }
            else b.Encapsulate(r.bounds);
        }
        return any;
    }

    static string SafeName(string s)
    {
        foreach (char c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
        return s;
    }
}
