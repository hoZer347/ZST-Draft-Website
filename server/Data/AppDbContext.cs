using DraftLeague.Web.Models;
using DraftLeague.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace DraftLeague.Web.Data;

/// <summary>
/// SQLite has no native date type and refuses to ORDER BY a DateTimeOffset,
/// which breaks the push queue drain and the notification list. Storing them
/// as UTC ticks keeps ordering and range filters running in SQL instead of
/// forcing every such query to buffer client-side.
///
/// Applied by convention to every DateTimeOffset property, nullable ones
/// included, which EF handles automatically.
/// </summary>
public class UtcTicksConverter() : ValueConverter<DateTimeOffset, long>(
    v => v.UtcTicks,
    v => new DateTimeOffset(v, TimeSpan.Zero));

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<League> Leagues => Set<League>();
    public DbSet<Team> Teams => Set<Team>();
    public DbSet<PokemonEntry> Pokemon => Set<PokemonEntry>();
    public DbSet<PokedexEntry> Pokedex => Set<PokedexEntry>();
    public DbSet<LeagueBan> LeagueBans => Set<LeagueBan>();
    public DbSet<TierRule> TierRules => Set<TierRule>();
    public DbSet<Draft> Drafts => Set<Draft>();
    public DbSet<DraftSlot> DraftSlots => Set<DraftSlot>();
    public DbSet<DraftParticipant> DraftParticipants => Set<DraftParticipant>();
    public DbSet<OfferedOption> OfferedOptions => Set<OfferedOption>();
    public DbSet<Pick> Picks => Set<Pick>();
    public DbSet<DraftSkip> DraftSkips => Set<DraftSkip>();
    public DbSet<PassedOption> PassedOptions => Set<PassedOption>();
    public DbSet<PokemonStat> PokemonStats => Set<PokemonStat>();
    public DbSet<PlayoffStat> PlayoffStats => Set<PlayoffStat>();
    public DbSet<Match> Matches => Set<Match>();
    public DbSet<TeamPaste> TeamPastes => Set<TeamPaste>();
    public DbSet<TeamPasteSet> TeamPasteSets => Set<TeamPasteSet>();
    public DbSet<TeamPasteGame> TeamPasteGames => Set<TeamPasteGame>();
    public DbSet<Reroll> Rerolls => Set<Reroll>();
    public DbSet<RerollEntry> RerollEntries => Set<RerollEntry>();
    public DbSet<RerollOption> RerollOptions => Set<RerollOption>();
    public DbSet<DeviceRegistration> DeviceRegistrations => Set<DeviceRegistration>();
    public DbSet<NotificationPreference> NotificationPreferences => Set<NotificationPreference>();
    public DbSet<NotificationRecord> Notifications => Set<NotificationRecord>();
    public DbSet<DiscordReminder> DiscordReminders => Set<DiscordReminder>();
    public DbSet<CoachBanner> CoachBanners => Set<CoachBanner>();
    public DbSet<PickCustom> PickCustoms => Set<PickCustom>();

    protected override void ConfigureConventions(ModelConfigurationBuilder cfg)
    {
        cfg.Properties<DateTimeOffset>().HaveConversion<UtcTicksConverter>();
    }

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<CoachBanner>(e =>
        {
            e.HasKey(x => x.CoachId);
            e.Property(x => x.Title).HasMaxLength(UploadedImages.TitleMaxLength);
        });

        b.Entity<PickCustom>(e =>
        {
            e.HasKey(x => x.PickId);
            e.Property(x => x.Nickname).HasMaxLength(PickCustom.NicknameMaxLength);
            e.HasOne(x => x.Pick).WithOne().HasForeignKey<PickCustom>(x => x.PickId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<DiscordReminder>()
            .HasIndex(r => r.Key)
            .IsUnique();

        // Discord's snowflake is the identity for the whole system, one row
        // per Discord account, no duplicates.
        b.Entity<User>()
            .HasIndex(u => u.DiscordId)
            .IsUnique();

        // Refresh tokens are looked up by hash on every refresh.
        b.Entity<RefreshToken>()
            .HasIndex(t => t.TokenHash)
            .IsUnique();

        b.Entity<RefreshToken>()
            .HasOne(t => t.User)
            .WithMany(u => u.RefreshTokens)
            .HasForeignKey(t => t.UserId)
            .OnDelete(DeleteBehavior.Cascade);

        // IsActive is computed from other columns; it isn't storage.
        b.Entity<RefreshToken>().Ignore(t => t.IsActive);

        // One draft per league.
        b.Entity<League>()
            .HasOne(l => l.Draft)
            .WithOne(d => d.League)
            .HasForeignKey<Draft>(d => d.LeagueId)
            .OnDelete(DeleteBehavior.Cascade);

        // A league can only configure each tier once.
        b.Entity<TierRule>()
            .HasIndex(t => new { t.LeagueId, t.Tier })
            .IsUnique();

        // A pokemon name appears at most once per league pool.
        b.Entity<PokemonEntry>()
            .HasIndex(p => new { p.LeagueId, p.Name })
            .IsUnique();

        b.Entity<PokedexEntry>()
            .HasIndex(p => new { p.LeagueId, p.Name })
            .IsUnique();

        b.Entity<LeagueBan>()
            .HasIndex(x => new { x.LeagueId, x.Kind, x.ShowdownId })
            .IsUnique();

        b.Entity<LeagueBan>()
            .HasOne(x => x.League)
            .WithMany()
            .HasForeignKey(x => x.LeagueId)
            .OnDelete(DeleteBehavior.Cascade);

        // The core draft invariant: a pokemon has at most one active pick. A pick
        // retired by a swap (ReplacedAt set) frees its mon to be picked again.
        b.Entity<Pick>()
            .HasIndex(p => p.PokemonEntryId)
            .IsUnique()
            .HasFilter("\"ReplacedAt\" IS NULL");

        b.Entity<Pick>()
            .HasIndex(p => new { p.DraftId, p.PickNumber })
            .IsUnique();

        // A rolled-back pick takes the passes recorded with it, so they come back into play.
        b.Entity<PassedOption>()
            .HasOne(o => o.Pick)
            .WithMany()
            .HasForeignKey(o => o.PickId)
            .OnDelete(DeleteBehavior.Cascade);

        b.Entity<PassedOption>()
            .HasIndex(o => new { o.DraftId, o.TeamId });

        // One stat row per pick; deleting the pick removes it (DB-level cascade,
        // so the sim's bulk pick delete clears stats too).
        b.Entity<PokemonStat>()
            .HasOne(s => s.Pick)
            .WithOne(p => p.Stat)
            .HasForeignKey<PokemonStat>(s => s.PickId)
            .OnDelete(DeleteBehavior.Cascade);
        b.Entity<PlayoffStat>()
            .HasOne(s => s.Pick)
            .WithOne(p => p.PlayoffStat)
            .HasForeignKey<PlayoffStat>(s => s.PickId)
            .OnDelete(DeleteBehavior.Cascade);

        b.Entity<PokemonEntry>()
            .HasOne(p => p.DraftedByTeam)
            .WithMany()
            .HasForeignKey(p => p.DraftedByTeamId)
            .OnDelete(DeleteBehavior.SetNull);

        b.Entity<DraftSlot>()
            .HasIndex(s => new { s.DraftId, s.Position })
            .IsUnique();

        b.Entity<OfferedOption>()
            .HasIndex(o => new { o.DraftId, o.PokemonEntryId })
            .IsUnique();
        b.Entity<OfferedOption>()
            .HasIndex(o => new { o.DraftId, o.Position });

        // A coach readies up for a draft at most once.
        b.Entity<DraftParticipant>()
            .HasIndex(p => new { p.DraftId, p.DiscordId })
            .IsUnique();

        // Match has two FKs to Team; cascade would create multiple paths,
        // so both are restricted and teams must be detached before delete.
        b.Entity<Match>()
            .HasOne(m => m.HomeTeam)
            .WithMany()
            .HasForeignKey(m => m.HomeTeamId)
            .OnDelete(DeleteBehavior.Restrict);

        b.Entity<Match>()
            .HasOne(m => m.AwayTeam)
            .WithMany()
            .HasForeignKey(m => m.AwayTeamId)
            .OnDelete(DeleteBehavior.Restrict);

        b.Entity<TeamPaste>()
            .HasOne(p => p.League)
            .WithMany()
            .HasForeignKey(p => p.LeagueId)
            .OnDelete(DeleteBehavior.Cascade);

        b.Entity<TeamPaste>()
            .HasIndex(p => p.SourceKey)
            .IsUnique();

        b.Entity<TeamPasteSet>()
            .HasOne(s => s.TeamPaste)
            .WithMany(p => p.Sets)
            .HasForeignKey(s => s.TeamPasteId)
            .OnDelete(DeleteBehavior.Cascade);

        b.Entity<TeamPasteSet>().HasIndex(s => s.SpeciesId);
        b.Entity<TeamPasteSet>().HasIndex(s => s.BaseSpeciesId);

        b.Entity<TeamPasteGame>()
            .HasOne(g => g.TeamPaste)
            .WithMany(p => p.Games)
            .HasForeignKey(g => g.TeamPasteId)
            .OnDelete(DeleteBehavior.Cascade);

        // Deleting a match (a season reset) drops its links, never the pastes.
        b.Entity<TeamPasteGame>()
            .HasOne(g => g.Match)
            .WithMany()
            .HasForeignKey(g => g.MatchId)
            .OnDelete(DeleteBehavior.Cascade);

        b.Entity<TeamPasteGame>()
            .HasIndex(g => new { g.TeamPasteId, g.MatchId, g.Side })
            .IsUnique();

        b.Entity<TeamPasteGame>().HasIndex(g => g.MatchId);

        // One reroll round per league, one entry per team in it.
        b.Entity<Reroll>()
            .HasIndex(r => r.LeagueId)
            .IsUnique();

        b.Entity<RerollEntry>()
            .HasIndex(e => new { e.RerollId, e.TeamId })
            .IsUnique();

        // An entry's pick links never block deleting a pick (draft abort, sims).
        b.Entity<RerollEntry>()
            .HasOne(e => e.DroppedPick)
            .WithMany()
            .HasForeignKey(e => e.DroppedPickId)
            .OnDelete(DeleteBehavior.SetNull);

        b.Entity<RerollEntry>()
            .HasOne(e => e.NewPick)
            .WithMany()
            .HasForeignKey(e => e.NewPickId)
            .OnDelete(DeleteBehavior.SetNull);

        // Push tokens are unique per device; re-registering upserts.
        b.Entity<DeviceRegistration>()
            .HasIndex(d => d.PushToken)
            .IsUnique();

        b.Entity<DeviceRegistration>()
            .HasIndex(d => d.UserId);

        b.Entity<NotificationPreference>()
            .HasIndex(n => new { n.UserId, n.Kind })
            .IsUnique();

        // The app's main query: my unread notifications, newest first.
        b.Entity<NotificationRecord>()
            .HasIndex(n => new { n.UserId, n.CreatedAt });
    }
}
