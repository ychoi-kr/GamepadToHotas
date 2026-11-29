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
            Application.Run(new MainForm());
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

                using (var vjoy = new VJoyOutput())
                {
                    Console.WriteLine("vJoy Driver Enabled: " + vjoy.IsDriverEnabled());
                    Console.WriteLine("vJoy #1 Status: " + vjoy.GetDeviceStatus(1));
                    if (vjoy.IsDriverEnabled())
                    {
                        vjoy.Acquire(1);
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

                string reportPath = System.IO.Path.Combine(baseDir, "selftest_result.txt");
                System.IO.File.WriteAllText(reportPath, string.Format(
                    "OK | Profile={0} | Z={1} | X={2} | Idle14_15={3}_{4} | Up15={5} | Down14={6} | Btn1={7} | POV1={8} | OverlayClamp={9} | HudNeg={10}",
                    profile.profileId, snapUp.Axes["Z"], snapUp.Axes["X"], idleBtn14, idleBtn15, snapUp.Buttons[14], snapDown.Buttons[13], snapUp.Buttons[0], snapUp.ContPovs[0], ovClampOk, hudNegOk));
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
