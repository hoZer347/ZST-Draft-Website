using DraftLeague.Web.Models;

namespace DraftLeague.Web.Services;

public enum DiscordDelivery
{
    Dm,
    Channel,
}

/// <summary>Settings for the coach reminders, bound from <see cref="Section"/>.</summary>
public sealed class DiscordNotifyOptions
{
    public const string Section = "Discord:Notify";

    /// <summary>False plans and sends nothing. Only the live watchdog turns it on.</summary>
    public bool Enabled { get; set; }
    public DiscordDelivery PickDelivery { get; set; } = DiscordDelivery.Channel;
    public DiscordDelivery MatchDelivery { get; set; } = DiscordDelivery.Dm;
    /// <summary>Where anything sent by <see cref="DiscordDelivery.Channel"/> is posted.</summary>
    public string? ChannelId { get; set; }
    /// <summary>Where official match start announcements are posted.</summary>
    public string? ReplaysChannelId { get; set; }
    /// <summary>The Showdown client a start announcement's watch link opens a battle room on.</summary>
    public string WatchUrl { get; set; } = "https://play.loomhozer.ca/";
    /// <summary>How long after a battle starts its announcement may still go out.</summary>
    public TimeSpan StartWindow { get; set; } = TimeSpan.FromHours(1);
    public string SiteUrl { get; set; } = "https://zst.loomhozer.ca/";
    public DayOfWeek NoticeDay { get; set; } = DayOfWeek.Monday;
    public TimeSpan NoticeTime { get; set; } = TimeSpan.Zero;
    public DayOfWeek ReminderDay { get; set; } = DayOfWeek.Saturday;
    public TimeSpan ReminderTime { get; set; } = new(9, 0, 0);
    public string TimeZone { get; set; } = "America/Toronto";
    public int PollSeconds { get; set; } = 15;
    public int MaxAttempts { get; set; } = 5;

    public DiscordDelivery DeliveryFor(DiscordReminderKind kind)
        => kind == DiscordReminderKind.PickUp ? PickDelivery : MatchDelivery;
}
