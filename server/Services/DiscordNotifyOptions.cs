using DraftLeague.Web.Models;

namespace DraftLeague.Web.Services;

public enum DiscordDelivery
{
    Dm,
    Channel,
    DmThenChannel,
}

/// <summary>Settings for the coach reminders, bound from <see cref="Section"/>.</summary>
public sealed class DiscordNotifyOptions
{
    public const string Section = "Discord:Notify";

    /// <summary>False plans and sends nothing. Only the live watchdog turns it on.</summary>
    public bool Enabled { get; set; }
    public DiscordDelivery PickDelivery { get; set; } = DiscordDelivery.Channel;
    public DiscordDelivery MatchDelivery { get; set; } = DiscordDelivery.DmThenChannel;
    /// <summary>Where draft turns are announced, and match reminders too unless
    /// <see cref="MatchChannelId"/> is set.</summary>
    public string? ChannelId { get; set; }
    public string? MatchChannelId { get; set; }
    public string SiteUrl { get; set; } = "https://zst.loomhozer.ca/";
    public DayOfWeek NoticeDay { get; set; } = DayOfWeek.Monday;
    public TimeSpan NoticeTime { get; set; } = TimeSpan.Zero;
    public DayOfWeek ReminderDay { get; set; } = DayOfWeek.Saturday;
    public TimeSpan ReminderTime { get; set; } = new(9, 0, 0);
    public string TimeZone { get; set; } = "America/Toronto";
    public int PollSeconds { get; set; } = 15;
    public int MaxAttempts { get; set; } = 5;

    /// <summary>Test target: every message goes to this id instead of the coach.</summary>
    public string? RedirectUserId { get; set; }

    public string? ChannelFor(DiscordReminderKind kind)
        => kind == DiscordReminderKind.PickUp || string.IsNullOrWhiteSpace(MatchChannelId) ? ChannelId : MatchChannelId;

    public DiscordDelivery DeliveryFor(DiscordReminderKind kind)
        => kind == DiscordReminderKind.PickUp ? PickDelivery : MatchDelivery;
}
