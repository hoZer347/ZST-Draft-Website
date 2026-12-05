using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using DraftLeague.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Net.Http.Json;

namespace DraftLeague.Web.Tests;

/// <summary>
/// The engine records when each coach went on the clock, so Draft Stats can time
/// every turn: the draft holds the running turn's start and each pick or skip keeps it.
/// </summary>
public class DraftSpeedClockTests : DraftScenarioBase
{
    private async Task<T> InDbAsync<T>(Func<AppDbContext, Task<T>> read)
    {
        using var scope = Factory.Services.CreateScope();
        return await read(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private Task<Draft> DraftAsync(int draftId) =>
        InDbAsync(db => db.Drafts.AsNoTracking().Include(d => d.League).SingleAsync(d => d.Id == draftId));

    [Fact]
    public async Task Starting_the_draft_puts_the_first_coach_on_the_clock_now()
    {
        var before = DateTimeOffset.UtcNow;
        var (_, draftId, _) = await StartWithAsync("coach-1", "coach-2");

        var draft = await DraftAsync(draftId);
        Assert.NotNull(draft.TurnStartedAt);
        Assert.InRange(draft.TurnStartedAt!.Value, before, DateTimeOffset.UtcNow);
        Assert.Equal(draft.TurnStartedAt + TimeSpan.FromSeconds(draft.League.PickTimerSeconds), draft.PickDeadline);
    }

    [Fact]
    public async Task A_pick_keeps_its_turn_start_and_the_next_turn_starts_when_it_was_made()
    {
        var (admin, draftId, byTeam) = await StartWithAsync("coach-1", "coach-2");
        var started = (await DraftAsync(draftId)).TurnStartedAt;

        await PickOnceAsync(admin, draftId, byTeam);

        var pick = await InDbAsync(db => db.Picks.AsNoTracking().SingleAsync(p => p.DraftId == draftId));
        Assert.Equal(started, pick.TurnStartedAt);
        Assert.True((await DraftAsync(draftId)).TurnStartedAt >= pick.MadeAt);
    }

    [Fact]
    public async Task A_chosen_skip_keeps_its_turn_start()
    {
        var (admin, draftId, byTeam) = await StartWithAsync("coach-1", "coach-2");
        var started = (await DraftAsync(draftId)).TurnStartedAt;
        var onClock = Int(await StateAsync(admin, draftId), "onClockTeamId");

        (await byTeam[onClock].PostAsJsonAsync($"/api/drafts/{draftId}/skip", new { teamId = onClock })).EnsureSuccessStatusCode();

        var skip = await InDbAsync(db => db.DraftSkips.AsNoTracking().SingleAsync(s => s.DraftId == draftId));
        Assert.Equal(started, skip.TurnStartedAt);
    }

    [Fact]
    public async Task A_timed_out_turn_keeps_its_turn_start()
    {
        var (_, draftId, _) = await StartWithAsync("coach-1", "coach-2");
        var started = (await DraftAsync(draftId)).TurnStartedAt;

        using (var scope = Factory.Services.CreateScope())
            Assert.True((await scope.ServiceProvider.GetRequiredService<DraftEngine>().AutoPickAsync(draftId)).Ok);

        var skip = await InDbAsync(db => db.DraftSkips.AsNoTracking().SingleAsync(s => s.DraftId == draftId));
        Assert.Equal(started, skip.TurnStartedAt);
    }

    [Fact]
    public async Task Undoing_a_pick_restarts_the_clock_for_the_coach_put_back_on_it()
    {
        var (admin, draftId, byTeam) = await StartWithAsync("coach-1", "coach-2");
        await PickOnceAsync(admin, draftId, byTeam);
        var beforeUndo = DateTimeOffset.UtcNow;

        (await admin.PostAsync($"/api/drafts/{draftId}/rollback", null)).EnsureSuccessStatusCode();

        Assert.True((await DraftAsync(draftId)).TurnStartedAt >= beforeUndo);
    }

    [Fact]
    public async Task Aborting_stops_the_clock()
    {
        var (admin, draftId, _) = await StartWithAsync("coach-1", "coach-2");

        (await admin.PostAsync($"/api/admin/drafts/{draftId}/abort", null)).EnsureSuccessStatusCode();

        var draft = await DraftAsync(draftId);
        Assert.Null(draft.TurnStartedAt);
        Assert.Null(draft.PickDeadline);
    }
}
