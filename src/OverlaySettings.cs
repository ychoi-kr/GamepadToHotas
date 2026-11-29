using System;
using System.Collections.Generic;
using System.IO;
using System.Web.Script.Serialization;

namespace GamepadToHotas
{
    public static class OverlayMode
    {
        public const string AutoHelicopterHud = "AutoHelicopterHud";
        public const string FollowBridge = "FollowBridge";
        public const string ManualToggle = "ManualToggle";
        public const string AlwaysOn = "AlwaysOn";
        public const string Off = "Off";
    }

    public class OverlaySettings
    {
        public string mode { get; set; }
        public int x { get; set; }
        public int y { get; set; }
        public int boxSize { get; set; }
        public double opacity { get; set; }
        public bool showTrail { get; set; }
        public List<string> toggleCombo { get; set; }

        [ScriptIgnore]
        public string FilePath { get; set; }

        public OverlaySettings()
        {
            mode = OverlayMode.AutoHelicopterHud;
            x = -1;
            y = -1;
            boxSize = 130;
            opacity = 0.90;
            showTrail = true;
            toggleCombo = new List<string> { "Back", "RightThumb" };
        }

        public void Clamp()
        {
            if (string.IsNullOrEmpty(mode) ||
                (!string.Equals(mode, OverlayMode.AutoHelicopterHud, StringComparison.OrdinalIgnoreCase) &&
                 !string.Equals(mode, OverlayMode.FollowBridge, StringComparison.OrdinalIgnoreCase) &&
                 !string.Equals(mode, OverlayMode.ManualToggle, StringComparison.OrdinalIgnoreCase) &&
                 !string.Equals(mode, OverlayMode.AlwaysOn, StringComparison.OrdinalIgnoreCase) &&
                 !string.Equals(mode, OverlayMode.Off, StringComparison.OrdinalIgnoreCase)))
            {
                mode = OverlayMode.AutoHelicopterHud;
            }

            if (boxSize < 80) boxSize = 80;
            if (boxSize > 240) boxSize = 240;

            if (opacity < 0.20) opacity = 0.20;
            if (opacity > 1.0) opacity = 1.0;

            if (toggleCombo == null || toggleCombo.Count == 0)
            {
                toggleCombo = new List<string> { "Back", "RightThumb" };
            }
        }

        public static OverlaySettings LoadOrDefault(string path)
        {
            OverlaySettings settings = null;
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                try
                {
                    string json = File.ReadAllText(path);
                    var serializer = new JavaScriptSerializer();
                    settings = serializer.Deserialize<OverlaySettings>(json);
                }
                catch
                {
                    settings = null;
                }
            }

            if (settings == null)
            {
                settings = new OverlaySettings();
            }

            settings.Clamp();
            settings.FilePath = path;
            return settings;
        }

        public void Save(string path = null)
        {
            string target = path ?? FilePath;
            if (string.IsNullOrEmpty(target)) return;

            Clamp();
            var serializer = new JavaScriptSerializer();
            string json = serializer.Serialize(this);
            File.WriteAllText(target, json);
            FilePath = target;
        }
    }
}
