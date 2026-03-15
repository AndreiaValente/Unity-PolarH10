#if UNITY_EDITOR
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Unity EditorWindow that streams HR, ECG, and ACC data from a Polar H10 chest strap
/// via BLE4Unity.dll. Records to CSV files and displays real-time graphs.
///
/// State machine:
///   Idle → Scanning → DeviceList → Connecting → Connected
///                                                 ├── Recording (writing CSVs, showing graphs)
///                                                 └── Paused (data drained silently, display zeroed)
/// </summary>
public class PolarStreamWindow : EditorWindow
{
    // ── States ─────────────────────────────────────────────────────────

    private enum State { Idle, Scanning, DeviceList, Connecting, Connected, Error }
    private State _state = State.Idle;
    private string _errorMsg = "";
    private bool _isRecording = false;
    private volatile bool _connectionReady = false; // true only after worker signals success
    private double _connectionReadyTime = 0;        // when _connectionReady was set
    private const double DISCONNECT_GRACE_SEC = 5.0; // ignore disconnect events this long after connect

    // ── Device ─────────────────────────────────────────────────────────

    private struct PolarDevice { public string Id; public string Name; }
    private List<PolarDevice> _devices = new List<PolarDevice>();
    private int _selectedDeviceIdx = -1;
    private string _connectedDeviceName = "";
    private string _connectedDeviceId = "";

    // ── File output (defaults to PolarData/ at project root, outside Assets/) ──

    private string _outputDirRelative = "Assets/PolarData";
    private string _filePrefix = "polar_session";
    private static string ProjectRoot => Directory.GetParent(Application.dataPath).FullName;
    private string OutputDirAbsolute => Path.Combine(ProjectRoot, _outputDirRelative);

    // ── Threads ────────────────────────────────────────────────────────

    private Thread _workerThread;
    private CancellationTokenSource _cts;

    // ── Queues ─────────────────────────────────────────────────────────

    private readonly ConcurrentQueue<PolarDecoder.HeartRatePacket> _hrQueue = new ConcurrentQueue<PolarDecoder.HeartRatePacket>();
    private readonly ConcurrentQueue<PolarDecoder.EcgPacket> _ecgQueue = new ConcurrentQueue<PolarDecoder.EcgPacket>();
    private readonly ConcurrentQueue<PolarDecoder.AccPacket> _accQueue = new ConcurrentQueue<PolarDecoder.AccPacket>();
    private readonly ConcurrentQueue<string> _logQueue = new ConcurrentQueue<string>();
    private readonly ConcurrentQueue<List<PolarDevice>> _scanResults = new ConcurrentQueue<List<PolarDevice>>();
    private readonly ConcurrentQueue<bool> _connectResults = new ConcurrentQueue<bool>();
    private readonly ConcurrentQueue<string> _disconnectEvents = new ConcurrentQueue<string>();

    // ── Display buffers ────────────────────────────────────────────────

    private const int HR_BUF = 300, ECG_BUF = 1300, ACC_BUF = 2000, RR_BUF = 200;
    private readonly List<float> _hrValues = new List<float>();
    private readonly List<float> _ecgValues = new List<float>();
    private readonly List<float> _accX = new List<float>(), _accY = new List<float>(), _accZ = new List<float>();
    private int _lastHR; private double _lastRMSSD;
    private readonly List<int> _allRR = new List<int>();

    // ── CSV ────────────────────────────────────────────────────────────

    private StreamWriter _hrWriter, _ecgWriter, _accWriter;
    private int _ecgSampleCounter, _accSampleCounter;

    // ── UI ──────────────────────────────────────────────────────────────

    private Vector2 _scrollPos;
    private bool _showGraphs = true;
    private bool _autoStartOnPlay, _autoStopOnExit;
    private Texture2D _logoTex;
    private int _scanAttempt; private const int MAX_SCAN = 3;
    private double _streamStartTime, _recordStartTime;
    private string _sessionTimestamp;

    // ── Log ─────────────────────────────────────────────────────────────

    private readonly List<string> _logHistory = new List<string>();
    private const int LOG_MAX = 50;
    private Vector2 _logScroll;

    // ── Colors ──────────────────────────────────────────────────────────

    static readonly Color C_HR = new Color(1f, .35f, .35f), C_HRV = new Color(.35f, .7f, 1f);
    static readonly Color C_ECG = new Color(.3f, 1f, .5f);
    static readonly Color C_AX = new Color(1f, .4f, .4f), C_AY = new Color(.4f, 1f, .4f), C_AZ = new Color(.4f, .6f, 1f);
    static readonly Color C_BG = new Color(.14f, .14f, .14f), C_STOP = new Color(.85f, .25f, .25f);

    // ── Disconnect callback (must be static to prevent GC) ─────────────

    private static BLE4Unity.DeviceDisconnectedCallback _disconnectCb;
    private static ConcurrentQueue<string> _staticDisconnectQueue;

    // ════════════════════════════════════════════════════════════════════
    // Lifecycle
    // ════════════════════════════════════════════════════════════════════

    [MenuItem("Tools/Polar H10 Stream")]
    public static void ShowWindow()
    {
        var w = GetWindow<PolarStreamWindow>("Polar H10");
        w.minSize = new Vector2(540, 650);
    }

    void OnEnable()
    {
        EditorApplication.update += Tick;
        EditorApplication.playModeStateChanged += OnPlayMode;
        _logoTex = AssetDatabase.LoadAssetAtPath<Texture2D>("Assets/Unity-Polar10/polar_logo.png");

        // Register disconnect callback — shared via static queue so the
        // WinRT background thread can safely enqueue without touching Unity APIs.
        _staticDisconnectQueue = _disconnectEvents;
        if (_disconnectCb == null)
        {
            _disconnectCb = OnDeviceDisconnectedNative;
            BLE4Unity.RegisterDisconnectedCallback(_disconnectCb);
        }
    }

