using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DraftLeague.Web.Services;

/// <summary>
/// Messages coaches of the current season when their draft turn starts, when their match
/// week starts and when a match is still unplayed on the reminder day. Each reminder is
/// a <see cref="DiscordReminder"/> row keyed by what it is about, so a restart or a
/// repeated poll never sends one twice. Does nothing unless Discord:Notify:Enabled, and
/// nothing outside the live process unless pointed at a local stub (<see cref="DiscordApi.MaySend(IConfiguration)"/>).
/// </summary>
public sealed class DiscordReminders(
    IServiceScopeFactory scopes,
    IOptionsMonitor<DiscordNotifyOptions> options,
    IConfiguration config,
    TimeProvider clock,
    ILogger<DiscordReminders> log) : BackgroundService
{
    private const string NoLongerDue = "no longer due";
    private const string GaveUp = "gave up after repeated retries";
    private const int BackoffBaseSeconds = 30;
    private const int BackoffCapMinutes = 30;
    private const int MinPollSeconds = 1;
    private static readonly TimeSpan StartDelay = TimeSpan.FromSeconds(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartDelay, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await RunOnceAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    log.LogWarning(ex, "Discord reminder run failed");
                }
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(MinPollSeconds, options.CurrentValue.PollSeconds)), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Plans, queues and delivers what is due and returns how many were sent.</summary>
    public async Task<int> RunOnceAsync(CancellationToken ct = default)
    {
        var opts = options.CurrentValue;
        if (!opts.Enabled || !DiscordApi.MaySend(config)) return 0;

        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var messenger = scope.ServiceProvider.GetRequiredService<IDiscordMessenger>();
        var now = clock.GetUtcNow();

        var plan = await DiscordReminderPlanner.PlanAsync(db, opts, now, ct);
        await QueueAsync(db, plan, now, ct);

        var planKeys = plan.Select(p => p.Key).ToHashSet();
        var due = await db.DiscordReminders
            .Where(r => r.SentAt == null && r.FailureReason == null && (r.NextAttemptAt == null || r.NextAttemptAt <= now))
            .OrderBy(r => r.CreatedAt)
            .ThenBy(r => r.Id)
            .ToListAsync(ct);

        var sent = 0;
        foreach (var reminder in due)
        {
            if (!planKeys.Contains(reminder.Key))
                reminder.FailureReason = NoLongerDue;
            else if (await DeliverAsync(messenger, reminder, opts, now, ct))
                sent++;
            await db.SaveChangesAsync(ct);
        }
        return sent;
    }

    private static async Task QueueAsync(
        AppDbContext db,
        List<DiscordReminderPlanner.Planned> plan,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (plan.Count == 0) return;

        var keys = plan.Select(p => p.Key).ToList();
        var existing = (await db.DiscordReminders.Where(r => keys.Contains(r.Key)).Select(r => r.Key).ToListAsync(ct)).ToHashSet();
        foreach (var item in plan.Where(p => !existing.Contains(p.Key)))
        {
            db.DiscordReminders.Add(new DiscordReminder
            {
                Key = item.Key,
                LeagueId = item.LeagueId,
                UserId = item.UserId,
                Kind = item.Kind,
                Content = item.Content,
                CreatedAt = now,
            });
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                db.ChangeTracker.Clear();
            }
        }
    }

    private async Task<bool> DeliverAsync(
        IDiscordMessenger messenger,
        DiscordReminder reminder,
        DiscordNotifyOptions opts,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var result = reminder.Kind == DiscordReminderKind.MatchStart
            ? await messenger.AnnounceAsync(opts.ReplaysChannelId, reminder.Content, ct)
            : await messenger.SendAsync(
                reminder.UserId,
                reminder.Content,
                opts.DeliveryFor(reminder.Kind),
                opts.ChannelId,
                ct);
        switch (result.Outcome)
        {
            case DiscordSendOutcome.Sent:
                reminder.SentAt = now;
                log.LogInformation("Sent {Kind} reminder {Key} to {User}", reminder.Kind, reminder.Key, reminder.UserId);
                return true;

            case DiscordSendOutcome.Retry:
                reminder.Attempts++;
                if (reminder.Attempts >= opts.MaxAttempts)
                    reminder.FailureReason = result.Error ?? GaveUp;
                else
                    reminder.NextAttemptAt = now + (result.RetryAfter ?? Backoff(reminder.Attempts));
                log.LogWarning("Reminder {Key} will retry ({Attempts}/{Max}): {Error}", reminder.Key, reminder.Attempts, opts.MaxAttempts, result.Error);
                return false;

            default:
                reminder.FailureReason = result.Error ?? "failed";
                log.LogWarning("Reminder {Key} to {User} failed: {Error}", reminder.Key, reminder.UserId, result.Error);
                return false;
        }
    }

    private static TimeSpan Backoff(int attempts)
    {
        var cap = TimeSpan.FromMinutes(BackoffCapMinutes);
        var seconds = BackoffBaseSeconds * Math.Pow(2, attempts - 1);
        return seconds >= cap.TotalSeconds ? cap : TimeSpan.FromSeconds(seconds);
    }
}
