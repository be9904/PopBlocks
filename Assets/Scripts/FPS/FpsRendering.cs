// FpsRendering.cs
// Rendering setup for the desktop FPS scene (PopBlocks_FPS), applied when Play starts:
//
//  1) Render pipeline: the editor's quality level (Low) uses "Standalone Performant Preset", the light Quest (MR)
//     settings: no extra lights (spot lights do nothing), no HDR, no SSAO, shadows only 2.5 m far. This scene switches
//     to Pipeline (empty = Project Settings > Graphics > Default Render Pipeline, i.e. "PopBlocks Settings") for as long
//     as it runs, and puts the old one back when it ends, so the MR scene and the Quest build keep their settings.
//  2) Rendering Debugger: URP opens its debug window on Left Ctrl + Backspace (and L3 + R3 on a gamepad, which a
//     DualSense player presses by accident). Turned off here.
//  3) Reflection probe: a Realtime probe set to "Via scripting" is never drawn by itself (its reflections stay black,
//     which makes shiny floors and objects dark). This fits the probe to the room and draws it when Play starts,
//     when generated objects arrive, when blocks move (and again when a moved object has settled) and after the room
//     colours change.
//  4) Ambient occlusion (SSAO): soft contact shadows from the renderer's SSAO feature. Its noise was the grainy pattern
//     where objects meet the floor; the renderer now uses 12 samples (smoother). Ambient Occlusion off = no SSAO in
//     this scene. In debug mode (L) the O key turns it on and off to compare. The renderer asset is put back to how it
//     was when the scene ends.
//  5) Lighting: the scene's lights are Light Scale times brighter and the ambient light Ambient Scale times brighter
//     while the scene plays (the scene keeps its own values; Play mode changes are undone when it ends). In debug mode
//     (L) the I key switches between these and the scene's own values to compare.
//
// FirstPersonController adds this component by itself (autoAddFpsRendering). Every step is logged ([Rendering] ...).

using System.Collections;
using System.Reflection;
using UnityEngine;
using UnityEngine.Rendering;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

[DefaultExecutionOrder(-1000)]
public class FpsRendering : MonoBehaviour
{
    [Tooltip("Render pipeline for this scene. Empty = Project Settings > Graphics > Default Render Pipeline")]
    public RenderPipelineAsset pipeline;
    [Tooltip("Switch to Pipeline while this scene plays (and back afterwards)")]
    public bool switchPipeline = true;
    [Tooltip("Turn off URP's Rendering Debugger window (Left Ctrl + Backspace, or L3 + R3 on a gamepad)")]
    public bool disableRenderingDebugger = true;

    [Header("Reflection probe")]
    [Tooltip("Empty = the first ReflectionProbe in the scene")]
    public ReflectionProbe reflectionProbe;
    [Tooltip("Move and size the probe box to the room (needed for correct box-projected reflections)")]
    public bool fitProbeToRoom = true;
    [Tooltip("Height of the probe's capture point above the floor (m)")]
    public float probeHeight = 1.5f;
    [Tooltip("Wait this long after a change before drawing the probe again (s)")]
    public float refreshDelay = 0.6f;

    [Header("Ambient occlusion (SSAO)")]
    [Tooltip("Use the renderer's Screen Space Ambient Occlusion in this scene (soft contact shadows; a little grainy " +
             "where objects meet the floor)")]
    public bool ambientOcclusion = true;
    [Tooltip("In debug mode (L), the O key turns SSAO on and off")]
    public bool ssaoKey = true;

    [Header("Lighting")]
    [Tooltip("The scene's lights (sun, spot lights ...) are this many times brighter while the scene plays")]
    [Range(0.5f, 3f)] public float lightScale = 1.6f;
    [Tooltip("The ambient light (Lighting > Environment colours or intensity) is this many times brighter")]
    [Range(0.5f, 3f)] public float ambientScale = 1.3f;
    [Tooltip("In debug mode (L), the I key switches between these and the scene's own light values")]
    public bool lightKey = true;

    RenderPipelineAsset previous;
    bool switched;
    float refreshAt = -1f;
    PopBlocksRoom room;
    GenerationClient gen;
    BlockBoardReceiver receiver;
    BlockBoardSpawner spawner;
    object ssao;              // the renderer's ScreenSpaceAmbientOcclusion feature (found by reflection)
    bool ssaoWasActive, ssaoChanged;
    readonly System.Collections.Generic.Dictionary<Light, float> lightBase = new System.Collections.Generic.Dictionary<Light, float>();
    Color ambientSky, ambientEquator, ambientGround;
    float ambientIntensity;
    bool lightsScaled, lightsSaved;

