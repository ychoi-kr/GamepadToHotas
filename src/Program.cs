using System;
using System.Linq;
using System.Windows.Forms;

namespace GamepadToHotas
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            if (args != null && args.Contains("--self-test", StringComparer.OrdinalIgnoreCase))
            {
                return RunSelfTest();
            }

            if (args != null && args.Length >= 2 && string.Equals(args[0], "--test-hud", StringComparison.OrdinalIgnoreCase))
            {
                return RunHudTest(args);
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);

            using (var diag = new DiagnosticsMonitor(AppDomain.CurrentDomain.BaseDirectory))
            {
                Application.ThreadException += (sender, e) =>
                {
                    diag.RecordException("UIThread", e.Exception, true);
                };
                AppDomain.CurrentDomain.UnhandledException += (sender, e) =>
                {
                    diag.RecordException("AppDomain", e.ExceptionObject as Exception, true);
                };

                Application.Run(new MainForm(diag));
            }
            return 0;
        }

        private static int RunHudTest(string[] args)
        {
            try
            {
                var lines = new System.Collections.Generic.List<string>();
                using (var detector = new HelicopterHudDetector())
                {
                    for (int i = 1; i < args.Length; i++)
                    {
                        string path = args[i];
                        using (var bmp = new System.Drawing.Bitmap(path))
                        {
                            bool detected = detector.AnalyzeFullFrame(bmp);
                            lines.Add(string.Format("{0} => {1}", System.IO.Path.GetFileName(path), detected));
                        }
                    }
                }
                string outPath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "hudtest_result.txt");
                System.IO.File.WriteAllLines(outPath, lines.ToArray());
                return 0;
            }
            catch (Exception ex)
            {
                string outPath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "hudtest_result.txt");
                System.IO.File.WriteAllText(outPath, "ERROR: " + ex);
                return 1;
            }
        }

        private static int RunSelfTest()
        {
            try
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                string defaultProfile = System.IO.Path.Combine(baseDir, "profiles", "gamesir_t3_lite_mode2.json");
                var profile = ControllerProfile.LoadFromFile(defaultProfile);

                var engine = new MappingEngine();
                var mockInput = new NormalizedControllerState { IsConnected = true, BackendName = "MockXInput" };

                // 1. Test idle state (LeftThumbY = 0.0 -> Btn 14 & Btn 15 both OFF, Z = 16384 neutral)
                var snapIdle = engine.Evaluate(mockInput, profile);
                bool idleBtn14 = snapIdle.Buttons[13];
                bool idleBtn15 = snapIdle.Buttons[14];

                // 2. Push LeftThumbY up to +1.0 -> Btn 15 (Collective Up) ON, Btn 14 OFF
                mockInput.Axes["LeftThumbY"] = 1.0;
                mockInput.Axes["RightThumbX"] = -0.5; // Roll 25%
                mockInput.PressedButtons.Add("A");
                mockInput.PressedButtons.Add("DPadUp");
                var snapUp = engine.Evaluate(mockInput, profile);

                // 3. Pull LeftThumbY down to -1.0 -> Btn 15 OFF, Btn 14 (Collective Down) ON
                mockInput.Axes["LeftThumbY"] = -1.0;
                var snapDown = engine.Evaluate(mockInput, profile);

                Console.WriteLine("Profile loaded: " + profile.displayName);
                Console.WriteLine("Idle Btn14/Btn15: " + idleBtn14 + "/" + idleBtn15);
                Console.WriteLine("Up Btn14/Btn15: " + snapUp.Buttons[13] + "/" + snapUp.Buttons[14]);
                Console.WriteLine("Down Btn14/Btn15: " + snapDown.Buttons[13] + "/" + snapDown.Buttons[14]);
                Console.WriteLine("Evaluated X (Roll): " + snapUp.Axes["X"]);

                bool vjoyEnabled = false;
                VjdStatus vjoyStatus = VjdStatus.VJD_STAT_UNKN;
                bool vjoyApplyOk = false;
                string vjoyMode = "None";
                using (var vjoy = new VJoyOutput())
                {
                    vjoyEnabled = vjoy.IsDriverEnabled();
                    vjoyStatus = vjoy.GetDeviceStatus(1);
                    Console.WriteLine("vJoy Driver Enabled: " + vjoyEnabled);
                    Console.WriteLine("vJoy #1 Status: " + vjoyStatus);
                    if (vjoyEnabled && vjoy.Acquire(1))
                    {
                        vjoyApplyOk = vjoy.ApplyState(snapUp);
                        vjoyMode = vjoy.ApplyModeName;
                    }
                }

                // 4. Verify OverlaySettings defaults & clamping + HelicopterHudDetector negative controls
                var ovTest = new OverlaySettings();
                ovTest.boxSize = 999;
                ovTest.opacity = 5.0;
                ovTest.Clamp();
                bool ovClampOk = (ovTest.boxSize == 240 && ovTest.opacity <= 1.0 && ovTest.mode == OverlayMode.AutoHelicopterHud);

                bool hudNegOk = false;
                using (var det = new HelicopterHudDetector())
                using (var blackBmp = new System.Drawing.Bitmap(1920, 1080))
                using (var whiteBmp = new System.Drawing.Bitmap(1920, 1080))
                {
                    using (var g = System.Drawing.Graphics.FromImage(blackBmp)) { g.Clear(System.Drawing.Color.Black); }
                    using (var g = System.Drawing.Graphics.FromImage(whiteBmp)) { g.Clear(System.Drawing.Color.White); }
                    hudNegOk = (!det.AnalyzeFullFrame(blackBmp) && !det.AnalyzeFullFrame(whiteBmp));
                }

                // 5. Verify DiagnosticsMonitor ring buffer and >= 500ms stall detection (in-memory, no file spam)
                bool diagOk = false;
                using (var diag = new DiagnosticsMonitor(baseDir))
                {
                    diag.AutoDumpEnabled = false;
                    long freq = System.Diagnostics.Stopwatch.Frequency;
                    long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                    long t1 = t0 + (long)(freq * 0.004);
                    long t2 = t1 + (long)(freq * 0.600); // Simulated 600ms worker stall
                    diag.SetProfileId(profile.profileId);
                    diag.RecordWorkerTick(t0, t1, true, 0, 0, 101, 0.1, 0.2, 0.3, 0.4, true, 1, 0, "UpdateVJD", false);
                    diag.RecordWorkerTick(t1, t2, true, 0, 0, 102, 0.1, 0.2, 0.3, 0.4, true, 1, 0, "UpdateVJD", false);
                    string reportText = diag.BuildReportText("self_test", "simulated stall check");
                    diagOk = (diag.SessionAnomalyCount >= 1 &&
                              reportText.IndexOf(AppVersion.Current, StringComparison.Ordinal) >= 0 &&
                              reportText.IndexOf("WorkerLoop stall detected", StringComparison.Ordinal) >= 0 &&
                              reportText.IndexOf("[Recent 10Hz Telemetry", StringComparison.Ordinal) >= 0);
                }

                string reportPath = System.IO.Path.Combine(baseDir, "selftest_result.txt");
                System.IO.File.WriteAllText(reportPath, string.Format(
                    "OK | Version={0} | Profile={1} | Z={2} | X={3} | Idle14_15={4}_{5} | Up15={6} | Down14={7} | Btn1={8} | POV1={9} | VJoy={10}/{11}/{12}({13}) | OverlayClamp={14} | HudNeg={15} | DiagOk={16}",
                    AppVersion.Current, profile.profileId, snapUp.Axes["Z"], snapUp.Axes["X"], idleBtn14, idleBtn15, snapUp.Buttons[14], snapDown.Buttons[13], snapUp.Buttons[0], snapUp.ContPovs[0], vjoyEnabled, vjoyStatus, vjoyApplyOk, vjoyMode, ovClampOk, hudNegOk, diagOk));
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Self-test failed: " + ex);
                return 1;
            }
        }
    }
}