    void OnDisable()
    {
        EditorApplication.update -= Tick;
        EditorApplication.playModeStateChanged -= OnPlayMode;
        FullDisconnect();
    }

    void OnDestroy() => FullDisconnect();

    /// <summary>
    /// Native callback from BLE4Unity.dll — fires on a WinRT thread.
    /// Only enqueues the device ID; the main thread handles state changes.
    /// </summary>
    [AOT.MonoPInvokeCallback(typeof(BLE4Unity.DeviceDisconnectedCallback))]
    private static void OnDeviceDisconnectedNative(string deviceId)
    {
        _staticDisconnectQueue?.Enqueue(deviceId ?? "");
    }

    void OnPlayMode(PlayModeStateChange c)
    {
        if (c == PlayModeStateChange.EnteredPlayMode && _autoStartOnPlay
            && _state == State.Connected && !_isRecording)
        {
            StartRecording();
        }
        else if (c == PlayModeStateChange.ExitingPlayMode && _autoStopOnExit
                 && _state == State.Connected && _isRecording)
        {
            StopRecording();
        }
    }

    // ════════════════════════════════════════════════════════════════════
    // Main thread tick
    // ════════════════════════════════════════════════════════════════════

    void Tick()
    {
        // Unexpected disconnect events from the DLL callback.
        // WinRT fires ConnectionStatusChanged during connection setup AND sometimes
        // transiently right after streams start. We suppress events until:
        //   1. The worker thread has signalled success (_connectionReady), AND
        //   2. A grace period has elapsed (GattSession needs time to stabilize), AND
        //   3. The DLL confirms the device is actually gone (IsConnected == false).
        while (_disconnectEvents.TryDequeue(out string dcId))
        {
            if (!_connectionReady)
                continue; // still setting up — ignore

            double elapsed = EditorApplication.timeSinceStartup - _connectionReadyTime;
            if (elapsed < DISCONNECT_GRACE_SEC)
                continue; // transient blip right after connection — ignore

            if (_state == State.Connected && !string.IsNullOrEmpty(_connectedDeviceId)
                && dcId.Equals(_connectedDeviceId, StringComparison.OrdinalIgnoreCase))
            {
                // Double-check with the DLL — the event may be stale
                bool stillConnected = false;
                try { stillConnected = BLE4Unity.IsConnected(_connectedDeviceId); } catch { }

                if (stillConnected)
                    continue; // false alarm, device is still there

                Log("Unexpected disconnect detected.");
                _connectionReady = false;
                CloseCSV();
                _isRecording = false;
                CancelWorker();
                _state = State.Error;
                _errorMsg = "Device disconnected unexpectedly. Check strap placement and battery.";
                Repaint();
            }
        }

        // Scan results
        while (_scanResults.TryDequeue(out var devs))
        {
            if (devs.Count > 0) { _devices = devs; _state = State.DeviceList; _scanAttempt = 0; }
            else if (_scanAttempt < MAX_SCAN) { Log($"Scan {_scanAttempt}/{MAX_SCAN}: retrying..."); BeginScan(); }
            else { _state = State.Error; _errorMsg = "No Polar devices found after 3 attempts."; _scanAttempt = 0; }
            Repaint();
        }

        // Connect results
        while (_connectResults.TryDequeue(out bool ok))
        {
            if (ok)
            {
                _state = State.Connected;
                _isRecording = true;
                _recordStartTime = EditorApplication.timeSinceStartup;
                _connectionReady = true; // now accept disconnect events
                _connectionReadyTime = EditorApplication.timeSinceStartup;
                OpenCSV();
            }
            else
            {
                _state = State.Error;
                _errorMsg = "Connection failed. Check the Activity Log for details.";
            }
            Repaint();
        }

        // Log
        while (_logQueue.TryDequeue(out string m))
        {
            string e = $"[{DateTime.Now:HH:mm:ss}] {m}";
            _logHistory.Add(e); if (_logHistory.Count > LOG_MAX) _logHistory.RemoveAt(0);
            Debug.Log($"[PolarH10] {m}");
        }

        // Data
        bool dirty = false;

        if (_isRecording)
        {
            // Recording: update display + write CSV
            while (_hrQueue.TryDequeue(out var hr))
            {
                _lastHR = hr.HeartRate;
                _hrValues.Add(hr.HeartRate); if (_hrValues.Count > HR_BUF) _hrValues.RemoveAt(0);
                foreach (var rr in hr.RRIntervalsMs) { _allRR.Add(rr); if (_allRR.Count > RR_BUF) _allRR.RemoveAt(0); }
                if (_allRR.Count >= 5) _lastRMSSD = PolarDecoder.ComputeRMSSD(PolarDecoder.FilterRROutliers(_allRR));
                if (_hrWriter != null)
                {
                    string rrStr = hr.RRIntervalsMs.Count > 0 ? string.Join(";", hr.RRIntervalsMs) : "";
                    _hrWriter.WriteLine($"{hr.Timestamp:yyyy-MM-dd HH:mm:ss.fff},{hr.HeartRate},{_lastRMSSD:F2},{rrStr}");
                }
                dirty = true;
            }
            while (_ecgQueue.TryDequeue(out var ecg))
            {
                foreach (int uv in ecg.SamplesMicrovolts)
                {
                    _ecgValues.Add(uv); if (_ecgValues.Count > ECG_BUF) _ecgValues.RemoveAt(0);
                    if (_ecgWriter != null) { _ecgSampleCounter++; _ecgWriter.WriteLine($"{ecg.Timestamp:yyyy-MM-dd HH:mm:ss.fff},{_ecgSampleCounter},{uv}"); }
                }
                dirty = true;
            }
            while (_accQueue.TryDequeue(out var acc))
            {
                foreach (var s in acc.SamplesMilliG)
                {
                    _accX.Add(s.X); _accY.Add(s.Y); _accZ.Add(s.Z);
                    if (_accX.Count > ACC_BUF) { _accX.RemoveAt(0); _accY.RemoveAt(0); _accZ.RemoveAt(0); }
                    if (_accWriter != null) { _accSampleCounter++; _accWriter.WriteLine($"{acc.Timestamp:yyyy-MM-dd HH:mm:ss.fff},{_accSampleCounter},{s.X},{s.Y},{s.Z}"); }
                }
                dirty = true;
            }
        }
        else if (_state == State.Connected)
        {
            // Paused: drain queues silently so they don't pile up
            while (_hrQueue.TryDequeue(out _)) { }
            while (_ecgQueue.TryDequeue(out _)) { }
            while (_accQueue.TryDequeue(out _)) { }
        }
        if (dirty) Repaint();
    }

