using System;

namespace ScarlettHost
{
    /// <summary>
    /// A newer Scarlett Host opened while an older one runs: how the player gets an update to work, as each version is a file
    /// of its own that they download and open.
    /// </summary>
    public static class Takeover
    {
        /// <summary>Whether this version is newer than the one that runs ("0.1.2" and "0.1.0", with or without "+commit"). False when either can't be read.</summary>
        public static bool IsNewer(string? mine, string? running) => Read(mine) is { } a && Read(running) is { } b && a > b;

        /// <summary>The version as it is shown: three numbers.</summary>
        public static string? Shown(string? version) => Read(version)?.ToString(3);

        private static Version? Read(string? version)
        {
            if (!System.Version.TryParse(version?.Split('+', '-')[0].Trim(), out var v)) return null;
            return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
        }
    }
}