    void Awake()
    {
        if (disableRenderingDebugger)
        {
            DebugManager.instance.enableRuntimeUI = false;
            Debug.Log("[Rendering] Rendering Debugger window (Left Ctrl + Backspace, L3 + R3) turned off");
        }
        if (switchPipeline)
        {
            RenderPipelineAsset target = pipeline != null ? pipeline : GraphicsSettings.defaultRenderPipeline;
            previous = QualitySettings.renderPipeline;
            if (target != null && target != previous)
            {
                QualitySettings.renderPipeline = target;
                switched = true;
                Debug.Log("[Rendering] render pipeline: " + target.name + " (quality level '" +
                          QualitySettings.names[QualitySettings.GetQualityLevel()] + "' uses " +
                          (previous != null ? previous.name : "none") + "; put back when the scene ends)");
            }
            else if (target != null) Debug.Log("[Rendering] render pipeline: " + target.name);
        }
    }

    void OnDestroy()
    {
        if (switched)
        {
            QualitySettings.renderPipeline = previous;   // the MR scene and the Quest build keep their own settings
            switched = false;
        }
        if (ssao != null && ssaoChanged) SetFeatureActive(ssao, ssaoWasActive);   // the asset keeps its own setting
        if (lightsScaled) ScaleLights(false);
        Unhook();
    }

    IEnumerator Start()
    {
        room = FindFirstObjectByType<PopBlocksRoom>();
        receiver = FindFirstObjectByType<BlockBoardReceiver>();
        spawner = FindFirstObjectByType<BlockBoardSpawner>();
        if (reflectionProbe == null) reflectionProbe = FindFirstObjectByType<ReflectionProbe>();
        if (receiver != null)
        {
            receiver.BlockPlaced += OnBlockChanged;
            receiver.BlockRemoved += OnBlockChanged;
        }
        if (spawner != null) spawner.ObjectSettled += OnSettled;
        SetUpSsao();
        yield return null;   // the room builds itself in its Start
        yield return null;
        SaveLights();
        ScaleLights(true);
        SetUpProbe();
        RefreshSoon(0f);
    }

    void Update()
    {
#if ENABLE_INPUT_SYSTEM
        Keyboard k = Keyboard.current;
        if (ssaoKey && ssao != null && DebugMode.On && !PromptBar.IsTyping && k != null && k.oKey.wasPressedThisFrame)
        {
            ambientOcclusion = !ambientOcclusion;
            ApplySsao();
        }
        if (lightKey && lightsSaved && DebugMode.On && !PromptBar.IsTyping && k != null && k.iKey.wasPressedThisFrame)
        {
            ScaleLights(!lightsScaled);
            RefreshSoon(0f);
        }
#endif
        if (gen == null) Hook();   // the GenerationClient may be added during Play
        if (refreshAt >= 0f && Time.unscaledTime >= refreshAt)
        {
            refreshAt = -1f;
            if (reflectionProbe != null && reflectionProbe.isActiveAndEnabled) reflectionProbe.RenderProbe();
        }
    }

