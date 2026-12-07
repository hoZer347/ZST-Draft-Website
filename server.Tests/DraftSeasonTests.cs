using System.Net.Http.Json;
using System.Text.Json;
using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DraftLeague.Web.Tests;

/// <summary>
/// The Draft tab's season selector: a past season's draft reads back as it was, marked
/// not current, with no ready-up or turn countdown; the current season's stays live.
/// </summary>
public sealed class DraftSeasonTests : IAsyncLifetime
{
    private const string Me = "me-coach";
    private const string OldCoach = "old-coach";
    private const string OldAvatar = "https://avatars.example/old.png";
    private static readonly TimeSpan PastSeasonAge = TimeSpan.FromDays(400);

    private readonly DraftLeagueFactory _factory = new();
    private int _pastLeagueId;
    private int _currentLeagueId;
    private int _pastDraftId;
    private int _currentDraftId;
    private int _oldTeamId;

    public async Task InitializeAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Leagues.ExecuteDeleteAsync();

        var past = new League { Name = "Past", OwnerId = "owner", CreatedAt = DateTimeOffset.UtcNow - PastSeasonAge };
        var current = new League { Name = "Current", OwnerId = "owner" };
        db.Leagues.AddRange(past, current);
        await db.SaveChangesAsync();
        (_pastLeagueId, _currentLeagueId) = (past.Id, current.Id);

        var mew = new PokemonEntry { LeagueId = past.Id, Name = "Mew", Tier = Tier.S, Sprite = "mew", DexNumber = 151 };
        var ditto = new PokemonEntry { LeagueId = past.Id, Name = "Ditto", Tier = Tier.C, Sprite = "ditto", DexNumber = 132 };
        db.Pokemon.AddRange(mew, ditto);
        var oldTeam = new Team { LeagueId = past.Id, Name = "Old", CoachName = "Old", CoachId = OldCoach };
        var myOldTeam = new Team { LeagueId = past.Id, Name = "Me", CoachName = "Me", CoachId = Me };
        db.Teams.AddRange(oldTeam, myOldTeam);
        db.Users.Add(new User { DiscordId = OldCoach, Username = "Old", AvatarHash = OldAvatar });
        var pastDraft = new Draft { LeagueId = past.Id, State = DraftState.Running };
        var currentDraft = new Draft { LeagueId = current.Id, State = DraftState.NotStarted };
        db.Drafts.AddRange(pastDraft, currentDraft);
        await db.SaveChangesAsync();
        (_pastDraftId, _currentDraftId, _oldTeamId) = (pastDraft.Id, currentDraft.Id, oldTeam.Id);

        db.DraftSlots.AddRange(
            new DraftSlot { DraftId = pastDraft.Id, Position = 0, TeamId = oldTeam.Id },
            new DraftSlot { DraftId = pastDraft.Id, Position = 1, TeamId = myOldTeam.Id });
        db.Picks.AddRange(
            new Pick { DraftId = pastDraft.Id, TeamId = oldTeam.Id, PickNumber = 1, PokemonEntry = mew, Tier = Tier.S },
            new Pick { DraftId = pastDraft.Id, TeamId = myOldTeam.Id, PickNumber = 2, PokemonEntry = ditto, Tier = Tier.C });
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync() => await ((IAsyncLifetime)_factory).DisposeAsync();

    private async Task<JsonElement> DraftAsync(int draftId)
    {
        var client = await _factory.SignedInAsAsync(Me);
        return await client.GetFromJsonAsync<JsonElement>($"/api/drafts/{draftId}");
    }

    [Fact]
    public async Task Every_season_lists_its_draft_newest_first()
    {
        var client = await _factory.SignedInAsAsync(Me);

        var drafts = await client.GetFromJsonAsync<JsonElement>("/api/drafts");

        Assert.Equal(
            [(_currentDraftId, _currentLeagueId), (_pastDraftId, _pastLeagueId)],
            drafts.EnumerateArray().Select(d => (d.GetProperty("id").GetInt32(), d.GetProperty("leagueId").GetInt32())));
    }

    [Fact]
    public async Task A_past_seasons_draft_is_not_current_and_offers_no_ready_up_or_countdown()
    {
        var state = await DraftAsync(_pastDraftId);

        Assert.False(state.GetProperty("current").GetBoolean());
        Assert.False(state.GetProperty("canReady").GetBoolean());
        Assert.Equal(JsonValueKind.Null, state.GetProperty("picksUntilMyTurn").ValueKind);
    }

    [Fact]
    public async Task A_past_seasons_draft_keeps_its_picks_and_their_tiers()
    {
        var state = await DraftAsync(_pastDraftId);

        Assert.Equal(
            [("Mew", "S"), ("Ditto", "C")],
            state.GetProperty("picks").EnumerateArray()
                .Select(p => (p.GetProperty("name").GetString(), p.GetProperty("tier").GetString())));
    }

    [Fact]
    public async Task Each_team_carries_its_coachs_avatar()
    {
        var state = await DraftAsync(_pastDraftId);

        var oldTeam = state.GetProperty("teams").EnumerateArray().Single(t => t.GetProperty("id").GetInt32() == _oldTeamId);
        Assert.Equal(OldAvatar, oldTeam.GetProperty("avatarUrl").GetString());
    }

    [Fact]
    public async Task A_seasons_coach_list_carries_each_coachs_avatar()
    {
        var client = await _factory.SignedInAsAsync(Me);

        var coaches = await client.GetFromJsonAsync<JsonElement>($"/api/teams?season={_pastLeagueId}");

        Assert.Equal(
            [(Me, null), (OldCoach, OldAvatar)],
            coaches.EnumerateArray()
                .Select(c => (c.GetProperty("discordId").GetString(), c.GetProperty("avatarUrl").GetString()))
                .OrderBy(c => c.Item1, StringComparer.Ordinal));
    }

    [Fact]
    public async Task The_current_seasons_draft_is_current_and_open_to_ready_up()
    {
        var state = await DraftAsync(_currentDraftId);

        Assert.True(state.GetProperty("current").GetBoolean());
        Assert.True(state.GetProperty("canReady").GetBoolean());
    }
}
