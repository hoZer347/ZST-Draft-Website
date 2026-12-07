using System.Net.Http.Json;
using System.Text.Json;
using DraftLeague.Web.Api;

namespace DraftLeague.Web.Tests;

/// <summary>
/// The draft state's upNext: the teams due after the turns on the clock, in pick
/// order, leaving out turns a full roster will never take.
/// </summary>
public sealed class UpNextTests : DraftScenarioBase
{
	private static List<int> Ids(JsonElement s, string prop) =>
		s.GetProperty(prop).EnumerateArray().Select(e => e.GetInt32()).ToList();

	private static List<int> UpNext(JsonElement s) => Ids(s, "upNext");

	private static List<int> Order(JsonElement s) => Ids(s, "order");

	private static List<int> OnClockTeams(JsonElement s) =>
		s.GetProperty("onClock").EnumerateArray().Select(c => Int(c, "teamId")).ToList();

	private static int Owed(JsonElement s, int teamId) =>
		s.GetProperty("tierRules").EnumerateArray().Sum(r => Int(r, "slotsPerTeam"))
		- s.GetProperty("picks").EnumerateArray().Count(p => Int(p, "teamId") == teamId);

	private static int TotalOwed(JsonElement s) =>
		s.GetProperty("teams").EnumerateArray().Sum(t => Owed(s, Int(t, "id")));

	/// <summary>
	/// Each team is listed once for every pick it owes beyond its turns on the clock, so
	/// a turn its full roster will never take is left out.
	/// </summary>
	private static void AssertEveryTurnLeftIsListed(JsonElement s)
	{
		var onClock = OnClockTeams(s);
		var upNext = UpNext(s);
		foreach (var team in s.GetProperty("teams").EnumerateArray().Select(t => Int(t, "id")))
			Assert.Equal(Math.Max(0, Owed(s, team) - onClock.Count(t => t == team)), upNext.Count(t => t == team));
	}

	[Fact]
	public async Task Nothing_is_up_next_before_the_draft_starts()
	{
		var admin = await Factory.SignedInAsAsync("admin", admin: true);
		var s = await StateAsync(admin, await DraftIdAsync(admin));

		Assert.Equal("NotStarted", Str(s, "state"));
		Assert.Empty(UpNext(s));
	}

	[Fact]
	public async Task The_next_five_follow_the_snake_after_the_two_on_the_clock()
	{
		var (admin, draftId, _) = await StartWithAsync("coach-1", "coach-2", "coach-3");
		var s = await StateAsync(admin, draftId);
		var order = Order(s);

		Assert.Equal(order.Take(2), OnClockTeams(s));
		Assert.Equal(order.Skip(2).Take(MobileApi.UpNextCount), UpNext(s));
		Assert.Equal(order[2], order[3]);
	}

	[Fact]
	public async Task A_pick_moves_the_list_along()
	{
		var (admin, draftId, byTeam) = await StartWithAsync("coach-1", "coach-2", "coach-3");
		var order = Order(await StateAsync(admin, draftId));

		await PickOnceAsync(admin, draftId, byTeam);

		var s = await StateAsync(admin, draftId);
		Assert.Equal(new[] { order[1], order[2] }, OnClockTeams(s));
		Assert.Equal(order.Skip(3).Take(MobileApi.UpNextCount), UpNext(s));
	}

	[Fact]
	public async Task At_the_turn_around_the_waiting_second_turn_is_on_the_clock_not_up_next()
	{
		var (admin, draftId, byTeam) = await StartWithAsync("coach-1", "coach-2");
		var order = Order(await StateAsync(admin, draftId));

		await PickOnceAsync(admin, draftId, byTeam);

		var s = await StateAsync(admin, draftId);
		Assert.Equal(new[] { order[1], order[1] }, OnClockTeams(s));
		Assert.Equal(order.Skip(3).Take(MobileApi.UpNextCount), UpNext(s));
	}

	[Fact]
	public async Task Near_the_end_only_the_turns_still_owed_are_listed_and_none_once_done()
	{
		var (admin, draftId, byTeam) = await StartWithAsync("coach-1", "coach-2");
		var s = await StateAsync(admin, draftId);
		var fitsInTheList = MobileApi.UpNextCount + 1;

		while (Str(s, "state") == "Running")
		{
			if (TotalOwed(s) <= fitsInTheList)
				AssertEveryTurnLeftIsListed(s);
			if (TotalOwed(s) < fitsInTheList)
				Assert.True(UpNext(s).Count < MobileApi.UpNextCount);
			await PickOnceAsync(admin, draftId, byTeam);
			s = await StateAsync(admin, draftId);
		}

		Assert.Equal("Complete", Str(s, "state"));
		Assert.Empty(UpNext(s));
	}

	[Fact]
	public async Task A_skipped_turn_comes_back_up_next()
	{
		var (admin, draftId, byTeam) = await StartWithAsync("coach-1", "coach-2", "coach-3");
		var s = await StateAsync(admin, draftId);
		while (Owed(s, Int(s, "onClockTeamId")) > 1)
		{
			await PickOnceAsync(admin, draftId, byTeam);
			s = await StateAsync(admin, draftId);
		}
		var team = Int(s, "onClockTeamId");
		Assert.DoesNotContain(team, UpNext(s));

		(await byTeam[team].PostAsJsonAsync($"/api/drafts/{draftId}/skip", new { teamId = team })).EnsureSuccessStatusCode();

		s = await StateAsync(admin, draftId);
		Assert.Equal(1, Owed(s, team));
		Assert.Single(UpNext(s), t => t == team);
		Assert.DoesNotContain(team, OnClockTeams(s));
	}
}
