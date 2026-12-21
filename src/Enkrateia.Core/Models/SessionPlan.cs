using System.Text.Json.Serialization;

namespace Enkrateia.Core.Models;

public enum SessionBlockKind
{
    Study = 1,
    DopamineBreak = 2
}

/// <summary>
/// A single scheduled block within an Enkrateia study session plan.
/// </summary>
public sealed record SessionBlock(
    int Index,
    SessionBlockKind Kind,
    TimeSpan Duration)
{
    /// <summary>
    /// Computes the final warning window for a Dopamine Break: Min(5 minutes, 25% of break duration).
    /// Returns TimeSpan.Zero for Study blocks.
    /// </summary>
    [JsonIgnore]
    public TimeSpan BreakWarningDuration
    {
        get
        {
            if (Kind != SessionBlockKind.DopamineBreak || Duration <= TimeSpan.Zero)
            {
                return TimeSpan.Zero;
            }

            TimeSpan quarterBreak = TimeSpan.FromTicks(Duration.Ticks / 4);
            TimeSpan fiveMinutes = TimeSpan.FromMinutes(5);
            return quarterBreak < fiveMinutes ? quarterBreak : fiveMinutes;
        }
    }
}

/// <summary>
/// Full pre-committed session schedule configured before locking in.
/// Example: 90m Study -> 20m Break -> 90m Study -> 20m Break -> 20m Study.
/// </summary>
public sealed class SessionPlan
{
    public static readonly TimeSpan DefaultValorantGraceMaxDuration = TimeSpan.FromMinutes(45);
    public static readonly TimeSpan DefaultValorantLobbyKillDelay = TimeSpan.FromSeconds(3);

    public IReadOnlyList<SessionBlock> Blocks { get; }
    public TimeSpan ValorantGraceMaxDuration { get; }
    public TimeSpan ValorantLobbyKillDelay { get; }
    public SessionMode Mode { get; }

    [JsonConstructor]
    public SessionPlan(
        IReadOnlyList<SessionBlock> blocks,
        TimeSpan valorantGraceMaxDuration,
        TimeSpan valorantLobbyKillDelay,
        SessionMode mode = SessionMode.Study)
        : this(blocks, (TimeSpan?)valorantGraceMaxDuration, (TimeSpan?)valorantLobbyKillDelay, mode)
    {
    }

    public SessionPlan(
        IReadOnlyList<SessionBlock> blocks,
        TimeSpan? valorantGraceMaxDuration = null,
        TimeSpan? valorantLobbyKillDelay = null,
        SessionMode mode = SessionMode.Study)
    {
        ArgumentNullException.ThrowIfNull(blocks);
        if (blocks.Count == 0)
        {
            throw new ArgumentException("A session plan must contain at least one block.", nameof(blocks));
        }

        var normalized = new List<SessionBlock>(blocks.Count);
        for (int i = 0; i < blocks.Count; i++)
        {
            SessionBlock block = blocks[i];
            if (block.Duration <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(blocks), $"Block {i} duration must be positive.");
            }
            normalized.Add(block with { Index = i });
        }

        TimeSpan graceCap = valorantGraceMaxDuration ?? DefaultValorantGraceMaxDuration;
        if (graceCap <= TimeSpan.Zero || graceCap > TimeSpan.FromHours(3))
        {
            throw new ArgumentOutOfRangeException(nameof(valorantGraceMaxDuration), "Valorant grace max cap must be between 1 second and 3 hours.");
        }

        TimeSpan killDelay = valorantLobbyKillDelay ?? DefaultValorantLobbyKillDelay;
        if (killDelay < TimeSpan.Zero || killDelay > TimeSpan.FromSeconds(5))
        {
            throw new ArgumentOutOfRangeException(nameof(valorantLobbyKillDelay), "Valorant lobby kill delay must be between 0 and 5 seconds.");
        }