    // the scene's own light values, before scaling (lights added later, e.g. generated objects', are not touched)
    void SaveLights()
    {
        lightBase.Clear();
        foreach (Light l in FindObjectsByType<Light>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            if (l != null) lightBase[l] = l.intensity;
        ambientSky = RenderSettings.ambientSkyColor;
        ambientEquator = RenderSettings.ambientEquatorColor;
        ambientGround = RenderSettings.ambientGroundColor;
        ambientIntensity = RenderSettings.ambientIntensity;
        lightsSaved = true;
    }

    // on: the scene's lights x lightScale, ambient x ambientScale; off: the scene's own values
    void ScaleLights(bool on)
    {
        if (!lightsSaved) return;
        float k = on ? lightScale : 1f, a = on ? ambientScale : 1f;
        int n = 0;
        foreach (var kv in lightBase)
            if (kv.Key != null) { kv.Key.intensity = kv.Value * k; n++; }
        if (RenderSettings.ambientMode == AmbientMode.Skybox) RenderSettings.ambientIntensity = ambientIntensity * a;
        else
        {
            RenderSettings.ambientSkyColor = ambientSky * a;
            RenderSettings.ambientEquatorColor = ambientEquator * a;
            RenderSettings.ambientGroundColor = ambientGround * a;
        }
        lightsScaled = on;
        Debug.Log(on ? "[Rendering] lights x" + lightScale.ToString("0.##") + " (" + n + " lights), ambient x" +
                       ambientScale.ToString("0.##") + " (" + RenderSettings.ambientMode + ")"
                     : "[Rendering] lights and ambient: the scene's own values");
    }

    void SetUpProbe()
    {
        if (reflectionProbe == null)
        {
            Debug.LogWarning("[Rendering] no Reflection Probe in the scene (shiny surfaces reflect only the sky)");
            return;
        }
        reflectionProbe.mode = ReflectionProbeMode.Realtime;
        reflectionProbe.refreshMode = ReflectionProbeRefreshMode.ViaScripting;
        reflectionProbe.timeSlicingMode = ReflectionProbeTimeSlicingMode.NoTimeSlicing;
        reflectionProbe.boxProjection = true;
        if (fitProbeToRoom && room != null)
        {
            Bounds b = room.RoomBoundsWorld();
            reflectionProbe.transform.position = new Vector3(b.center.x, b.min.y + probeHeight, b.center.z);
            reflectionProbe.center = b.center - reflectionProbe.transform.position;   // box offset
            reflectionProbe.size = b.size;
            Debug.Log("[Rendering] reflection probe fitted to the room: " + b.size.x.ToString("0.0") + " x " +
                      b.size.y.ToString("0.0") + " x " + b.size.z.ToString("0.0") + " m");
        }
    }

    /// <summary>Draws the reflection probe again after 'delay' seconds (later calls move it back).</summary>
    public void RefreshSoon(float delay)
    {
        refreshAt = Time.unscaledTime + Mathf.Max(0f, delay);
    }

    void Hook()
    {
        gen = FindFirstObjectByType<GenerationClient>();
        if (gen == null) return;
        gen.ObjectReady += OnObjectReady;
        gen.SceneColorsChanged += OnColors;
    }

    void Unhook()
    {
        if (gen != null)
        {
            gen.ObjectReady -= OnObjectReady;
            gen.SceneColorsChanged -= OnColors;
        }
        if (receiver != null)
        {
            receiver.BlockPlaced -= OnBlockChanged;
            receiver.BlockRemoved -= OnBlockChanged;
        }
        if (spawner != null) spawner.ObjectSettled -= OnSettled;
    }

    void OnSettled(int row, int col, GameObject go) { RefreshSoon(0.1f); }

    // ------------------------------------------------------------ SSAO (URP renderer feature, through reflection so
    // this script needs no compile-time reference to URP's types)

    void SetUpSsao()
    {
        ssao = FindRendererFeature("ScreenSpaceAmbientOcclusion");
        if (ssao == null)
        {
            Debug.Log("[Rendering] no SSAO feature on the active renderer");
            return;
        }
        ssaoWasActive = FeatureActive(ssao);
        ApplySsao();
    }

    void ApplySsao()
    {
        if (ssao == null) return;
        if (FeatureActive(ssao) != ambientOcclusion)
        {
            SetFeatureActive(ssao, ambientOcclusion);
            ssaoChanged = true;
        }
        Debug.Log("[Rendering] SSAO " + (ambientOcclusion ? "on" : "off") + (ssaoKey ? " (O in debug mode switches it)" : ""));
    }

    static object FindRendererFeature(string typeName)
    {
        RenderPipelineAsset asset = GraphicsSettings.currentRenderPipeline;
        if (asset == null) return null;
        try
        {
            PropertyInfo rp = asset.GetType().GetProperty("scriptableRenderer", BindingFlags.Public | BindingFlags.Instance);
            object renderer = rp != null ? rp.GetValue(asset, null) : null;
            for (System.Type t = renderer != null ? renderer.GetType() : null; t != null; t = t.BaseType)
            {
                PropertyInfo fp = t.GetProperty("rendererFeatures",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                if (fp == null) continue;
                var list = fp.GetValue(renderer, null) as IList;
                if (list == null) return null;
                foreach (object f in list)
                    if (f != null && f.GetType().Name == typeName) return f;
                return null;
            }
        }
        catch (System.Exception e) { Debug.LogWarning("[Rendering] could not look up renderer features: " + e.Message); }
        return null;
    }

    static bool FeatureActive(object feature)
    {
        PropertyInfo p = feature.GetType().GetProperty("isActive", BindingFlags.Public | BindingFlags.Instance);
        return p == null || (bool)p.GetValue(feature, null);
    }

    static void SetFeatureActive(object feature, bool on)
    {
        MethodInfo m = feature.GetType().GetMethod("SetActive", BindingFlags.Public | BindingFlags.Instance, null,
                                                   new[] { typeof(bool) }, null);
        if (m != null) m.Invoke(feature, new object[] { on });
    }

    void OnObjectReady(string id, GameObject template) { RefreshSoon(refreshDelay); }
    void OnBlockChanged(BlockEvent e) { RefreshSoon(refreshDelay); }

    void OnColors(Color? floor, Color? wall)
    {
        // after the room has blended into the new colours
        RefreshSoon((room != null ? room.colorFadeSeconds : 0f) + refreshDelay);
    }
}
