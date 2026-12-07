using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DraftLeague.Web.Data;
using DraftLeague.Web.Models;
using DraftLeague.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DraftLeague.Web.Tests;

/// <summary>
/// Two coaches on the clock at once, each holding a saved set in every tier they owe
/// that no other coach can be rolled or pick from.
/// </summary>
public class ParallelDraftTests : DraftScenarioBase
{
	private const int ClockSweepTimeoutSeconds = 15;
	private const int ClockPollMilliseconds = 100;
	private const int ConcurrentRounds = 6;
	private const int ClockSettleMilliseconds = 2500;

	private static readonly string[] Tiers = ["S", "A", "B", "C"];

	private sealed record Reservation(int Position, int TeamId, int PokemonEntryId, Tier Tier, bool Revealed);

	private sealed record ActiveSlot(int Position, int TeamId, DateTimeOffset? TurnStartedAt, DateTimeOffset? PickDeadline);

	#region Helpers

	private static List<JsonElement> OnClock(JsonElement state) =>
		state.GetProperty("onClock").EnumerateArray().ToList();

	private static List<int> OnClockTeams(JsonElement state) =>
		OnClock(state).Select(c => Int(c, "teamId")).ToList();

	private static List<int> OfferedFor(JsonElement state, int teamId) =>
		OnClock(state).First(c => Int(c, "teamId") == teamId)
			.GetProperty("offered").EnumerateArray().Select(o => Int(o, "pokemonEntryId")).ToList();

	private async Task<List<Reservation>> ReservationsAsync(int draftId)
	{
		using var scope = Factory.Services.CreateScope();
		var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
		return await db.OfferedOptions.AsNoTracking()
			.Where(o => o.DraftId == draftId)
			.Select(o => new Reservation(o.Position, o.TeamId, o.PokemonEntryId, o.Tier, o.Revealed))
			.ToListAsync();
	}

	private async Task<List<ActiveSlot>> ActiveSlotsAsync(int draftId)
	{
		using var scope = Factory.Services.CreateScope();
		var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
		return (await db.DraftSlots.AsNoTracking()
				.Where(s => s.DraftId == draftId && s.Held)
				.Select(s => new ActiveSlot(s.Position, s.TeamId, s.TurnStartedAt, s.PickDeadline))
				.ToListAsync())
			.OrderBy(s => s.Position)
			.ToList();
	}

	/// <summary>
	/// The rules that must hold after every action: the window is the next one or two
	/// open turns, only each coach's earliest turn runs a clock, sets exist only for
	/// turns in the window, no mon is saved twice or already drafted, every saved mon
	/// is eligible for its coach (dex clause, one mega), and no set holds more than a
	/// roll offers.
	/// </summary>
	private async Task AssertInvariantsAsync(int draftId)
	{
		using var scope = Factory.Services.CreateScope();
		var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
		var draft = await db.Drafts.AsNoTracking()
			.Include(d => d.League).ThenInclude(l => l.TierRules)
			.FirstAsync(d => d.Id == draftId);
		var held = await ActiveSlotsAsync(draftId);
		var rows = await db.OfferedOptions.AsNoTracking()
			.Where(o => o.DraftId == draftId)
			.Include(o => o.PokemonEntry)
			.ToListAsync();

		if (draft.State != DraftState.Running)
		{
			Assert.Empty(held);
			Assert.Empty(rows);
			return;
		}

		var open = (await db.DraftSlots.AsNoTracking()
				.Where(s => s.DraftId == draftId && !s.Done)
				.Select(s => s.Position)
				.ToListAsync())
			.Order()
			.ToList();
		Assert.Equal(open.Take(2), held.Select(s => s.Position));
		Assert.Equal(open[0], draft.CurrentIndex);
		foreach (var team in held.GroupBy(s => s.TeamId))
		{
			Assert.NotNull(team.First().PickDeadline);
			Assert.All(team.Skip(1), s => Assert.Null(s.PickDeadline));
		}

		var byPosition = held.ToDictionary(s => s.Position, s => s.TeamId);
		Assert.All(rows, r => Assert.Equal(byPosition[r.Position], r.TeamId));
		Assert.Equal(rows.Count, rows.Select(r => r.PokemonEntryId).Distinct().Count());
		Assert.All(rows, r => Assert.Null(r.PokemonEntry.DraftedByTeamId));
		Assert.All(rows, r => Assert.Equal(r.PokemonEntry.Tier, r.Tier));

		foreach (var slot in held)
		{
			var mine = rows.Where(r => r.Position == slot.Position).ToList();
			var roster = await db.Pokemon.AsNoTracking().Where(p => p.DraftedByTeamId == slot.TeamId).ToListAsync();
			var heldDex = roster.Where(p => p.DexNumber > 0).Select(p => p.DexNumber).ToHashSet();
			Assert.DoesNotContain(mine, r => heldDex.Contains(r.PokemonEntry.DexNumber));
			if (roster.Any(p => DraftEngine.IsMega(p.Name, p.Sprite)))
				Assert.DoesNotContain(mine, r => DraftEngine.IsMega(r.PokemonEntry.Name, r.PokemonEntry.Sprite));

			Assert.True(mine.Where(r => r.Revealed).Select(r => r.Tier).Distinct().Count() <= 1);
			foreach (var rule in draft.League.TierRules)
			{
				Assert.True(mine.Count(r => r.Tier == rule.Tier) <= rule.OptionsOffered);
				var owed = rule.SlotsPerTeam - roster.Count(p => p.Tier == rule.Tier);
				if (owed <= 0)
					Assert.DoesNotContain(mine, r => r.Tier == rule.Tier);
			}
		}
	}

