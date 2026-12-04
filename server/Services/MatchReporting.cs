using DraftLeague.Web.Data;
using DraftLeague.Web.Hubs;
using DraftLeague.Web.Models;
using Microsoft.AspNetCore.SignalR;

namespace DraftLeague.Web.Services;

/// <summary>
/// The single place a scored battle becomes a recorded result: it writes the match
/// fields, folds the log into standings and per-mon stats, and broadcasts the
/// change. Shared by every path that records a game, a coach pasting a replay, our
/// Showdown server's auto-report, and the season simulator, so all of them derive
/// the result the same way (from the log, via <see cref="ReplayScorer"/>) and none
/// of them invents a score, a result, or a stat.
/// </summary>
public static class MatchReporting
{
    /// <summary>
    /// Records a <see cref="ReplayScorer.AutoReport"/> onto its match: result, score,
    /// stored log, replay link, standings and per-mon stats, then broadcasts. Pass an
    /// explicit <paramref name="replayUrl"/> when the game has a real Showdown replay
    /// URL; otherwise (we captured the log ourselves) it points "Watch replay" at our
    /// local renderer so an auto-reported battle still gets a link.
    /// </summary>
    /// <param name="p1Export">/<param name="p2Export">: the two teams' pokepaste export
    /// text (from the sim's built teams or a reported game's battle input log), keyed by
    /// battle side; stored on the match mapped to home/away via <c>report.HomeSide</c>.</param>
    public static async Task RecordReportAsync(
        AppDbContext db, MatchStatsRecorder recorder, IHubContext<DraftHub> hub,
        Match match, ReplayScorer.AutoReport report, string? replayUrl, string? reporterId, CancellationToken ct,
        string? p1Export = null, string? p2Export = null)
    {
        // Redo-safe: if this match already carries a recorded result (the same game
        // re-played on our server, or a corrected replay), back the OLD result + stats
        // out first, from its stored log, so we replace it rather than double-count.
        // No-op when the match is still Pending (the normal first report).
        await BackOutAsync(recorder, match, ct);

        match.Result = report.Outcome;
        match.HomeScore = report.HomeScore;
        match.AwayScore = report.AwayScore;
        // Team exports, mapped from battle side (p1/p2) to home/away. Only overwrite
        // when this report actually carries builds, so a redo that has them refreshes
        // the stored ones and a build-less path leaves the last captured builds intact.
        if (report.HomeSide is not null && (p1Export is not null || p2Export is not null))
        {
            match.HomeTeamExport = report.HomeSide == "p1" ? p1Export : p2Export;
            match.AwayTeamExport = report.HomeSide == "p1" ? p2Export : p1Export;
        }
        // An explicit URL wins (a coach pasted a real Showdown replay). Otherwise,
        // when we captured the log ourselves (the Showdown server's auto-report or a
        // headless sim battle), point "Watch replay" at our local renderer, so an
        // auto-reported battle still gets a replay link, not just a score.
        if (replayUrl is not null) match.ReplayUrl = replayUrl;
        else if (!string.IsNullOrEmpty(report.Log)) match.ReplayUrl = $"/api/matches/{match.Id}/replay";
        match.ReplayLog = report.Log;              // stored so it can be backed out later
        match.ReplayHomeSide = report.HomeSide;
        match.ReportedByCoachId = reporterId;
        match.ReportedAt = DateTimeOffset.UtcNow;
        SetPlayers(match, report.Log, report.HomeSide);
        ApplyToStandings(match, match.Result, +1);
        if (report.Log is not null && report.HomeSide is not null)
            await recorder.ApplyAsync(match, report.HomeSide, report.Log, report.Outcome, +1, ct);

        await db.SaveChangesAsync(ct);
        await TeamPasteStore.SyncBattleAsync(db, match.LeagueId, ct);
        await Playoffs.SyncAsync(db, match.LeagueId, ct);
        await hub.Clients.All.SendAsync("scheduleChanged", new { leagueId = match.LeagueId }, ct);
    }

    /// <summary>
    /// Backs a match's currently-recorded result out of the standings and the stats
    /// page, using its STORED log (no re-fetch). No-op if the match is Pending. Does
    /// NOT save, the caller persists after clearing the match fields.
    /// </summary>
    public static async Task BackOutAsync(MatchStatsRecorder recorder, Match match, CancellationToken ct)
    {
        if (match.Result == MatchResult.Pending) return;
        ApplyToStandings(match, match.Result, -1);
        if (!string.IsNullOrEmpty(match.ReplayLog) && match.ReplayHomeSide is not null)
            await recorder.ApplyAsync(match, match.ReplayHomeSide, match.ReplayLog, match.Result, -1, ct);
    }

    /// <summary>
    /// Records who played each side: the teams' coaches as ids, and the log's
    /// Showdown names mapped to home/away through <paramref name="homeSide"/>
    /// (null names when there is no log or side).
    /// </summary>
    public static void SetPlayers(Match match, string? log, string? homeSide)
    {
        match.HomePlayerId = null;
        match.AwayPlayerId = null;
        match.HomePlayerName = null;
        match.AwayPlayerName = null;
        FillPlayers(match, log, homeSide);
    }

    /// <summary>
    /// Like <see cref="SetPlayers"/> but only fills what is still null: for rows
    /// recorded before the players were kept, and snapshots that predate them.
    /// </summary>
    public static void FillPlayers(Match match, string? log, string? homeSide)
    {
        match.HomePlayerId ??= match.HomeTeam.CoachId;
        match.AwayPlayerId ??= match.AwayTeam.CoachId;
        if (string.IsNullOrEmpty(log) || homeSide is null) return;
        var names = ReplayScorer.PlayersBySide(log);
        match.HomePlayerName ??= names.GetValueOrDefault(homeSide);
        match.AwayPlayerName ??= names.GetValueOrDefault(homeSide == "p1" ? "p2" : "p1");
    }

    /// <summary>
    /// Returns a match to Pending, clearing everything a report wrote. Call after
    /// <see cref="BackOutAsync"/>; does NOT save.
    /// </summary>
    public static void ClearReport(Match match)
    {
        match.Result = MatchResult.Pending;
        match.HomeScore = null;
        match.AwayScore = null;
        match.ReplayUrl = null;
        match.ReplayLog = null;
        match.ReplayHomeSide = null;
        match.ReportedByCoachId = null;
        match.ReportedAt = null;
        match.HomePlayerId = null;
        match.AwayPlayerId = null;
        match.HomePlayerName = null;
        match.AwayPlayerName = null;
    }

    /// <summary>Adds (<paramref name="sign"/> = +1) or backs out (-1) a result's W/L/D.
    /// A playoff game never counts toward the regular-season record.</summary>
    public static void ApplyToStandings(Match match, MatchResult result, int sign)
    {
        if (match.PlayoffRound is not null) return;
        switch (result)
        {
            case MatchResult.HomeWin: match.HomeTeam.Wins += sign; match.AwayTeam.Losses += sign; break;
            case MatchResult.AwayWin: match.AwayTeam.Wins += sign; match.HomeTeam.Losses += sign; break;
            case MatchResult.Draw: match.HomeTeam.Draws += sign; match.AwayTeam.Draws += sign; break;
        }
    }
}
