using System;
using System.Collections.Generic;

namespace GamepadToHotas
{
    /// <summary>
    /// Represents a scheduled "Solo Output" pulse for in-game control binding.
    /// When the user wants to bind an axis or button inside Wardogs' HOTAS settings,
    /// they click a button in our app, switch to the game window within the countdown (e.g., 3 seconds),
    /// and our engine emits ONLY the virtual vJoy axis/button movement without the user touching the physical pad.
    /// </summary>
    public class SoloBindingPulse
    {
        public string Description { get; set; }
        public string TargetAxis { get; set; }
        public int AxisDirection { get; set; } // -1 = Min (0%), +1 = Max (100%), 0 = Full Sweep
        public int TargetButton { get; set; }
        public int TargetPovNumber { get; set; }
        public int TargetPovAngle { get; set; }
        public DateTime CreatedUtc { get; set; }
        public double DelaySeconds { get; set; }
        public double DurationSeconds { get; set; }
    }

    /// <summary>
    /// Pure mapping engine that transforms a `NormalizedControllerState` + `ControllerProfile`
    /// into a `VJoyStateSnapshot`.
    /// </summary>
    public class MappingEngine
    {
        private volatile bool _isPaused = false;
        private bool _comboWasDown = false;
        private volatile SoloBindingPulse _activePulse = null;
        private readonly object _latchLock = new object();
        private readonly Dictionary<string, bool> _groundLatchedAxes = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        public event Action<bool, string, string> PauseChanged;

        public bool IsPaused
        {
            get { return _isPaused; }
            set { SetPaused(value, "Property", null); }
        }

        public void SetPaused(bool paused, string source, string details)
        {
            if (_isPaused == paused) return;
            _isPaused = paused;
            var handler = PauseChanged;
            if (handler != null)
            {
                try { handler(paused, source, details); } catch { }
            }
        }

        public bool IsAxisGroundLatched(string targetAxis)
        {
            if (string.IsNullOrEmpty(targetAxis)) return false;
            lock (_latchLock)
            {
                bool latched;
                return _groundLatchedAxes.TryGetValue(targetAxis, out latched) && latched;
            }
        }

        public void SetAxisGroundLatched(string targetAxis, bool latched)
        {
            if (string.IsNullOrEmpty(targetAxis)) return;
            lock (_latchLock)
            {
                _groundLatchedAxes[targetAxis] = latched;
            }
        }

        public void CancelBindPulse()
        {
            _activePulse = null;
        }

        public bool HasActivePulse
        {
            get { return _activePulse != null; }
        }

        public void ScheduleAxisBindPulse(string axisTarget, string label, int direction = 0, double delaySec = 3.0, double durationSec = 7.5)
        {
            string dirTag = (direction < 0) ? " [- / Left / Down]" : (direction > 0 ? " [+ / Right / Up]" : " [Full Sweep]");
            _activePulse = new SoloBindingPulse
            {
                Description = "Binding Axis [" + axisTarget + "]" + dirTag + " (" + label + ")",
                TargetAxis = axisTarget,
                AxisDirection = direction,
                CreatedUtc = DateTime.UtcNow,
                DelaySeconds = delaySec,
                DurationSeconds = durationSec
            };
        }

        public void ScheduleButtonBindPulse(int buttonNumber, string label, double delaySec = 3.0, double durationSec = 6.0)
        {
            _activePulse = new SoloBindingPulse
            {
                Description = "Binding Button #" + buttonNumber + " (" + label + ")",
                TargetButton = buttonNumber,
                CreatedUtc = DateTime.UtcNow,
                DelaySeconds = delaySec,
                DurationSeconds = durationSec
            };
        }

        public void SchedulePovBindPulse(int povNumber, int angleHundredths, string label, double delaySec = 3.0, double durationSec = 6.0)
        {
            _activePulse = new SoloBindingPulse
            {
                Description = "Binding POV #" + povNumber + " (" + label + ")",
                TargetPovNumber = povNumber,
                TargetPovAngle = angleHundredths,
                CreatedUtc = DateTime.UtcNow,
                DelaySeconds = delaySec,
                DurationSeconds = durationSec
            };
        }

        public string GetActivePulseStatus()
        {
            var pulse = _activePulse;
            if (pulse == null) return null;

            double elapsed = (DateTime.UtcNow - pulse.CreatedUtc).TotalSeconds;
            if (elapsed < pulse.DelaySeconds)
            {
                double remain = pulse.DelaySeconds - elapsed;
                return string.Format("⏳ {0} starts in {1:0.0}s... Switch to Wardogs now! (Click here to Cancel)", pulse.Description, remain);
            }
            if (elapsed < pulse.DelaySeconds + pulse.DurationSeconds)
            {
                double remain = (pulse.DelaySeconds + pulse.DurationSeconds) - elapsed;
                return string.Format("⚡ PULSING NOW ({1:0.0}s left): {0} — Click here to Stop", pulse.Description, remain);
            }

            _activePulse = null;
            return null;
        }