	private static async Task OfferAsync(HttpClient client, int draftId, int teamId, int tier) =>
		(await client.PostAsJsonAsync($"/api/drafts/{draftId}/offer", new { teamId, tier })).EnsureSuccessStatusCode();

	private static Task<HttpResponseMessage> PickAsync(HttpClient client, int draftId, int teamId, int pokemonEntryId) =>
		client.PostAsJsonAsync($"/api/drafts/{draftId}/pick", new { teamId, pokemonEntryId });

	/// <summary>Opens the tier the team owes and picks its first option.</summary>
	private async Task<int> PickForAsync(HttpClient admin, int draftId, Dictionary<int, HttpClient> byTeam, int teamId)
	{
		var s = await StateAsync(admin, draftId);
		await OfferAsync(byTeam[teamId], draftId, teamId, NextTier(s, teamId));
		var id = OfferedFor(await StateAsync(admin, draftId), teamId).First();
		(await PickAsync(byTeam[teamId], draftId, teamId, id)).EnsureSuccessStatusCode();
		return id;
	}

	private async Task SetDeadlineAsync(int draftId, int teamId, DateTimeOffset deadline)
	{
		using var scope = Factory.Services.CreateScope();
		var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
		var slot = await db.DraftSlots.FirstAsync(s => s.DraftId == draftId && s.TeamId == teamId && s.Held && s.PickDeadline != null);
		slot.PickDeadline = deadline;
		await db.SaveChangesAsync();
	}

	private async Task SetSkipsAsync(int teamId, int skips)
	{
		using var scope = Factory.Services.CreateScope();
		var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
		(await db.Teams.FirstAsync(t => t.Id == teamId)).SkipsRemaining = skips;
		await db.SaveChangesAsync();
	}

	/// <summary>Keeps only the first <paramref name="keep"/> undrafted mons of a tier in the pool.</summary>
	private async Task ShrinkTierAsync(Tier tier, int keep)
	{
		using var scope = Factory.Services.CreateScope();
		var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
		var ids = await db.Pokemon.Where(p => p.Tier == tier).OrderBy(p => p.Id).Select(p => p.Id).Skip(keep).ToListAsync();
		await db.Pokemon.Where(p => ids.Contains(p.Id)).ExecuteDeleteAsync();
	}

	private static int TierOrdinal(string tier) => Array.IndexOf(Tiers, tier);

	#endregion

	#region Slots

	[Fact]
	public async Task The_first_two_coaches_in_order_go_on_the_clock_together()
	{
		var (admin, draftId, _) = await StartWithAsync("coach-1", "coach-2", "coach-3");
		var s = await StateAsync(admin, draftId);
		var order = s.GetProperty("order").EnumerateArray().Select(e => e.GetInt32()).ToList();

		Assert.Equal(order.Take(2), OnClockTeams(s));
		Assert.All(OnClock(s), c => Assert.True(Int(c, "secondsRemaining") > 0));
		Assert.All(OnClock(s), c => Assert.Empty(c.GetProperty("offered").EnumerateArray()));
		Assert.Equal(order[0], Int(s, "onClockTeamId"));
		await AssertInvariantsAsync(draftId);
	}

	[Fact]
	public async Task The_second_coach_can_pick_first_and_the_next_coach_takes_the_free_slot()
	{
		var (admin, draftId, byTeam) = await StartWithAsync("coach-1", "coach-2", "coach-3");
		var order = (await StateAsync(admin, draftId)).GetProperty("order").EnumerateArray().Select(e => e.GetInt32()).ToList();

		var firstClock = (await ActiveSlotsAsync(draftId))[0];
		await PickForAsync(admin, draftId, byTeam, order[1]);

		var s = await StateAsync(admin, draftId);
		Assert.Equal(new[] { order[0], order[2] }, OnClockTeams(s));
		var pick = s.GetProperty("picks").EnumerateArray().Single();
		Assert.Equal(order[1], Int(pick, "teamId"));
		Assert.Equal(1, Int(pick, "pickNumber"));
		Assert.Equal(firstClock, (await ActiveSlotsAsync(draftId))[0]);
		await AssertInvariantsAsync(draftId);

		await PickForAsync(admin, draftId, byTeam, order[0]);
		s = await StateAsync(admin, draftId);
		Assert.Equal(2, Int(s.GetProperty("picks").EnumerateArray().Last(), "pickNumber"));
		Assert.Equal(order[0], Int(s.GetProperty("picks").EnumerateArray().Last(), "teamId"));
		await AssertInvariantsAsync(draftId);
	}