    // ════════════════════════════════════════════════════════════════════
    // GUI
    // ════════════════════════════════════════════════════════════════════

    void OnGUI()
    {
        _scrollPos = EditorGUILayout.BeginScrollView(_scrollPos);
        DrawLogo();
        EditorGUILayout.Space(4);

        switch (_state)
        {
            case State.Idle:       DrawFileSettings(); EditorGUILayout.Space(4); DrawScanButton(); break;
            case State.Scanning:   DrawFileSettings(); EditorGUILayout.Space(8); DrawScanProgress(); break;
            case State.DeviceList: DrawFileSettings(); EditorGUILayout.Space(4); DrawDeviceList(); break;
            case State.Connecting: DrawConnecting(); break;
            case State.Connected:  DrawConnected(); break;
            case State.Error:      DrawError(); break;
        }

        EditorGUILayout.Space(8);
        DrawLog();
        EditorGUILayout.EndScrollView();
    }

    // ── Logo + status pill ─────────────────────────────────────────────

    void DrawLogo()
    {
        if (_logoTex != null)
        {
            float maxW = Mathf.Min(position.width - 20, 280);
            float a = (float)_logoTex.height / _logoTex.width;
            float h = Mathf.Min(maxW * a, 80); float w = h / a;
            Rect r = GUILayoutUtility.GetRect(w, h);
            r.x = (position.width - w) * .5f; r.width = w;
            GUI.DrawTexture(r, _logoTex, ScaleMode.ScaleToFit);
            EditorGUILayout.Space(4);
        }

        EditorGUILayout.BeginHorizontal(); GUILayout.FlexibleSpace();
        switch (_state)
        {
            case State.Connected when _isRecording: Pill("\u25cf RECORDING", new Color(.2f, .8f, .3f)); break;
            case State.Connected:                   Pill("CONNECTED (paused)", new Color(.4f, .7f, 1f)); break;
            case State.Scanning:                    Pill($"SCANNING ({_scanAttempt}/{MAX_SCAN})", new Color(1f, .75f, .2f)); break;
            case State.Connecting:                  Pill("CONNECTING", new Color(1f, .75f, .2f)); break;
            case State.Error:                       Pill("ERROR", new Color(.9f, .3f, .3f)); break;
            default:                                Pill("IDLE", new Color(.5f, .5f, .5f)); break;
        }
        GUILayout.FlexibleSpace(); EditorGUILayout.EndHorizontal();

        var sep = GUILayoutUtility.GetRect(GUIContent.none, GUIStyle.none, GUILayout.ExpandWidth(true), GUILayout.Height(1));
        EditorGUI.DrawRect(sep, new Color(.5f, .5f, .5f, .2f));
    }

    void Pill(string text, Color color)
    {
        var s = new GUIStyle(EditorStyles.miniLabel)
        {
            alignment = TextAnchor.MiddleCenter, fontStyle = FontStyle.Bold, fontSize = 11,
            normal = { textColor = Color.white }, padding = new RectOffset(12, 12, 3, 3)
        };
        var c = new GUIContent($"  {text}  "); var sz = s.CalcSize(c);
        Rect r = GUILayoutUtility.GetRect(sz.x + 8, sz.y + 4);
        r.x += (r.width - sz.x - 8) * .5f; r.width = sz.x + 8;
        var prev = GUI.color; GUI.color = color; GUI.Box(r, GUIContent.none, EditorStyles.helpBox); GUI.color = prev;
        GUI.Label(r, c, s);
    }

    // ── File settings ──────────────────────────────────────────────────

    void DrawFileSettings()
    {
        EditorGUILayout.LabelField("Output Settings", EditorStyles.boldLabel);
        EditorGUILayout.BeginHorizontal();
        EditorGUILayout.LabelField("Project/", GUILayout.Width(52));
        _outputDirRelative = EditorGUILayout.TextField(_outputDirRelative);
        if (GUILayout.Button("Browse", GUILayout.Width(60)))
        {
            string abs = EditorUtility.OpenFolderPanel("Select Output Folder", OutputDirAbsolute, "");
            if (!string.IsNullOrEmpty(abs))
            {
                string root = ProjectRoot + Path.DirectorySeparatorChar;
                _outputDirRelative = abs.StartsWith(root) ? abs.Substring(root.Length) : abs;
            }
        }
        EditorGUILayout.EndHorizontal();
        _filePrefix = EditorGUILayout.TextField("File Prefix", _filePrefix);
        EditorGUILayout.HelpBox($"Files: {_outputDirRelative}/{_filePrefix}_<timestamp>_HR/ECG/ACC.csv", MessageType.None);
    }