        public VJoyStateSnapshot Evaluate(NormalizedControllerState input, ControllerProfile profile)
        {
            var outState = new VJoyStateSnapshot();

            // Initialize all configured axes to center (16384)
            foreach (var axName in VJoyOutput.HidUsageMap.Keys)
            {
                outState.Axes[axName] = VJoyOutput.AXIS_MID;
            }

            if (profile == null) return outState;

            // Check passthrough / pause toggle combo (e.g., Back + Start)
            if (input != null && input.IsConnected && profile.input != null &&
                profile.input.passthroughToggleCombo != null && profile.input.passthroughToggleCombo.Count >= 2)
            {
                bool allDown = true;
                foreach (var btn in profile.input.passthroughToggleCombo)
                {
                    if (!input.IsPressed(btn))
                    {
                        allDown = false;
                        break;
                    }
                }

                if (allDown && !_comboWasDown)
                {
                    string comboDesc = string.Join("+", profile.input.passthroughToggleCombo.ToArray());
                    SetPaused(!_isPaused, "GamepadCombo", comboDesc);
                    try { System.Media.SystemSounds.Beep.Play(); } catch { }
                }
                _comboWasDown = allDown;
            }
            else
            {
                _comboWasDown = false;
            }

            // Check if a Solo Binding Pulse is currently active
            var pulse = _activePulse;
            if (pulse != null)
            {
                double elapsed = (DateTime.UtcNow - pulse.CreatedUtc).TotalSeconds;
                if (elapsed < pulse.DelaySeconds)
                {
                    // During countdown, hold everything strictly neutral so physical controller noise is ignored
                    return outState;
                }
                else if (elapsed < pulse.DelaySeconds + pulse.DurationSeconds)
                {
                    double pulseTime = elapsed - pulse.DelaySeconds;
                    if (!string.IsNullOrEmpty(pulse.TargetAxis))
                    {
                        // Smooth 1.5-second sweep cycles:
                        // 0.00..0.35: ramp from center to target extreme
                        // 0.35..0.65: hold at target extreme
                        // 0.65..0.85: return to center
                        // 0.85..1.00: hold at center
                        const double cycleLen = 1.5;
                        int cycleIdx = (int)(pulseTime / cycleLen);
                        double t = (pulseTime % cycleLen) / cycleLen;

                        double factor = 0.0;
                        if (t < 0.35)
                            factor = t / 0.35;
                        else if (t < 0.65)
                            factor = 1.0;
                        else if (t < 0.85)
                            factor = 1.0 - ((t - 0.65) / 0.20);
                        else
                            factor = 0.0;

                        int dir = pulse.AxisDirection;
                        if (dir == 0)
                        {
                            // Alternate +1 and -1 on each cycle if full sweep
                            dir = (cycleIdx % 2 == 0) ? 1 : -1;
                        }

                        int extreme = (dir < 0) ? VJoyOutput.AXIS_MIN : VJoyOutput.AXIS_MAX;
                        int val = (int)Math.Round(VJoyOutput.AXIS_MID + factor * (extreme - VJoyOutput.AXIS_MID));
                        if (val < VJoyOutput.AXIS_MIN) val = VJoyOutput.AXIS_MIN;
                        if (val > VJoyOutput.AXIS_MAX) val = VJoyOutput.AXIS_MAX;

                        outState.Axes[pulse.TargetAxis] = val;
                    }
                    else if (pulse.TargetButton >= 1 && pulse.TargetButton <= 32)
                    {
                        // Repeatedly press for 0.7s and release for 0.5s so edge-triggered UI prompts catch it reliably
                        double cyclePhase = (pulseTime % 1.2) / 1.2;
                        outState.Buttons[pulse.TargetButton - 1] = (cyclePhase < 0.6);
                    }
                    else if (pulse.TargetPovNumber >= 1 && pulse.TargetPovNumber <= 4)
                    {
                        double cyclePhase = (pulseTime % 1.2) / 1.2;
                        outState.ContPovs[pulse.TargetPovNumber - 1] = (cyclePhase < 0.6) ? pulse.TargetPovAngle : -1;
                    }
                    return outState;
                }
                else
                {
                    _activePulse = null;
                }
            }

            if (IsPaused || input == null || !input.IsConnected)
            {
                if (profile.axes != null)
                {
                    foreach (var rule in profile.axes)
                    {
                        if (rule.groundLatch && !string.IsNullOrEmpty(rule.target))
                        {
                            outState.Axes[rule.target] = VJoyOutput.AXIS_MIN;
                        }
                    }
                }
                return outState;
            }

            // 1. Evaluate Axes
            if (profile.axes != null)
            {
                foreach (var rule in profile.axes)
                {
                    if (string.IsNullOrEmpty(rule.target)) continue;
                    double raw = input.GetAxis(rule.source);

                    // Apply optional deadzone (default 0.0 so Wardogs handles deadzone natively)
                    if (rule.deadzone > 0.0 && rule.deadzone < 0.95)
                    {
                        if (Math.Abs(raw) <= rule.deadzone)
                            raw = 0.0;
                        else
                            raw = Math.Sign(raw) * ((Math.Abs(raw) - rule.deadzone) / (1.0 - rule.deadzone));
                    }

                    if (rule.invert)
                    {
                        raw = -raw;
                    }

                    raw = Math.Max(-1.0, Math.Min(1.0, raw));

                    // Optional Ground Latch (e.g. Collective Z axis):
                    // Starts at 0% (AXIS_MIN), latches at 0% when pulled down <= -85%,
                    // and unlatches when pushed up >= +20%.
                    if (rule.groundLatch)
                    {
                        bool latched;
                        lock (_latchLock)
                        {
                            if (!_groundLatchedAxes.TryGetValue(rule.target, out latched))
                            {
                                latched = true;
                                _groundLatchedAxes[rule.target] = true;
                            }

                            if (raw <= -0.85)
                            {
                                latched = true;
                                _groundLatchedAxes[rule.target] = true;
                            }
                            else if (raw >= 0.20)
                            {
                                latched = false;
                                _groundLatchedAxes[rule.target] = false;
                            }
                        }

                        if (latched)
                        {
                            raw = -1.0;
                        }
                    }
                    else
                    {
                        lock (_latchLock)
                        {
                            _groundLatchedAxes[rule.target] = false;
                        }
                    }

                    // Convert [-1.0, +1.0] to vJoy [1, 32768] centered at 16384
                    int vjoyVal = (int)Math.Round(VJoyOutput.AXIS_MID + raw * (VJoyOutput.AXIS_MAX - VJoyOutput.AXIS_MID));
                    if (vjoyVal < VJoyOutput.AXIS_MIN) vjoyVal = VJoyOutput.AXIS_MIN;
                    if (vjoyVal > VJoyOutput.AXIS_MAX) vjoyVal = VJoyOutput.AXIS_MAX;

                    outState.Axes[rule.target] = vjoyVal;
                }
            }

            // 2. Evaluate Buttons
            if (profile.buttons != null)
            {
                foreach (var bRule in profile.buttons)
                {
                    if (bRule.targetButton >= 1 && bRule.targetButton <= 32)
                    {
                        if (EvaluateButtonSource(input, bRule.source))
                        {
                            outState.Buttons[bRule.targetButton - 1] = true;
                        }
                    }
                }
            }

            // 3. Evaluate Continuous POV Hat switches (0..35900 hundredths of a degree, -1 = neutral)
            if (profile.povs != null)
            {
                foreach (var pRule in profile.povs)
                {
                    if (pRule.targetPov < 1 || pRule.targetPov > 4) continue;
                    bool u = input.IsPressed(pRule.up);
                    bool r = input.IsPressed(pRule.right);
                    bool d = input.IsPressed(pRule.down);
                    bool l = input.IsPressed(pRule.left);

                    int povVal = -1;
                    if (u && r) povVal = 4500;
                    else if (r && d) povVal = 13500;
                    else if (d && l) povVal = 22500;
                    else if (l && u) povVal = 31500;
                    else if (u) povVal = 0;
                    else if (r) povVal = 9000;
                    else if (d) povVal = 18000;
                    else if (l) povVal = 27000;

                    outState.ContPovs[pRule.targetPov - 1] = povVal;
                }
            }

            return outState;
        }

