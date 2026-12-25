using System.Windows;
using System.Windows.Controls;
using TwitchOverlayHelper.Interop;
using TwitchOverlayHelper.Settings;

namespace TwitchOverlayHelper;

/// <summary>
/// Reading settings for the OBS dock, kept out of the dock itself, where space is scarce, and the
/// port the dock is served on.
/// </summary>
public partial class DockSettingsWindow : Window
{
    private readonly AppSettings _settings;
    private readonly Action _onChanged;
    private readonly Func<Task<string>> _restartServer;
    private bool _loading = true;

    /// <param name="restartServer">Restarts the server on the port in the settings and returns how it went, worded for the user.</param>
    public DockSettingsWindow(AppSettings settings, Action onChanged, Func<Task<string>> restartServer)
    {
        InitializeComponent();
        DarkTitleBar.Enable(this);
        _settings = settings;
        _onChanged = onChanged;
        _restartServer = restartServer;
        PortBox.Text = settings.DockServerPort.ToString();
        Populate();
        _loading = false;
    }

    private void Populate()
    {
        DockSettings dock = _settings.Dock;
        SelectByTag(ThemeBox, dock.Theme);
        FontBox.Text = dock.FontFamily;
        FontSizeSlider.Value = dock.FontSize;
        LineHeightSlider.Value = dock.LineHeight;
        LetterSlider.Value = dock.LetterSpacing;
        WordSlider.Value = dock.WordSpacing;
        GapSlider.Value = dock.MessageGap;
        PaceSlider.Value = dock.MessagesPerSecond;
        PinSecondsSlider.Value = dock.PinnedMentionSeconds;
        MaxMessagesSlider.Value = dock.MaxMessages;
        PinMentionsCheck.IsChecked = dock.PinMentions;
        ZebraCheck.IsChecked = dock.ZebraRows;
        NameLineCheck.IsChecked = dock.NameOnOwnLine;
        BadgesCheck.IsChecked = dock.ShowBadges;
        TimestampsCheck.IsChecked = dock.ShowTimestamps;
        NameColorsCheck.IsChecked = dock.UseTwitchNameColors;
        EmotesCheck.IsChecked = dock.ShowEmotes;
        GiantEmotesCheck.IsChecked = dock.GiantEmotes;
        GifsCheck.IsChecked = dock.ShowGifs;
        LinksCheck.IsChecked = dock.CollapseLinks;
        ShoutingCheck.IsChecked = dock.CalmShouting;
        CommandsCheck.IsChecked = dock.DimCommands;
        EventSubsCheck.IsChecked = dock.Events.Subs;
        EventRaidsCheck.IsChecked = dock.Events.Raids;
        EventAnnouncementsCheck.IsChecked = dock.Events.Announcements;
        EventBitsCheck.IsChecked = dock.Events.Bits;
        EventMilestonesCheck.IsChecked = dock.Events.Milestones;
        EventRewardsCheck.IsChecked = dock.Events.Rewards;
        EventShoutoutsCheck.IsChecked = dock.Events.Shoutouts;
        EventHypeCheck.IsChecked = dock.Events.HypeTrain;
        EventOtherCheck.IsChecked = dock.Events.Other;
        UpdateValueLabels();
    }

    private void Setting_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;

        DockSettings dock = _settings.Dock;
        dock.Theme = (ThemeBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "cream";
        dock.FontFamily = string.IsNullOrWhiteSpace(FontBox.Text) ? "Verdana" : FontBox.Text.Trim();
        dock.FontSize = FontSizeSlider.Value;
        dock.LineHeight = LineHeightSlider.Value;
        dock.LetterSpacing = LetterSlider.Value;
        dock.WordSpacing = WordSlider.Value;
        dock.MessageGap = GapSlider.Value;
        dock.MessagesPerSecond = PaceSlider.Value;
        dock.PinnedMentionSeconds = (int)Math.Round(PinSecondsSlider.Value);
        dock.MaxMessages = (int)Math.Round(MaxMessagesSlider.Value);
        dock.PinMentions = PinMentionsCheck.IsChecked == true;
        dock.ZebraRows = ZebraCheck.IsChecked == true;
        dock.NameOnOwnLine = NameLineCheck.IsChecked == true;
        dock.ShowBadges = BadgesCheck.IsChecked == true;
        dock.ShowTimestamps = TimestampsCheck.IsChecked == true;
        dock.UseTwitchNameColors = NameColorsCheck.IsChecked == true;
        dock.ShowEmotes = EmotesCheck.IsChecked == true;
        dock.GiantEmotes = GiantEmotesCheck.IsChecked == true;
        dock.ShowGifs = GifsCheck.IsChecked == true;
        dock.CollapseLinks = LinksCheck.IsChecked == true;
        dock.CalmShouting = ShoutingCheck.IsChecked == true;
        dock.DimCommands = CommandsCheck.IsChecked == true;
        dock.Events.Subs = EventSubsCheck.IsChecked == true;
        dock.Events.Raids = EventRaidsCheck.IsChecked == true;
        dock.Events.Announcements = EventAnnouncementsCheck.IsChecked == true;
        dock.Events.Bits = EventBitsCheck.IsChecked == true;
        dock.Events.Milestones = EventMilestonesCheck.IsChecked == true;
        dock.Events.Rewards = EventRewardsCheck.IsChecked == true;
        dock.Events.Shoutouts = EventShoutoutsCheck.IsChecked == true;
        dock.Events.HypeTrain = EventHypeCheck.IsChecked == true;
        dock.Events.Other = EventOtherCheck.IsChecked == true;
        dock.Normalize();

        UpdateValueLabels();
        _onChanged();
    }

    private void UpdateValueLabels()
    {
        DockSettings dock = _settings.Dock;
        FontSizeValue.Text = $"{dock.FontSize:0} px";
        LineHeightValue.Text = $"{dock.LineHeight:0.00}×";
        LetterValue.Text = $"{dock.LetterSpacing:P0}";
        WordValue.Text = $"{dock.WordSpacing:P0}";
        GapValue.Text = $"{dock.MessageGap:0} px";
        PaceValue.Text = dock.MessagesPerSecond > 0 ? $"{dock.MessagesPerSecond:0.#}/sek" : "ingen broms";
        PinSecondsValue.Text = $"{dock.PinnedMentionSeconds} s";
        MaxMessagesValue.Text = dock.MaxMessages.ToString();
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        _settings.Dock = new DockSettings();
        _loading = true;
        Populate();
        _loading = false;
        _onChanged();
    }

    private async void ChangePort_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(PortBox.Text.Trim(), out int port) || port is < AppSettings.MinServerPort or > AppSettings.MaxServerPort)
        {
            PortStatus.Text = $"Skriv ett tal mellan {AppSettings.MinServerPort} och {AppSettings.MaxServerPort}.";
            return;
        }

        PortButton.IsEnabled = false;
        _settings.DockServerPort = port;
        PortStatus.Text = await _restartServer();
        PortButton.IsEnabled = true;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private static void SelectByTag(ComboBox box, string tag)
    {
        foreach (object item in box.Items)
            if (item is ComboBoxItem option && string.Equals(option.Tag?.ToString(), tag, StringComparison.Ordinal))
            {
                box.SelectedItem = option;
                return;
            }
        box.SelectedIndex = 0;
    }
}
