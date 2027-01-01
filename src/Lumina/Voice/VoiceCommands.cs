using System.Text.Json;

namespace Lumina.Voice;

public enum VoiceActionKind { Key, Lumina, App }

/// <summary>One voice command mapping a spoken English phrase to either a global keyboard key or a direct Lumina action.</summary>
public sealed record VoiceCommand(string Phrase, VoiceActionKind Kind, string Target, bool Enabled = true);

/// <summary>Default voice commands, JSON storage, phrase normalization, and Vosk dynamic grammar builder.</summary>
public static class VoiceCommands
{
    static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    public sealed record PlayerOption(string Id, string Label);

    public static readonly IReadOnlyList<PlayerOption> Players = new PlayerOption[]
    {
        new("lumina", "Nova Media"),
        new("vlc", "VLC"),
        new("mpc-hc", "MPC-HC"),
        new("mpc-be", "MPC-BE"),
        new("potplayer", "PotPlayer"),
        new("mpv", "mpv"),
        new("mpvnet", "mpv.net"),
        new("custom", "Another program"),
    };

    public sealed record AppAction(string Id, string Label, string DefaultPhrase);

    public static readonly IReadOnlyList<AppAction> AppActions = new AppAction[]
    {
        new("find-subtitles", "Find missing subtitles", "Find Subtitles"),
        new("rescan", "Rescan folders", "Rescan"),
        new("app-fullscreen", "Show Nova Media (fullscreen)", "Show Nova"),
        new("continue-watching", "Continue watching (play immediately)", "Continue Watching"),
        new("theme-light", "Switch theme to Light", "Light Theme"),
        new("theme-dark", "Switch theme to Dark", "Dark Theme"),
        new("theme-neon", "Switch theme to Neon Aurora", "Neon Theme"),
        new("nav-home", "Go to Library", "Show Library"),
        new("nav-movies", "Open Movies", "Show Movies"),
        new("nav-shows", "Open TV shows", "Show TV Shows"),
        new("nav-unwatched", "Open Unwatched", "Show Unwatched"),
        new("nav-folders", "Open Folders", "Show Folders"),
        new("nav-playlists", "Open Playlists", "Show Playlist"),
        new("nav-settings", "Open Settings", "Show Settings"),
        new("quick-setup", "Open Quick Setup", "Show Quick Setup"),
        new("minimize-app", "Minimize Nova Media", "Hide Nova"),
        new("play-random", "Play random unwatched title", "Play Random"),
        new("watch-trailer", "Watch trailer of selected title", "Show Trailer"),
        new("close-trailer", "Close trailer and return", "Close Trailer"),
    };