        Blocks = normalized;
        ValorantGraceMaxDuration = graceCap;
        ValorantLobbyKillDelay = killDelay;
        Mode = Enum.IsDefined(mode) ? mode : SessionMode.Study;
    }

    [JsonIgnore]
    public TimeSpan TotalPlannedDuration =>
        TimeSpan.FromTicks(Blocks.Sum(b => b.Duration.Ticks));

    /// <summary>
    /// Builds a multi-cycle Study/Dopamine Break plan, with an optional trailing study block.
    /// </summary>
    public static SessionPlan CreateCyclic(
        TimeSpan studyDuration,
        TimeSpan breakDuration,
        int cycles,
        TimeSpan? trailingStudyDuration = null,
        TimeSpan? valorantGraceMaxDuration = null,
        SessionMode mode = SessionMode.Study)
    {
        if (studyDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(studyDuration), "Study duration must be positive.");
        }
        if (cycles < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(cycles), "Cycles must be at least 1.");
        }
        if (cycles > 1 && breakDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(breakDuration), "Break duration must be positive when cycles > 1.");
        }

        var blocks = new List<SessionBlock>();
        for (int i = 0; i < cycles; i++)
        {
            blocks.Add(new SessionBlock(blocks.Count, SessionBlockKind.Study, studyDuration));
            bool hasMoreBlocks = i < cycles - 1 || (trailingStudyDuration.HasValue && trailingStudyDuration.Value > TimeSpan.Zero);
            if (hasMoreBlocks && breakDuration > TimeSpan.Zero)
            {
                blocks.Add(new SessionBlock(blocks.Count, SessionBlockKind.DopamineBreak, breakDuration));
            }
        }

        if (trailingStudyDuration.HasValue && trailingStudyDuration.Value > TimeSpan.Zero)
        {
            blocks.Add(new SessionBlock(blocks.Count, SessionBlockKind.Study, trailingStudyDuration.Value));
        }

        return new SessionPlan(blocks, valorantGraceMaxDuration, mode: mode);
    }

    /// <summary>
    /// Creates a Timed Gaming session: games are unlocked for <paramref name="gamingDuration"/> (with 24/7 Permanent Blocklist active),
    /// triggers the 5-minute HUD warning + Toast/Audio fallback at the end, and enforces Hard Cut (or Valorant Match Grace) at 00:00.
    /// </summary>
    public static SessionPlan CreateTimedGaming(
        TimeSpan gamingDuration,
        TimeSpan? valorantGraceMaxDuration = null)
    {
        if (gamingDuration < TimeSpan.FromMinutes(1))
        {
            throw new ArgumentOutOfRangeException(nameof(gamingDuration), "Timed Gaming duration must be at least 1 minute.");
        }

        return new SessionPlan(
            [new SessionBlock(0, SessionBlockKind.DopamineBreak, gamingDuration)],
            valorantGraceMaxDuration,
            mode: SessionMode.Gaming);
    }

    /// <summary>
    /// Auto-splits <paramref name="totalStudyDuration"/> into (<paramref name="breakCount"/> + 1) study blocks
    /// interleaved with <paramref name="breakCount"/> dopamine breaks of <paramref name="durationPerBreak"/> each.
    /// </summary>
    public static SessionPlan CreateMarathon(
        TimeSpan totalStudyDuration,
        int breakCount,
        TimeSpan durationPerBreak,
        TimeSpan? valorantGraceMaxDuration = null,
        SessionMode mode = SessionMode.Study)
    {
        if (totalStudyDuration < TimeSpan.FromMinutes(1))
        {
            throw new ArgumentOutOfRangeException(nameof(totalStudyDuration), "Total study duration must be at least 1 minute.");
        }
        if (breakCount < 0 || breakCount > 24)
        {
            throw new ArgumentOutOfRangeException(nameof(breakCount), "Break count must be between 0 and 24.");
        }
        if (breakCount > 0 && durationPerBreak <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(durationPerBreak), "Break duration must be positive when breakCount > 0.");
        }

        int studySegmentCount = breakCount + 1;
        int totalStudyMinutes = Math.Max(studySegmentCount, (int)Math.Round(totalStudyDuration.TotalMinutes));
        int baseStudyMin = totalStudyMinutes / studySegmentCount;
        int remainderStudyMin = totalStudyMinutes % studySegmentCount;

        var blocks = new List<SessionBlock>(studySegmentCount + breakCount);
        for (int i = 0; i < studySegmentCount; i++)
        {
            int segMinutes = baseStudyMin + (i < remainderStudyMin ? 1 : 0);
            blocks.Add(new SessionBlock(blocks.Count, SessionBlockKind.Study, TimeSpan.FromMinutes(segMinutes)));

            if (i < breakCount)
            {
                blocks.Add(new SessionBlock(blocks.Count, SessionBlockKind.DopamineBreak, durationPerBreak));
            }
        }

        return new SessionPlan(blocks, valorantGraceMaxDuration, mode: mode);
    }

    /// <summary>
    /// Auto-splits <paramref name="totalStudyDuration"/> and <paramref name="totalBreakBudget"/> evenly
    /// across <paramref name="breakCount"/> dopamine breaks.
    /// </summary>
    public static SessionPlan CreateMarathonFromTotalBreakBudget(
        TimeSpan totalStudyDuration,
        int breakCount,
        TimeSpan totalBreakBudget,
        TimeSpan? valorantGraceMaxDuration = null,
        SessionMode mode = SessionMode.Study)
    {
        if (breakCount <= 0)
        {
            return CreateMarathon(totalStudyDuration, 0, TimeSpan.Zero, valorantGraceMaxDuration, mode);
        }
        if (totalBreakBudget < TimeSpan.FromMinutes(breakCount))
        {
            throw new ArgumentOutOfRangeException(nameof(totalBreakBudget), "Total break budget must allow at least 1 minute per break.");
        }

        int studySegmentCount = breakCount + 1;
        int totalStudyMinutes = Math.Max(studySegmentCount, (int)Math.Round(totalStudyDuration.TotalMinutes));
        int baseStudyMin = totalStudyMinutes / studySegmentCount;
        int remStudyMin = totalStudyMinutes % studySegmentCount;

        int totalBreakMinutes = (int)Math.Round(totalBreakBudget.TotalMinutes);
        int baseBreakMin = totalBreakMinutes / breakCount;
        int remBreakMin = totalBreakMinutes % breakCount;

        var blocks = new List<SessionBlock>(studySegmentCount + breakCount);
        for (int i = 0; i < studySegmentCount; i++)
        {
            int studyMin = baseStudyMin + (i < remStudyMin ? 1 : 0);
            blocks.Add(new SessionBlock(blocks.Count, SessionBlockKind.Study, TimeSpan.FromMinutes(studyMin)));

            if (i < breakCount)
            {
                int breakMin = baseBreakMin + (i < remBreakMin ? 1 : 0);
                blocks.Add(new SessionBlock(blocks.Count, SessionBlockKind.DopamineBreak, TimeSpan.FromMinutes(breakMin)));
            }
        }

        return new SessionPlan(blocks, valorantGraceMaxDuration, mode: mode);
    }
}