	[Fact]
	public async Task At_the_snake_turn_one_coach_holds_both_sets_and_picks_them_one_at_a_time()
	{
		var (admin, draftId, byTeam) = await StartWithAsync("coach-1", "coach-2");
		var order = (await StateAsync(admin, draftId)).GetProperty("order").EnumerateArray().Select(e => e.GetInt32()).ToList();
		Assert.Equal(order[1], order[2]);

		await PickForAsync(admin, draftId, byTeam, order[0]);
		var s = await StateAsync(admin, draftId);
		Assert.Equal(new[] { order[1], order[1] }, OnClockTeams(s));
		Assert.True(Int(OnClock(s)[0], "secondsRemaining") > 0);
		Assert.Equal(JsonValueKind.Null, OnClock(s)[1].GetProperty("secondsRemaining").ValueKind);
		var rows = await ReservationsAsync(draftId);
		Assert.Equal(new[] { 1, 2 }, rows.Select(r => r.Position).Distinct().Order());
		Assert.All(rows, r => Assert.Equal(order[1], r.TeamId));
		var later = rows.Where(r => r.Position == 2).Select(r => r.PokemonEntryId).ToHashSet();
		await AssertInvariantsAsync(draftId);

		var picked = await PickForAsync(admin, draftId, byTeam, order[1]);
		Assert.DoesNotContain(picked, later);
		s = await StateAsync(admin, draftId);
		Assert.Equal(new[] { order[2], order[3] }, OnClockTeams(s));
		Assert.All(OnClock(s), c => Assert.True(Int(c, "secondsRemaining") > 0));
		Assert.DoesNotContain(await ReservationsAsync(draftId), r => r.Position == 1);
		await AssertInvariantsAsync(draftId);

		await PickForAsync(admin, draftId, byTeam, order[2]);
		Assert.Equal(new[] { order[3], order[4] }, OnClockTeams(await StateAsync(admin, draftId)));
		await AssertInvariantsAsync(draftId);
	}

	[Fact]
	public async Task A_coach_cannot_act_on_their_waiting_second_turn()
	{
		var (admin, draftId, byTeam) = await StartWithAsync("coach-1", "coach-2");
		var order = (await StateAsync(admin, draftId)).GetProperty("order").EnumerateArray().Select(e => e.GetInt32()).ToList();
		await PickForAsync(admin, draftId, byTeam, order[0]);
		var turnaround = order[1];

		await OfferAsync(byTeam[turnaround], draftId, turnaround, C);
		var rows = await ReservationsAsync(draftId);
		Assert.All(rows.Where(r => r.Revealed), r => Assert.Equal(1, r.Position));
		var waiting = rows.First(r => r.Position == 2).PokemonEntryId;

		var res = await PickAsync(byTeam[turnaround], draftId, turnaround, waiting);
		Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
		Assert.Single((await StateAsync(admin, draftId)).GetProperty("picks").EnumerateArray());
		await AssertInvariantsAsync(draftId);
	}

	[Fact]
	public async Task The_coach_next_in_line_is_one_pick_away_while_two_others_are_on_the_clock()
	{
		var (admin, draftId, byTeam) = await StartWithAsync("coach-1", "coach-2", "coach-3");
		var s = await StateAsync(admin, draftId);
		var onClock = OnClockTeams(s);
		var third = byTeam.Keys.Single(t => !onClock.Contains(t));

		foreach (var team in onClock)
			Assert.Equal(0, Int(await StateAsync(byTeam[team], draftId), "picksUntilMyTurn"));
		Assert.Equal(1, Int(await StateAsync(byTeam[third], draftId), "picksUntilMyTurn"));
	}

	[Fact]
	public async Task A_coach_off_the_clock_cannot_roll_or_pick()
	{
		var (admin, draftId, byTeam) = await StartWithAsync("coach-1", "coach-2", "coach-3");
		var s = await StateAsync(admin, draftId);
		var waiting = s.GetProperty("order").EnumerateArray().Select(e => e.GetInt32()).ElementAt(2);

		var res = await byTeam[waiting].PostAsJsonAsync($"/api/drafts/{draftId}/offer", new { teamId = waiting, tier = C });
		Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
		Assert.DoesNotContain(await ReservationsAsync(draftId), r => r.TeamId == waiting);
	}

	[Fact]
	public async Task A_full_draft_with_both_slots_acting_keeps_every_rule_and_fills_every_roster()
	{
		var (admin, draftId, byTeam) = await StartWithAsync("coach-1", "coach-2", "coach-3", "coach-4");
		var rng = new Random(7);
		var guard = 0;
		while (true)
		{
			var s = await StateAsync(admin, draftId);
			if (Str(s, "state") == "Complete") break;
			Assert.True(++guard < 500, "draft did not finish");
			var teams = OnClockTeams(s).Distinct().ToList();
			await PickForAsync(admin, draftId, byTeam, teams[rng.Next(teams.Count)]);
			await AssertInvariantsAsync(draftId);
		}

		var done = await StateAsync(admin, draftId);
		var picks = done.GetProperty("picks").EnumerateArray().ToList();
		Assert.Equal(Int(done, "totalPicks"), picks.Count);
		Assert.Equal(picks.Count, picks.Select(p => Int(p, "pokemonEntryId")).Distinct().Count());
		Assert.Equal(Enumerable.Range(1, picks.Count), picks.Select(p => Int(p, "pickNumber")));
		Assert.Empty(OnClock(done));
		Assert.Empty(await ReservationsAsync(draftId));
	}