    static readonly Dictionary<string, (string Old, string New)> LegacyAppPhrases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["app-fullscreen"] = ("App Fullscreen", "Show Nova"),
        ["theme-light"] = ("Light", "Light Theme"),
        ["theme-dark"] = ("Dark", "Dark Theme"),
        ["theme-neon"] = ("Neon", "Neon Theme"),
        ["nav-home"] = ("Go Home", "Show Home"),
        ["nav-movies"] = ("Open Movies", "Show Movies"),
        ["nav-shows"] = ("Open Shows", "Show TV Shows"),
        ["nav-settings"] = ("Open Settings", "Show Settings"),
        ["minimize-app"] = ("Minimize", "Hide Nova"),
        ["watch-trailer"] = ("Watch Trailer", "Show Trailer"),
    };

    static VoiceCommand MigrateAppPhrase(VoiceCommand c)
    {
        c = StripWakeWord(c);
        if (LegacyAppPhrases.TryGetValue(c.Target, out var map) && string.Equals(c.Phrase, map.Old, StringComparison.OrdinalIgnoreCase))
            return c with { Phrase = map.New };
        return c;
    }

    /// <summary>Older builds put a wake word in front of every phrase ("Nova Pause"). The app uses none now, so it is dropped
    /// from saved commands as well, and the user speaks only the command itself ("Pause").</summary>
    static VoiceCommand StripWakeWord(VoiceCommand c)
    {
        var phrase = (c.Phrase ?? "").Trim();
        foreach (var wake in new[] { "Nova", "Nora" })
        {
            if (string.Equals(phrase, wake, StringComparison.OrdinalIgnoreCase))
                return c with { Phrase = "", Enabled = false };   // the wake word alone is not a command
            if (phrase.StartsWith(wake + " ", StringComparison.OrdinalIgnoreCase))
                return c with { Phrase = phrase[(wake.Length + 1)..].Trim() };
        }
        return c;
    }

    public static IReadOnlyList<VoiceCommand> DefaultAppCommands =>
        AppActions.Select(a => new VoiceCommand(a.DefaultPhrase, VoiceActionKind.App, a.Id, true)).ToList();

    public static IReadOnlyList<VoiceCommand> ParseApp(string? json)
    {
        var defaults = DefaultAppCommands.ToList();
        if (string.IsNullOrWhiteSpace(json)) return defaults;
        try
        {
            var saved = JsonSerializer.Deserialize<List<VoiceCommand>>(json, JsonOpts);
            if (saved is not { Count: > 0 }) return defaults;
            var byId = saved.Where(c => c.Kind == VoiceActionKind.App).ToDictionary(c => c.Target, StringComparer.OrdinalIgnoreCase);
            return AppActions.Select(a => byId.TryGetValue(a.Id, out var c)
                ? MigrateAppPhrase(c with { Kind = VoiceActionKind.App, Target = a.Id })
                : new VoiceCommand(a.DefaultPhrase, VoiceActionKind.App, a.Id, true)).ToList();
        }
        catch { return defaults; }
    }

    public static AppAction? FindAppAction(string? id) =>
        AppActions.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase));

    public static readonly IReadOnlyList<VoiceCommand> Defaults = ForPlayer("lumina");

    /// <summary>Returns the default voice commands mapped to each supported player's standard hotkeys.</summary>
    public static IReadOnlyList<VoiceCommand> ForPlayer(string? playerId) => (playerId ?? "").ToLowerInvariant() switch
    {
        "vlc" => new VoiceCommand[]
        {
            new("Pause", VoiceActionKind.Key, "SPACE", true),
            new("Play", VoiceActionKind.Key, "SPACE", true),
            new("Stop", VoiceActionKind.Key, "s", true),
            new("Mute", VoiceActionKind.Key, "m", true),
            new("Fullscreen", VoiceActionKind.Key, "f", true),
            new("Back", VoiceActionKind.Key, "ESC", true),
            new("Skip Forward", VoiceActionKind.Key, "Alt+RIGHT", true),
            new("Skip Back", VoiceActionKind.Key, "Alt+LEFT", true),
            new("Volume Up", VoiceActionKind.Key, "Ctrl+UP", true),
            new("Volume Down", VoiceActionKind.Key, "Ctrl+DOWN", true),
            new("Next", VoiceActionKind.Key, "n", true),
            new("Previous", VoiceActionKind.Key, "p", true),
            new("Subtitle", VoiceActionKind.Key, "v", true),
            new("Audio", VoiceActionKind.Key, "b", true),
        },
        "mpc-hc" or "mpc-be" => new VoiceCommand[]
        {
            new("Pause", VoiceActionKind.Key, "SPACE", true),
            new("Play", VoiceActionKind.Key, "SPACE", true),
            new("Mute", VoiceActionKind.Key, "Ctrl+m", true),
            new("Fullscreen", VoiceActionKind.Key, "Alt+ENTER", true),
            new("Back", VoiceActionKind.Key, "ESC", true),
            new("Skip Forward", VoiceActionKind.Key, "RIGHT", true),
            new("Skip Back", VoiceActionKind.Key, "LEFT", true),
            new("Volume Up", VoiceActionKind.Key, "UP", true),
            new("Volume Down", VoiceActionKind.Key, "DOWN", true),
            new("Next", VoiceActionKind.Key, "Ctrl+PGDWN", true),
            new("Previous", VoiceActionKind.Key, "Ctrl+PGUP", true),
            new("Subtitle", VoiceActionKind.Key, "s", true),
            new("Audio", VoiceActionKind.Key, "a", true),
            new("Stop", VoiceActionKind.Key, "Alt+x", true),
        },
        "potplayer" => new VoiceCommand[]
        {
            new("Pause", VoiceActionKind.Key, "SPACE", true),
            new("Play", VoiceActionKind.Key, "SPACE", true),
            new("Mute", VoiceActionKind.Key, "m", true),
            new("Fullscreen", VoiceActionKind.Key, "Alt+ENTER", true),
            new("Back", VoiceActionKind.Key, "ESC", true),
            new("Skip Forward", VoiceActionKind.Key, "RIGHT", true),
            new("Skip Back", VoiceActionKind.Key, "LEFT", true),
            new("Volume Up", VoiceActionKind.Key, "UP", true),
            new("Volume Down", VoiceActionKind.Key, "DOWN", true),
            new("Next", VoiceActionKind.Key, "PGDWN", true),
            new("Previous", VoiceActionKind.Key, "PGUP", true),
            new("Subtitle", VoiceActionKind.Key, "l", true),
            new("Audio", VoiceActionKind.Key, "a", true),
            new("Stop", VoiceActionKind.Key, "F4", true),
        },
        "mpv" or "mpvnet" => new VoiceCommand[]
        {
            new("Pause", VoiceActionKind.Key, "SPACE", true),
            new("Play", VoiceActionKind.Key, "SPACE", true),
            new("Mute", VoiceActionKind.Key, "m", true),
            new("Fullscreen", VoiceActionKind.Key, "f", true),
            new("Back", VoiceActionKind.Key, "ESC", true),
            new("Skip Forward", VoiceActionKind.Key, "RIGHT", true),
            new("Skip Back", VoiceActionKind.Key, "LEFT", true),
            new("Volume Up", VoiceActionKind.Key, "0", true),
            new("Volume Down", VoiceActionKind.Key, "9", true),
            new("Next", VoiceActionKind.Key, "Shift+.", true),
            new("Previous", VoiceActionKind.Key, "Shift+,", true),
            new("Subtitle", VoiceActionKind.Key, "j", true),
            new("Audio", VoiceActionKind.Key, "SHARP", true),
            new("Stop", VoiceActionKind.Key, "q", true),
        },
        "custom" => new VoiceCommand[]
        {
            new("Pause", VoiceActionKind.Key, "SPACE", true),
            new("Play", VoiceActionKind.Key, "SPACE", true),
            new("Mute", VoiceActionKind.Key, "m", true),
            new("Fullscreen", VoiceActionKind.Key, "f", true),
            new("Back", VoiceActionKind.Key, "ESC", true),
            new("Skip Forward", VoiceActionKind.Key, "RIGHT", true),
            new("Skip Back", VoiceActionKind.Key, "LEFT", true),
            new("Volume Up", VoiceActionKind.Key, "UP", true),
            new("Volume Down", VoiceActionKind.Key, "DOWN", true),
        },
        _ => new VoiceCommand[]
        {
            new("Pause", VoiceActionKind.Key, "SPACE", true),
            new("Play", VoiceActionKind.Key, "SPACE", true),
            new("Mute", VoiceActionKind.Key, "m", true),
            new("Fullscreen", VoiceActionKind.Key, "f", true),
            new("Back", VoiceActionKind.Key, "ESC", true),
            new("Skip Forward", VoiceActionKind.Key, "RIGHT", true),
            new("Skip Back", VoiceActionKind.Key, "LEFT", true),
            new("Volume Up", VoiceActionKind.Key, "UP", true),
            new("Volume Down", VoiceActionKind.Key, "DOWN", true),
            new("Next", VoiceActionKind.Key, "N", true),
            new("Previous", VoiceActionKind.Key, "P", true),
            new("Subtitle", VoiceActionKind.Key, "v", true),
            new("Audio", VoiceActionKind.Key, "b", true),
            new("Stop", VoiceActionKind.Key, "q", true),
        },
    };

    public static IReadOnlyList<VoiceCommand> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Defaults.ToList();
        try
        {
            var list = JsonSerializer.Deserialize<List<VoiceCommand>>(json, JsonOpts);
            return list is { Count: > 0 } ? list.Select(StripWakeWord).ToList() : Defaults.ToList();
        }
        catch { return Defaults.ToList(); }
    }

    public static string Serialize(IReadOnlyList<VoiceCommand> commands) =>
        JsonSerializer.Serialize(commands, JsonOpts);

    public static string Normalize(string? phrase)
    {
        if (string.IsNullOrWhiteSpace(phrase)) return "";
        var buf = new char[phrase.Length];
        int n = 0;
        bool prevSpace = true;
        foreach (var raw in phrase)
        {
            // Fold Arabic/Persian variants and digits so a Persian command typed with Arabic
            // letters, a ZWNJ, or Persian digits matches what tinyasr hears.
            var ch = raw switch
            {
                'ي' or 'ى' => 'ی',
                'ك' => 'ک',
                'ة' => 'ه',
                'ؤ' => 'و',
                'إ' or 'أ' or 'آ' => 'ا',
                >= '۰' and <= '۹' => (char)('0' + raw - '۰'),
                >= '٠' and <= '٩' => (char)('0' + raw - '٠'),
                _ => raw,
            };
            if (ch is '\u064B' or '\u064C' or '\u064D' or '\u064E' or '\u064F' or '\u0650' or '\u0651' or '\u0652' or '\u0670' or '\u0640')
                continue;
            if (char.IsLetterOrDigit(ch) || ch == '\'')
            {
                buf[n++] = char.ToLowerInvariant(ch);
                prevSpace = false;
            }
            else if (!prevSpace)
            {
                buf[n++] = ' ';
                prevSpace = true;
            }
        }
        while (n > 0 && buf[n - 1] == ' ') n--;
        return new string(buf[..n]);
    }

    // Extra spoken aliases kept alive for backward compatibility (e.g. old "Show Home" alongside new "Show Library").
    static readonly Dictionary<string, string[]> ExtraAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["nav-home"] = new[] { "show home", "show library" },
    };

    /// <summary>Builds a closed-set Vosk grammar JSON array (all enabled command phrases + aliases + "[unk]") for fast, accurate matching.</summary>
    public static string BuildGrammarJson(IEnumerable<VoiceCommand> commands)
    {
        var list = new List<string>();
        foreach (var c in commands.Where(c => c.Enabled))
        {
            var norm = Normalize(c.Phrase);
            if (norm.Length > 0) list.Add(norm);
            if (ExtraAliases.TryGetValue(c.Target, out var aliases))
                list.AddRange(aliases);
        }
        var phrases = list.Distinct(StringComparer.Ordinal).ToList();
        if (phrases.Count == 0) return "[]";
        phrases.Add("[unk]");
        return JsonSerializer.Serialize(phrases);
    }

    public static VoiceCommand? Match(string? recognizedText, IReadOnlyList<VoiceCommand> commands)
    {
        var norm = Normalize(recognizedText);
        if (norm.Length == 0) return null;
        if (norm.Contains("unk", StringComparison.Ordinal))
        {
            var cleaned = string.Join(' ', norm.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(t => t != "unk"));
            norm = cleaned;
            if (norm.Length == 0) return null;
        }
        foreach (var c in commands)
        {
            if (!c.Enabled) continue;
            if (Normalize(c.Phrase) == norm) return c;
            if (ExtraAliases.TryGetValue(c.Target, out var aliases) && aliases.Contains(norm, StringComparer.Ordinal))
                return c;
        }
        return null;
    }


    // Built-in Persian spoken aliases. They let the Persian tinyasr pack drive the existing
    // English-labelled commands without rewriting the user's saved command list. Custom Persian
    // phrases saved in Settings match directly as well.
    static readonly Dictionary<string, string[]> PersianAliasesByPhrase = new(StringComparer.Ordinal)
    {
        ["pause"] = new[] { "توقف", "مکث", "نگه دار", "وایسا" },
        ["play"] = new[] { "پخش", "ادامه بده", "اجرا کن", "پلی" },
        ["mute"] = new[] { "بی صدا", "صدا قطع", "ساکت" },
        ["fullscreen"] = new[] { "تمام صفحه" },
        ["back"] = new[] { "برگرد" },
        ["skip forward"] = new[] { "جلو بزن", "برو جلو", "جلو" },
        ["skip back"] = new[] { "عقب بزن", "برگرد عقب", "عقب" },
        ["volume up"] = new[] { "صدا زیاد", "صدا را زیاد کن", "صدا رو زیاد کن", "بلندتر" },
        ["volume down"] = new[] { "صدا کم", "صدا را کم کن", "صدا رو کم کن", "کمتر" },
        ["next"] = new[] { "بعدی" },
        ["previous"] = new[] { "قبلی" },
        ["subtitle"] = new[] { "زیرنویس" },
        ["audio"] = new[] { "صدا", "دوبله" },
        ["stop"] = new[] { "ایست", "متوقف کن", "تمام کن" },
    };

    static readonly Dictionary<string, string[]> PersianAliasesByTarget = new(StringComparer.OrdinalIgnoreCase)
    {
        ["find-subtitles"] = new[] { "زیرنویس پیدا کن", "پیدا کردن زیرنویس" },
        ["rescan"] = new[] { "اسکن کن", "دوباره اسکن کن" },
        ["app-fullscreen"] = new[] { "نوا را نشان بده", "نوا رو نشان بده" },
        ["continue-watching"] = new[] { "ادامه تماشا" },
        ["theme-light"] = new[] { "تم روشن" },
        ["theme-dark"] = new[] { "تم تیره", "تم تاریک" },
        ["theme-neon"] = new[] { "تم نئون" },
        ["nav-home"] = new[] { "کتابخانه را نشان بده", "کتابخانه رو نشان بده", "خانه را نشان بده" },
        ["nav-movies"] = new[] { "فیلم ها را نشان بده", "فیلم ها رو نشان بده" },
        ["nav-shows"] = new[] { "سریال ها را نشان بده", "سریال ها رو نشان بده" },
        ["nav-unwatched"] = new[] { "ندیده ها را نشان بده", "ندیده ها رو نشان بده" },
        ["nav-folders"] = new[] { "پوشه ها را نشان بده", "پوشه ها رو نشان بده" },
        ["nav-playlists"] = new[] { "پلی لیست را نشان بده", "پلی لیست رو نشان بده" },
        ["nav-settings"] = new[] { "تنظیمات را نشان بده", "تنظیمات رو نشان بده" },
        ["quick-setup"] = new[] { "راه اندازی سریع را نشان بده" },
        ["minimize-app"] = new[] { "نوا را پنهان کن", "نوا رو پنهان کن" },
        ["play-random"] = new[] { "تصادفی پخش کن" },
        ["watch-trailer"] = new[] { "تریلر را نشان بده", "تریلر رو نشان بده" },
        ["close-trailer"] = new[] { "تریلر را ببند", "تریلر رو ببند" },
    };

    /// <summary>Every normalized phrase that may trigger a command in the chosen language.</summary>
    public static IReadOnlyList<string> SpokenPhrases(VoiceCommand command, string? language)
    {
        var phrases = new List<string>();
        var own = Normalize(command.Phrase);
        if (own.Length > 0) phrases.Add(own);
        if (ExtraAliases.TryGetValue(command.Target, out var extra)) phrases.AddRange(extra);
        if (string.Equals(language, "fa", StringComparison.OrdinalIgnoreCase))
        {
            if (PersianAliasesByPhrase.TryGetValue(own, out var byPhrase)) phrases.AddRange(byPhrase.Select(Normalize));
            if (PersianAliasesByTarget.TryGetValue(command.Target, out var byTarget)) phrases.AddRange(byTarget.Select(Normalize));
        }
        return phrases.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>Context text fed to tinyasr so command words are biased, not free dictation.</summary>
    public static string BuildTinyAsrContext(IEnumerable<VoiceCommand> commands, string? language) =>
        string.Join("\n", commands.Where(c => c.Enabled)
            .SelectMany(c => SpokenPhrases(c, language))
            .Distinct(StringComparer.Ordinal));

    static string StripFillers(string normalized, string? language)
    {
        var fillers = string.Equals(language, "fa", StringComparison.OrdinalIgnoreCase)
            ? new HashSet<string> { "لطفا", "لطفاً", "نوا" }
            : new HashSet<string> { "please", "nova", "hey", "ok", "okay" };
        return string.Join(' ', normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(t => !fillers.Contains(Normalize(t))));
    }

    static int EditDistance(string a, string b)
    {
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) prev[j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (int j = 1; j <= b.Length; j++)
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length];
    }

    /// <summary>
    /// Robust tinyasr command matching. Push-to-talk may contain a command inside a short
    /// utterance and tolerates a small recognition error. Always-listening is deliberately
    /// stricter: the whole utterance must be the command (exact, or one tiny unique near miss),
    /// so film dialogue containing a command word does not drive the player. Partial results
    /// only ever trigger on an exact complete phrase.
    /// </summary>
    public static VoiceCommand? MatchTinyAsr(string? recognizedText, IReadOnlyList<VoiceCommand> commands,
        string? language, bool openMode, bool partial = false)
    {
        var norm = StripFillers(Normalize(recognizedText), language);
        if (norm.Length == 0) return null;
        var candidates = commands.Where(c => c.Enabled)
            .Select(c => (Command: c, Phrases: SpokenPhrases(c, language)))
            .Where(x => x.Phrases.Count > 0).ToList();

        foreach (var (command, phrases) in candidates)
            if (phrases.Contains(norm, StringComparer.Ordinal)) return command;
        if (partial) return null;

        if (!openMode)
        {
            // "pause the movie please" after filler stripping still contains the command.
            var contained = candidates
                .Where(x => x.Phrases.Any(p => (" " + norm + " ").Contains(" " + p + " ", StringComparison.Ordinal)
                    && norm.Split(' ').Length - p.Split(' ').Length <= 2))
                .Select(x => x.Command).Distinct().ToList();
            if (contained.Count == 1) return contained[0];
        }

        double threshold = openMode ? 0.92 : 0.80;
        var scored = candidates.Select(x => (
                Command: x.Command,
                Score: x.Phrases.Max(p => 1.0 - (double)EditDistance(norm, p) / Math.Max(norm.Length, p.Length))))
            .Where(x => x.Score >= threshold)
            .OrderByDescending(x => x.Score).ToList();
        if (scored.Count == 0) return null;
        // A near miss must be unambiguous; two close commands mean the recognizer is unsure.
        if (scored.Count > 1 && scored[0].Score - scored[1].Score < 0.08
            && !ReferenceEquals(scored[0].Command, scored[1].Command)) return null;
        return scored[0].Command;
    }

    /// <summary>Extracts the "text" or "partial" field from Vosk's JSON result without allocating a DOM tree.</summary>
    public static string ExtractVoskText(string? voskJson, string property = "text")
    {
        if (string.IsNullOrWhiteSpace(voskJson)) return "";
        try
        {
            using var doc = JsonDocument.Parse(voskJson);
            return doc.RootElement.TryGetProperty(property, out var p) && p.ValueKind == JsonValueKind.String
                ? p.GetString() ?? ""
                : "";
        }
        catch { return ""; }
    }
}