        private static bool EvaluateButtonSource(NormalizedControllerState input, string source)
        {
            if (input == null || string.IsNullOrEmpty(source)) return false;

            if (string.Equals(source, "LeftThumbYUp", StringComparison.OrdinalIgnoreCase))
            {
                return EvaluateStickPwm(input.GetAxis("LeftThumbY"));
            }
            if (string.Equals(source, "LeftThumbYDown", StringComparison.OrdinalIgnoreCase))
            {
                return EvaluateStickPwm(-input.GetAxis("LeftThumbY"));
            }

            return input.IsPressed(source);
        }

        /// <summary>
        /// Converts a single-direction stick deflection [0.0..1.0] into a proportional PWM button signal:
        /// - Below 0.15 deadzone: strictly OFF (false)
        /// - Above 0.85 deflection: strictly ON (true)
        /// - Between 0.15 and 0.85: 10Hz PWM pulse proportional to stick deflection for smooth collective feathering.
        /// </summary>
        private static bool EvaluateStickPwm(double deflection)
        {
            const double deadzone = 0.15;
            const double fullHold = 0.85;
            if (deflection <= deadzone) return false;
            if (deflection >= fullHold) return true;

            double duty = (deflection - deadzone) / (fullHold - deadzone);
            double phase = ((DateTime.UtcNow.Ticks / 10000L) % 100L) / 100.0;
            return phase < duty;
        }
    }
}
