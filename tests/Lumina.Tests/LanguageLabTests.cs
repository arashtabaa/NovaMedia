using Lumina.LanguageLab;
using Xunit;

namespace Lumina.Tests;

public class LanguageLabTests
{
    [Fact]
    public void ShadowingPerfectLineScores100()
    {
        var heard = new[]
        {
            new ShadowingScore.HeardWord("I", 0, .2),
            new ShadowingScore.HeardWord("didn't", .2, .5),
            new ShadowingScore.HeardWord("sign", .5, .8),
            new ShadowingScore.HeardWord("up", .8, 1),
            new ShadowingScore.HeardWord("for", 1, 1.2),
            new ShadowingScore.HeardWord("this", 1.2, 1.5),
        };
        var result = ShadowingScore.Score("I didn't sign up for this.", heard, 1.5);
        Assert.Equal(100, result.Score);
        Assert.All(result.Words, w => Assert.Equal(WordVerdict.Correct, w.Verdict));
    }

    [Fact]
    public void ShadowingMarksMissedAndSubstitutedWords()
    {
        var heard = new[]
        {
            new ShadowingScore.HeardWord("dont", 0, .3),
            new ShadowingScore.HeardWord("make", .3, .6),
            new ShadowingScore.HeardWord("promise", .6, 1),
            new ShadowingScore.HeardWord("you", 1, 1.2),
            new ShadowingScore.HeardWord("keep", 1.2, 1.5),
        };
        var result = ShadowingScore.Score("Don't make promises you can't keep.", heard, 1.5);
        Assert.True(result.Score < 80);
        Assert.Contains(result.Words, w => w.Verdict == WordVerdict.Substituted);
        Assert.Contains(result.Words, w => w.Verdict == WordVerdict.Missed);
    }

    [Fact]
    public void TranslationPromptKeepsContextSeparateFromTargetLine()
    {
        var prompt = HyMt2Translator.BuildPrompt(
            new[] { "We are out of time." },
            "If we miss this window, we're done.",
            new[] { "Then move." });
        Assert.Contains("Previous lines: We are out of time.", prompt);
        Assert.Contains("Line to translate: If we miss this window", prompt);
        Assert.Contains("Next lines: Then move.", prompt);
        Assert.Contains("idioms by meaning", prompt);
    }

    [Fact]
    public void TranslationResponseParserReadsChatCompletion()
    {
        const string json = """{"choices":[{"message":{"content":"اگر این فرصت را از دست بدهیم، کارمان تمام است."}}]}""";
        Assert.Equal("اگر این فرصت را از دست بدهیم، کارمان تمام است.", HyMt2Translator.ParseChatResponse(json));
    }

    [Fact]
    public void TinyAsrWordsParseWithTimestamps()
    {
        var words = TinyAsrService.ParseWords(
            "[{\"text\":\"Hello,\",\"start\":0.52,\"end\":0.9},{\"text\":\"world\",\"start\":0.95,\"end\":1.3}]");
        Assert.Equal(2, words.Count);
        Assert.Equal("Hello,", words[0].Text);
        Assert.Equal(0.52, words[0].Start);
        Assert.Equal(1.3, words[1].End);
    }

    [Fact]
    public void HyMt2AssetIsPinned()
    {
        Assert.Equal(1_133_080_448, LanguageLabAssets.HyMt2Model.Size);
        Assert.Equal(64, LanguageLabAssets.HyMt2Model.Sha256.Length);
        Assert.StartsWith("https://huggingface.co/tencent/", LanguageLabAssets.HyMt2Model.Url);
    }

    [Fact]
    public void LanguageLabDownloadsAreChecksumPinned()
    {
        var assets = new[]
        {
            LanguageLabAssets.HyMt2Model,
            LanguageLabAssets.LlamaVulkanRuntime,
            LanguageLabAssets.LlamaCpuRuntime,
            LanguageLabAssets.TinyAsrEnglish,
            LanguageLabAssets.TinyAsrPersian,
            LanguageLabAssets.TinyAsrVad,
        };
        Assert.All(assets, asset =>
        {
            Assert.True(asset.Size > 0);
            Assert.Equal(64, asset.Sha256.Length);
            Assert.StartsWith("https://", asset.Url);
        });
        Assert.Equal(38_257_705, LanguageLabAssets.TinyAsrEnglish.UnpackedSize);
        Assert.Equal(64, LanguageLabAssets.TinyAsrEnglish.UnpackedSha256!.Length);
        Assert.Equal(2_204_103, LanguageLabAssets.TinyAsrVad.UnpackedSize);
    }
}
