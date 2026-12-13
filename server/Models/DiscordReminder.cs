namespace DraftLeague.Web.Models;

public enum DiscordReminderKind
{
    PickUp = 0,
    MatchUpcoming = 1,
    MatchSaturday = 2,
    MatchStart = 3,
}

/// <summary>A message the bot owes a coach. The unique Key is what makes planning
/// idempotent: a reminder is queued once and never sent twice.</summary>
public sealed class DiscordReminder
{
    public int Id { get; set; }
    public required string Key { get; set; }
    public int LeagueId { get; set; }
    public required string UserId { get; set; }
    public DiscordReminderKind Kind { get; set; }
    public required string Content { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? SentAt { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset? NextAttemptAt { get; set; }
    public string? FailureReason { get; set; }
}
