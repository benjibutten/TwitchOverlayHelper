using AwesomeAssertions;
using TwitchOverlayHelper.Overlay;

namespace TwitchOverlayHelper.Tests;

public sealed class UnicodeEmojiTests
{
    [Theory]
    [InlineData("🐴", "1f434")]
    [InlineData("🔄", "1f504")]
    [InlineData("♻️", "267b")]
    [InlineData("👋🏽", "1f44b-1f3fd")]
    [InlineData("👩‍💻", "1f469-200d-1f4bb")]
    [InlineData("🇸🇪", "1f1f8-1f1ea")]
    public void Split_returns_Twemoji_code_for_complete_grapheme(string emoji, string expectedCode)
    {
        (string text, string? imageCode) = Assert.Single(UnicodeEmoji.Split(emoji));

        Assert.Equal(emoji, text);
        Assert.Equal(expectedCode, imageCode);
    }

    // Twemoji's file names, as they are on the CDN: a name that is off by a variation selector is a
    // 404, and the emoji is a gap in the message.
    [Theory]
    [InlineData("\U0001F937\u200D\u2642\uFE0F", "1f937-200d-2642-fe0f")]
    [InlineData("\U0001F926\U0001F3FD\u200D\u2640\uFE0F", "1f926-1f3fd-200d-2640-fe0f")]
    [InlineData("\u2764\uFE0F\u200D\U0001F525", "2764-fe0f-200d-1f525")]
    [InlineData("\U0001F3F3\uFE0F\u200D\U0001F308", "1f3f3-fe0f-200d-1f308")]
    [InlineData("\u2764\uFE0F", "2764")]
    [InlineData("1\uFE0F\u20E3", "31-20e3")]
    public void Split_ShouldKeepTheVariationSelector_WhenTheSequenceIsJoined(string emoji, string expectedCode)
    {
        UnicodeEmoji.Split(emoji).Should().Equal((emoji, expectedCode));
    }

    [Fact]
    public void Split_keeps_normal_text_in_combined_runs()
    {
        var parts = UnicodeEmoji.Split("Hej 🐴 där").ToArray();

        Assert.Equal(3, parts.Length);
        Assert.Equal(("Hej ", null), parts[0]);
        Assert.Equal(("🐴", "1f434"), parts[1]);
        Assert.Equal((" där", null), parts[2]);
    }
}
