// BlockBoardReceiver.cs
// Receives the messages the block board (ESP32) sends over Wi-Fi (UDP), keeps the state of
// all 24 cells, and raises events. Message format: see docs/PROTOCOL.md.
//
// How to use
//  1) Add this component to an empty GameObject and press Play.
//     (The ESP32 and this PC must be on the same Wi-Fi network.)
//  2) Subscribe to the events from your own scripts:
//       receiver.BlockPlaced  += e => Debug.Log($"{e.id} placed on {e.cell} (row {e.row}, col {e.col})");
//       receiver.BlockRemoved += e => Debug.Log($"{e.id} removed from {e.cell}");
//  3) Current state at any time: receiver.GetBlock(row, col)  ("" = empty, "?" = unknown block)
//
// What this script takes care of
//  - Sends a subscribe request to the ESP32 every 2 seconds, so the ESP32 sends to this PC directly.
//  - UDP packets can be lost or reordered. The board sends a full "state" every second; the
//    receiver compares it with its own grid and raises any events that were missed.
//  - Duplicated or late (old) packets are dropped using the "seq" number. An ESP32 restart is detected.
//  - Also works with the USB cable fallback (python/tools/bridge.py forwards to 127.0.0.1:5005).
//  - Without a board or network: turn off useNetwork and let BlockBoardReplay feed a scenario file
//    through InjectMessage(). Scenario files can also contain "prompt" lines (PromptReceived event).

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using UnityEngine;

/// <summary>One JSON message from the ESP32. Missing fields keep their default values.</summary>
[Serializable]
public class BoardMessage
{
    public string type;      // hello, place, remove, unknown, state
    public int proto;        // hello: protocol version (currently 1)
    public string board;     // hello, state: board name (e.g. "board1")
    public int row = -1;     // place, remove, unknown: 0 = R1 (front, nearest the user)
    public int col = -1;     // place, remove, unknown: 0 = C1 (left)
    public string cell;      // place, remove, unknown: label printed on the board, e.g. "R1C1"
    public string id;        // place, remove: block type, e.g. "R10k"
    public int mv;           // place, unknown: measured voltage in mV
    public int rows;         // hello, state
    public int cols;         // hello, state
    public string[] cells;   // state: rows*cols entries, index = row * cols + col ("" = empty, "?" = unknown)
    public long seq;         // send order number
    public long ms;          // milliseconds since the ESP32 started
    public string text;      // prompt: the prompt text (not sent by the board; from the UI / AI side or a scenario file)
    public string source;    // prompt: where it came from, e.g. "user"
}

/// <summary>Something that happened on one cell.</summary>
public struct BlockEvent
{
    public int row;          // 0 = R1 (front, nearest the user)
    public int col;          // 0 = C1 (left)
    public string cell;      // "R1C1"
    public string id;        // "R10k" etc. Unknown block = "?"
    public int mv;           // measured voltage in mV; -1 if the change was learned from a "state" message

    public override string ToString() { return cell + " " + id; }
}

public class BlockBoardReceiver : MonoBehaviour
{
    [Header("Network")]
    [Tooltip("Port the ESP32 sends data to (firmware DATA_PORT)")]
    public int listenPort = 5005;

    [Tooltip("Port the ESP32 listens on for subscribe requests (firmware CTRL_PORT)")]
    public int espControlPort = 5006;

    [Tooltip("ESP32 IP address (shown on its serial monitor). Leave empty to send subscribe requests to the whole local network")]
    public string espAddress = "";

    [Tooltip("Seconds between subscribe requests")]
    public float subscribeInterval = 2f;

    [Tooltip("No message for this many seconds = disconnected")]
    public float timeoutSeconds = 3f;

    [Tooltip("Off = no UDP at all; messages come only from InjectMessage() (for example BlockBoardReplay)")]
    public bool useNetwork = true;

    [Header("Debug")]
    public bool logEvents = true;
    public bool logRawMessages = false;