    // ── Scan ───────────────────────────────────────────────────────────

    void DrawScanButton()
    {
        GUI.backgroundColor = new Color(.3f, .6f, 1f);
        if (GUILayout.Button("Scan for Polar Devices", GUILayout.Height(36)))
        {
            _state = State.Scanning; _devices.Clear(); _selectedDeviceIdx = -1; _scanAttempt = 0;
            BeginScan();
        }
        GUI.backgroundColor = Color.white;
    }

    void BeginScan()
    {
        _scanAttempt++;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _workerThread = new Thread(() =>
        {
            try
            {
                _scanResults.Enqueue(ScanForPolarDevices(10000, ct));
            }
            catch (Exception ex)
            {
                _logQueue.Enqueue($"Scan error: {ex.Message}");
                _scanResults.Enqueue(new List<PolarDevice>());
            }
        }) { IsBackground = true };
        _workerThread.Start();
    }

    /// <summary>
    /// Scans for BLE devices whose name starts with "Polar".
    /// Runs on the worker thread using BLE4Unity's non-blocking PollDevice.
    /// </summary>
    static List<PolarDevice> ScanForPolarDevices(int timeoutMs, CancellationToken ct)
    {
        var found = new Dictionary<string, PolarDevice>();
        BLE4Unity.StartDeviceScan();

        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);

        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            var device = new BLE4Unity.DeviceUpdate();
            var status = BLE4Unity.PollDevice(ref device, false);

            if (status == BLE4Unity.ScanStatus.FINISHED)
                break;

