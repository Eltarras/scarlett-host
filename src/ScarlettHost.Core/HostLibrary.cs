using Scarlett.Services.Streaming;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace ScarlettHost
{
    /// <summary>
    /// The games installed on this PC, as a handheld sees them (<see cref="HostGame"/>): Scarlett's own library when Scarlett
    /// is installed here and starts games by a link (<see cref="PlaysLinks"/>; every store it knows, with the same keys the
    /// handheld's Scarlett uses), otherwise Steam's installed games, read from its library folders. Only games this PC can
    /// start are in it.
    /// </summary>
    public static class HostLibrary
    {
        /// <summary>Steam's own tools and redistributables, which are installed like games but aren't.</summary>
        private static readonly HashSet<string> SteamNotGames = new() { "228980", "1070560", "1391110", "1628350", "1493710", "2180100", "250820" };

        /// <summary>
        /// Whether the Scarlett these settings are of (its LocalState\scarlett-settings.json) starts a game it is sent
        /// scarlett://play/ for: only on its Experimental channel, and only since it writes that it does.
        /// </summary>
        public static bool PlaysLinks(string settingsJson)
        {
            try
            {
                using var doc = JsonDocument.Parse(settingsJson);
                return doc.RootElement.ValueKind == JsonValueKind.Object
                    && string.Equals(Str(doc.RootElement, "UpdateChannel")?.Trim(), "experimental", StringComparison.OrdinalIgnoreCase)
                    && doc.RootElement.TryGetProperty("Streaming", out var streaming) && streaming.ValueKind == JsonValueKind.Object
                    && Bool(streaming, "PlaysLinks");
            }
            catch (JsonException) { return false; }
        }

        /// <summary>Scarlett's library file (its LocalState\library.json): apps and emulated games left out, which are never streamed.</summary>
        public static IReadOnlyList<HostGame> FromScarlett(string json)
        {
            var games = new List<HostGame>();
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Array) return games;
                foreach (var g in doc.RootElement.EnumerateArray())
                {
                    if (g.ValueKind != JsonValueKind.Object || Bool(g, "IsApp") || Str(g, "Source") == "Emulated") continue;
                    string? key = Str(g, "Key"), name = Str(g, "Name");
                    if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(name)) continue;
                    var game = new HostGame { Key = key, Name = Str(g, "StoreName") ?? name };
                    if (Str(g, "Source") == "Xbox" && Str(g, "StoreId") is { Length: > 0 } store) game.StoreIds.Add(store.ToUpperInvariant());
                    games.Add(game);
                }
            }
            catch (JsonException) { }
            return games;
        }

        /// <summary>
        /// Steam's installed games: each library folder in steamapps\libraryfolders.vdf, and each fully installed
        /// appmanifest_*.acf in it.
        /// </summary>
        public static IReadOnlyList<HostGame> FromSteam(string steamRoot, Func<string, string?>? readFile = null, Func<string, IEnumerable<string>>? listManifests = null)
        {
            readFile ??= path => File.Exists(path) ? File.ReadAllText(path) : null;
            listManifests ??= folder => Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "appmanifest_*.acf") : Array.Empty<string>();
            var folders = new List<string> { steamRoot };
            if (readFile(Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf")) is string vdf)
                foreach (var (_, folder) in Vdf.Parse(vdf).Child("libraryfolders")?.Children ?? new())
                    if (folder.Child("path")?.Value is { Length: > 0 } path && !folders.Contains(path, StringComparer.OrdinalIgnoreCase))
                        folders.Add(path.Replace(@"\\", @"\"));
            var games = new Dictionary<string, HostGame>();
            foreach (var folder in folders)
                foreach (var manifest in listManifests(Path.Combine(folder, "steamapps")))
                {
                    var state = readFile(manifest) is string text ? Vdf.Parse(text).Child("AppState") : null;
                    string? id = state?.Child("appid")?.Value, name = state?.Child("name")?.Value;
                    if (id == null || name == null || SteamNotGames.Contains(id)) continue;
                    // StateFlags 4: fully installed (an update may be pending on top).
                    if (!int.TryParse(state!.Child("StateFlags")?.Value, out int flags) || (flags & 4) == 0) continue;
                    games.TryAdd(id, new HostGame { Key = "steam:" + id, Name = name });
                }
            return games.Values.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        }

        private static string? Str(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        private static bool Bool(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
    }

    /// <summary>How the host starts a game a handheld asked for.</summary>
    public sealed record LaunchCommand(string Uri, bool ThroughScarlett);

    public static class LaunchPlan
    {
        /// <summary>
        /// Through Scarlett when it starts games by a link (scarlett://play/, so its launch options, Steam account and return
        /// to Home apply); otherwise a Steam game through Steam. Null for a game this PC doesn't have. What is started is made
        /// from the PC's own list: a link with the key as it stands there, or Steam's number for the game, digits only.
        /// </summary>
        public static LaunchCommand? For(string key, IReadOnlyList<HostGame> games, bool throughScarlett)
        {
            var game = games.FirstOrDefault(g => string.Equals(g.Key, key, StringComparison.OrdinalIgnoreCase));
            if (game == null) return null;
            if (throughScarlett) return StreamLinks.PlayKey(new Uri(StreamLinks.PlayLink(game.Key))) == game.Key ? new LaunchCommand(StreamLinks.PlayLink(game.Key), true) : null;
            return game.Key.StartsWith("steam:", StringComparison.Ordinal) && game.Key.Length is > 6 and <= 16 && game.Key[6..].All(char.IsAsciiDigit)
                ? new LaunchCommand("steam://rungameid/" + game.Key[6..], false) : null;
        }
    }

    /// <summary>Valve's KeyValues text (VDF): quoted keys with a quoted value or a braced block of more.</summary>
    public sealed class Vdf
    {
        public string? Value { get; private init; }
        public List<(string Key, Vdf Node)> Children { get; } = new();

        public Vdf? Child(string key) => Children.FirstOrDefault(c => string.Equals(c.Key, key, StringComparison.OrdinalIgnoreCase)).Node;

        public static Vdf Parse(string text)
        {
            int i = 0;
            var root = new Vdf();
            ReadBlock(text, ref i, root);
            return root;
        }

        private static void ReadBlock(string text, ref int i, Vdf into)
        {
            while (Token(text, ref i) is { } key)
            {
                if (key == "}") return;
                var next = Token(text, ref i);
                if (next == null) return;
                if (next == "{")
                {
                    var child = new Vdf();
                    ReadBlock(text, ref i, child);
                    into.Children.Add((key, child));
                }
                else into.Children.Add((key, new Vdf { Value = next }));
            }
        }

        /// <summary>The next quoted string, "{" or "}", skipping space and // comments; null at the end.</summary>
        private static string? Token(string text, ref int i)
        {
            while (i < text.Length)
            {
                char c = text[i];
                if (char.IsWhiteSpace(c)) { i++; continue; }
                if (c == '/' && i + 1 < text.Length && text[i + 1] == '/') { while (i < text.Length && text[i] != '\n') i++; continue; }
                if (c is '{' or '}') { i++; return c.ToString(); }
                if (c == '"')
                {
                    var sb = new StringBuilder();
                    i++;
                    while (i < text.Length && text[i] != '"')
                    {
                        if (text[i] == '\\' && i + 1 < text.Length) { i++; sb.Append(text[i] == 'n' ? '\n' : text[i]); }
                        else sb.Append(text[i]);
                        i++;
                    }
                    i++;
                    return sb.ToString();
                }
                // An unquoted word.
                int start = i;
                while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] is not ('{' or '}' or '"')) i++;
                return text[start..i];
            }
            return null;
        }
    }
}
