using System.Net.Http.Json;
using DraftLeague.Web.Api;
using DraftLeague.Web.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DraftLeague.Web.Tests;

/// <summary>
/// The regular season's weeks start the Monday after the draft finishes, each due by its
/// Sunday 23:59 UTC, so the first week is never cut short by a draft that ran into it.
/// </summary>
public sealed class ScheduleAfterDraftTests : DraftScenarioBase
{
    private const int DaysPerWeek = 7;
    private const int PickGuard = 100;

    [Theory]
    [InlineData("2026-12-11T18:00:00Z", "2026-12-20T23:59:00Z")]
    [InlineData("2026-12-14T00:30:00Z", "2026-12-27T23:59:00Z")]
    [InlineData("2026-12-13T23:59:00Z", "2026-12-20T23:59:00Z")]
    [InlineData("2026-12-12T03:00:00Z", "2026-12-20T23:59:00Z")]
    public void WeekOneIsDueTheSundayOfTheWeekAfterTheDraft(string completedAt, string expected)
    {
        Assert.Equal(
            DateTimeOffset.Parse(expected),
            ScheduleApi.FirstDueAfterDraft(DateTimeOffset.Parse(completedAt)));
    }

    [Fact]
    public async Task FinishingTheDraftMovesEveryWeekPastIt()
    {
        var (admin, draftId, byTeam) = await StartWithAsync("p1", "p2", "p3", "p4");
        var leagueId = Int(await StateAsync(admin, draftId), "leagueId");

        await DraftToTheEndAsync(admin, draftId, byTeam);
        var finished = DateTimeOffset.UtcNow;

        var weeks = await WeeksAsync(leagueId);
        Assert.NotEmpty(weeks);
        var firstDue = ScheduleApi.FirstDueAfterDraft(finished);
        Assert.All(weeks, w => Assert.Equal(firstDue.AddDays(DaysPerWeek * (w.Week - 1)), w.Due));
    }

    [Fact]
    public async Task StartingTheDraftStillShowsASchedule()
    {
        var (admin, draftId, _) = await StartWithAsync("p1", "p2");
        var leagueId = Int(await StateAsync(admin, draftId), "leagueId");

        Assert.All(await WeeksAsync(leagueId), w => Assert.NotNull(w.Due));
    }

    private async Task<List<(int Week, DateTimeOffset? Due)>> WeeksAsync(int leagueId)
    {
        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var rows = await db.Matches.Where(m => m.LeagueId == leagueId && m.PlayoffRound == null)
            .Select(m => new { m.Week, m.ScheduledFor })
            .ToListAsync();
        return rows.Select(r => (r.Week, r.ScheduledFor)).ToList();
    }

    /// <summary>Every coach on the clock takes the first option of their first open tier
    /// until the draft completes.</summary>
    private static async Task DraftToTheEndAsync(HttpClient admin, int draftId, Dictionary<int, HttpClient> byTeam)
    {
        for (var guard = 0; guard < PickGuard; guard++)
        {
            var state = await StateAsync(admin, draftId);
            if (state.GetProperty("state").GetString() == "Complete")
                return;

            var teamId = Int(state, "onClockTeamId");
            var client = byTeam[teamId];
            (await client.PostAsJsonAsync($"/api/drafts/{draftId}/offer", new { teamId, tier = NextTier(state, teamId) }))
                .EnsureSuccessStatusCode();
            var offered = (await StateAsync(admin, draftId)).GetProperty("offered").EnumerateArray().First();
            (await client.PostAsJsonAsync(
                $"/api/drafts/{draftId}/pick",
                new { teamId, pokemonEntryId = Int(offered, "pokemonEntryId") })).EnsureSuccessStatusCode();
        }
        throw new InvalidOperationException("the draft never completed");
    }
}