	#endregion

	#region Reservations

	[Fact]
	public async Task Each_coach_on_the_clock_holds_a_full_disjoint_set_in_every_tier()
	{
		var (admin, draftId, _) = await StartWithAsync("coach-1", "coach-2", "coach-3");
		var s = await StateAsync(admin, draftId);
		var offered = s.GetProperty("tierRules").EnumerateArray()
			.ToDictionary(r => Enum.Parse<Tier>(Str(r, "tier")!), r => Int(r, "optionsOffered"));
		var rows = await ReservationsAsync(draftId);

		foreach (var c in OnClock(s))
			foreach (var (tier, count) in offered)
				Assert.Equal(count, rows.Count(r => r.Position == Int(c, "position") && r.Tier == tier));
		Assert.All(rows, r => Assert.False(r.Revealed));
		await AssertInvariantsAsync(draftId);
	}

	[Fact]
	public async Task A_roll_reveals_exactly_the_coaches_saved_set_for_that_tier()
	{
		var (admin, draftId, byTeam) = await StartWithAsync("coach-1", "coach-2", "coach-3");
		var teams = OnClockTeams(await StateAsync(admin, draftId));
		var before = await ReservationsAsync(draftId);

		foreach (var teamId in teams)
		{
			await OfferAsync(byTeam[teamId], draftId, teamId, B);
			var shown = OfferedFor(await StateAsync(admin, draftId), teamId);
			var saved = before.Where(r => r.TeamId == teamId && r.Tier == Tier.B).Select(r => r.PokemonEntryId);
			Assert.Equal(saved.Order(), shown.Order());
		}

		var after = await ReservationsAsync(draftId);
		Assert.Equal(before.Select(r => r.PokemonEntryId).Order(), after.Select(r => r.PokemonEntryId).Order());
		Assert.All(after, r => Assert.Equal(r.Tier == Tier.B, r.Revealed));
		await AssertInvariantsAsync(draftId);
	}

	[Fact]
	public async Task A_coach_cannot_pick_from_the_other_coachs_roll()
	{
		var (admin, draftId, byTeam) = await StartWithAsync("coach-1", "coach-2", "coach-3");
		var teams = OnClockTeams(await StateAsync(admin, draftId));
		await OfferAsync(byTeam[teams[0]], draftId, teams[0], C);
		await OfferAsync(byTeam[teams[1]], draftId, teams[1], C);
		var theirs = OfferedFor(await StateAsync(admin, draftId), teams[0]).First();

		var res = await PickAsync(byTeam[teams[1]], draftId, teams[1], theirs);
		Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
		Assert.Empty((await StateAsync(admin, draftId)).GetProperty("picks").EnumerateArray());

		(await PickAsync(byTeam[teams[0]], draftId, teams[0], theirs)).EnsureSuccessStatusCode();
		await AssertInvariantsAsync(draftId);
	}

	[Fact]
	public async Task The_unpicked_set_is_released_when_the_turn_ends_and_the_new_set_avoids_the_other_coach()
	{
		var (admin, draftId, byTeam) = await StartWithAsync("coach-1", "coach-2", "coach-3");
		var teams = OnClockTeams(await StateAsync(admin, draftId));
		var stayed = (await ReservationsAsync(draftId)).Where(r => r.TeamId == teams[1]).ToList();
		var finished = (await ReservationsAsync(draftId)).Where(r => r.TeamId == teams[0]).Select(r => r.PokemonEntryId).ToHashSet();

		var picked = await PickForAsync(admin, draftId, byTeam, teams[0]);

		var rows = await ReservationsAsync(draftId);
		Assert.DoesNotContain(rows, r => r.TeamId == teams[0]);
		Assert.Equal(stayed.OrderBy(r => r.PokemonEntryId), rows.Where(r => r.TeamId == teams[1]).OrderBy(r => r.PokemonEntryId));
		var newcomer = OnClockTeams(await StateAsync(admin, draftId)).Single(t => t != teams[1]);
		Assert.DoesNotContain(rows, r => r.PokemonEntryId == picked);
		Assert.DoesNotContain(rows.Where(r => r.TeamId == newcomer), r => stayed.Any(x => x.PokemonEntryId == r.PokemonEntryId));

		using var scope = Factory.Services.CreateScope();
		var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
		var undrafted = await db.Pokemon.CountAsync(p => finished.Contains(p.Id) && p.DraftedByTeamId == null);
		Assert.Equal(finished.Count - 1, undrafted);
		await AssertInvariantsAsync(draftId);
	}

	[Theory]
	[InlineData(3)]
	[InlineData(4)]
	[InlineData(5)]
	public async Task A_scarce_tier_is_split_fairly_with_the_odd_one_to_the_earlier_turn(int left)
	{
		await Factory.SignedInAsAsync("admin", admin: true);
		await ShrinkTierAsync(Tier.S, left);
		var (admin, draftId, _) = await StartWithAsync("coach-1", "coach-2", "coach-3");
		var teams = OnClockTeams(await StateAsync(admin, draftId));
		var rows = (await ReservationsAsync(draftId)).Where(r => r.Tier == Tier.S).ToList();

		var earlier = rows.Count(r => r.TeamId == teams[0]);
		var later = rows.Count(r => r.TeamId == teams[1]);
		Assert.Equal(left, earlier + later);
		Assert.Equal((left + 1) / 2, earlier);
		Assert.Equal(left / 2, later);
		await AssertInvariantsAsync(draftId);
	}

