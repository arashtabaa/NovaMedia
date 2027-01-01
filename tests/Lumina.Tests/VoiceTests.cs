using Lumina.LanguageLab;
using Lumina.Settings;
using Lumina.Voice;
using Xunit;

namespace Lumina.Tests;

public class VoiceTests
{
    [Fact]
    public void VoiceControlIsOffByDefaultAndDefaultsToPushToTalk()
    {
        var enabled = Catalog.Find("voice.enabled");
        var mode = Catalog.Find("voice.mode");
        Assert.NotNull(enabled);
        Assert.NotNull(mode);
        Assert.Equal("false", enabled!.Default);
        Assert.Equal("ptt", mode!.Default);
    }

    [Fact]
    public void DefaultCommandsIncludePauseAndPlayAndRoundTripThroughJson()
    {
        var parsed = VoiceCommands.Parse(null);
        Assert.Contains(parsed, c => c.Phrase == "Pause" && c.Kind == VoiceActionKind.Key && c.Target == "SPACE");
        Assert.Contains(parsed, c => c.Phrase == "Play" && c.Kind == VoiceActionKind.Key && c.Target == "SPACE");

        var custom = new[]
        {
            new VoiceCommand("Skip", VoiceActionKind.Lumina, "skipfwd", true),
            new VoiceCommand("Quiet", VoiceActionKind.Key, "m", false),
        };
        var json = VoiceCommands.Serialize(custom);
        var back = VoiceCommands.Parse(json);
        Assert.Equal(2, back.Count);
        Assert.Equal(custom[0], back[0]);
        Assert.Equal(custom[1], back[1]);

        // Saved phrases from older builds keep their wake word; it is dropped on load.
        var legacy = VoiceCommands.Serialize(new[]
        {
            new VoiceCommand("Nora Pause", VoiceActionKind.Key, "SPACE", true),
            new VoiceCommand("Nova Skip", VoiceActionKind.Lumina, "skipfwd", true),
        });
        var migrated = VoiceCommands.Parse(legacy);
        Assert.Equal(new[] { "Pause", "Skip" }, migrated.Select(c => c.Phrase));
    }

    [Fact]
    public void GrammarAndMatchingUseEnabledCommandsAndIgnoreUnknown()
    {
        var cmds = new[]
        {
            new VoiceCommand("Pause", VoiceActionKind.Key, "SPACE", true),
            new VoiceCommand("Disabled", VoiceActionKind.Key, "m", false),
        };
        var grammar = VoiceCommands.BuildGrammarJson(cmds);
        Assert.Contains("pause", grammar);
        Assert.Contains("[unk]", grammar);
        Assert.DoesNotContain("disabled", grammar);

        Assert.Equal("Pause", VoiceCommands.Match("  pause! ", cmds)?.Phrase);
        Assert.Equal("Pause", VoiceCommands.Match("[unk] pause", cmds)?.Phrase);
        Assert.Equal("Pause", VoiceCommands.Match("pause [unk]", cmds)?.Phrase);
        Assert.Null(VoiceCommands.Match("[unk]", cmds));
        Assert.Null(VoiceCommands.Match("[unk] [unk]", cmds));
        Assert.Null(VoiceCommands.Match("disabled", cmds));
        Assert.Equal("pause", VoiceCommands.ExtractVoskText("""{"text":"pause"}"""));
    }

    [Theory]
    [InlineData(0, 700)]
    [InlineData(50, 220)]
    [InlineData(100, 40)]
    [InlineData(-10, 700)]
    [InlineData(120, 40)]
    public void SensitivityToThresholdMapsRangePredictably(int sensitivity, int expectedThreshold)
    {
        Assert.Equal(expectedThreshold, VoiceService.SensitivityToThreshold(sensitivity));
    }

