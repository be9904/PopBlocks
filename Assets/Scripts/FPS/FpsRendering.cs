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
//     when generated objects arrive, when blocks move and after the room colours change.
//
// FirstPersonController adds this component by itself (autoAddFpsRendering). Every step is logged ([Rendering] ...).

using System.Collections;
using UnityEngine;
using UnityEngine.Rendering;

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

    RenderPipelineAsset previous;
    bool switched;
    float refreshAt = -1f;
    PopBlocksRoom room;
    GenerationClient gen;
    BlockBoardReceiver receiver;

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
        Unhook();
    }

    IEnumerator Start()
    {
        room = FindFirstObjectByType<PopBlocksRoom>();
        receiver = FindFirstObjectByType<BlockBoardReceiver>();
        if (reflectionProbe == null) reflectionProbe = FindFirstObjectByType<ReflectionProbe>();
        if (receiver != null)
        {
            receiver.BlockPlaced += OnBlockChanged;
            receiver.BlockRemoved += OnBlockChanged;
        }
        yield return null;   // the room builds itself in its Start
        yield return null;
        SetUpProbe();
        RefreshSoon(0f);
    }

    void Update()
    {
        if (gen == null) Hook();   // the GenerationClient may be added during Play
        if (refreshAt >= 0f && Time.unscaledTime >= refreshAt)
        {
            refreshAt = -1f;
            if (reflectionProbe != null && reflectionProbe.isActiveAndEnabled) reflectionProbe.RenderProbe();
        }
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
    }

    void OnObjectReady(string id, GameObject template) { RefreshSoon(refreshDelay); }
    void OnBlockChanged(BlockEvent e) { RefreshSoon(refreshDelay); }

    void OnColors(Color? floor, Color? wall)
    {
        // after the room has blended into the new colours
        RefreshSoon((room != null ? room.colorFadeSeconds : 0f) + refreshDelay);
    }
}