	[Fact]
	public async Task A_scarce_tier_is_shared_again_when_a_newcomer_arrives()
	{
		await Factory.SignedInAsAsync("admin", admin: true);
		await ShrinkTierAsync(Tier.S, 6);
		var (admin, draftId, byTeam) = await StartWithAsync("coach-1", "coach-2", "coach-3");
		var teams = OnClockTeams(await StateAsync(admin, draftId));

		await PickForAsync(admin, draftId, byTeam, teams[0]);
		var now = OnClockTeams(await StateAsync(admin, draftId));
		var rows = (await ReservationsAsync(draftId)).Where(r => r.Tier == Tier.S).ToList();
		var stayer = rows.Count(r => r.TeamId == now[0]);
		var newcomer = rows.Count(r => r.TeamId == now[1]);
		Assert.Equal(5, stayer + newcomer);
		Assert.InRange(stayer - newcomer, 0, 1);
		await AssertInvariantsAsync(draftId);
	}

	[Fact]
	public async Task An_opened_tier_is_never_taken_back_to_share_with_a_newcomer()
	{
		await Factory.SignedInAsAsync("admin", admin: true);
		await ShrinkTierAsync(Tier.S, 4);
		var (admin, draftId, byTeam) = await StartWithAsync("coach-1", "coach-2", "coach-3");
		var teams = OnClockTeams(await StateAsync(admin, draftId));
		await OfferAsync(byTeam[teams[1]], draftId, teams[1], S);
		var shown = OfferedFor(await StateAsync(admin, draftId), teams[1]);

		await PickForAsync(admin, draftId, byTeam, teams[0]);

		Assert.Equal(shown.Order(), OfferedFor(await StateAsync(admin, draftId), teams[1]).Order());
		await AssertInvariantsAsync(draftId);
	}

	[Fact]
	public async Task A_mon_moved_out_of_its_tier_after_it_was_saved_is_never_offered_in_it()
	{
		var (admin, draftId, byTeam) = await StartWithAsync("coach-1", "coach-2", "coach-3");
		var team = OnClockTeams(await StateAsync(admin, draftId))[0];
		var saved = (await ReservationsAsync(draftId)).Where(r => r.TeamId == team && r.Tier == Tier.S).ToList();
		var moved = saved[0].PokemonEntryId;
		using (var scope = Factory.Services.CreateScope())
		{
			var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
			(await db.Pokemon.FirstAsync(p => p.Id == moved)).Tier = Tier.A;
			await db.SaveChangesAsync();
		}

		await OfferAsync(byTeam[team], draftId, team, S);

		var shown = OfferedFor(await StateAsync(admin, draftId), team);
		Assert.DoesNotContain(moved, shown);
		Assert.Equal(saved.Count, shown.Count);
		await AssertInvariantsAsync(draftId);
	}

	#endregion

	#region Concurrency

