using System;
using System.Globalization;

namespace ScarlettHost
{
    /// <summary>The size and rate of a handheld's screen.</summary>
    public readonly record struct DisplayMode(int Width, int Height, int Rate)
    {
        public const int MinWidth = 640, MaxWidth = 7680, MinHeight = 480, MaxHeight = 4320, MinRate = 24, MaxRate = 240;

        /// <summary>One a handheld can have. The helper checks the same once more: these numbers come from the network.</summary>
        public bool Sensible => Width is >= MinWidth and <= MaxWidth && Height is >= MinHeight and <= MaxHeight && Rate is >= MinRate and <= MaxRate
            && Width % 2 == 0 && Height % 2 == 0;

        /// <summary>What the helper is started with: these three numbers, and nothing else.</summary>
        public string[] Arguments => [Text(Width), Text(Height), Text(Rate)];

        /// <summary>The helper's arguments read: three plain numbers that make a sensible mode, or null.</summary>
        public static DisplayMode? Parse(string[] args)
        {
            var n = new int[3];
            if (args.Length != 3) return null;
            for (int i = 0; i < 3; i++)
                if (args[i].Length > 4 || !int.TryParse(args[i], NumberStyles.None, CultureInfo.InvariantCulture, out n[i])) return null;
            var mode = new DisplayMode(n[0], n[1], n[2]);
            return mode.Sensible ? mode : null;
        }

        /// <summary>The driver's settings file: one monitor, with this mode and no other.</summary>
        public string DriverSettings =>
            "<?xml version='1.0' encoding='utf-8'?>\n<vdd_settings><monitors><count>1</count></monitors><gpu><friendlyname>default</friendlyname></gpu><global></global><resolutions><resolution>"
            + $"<width>{Text(Width)}</width><height>{Text(Height)}</height><refresh_rate>{Text(Rate)}</refresh_rate></resolution></resolutions>"
            + "<logging><SendLogsThroughPipe>false</SendLogsThroughPipe><logging>false</logging><debuglogging>false</debuglogging></logging></vdd_settings>\n";

        private static string Text(int n) => n.ToString(CultureInfo.InvariantCulture);

        public override string ToString() => $"{Text(Width)} x {Text(Height)}, {Text(Rate)} Hz";
    }
}
