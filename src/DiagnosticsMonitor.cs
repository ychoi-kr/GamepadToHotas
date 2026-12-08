using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace GamepadToHotas
{
    /// <summary>
    /// Ultra-low-overhead, pre-allocated in-memory flight recorder and anomaly watchdog.
    /// Hot path (250 Hz WorkerLoop) performs zero heap allocations, zero locks, and zero disk I/O.
    /// Dumps human-readable forensic logs to `diagnostics\` only on real anomalies (>= 500ms stall,
    /// vJoy failure, XInput disconnect, unhandled exception) or manual trigger (Ctrl+Shift+D).
    /// </summary>
    public sealed class DiagnosticsMonitor : IDisposable
    {
        public const double StallThresholdMs = 500.0;
        public const double HitchThresholdMs = 50.0;
        private const int TelemetryCapacity = 128; // 12.8 seconds at 10 Hz
        private const int EventCapacity = 256;
        private const int MaxLogFilesToKeep = 20;
        private const double AutoDumpCooldownSec = 30.0;

        private const uint GR_GDIOBJECTS = 0;
        private const uint GR_USEROBJECTS = 1;

        [DllImport("user32.dll")]
        private static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        private struct TelemetrySample
        {
            public bool Valid;
            public long MonoMs;
            public long TotalTicks;
            public int MaxTickMsInWindow;
            public int WindowTicks;
            public bool Connected;
            public uint XInputErr;
            public uint PacketNumber;
            public int PacketAgeMs;
            public short Lx;
            public short Ly;
            public short Rx;
            public short Ry;
            public bool VJoyOk;
            public uint VJoyDeviceId;
            public bool IsPaused;
            public bool HudDetected;
            public bool OverlayVisible;
            public uint FgPid;
        }

        private struct DiagEvent
        {
            public bool Valid;
            public DateTime UtcTime;
            public long MonoMs;
            public string Category;
            public string Message;
        }

        private readonly string _diagDir;
        private readonly DateTime _startUtc;
        private readonly long _startTimestamp;
        private readonly double _ticksToMs;
        private readonly uint _ownPid;

        // Pre-allocated ring buffers
        private readonly TelemetrySample[] _telemetry = new TelemetrySample[TelemetryCapacity];
        private int _telemetryWriteIdx = 0;

        private readonly DiagEvent[] _events = new DiagEvent[EventCapacity];
        private readonly object _eventLock = new object();
        private int _eventWriteIdx = 0;

        // Hot-path state (updated only by WorkerLoop, read by watchdog/dumper)
        private long _totalWorkerTicks = 0;
        private long _lastWorkerTickTs = 0;
        private long _lastTelemetrySampleTs = 0;
        private int _windowTickCount = 0;
        private int _windowMaxTickMs = 0;
        private double _maxObservedTickMs = 0.0;
        private long _hitchCount50ms = 0;
        private long _stallCount500ms = 0;

        // Connection / packet tracking
        private bool _everConnected = false;
        private bool _wasConnected = false;
        private long _disconnectStartTs = 0;
        private bool _disconnectAnomalyFired = false;
        private uint _lastXInputErr = 0;
        private int _lastSlotIndex = -1;
        private uint _lastPacketNumber = 0;
        private long _lastPacketChangeTs = 0;
        private long _disconnectEvents = 0;

        // vJoy health tracking
        private bool _lastVJoyOk = true;
        private long _vjoyFailStartTs = 0;
        private bool _vjoyAnomalyFired = false;
        private long _vjoyFailTicks = 0;
        private long _vjoyReacquireCount = 0;
        private volatile uint _lastVJoyDeviceId = 0;
        private volatile int _lastVJoyStatusCode = -1;
        private volatile string _vjoyApplyMode = "Unknown";

        // Bridge / overlay / HUD / focus state
        private volatile bool _lastPaused = false;
        private volatile bool _hudDetected = false;
        private volatile bool _overlayVisible = false;
        private volatile string _overlayMode = "";
        private volatile string _activeProfileId = "";
        private long _lastOverlayWindowOpTs = 0;
        private volatile string _lastOverlayWindowOp = "";

        private IntPtr _lastFgHwnd = IntPtr.Zero;
        private volatile uint _lastFgPid = 0;
        private volatile string _lastFgProcess = "";
        private volatile string _lastFgTitle = "";
        private readonly StringBuilder _fgTitleScratch = new StringBuilder(128);

        // Watchdog & dump throttling
        private System.Threading.Timer _watchdogTimer;
        private volatile bool _disposed = false;
        private int _watchdogStallActive = 0;
        private int _dumpInProgress = 0;
        private long _lastAutoDumpTs = 0;
        private int _sessionAnomalyCount = 0;
        private volatile string _lastAnomalySummary = "";
        private volatile string _lastDumpPath = "";
        private volatile bool _autoDumpEnabled = true;

        public bool AutoDumpEnabled
        {
            get { return _autoDumpEnabled; }
            set { _autoDumpEnabled = value; }
        }

        public int SessionAnomalyCount
        {
            get { return Thread.VolatileRead(ref _sessionAnomalyCount); }
        }

        public string LastAnomalySummary
        {
            get { return _lastAnomalySummary; }
        }

        public string LastDumpPath
        {
            get { return _lastDumpPath; }
        }

        public string DiagnosticsDirectory
        {
            get { return _diagDir; }
        }

        public DiagnosticsMonitor(string baseDirectory)
        {
            _diagDir = Path.Combine(baseDirectory, "diagnostics");
            _startUtc = DateTime.UtcNow;
            _startTimestamp = Stopwatch.GetTimestamp();
            _ticksToMs = 1000.0 / Stopwatch.Frequency;
            _ownPid = (uint)Process.GetCurrentProcess().Id;

            _lastWorkerTickTs = _startTimestamp;
            _lastTelemetrySampleTs = _startTimestamp;
            _lastPacketChangeTs = _startTimestamp;

            RecordEvent("Lifecycle", "DiagnosticsMonitor started (PID=" + _ownPid + ")");
        }

        public void StartWatchdog()
        {
            if (_watchdogTimer != null || _disposed) return;
            _lastWorkerTickTs = Stopwatch.GetTimestamp();
            _watchdogTimer = new System.Threading.Timer(OnWatchdogTick, null, 250, 250);
        }

        public void SetProfileId(string profileId)
        {
            string next = profileId ?? "";
            if (!string.Equals(_activeProfileId, next, StringComparison.Ordinal))
            {
                _activeProfileId = next;
                RecordEvent("Lifecycle", "Active profile: " + next);
            }
        }

        public void SetOverlayState(string mode, bool visible, string windowOp)
        {
            _overlayMode = mode ?? "";
            bool changed = (_overlayVisible != visible);
            _overlayVisible = visible;
            if (!string.IsNullOrEmpty(windowOp))
            {
                Interlocked.Exchange(ref _lastOverlayWindowOpTs, Stopwatch.GetTimestamp());
                _lastOverlayWindowOp = windowOp;
            }
            if (changed)
            {
                RecordEvent("Overlay", string.Format("Overlay visible={0} (mode={1}, op={2})", visible, _overlayMode, windowOp ?? "none"));
            }
        }

        public void SetHudDetected(bool detected)
        {
            if (_hudDetected != detected)
            {
                _hudDetected = detected;
                RecordEvent("Hud", "HelicopterHudDetected=" + detected);
            }
        }

        public void RecordPauseChanged(bool isPaused, string source, string details)
        {
            _lastPaused = isPaused;
            RecordEvent("Pause", string.Format("IsPaused={0} via {1}{2}",
                isPaused, source ?? "unknown", string.IsNullOrEmpty(details) ? "" : " (" + details + ")"));
        }

        public void RecordVJoyEvent(string message, bool isReacquire, int vjdStatusCode, string applyMode)
        {
            if (isReacquire)
            {
                Interlocked.Increment(ref _vjoyReacquireCount);
            }
            if (vjdStatusCode >= 0)
            {
                _lastVJoyStatusCode = vjdStatusCode;
            }
            if (!string.IsNullOrEmpty(applyMode))
            {
                _vjoyApplyMode = applyMode;
            }
            RecordEvent("VJoy", message);
        }

        public void RecordException(string source, Exception ex, bool triggerDump)
        {
            string msg = (ex != null)
                ? string.Format("{0}: {1}: {2}", source, ex.GetType().Name, ex.Message)
                : (source + ": unknown exception");
            RecordEvent("Error", msg);
            if (triggerDump)
            {
                TriggerAnomalyDump("exception_" + SanitizeTag(source), msg, true);
            }
        }

        public void RecordEvent(string category, string message)
        {
            long monoMs = GetMonoMs(Stopwatch.GetTimestamp());
            lock (_eventLock)
            {
                int idx = _eventWriteIdx % EventCapacity;
                _events[idx].Valid = true;
                _events[idx].UtcTime = DateTime.UtcNow;
                _events[idx].MonoMs = monoMs;
                _events[idx].Category = category;
                _events[idx].Message = message;
                _eventWriteIdx++;
            }
        }

        /// <summary>
        /// Called at the end of every WorkerLoop tick (~250 Hz).
        /// Strictly zero allocations on the steady-state hot path.
        /// </summary>
        public void RecordWorkerTick(
            long tickStartTs,
            long tickEndTs,
            bool connected,
            uint xinputErr,
            int slotIndex,
            uint packetNumber,
            double lx,
            double ly,
            double rx,
            double ry,
            bool vjoyOk,
            uint vjoyDeviceId,
            int vjoyStatusCode,
            string vjoyApplyMode,
            bool isPaused)
        {
            long prevTs = Interlocked.Exchange(ref _lastWorkerTickTs, tickEndTs);
            long totalTicks = Interlocked.Increment(ref _totalWorkerTicks);

            double tickDurationMs = (tickEndTs - tickStartTs) * _ticksToMs;
            double loopGapMs = (totalTicks > 1 && prevTs > 0) ? (tickEndTs - prevTs) * _ticksToMs : 0.0;
            double worstMs = (tickDurationMs > loopGapMs) ? tickDurationMs : loopGapMs;

            if (worstMs > _maxObservedTickMs)
            {
                _maxObservedTickMs = worstMs;
            }

            int worstInt = (int)Math.Round(worstMs);
            _windowTickCount++;
            if (worstInt > _windowMaxTickMs) _windowMaxTickMs = worstInt;

            if (worstMs >= HitchThresholdMs)
            {
                Interlocked.Increment(ref _hitchCount50ms);
                if (worstMs >= StallThresholdMs)
                {
                    Interlocked.Increment(ref _stallCount500ms);
                    string msg = string.Format("WorkerLoop stall detected: gap={0:0.0}ms, tick={1:0.0}ms", loopGapMs, tickDurationMs);
                    RecordEvent("Worker", msg);
                    TriggerAnomalyDump("worker_stall", msg, false);
                }
                else
                {
                    RecordEvent("Worker", string.Format("WorkerLoop hitch: gap={0:0.0}ms, tick={1:0.0}ms", loopGapMs, tickDurationMs));
                }
            }

            // Track XInput packet freshness & connection transitions
            if (connected)
            {
                if (!_wasConnected)
                {
                    if (_everConnected && _disconnectStartTs > 0)
                    {
                        double downMs = (tickEndTs - _disconnectStartTs) * _ticksToMs;
                        RecordEvent("XInput", string.Format("Gamepad reconnected on slot #{0} after {1:0}ms outage", slotIndex, downMs));
                    }
                    else
                    {
                        RecordEvent("XInput", string.Format("Gamepad connected on slot #{0} (pkt={1})", slotIndex, packetNumber));
                    }
                    _wasConnected = true;
                    _everConnected = true;
                    _disconnectStartTs = 0;
                    _disconnectAnomalyFired = false;
                    _lastPacketNumber = packetNumber;
                    Interlocked.Exchange(ref _lastPacketChangeTs, tickEndTs);
                }
                else
                {
                    if (slotIndex != _lastSlotIndex)
                    {
                        RecordEvent("XInput", string.Format("Gamepad slot changed: #{0} -> #{1}", _lastSlotIndex, slotIndex));
                    }
                    if (packetNumber != _lastPacketNumber)
                    {
                        _lastPacketNumber = packetNumber;
                        Interlocked.Exchange(ref _lastPacketChangeTs, tickEndTs);
                    }
                }
            }
            else
            {
                if (_wasConnected)
                {
                    _wasConnected = false;
                    _disconnectStartTs = tickEndTs;
                    _disconnectAnomalyFired = false;
                    Interlocked.Increment(ref _disconnectEvents);
                    RecordEvent("XInput", string.Format("Gamepad DISCONNECTED (err={0}, prevSlot=#{1}, lastPkt={2})", xinputErr, _lastSlotIndex, _lastPacketNumber));
                }
                else if (_everConnected && _disconnectStartTs > 0 && !_disconnectAnomalyFired)
                {
                    double downMs = (tickEndTs - _disconnectStartTs) * _ticksToMs;
                    if (downMs >= StallThresholdMs)
                    {
                        _disconnectAnomalyFired = true;
                        string msg = string.Format("Gamepad disconnected for >= {0:0}ms (err={1}, hud={2})", downMs, xinputErr, _hudDetected);
                        RecordEvent("XInput", msg);
                        TriggerAnomalyDump("gamepad_disconnect", msg, false);
                    }
                }
            }
            _lastXInputErr = xinputErr;
            _lastSlotIndex = slotIndex;

            // Track vJoy health
            _lastVJoyDeviceId = vjoyDeviceId;
            if (vjoyStatusCode >= 0) _lastVJoyStatusCode = vjoyStatusCode;
            if (!string.IsNullOrEmpty(vjoyApplyMode)) _vjoyApplyMode = vjoyApplyMode;
            _lastPaused = isPaused;

            if (!vjoyOk)
            {
                Interlocked.Increment(ref _vjoyFailTicks);
                if (_lastVJoyOk)
                {
                    _lastVJoyOk = false;
                    _vjoyFailStartTs = tickEndTs;
                    _vjoyAnomalyFired = false;
                    RecordEvent("VJoy", string.Format("ApplyState FAILED (dev={0}, status={1}, mode={2})", vjoyDeviceId, (VjdStatus)vjoyStatusCode, _vjoyApplyMode));
                }
                else if (!_vjoyAnomalyFired && _vjoyFailStartTs > 0)
                {
                    double failMs = (tickEndTs - _vjoyFailStartTs) * _ticksToMs;
                    if (failMs >= StallThresholdMs)
                    {
                        _vjoyAnomalyFired = true;
                        string msg = string.Format("vJoy ApplyState failing for >= {0:0}ms (dev={1}, status={2})", failMs, vjoyDeviceId, (VjdStatus)vjoyStatusCode);
                        RecordEvent("VJoy", msg);
                        TriggerAnomalyDump("vjoy_fault", msg, false);
                    }
                }
            }
            else if (!_lastVJoyOk)
            {
                double failMs = (_vjoyFailStartTs > 0) ? (tickEndTs - _vjoyFailStartTs) * _ticksToMs : 0.0;
                _lastVJoyOk = true;
                _vjoyFailStartTs = 0;
                _vjoyAnomalyFired = false;
                RecordEvent("VJoy", string.Format("vJoy output RECOVERED after {0:0}ms (dev={1})", failMs, vjoyDeviceId));
            }

            // Sample telemetry ring buffer at 10 Hz (every 100ms)
            if ((tickEndTs - _lastTelemetrySampleTs) * _ticksToMs >= 100.0)
            {
                _lastTelemetrySampleTs = tickEndTs;
                int idx = _telemetryWriteIdx % TelemetryCapacity;
                long pktAgeMs = (long)((tickEndTs - Interlocked.Read(ref _lastPacketChangeTs)) * _ticksToMs);
                if (pktAgeMs < 0) pktAgeMs = 0;
                if (pktAgeMs > int.MaxValue) pktAgeMs = int.MaxValue;

                _telemetry[idx].Valid = true;
                _telemetry[idx].MonoMs = GetMonoMs(tickEndTs);
                _telemetry[idx].TotalTicks = totalTicks;
                _telemetry[idx].MaxTickMsInWindow = _windowMaxTickMs;
                _telemetry[idx].WindowTicks = _windowTickCount;
                _telemetry[idx].Connected = connected;
                _telemetry[idx].XInputErr = xinputErr;
                _telemetry[idx].PacketNumber = packetNumber;
                _telemetry[idx].PacketAgeMs = (int)pktAgeMs;
                _telemetry[idx].Lx = ToScaledShort(lx);
                _telemetry[idx].Ly = ToScaledShort(ly);
                _telemetry[idx].Rx = ToScaledShort(rx);
                _telemetry[idx].Ry = ToScaledShort(ry);
                _telemetry[idx].VJoyOk = vjoyOk;
                _telemetry[idx].VJoyDeviceId = vjoyDeviceId;
                _telemetry[idx].IsPaused = isPaused;
                _telemetry[idx].HudDetected = _hudDetected;
                _telemetry[idx].OverlayVisible = _overlayVisible;
                _telemetry[idx].FgPid = _lastFgPid;

                _telemetryWriteIdx++;
                _windowTickCount = 0;
                _windowMaxTickMs = 0;
            }
        }

        /// <summary>
        /// Lightweight foreground-window change tracker called from watchdog (every 250ms).
        /// Does ZERO process lookups or string allocations while foreground HWND stays unchanged.
        /// </summary>
        private void PollForegroundWindow()
        {
            try
            {
                IntPtr fg = GetForegroundWindow();
                if (fg == _lastFgHwnd) return;

                string prevProc = _lastFgProcess;
                uint prevPid = _lastFgPid;
                _lastFgHwnd = fg;

                uint pid = 0;
                string procName = "<none>";
                string title = "";

                if (fg != IntPtr.Zero)
                {
                    GetWindowThreadProcessId(fg, out pid);
                    _fgTitleScratch.Length = 0;
                    int len = GetWindowText(fg, _fgTitleScratch, _fgTitleScratch.Capacity);
                    if (len > 0) title = _fgTitleScratch.ToString();

                    if (pid == _ownPid)
                    {
                        procName = "GamepadToHotas";
                    }
                    else if (pid != 0)
                    {
                        try
                        {
                            using (var p = Process.GetProcessById((int)pid))
                            {
                                procName = p.ProcessName;
                            }
                        }
                        catch
                        {
                            procName = "PID:" + pid;
                        }
                    }
                }

                _lastFgPid = pid;
                _lastFgProcess = procName;
                _lastFgTitle = title;

                long nowTs = Stopwatch.GetTimestamp();
                long lastOvOp = Interlocked.Read(ref _lastOverlayWindowOpTs);
                double sinceOvMs = (lastOvOp > 0) ? (nowTs - lastOvOp) * _ticksToMs : 999999.0;
                string ovHint = (sinceOvMs <= 1000.0)
                    ? string.Format(" [overlayOp={0} {1:0}ms ago]", _lastOverlayWindowOp, sinceOvMs)
                    : "";

                if (!string.IsNullOrEmpty(prevProc))
                {
                    RecordEvent("Focus", string.Format("{0}({1}) -> {2}({3}) \"{4}\" (hud={5}){6}",
                        prevProc, prevPid, procName, pid, Truncate(title, 48), _hudDetected, ovHint));
                }
                else
                {
                    RecordEvent("Focus", string.Format("Initial FG: {0}({1}) \"{2}\"", procName, pid, Truncate(title, 48)));
                }
            }
            catch
            {
                // Ignore transient desktop / UAC transition errors
            }
        }

        private void OnWatchdogTick(object state)
        {
            if (_disposed) return;

            PollForegroundWindow();

            long nowTs = Stopwatch.GetTimestamp();
            long lastTickTs = Interlocked.Read(ref _lastWorkerTickTs);
            double sinceLastTickMs = (nowTs - lastTickTs) * _ticksToMs;

            if (sinceLastTickMs >= StallThresholdMs)
            {
                if (Interlocked.CompareExchange(ref _watchdogStallActive, 1, 0) == 0)
                {
                    Interlocked.Increment(ref _stallCount500ms);
                    string msg = string.Format("Watchdog detected WorkerLoop silent for {0:0}ms (totalTicks={1})",
                        sinceLastTickMs, Interlocked.Read(ref _totalWorkerTicks));
                    RecordEvent("Watchdog", msg);
                    TriggerAnomalyDump("watchdog_worker_hang", msg, false);
                }
            }
            else if (Interlocked.CompareExchange(ref _watchdogStallActive, 0, 1) == 1)
            {
                RecordEvent("Watchdog", "WorkerLoop resumed after watchdog stall");
            }
        }

        public string SaveManualDump(string reasonTag)
        {
            string tag = string.IsNullOrEmpty(reasonTag) ? "manual" : SanitizeTag(reasonTag);
            RecordEvent("Manual", "User requested diagnostic dump (" + tag + ")");
            return WriteDumpNow(tag, "Manual diagnostic snapshot requested by user");
        }

        public void SaveManualDumpAsync(string reasonTag, Action<string> onCompleted)
        {
            string tag = string.IsNullOrEmpty(reasonTag) ? "manual" : SanitizeTag(reasonTag);
            RecordEvent("Manual", "User requested diagnostic dump (" + tag + ")");
            ThreadPool.QueueUserWorkItem(delegate
            {
                string path = WriteDumpNow(tag, "Manual diagnostic snapshot requested by user");
                if (onCompleted != null)
                {
                    try { onCompleted(path); } catch { }
                }
            });
        }

        private void TriggerAnomalyDump(string reasonTag, string summary, bool bypassCooldown)
        {
            Interlocked.Increment(ref _sessionAnomalyCount);
            _lastAnomalySummary = summary;
            if (!_autoDumpEnabled) return;

            long nowTs = Stopwatch.GetTimestamp();
            long prevDumpTs = Interlocked.Read(ref _lastAutoDumpTs);
            if (!bypassCooldown && prevDumpTs > 0 && ((nowTs - prevDumpTs) * _ticksToMs) < (AutoDumpCooldownSec * 1000.0))
            {
                return;
            }
            Interlocked.Exchange(ref _lastAutoDumpTs, nowTs);

            ThreadPool.QueueUserWorkItem(delegate
            {
                WriteDumpNow(reasonTag, summary);
            });
        }

        private string WriteDumpNow(string reasonTag, string summary)
        {
            if (Interlocked.CompareExchange(ref _dumpInProgress, 1, 0) != 0)
            {
                return _lastDumpPath;
            }

            try
            {
                if (!Directory.Exists(_diagDir))
                {
                    Directory.CreateDirectory(_diagDir);
                }

                string fileName = string.Format("diag_{0}_{1}.log",
                    DateTime.Now.ToString("yyyyMMdd_HHmmss"),
                    SanitizeTag(reasonTag));
                string fullPath = Path.Combine(_diagDir, fileName);

                string report = BuildReportText(reasonTag, summary);
                File.WriteAllText(fullPath, report, Encoding.UTF8);
                _lastDumpPath = fullPath;

                CleanupOldLogs();
                return fullPath;
            }
            catch
            {
                return null;
            }
            finally
            {
                Interlocked.Exchange(ref _dumpInProgress, 0);
            }
        }

        public string BuildReportText(string reasonTag, string summary)
        {
            long nowTs = Stopwatch.GetTimestamp();
            DateTime nowLocal = DateTime.Now;
            DateTime nowUtc = DateTime.UtcNow;
            double uptimeSec = (nowTs - _startTimestamp) * _ticksToMs / 1000.0;
            double workerAgeMs = (nowTs - Interlocked.Read(ref _lastWorkerTickTs)) * _ticksToMs;
            double pktAgeMs = (nowTs - Interlocked.Read(ref _lastPacketChangeTs)) * _ticksToMs;

            var sb = new StringBuilder(8192);
            sb.AppendLine("========================================================================");
            sb.AppendLine("GamepadToHotas Diagnostic Snapshot (" + AppVersion.Current + ")");
            sb.AppendLine("========================================================================");
            sb.AppendFormat("LocalTime       : {0:yyyy-MM-dd HH:mm:ss.fff} (UTC {1:yyyy-MM-dd HH:mm:ss.fff})", nowLocal, nowUtc).AppendLine();
            sb.AppendFormat("Reason          : {0}", reasonTag).AppendLine();
            sb.AppendFormat("Summary         : {0}", summary ?? "").AppendLine();
            sb.AppendFormat("Uptime          : {0:0.0}s | PID={1}", uptimeSec, _ownPid).AppendLine();
            sb.AppendFormat("ActiveProfile   : {0}", _activeProfileId).AppendLine();

            try
            {
                using (var proc = Process.GetCurrentProcess())
                {
                    uint gdi = GetGuiResources(proc.Handle, GR_GDIOBJECTS);
                    uint usr = GetGuiResources(proc.Handle, GR_USEROBJECTS);
                    sb.AppendFormat("ProcessStats    : WorkingSet={0:0.0}MB | ManagedHeap={1:0.0}MB | GC(0/1/2)={2}/{3}/{4} | GDI={5} | USER={6} | Handles={7}",
                        proc.WorkingSet64 / (1024.0 * 1024.0),
                        GC.GetTotalMemory(false) / (1024.0 * 1024.0),
                        GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2),
                        gdi, usr, proc.HandleCount).AppendLine();
                }
            }
            catch { }

            sb.AppendLine();
            sb.AppendLine("[Current Pipeline Health]");
            sb.AppendFormat("WorkerLoop      : TotalTicks={0} | LastTickAge={1:0.0}ms | MaxTickMs={2:0.0}ms | Hitches(>=50ms)={3} | Stalls(>=500ms)={4}",
                Interlocked.Read(ref _totalWorkerTicks),
                workerAgeMs,
                _maxObservedTickMs,
                Interlocked.Read(ref _hitchCount50ms),
                Interlocked.Read(ref _stallCount500ms)).AppendLine();
            sb.AppendFormat("Gamepad/XInput  : Connected={0} | Slot=#{1} | LastErr={2} | PacketNum={3} | LastPacketChange={4:0}ms ago | Disconnects={5}",
                _wasConnected, _lastSlotIndex, _lastXInputErr, _lastPacketNumber, pktAgeMs, Interlocked.Read(ref _disconnectEvents)).AppendLine();
            sb.AppendFormat("Bridge/vJoy     : IsPaused={0} | vJoyDev=#{1} | vJoyOk={2} | Status={3} | Mode={4} | FailTicks={5} | Reacquires={6}",
                _lastPaused, _lastVJoyDeviceId, _lastVJoyOk, (VjdStatus)_lastVJoyStatusCode, _vjoyApplyMode,
                Interlocked.Read(ref _vjoyFailTicks), Interlocked.Read(ref _vjoyReacquireCount)).AppendLine();
            sb.AppendFormat("Overlay/HUD     : Mode={0} | Visible={1} | HudDetected={2} | LastOverlayOp={3}",
                _overlayMode, _overlayVisible, _hudDetected, _lastOverlayWindowOp).AppendLine();
            sb.AppendFormat("ForegroundWin   : {0} (PID={1}) \"{2}\"", _lastFgProcess, _lastFgPid, _lastFgTitle).AppendLine();
            sb.AppendFormat("SessionAnomalies: {0}", SessionAnomalyCount).AppendLine();

            sb.AppendLine();
            sb.AppendLine("[Recent Events (oldest -> newest)]");
            DiagEvent[] evCopy;
            int evTotal;
            lock (_eventLock)
            {
                evCopy = (DiagEvent[])_events.Clone();
                evTotal = _eventWriteIdx;
            }
            int evCount = Math.Min(evTotal, EventCapacity);
            int evStart = (evTotal > EventCapacity) ? (evTotal % EventCapacity) : 0;
            for (int i = 0; i < evCount; i++)
            {
                DiagEvent ev = evCopy[(evStart + i) % EventCapacity];
                if (!ev.Valid) continue;
                sb.AppendFormat("  {0:HH:mm:ss.fff} (+{1,9}ms) [{2,-9}] {3}",
                    ev.UtcTime.ToLocalTime(), ev.MonoMs, ev.Category, ev.Message).AppendLine();
            }

            sb.AppendLine();
            sb.AppendLine("[Recent 10Hz Telemetry (~12.8s history: monoMs | ticks/maxMs | conn/err/pkt/pktAge | L(x,y) R(x,y) | vJoy/paused/hud/ov | fgPid)]");
            int telTotal = _telemetryWriteIdx;
            int telCount = Math.Min(telTotal, TelemetryCapacity);
            int telStart = (telTotal > TelemetryCapacity) ? (telTotal % TelemetryCapacity) : 0;
            for (int i = 0; i < telCount; i++)
            {
                TelemetrySample s = _telemetry[(telStart + i) % TelemetryCapacity];
                if (!s.Valid) continue;
                sb.AppendFormat("  +{0,9}ms | {1,2}t/{2,4}ms | conn={3} err={4} pkt={5} age={6,5}ms | L({7,5},{8,5}) R({9,5},{10,5}) | vJoy={11} pause={12} hud={13} ov={14} | fg={15}",
                    s.MonoMs,
                    s.WindowTicks,
                    s.MaxTickMsInWindow,
                    s.Connected ? 1 : 0,
                    s.XInputErr,
                    s.PacketNumber,
                    s.PacketAgeMs,
                    s.Lx, s.Ly, s.Rx, s.Ry,
                    s.VJoyOk ? 1 : 0,
                    s.IsPaused ? 1 : 0,
                    s.HudDetected ? 1 : 0,
                    s.OverlayVisible ? 1 : 0,
                    s.FgPid).AppendLine();
            }

            return sb.ToString();
        }

        private void CleanupOldLogs()
        {
            try
            {
                string[] files = Directory.GetFiles(_diagDir, "diag_*.log");
                if (files.Length <= MaxLogFilesToKeep) return;
                Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                int toDelete = files.Length - MaxLogFilesToKeep;
                for (int i = 0; i < toDelete; i++)
                {
                    try { File.Delete(files[i]); } catch { }
                }
            }
            catch { }
        }

        private long GetMonoMs(long timestamp)
        {
            return (long)((timestamp - _startTimestamp) * _ticksToMs);
        }

        private static short ToScaledShort(double v)
        {
            if (v < -1.0) v = -1.0;
            if (v > 1.0) v = 1.0;
            return (short)Math.Round(v * 1000.0);
        }

        private static string Truncate(string s, int maxLen)
        {
            if (string.IsNullOrEmpty(s)) return "";
            if (s.Length <= maxLen) return s;
            return s.Substring(0, maxLen - 3) + "...";
        }

        private static string SanitizeTag(string tag)
        {
            if (string.IsNullOrEmpty(tag)) return "diag";
            var sb = new StringBuilder(tag.Length);
            for (int i = 0; i < tag.Length; i++)
            {
                char c = tag[i];
                if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '-')
                {
                    sb.Append(c);
                }
                else
                {
                    sb.Append('_');
                }
            }
            return sb.Length > 0 ? sb.ToString() : "diag";
        }

        public void Dispose()
        {
            _disposed = true;
            if (_watchdogTimer != null)
            {
                try { _watchdogTimer.Dispose(); } catch { }
                _watchdogTimer = null;
            }
        }
    }
}
