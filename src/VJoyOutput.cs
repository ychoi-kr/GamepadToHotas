using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace GamepadToHotas
{
    public enum VjdStatus : int
    {
        VJD_STAT_OWN = 0,  // Owned by this application
        VJD_STAT_FREE = 1, // Free to be acquired
        VJD_STAT_BUSY = 2, // Owned by another application
        VJD_STAT_MISS = 3, // Missing / Not configured
        VJD_STAT_UNKN = 4  // Unknown / Error
    }

    public class VJoyStateSnapshot
    {
        public Dictionary<string, int> Axes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        public bool[] Buttons = new bool[32]; // 0-indexed for Buttons 1..32
        public int[] ContPovs = new int[4] { -1, -1, -1, -1 }; // -1 = neutral, 0..35900 = hundredths of degree
    }

    /// <summary>
    /// Wraps BrunnerInnovation/vJoy's `vJoyInterface.dll` and `vJoyConfig.exe`.
    /// Synchronizes all P/Invoke calls across threads and uses single-IOCTL atomic `UpdateVJD`
    /// (with automatic fallback and self-healing re-acquire) to minimize driver load and prevent handle corruption.
    /// </summary>
    public class VJoyOutput : IDisposable
    {
        public const int AXIS_MIN = 0x1;
        public const int AXIS_MID = 0x4000; // 16384
        public const int AXIS_MAX = 0x8000; // 32768

        public static readonly Dictionary<string, uint> HidUsageMap = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase)
        {
            { "X",   0x30 },
            { "Y",   0x31 },
            { "Z",   0x32 },
            { "Rx",  0x33 },
            { "Ry",  0x34 },
            { "Rz",  0x35 },
            { "Sl0", 0x36 },
            { "Sl1", 0x37 }
        };

        /// <summary>
        /// Exact binary layout of vJoy `JOYSTICK_POSITION_V2` (verified against vJoyInterfaceWrap.dll v2.2.2.0,
        /// binary-compatible with v2.1.8+ where `Buttons` starts at offset 76).
        /// </summary>
        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        private struct JOYSTICK_POSITION_V2
        {
            public byte bDevice;        // offset 0
            public int Throttle;        // offset 4
            public int Rudder;          // offset 8
            public int Aileron;         // offset 12
            public int AxisX;           // offset 16
            public int AxisY;           // offset 20
            public int AxisZ;           // offset 24
            public int AxisXRot;        // offset 28
            public int AxisYRot;        // offset 32
            public int AxisZRot;        // offset 36
            public int Slider;          // offset 40
            public int Dial;            // offset 44
            public int Wheel;           // offset 48
            public int Accelerator;     // offset 52
            public int Brake;           // offset 56
            public int Clutch;          // offset 60
            public int Steering;        // offset 64
            public int AxisVX;          // offset 68
            public int AxisVY;          // offset 72
            public uint Buttons;        // offset 76 (buttons 1..32)
            public uint bHats;          // offset 80 (POV 1)
            public uint bHatsEx1;       // offset 84 (POV 2)
            public uint bHatsEx2;       // offset 88 (POV 3)
            public uint bHatsEx3;       // offset 92 (POV 4)
            public uint ButtonsEx1;     // offset 96 (buttons 33..64)
            public uint ButtonsEx2;     // offset 100 (buttons 65..96)
            public uint ButtonsEx3;     // offset 104 (buttons 97..128)
            public int AxisVZ;          // offset 108
            public int AxisVBRX;        // offset 112
            public int AxisVBRY;        // offset 116
            public int AxisVBRZ;        // offset 120
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetDllDirectory(string lpPathName);

        [DllImport("vJoyInterface.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern bool vJoyEnabled();

        [DllImport("vJoyInterface.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int GetVJDStatus(uint rID);

        [DllImport("vJoyInterface.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int GetVJDButtonNumber(uint rID);

        [DllImport("vJoyInterface.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int GetVJDContPovNumber(uint rID);

        [DllImport("vJoyInterface.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern bool AcquireVJD(uint rID);

        [DllImport("vJoyInterface.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void RelinquishVJD(uint rID);

        [DllImport("vJoyInterface.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern bool ResetVJD(uint rID);

        [DllImport("vJoyInterface.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern bool UpdateVJD(uint rID, ref JOYSTICK_POSITION_V2 pData);

        [DllImport("vJoyInterface.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern bool SetAxis(int Value, uint rID, uint Axis);

        [DllImport("vJoyInterface.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern bool SetBtn(bool Value, uint rID, byte nBtn);

        [DllImport("vJoyInterface.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern bool SetContPov(int Value, uint rID, uint nPov);

        private readonly object _syncLock = new object();
        private volatile uint _acquiredDeviceId = 0;
        private volatile int _cachedButtonCount = 16;
        private volatile int _cachedContPovCount = 1;
        private volatile VjdStatus _lastKnownStatus = VjdStatus.VJD_STAT_UNKN;
        private volatile bool _useAtomicUpdate = true;
        private volatile int _consecutiveApplyFailures = 0;

        public static string VJoyFolder
        {
            get { return @"C:\Program Files\vJoy\x64"; }
        }

        static VJoyOutput()
        {
            if (Directory.Exists(VJoyFolder))
            {
                SetDllDirectory(VJoyFolder);
            }
        }

        public uint AcquiredDeviceId
        {
            get { return _acquiredDeviceId; }
        }

        public int CachedButtonCount
        {
            get { return _cachedButtonCount; }
        }

        public int CachedContPovCount
        {
            get { return _cachedContPovCount; }
        }

        public VjdStatus LastKnownStatus
        {
            get { return _lastKnownStatus; }
        }

        public int ConsecutiveApplyFailures
        {
            get { return _consecutiveApplyFailures; }
        }

        public string ApplyModeName
        {
            get { return _useAtomicUpdate ? "UpdateVJD" : "LegacySet"; }
        }

        public bool IsDriverEnabled()
        {
            lock (_syncLock)
            {
                try { return vJoyEnabled(); }
                catch { return false; }
            }
        }

        public VjdStatus GetDeviceStatus(uint deviceId)
        {
            lock (_syncLock)
            {
                return GetDeviceStatusUnsafe(deviceId);
            }
        }

        private VjdStatus GetDeviceStatusUnsafe(uint deviceId)
        {
            try
            {
                VjdStatus st = (VjdStatus)GetVJDStatus(deviceId);
                _lastKnownStatus = st;
                return st;
            }
            catch
            {
                _lastKnownStatus = VjdStatus.VJD_STAT_UNKN;
                return VjdStatus.VJD_STAT_UNKN;
            }
        }

        public int GetButtonCount(uint deviceId)
        {
            lock (_syncLock)
            {
                return GetButtonCountUnsafe(deviceId);
            }
        }

        private int GetButtonCountUnsafe(uint deviceId)
        {
            try
            {
                int n = GetVJDButtonNumber(deviceId);
                if (n >= 0) _cachedButtonCount = n;
                return n;
            }
            catch { return 0; }
        }

        public int GetContPovCount(uint deviceId)
        {
            lock (_syncLock)
            {
                return GetContPovCountUnsafe(deviceId);
            }
        }

        private int GetContPovCountUnsafe(uint deviceId)
        {
            try
            {
                int n = GetVJDContPovNumber(deviceId);
                if (n >= 0) _cachedContPovCount = n;
                return n;
            }
            catch { return 0; }
        }

        public bool Acquire(uint deviceId)
        {
            lock (_syncLock)
            {
                if (_acquiredDeviceId == deviceId) return true;
                return AcquireCoreUnsafe(deviceId);
            }
        }

        /// <summary>
        /// Forces a clean relinquish + re-acquire of the target vJoy device (used for self-healing
        /// when UpdateVJD / SetAxis reports failure after a driver reset or PnP event).
        /// </summary>
        public bool ForceReacquire(uint deviceId)
        {
            lock (_syncLock)
            {
                return AcquireCoreUnsafe(deviceId);
            }
        }

        private bool AcquireCoreUnsafe(uint deviceId)
        {
            RelinquishUnsafe();

            VjdStatus status = GetDeviceStatusUnsafe(deviceId);
            if (status == VjdStatus.VJD_STAT_OWN || status == VjdStatus.VJD_STAT_FREE)
            {
                bool ok = false;
                try { ok = AcquireVJD(deviceId); }
                catch { ok = false; }

                if (ok)
                {
                    _acquiredDeviceId = deviceId;
                    _consecutiveApplyFailures = 0;
                    _lastKnownStatus = VjdStatus.VJD_STAT_OWN;
                    GetButtonCountUnsafe(deviceId);
                    GetContPovCountUnsafe(deviceId);
                    ResetToNeutralUnsafe(deviceId);
                    return true;
                }
            }
            return false;
        }

        public void ResetToNeutral(uint deviceId)
        {
            lock (_syncLock)
            {
                ResetToNeutralUnsafe(deviceId);
            }
        }

        private void ResetToNeutralUnsafe(uint deviceId)
        {
            if (deviceId == 0) return;
            try
            {
                ResetVJD(deviceId);
                JOYSTICK_POSITION_V2 neutral = BuildNeutralPosition(deviceId);
                if (!_useAtomicUpdate || !TryUpdateVjdUnsafe(deviceId, ref neutral))
                {
                    foreach (var kvp in HidUsageMap)
                    {
                        SetAxis(AXIS_MID, deviceId, kvp.Value);
                    }
                    int maxBtns = Math.Max(0, Math.Min(32, _cachedButtonCount > 0 ? _cachedButtonCount : 16));
                    for (byte b = 1; b <= maxBtns; b++)
                    {
                        SetBtn(false, deviceId, b);
                    }
                    int maxPovs = Math.Max(0, Math.Min(4, _cachedContPovCount > 0 ? _cachedContPovCount : 1));
                    for (uint p = 1; p <= maxPovs; p++)
                    {
                        SetContPov(-1, deviceId, p);
                    }
                }
            }
            catch { }
        }

        public void Relinquish()
        {
            lock (_syncLock)
            {
                RelinquishUnsafe();
            }
        }

        private void RelinquishUnsafe()
        {
            if (_acquiredDeviceId != 0)
            {
                try
                {
                    ResetToNeutralUnsafe(_acquiredDeviceId);
                    RelinquishVJD(_acquiredDeviceId);
                }
                catch { }
                _acquiredDeviceId = 0;
            }
        }

        /// <summary>
        /// Feeds the entire virtual HOTAS state to vJoy in a single atomic UpdateVJD IOCTL.
        /// Returns true on success; false if vJoy rejected the write or device is not acquired.
        /// </summary>
        public bool ApplyState(VJoyStateSnapshot state)
        {
            if (state == null) return false;

            lock (_syncLock)
            {
                uint devId = _acquiredDeviceId;
                if (devId == 0)
                {
                    _consecutiveApplyFailures++;
                    return false;
                }

                bool ok = false;
                if (_useAtomicUpdate)
                {
                    JOYSTICK_POSITION_V2 pos = BuildPositionFromSnapshot(devId, state);
                    ok = TryUpdateVjdUnsafe(devId, ref pos);
                    if (!ok)
                    {
                        // Check whether UpdateVJD failed due to ownership loss vs API incompatibility
                        VjdStatus st = GetDeviceStatusUnsafe(devId);
                        if (st == VjdStatus.VJD_STAT_OWN)
                        {
                            // Ownership intact — fall back to per-control calls just in case UpdateVJD rejected struct
                            ok = ApplyLegacyUnsafe(devId, state);
                            if (ok)
                            {
                                _useAtomicUpdate = false;
                            }
                        }
                    }
                }
                else
                {
                    ok = ApplyLegacyUnsafe(devId, state);
                }

                if (ok)
                {
                    _consecutiveApplyFailures = 0;
                    return true;
                }

                _consecutiveApplyFailures++;
                GetDeviceStatusUnsafe(devId);
                return false;
            }
        }

        private bool TryUpdateVjdUnsafe(uint deviceId, ref JOYSTICK_POSITION_V2 pos)
        {
            try
            {
                return UpdateVJD(deviceId, ref pos);
            }
            catch (EntryPointNotFoundException)
            {
                _useAtomicUpdate = false;
                return false;
            }
            catch
            {
                return false;
            }
        }

        private bool ApplyLegacyUnsafe(uint devId, VJoyStateSnapshot state)
        {
            bool allAxesOk = true;
            foreach (var kvp in state.Axes)
            {
                uint usage;
                if (HidUsageMap.TryGetValue(kvp.Key, out usage))
                {
                    if (!SetAxis(kvp.Value, devId, usage))
                    {
                        allAxesOk = false;
                    }
                }
            }

            int maxBtns = Math.Max(0, Math.Min(state.Buttons.Length, _cachedButtonCount > 0 ? _cachedButtonCount : 16));
            for (int i = 0; i < maxBtns; i++)
            {
                SetBtn(state.Buttons[i], devId, (byte)(i + 1));
            }

            int maxPovs = Math.Max(0, Math.Min(state.ContPovs.Length, _cachedContPovCount > 0 ? _cachedContPovCount : 1));
            for (int p = 0; p < maxPovs; p++)
            {
                SetContPov(state.ContPovs[p], devId, (uint)(p + 1));
            }

            return allAxesOk;
        }

        private static JOYSTICK_POSITION_V2 BuildNeutralPosition(uint deviceId)
        {
            var pos = new JOYSTICK_POSITION_V2();
            pos.bDevice = (byte)deviceId;
            pos.AxisX = AXIS_MID;
            pos.AxisY = AXIS_MID;
            pos.AxisZ = AXIS_MID;
            pos.AxisXRot = AXIS_MID;
            pos.AxisYRot = AXIS_MID;
            pos.AxisZRot = AXIS_MID;
            pos.Slider = AXIS_MID;
            pos.Dial = AXIS_MID;
            pos.Buttons = 0;
            pos.bHats = 0xFFFFFFFFu;
            pos.bHatsEx1 = 0xFFFFFFFFu;
            pos.bHatsEx2 = 0xFFFFFFFFu;
            pos.bHatsEx3 = 0xFFFFFFFFu;
            return pos;
        }

        private static JOYSTICK_POSITION_V2 BuildPositionFromSnapshot(uint deviceId, VJoyStateSnapshot state)
        {
            var pos = BuildNeutralPosition(deviceId);

            int val;
            if (state.Axes.TryGetValue("X", out val)) pos.AxisX = val;
            if (state.Axes.TryGetValue("Y", out val)) pos.AxisY = val;
            if (state.Axes.TryGetValue("Z", out val)) pos.AxisZ = val;
            if (state.Axes.TryGetValue("Rx", out val)) pos.AxisXRot = val;
            if (state.Axes.TryGetValue("Ry", out val)) pos.AxisYRot = val;
            if (state.Axes.TryGetValue("Rz", out val)) pos.AxisZRot = val;
            if (state.Axes.TryGetValue("Sl0", out val)) pos.Slider = val;
            if (state.Axes.TryGetValue("Sl1", out val)) pos.Dial = val;

            uint btnMask = 0;
            int btnLen = Math.Min(32, state.Buttons.Length);
            for (int i = 0; i < btnLen; i++)
            {
                if (state.Buttons[i])
                {
                    btnMask |= (1u << i);
                }
            }
            pos.Buttons = btnMask;

            if (state.ContPovs.Length > 0) pos.bHats = unchecked((uint)state.ContPovs[0]);
            if (state.ContPovs.Length > 1) pos.bHatsEx1 = unchecked((uint)state.ContPovs[1]);
            if (state.ContPovs.Length > 2) pos.bHatsEx2 = unchecked((uint)state.ContPovs[2]);
            if (state.ContPovs.Length > 3) pos.bHatsEx3 = unchecked((uint)state.ContPovs[3]);

            return pos;
        }

        /// <summary>
        /// Checks if the target vJoy device meets the profile's requirements (buttons, POVs, axes).
        /// </summary>
        public bool MeetsProfileRequirements(VJoyTargetConfig cfg)
        {
            lock (_syncLock)
            {
                VjdStatus st = GetDeviceStatusUnsafe(cfg.deviceId);
                if (st != VjdStatus.VJD_STAT_FREE && st != VjdStatus.VJD_STAT_OWN)
                    return false;

                int btns = GetButtonCountUnsafe(cfg.deviceId);
                int povs = GetContPovCountUnsafe(cfg.deviceId);
                return btns >= cfg.requiredButtons && povs >= cfg.requiredContPovs;
            }
        }

        /// <summary>
        /// Queries full vJoy status once under a single lock (used by low-rate UI refresh).
        /// </summary>
        public void QueryStatusSummary(VJoyTargetConfig cfg, out VjdStatus status, out int buttons, out int povs, out bool meets)
        {
            lock (_syncLock)
            {
                status = GetDeviceStatusUnsafe(cfg.deviceId);
                buttons = GetButtonCountUnsafe(cfg.deviceId);
                povs = GetContPovCountUnsafe(cfg.deviceId);
                meets = (status == VjdStatus.VJD_STAT_FREE || status == VjdStatus.VJD_STAT_OWN)
                    && buttons >= cfg.requiredButtons
                    && povs >= cfg.requiredContPovs;
            }
        }

        /// <summary>
        /// Invokes `vJoyConfig.exe` (with Administrator elevation if required) to configure the virtual HOTAS device.
        /// Example command executed: `vJoyConfig.exe 1 -f -a X Y Z Rx Ry Rz Sl0 Sl1 -b 16 -p 1`
        /// </summary>
        public bool ConfigureDeviceForProfile(VJoyTargetConfig cfg, out string statusMessage)
        {
            string exePath = Path.Combine(VJoyFolder, "vJoyConfig.exe");
            if (!File.Exists(exePath))
            {
                statusMessage = "vJoyConfig.exe not found at " + exePath;
                return false;
            }

            Relinquish();

            string axesList = (cfg.requiredAxes != null && cfg.requiredAxes.Count > 0)
                ? string.Join(" ", cfg.requiredAxes.ToArray())
                : "X Y Z Rx Ry Rz Sl0 Sl1";

            string args = string.Format("{0} -f -a {1} -b {2} -p {3}",
                cfg.deviceId, axesList, cfg.requiredButtons, cfg.requiredContPovs);

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = args,
                    Verb = "runas", // Request UAC elevation so vJoy driver can re-enumerate PnP device
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                using (var proc = Process.Start(psi))
                {
                    if (proc != null)
                    {
                        proc.WaitForExit(10000);
                    }
                }

                System.Threading.Thread.Sleep(600);
                Acquire(cfg.deviceId);
                statusMessage = string.Format("Configured vJoy #{0}: {1} buttons, {2} POV, Axes [{3}]",
                    cfg.deviceId, GetButtonCount(cfg.deviceId), GetContPovCount(cfg.deviceId), axesList);
                return MeetsProfileRequirements(cfg);
            }
            catch (Exception ex)
            {
                statusMessage = "vJoyConfig execution canceled or failed: " + ex.Message;
                return false;
            }
        }

        public void Dispose()
        {
            Relinquish();
        }
    }
}