    /// <summary>A block was placed. If a block is swapped, BlockRemoved (old) comes first, then BlockPlaced (new).</summary>
    public event Action<BlockEvent> BlockPlaced;
    /// <summary>A block was lifted. id is the block that was removed.</summary>
    public event Action<BlockEvent> BlockRemoved;
    /// <summary>A block with an unlisted voltage was placed (id = "?").</summary>
    public event Action<BlockEvent> UnknownBlock;
    /// <summary>Connection to the board started (true) or was lost (false).</summary>
    public event Action<bool> ConnectionChanged;
    /// <summary>A prompt arrived (for example "cozy warm book popup"). Not sent by the board.</summary>
    public event Action<string> PromptReceived;

    public int Rows { get; private set; }
    public int Cols { get; private set; }
    public string BoardId { get; private set; }
    public bool IsConnected { get; private set; }
    public string LastSender { get; private set; }

    /// <summary>Messages received so far (board, USB bridge or replay), duplicates included. For debug displays.</summary>
    public int MessageCount { get; private set; }
    /// <summary>Time.unscaledTime of the last message received; negative = none yet.</summary>
    public float LastMessageTime { get; private set; } = -1f;
    /// <summary>The last message as received (JSON text).</summary>
    public string LastMessageJson { get; private set; }

    string[,] grid;
    UdpClient client;
    Thread thread;
    volatile bool running;
    readonly ConcurrentQueue<Packet> inbox = new ConcurrentQueue<Packet>();
    readonly List<IPEndPoint> subscribeTargets = new List<IPEndPoint>();
    byte[] subscribePayload;
    float nextSubscribe;
    float lastMessageTime = -1000f;
    long lastSeq = -1;
    long lastMs = -1;
    int staleCount;
    string lastPromptKey = "";

    class Packet
    {
        public string json;
        public string from;
    }

    // ------------------------------------------------------------ public API

    /// <summary>Block id on a cell. "" = empty, "?" = unknown block.</summary>
    public string GetBlock(int row, int col)
    {
        if (grid == null || row < 0 || col < 0 || row >= Rows || col >= Cols) return "";
        return grid[row, col];
    }

    /// <summary>All blocks currently on the board.</summary>
    public List<BlockEvent> GetAllBlocks()
    {
        var list = new List<BlockEvent>();
        for (int r = 0; r < Rows; r++)
            for (int c = 0; c < Cols; c++)
                if (!string.IsNullOrEmpty(grid[r, c]))
                    list.Add(MakeEvent(r, c, grid[r, c], -1));
        return list;
    }

    /// <summary>(row, col) → board label such as "R1C1".</summary>
    public static string CellName(int row, int col)
    {
        return BoardCoordinates.CellLabel(row, col);
    }

    /// <summary>Feed one JSON message as if it came from the board (used by BlockBoardReplay).</summary>
    public void InjectMessage(string json)
    {
        Handle(json, "replay");
    }

    /// <summary>
    /// Change one cell from inside Unity (mouse editing in test scenes); raises the same events as the board.
    /// id "" = empty, "?" = unknown block. With the real board connected, its next "state" overrides this.
    /// </summary>
    public void SetBlockLocal(int row, int col, string id)
    {
        SetCell(row, col, id ?? "", -1);
    }

    /// <summary>
    /// A prompt typed inside Unity (for example PromptBar): raises PromptReceived for every listener
    /// (GenerationClient, BoardSceneDirector ...). Unlike InjectMessage it does not count as a board message.
    /// </summary>
    public void SubmitPrompt(string text, string source = "user")
    {
        if (string.IsNullOrEmpty(text)) return;
        if (logEvents) Debug.Log("[BlockBoard] prompt (" + source + "): " + text);
        Raise(PromptReceived, text);
    }

    /// <summary>Ask the ESP32 to send its full state now.</summary>
    public void RequestSync()
    {
        SendControl("{\"type\":\"sync\"}");
    }

    // ------------------------------------------------------------ Unity

    void Awake()
    {
        Resize(6, 4);
        BoardId = "";
        LastSender = "";
    }

    void OnEnable()
    {
        if (useNetwork) Open();
    }

    void OnDisable()
    {
        Close();
    }