	[Fact]
	public async Task Both_coaches_picking_at_the_same_moment_both_land()
	{
		var (admin, draftId, byTeam) = await StartWithAsync("coach-1", "coach-2", "coach-3", "coach-4");
		var rounds = 0;
		while (rounds < ConcurrentRounds)
		{
			var s = await StateAsync(admin, draftId);
			var teams = OnClockTeams(s).Distinct().ToList();
			if (teams.Count < 2)
			{
				await PickForAsync(admin, draftId, byTeam, teams[0]);
				continue;
			}
			rounds++;
			await Task.WhenAll(teams.Select(t => OfferAsync(byTeam[t], draftId, t, NextTier(s, t))));
			var shown = await StateAsync(admin, draftId);
			var before = s.GetProperty("picks").GetArrayLength();

			var results = await Task.WhenAll(teams.Select(t => PickAsync(byTeam[t], draftId, t, OfferedFor(shown, t).First())));
			Assert.All(results, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));

			var picks = (await StateAsync(admin, draftId)).GetProperty("picks").EnumerateArray().ToList();
			Assert.Equal(before + 2, picks.Count);
			Assert.Equal(Enumerable.Range(1, picks.Count), picks.Select(p => Int(p, "pickNumber")));
			await AssertInvariantsAsync(draftId);
		}
	}

	[Fact]
	public async Task A_double_submitted_pick_lands_once()
	{
		var (admin, draftId, byTeam) = await StartWithAsync("coach-1", "coach-2", "coach-3");
		var team = OnClockTeams(await StateAsync(admin, draftId))[0];
		await OfferAsync(byTeam[team], draftId, team, C);
		var options = OfferedFor(await StateAsync(admin, draftId), team);

		var results = await Task.WhenAll(options.Take(2).Select(id => PickAsync(byTeam[team], draftId, team, id)));
		Assert.Single(results, r => r.StatusCode == HttpStatusCode.OK);
		Assert.Single((await StateAsync(admin, draftId)).GetProperty("picks").EnumerateArray());
		await AssertInvariantsAsync(draftId);
	}

	#endregion

	#region Timers

	[Fact]
	public async Task Each_coach_times_out_on_their_own_clock()
	{
		var (admin, draftId, byTeam) = await StartWithAsync("coach-1", "coach-2", "coach-3");
		var teams = OnClockTeams(await StateAsync(admin, draftId));
		await OfferAsync(byTeam[teams[1]], draftId, teams[1], A);
		var keptSlot = (await ActiveSlotsAsync(draftId)).Single(x => x.TeamId == teams[1]);
		var keptOffer = OfferedFor(await StateAsync(admin, draftId), teams[1]);

		await SetDeadlineAsync(draftId, teams[0], DateTimeOffset.UtcNow.AddSeconds(-1));

		var deadline = DateTime.UtcNow.AddSeconds(ClockSweepTimeoutSeconds);
		JsonElement s;
		do
		{
			await Task.Delay(ClockPollMilliseconds);
			s = await StateAsync(admin, draftId);
		} while (OnClockTeams(s).Contains(teams[0]) && DateTime.UtcNow < deadline);

		Assert.DoesNotContain(teams[0], OnClockTeams(s));
		Assert.Single(s.GetProperty("skips").EnumerateArray(), k => Int(k, "teamId") == teams[0]);
		Assert.Empty(s.GetProperty("picks").EnumerateArray());
		Assert.Equal(keptSlot, (await ActiveSlotsAsync(draftId)).Single(x => x.TeamId == teams[1]));
		Assert.Equal(keptOffer, OfferedFor(s, teams[1]));
		await AssertInvariantsAsync(draftId);
	}

	[Fact]
	public async Task A_timed_out_coach_with_no_skips_is_auto_picked_from_their_own_saved_set()
	{
		var (admin, draftId, _) = await StartWithAsync("coach-1", "coach-2", "coach-3");
		var teams = OnClockTeams(await StateAsync(admin, draftId));
		await SetSkipsAsync(teams[1], 0);
		var saved = (await ReservationsAsync(draftId)).Where(r => r.TeamId == teams[1]).Select(r => r.PokemonEntryId).ToHashSet();

		await SetDeadlineAsync(draftId, teams[1], DateTimeOffset.UtcNow.AddSeconds(-1));

		var deadline = DateTime.UtcNow.AddSeconds(ClockSweepTimeoutSeconds);
		JsonElement s;
		do
		{
			await Task.Delay(ClockPollMilliseconds);
			s = await StateAsync(admin, draftId);
		} while (s.GetProperty("picks").GetArrayLength() == 0 && DateTime.UtcNow < deadline);

		var pick = s.GetProperty("picks").EnumerateArray().Single();
		Assert.Equal(teams[1], Int(pick, "teamId"));
		Assert.True(pick.GetProperty("wasAutoPick").GetBoolean());
		Assert.Contains(Int(pick, "pokemonEntryId"), saved);
		Assert.Contains(teams[0], OnClockTeams(s));
		await AssertInvariantsAsync(draftId);
	}

	[Fact]
	public async Task Both_clocks_expiring_together_never_auto_pick_the_turn_that_starts_after_them()
	{
		var (admin, draftId, _) = await StartWithAsync("coach-1", "coach-2");
		var teams = OnClockTeams(await StateAsync(admin, draftId));
		using (var scope = Factory.Services.CreateScope())
		{
			var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
			foreach (var team in await db.Teams.Where(t => teams.Contains(t.Id)).ToListAsync())
				team.SkipsRemaining = 0;
			foreach (var slot in await db.DraftSlots.Where(x => x.DraftId == draftId && x.PickDeadline != null).ToListAsync())
				slot.PickDeadline = DateTimeOffset.UtcNow.AddSeconds(-1);
			await db.SaveChangesAsync();
		}

		var deadline = DateTime.UtcNow.AddSeconds(ClockSweepTimeoutSeconds);
		while (DateTime.UtcNow < deadline
		       && (await StateAsync(admin, draftId)).GetProperty("picks").GetArrayLength() < teams.Count)
			await Task.Delay(ClockPollMilliseconds);
		await Task.Delay(ClockSettleMilliseconds);

		var s = await StateAsync(admin, draftId);
		Assert.Equal(teams, s.GetProperty("picks").EnumerateArray().Select(p => Int(p, "teamId")).ToList());
		Assert.Equal(teams[1], (await ActiveSlotsAsync(draftId)).First(x => x.PickDeadline != null).TeamId);
		Assert.All(await ActiveSlotsAsync(draftId), x => Assert.True(x.PickDeadline is null || x.PickDeadline > DateTimeOffset.UtcNow));
		await AssertInvariantsAsync(draftId);
	}

	[Fact]
	public async Task The_engine_auto_picks_for_the_named_coach_only()
	{
		var (admin, draftId, _) = await StartWithAsync("coach-1", "coach-2", "coach-3");
		var teams = OnClockTeams(await StateAsync(admin, draftId));

		using (var scope = Factory.Services.CreateScope())
		{
			var engine = scope.ServiceProvider.GetRequiredService<DraftEngine>();
			Assert.True((await engine.AutoPickAsync(draftId, teams[1], preferSkip: false)).Ok);
		}

		var s = await StateAsync(admin, draftId);
		Assert.Equal(teams[1], Int(s.GetProperty("picks").EnumerateArray().Single(), "teamId"));
		Assert.Contains(teams[0], OnClockTeams(s));
		await AssertInvariantsAsync(draftId);
	}

	#endregion

	#region Admin

	[Fact]
	public async Task Undo_reopens_the_pickers_turn_and_bumps_the_coach_who_took_their_slot()
	{
		var (admin, draftId, byTeam) = await StartWithAsync("coach-1", "coach-2", "coach-3");
		var order = (await StateAsync(admin, draftId)).GetProperty("order").EnumerateArray().Select(e => e.GetInt32()).ToList();
		var picked = await PickForAsync(admin, draftId, byTeam, order[1]);
		Assert.Equal(new[] { order[0], order[2] }, OnClockTeams(await StateAsync(admin, draftId)));

		(await admin.PostAsync($"/api/admin/drafts/{draftId}/rollback", null)).EnsureSuccessStatusCode();

		var s = await StateAsync(admin, draftId);
		Assert.Equal(new[] { order[0], order[1] }, OnClockTeams(s));
		Assert.Empty(s.GetProperty("picks").EnumerateArray());
		Assert.DoesNotContain(await ReservationsAsync(draftId), r => r.TeamId == order[2]);
		using (var scope = Factory.Services.CreateScope())
		{
			var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
			Assert.Null((await db.Pokemon.FirstAsync(p => p.Id == picked)).DraftedByTeamId);
		}
		await AssertInvariantsAsync(draftId);
	}

	[Fact]
	public async Task Undoing_the_last_pick_reopens_a_finished_draft_on_that_pickers_turn()
	{
		var (admin, draftId, byTeam) = await StartWithAsync("coach-1", "coach-2", "coach-3");
		var lastTeam = 0;
		var guard = 0;
		while (Str(await StateAsync(admin, draftId), "state") != "Complete")
		{
			Assert.True(++guard < 500, "draft did not finish");
			lastTeam = OnClockTeams(await StateAsync(admin, draftId)).First();
			await PickForAsync(admin, draftId, byTeam, lastTeam);
		}
		var total = Int(await StateAsync(admin, draftId), "totalPicks");

		(await admin.PostAsync($"/api/admin/drafts/{draftId}/rollback", null)).EnsureSuccessStatusCode();

		var s = await StateAsync(admin, draftId);
		Assert.Equal("Running", Str(s, "state"));
		Assert.Equal(total - 1, s.GetProperty("picks").GetArrayLength());
		Assert.Equal(new[] { lastTeam }, OnClockTeams(s));
		await AssertInvariantsAsync(draftId);

		await PickForAsync(admin, draftId, byTeam, lastTeam);
		Assert.Equal("Complete", Str(await StateAsync(admin, draftId), "state"));
	}

	[Fact]
	public async Task Undoing_the_pick_that_filled_a_roster_gives_that_coach_the_turn_back()
	{
		var (admin, draftId, byTeam) = await StartWithAsync("coach-1", "coach-2", "coach-3");
		var guard = 0;
		int filler;
		while (true)
		{
			Assert.True(++guard < 500, "no roster filled before the draft finished");
			filler = OnClockTeams(await StateAsync(admin, draftId)).First();
			await PickForAsync(admin, draftId, byTeam, filler);
			var after = await StateAsync(admin, draftId);
			var owed = after.GetProperty("tierRules").EnumerateArray().Sum(r => Int(r, "slotsPerTeam"));
			var mine = after.GetProperty("picks").EnumerateArray().Count(p => Int(p, "teamId") == filler);
			if (mine == owed && Str(after, "state") == "Running") break;
		}

		(await admin.PostAsync($"/api/admin/drafts/{draftId}/rollback", null)).EnsureSuccessStatusCode();

		var s = await StateAsync(admin, draftId);
		Assert.Equal("Running", Str(s, "state"));
		Assert.Contains(filler, OnClockTeams(s));
		await AssertInvariantsAsync(draftId);
	}

	[Fact]
	public async Task Abort_clears_both_slots_and_every_saved_set()
	{
		var (admin, draftId, byTeam) = await StartWithAsync("coach-1", "coach-2", "coach-3");
		var teams = OnClockTeams(await StateAsync(admin, draftId));
		await OfferAsync(byTeam[teams[0]], draftId, teams[0], C);

		(await admin.PostAsync($"/api/admin/drafts/{draftId}/abort", null)).EnsureSuccessStatusCode();

		Assert.Empty(await ReservationsAsync(draftId));
		Assert.Empty(await ActiveSlotsAsync(draftId));
		Assert.Empty(OnClock(await StateAsync(admin, draftId)));
	}

	[Fact]
	public async Task A_snapshot_restore_lands_complete_with_no_one_on_the_clock()
	{
		var (admin, draftId, byTeam) = await StartWithAsync("coach-1", "coach-2", "coach-3");
		var s = await StateAsync(admin, draftId);
		var leagueId = Int(s, "leagueId");
		await PickForAsync(admin, draftId, byTeam, OnClockTeams(s)[1]);
		var open = OnClockTeams(await StateAsync(admin, draftId))[0];
		await OfferAsync(byTeam[open], draftId, open, C);

		var snap = await admin.GetFromJsonAsync<JsonElement>($"/api/leagues/{leagueId}/snapshot");
		(await admin.PostAsJsonAsync($"/api/leagues/{leagueId}/snapshot", snap)).EnsureSuccessStatusCode();

		var after = await StateAsync(admin, draftId);
		Assert.Equal("Complete", Str(after, "state"));
		Assert.Empty(OnClock(after));
		Assert.Single(after.GetProperty("picks").EnumerateArray());
		Assert.Empty(await ReservationsAsync(draftId));
		Assert.Empty(await ActiveSlotsAsync(draftId));
	}

	#endregion
}

