using AwesomeAssertions;
using TwitchOverlayHelper.Bot;
using TwitchOverlayHelper.Models;
using TwitchOverlayHelper.Settings;

namespace TwitchOverlayHelper.Tests;

/// <summary>What is typed in the bot window, as the running bot gets to use it.</summary>
public sealed class BotSettingsRowTests
{
    [Theory]
    [InlineData("discord")]
    [InlineData("!discord ")]
    [InlineData("!discord länk")]
    public async Task Apply_ShouldMakeTheCommandAnswerAtOnce_HoweverItWasTyped(string typed)
    {
        var command = new BotCommand { Response = "exempel.se/discord" };
        await using var app = new BotHarness(bot => bot.Commands.Add(command));

        var row = new BotCommandRow(command) { Command = typed };
        row.Apply();
        app.Bot.OnChatMessage(new ChatMessage("m1", "Kajsa", "!discord", null, [], false, false, DateTimeOffset.Now) { UserLogin = "kajsa", UserId = "7" });

        (await app.Chat.WaitFor(1)).Should().Equal("exempel.se/discord");
        row.Command.Should().Be(typed, "the box keeps what was typed");
    }

    [Theory]
    [InlineData("")]
    [InlineData("!")]
    [InlineData(" ! ")]
    public void Apply_ShouldLeaveTheRowWithoutACommand_WhenNoWordIsTypedYet(string typed)
    {
        var command = new BotCommand { Response = "exempel.se/discord" };

        new BotCommandRow(command) { Command = typed }.Apply();

        command.Command.Should().BeEmpty();
        command.IsUsable.Should().BeFalse();
    }

    [Fact]
    public void Apply_ShouldPutTheShippedWordingBack_WhenTheTemplateIsEmptied()
    {
        var settings = new BotSettings();
        settings.Normalize();
        BotMessageRule rule = settings.Rule(BotFlow.Welcome);
        string shipped = rule.Template;

        var row = new BotFlowRow(rule, settings) { Template = "" };
        row.Apply(rule, settings);

        rule.Template.Should().Be(shipped);
        row.Preview.Should().Be("→ Välkommen till chatten, @Kajsa!");
    }
}