    void Update()
    {
        float now = Time.unscaledTime;
        if (client != null && now >= nextSubscribe)
        {
            nextSubscribe = now + subscribeInterval;
            SendControl(Encoding.UTF8.GetString(subscribePayload));
        }

        Packet p;
        while (inbox.TryDequeue(out p)) Handle(p.json, p.from);

        bool connected = now - lastMessageTime < timeoutSeconds;
        if (connected != IsConnected)
        {
            IsConnected = connected;
            if (logEvents)
                Debug.Log(connected ? "[BlockBoard] Board connected (" + LastSender + ")" : "[BlockBoard] Board disconnected");
            Raise(ConnectionChanged, connected);
        }
    }

    // ------------------------------------------------------------ network

    void Open()
    {
        try
        {
            client = new UdpClient(new IPEndPoint(IPAddress.Any, listenPort));
            client.EnableBroadcast = true;
        }
        catch (Exception e)
        {
            Debug.LogError("[BlockBoard] Cannot open UDP port " + listenPort + ". Is another program (udp_monitor.py, another Unity instance) using it? " + e.Message);
            client = null;
            return;
        }

        // Windows: stop Receive() from throwing after a packet was sent to a closed port (WSAECONNRESET)
        try { client.Client.IOControl(-1744830452, new byte[] { 0 }, null); } catch (Exception) { }

        subscribePayload = Encoding.UTF8.GetBytes("{\"type\":\"subscribe\",\"port\":" + listenPort + "}");
        BuildSubscribeTargets();

        running = true;
        thread = new Thread(ReceiveLoop);
        thread.IsBackground = true;
        thread.Name = "BlockBoardReceiver";
        thread.Start();
        nextSubscribe = 0f;
        if (logEvents) Debug.Log("[BlockBoard] Listening on UDP port " + listenPort);
    }

    void Close()
    {
        running = false;
        if (client != null)
        {
            try { SendControl("{\"type\":\"unsubscribe\",\"port\":" + listenPort + "}"); } catch (Exception) { }
            client.Close();
            client = null;
        }
        if (thread != null)
        {
            thread.Join(300);
            thread = null;
        }
    }