/// <summary>Both slots, their clocks and their saved sets live in the database and survive a server restart.</summary>
public class ParallelDraftRestartTests
{
	[Fact]
	public async Task Slots_clocks_and_saved_sets_survive_a_restart()
	{
		var dbPath = Path.Combine(Path.GetTempPath(), $"draftleague-restart-{Guid.NewGuid():N}.db");
		var first = new DraftLeagueFactory { DbPath = dbPath };
		int draftId;
		List<(int Position, int TeamId, DateTimeOffset? Deadline)> slots;
		List<(int TeamId, int PokemonEntryId, bool Revealed)> rows;
		string offeredBefore;
		try
		{
			var admin = await first.SignedInAsAsync("admin", admin: true);
			var drafts = await admin.GetFromJsonAsync<JsonElement>("/api/drafts");
			draftId = drafts.EnumerateArray().First().GetProperty("id").GetInt32();
			var clients = new List<HttpClient>();
			foreach (var id in new[] { "coach-1", "coach-2", "coach-3" })
			{
				var c = await first.SignedInAsAsync(id);
				(await c.PostAsync($"/api/drafts/{draftId}/ready", null)).EnsureSuccessStatusCode();
				clients.Add(c);
			}
			(await admin.PostAsync($"/api/admin/drafts/{draftId}/start", null)).EnsureSuccessStatusCode();

			var s = await admin.GetFromJsonAsync<JsonElement>($"/api/drafts/{draftId}");
			var team = s.GetProperty("onClock")[1].GetProperty("teamId").GetInt32();
			foreach (var c in clients)
			{
				var mine = (await c.GetFromJsonAsync<JsonElement>($"/api/drafts/{draftId}")).GetProperty("myTeamId").GetInt32();
				if (mine != team) continue;
				(await c.PostAsJsonAsync($"/api/drafts/{draftId}/offer", new { teamId = team, tier = 3 })).EnsureSuccessStatusCode();
			}

			(slots, rows) = await ReadAsync(first, draftId);
			offeredBefore = (await admin.GetFromJsonAsync<JsonElement>($"/api/drafts/{draftId}")).GetProperty("onClock").GetRawText();
		}
		finally
		{
			await first.DisposeAsync();
			Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
		}

		var second = new DraftLeagueFactory { DbPath = dbPath };
		try
		{
			var admin = await second.SignedInAsAsync("admin", admin: true);
			var (slotsAfter, rowsAfter) = await ReadAsync(second, draftId);
			Assert.Equal(slots, slotsAfter);
			Assert.Equal(rows, rowsAfter);

			var onClock = (await admin.GetFromJsonAsync<JsonElement>($"/api/drafts/{draftId}")).GetProperty("onClock");
			var before = JsonDocument.Parse(offeredBefore).RootElement;
			Assert.Equal(before.GetArrayLength(), onClock.GetArrayLength());
			for (var i = 0; i < onClock.GetArrayLength(); i++)
			{
				Assert.Equal(before[i].GetProperty("teamId").GetInt32(), onClock[i].GetProperty("teamId").GetInt32());
				Assert.Equal(before[i].GetProperty("offered").GetRawText(), onClock[i].GetProperty("offered").GetRawText());
			}
		}
		finally
		{
			await ((Xunit.IAsyncLifetime)second).DisposeAsync();
		}
	}

	private static async Task<(List<(int, int, DateTimeOffset?)>, List<(int, int, bool)>)> ReadAsync(DraftLeagueFactory factory, int draftId)
	{
		using var scope = factory.Services.CreateScope();
		var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
		var slots = (await db.DraftSlots.AsNoTracking()
				.Where(s => s.DraftId == draftId && s.Held)
				.Select(s => new { s.Position, s.TeamId, s.PickDeadline })
				.ToListAsync())
			.OrderBy(s => s.Position)
			.Select(s => (s.Position, s.TeamId, s.PickDeadline))
			.ToList();
		var rows = (await db.OfferedOptions.AsNoTracking()
				.Where(o => o.DraftId == draftId)
				.Select(o => new { o.TeamId, o.PokemonEntryId, o.Revealed })
				.ToListAsync())
			.OrderBy(o => o.PokemonEntryId)
			.Select(o => (o.TeamId, o.PokemonEntryId, o.Revealed))
			.ToList();
		Assert.Equal(2, slots.Count);
		Assert.NotEmpty(rows);
		return (slots, rows);
	}
}
