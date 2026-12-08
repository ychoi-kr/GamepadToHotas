using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace GamepadToHotas
{
    public class MainForm : Form
    {
        private const int WM_HOTKEY = 0x0312;
        private const int HOTKEY_OVERLAY_TOGGLE = 0x4754;
        private const int HOTKEY_DIAG_DUMP = 0x4755;
        private const uint MOD_CONTROL = 0x0002;
        private const uint MOD_SHIFT = 0x0004;

        [DllImport("user32.dll")]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll")]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        [DllImport("winmm.dll")]
        private static extern uint timeBeginPeriod(uint uPeriod);

        [DllImport("winmm.dll")]
        private static extern uint timeEndPeriod(uint uPeriod);

        private readonly string _profilesDir;
        private readonly string _overlaySettingsPath;
        private List<ControllerProfile> _profiles = new List<ControllerProfile>();
        private volatile ControllerProfile _currentProfile;

        private readonly XInputProvider _xinputProvider = new XInputProvider();
        private readonly WinMMInputProvider _winmmProvider = new WinMMInputProvider();
        private readonly VJoyOutput _vjoy = new VJoyOutput();
        private readonly MappingEngine _engine = new MappingEngine();
        private readonly DiagnosticsMonitor _diag;
        private readonly bool _ownsDiag;

        private volatile NormalizedControllerState _latestInput = new NormalizedControllerState();
        private volatile VJoyStateSnapshot _latestOutput = new VJoyStateSnapshot();

        private Thread _workerThread;
        private volatile bool _running = true;

        // Cached vJoy UI status (refreshed at most 1 Hz so UI never competes with 250 Hz worker)
        private long _lastVJoyUiPollTs = 0;
        private volatile bool _vjoyUiRefreshNeeded = true;
        private VjdStatus _uiVJoyStatus = VjdStatus.VJD_STAT_UNKN;
        private int _uiVJoyButtons = 0;
        private int _uiVJoyPovs = 0;
        private bool _uiVJoyMeets = false;
        private volatile string _diagToastMessage = null;
        private long _diagToastUntilTs = 0;

        // Stick Overlay
        private OverlaySettings _overlaySettings;
        private StickOverlayForm _overlayForm;
        private readonly HelicopterHudDetector _hudDetector = new HelicopterHudDetector();
        private Thread _hudThread;
        private System.Windows.Forms.Timer _overlayTimer;
        private volatile bool _overlayManualVisible = false;
        private bool _overlayComboWasDown = false;
        private bool _suppressOverlayUiEvents = false;
        private bool _hotkeyRegistered = false;
        private bool _diagHotkeyRegistered = false;

        // UI Controls
        private ComboBox _cboProfiles;
        private Label _lblInputStatus;
        private Label _lblVJoyStatus;
        private Button _btnSaveDiag;
        private Button _btnAutoConfigureVJoy;
        private Button _btnTogglePause;
        private ComboBox _cboOverlayMode;
        private Button _btnOverlayToggleNow;
        private Button _btnOverlayMove;
        private ComboBox _cboOverlaySize;
        private ComboBox _cboOverlayOpacity;
        private CheckBox _chkOverlayTrail;
        private Button _btnOverlayResetPos;
        private Label _lblPulseBanner;
        private Panel _pnlAxesList;
        private FlowLayoutPanel _pnlButtonsGrid;
        private System.Windows.Forms.Timer _uiTimer;

        // Dynamic Axis UI rows
        private class AxisUiRow
        {
            public AxisRule Rule;
            public Label TitleLabel;
            public InstantAxisBar Bar;
            public Label ValueLabel;
            public CheckBox InvertCheck;
            public CheckBox GroundLatchCheck;
            public Button SoloBindMinusButton;
            public Button SoloBindPlusButton;
            public int LastPct = -1;
            public bool LastLatched = false;
        }

        /// <summary>
        /// Custom lightweight axis bar without the Win32 ProgressBar forward-fill animation delay.
        /// Repaints only when the value actually changes.
        /// </summary>
        private sealed class InstantAxisBar : Control
        {
            private static readonly SolidBrush BgBrush = new SolidBrush(Color.FromArgb(22, 25, 32));
            private static readonly SolidBrush FillBrush = new SolidBrush(Color.FromArgb(46, 184, 92));
            private static readonly Pen CenterTickPen = new Pen(Color.FromArgb(95, 110, 135), 1f);
            private static readonly Pen BorderPen = new Pen(Color.FromArgb(70, 80, 100), 1f);

            private int _minimum = VJoyOutput.AXIS_MIN;
            private int _maximum = VJoyOutput.AXIS_MAX;
            private int _value = VJoyOutput.AXIS_MID;

            public int Minimum
            {
                get { return _minimum; }
                set { _minimum = value; Invalidate(); }
            }

            public int Maximum
            {
                get { return _maximum; }
                set { _maximum = value; Invalidate(); }
            }

            public int Value
            {
                get { return _value; }
                set
                {
                    int clamped = Math.Max(_minimum, Math.Min(_maximum, value));
                    if (_value != clamped)
                    {
                        _value = clamped;
                        Invalidate();
                    }
                }
            }

            public InstantAxisBar()
            {
                SetStyle(
                    ControlStyles.UserPaint |
                    ControlStyles.AllPaintingInWmPaint |
                    ControlStyles.OptimizedDoubleBuffer |
                    ControlStyles.ResizeRedraw |
                    ControlStyles.Opaque,
                    true);
                TabStop = false;
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                int w = Width;
                int h = Height;

                g.FillRectangle(BgBrush, 0, 0, w, h);

                int range = _maximum - _minimum;
                if (range > 0 && w > 2 && h > 2)
                {
                    int innerMaxW = w - 2;
                    int fillW = (int)Math.Round(((double)(_value - _minimum) / range) * innerMaxW);
                    if (fillW > 0)
                    {
                        if (fillW > innerMaxW) fillW = innerMaxW;
                        g.FillRectangle(FillBrush, 1, 1, fillW, h - 2);
                    }

                    int midX = 1 + (innerMaxW / 2);
                    g.DrawLine(CenterTickPen, midX, 1, midX, h - 2);
                }

                g.DrawRectangle(BorderPen, 0, 0, w - 1, h - 1);
            }
        }

        private class ButtonUiCell
        {
            public ButtonRule Rule;
            public Button TriggerButton;
        }

        private readonly List<AxisUiRow> _axisRows = new List<AxisUiRow>();
        private readonly List<ButtonUiCell> _buttonCells = new List<ButtonUiCell>();

        public MainForm(DiagnosticsMonitor diag = null)
        {
            Text = "GamepadToHOTAS " + AppVersion.Current + " - Mode 2 Virtual HOTAS Bridge (vJoy)";
            Size = new Size(880, 764);
            MinimumSize = new Size(860, 704);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(24, 26, 32);
            ForeColor = Color.FromArgb(230, 234, 240);
            Font = new Font("Segoe UI", 9.5f, FontStyle.Regular);

            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            _ownsDiag = (diag == null);
            _diag = diag ?? new DiagnosticsMonitor(baseDir);
            _engine.PauseChanged += (paused, source, details) =>
            {
                _diag.RecordPauseChanged(paused, source, details);
            };

            _profilesDir = Path.Combine(baseDir, "profiles");
            if (!Directory.Exists(_profilesDir))
            {
                Directory.CreateDirectory(_profilesDir);
            }

            _overlaySettingsPath = Path.Combine(baseDir, "overlay_settings.json");
            _overlaySettings = OverlaySettings.LoadOrDefault(_overlaySettingsPath);

            BuildUi();
            InitializeOverlay();
            LoadProfiles();
            StartWorkerThread();
            _diag.StartWatchdog();

            _uiTimer = new System.Windows.Forms.Timer { Interval = 33 }; // ~30 FPS UI refresh
            _uiTimer.Tick += OnUiTimerTick;
            _uiTimer.Start();

            _overlayTimer = new System.Windows.Forms.Timer { Interval = 16 }; // ~60 FPS stick overlay refresh
            _overlayTimer.Tick += OnOverlayTimerTick;
            _overlayTimer.Start();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (!_hotkeyRegistered)
            {
                _hotkeyRegistered = RegisterHotKey(Handle, HOTKEY_OVERLAY_TOGGLE, MOD_CONTROL | MOD_SHIFT, (uint)Keys.O);
            }
            if (!_diagHotkeyRegistered)
            {
                _diagHotkeyRegistered = RegisterHotKey(Handle, HOTKEY_DIAG_DUMP, MOD_CONTROL | MOD_SHIFT, (uint)Keys.D);
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY)
            {
                int id = m.WParam.ToInt32();
                if (id == HOTKEY_OVERLAY_TOGGLE)
                {
                    ToggleOverlayByHotkey();
                    return;
                }
                if (id == HOTKEY_DIAG_DUMP)
                {
                    TriggerManualDiagDump("hotkey_ctrl_shift_d");
                    return;
                }
            }
            base.WndProc(ref m);
        }

        private void BuildUi()
        {
            // 1. Top Profile & Status Header
            var pnlHeader = new Panel
            {
                Dock = DockStyle.Top,
                Height = 128,
                Padding = new Padding(14),
                BackColor = Color.FromArgb(32, 35, 44)
            };

            var lblProfileTitle = new Label
            {
                Text = "Profile (profiles/*.json):",
                Location = new Point(14, 15),
                AutoSize = true,
                ForeColor = Color.FromArgb(160, 175, 195)
            };

            _cboProfiles = new ComboBox
            {
                Location = new Point(175, 11),
                Width = 410,
                DropDownStyle = ComboBoxStyle.DropDownList,
                BackColor = Color.FromArgb(45, 49, 62),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat
            };
            _cboProfiles.SelectedIndexChanged += (s, e) =>
            {
                if (_cboProfiles.SelectedIndex >= 0 && _cboProfiles.SelectedIndex < _profiles.Count)
                {
                    SelectProfile(_profiles[_cboProfiles.SelectedIndex]);
                }
            };

            var btnReload = CreateStyledButton("Reload JSON", new Point(595, 10), new Size(105, 28), Color.FromArgb(55, 62, 78));
            btnReload.Click += (s, e) => LoadProfiles();

            var btnOpenDir = CreateStyledButton("Open Folder", new Point(708, 10), new Size(105, 28), Color.FromArgb(55, 62, 78));
            btnOpenDir.Click += (s, e) =>
            {
                if (Directory.Exists(_profilesDir))
                    Process.Start("explorer.exe", _profilesDir);
            };

            _lblInputStatus = new Label
            {
                Text = "Gamepad: Scanning...",
                Location = new Point(14, 50),
                Size = new Size(400, 24),
                Font = new Font("Segoe UI Semibold", 10f, FontStyle.Bold),
                ForeColor = Color.FromArgb(120, 210, 150)
            };

            _btnTogglePause = CreateStyledButton(" Bridge Active (Back+Start to Pause)", new Point(425, 46), new Size(388, 28), Color.FromArgb(42, 95, 68));
            _btnTogglePause.Click += (s, e) =>
            {
                _engine.SetPaused(!_engine.IsPaused, "UIButton", null);
                UpdateStatusIndicators();
            };

            _lblVJoyStatus = new Label
            {
                Text = "vJoy Status: Checking...",
                Location = new Point(14, 86),
                Size = new Size(460, 24),
                Font = new Font("Segoe UI", 9.2f, FontStyle.Regular),
                ForeColor = Color.FromArgb(200, 210, 225)
            };

            _btnSaveDiag = CreateStyledButton("Save Diag", new Point(480, 82), new Size(118, 30), Color.FromArgb(52, 60, 76));
            _btnSaveDiag.Font = new Font("Segoe UI", 8.5f, FontStyle.Regular);
            _btnSaveDiag.Click += (s, e) =>
            {
                TriggerManualDiagDump("ui_button");
            };

            _btnAutoConfigureVJoy = CreateStyledButton("Auto-Configure vJoy #1 (16 Btn + POV + 8 Axes)", new Point(604, 82), new Size(209, 30), Color.FromArgb(180, 95, 35));
            _btnAutoConfigureVJoy.Click += OnAutoConfigureVJoyClick;

            pnlHeader.Controls.AddRange(new Control[]
            {
                lblProfileTitle, _cboProfiles, btnReload, btnOpenDir,
                _lblInputStatus, _btnTogglePause, _lblVJoyStatus, _btnSaveDiag, _btnAutoConfigureVJoy
            });

            // 2. Liftoff-style Stick Overlay Bar
            var pnlOverlayBar = new Panel
            {
                Dock = DockStyle.Top,
                Height = 42,
                BackColor = Color.FromArgb(26, 30, 39)
            };

            var lblOverlay = new Label
            {
                Text = "Overlay:",
                Location = new Point(14, 12),
                AutoSize = true,
                ForeColor = Color.FromArgb(160, 175, 195)
            };

            _cboOverlayMode = new ComboBox
            {
                Location = new Point(70, 8),
                Width = 220,
                DropDownStyle = ComboBoxStyle.DropDownList,
                BackColor = Color.FromArgb(45, 49, 62),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat
            };
            _cboOverlayMode.Items.AddRange(new object[]
            {
                "Auto (Wardogs Heli HUD)",
                "Follow Bridge (Back+Start)",
                "Manual (Back+R3 / Ctrl+Shift+O)",
                "Always On",
                "Off"
            });
            _cboOverlayMode.SelectedIndexChanged += (s, e) =>
            {
                if (_suppressOverlayUiEvents) return;
                switch (_cboOverlayMode.SelectedIndex)
                {
                    case 0: _overlaySettings.mode = OverlayMode.AutoHelicopterHud; break;
                    case 1: _overlaySettings.mode = OverlayMode.FollowBridge; break;
                    case 2:
                        _overlaySettings.mode = OverlayMode.ManualToggle;
                        _overlayManualVisible = true;
                        break;
                    case 3: _overlaySettings.mode = OverlayMode.AlwaysOn; break;
                    default: _overlaySettings.mode = OverlayMode.Off; break;
                }
                SaveOverlaySettingsSafe();
                UpdateOverlayStatusButton();
            };

            _btnOverlayToggleNow = CreateStyledButton("ON", new Point(296, 7), new Size(66, 26), Color.FromArgb(45, 95, 75));
            _btnOverlayToggleNow.Font = new Font("Segoe UI", 8.5f, FontStyle.Bold);
            _btnOverlayToggleNow.Click += (s, e) => ToggleOverlayByHotkey();

            _btnOverlayMove = CreateStyledButton("Move / Resize", new Point(368, 7), new Size(104, 26), Color.FromArgb(55, 62, 78));
            _btnOverlayMove.Font = new Font("Segoe UI", 8.5f, FontStyle.Regular);
            _btnOverlayMove.Click += (s, e) =>
            {
                if (_overlayForm == null) return;
                bool nextLocked = !_overlayForm.IsLocked;
                _overlayForm.SetLocked(nextLocked);
                UpdateOverlayMoveButton();
                UpdateOverlayStatusButton();
            };

            var lblOvSize = new Label
            {
                Text = "Size:",
                Location = new Point(480, 12),
                AutoSize = true,
                ForeColor = Color.FromArgb(160, 175, 195)
            };

            _cboOverlaySize = new ComboBox
            {
                Location = new Point(514, 8),
                Width = 72,
                DropDownStyle = ComboBoxStyle.DropDownList,
                BackColor = Color.FromArgb(45, 49, 62),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat
            };
            _cboOverlaySize.Items.AddRange(new object[] { "100px", "130px", "165px", "200px" });
            _cboOverlaySize.SelectedIndexChanged += (s, e) =>
            {
                if (_suppressOverlayUiEvents || _overlayForm == null) return;
                int[] sizes = { 100, 130, 165, 200 };
                int idx = _cboOverlaySize.SelectedIndex;
                if (idx >= 0 && idx < sizes.Length)
                {
                    _overlaySettings.boxSize = sizes[idx];
                    _overlayForm.ApplyGeometryFromSettings(false);
                    _overlayForm.ForceRedraw();
                    SaveOverlaySettingsSafe();
                }
            };

            var lblOvAlpha = new Label
            {
                Text = "Alpha:",
                Location = new Point(592, 12),
                AutoSize = true,
                ForeColor = Color.FromArgb(160, 175, 195)
            };

            _cboOverlayOpacity = new ComboBox
            {
                Location = new Point(634, 8),
                Width = 60,
                DropDownStyle = ComboBoxStyle.DropDownList,
                BackColor = Color.FromArgb(45, 49, 62),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat
            };
            _cboOverlayOpacity.Items.AddRange(new object[] { "50%", "75%", "90%", "100%" });
            _cboOverlayOpacity.SelectedIndexChanged += (s, e) =>
            {
                if (_suppressOverlayUiEvents || _overlayForm == null) return;
                double[] alphas = { 0.50, 0.75, 0.90, 1.00 };
                int idx = _cboOverlayOpacity.SelectedIndex;
                if (idx >= 0 && idx < alphas.Length)
                {
                    _overlaySettings.opacity = alphas[idx];
                    _overlayForm.ForceRedraw();
                    SaveOverlaySettingsSafe();
                }
            };

            _chkOverlayTrail = new CheckBox
            {
                Text = "Trail",
                Location = new Point(702, 10),
                Size = new Size(54, 22),
                ForeColor = Color.FromArgb(200, 210, 225)
            };
            _chkOverlayTrail.CheckedChanged += (s, e) =>
            {
                if (_suppressOverlayUiEvents || _overlayForm == null) return;
                _overlaySettings.showTrail = _chkOverlayTrail.Checked;
                _overlayForm.ForceRedraw();
                SaveOverlaySettingsSafe();
            };

            _btnOverlayResetPos = CreateStyledButton("Reset Pos", new Point(760, 7), new Size(79, 26), Color.FromArgb(55, 62, 78));
            _btnOverlayResetPos.Font = new Font("Segoe UI", 8.5f, FontStyle.Regular);
            _btnOverlayResetPos.Click += (s, e) =>
            {
                if (_overlayForm != null)
                {
                    _overlayForm.ResetToDefaultPosition(true);
                }
            };

            pnlOverlayBar.Controls.AddRange(new Control[]
            {
                lblOverlay, _cboOverlayMode, _btnOverlayToggleNow, _btnOverlayMove,
                lblOvSize, _cboOverlaySize, lblOvAlpha, _cboOverlayOpacity,
                _chkOverlayTrail, _btnOverlayResetPos
            });

            // 3. Solo Binding Helper Banner
            _lblPulseBanner = new Label
            {
                Dock = DockStyle.Top,
                Height = 36,
                TextAlign = ContentAlignment.MiddleCenter,
                Text = "💡 Tip: Click [Bind -] (Left/Down) or [Bind +] (Right/Up) below, then click the slot in Wardogs. (Click this banner anytime to stop pulsing)",
                BackColor = Color.FromArgb(40, 48, 66),
                ForeColor = Color.FromArgb(215, 228, 250),
                Font = new Font("Segoe UI", 9f, FontStyle.Regular),
                Cursor = Cursors.Hand
            };
            _lblPulseBanner.Click += (s, e) =>
            {
                if (_engine.HasActivePulse)
                {
                    _engine.CancelBindPulse();
                }
            };

            // 4. Main Content Container
            var pnlMain = new Panel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding(14),
                AutoScroll = true
            };

            var lblAxesHeader = new Label
            {
                Text = "MODE 2 AXES MAPPING (Real-time Output & Solo Bind Helper)",
                Location = new Point(14, 10),
                AutoSize = true,
                Font = new Font("Segoe UI Semibold", 10f, FontStyle.Bold),
                ForeColor = Color.FromArgb(140, 185, 255)
            };

            _pnlAxesList = new Panel
            {
                Location = new Point(14, 36),
                Size = new Size(825, 250),
                BackColor = Color.FromArgb(30, 33, 42),
                BorderStyle = BorderStyle.FixedSingle
            };

            var lblButtonsHeader = new Label
            {
                Text = "HOTAS BUTTONS & POV HAT (Click any button below to trigger a 3-second Solo Bind Pulse)",
                Location = new Point(14, 298),
                AutoSize = true,
                Font = new Font("Segoe UI Semibold", 10f, FontStyle.Bold),
                ForeColor = Color.FromArgb(140, 185, 255)
            };

            _pnlButtonsGrid = new FlowLayoutPanel
            {
                Location = new Point(14, 324),
                Size = new Size(825, 185),
                BackColor = Color.FromArgb(30, 33, 42),
                BorderStyle = BorderStyle.FixedSingle,
                Padding = new Padding(8),
                AutoScroll = true
            };

            pnlMain.Controls.AddRange(new Control[]
            {
                lblAxesHeader, _pnlAxesList,
                lblButtonsHeader, _pnlButtonsGrid
            });

            Controls.Add(pnlMain);
            Controls.Add(_lblPulseBanner);
            Controls.Add(pnlOverlayBar);
            Controls.Add(pnlHeader);
        }

        private void InitializeOverlay()
        {
            _overlayForm = new StickOverlayForm(_overlaySettings);
            _overlayForm.WindowOperationPerformed += (op) =>
            {
                _diag.SetOverlayState(_overlaySettings.mode, ComputeShouldShowOverlay(), op);
            };
            _overlayForm.SettingsChanged += () =>
            {
                SaveOverlaySettingsSafe();
                if (IsHandleCreated && !IsDisposed)
                {
                    SyncOverlayUiControls();
                }
            };
            SyncOverlayUiControls();
        }

        private void TriggerManualDiagDump(string reasonTag)
        {
            try { System.Media.SystemSounds.Asterisk.Play(); } catch { }
            _diag.SaveManualDumpAsync(reasonTag, (path) =>
            {
                string fileName = !string.IsNullOrEmpty(path) ? Path.GetFileName(path) : "failed";
                _diagToastMessage = string.Format("Diagnostic snapshot saved: diagnostics\\{0}  (Ctrl+Shift+D anytime)", fileName);
                _diagToastUntilTs = Stopwatch.GetTimestamp() + (Stopwatch.Frequency * 4L);
            });
        }

        private void SyncOverlayUiControls()
        {
            _suppressOverlayUiEvents = true;
            try
            {
                if (string.Equals(_overlaySettings.mode, OverlayMode.AutoHelicopterHud, StringComparison.OrdinalIgnoreCase))
                    _cboOverlayMode.SelectedIndex = 0;
                else if (string.Equals(_overlaySettings.mode, OverlayMode.FollowBridge, StringComparison.OrdinalIgnoreCase))
                    _cboOverlayMode.SelectedIndex = 1;
                else if (string.Equals(_overlaySettings.mode, OverlayMode.ManualToggle, StringComparison.OrdinalIgnoreCase))
                    _cboOverlayMode.SelectedIndex = 2;
                else if (string.Equals(_overlaySettings.mode, OverlayMode.AlwaysOn, StringComparison.OrdinalIgnoreCase))
                    _cboOverlayMode.SelectedIndex = 3;
                else
                    _cboOverlayMode.SelectedIndex = 4;

                int[] sizes = { 100, 130, 165, 200 };
                int bestSizeIdx = 1;
                int bestSizeDiff = int.MaxValue;
                for (int i = 0; i < sizes.Length; i++)
                {
                    int diff = Math.Abs(_overlaySettings.boxSize - sizes[i]);
                    if (diff < bestSizeDiff) { bestSizeDiff = diff; bestSizeIdx = i; }
                }
                _cboOverlaySize.SelectedIndex = bestSizeIdx;

                double[] alphas = { 0.50, 0.75, 0.90, 1.00 };
                int bestAlphaIdx = 2;
                double bestAlphaDiff = double.MaxValue;
                for (int i = 0; i < alphas.Length; i++)
                {
                    double diff = Math.Abs(_overlaySettings.opacity - alphas[i]);
                    if (diff < bestAlphaDiff) { bestAlphaDiff = diff; bestAlphaIdx = i; }
                }
                _cboOverlayOpacity.SelectedIndex = bestAlphaIdx;

                _chkOverlayTrail.Checked = _overlaySettings.showTrail;
                UpdateOverlayMoveButton();
                UpdateOverlayStatusButton();
            }
            finally
            {
                _suppressOverlayUiEvents = false;
            }
        }

        private void UpdateOverlayMoveButton()
        {
            if (_overlayForm == null || _btnOverlayMove == null) return;
            if (_overlayForm.IsLocked)
            {
                _btnOverlayMove.Text = "Move / Resize";
                _btnOverlayMove.BackColor = Color.FromArgb(55, 62, 78);
            }
            else
            {
                _btnOverlayMove.Text = "Lock Position";
                _btnOverlayMove.BackColor = Color.FromArgb(185, 115, 30);
            }
        }

        private bool ComputeShouldShowOverlay()
        {
            if (_overlayForm != null && !_overlayForm.IsLocked) return true;
            if (string.Equals(_overlaySettings.mode, OverlayMode.AutoHelicopterHud, StringComparison.OrdinalIgnoreCase)) return _hudDetector.IsHelicopterDetected;
            if (string.Equals(_overlaySettings.mode, OverlayMode.AlwaysOn, StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals(_overlaySettings.mode, OverlayMode.FollowBridge, StringComparison.OrdinalIgnoreCase)) return !_engine.IsPaused;
            if (string.Equals(_overlaySettings.mode, OverlayMode.ManualToggle, StringComparison.OrdinalIgnoreCase)) return _overlayManualVisible;
            return false;
        }

        private void UpdateOverlayStatusButton()
        {
            if (_btnOverlayToggleNow == null) return;
            bool visible = ComputeShouldShowOverlay();
            bool isAutoHud = string.Equals(_overlaySettings.mode, OverlayMode.AutoHelicopterHud, StringComparison.OrdinalIgnoreCase);

            if (isAutoHud)
            {
                if (visible)
                {
                    _btnOverlayToggleNow.Text = "HELI";
                    _btnOverlayToggleNow.BackColor = Color.FromArgb(42, 125, 82);
                }
                else
                {
                    _btnOverlayToggleNow.Text = "WAIT";
                    _btnOverlayToggleNow.BackColor = Color.FromArgb(62, 68, 82);
                }
            }
            else if (visible)
            {
                _btnOverlayToggleNow.Text = "ON";
                _btnOverlayToggleNow.BackColor = Color.FromArgb(42, 115, 78);
            }
            else
            {
                _btnOverlayToggleNow.Text = "OFF";
                _btnOverlayToggleNow.BackColor = Color.FromArgb(95, 55, 55);
            }
        }

        private void ToggleOverlayByHotkey()
        {
            if (string.Equals(_overlaySettings.mode, OverlayMode.ManualToggle, StringComparison.OrdinalIgnoreCase))
            {
                _overlayManualVisible = !_overlayManualVisible;
            }
            else
            {
                bool currentlyVisible = ComputeShouldShowOverlay();
                _overlayManualVisible = !currentlyVisible;
                _overlaySettings.mode = OverlayMode.ManualToggle;
                SaveOverlaySettingsSafe();
                SyncOverlayUiControls();
            }
            UpdateOverlayStatusButton();
        }

        private void SaveOverlaySettingsSafe()
        {
            try
            {
                if (_overlaySettings != null)
                {
                    _overlaySettings.Save(_overlaySettingsPath);
                }
            }
            catch { }
        }

        private Button CreateStyledButton(string text, Point location, Size size, Color backColor)
        {
            var btn = new Button
            {
                Text = text,
                Location = location,
                Size = size,
                BackColor = backColor,
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Cursor = Cursors.Hand
            };
            btn.FlatAppearance.BorderColor = Color.FromArgb(80, 90, 110);
            btn.FlatAppearance.BorderSize = 1;
            return btn;
        }

        private void LoadProfiles()
        {
            _profiles.Clear();
            _cboProfiles.Items.Clear();

            if (Directory.Exists(_profilesDir))
            {
                string[] files = Directory.GetFiles(_profilesDir, "*.json");
                if (files.Length == 0)
                {
                    try
                    {
                        string defaultPath = Path.Combine(_profilesDir, "gamesir_t3_lite_mode2.json");
                        var defProfile = ControllerProfile.CreateDefaultMode2Profile();
                        defProfile.SaveToFile(defaultPath);
                        files = new string[] { defaultPath };
                    }
                    catch { }
                }

                Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                foreach (string f in files)
                {
                    try
                    {
                        var p = ControllerProfile.LoadFromFile(f);
                        _profiles.Add(p);
                        _cboProfiles.Items.Add(string.Format("{0}  ({1})", p.displayName ?? p.profileId, Path.GetFileName(f)));
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show("Failed to load profile " + Path.GetFileName(f) + ":\n" + ex.Message,
                            "Profile Load Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                }
            }

            if (_profiles.Count > 0)
            {
                _cboProfiles.SelectedIndex = 0;
            }
        }

        private void SelectProfile(ControllerProfile profile)
        {
            _currentProfile = profile;
            _diag.SetProfileId(profile != null ? profile.profileId : "");
            if (profile != null && profile.vjoyTarget != null)
            {
                bool acquired = _vjoy.Acquire(profile.vjoyTarget.deviceId);
                _diag.RecordVJoyEvent(
                    string.Format("SelectProfile Acquire(#{0}) => {1} (status={2}, mode={3})",
                        profile.vjoyTarget.deviceId, acquired, _vjoy.LastKnownStatus, _vjoy.ApplyModeName),
                    false, (int)_vjoy.LastKnownStatus, _vjoy.ApplyModeName);
            }
            _vjoyUiRefreshNeeded = true;
            RebuildProfileUi();
            UpdateStatusIndicators();
        }

        private void RebuildProfileUi()
        {
            _pnlAxesList.Controls.Clear();
            _axisRows.Clear();
            _pnlButtonsGrid.Controls.Clear();
            _buttonCells.Clear();

            if (_currentProfile == null) return;

            int y = 10;
            if (_currentProfile.axes != null)
            {
                foreach (var axRule in _currentProfile.axes)
                {
                    var currentRule = axRule;
                    var lbl = new Label
                    {
                        Text = string.Format("{0}\n({1} ➔ vJoy {2})", currentRule.name, currentRule.source, currentRule.target),
                        Location = new Point(10, y),
                        Size = new Size(230, 34),
                        ForeColor = Color.FromArgb(220, 225, 235)
                    };

                    var bar = new InstantAxisBar
                    {
                        Location = new Point(242, y + 6),
                        Size = new Size(172, 20),
                        Minimum = VJoyOutput.AXIS_MIN,
                        Maximum = VJoyOutput.AXIS_MAX,
                        Value = VJoyOutput.AXIS_MID
                    };

                    var valLbl = new Label
                    {
                        Text = "50%",
                        Location = new Point(416, y + 6),
                        Size = new Size(74, 22),
                        TextAlign = ContentAlignment.MiddleRight,
                        ForeColor = Color.FromArgb(170, 200, 240)
                    };

                    var chkInvert = new CheckBox
                    {
                        Text = "Invert",
                        Checked = currentRule.invert,
                        Location = new Point(494, y + 6),
                        Size = new Size(58, 22),
                        ForeColor = Color.FromArgb(200, 205, 215)
                    };
                    chkInvert.CheckedChanged += (s, e) =>
                    {
                        currentRule.invert = chkInvert.Checked;
                        try { _currentProfile.SaveToFile(); } catch { }
                    };

                    var chkLatch = new CheckBox
                    {
                        Text = "Latch 0%",
                        Checked = currentRule.groundLatch,
                        Location = new Point(554, y + 6),
                        Size = new Size(76, 22),
                        ForeColor = Color.FromArgb(235, 205, 135)
                    };
                    chkLatch.CheckedChanged += (s, e) =>
                    {
                        currentRule.groundLatch = chkLatch.Checked;
                        _engine.SetAxisGroundLatched(currentRule.target, chkLatch.Checked);
                        try { _currentProfile.SaveToFile(); } catch { }
                    };

                    var btnMinus = CreateStyledButton("Bind - (Dn)", new Point(632, y + 3), new Size(90, 26), Color.FromArgb(50, 75, 120));
                    btnMinus.Font = new Font("Segoe UI", 8.2f, FontStyle.Regular);
                    btnMinus.Click += (s, e) =>
                    {
                        _engine.ScheduleAxisBindPulse(currentRule.target, currentRule.name, -1, 3.0, 7.5);
                    };

                    var btnPlus = CreateStyledButton("Bind + (Up)", new Point(726, y + 3), new Size(90, 26), Color.FromArgb(45, 95, 115));
                    btnPlus.Font = new Font("Segoe UI", 8.2f, FontStyle.Regular);
                    btnPlus.Click += (s, e) =>
                    {
                        _engine.ScheduleAxisBindPulse(currentRule.target, currentRule.name, 1, 3.0, 7.5);
                    };

                    _pnlAxesList.Controls.AddRange(new Control[] { lbl, bar, valLbl, chkInvert, chkLatch, btnMinus, btnPlus });
                    _axisRows.Add(new AxisUiRow
                    {
                        Rule = currentRule,
                        TitleLabel = lbl,
                        Bar = bar,
                        ValueLabel = valLbl,
                        InvertCheck = chkInvert,
                        GroundLatchCheck = chkLatch,
                        SoloBindMinusButton = btnMinus,
                        SoloBindPlusButton = btnPlus
                    });

                    y += 38;
                }
            }

            if (_currentProfile.buttons != null)
            {
                foreach (var bRule in _currentProfile.buttons)
                {
                    var currentBtn = bRule;
                    var btnCtrl = CreateStyledButton(
                        string.Format("Btn #{0}: {1}\n[{2}]", currentBtn.targetButton, currentBtn.label ?? currentBtn.source, currentBtn.source),
                        Point.Empty,
                        new Size(190, 44),
                        Color.FromArgb(44, 48, 60));
                    btnCtrl.Margin = new Padding(4);
                    btnCtrl.Font = new Font("Segoe UI", 8.5f, FontStyle.Regular);
                    btnCtrl.Click += (s, e) =>
                    {
                        _engine.ScheduleButtonBindPulse(currentBtn.targetButton, currentBtn.label ?? currentBtn.source, 3.0, 6.0);
                    };

                    _pnlButtonsGrid.Controls.Add(btnCtrl);
                    _buttonCells.Add(new ButtonUiCell
                    {
                        Rule = currentBtn,
                        TriggerButton = btnCtrl
                    });
                }
            }

            // Also add POV Bind Helpers if POV is configured
            if (_currentProfile.povs != null && _currentProfile.povs.Count > 0)
            {
                var pov = _currentProfile.povs[0];
                string[] dirs = { "Up", "Right", "Down", "Left" };
                int[] angles = { 0, 9000, 18000, 27000 };
                for (int i = 0; i < 4; i++)
                {
                    int idx = i;
                    var povBtn = CreateStyledButton(
                        string.Format("POV #{0} {1}\n(Solo Bind)", pov.targetPov, dirs[idx]),
                        Point.Empty,
                        new Size(190, 44),
                        Color.FromArgb(52, 48, 72));
                    povBtn.Margin = new Padding(4);
                    povBtn.Font = new Font("Segoe UI", 8.5f, FontStyle.Regular);
                    povBtn.Click += (s, e) =>
                    {
                        _engine.SchedulePovBindPulse(pov.targetPov, angles[idx], "POV " + dirs[idx], 3.0, 6.0);
                    };
                    _pnlButtonsGrid.Controls.Add(povBtn);
                }
            }
        }

        private void OnAutoConfigureVJoyClick(object sender, EventArgs e)
        {
            if (_currentProfile == null || _currentProfile.vjoyTarget == null) return;
            string msg;
            bool ok = _vjoy.ConfigureDeviceForProfile(_currentProfile.vjoyTarget, out msg);
            _diag.RecordVJoyEvent("AutoConfigure => " + ok + " (" + msg + ")", false, (int)_vjoy.LastKnownStatus, _vjoy.ApplyModeName);
            _vjoyUiRefreshNeeded = true;
            UpdateStatusIndicators();
            MessageBox.Show(msg, ok ? "vJoy Configured Successfully" : "vJoy Configuration Notice",
                MessageBoxButtons.OK, ok ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        }

        private void StartWorkerThread()
        {
            _workerThread = new Thread(WorkerLoop)
            {
                IsBackground = true,
                Priority = ThreadPriority.Highest
            };
            _workerThread.Start();

            _hudThread = new Thread(HudDetectionLoop)
            {
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal
            };
            _hudThread.Start();
        }

        private void HudDetectionLoop()
        {
            while (_running)
            {
                try
                {
                    var ov = _overlaySettings;
                    if (ov != null && string.Equals(ov.mode, OverlayMode.AutoHelicopterHud, StringComparison.OrdinalIgnoreCase))
                    {
                        bool det = _hudDetector.PollOnce();
                        _diag.SetHudDetected(det);
                        Thread.Sleep(250);
                    }
                    else
                    {
                        _hudDetector.ResetState();
                        _diag.SetHudDetected(false);
                        Thread.Sleep(400);
                    }
                }
                catch (Exception ex)
                {
                    _diag.RecordException("HudDetectionLoop", ex, false);
                    Thread.Sleep(400);
                }
            }
        }

        private void WorkerLoop()
        {
            long lastAcquireAttemptTs = 0;
            double ticksToMs = 1000.0 / Stopwatch.Frequency;
            bool timerPeriodSet = false;

            try
            {
                // Request 1ms Windows timer resolution so Thread.Sleep(4) actually achieves 250 Hz
                // instead of rounding up to the default 15.625ms (~64 Hz) system timer tick.
                try { timerPeriodSet = (timeBeginPeriod(1) == 0); } catch { }

                while (_running)
                {
                    long tickStart = Stopwatch.GetTimestamp();
                    int sleepMs = 4;

                    try
                    {
                        var profile = _currentProfile;

                        if (profile != null)
                        {
                            if (_vjoy.AcquiredDeviceId == 0 && profile.vjoyTarget != null)
                            {
                                if (lastAcquireAttemptTs == 0 || ((tickStart - lastAcquireAttemptTs) * ticksToMs) >= 1000.0)
                                {
                                    lastAcquireAttemptTs = tickStart;
                                    bool acqOk = _vjoy.Acquire(profile.vjoyTarget.deviceId);
                                    _vjoyUiRefreshNeeded = true;
                                    _diag.RecordVJoyEvent(
                                        string.Format("Worker Acquire(#{0}) => {1} (status={2})",
                                            profile.vjoyTarget.deviceId, acqOk, _vjoy.LastKnownStatus),
                                        acqOk, (int)_vjoy.LastKnownStatus, _vjoy.ApplyModeName);
                                }
                            }

                            int hz = (profile.input != null && profile.input.pollingRateHz >= 30 && profile.input.pollingRateHz <= 1000)
                                ? profile.input.pollingRateHz
                                : 250;
                            sleepMs = Math.Max(1, 1000 / hz);

                            int ctrlIdx = (profile.input != null) ? profile.input.controllerIndex : 0;
                            string backend = (profile.input != null && !string.IsNullOrEmpty(profile.input.backend))
                                ? profile.input.backend
                                : "XInput";

                            NormalizedControllerState inputState;
                            if (string.Equals(backend, "WinMM", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(backend, "DirectInput", StringComparison.OrdinalIgnoreCase))
                            {
                                inputState = _winmmProvider.Poll(ctrlIdx);
                            }
                            else
                            {
                                inputState = _xinputProvider.Poll(ctrlIdx);
                            }

                            var outState = _engine.Evaluate(inputState, profile);
                            bool vjoyOk = _vjoy.ApplyState(outState);

                            // Self-healing: if vJoy rejected the write (e.g. handle lost / PnP reset),
                            // immediately re-acquire (throttled to 250ms) and retry on the same tick.
                            if (!vjoyOk && profile.vjoyTarget != null)
                            {
                                long nowTs = Stopwatch.GetTimestamp();
                                if (lastAcquireAttemptTs == 0 || ((nowTs - lastAcquireAttemptTs) * ticksToMs) >= 250.0)
                                {
                                    lastAcquireAttemptTs = nowTs;
                                    VjdStatus statusBefore = _vjoy.LastKnownStatus;
                                    bool reacquired = _vjoy.ForceReacquire(profile.vjoyTarget.deviceId);
                                    _vjoyUiRefreshNeeded = true;
                                    _diag.RecordVJoyEvent(
                                        string.Format("Self-heal ForceReacquire(#{0}) => {1} (before={2}, after={3}, mode={4})",
                                            profile.vjoyTarget.deviceId, reacquired, statusBefore, _vjoy.LastKnownStatus, _vjoy.ApplyModeName),
                                        true, (int)_vjoy.LastKnownStatus, _vjoy.ApplyModeName);

                                    if (reacquired)
                                    {
                                        vjoyOk = _vjoy.ApplyState(outState);
                                    }
                                }
                            }

                            // Check optional ManualToggle gamepad combo (default: Back + RightThumb / R3)
                            CheckOverlayToggleCombo(inputState);

                            _latestInput = inputState;
                            _latestOutput = outState;

                            long tickEnd = Stopwatch.GetTimestamp();
                            _diag.RecordWorkerTick(
                                tickStart,
                                tickEnd,
                                inputState.IsConnected,
                                inputState.RawErrorCode,
                                inputState.ActiveSlotIndex,
                                inputState.PacketNumber,
                                inputState.GetAxis("LeftThumbX"),
                                inputState.GetAxis("LeftThumbY"),
                                inputState.GetAxis("RightThumbX"),
                                inputState.GetAxis("RightThumbY"),
                                vjoyOk,
                                _vjoy.AcquiredDeviceId,
                                (int)_vjoy.LastKnownStatus,
                                _vjoy.ApplyModeName,
                                _engine.IsPaused);
                        }
                        else
                        {
                            long tickEnd = Stopwatch.GetTimestamp();
                            _diag.RecordWorkerTick(tickStart, tickEnd, false, 0, -1, 0, 0, 0, 0, 0, true, _vjoy.AcquiredDeviceId, (int)_vjoy.LastKnownStatus, _vjoy.ApplyModeName, _engine.IsPaused);
                        }
                    }
                    catch (Exception ex)
                    {
                        _diag.RecordException("WorkerLoop", ex, true);
                        sleepMs = 50;
                    }

                    Thread.Sleep(sleepMs);
                }
            }
            finally
            {
                if (timerPeriodSet)
                {
                    try { timeEndPeriod(1); } catch { }
                }
            }
        }

        private void CheckOverlayToggleCombo(NormalizedControllerState input)
        {
            var ov = _overlaySettings;
            if (ov == null ||
                !string.Equals(ov.mode, OverlayMode.ManualToggle, StringComparison.OrdinalIgnoreCase) ||
                input == null || !input.IsConnected ||
                ov.toggleCombo == null || ov.toggleCombo.Count < 2)
            {
                _overlayComboWasDown = false;
                return;
            }

            bool allDown = true;
            for (int i = 0; i < ov.toggleCombo.Count; i++)
            {
                if (!input.IsPressed(ov.toggleCombo[i]))
                {
                    allDown = false;
                    break;
                }
            }

            if (allDown && !_overlayComboWasDown)
            {
                _overlayManualVisible = !_overlayManualVisible;
                try { System.Media.SystemSounds.Asterisk.Play(); } catch { }
            }
            _overlayComboWasDown = allDown;
        }

        private void OnOverlayTimerTick(object sender, EventArgs e)
        {
            if (_overlayForm == null || _overlayForm.IsDisposed) return;

            bool shouldShow = ComputeShouldShowOverlay();
            _overlayForm.SetOverlayVisible(shouldShow);
            _diag.SetOverlayState(_overlaySettings != null ? _overlaySettings.mode : "", shouldShow, null);
            if (!shouldShow) return;

            var inp = _latestInput;
            string badge = null;
            if (_engine.IsPaused)
            {
                badge = "BRIDGE PAUSED (Back+Start)";
            }
            else if (inp == null || !inp.IsConnected)
            {
                badge = "GAMEPAD DISCONNECTED";
            }
            else if (_vjoy.ConsecutiveApplyFailures >= 5)
            {
                badge = "vJoy FAULT - RECOVERING";
            }
            _overlayForm.SetStatusBadge(badge);

            double lx = 0.0;
            double ly = 0.0;
            double rx = 0.0;
            double ry = 0.0;

            if (inp != null && inp.IsConnected)
            {
                lx = inp.GetAxis("LeftThumbX");
                ly = inp.GetAxis("LeftThumbY");
                rx = inp.GetAxis("RightThumbX");
                ry = inp.GetAxis("RightThumbY");

                // If active profile uses TriggersCombined for Yaw/Rudder (Rz), reflect trigger yaw on left gimbal X when pressed
                var prof = _currentProfile;
                if (prof != null && prof.axes != null)
                {
                    for (int i = 0; i < prof.axes.Count; i++)
                    {
                        var rule = prof.axes[i];
                        if (string.Equals(rule.target, "Rz", StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(rule.source, "TriggersCombined", StringComparison.OrdinalIgnoreCase))
                        {
                            double trigYaw = inp.GetAxis("TriggersCombined");
                            if (Math.Abs(trigYaw) > 0.01)
                            {
                                lx = trigYaw;
                            }
                            break;
                        }
                    }
                }
            }

            _overlayForm.UpdateStickState(lx, ly, rx, ry);
        }

        private void OnUiTimerTick(object sender, EventArgs e)
        {
            UpdateStatusIndicators();

            var outSnap = _latestOutput;
            if (outSnap == null) return;

            foreach (var row in _axisRows)
            {
                int val;
                if (outSnap.Axes.TryGetValue(row.Rule.target, out val))
                {
                    row.Bar.Value = val;
                    int pct = (int)Math.Round(((val - VJoyOutput.AXIS_MIN) / (double)(VJoyOutput.AXIS_MAX - VJoyOutput.AXIS_MIN)) * 100.0);
                    bool isLatched = row.Rule.groundLatch && _engine.IsAxisGroundLatched(row.Rule.target);
                    if (row.LastPct != pct || row.LastLatched != isLatched)
                    {
                        row.LastPct = pct;
                        row.LastLatched = isLatched;
                        row.ValueLabel.Text = isLatched ? string.Format("{0}% [LOCK]", pct) : string.Format("{0}%", pct);
                        row.ValueLabel.ForeColor = isLatched
                            ? Color.FromArgb(255, 195, 75)
                            : Color.FromArgb(170, 200, 240);
                    }
                }
            }

            foreach (var cell in _buttonCells)
            {
                int btnIdx = cell.Rule.targetButton - 1;
                if (btnIdx >= 0 && btnIdx < outSnap.Buttons.Length)
                {
                    bool pressed = outSnap.Buttons[btnIdx];
                    Color targetColor = pressed ? Color.FromArgb(45, 165, 95) : Color.FromArgb(44, 48, 60);
                    if (cell.TriggerButton.BackColor != targetColor)
                    {
                        cell.TriggerButton.BackColor = targetColor;
                    }
                }
            }

            string pulseStatus = _engine.GetActivePulseStatus();
            if (!string.IsNullOrEmpty(pulseStatus))
            {
                _lblPulseBanner.Text = pulseStatus;
                _lblPulseBanner.BackColor = Color.FromArgb(165, 85, 25);
                _lblPulseBanner.ForeColor = Color.White;
            }
            else if (!string.IsNullOrEmpty(_diagToastMessage) && Stopwatch.GetTimestamp() < _diagToastUntilTs)
            {
                _lblPulseBanner.Text = _diagToastMessage;
                _lblPulseBanner.BackColor = Color.FromArgb(35, 92, 66);
                _lblPulseBanner.ForeColor = Color.White;
            }
            else
            {
                _lblPulseBanner.Text = "💡 Tip: Click [Bind -] / [Bind +] to bind in Wardogs. Press Ctrl+Shift+D anytime after an issue to save a diagnostic snapshot.";
                _lblPulseBanner.BackColor = Color.FromArgb(40, 48, 66);
                _lblPulseBanner.ForeColor = Color.FromArgb(215, 228, 250);
            }
        }

        private void UpdateStatusIndicators()
        {
            var inp = _latestInput;
            if (inp != null && inp.IsConnected)
            {
                _lblInputStatus.Text = "Gamepad Connected (" + inp.BackendName + ")";
                _lblInputStatus.ForeColor = Color.FromArgb(95, 225, 140);
            }
            else
            {
                _lblInputStatus.Text = "Gamepad Disconnected (Turn on GameSir T3 Lite)";
                _lblInputStatus.ForeColor = Color.FromArgb(245, 175, 85);
            }

            if (_engine.IsPaused)
            {
                _btnTogglePause.Text = "⏸ Bridge PAUSED (Click or press Back+Start to Resume)";
                _btnTogglePause.BackColor = Color.FromArgb(145, 65, 65);
            }
            else
            {
                _btnTogglePause.Text = "▶ Bridge ACTIVE (Click or press Back+Start to Pause)";
                _btnTogglePause.BackColor = Color.FromArgb(42, 95, 68);
            }

            UpdateOverlayStatusButton();

            if (_btnSaveDiag != null)
            {
                int anomalies = _diag.SessionAnomalyCount;
                string diagText = (anomalies > 0) ? string.Format("Save Diag ({0}!)", anomalies) : "Save Diag";
                Color diagColor = (anomalies > 0) ? Color.FromArgb(175, 95, 35) : Color.FromArgb(52, 60, 76);
                if (_btnSaveDiag.Text != diagText) _btnSaveDiag.Text = diagText;
                if (_btnSaveDiag.BackColor != diagColor) _btnSaveDiag.BackColor = diagColor;
            }

            var prof = _currentProfile;
            if (prof != null && prof.vjoyTarget != null)
            {
                long nowTs = Stopwatch.GetTimestamp();
                double elapsedMs = (_lastVJoyUiPollTs > 0) ? ((nowTs - _lastVJoyUiPollTs) * 1000.0 / Stopwatch.Frequency) : 9999.0;
                if (_vjoyUiRefreshNeeded || elapsedMs >= 1000.0)
                {
                    _vjoyUiRefreshNeeded = false;
                    _lastVJoyUiPollTs = nowTs;
                    _vjoy.QueryStatusSummary(prof.vjoyTarget, out _uiVJoyStatus, out _uiVJoyButtons, out _uiVJoyPovs, out _uiVJoyMeets);
                }

                uint devId = prof.vjoyTarget.deviceId;
                _lblVJoyStatus.Text = string.Format("vJoy #{0}: {1} ({2} Btn, {3} POV) [{4}]",
                    devId, _uiVJoyStatus, _uiVJoyButtons, _uiVJoyPovs, _vjoy.ApplyModeName);
                if (_uiVJoyMeets && (_uiVJoyStatus == VjdStatus.VJD_STAT_OWN || _uiVJoyStatus == VjdStatus.VJD_STAT_FREE))
                {
                    _lblVJoyStatus.ForeColor = Color.FromArgb(95, 225, 140);
                    _btnAutoConfigureVJoy.BackColor = Color.FromArgb(55, 62, 78);
                    _btnAutoConfigureVJoy.Text = "Reconfigure vJoy #1";
                }
                else
                {
                    _lblVJoyStatus.ForeColor = Color.FromArgb(255, 185, 75);
                    _btnAutoConfigureVJoy.BackColor = Color.FromArgb(195, 95, 30);
                    _btnAutoConfigureVJoy.Text = string.Format("⚡ Upgrade vJoy #1 ({0} Btn)", prof.vjoyTarget.requiredButtons);
                }
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            _running = false;
            if (_overlayTimer != null) _overlayTimer.Stop();
            if (_uiTimer != null) _uiTimer.Stop();
            if (_hotkeyRegistered && IsHandleCreated)
            {
                try { UnregisterHotKey(Handle, HOTKEY_OVERLAY_TOGGLE); } catch { }
                _hotkeyRegistered = false;
            }
            if (_diagHotkeyRegistered && IsHandleCreated)
            {
                try { UnregisterHotKey(Handle, HOTKEY_DIAG_DUMP); } catch { }
                _diagHotkeyRegistered = false;
            }
            if (_overlayForm != null && !_overlayForm.IsDisposed)
            {
                try { _overlayForm.Close(); _overlayForm.Dispose(); } catch { }
                _overlayForm = null;
            }
            if (_workerThread != null && _workerThread.IsAlive)
            {
                try { _workerThread.Join(200); } catch { }
            }
            if (_hudThread != null && _hudThread.IsAlive)
            {
                try { _hudThread.Join(350); } catch { }
            }
            if (_ownsDiag && _diag != null)
            {
                _diag.Dispose();
            }
            _hudDetector.Dispose();
            _vjoy.Dispose();
            base.OnFormClosing(e);
        }
    }
}