    void ReceiveLoop()
    {
        var from = new IPEndPoint(IPAddress.Any, 0);
        while (running)
        {
            try
            {
                byte[] data = client.Receive(ref from);
                inbox.Enqueue(new Packet { json = Encoding.UTF8.GetString(data), from = from.Address.ToString() });
            }
            catch (SocketException)
            {
                if (!running) break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (NullReferenceException)
            {
                break;
            }
        }
    }

    void SendControl(string json)
    {
        if (client == null) return;
        byte[] data = Encoding.UTF8.GetBytes(json);
        foreach (var ep in subscribeTargets)
        {
            try { client.Send(data, data.Length, ep); } catch (Exception) { }
        }
    }

    void BuildSubscribeTargets()
    {
        subscribeTargets.Clear();
        var added = new HashSet<string>();
        Action<IPAddress> add = a =>
        {
            if (a != null && added.Add(a.ToString())) subscribeTargets.Add(new IPEndPoint(a, espControlPort));
        };

        IPAddress esp;
        if (!string.IsNullOrEmpty(espAddress) && IPAddress.TryParse(espAddress.Trim(), out esp)) add(esp);

        // The broadcast address of every network this PC is on (e.g. 192.168.0.255)
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask == null) continue;
                    byte[] ip = ua.Address.GetAddressBytes();
                    byte[] mask = ua.IPv4Mask.GetAddressBytes();
                    if (mask.Length != 4 || (mask[0] == 0 && mask[1] == 0 && mask[2] == 0 && mask[3] == 0)) continue;
                    var b = new byte[4];
                    for (int i = 0; i < 4; i++) b[i] = (byte)(ip[i] | ~mask[i]);
                    add(new IPAddress(b));
                }
            }
        }
        catch (Exception) { }

        add(IPAddress.Broadcast);   // 255.255.255.255
    }

    // ------------------------------------------------------------ message handling

    void Handle(string json, string from)
    {
        if (logRawMessages) Debug.Log("[BlockBoard] " + from + " " + json);
        MessageCount++;
        LastMessageTime = Time.unscaledTime;
        LastMessageJson = json;

        BoardMessage m;
        try { m = JsonUtility.FromJson<BoardMessage>(json); }
        catch (Exception) { return; }
        if (m == null || string.IsNullOrEmpty(m.type)) return;

        if (m.type == "scenario") return;   // header line of a scenario file
        if (m.type == "prompt")             // prompts are not part of the board's sequence numbers
        {
            string key = m.seq + "|" + m.ms + "|" + m.text;
            if (key == lastPromptKey) return;   // the same prompt delivered twice (two network paths)
            lastPromptKey = key;
            lastMessageTime = Time.unscaledTime;
            if (logEvents) Debug.Log("[BlockBoard] prompt: " + m.text);
            Raise(PromptReceived, m.text ?? "");
            return;
        }

        if (m.type == "hello")
        {
            lastSeq = -1;
            lastMs = -1;
        }
        else if (lastSeq >= 0 && m.seq <= lastSeq)
        {
            // A duplicate or a late, older packet: drop it.
            // But after an ESP32 restart the numbers start again from 0, so accept the message
            // if the board's uptime dropped a lot, or if old-looking numbers arrive 3 times in a row.
            staleCount++;
            bool rebooted = m.ms + 2000 < lastMs || staleCount >= 3;
            if (!rebooted) return;
        }
        staleCount = 0;
        lastSeq = m.seq;
        lastMs = m.ms;
        lastMessageTime = Time.unscaledTime;
        LastSender = from;

        switch (m.type)
        {
            case "hello":
                BoardId = m.board ?? "";
                if (m.rows > 0 && m.cols > 0 && (m.rows != Rows || m.cols != Cols)) Resize(m.rows, m.cols);
                if (logEvents) Debug.Log("[BlockBoard] Hello from board " + BoardId + ", " + Rows + "x" + Cols + " (" + from + ")");
                break;
            case "place":
                SetCell(m.row, m.col, m.id, m.mv);
                break;
            case "remove":
                SetCell(m.row, m.col, "", m.mv);
                break;
            case "unknown":
                SetCell(m.row, m.col, "?", m.mv);
                break;
            case "state":
                ApplyState(m);
                break;
        }
    }

    void ApplyState(BoardMessage m)
    {
        if (m.cells == null) return;
        if (m.rows > 0 && m.cols > 0 && (m.rows != Rows || m.cols != Cols)) Resize(m.rows, m.cols);
        if (!string.IsNullOrEmpty(m.board)) BoardId = m.board;
        int n = Math.Min(m.cells.Length, Rows * Cols);
        for (int i = 0; i < n; i++) SetCell(i / Cols, i % Cols, m.cells[i], -1);
    }

    void SetCell(int row, int col, string id, int mv)
    {
        if (row < 0 || col < 0 || row >= Rows || col >= Cols) return;
        if (id == null) id = "";
        string old = grid[row, col];
        if (old == id) return;
        grid[row, col] = id;

        if (old != "")
        {
            if (logEvents) Debug.Log("[BlockBoard] removed " + CellName(row, col) + " " + old);
            Raise(BlockRemoved, MakeEvent(row, col, old, mv));
        }
        if (id == "?")
        {
            if (logEvents) Debug.Log("[BlockBoard] unknown block on " + CellName(row, col) + (mv >= 0 ? " (" + mv + " mV)" : ""));
            Raise(UnknownBlock, MakeEvent(row, col, id, mv));
        }
        else if (id != "")
        {
            if (logEvents) Debug.Log("[BlockBoard] placed  " + CellName(row, col) + " " + id + (mv >= 0 ? " (" + mv + " mV)" : ""));
            Raise(BlockPlaced, MakeEvent(row, col, id, mv));
        }
    }

    void Resize(int rows, int cols)
    {
        if (grid != null)
            for (int r = 0; r < Rows; r++)
                for (int c = 0; c < Cols; c++)
                    if (!string.IsNullOrEmpty(grid[r, c])) Raise(BlockRemoved, MakeEvent(r, c, grid[r, c], -1));
        Rows = rows;
        Cols = cols;
        grid = new string[rows, cols];
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
                grid[r, c] = "";
    }

    static BlockEvent MakeEvent(int row, int col, string id, int mv)
    {
        return new BlockEvent { row = row, col = col, cell = CellName(row, col), id = id, mv = mv };
    }

    static void Raise<T>(Action<T> handler, T arg)
    {
        if (handler == null) return;
        try { handler(arg); }
        catch (Exception e) { Debug.LogException(e); }
    }
}