    [Theory]
    [InlineData("SPACE", 0x20, false, false)]
    [InlineData("ESC", 0x1B, false, false)]
    [InlineData("m", 0x4D, false, false)]
    [InlineData("Ctrl+b", 0x42, true, false)]
    [InlineData("Shift+F5", 0x74, false, true)]
    public void TryParseKeyResolvesVirtualKeyAndModifiers(string keyName, ushort expectedVk, bool expectedCtrl, bool expectedShift)
    {
        Assert.True(VoiceInput.TryParseKey(keyName, out var vk, out var ctrl, out var shift, out _));
        Assert.Equal(expectedVk, vk);
        Assert.Equal(expectedCtrl, ctrl);
        Assert.Equal(expectedShift, shift);
    }

    [Theory]
    [InlineData("lumina", "Pause", "SPACE")]
    [InlineData("vlc", "Volume Up", "Ctrl+UP")]
    [InlineData("mpc-hc", "Fullscreen", "Alt+ENTER")]
    [InlineData("mpc-be", "Mute", "Ctrl+m")]
    [InlineData("potplayer", "Next", "PGDWN")]
    [InlineData("mpv", "Volume Down", "9")]
    [InlineData("mpvnet", "Audio", "SHARP")]
    [InlineData("custom", "Pause", "SPACE")]
    public void PlayerPresetsHaveNoWakeWordAndValidHotkeys(string playerId, string expectedPhrase, string expectedKey)
    {
        var list = VoiceCommands.ForPlayer(playerId);
        Assert.NotEmpty(list);
        Assert.All(list, c =>
        {
            Assert.False(c.Phrase.StartsWith("Nova ", StringComparison.OrdinalIgnoreCase));
            Assert.True(VoiceInput.TryParseKey(c.Target, out _, out _, out _, out _), $"Unparseable key: {c.Target}");
        });
        Assert.Contains(list, c => c.Phrase == expectedPhrase && c.Target == expectedKey);
    }

    [Fact]
    public void AppVoiceCommandsHaveNoWakeWordExcludeLockAndRoundTrip()
    {
        var defaults = VoiceCommands.DefaultAppCommands;
        Assert.Contains(defaults, c => c.Target == "find-subtitles" && c.Phrase == "Find Subtitles");
        Assert.Contains(defaults, c => c.Target == "rescan" && c.Phrase == "Rescan");
        Assert.Contains(defaults, c => c.Target == "app-fullscreen" && c.Phrase == "Show Nova");
        Assert.Contains(defaults, c => c.Target == "continue-watching" && c.Phrase == "Continue Watching");
        Assert.Contains(defaults, c => c.Target == "theme-light" && c.Phrase == "Light Theme");
        Assert.Contains(defaults, c => c.Target == "theme-dark" && c.Phrase == "Dark Theme");
        Assert.Contains(defaults, c => c.Target == "theme-neon" && c.Phrase == "Neon Theme");
        Assert.Contains(defaults, c => c.Target == "nav-home" && c.Phrase == "Show Library");
        Assert.Equal("nav-home", VoiceCommands.Match("show library", defaults)?.Target);
        Assert.Equal("nav-home", VoiceCommands.Match("show home", defaults)?.Target);
        Assert.Contains(defaults, c => c.Target == "nav-movies" && c.Phrase == "Show Movies");
        Assert.Contains(defaults, c => c.Target == "nav-shows" && c.Phrase == "Show TV Shows");
        Assert.Contains(defaults, c => c.Target == "nav-unwatched" && c.Phrase == "Show Unwatched");
        Assert.Contains(defaults, c => c.Target == "nav-folders" && c.Phrase == "Show Folders");
        Assert.Contains(defaults, c => c.Target == "nav-playlists" && c.Phrase == "Show Playlist");
        Assert.Contains(defaults, c => c.Target == "nav-settings" && c.Phrase == "Show Settings");
        Assert.Contains(defaults, c => c.Target == "quick-setup" && c.Phrase == "Show Quick Setup");
        Assert.Contains(defaults, c => c.Target == "minimize-app" && c.Phrase == "Hide Nova");
        Assert.DoesNotContain(defaults, c => c.Target == "app-exit-fullscreen");
        Assert.DoesNotContain(defaults, c => c.Target == "show-app");
        Assert.DoesNotContain(defaults, c => c.Target == "stop-playback");
        Assert.DoesNotContain(defaults, c => c.Target.Contains("lock", StringComparison.OrdinalIgnoreCase));
        Assert.All(defaults, c =>
        {
            Assert.Equal(VoiceActionKind.App, c.Kind);
            Assert.False(c.Phrase.StartsWith("Nova ", StringComparison.OrdinalIgnoreCase));
        });

        var edited = defaults.Select(c => c.Target == "rescan" ? c with { Phrase = "Scan Now", Enabled = false } : c).ToList();
        var back = VoiceCommands.ParseApp(VoiceCommands.Serialize(edited));
        var scan = Assert.Single(back, c => c.Target == "rescan");
        Assert.Equal("Scan Now", scan.Phrase);
        Assert.False(scan.Enabled);

        var legacy = VoiceCommands.Serialize(new[]
        {
            new VoiceCommand("App Fullscreen", VoiceActionKind.App, "app-fullscreen", true),
            new VoiceCommand("Minimize", VoiceActionKind.App, "minimize-app", true),
            new VoiceCommand("Open Shows", VoiceActionKind.App, "nav-shows", true),
        });
        var migrated = VoiceCommands.ParseApp(legacy);
        Assert.Equal("Show Nova", Assert.Single(migrated, c => c.Target == "app-fullscreen").Phrase);
        Assert.Equal("Hide Nova", Assert.Single(migrated, c => c.Target == "minimize-app").Phrase);
        Assert.Equal("Show TV Shows", Assert.Single(migrated, c => c.Target == "nav-shows").Phrase);
    }

