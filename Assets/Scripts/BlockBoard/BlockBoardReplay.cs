// BlockBoardReplay.cs
// Plays a scenario file (JSON Lines, the same messages the board sends) into BlockBoardReceiver,
// so the Unity side can be built without the board, Wi-Fi or Python.
//
// How to use
//  1) Put a scenario file in the project, for example
//     Assets/BlockBoardScenarios/scenario1_cozy_book_popup.txt
//  2) Add this component next to BlockBoardReceiver, turn the receiver's "Use Network" off,
//     and drag the scenario file into "Scenario".
//  3) Press Play. Blocks appear and disappear as in the file (BlockPlaced / BlockRemoved / UnknownBlock),
//     and "prompt" lines raise receiver.PromptReceived.
//  Keys (Input System): Space = pause / resume, N = next message now, Backspace = restart.
//
// File format (see docs/SCENARIOS.md)
//  - One JSON object per line. Lines starting with # are comments.
//  - First JSON line: {"type":"scenario", "name":..., "prompt":...}  (header, not sent to the receiver)
//  - Other lines: hello, state, place, remove, unknown (as from the board) and prompt.
//  - "ms" = time since the start of the scenario. "seq" and "ms" are rewritten when sent,
//    so pausing, looping and re-sending never look like duplicates to the receiver.

using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using UnityEngine;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

public class BlockBoardReplay : MonoBehaviour
{
    [Tooltip("Empty = the receiver on this GameObject, then any in the scene")]
    public BlockBoardReceiver receiver;

    [Tooltip("Scenario file (.txt, JSON Lines)")]
    public TextAsset scenario;

    public bool playOnStart = true;

    [Tooltip("1 = real time, 2 = twice as fast")]
    public float speed = 1f;

    public bool loop = false;

    [Tooltip("Re-send the current board state every second, like the real board does")]
    public bool resendState = true;

    public string ScenarioName { get; private set; }
    public string ScenarioPrompt { get; private set; }
    public bool IsPlaying { get; private set; }
    public bool IsPaused { get; private set; }
    public float Progress { get { return total > 0 ? Mathf.Clamp01((float)(clockMs / total)) : 0f; } }

    /// <summary>Raised when the last message of the scenario has been played.</summary>
    public event Action Finished;

    [Serializable]
    class ScenarioHeader
    {
        public string type;
        public string name;
        public string file;
        public string prompt;
    }

    struct Line
    {
        public long ms;
        public string type;
        public string json;
    }

    readonly List<Line> lines = new List<Line>();
    static readonly Regex SeqRe = new Regex("\"seq\":\\s*-?\\d+");
    static readonly Regex MsRe = new Regex("\"ms\":\\s*-?\\d+");
    double clockMs;
    int index;
    long total;
    long seqOut;
    string lastState;
    float nextResend;

    void Start()
    {
        if (receiver == null) receiver = GetComponent<BlockBoardReceiver>();
#if UNITY_2023_1_OR_NEWER
        if (receiver == null) receiver = FindFirstObjectByType<BlockBoardReceiver>();
#else
        if (receiver == null) receiver = FindObjectOfType<BlockBoardReceiver>();
#endif
        if (receiver == null)
        {
            Debug.LogError("[BlockBoardReplay] No BlockBoardReceiver found.");
            return;
        }
        if (receiver.useNetwork)
            Debug.LogWarning("[BlockBoardReplay] The receiver's Use Network is on. Turn it off to replay without a board.");
        Load(scenario);
        if (playOnStart) Play();
    }

    // ------------------------------------------------------------ public API

    /// <summary>Reads a scenario file. Call Play() afterwards.</summary>
    public void Load(TextAsset file)
    {
        scenario = file;
        lines.Clear();
        ScenarioName = "";
        ScenarioPrompt = "";
        IsPlaying = false;
        if (scenario == null)
        {
            Debug.LogWarning("[BlockBoardReplay] No scenario file assigned.");
            return;
        }

        long first = -1;
        foreach (string raw in scenario.text.Split('\n'))
        {
            string s = raw.Trim();
            if (s.Length == 0 || s[0] != '{') continue;   // blank lines and # comments

            BoardMessage m;
            try { m = JsonUtility.FromJson<BoardMessage>(s); }
            catch (Exception) { continue; }
            if (m == null || string.IsNullOrEmpty(m.type)) continue;

            if (m.type == "scenario")
            {
                ScenarioHeader h = JsonUtility.FromJson<ScenarioHeader>(s);
                ScenarioName = h.name ?? "";
                ScenarioPrompt = h.prompt ?? "";
                continue;
            }
            if (first < 0) first = m.ms;
            lines.Add(new Line { ms = m.ms - first, type = m.type, json = s });
        }
        total = lines.Count > 0 ? lines[lines.Count - 1].ms : 0;
        Debug.Log("[BlockBoardReplay] Loaded \"" + ScenarioName + "\": " + lines.Count + " messages, "
                  + (total / 1000f).ToString("0.0") + " s, prompt \"" + ScenarioPrompt + "\"");
    }

    /// <summary>Starts from the beginning.</summary>
    public void Play()
    {
        clockMs = 0;
        index = 0;
        lastState = null;
        IsPaused = false;
        IsPlaying = lines.Count > 0;
    }

    public void Pause() { IsPaused = true; }
    public void Resume() { IsPaused = false; }

    /// <summary>Plays the next message right away.</summary>
    public void Step()
    {
        if (!IsPlaying || index >= lines.Count) return;
        clockMs = lines[index].ms;
        Deliver(lines[index++]);
    }

    // ------------------------------------------------------------ playback

    void Update()
    {
        HandleKeys();
        if (receiver == null) return;

        if (IsPlaying && !IsPaused)
        {
            clockMs += Time.deltaTime * 1000.0 * speed;
            while (index < lines.Count && lines[index].ms <= clockMs) Deliver(lines[index++]);
            if (index >= lines.Count)
            {
                Debug.Log("[BlockBoardReplay] Finished \"" + ScenarioName + "\"");
                IsPlaying = false;
                if (Finished != null) Finished();
                if (loop) Play();
            }
        }

        // Like the real board: keep sending the current state every second, also when idle
        if (resendState && lastState != null && Time.unscaledTime >= nextResend)
        {
            nextResend = Time.unscaledTime + 1f;
            Send(lastState);
        }
    }

    void Deliver(Line line)
    {
        if (line.type == "state") lastState = line.json;
        Send(line.json);
    }

    void Send(string json)
    {
        // Fresh, increasing seq and ms, so the receiver never treats a message as a duplicate
        string j = SeqRe.Replace(json, "\"seq\":" + (seqOut++), 1);
        j = MsRe.Replace(j, "\"ms\":" + (long)(Time.unscaledTime * 1000f), 1);
        receiver.InjectMessage(j);
    }

    void HandleKeys()
    {
#if ENABLE_INPUT_SYSTEM
        var kb = Keyboard.current;
        if (kb == null) return;
        if (kb.spaceKey.wasPressedThisFrame) IsPaused = !IsPaused;
        if (kb.nKey.wasPressedThisFrame) Step();
        if (kb.backspaceKey.wasPressedThisFrame) Play();
#endif
    }
}