            if (status == BLE4Unity.ScanStatus.AVAILABLE && device.nameUpdated
                && !string.IsNullOrEmpty(device.name))
            {
                if (device.name.StartsWith("Polar", StringComparison.OrdinalIgnoreCase)
                    && device.isConnectable && !found.ContainsKey(device.id))
                {
                    found[device.id] = new PolarDevice { Id = device.id, Name = device.name };
                }
            }
            Thread.Sleep(10);
        }

        BLE4Unity.StopDeviceScan();
        return new List<PolarDevice>(found.Values);
    }

    void DrawScanProgress()
    {
        EditorGUILayout.BeginVertical("box");
        EditorGUILayout.LabelField("Searching for Polar devices...", EditorStyles.boldLabel);
        EditorGUILayout.Space(4);
        float t = (float)((EditorApplication.timeSinceStartup * .3) % 1.0);
        Rect p = GUILayoutUtility.GetRect(GUIContent.none, GUIStyle.none, GUILayout.ExpandWidth(true), GUILayout.Height(6));
        EditorGUI.DrawRect(p, new Color(.2f, .2f, .2f));
        Rect f = p; f.width = p.width * .3f; f.x = p.x + p.width * t * .7f;
        EditorGUI.DrawRect(f, new Color(.3f, .6f, 1f));
        EditorGUILayout.Space(4);
        EditorGUILayout.LabelField($"Attempt {_scanAttempt} of {MAX_SCAN}", EditorStyles.miniLabel);
        if (GUILayout.Button("Cancel")) CancelWorker();
        EditorGUILayout.EndVertical();
        Repaint();
    }

    // ── Device list ────────────────────────────────────────────────────

    void DrawDeviceList()
    {
        EditorGUILayout.LabelField("Found Devices", EditorStyles.boldLabel);
        for (int i = 0; i < _devices.Count; i++)
        {
            bool sel = _selectedDeviceIdx == i;
            Rect row = EditorGUILayout.BeginHorizontal();
            if (sel) EditorGUI.DrawRect(row, new Color(.2f, .4f, .7f, .3f));
            if (GUILayout.Toggle(sel, "", GUILayout.Width(20))) _selectedDeviceIdx = i;
            EditorGUILayout.LabelField(_devices[i].Name, EditorStyles.boldLabel);
            GUILayout.FlexibleSpace();
            EditorGUILayout.LabelField(_devices[i].Id, EditorStyles.miniLabel, GUILayout.Width(200));
            EditorGUILayout.EndHorizontal();
        }
        EditorGUILayout.Space(8);
        EditorGUILayout.BeginHorizontal();
        if (GUILayout.Button("Rescan", GUILayout.Height(28))) _state = State.Idle;
        GUI.enabled = _selectedDeviceIdx >= 0;
        GUI.backgroundColor = new Color(.2f, .8f, .4f);
        if (GUILayout.Button("Connect & Stream", GUILayout.Height(28))) StartConnection(_devices[_selectedDeviceIdx]);
        GUI.backgroundColor = Color.white; GUI.enabled = true;
        EditorGUILayout.EndHorizontal();
    }

    // ── Connecting ─────────────────────────────────────────────────────

    void DrawConnecting()
    {
        EditorGUILayout.Space(20);
        EditorGUILayout.BeginVertical("box");
        EditorGUILayout.LabelField($"Connecting to {_connectedDeviceName}...", EditorStyles.boldLabel);
        float t = (float)((EditorApplication.timeSinceStartup * .25) % 1.0);
        Rect p = GUILayoutUtility.GetRect(GUIContent.none, GUIStyle.none, GUILayout.ExpandWidth(true), GUILayout.Height(6));
        EditorGUI.DrawRect(p, new Color(.2f, .2f, .2f));
        Rect f = p; f.width = p.width * .3f; f.x = p.x + p.width * t * .7f;
        EditorGUI.DrawRect(f, new Color(.2f, .8f, .4f));
        EditorGUILayout.Space(4);
        EditorGUILayout.LabelField("Subscribing to HR, ECG, and ACC...", EditorStyles.miniLabel);
        if (GUILayout.Button("Cancel")) CancelWorker();
        EditorGUILayout.EndVertical();
        Repaint();
    }

    // ── Connected (recording or paused) ────────────────────────────────

    void DrawConnected()
    {
        // Top bar
        EditorGUILayout.BeginVertical("box");
        EditorGUILayout.BeginHorizontal();

        EditorGUILayout.BeginVertical();
        EditorGUILayout.LabelField(_connectedDeviceName, EditorStyles.boldLabel);
        if (_isRecording)
        {
            double el = EditorApplication.timeSinceStartup - _recordStartTime;
            EditorGUILayout.LabelField($"Recording: {TimeSpan.FromSeconds(el):hh\\:mm\\:ss}", EditorStyles.miniLabel);
            EditorGUILayout.LabelField($"Saving to: {_outputDirRelative}/", EditorStyles.miniLabel);
        }
        else
        {
            EditorGUILayout.LabelField("Paused (data still flowing, not recording to CSV)", EditorStyles.miniLabel);
        }
        EditorGUILayout.EndVertical();
        GUILayout.FlexibleSpace();

        // Record / Stop button
        if (_isRecording)
        {
            GUI.backgroundColor = C_STOP;
            var sty = new GUIStyle(GUI.skin.button) { fontSize = 14, fontStyle = FontStyle.Bold, fixedHeight = 44, fixedWidth = 160, normal = { textColor = Color.white } };
            if (GUILayout.Button("\u25a0  Stop Recording", sty)) StopRecording();
            GUI.backgroundColor = Color.white;
        }
        else
        {
            GUI.backgroundColor = new Color(.2f, .8f, .4f);
            var sty = new GUIStyle(GUI.skin.button) { fontSize = 14, fontStyle = FontStyle.Bold, fixedHeight = 44, fixedWidth = 160, normal = { textColor = Color.white } };
            if (GUILayout.Button("\u25cf  Start Recording", sty)) StartRecording();
            GUI.backgroundColor = Color.white;
        }

        EditorGUILayout.EndHorizontal();
        EditorGUILayout.EndVertical();

        EditorGUILayout.Space(4);

        // Vitals
        EditorGUILayout.BeginHorizontal();
        VitalBox("Heart Rate", $"{_lastHR}", "bpm", C_HR);
        VitalBox("HRV (RMSSD)", $"{_lastRMSSD:F1}", "ms", C_HRV);
        VitalBox("ECG Rate", $"{PolarDecoder.ECG_SAMPLE_RATE}", "Hz", C_ECG);
        VitalBox("ACC Rate", $"{PolarDecoder.ACC_SAMPLE_RATE}", "Hz", C_AZ);
        EditorGUILayout.EndHorizontal();

        EditorGUILayout.Space(6);

        _showGraphs = EditorGUILayout.ToggleLeft("Show Real-Time Graphs", _showGraphs);
        if (_showGraphs)
        {
            EditorGUILayout.Space(4);
            Graph1("Heart Rate (bpm)", _hrValues, 40, 180, 90, C_HR, "HR");
            EditorGUILayout.Space(4);
            Graph1("ECG (\u00b5V)", _ecgValues, -1500, 1500, 110, C_ECG, "ECG");
            EditorGUILayout.Space(4);
            Graph3("Accelerometer (mG)", _accX, _accY, _accZ, -2500, 2500, 110, new[] { C_AX, C_AY, C_AZ }, new[] { "X", "Y", "Z" });
        }

        EditorGUILayout.Space(8);
        var sep = GUILayoutUtility.GetRect(GUIContent.none, GUIStyle.none, GUILayout.ExpandWidth(true), GUILayout.Height(1));
        EditorGUI.DrawRect(sep, new Color(.5f, .5f, .5f, .2f));
        EditorGUILayout.Space(4);

        // Play mode automation
        EditorGUILayout.LabelField("Play Mode Automation", EditorStyles.boldLabel);
        _autoStartOnPlay = EditorGUILayout.ToggleLeft(
            new GUIContent("Auto-start (Play mode)", "Begin recording CSV when entering Play mode"),
            _autoStartOnPlay);
        _autoStopOnExit = EditorGUILayout.ToggleLeft(
            new GUIContent("Auto-stop (Play mode)", "Stop recording CSV when exiting Play mode"),
            _autoStopOnExit);

        EditorGUILayout.Space(8);

        // Disconnect button (small, bottom)
        GUI.backgroundColor = new Color(.6f, .2f, .2f);
        if (GUILayout.Button("Disconnect from Polar", GUILayout.Height(24)))
        {
            FullDisconnect();
            _state = State.Idle;
        }
        GUI.backgroundColor = Color.white;
    }

    // ── Error + troubleshoot ───────────────────────────────────────────

    void DrawError()
    {
        EditorGUILayout.Space(8);
        if (!string.IsNullOrEmpty(_errorMsg)) EditorGUILayout.HelpBox(_errorMsg, MessageType.Error);
        EditorGUILayout.Space(4);
        EditorGUILayout.BeginVertical("box");
        EditorGUILayout.LabelField("Troubleshooting", EditorStyles.boldLabel);
        Tip("1.", "Wet the electrode pads", "Moisture is needed for skin contact. Use water or electrode gel.");
        Tip("2.", "Check sensor snaps", "Both sides must be snapped firmly onto the strap.");
        Tip("3.", "Reset PC Bluetooth", "Settings > Bluetooth, toggle off/on. Clears stale BLE caches.");
        Tip("4.", "Remove battery briefly", "Pop the cover, remove battery 10s, reinsert. Hard resets firmware.");
        Tip("5.", "Close other Polar apps", "H10 supports limited connections. Close Polar Beat/Flow.");
        Tip("6.", "Enable Editor Auto Refresh", "Edit > Preferences > General > Auto Refresh.");
        Tip("7.", "Move closer", "BLE range is 5\u201310m. Reduce distance.");
        EditorGUILayout.EndVertical();
        EditorGUILayout.Space(8);
        GUI.backgroundColor = new Color(.3f, .6f, 1f);
        if (GUILayout.Button("Try Again", GUILayout.Height(32))) { _state = State.Idle; _errorMsg = ""; }
        GUI.backgroundColor = Color.white;
    }

    void Tip(string n, string t, string d)
    {
        EditorGUILayout.BeginHorizontal();
        EditorGUILayout.LabelField(n, EditorStyles.boldLabel, GUILayout.Width(20));
        EditorGUILayout.BeginVertical();
        EditorGUILayout.LabelField(t, EditorStyles.boldLabel);
        EditorGUILayout.LabelField(d, EditorStyles.wordWrappedMiniLabel);
        EditorGUILayout.Space(4);
        EditorGUILayout.EndVertical();
        EditorGUILayout.EndHorizontal();
    }

    // ── Graphs ─────────────────────────────────────────────────────────

    void Graph1(string label, List<float> v, float lo, float hi, float h, Color c, string leg)
    {
        EditorGUILayout.LabelField(label, EditorStyles.miniBoldLabel);
        Rect r = GUILayoutUtility.GetRect(GUIContent.none, GUIStyle.none, GUILayout.ExpandWidth(true), GUILayout.Height(h));
        EditorGUI.DrawRect(r, C_BG); Grid(r, lo, hi); Series(r, v, lo, hi, c); YLbl(r, lo, hi); Leg(r, new[] { c }, new[] { leg });
    }
    void Graph3(string label, List<float> x, List<float> y, List<float> z, float lo, float hi, float h, Color[] c, string[] l)
    {
        EditorGUILayout.LabelField(label, EditorStyles.miniBoldLabel);
        Rect r = GUILayoutUtility.GetRect(GUIContent.none, GUIStyle.none, GUILayout.ExpandWidth(true), GUILayout.Height(h));
        EditorGUI.DrawRect(r, C_BG); Grid(r, lo, hi); Series(r, x, lo, hi, c[0]); Series(r, y, lo, hi, c[1]); Series(r, z, lo, hi, c[2]); YLbl(r, lo, hi); Leg(r, c, l);
    }
    void Grid(Rect r, float lo, float hi)
    {
        Handles.color = new Color(1, 1, 1, .07f);
        for (int g = 1; g < 4; g++) { float gy = r.y + r.height * g / 4f; Handles.DrawLine(new Vector3(r.x, gy), new Vector3(r.xMax, gy)); }
        if (lo < 0) { Handles.color = new Color(1, 1, 1, .15f); float zy = r.yMax - Mathf.InverseLerp(lo, hi, 0) * r.height; Handles.DrawLine(new Vector3(r.x, zy), new Vector3(r.xMax, zy)); }
    }
    void Series(Rect r, List<float> v, float lo, float hi, Color c)
    {
        if (v == null || v.Count < 2) return; Handles.color = c;
        int cnt = Mathf.Min(v.Count, (int)r.width); int si = v.Count - cnt; Vector3 prev = Vector3.zero;
        for (int i = 0; i < cnt; i++) { float x = r.x + (i / (float)(cnt - 1)) * r.width; float n = Mathf.InverseLerp(lo, hi, v[si + i]); float y = Mathf.Clamp(r.yMax - n * r.height, r.y, r.yMax); var pt = new Vector3(x, y, 0); if (i > 0) Handles.DrawLine(prev, pt); prev = pt; }
    }
    void YLbl(Rect r, float lo, float hi)
    {
        var s = new GUIStyle(EditorStyles.miniLabel) { normal = { textColor = new Color(1, 1, 1, .4f) } };
        GUI.Label(new Rect(r.x + 2, r.y, 80, 14), hi.ToString("F0"), s);
        GUI.Label(new Rect(r.x + 2, r.yMax - 14, 80, 14), lo.ToString("F0"), s);
    }
    void Leg(Rect r, Color[] c, string[] l)
    {
        float lx = r.xMax - 10;
        for (int i = l.Length - 1; i >= 0; i--) { var s = new GUIStyle(EditorStyles.miniLabel) { fontStyle = FontStyle.Bold, normal = { textColor = c[i] }, alignment = TextAnchor.MiddleRight }; float w = s.CalcSize(new GUIContent(l[i])).x + 4; lx -= w; GUI.Label(new Rect(lx, r.y + 2, w, 14), l[i], s); lx -= 4; }
    }

    void VitalBox(string label, string val, string unit, Color c)
    {
        EditorGUILayout.BeginVertical("box", GUILayout.MinWidth(100));
        GUILayout.Label(label, EditorStyles.miniLabel);
        EditorGUILayout.BeginHorizontal();
        GUILayout.Label(val, new GUIStyle(EditorStyles.boldLabel) { fontSize = 18, normal = { textColor = c } });
        GUILayout.Label(unit, new GUIStyle(EditorStyles.miniLabel) { normal = { textColor = new Color(c.r, c.g, c.b, .6f) } });
        GUILayout.FlexibleSpace();
        EditorGUILayout.EndHorizontal();
        EditorGUILayout.EndVertical();
    }

    // ── Log ─────────────────────────────────────────────────────────────

    void DrawLog()
    {
        if (_logHistory.Count == 0) return;
        EditorGUILayout.LabelField("Activity Log", EditorStyles.miniBoldLabel);
        var ws = new GUIStyle(EditorStyles.label) { wordWrap = true, fontSize = 11, padding = new RectOffset(4, 4, 2, 2) };
        EditorGUILayout.BeginVertical("box", GUILayout.MaxHeight(200));
        _logScroll = EditorGUILayout.BeginScrollView(_logScroll, GUILayout.MaxHeight(200));
        foreach (var l in _logHistory)
            EditorGUILayout.SelectableLabel(l, ws, GUILayout.Height(ws.CalcHeight(new GUIContent(l), position.width - 40)));
        EditorGUILayout.EndScrollView();
        EditorGUILayout.EndVertical();
    }

    void Log(string m) { _logQueue.Enqueue(m); }

    // ════════════════════════════════════════════════════════════════════
    // Connection (background thread)
    // ════════════════════════════════════════════════════════════════════

    void StartConnection(PolarDevice dev)
    {
        _connectionReady = false;
        _connectedDeviceName = dev.Name; _connectedDeviceId = dev.Id;
        _state = State.Connecting; _streamStartTime = EditorApplication.timeSinceStartup;
        ClearBuffers();
        _cts = new CancellationTokenSource();
        _workerThread = new Thread(() => Worker(dev, _cts.Token)) { IsBackground = true };
        _workerThread.Start();
    }

    /// <summary>
    /// Worker thread: subscribes to HR and PMD characteristics using blocking calls,
    /// starts ECG and ACC streams, then enters a non-blocking poll loop.
    /// The new BLE4Unity DLL handles GattSession persistence internally, so no
    /// ScanServices/ScanCharacteristics/RetrieveProfile is needed.
    /// </summary>
    void Worker(PolarDevice dev, CancellationToken ct)
    {
        try
        {
            _logQueue.Enqueue($"Connecting to {dev.Name}...");

            // 1. Subscribe to Heart Rate (non-blocking + wait)
            _logQueue.Enqueue("Subscribing to Heart Rate...");
            BLE4Unity.SubscribeCharacteristic(dev.Id, PolarDecoder.HR_SERVICE, PolarDecoder.HR_MEASUREMENT, false);
            Thread.Sleep(2000);
            string err = BLE4Unity.GetLastError();
            _logQueue.Enqueue(err == "Ok" ? "HR subscription active." : $"HR subscribe note: {err}");

            if (ct.IsCancellationRequested) return;

            // 2. Subscribe to PMD Data (non-blocking + wait)
            _logQueue.Enqueue("Subscribing to PMD Data...");
            BLE4Unity.SubscribeCharacteristic(dev.Id, PolarDecoder.PMD_SERVICE, PolarDecoder.PMD_DATA, false);
            Thread.Sleep(2000);
            err = BLE4Unity.GetLastError();
            _logQueue.Enqueue(err == "Ok" ? "PMD Data subscription active." : $"PMD Data subscribe note: {err}");

            if (ct.IsCancellationRequested) return;

            // 3. Start ECG stream (blocking write to PMD Control)
            // The DLL will auto-detect WriteWithResponse for PMD Control.
            // If the cached characteristic is stale, it will evict and retry.
            _logQueue.Enqueue("Starting ECG stream (130 Hz)...");
            bool ecgOk = BLE4Unity.Write(dev.Id, PolarDecoder.PMD_SERVICE, PolarDecoder.PMD_CONTROL, PolarDecoder.START_ECG, true);
            _logQueue.Enqueue(ecgOk ? "ECG start command accepted." : $"ECG start FAILED: {BLE4Unity.GetLastError()}");

            Thread.Sleep(500);

            if (ct.IsCancellationRequested) return;

            // 4. Start ACC stream (blocking write to PMD Control)
            _logQueue.Enqueue("Starting ACC stream (200 Hz)...");
            bool accOk = BLE4Unity.Write(dev.Id, PolarDecoder.PMD_SERVICE, PolarDecoder.PMD_CONTROL, PolarDecoder.START_ACC, true);
            _logQueue.Enqueue(accOk ? "ACC start command accepted." : $"ACC start FAILED: {BLE4Unity.GetLastError()}");

            _logQueue.Enqueue("All streams active. Entering poll loop...");
            _connectResults.Enqueue(true);

            // 5. Poll loop — runs until cancelled (non-blocking)
            int pollCount = 0;
            int dataCount = 0;
            while (!ct.IsCancellationRequested)
            {
                var pkt = BLE4Unity.Poll();
                pollCount++;

                // Log poll activity periodically so we can tell if the loop is alive
                if (pollCount % 5000 == 0)
                    _logQueue.Enqueue($"Poll loop alive: {pollCount} polls, {dataCount} packets received.");

                if (pkt == null) { Thread.Sleep(1); continue; }

                var data = pkt.Value;
                if (data.size <= 0) continue;

                dataCount++;
                byte[] payload = new byte[data.size];
                Array.Copy(data.buf, payload, data.size);
                string charUuid = data.characteristicUuid?.ToLowerInvariant() ?? "";

                // Log first few packets for diagnostics
                if (dataCount <= 3)
                    _logQueue.Enqueue($"Packet #{dataCount}: char={charUuid}, size={data.size}, byte[0]=0x{payload[0]:X2}");

                // Demux by characteristic UUID
                if (charUuid.Contains("2a37"))
                {
                    _hrQueue.Enqueue(PolarDecoder.DecodeHeartRate(payload));
                }
                else if (charUuid.Contains("5c82") && payload.Length > 0)
                {
                    switch (payload[0])
                    {
                        case 0x00: _ecgQueue.Enqueue(PolarDecoder.DecodeEcg(payload)); break;
                        case 0x02: _accQueue.Enqueue(PolarDecoder.DecodeAcc(payload)); break;
                    }
                }
            }
        }
        catch (ThreadAbortException) { }
        catch (Exception ex) { _logQueue.Enqueue($"Worker error: {ex.Message}"); }
    }

    // ════════════════════════════════════════════════════════════════════
    // Recording (CSV start/stop without touching BLE)
    // ════════════════════════════════════════════════════════════════════

    void StartRecording()
    {
        OpenCSV();
        _isRecording = true;
        _recordStartTime = EditorApplication.timeSinceStartup;
        Log("Recording started.");
    }

    void StopRecording()
    {
        _isRecording = false;
        CloseCSV();

        // Reset all display data to zero / empty
        _hrValues.Clear();
        _ecgValues.Clear();
        _accX.Clear(); _accY.Clear(); _accZ.Clear();
        _allRR.Clear();
        _lastHR = 0;
        _lastRMSSD = 0;

        Log("Recording stopped. Data still flowing in background.");
    }

    void OpenCSV()
    {
        try
        {
            if (!Directory.Exists(OutputDirAbsolute)) Directory.CreateDirectory(OutputDirAbsolute);
            _sessionTimestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
            string pfx = $"{_filePrefix}_{_sessionTimestamp}";

            _hrWriter = new StreamWriter(Path.Combine(OutputDirAbsolute, $"{pfx}_HR.csv"), false, Encoding.UTF8) { AutoFlush = true };
            _hrWriter.WriteLine("Timestamp,HeartRate_bpm,RMSSD_ms,RR_Intervals_ms");

            _ecgWriter = new StreamWriter(Path.Combine(OutputDirAbsolute, $"{pfx}_ECG.csv"), false, Encoding.UTF8) { AutoFlush = true };
            _ecgWriter.WriteLine("Timestamp,SampleIndex,Microvolts");

            _accWriter = new StreamWriter(Path.Combine(OutputDirAbsolute, $"{pfx}_ACC.csv"), false, Encoding.UTF8) { AutoFlush = true };
            _accWriter.WriteLine("Timestamp,SampleIndex,X_mG,Y_mG,Z_mG");

            _ecgSampleCounter = 0; _accSampleCounter = 0;
            Log($"CSV opened: {OutputDirAbsolute}/{pfx}_*.csv");
        }
        catch (Exception ex) { Log($"CSV error: {ex.Message}"); }
    }

    void CloseCSV()
    {
        try { _hrWriter?.Flush(); _hrWriter?.Close(); } catch { } _hrWriter = null;
        try { _ecgWriter?.Flush(); _ecgWriter?.Close(); } catch { } _ecgWriter = null;
        try { _accWriter?.Flush(); _accWriter?.Close(); } catch { } _accWriter = null;
    }

    // ════════════════════════════════════════════════════════════════════
    // Cleanup
    // ════════════════════════════════════════════════════════════════════

    void ClearBuffers()
    {
        _hrValues.Clear(); _ecgValues.Clear(); _accX.Clear(); _accY.Clear(); _accZ.Clear(); _allRR.Clear();
        _lastHR = 0; _lastRMSSD = 0; _ecgSampleCounter = 0; _accSampleCounter = 0;
        while (_hrQueue.TryDequeue(out _)) { }
        while (_ecgQueue.TryDequeue(out _)) { }
        while (_accQueue.TryDequeue(out _)) { }
        while (_scanResults.TryDequeue(out _)) { }
        while (_connectResults.TryDequeue(out _)) { }
    }

    void CancelWorker()
    {
        _cts?.Cancel();
        if (_workerThread != null && _workerThread.IsAlive) _workerThread.Join(500);
        if (_workerThread != null && _workerThread.IsAlive) try { _workerThread.Abort(); } catch { }
        _workerThread = null;
        _state = State.Idle;
    }

    /// <summary>
    /// Full disconnect: cancel poll thread, close CSVs, call DisconnectDevice
    /// on a background thread so the editor doesn't freeze.
    /// Does NOT call BLE4Unity.Quit() — that's only for full app exit.
    /// </summary>
    void FullDisconnect()
    {
        _connectionReady = false;
        _cts?.Cancel();

        var thread = _workerThread;
        var deviceId = _connectedDeviceId;
        _workerThread = null;
        _isRecording = false;

        CloseCSV();

        // Do BLE teardown off the main thread so Editor doesn't freeze.
        // DisconnectDevice handles everything: unsubscribes CCCD, closes
        // GattSession, closes BluetoothLEDevice, frees the BLE slot.
        var cleanupThread = new Thread(() =>
        {
            // Wait for poll thread to exit
            if (thread != null && thread.IsAlive)
            {
                thread.Join(500);
                if (thread.IsAlive) try { thread.Abort(); } catch { }
            }

            // DisconnectDevice does the full cleanup in the DLL
            if (!string.IsNullOrEmpty(deviceId))
            {
                try { BLE4Unity.DisconnectDevice(deviceId); }
                catch { }
            }
        }) { IsBackground = true };
        cleanupThread.Start();

        Log("Disconnected from Polar.");
    }
}
#endif