    [Fact]
    public void TinyAsrIsDefaultVoiceEngineWithVoskFallback()
    {
        Assert.Equal("tinyasr", Catalog.Find("voice.engine")!.Default);
        Assert.Equal("en", Catalog.Find("voice.language")!.Default);
        Assert.Equal("tinyasr", VoiceService.NormalizeEngine(null));
        Assert.Equal("tinyasr", VoiceService.NormalizeEngine("something-else"));
        Assert.Equal("vosk", VoiceService.NormalizeEngine("VOSK"));
    }

    [Fact]
    public void TinyAsrMatchingIsRobustInPushToTalkAndStrictWhenAlwaysListening()
    {
        var cmds = VoiceCommands.Defaults.Concat(VoiceCommands.DefaultAppCommands).ToList();
        Assert.Equal("Pause", VoiceCommands.MatchTinyAsr("Pause.", cmds, "en", openMode: false)?.Phrase);
        Assert.Equal("Pause", VoiceCommands.MatchTinyAsr("please pause the movie", cmds, "en", openMode: false)?.Phrase);
        Assert.Equal("Volume Up", VoiceCommands.MatchTinyAsr("volume app", cmds, "en", openMode: false)?.Phrase);
        Assert.Equal("Pause", VoiceCommands.MatchTinyAsr("pause", cmds, "en", openMode: true)?.Phrase);
        // Film dialogue must not drive the player in always-listening mode.
        Assert.Null(VoiceCommands.MatchTinyAsr("we should pause the movie", cmds, "en", openMode: true));
        Assert.Null(VoiceCommands.MatchTinyAsr("volume app", cmds, "en", openMode: true));
        // Partials only fire on an exact complete phrase.
        Assert.Equal("Pause", VoiceCommands.MatchTinyAsr("pause", cmds, "en", openMode: false, partial: true)?.Phrase);
        Assert.Null(VoiceCommands.MatchTinyAsr("pau", cmds, "en", openMode: false, partial: true));
        Assert.Null(VoiceCommands.MatchTinyAsr("please pause the movie", cmds, "en", openMode: false, partial: true));
    }

    [Fact]
    public void TinyAsrPersianCommandsMatchBuiltInAliasesAndCustomPhrases()
    {
        var cmds = VoiceCommands.Defaults.Concat(VoiceCommands.DefaultAppCommands).ToList();
        Assert.Equal("Pause", VoiceCommands.MatchTinyAsr("توقف", cmds, "fa", openMode: false)?.Phrase);
        Assert.Equal("Play", VoiceCommands.MatchTinyAsr("ادامه بده", cmds, "fa", openMode: false)?.Phrase);
        Assert.Equal("Fullscreen", VoiceCommands.MatchTinyAsr("تمام صفحه", cmds, "fa", openMode: true)?.Phrase);
        Assert.Equal("Volume Up", VoiceCommands.MatchTinyAsr("صدا رو زیاد کن", cmds, "fa", openMode: false)?.Phrase);
        Assert.Equal("nav-settings", VoiceCommands.MatchTinyAsr("تنظیمات رو نشان بده", cmds, "fa", openMode: false)?.Target);
        // Arabic-letter spelling folds to the Persian form.
        Assert.Equal("Pause", VoiceCommands.MatchTinyAsr("توقف", cmds, "fa", openMode: false)?.Phrase);
        Assert.Equal("یک", VoiceCommands.Normalize("يك"));
        var custom = new[] { new VoiceCommand("چراغ ها", VoiceActionKind.App, "theme-dark", true) };
        Assert.Equal("theme-dark", VoiceCommands.MatchTinyAsr("چراغ‌ها", custom, "fa", openMode: false)?.Target);
        Assert.Contains("توقف", VoiceCommands.BuildTinyAsrContext(cmds, "fa"));
        Assert.DoesNotContain("توقف", VoiceCommands.BuildTinyAsrContext(cmds, "en"));
    }

    [Fact]
    public void TinyAsrModelCacheReusesLanguageLabDownloads()
    {
        Assert.Same(LanguageLabAssets.TinyAsrEnglish, TinyAsrModelCache.AssetForLanguage("en"));
        Assert.Same(LanguageLabAssets.TinyAsrEnglish, TinyAsrModelCache.AssetForLanguage(null));
        Assert.Same(LanguageLabAssets.TinyAsrPersian, TinyAsrModelCache.AssetForLanguage("fa"));
        Assert.Equal(LanguageLabAssets.PathFor(LanguageLabAssets.TinyAsrEnglish),
            LanguageLabAssets.PathFor(TinyAsrModelCache.AssetForLanguage("en")));
        Assert.Equal("fa", TinyAsrModelCache.NormalizeLanguage("FA"));
        Assert.Equal("en", TinyAsrModelCache.NormalizeLanguage("de"));
    }

    [Fact]
    public void TinyAsrSessionEventsParseCommitPartialAndEndOfTurn()
    {
        var committed = new List<string>();
        var events = TinyAsrCommandSession.ParseEvents(
            """[{"type":"partial","open":[{"text":"Vol"}],"tail":[]},{"type":"commit","words":[{"text":"Volume"},{"text":"Up."}]},{"type":"eou","at":1.2,"p":0.93}]""",
            committed);
        Assert.Equal(3, events.Count);
        Assert.Equal("partial", events[0].Kind);
        Assert.Equal("Volume Up.", events[1].Text);
        Assert.Equal(0.93, events[2].EndOfTurnProbability);
        Assert.Equal(new[] { "Volume", "Up." }, committed);
    }

    [Fact]
    public void Pcm16ConversionMatchesTinyAsrFloatRange()
    {
        var bytes = new byte[] { 0x00, 0x00, 0xFF, 0x7F, 0x00, 0x80 };
        var samples = VoiceService.Pcm16ToFloat(bytes, bytes.Length);
        Assert.Equal(3, samples.Length);
        Assert.Equal(0f, samples[0]);
        Assert.True(samples[1] > 0.99f);
        Assert.Equal(-1f, samples[2]);
    }
}
