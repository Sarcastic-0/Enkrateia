using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Enkrateia.Core.Abstractions;
using Enkrateia.Core.Models;

namespace Enkrateia.Core.Scheduling;

public sealed record DailySkipConsumeResult(
    bool Allowed,
    int ClampedMinutes,
    DailySkipQuotaStatus QuotaStatus,
    string? ErrorMessage = null);

/// <summary>
/// Enforces the strict Wake-Up Intentionality Gate skip policy:
/// - Maximum 1 Temporary Skip per day, strictly capped at 60 minutes (15m..60m).
/// - No Consecutive Skips: after a skip is used, the Skip option stays locked until BOTH:
///   (1) at least one real Study or Work session completes cleanly (Timed Gaming does NOT unlock it), AND
///   (2) the next calendar day begins.
/// - Monotonic Clock Anti-Tamper: detects forward OS clock jumps on the same boot via Environment.TickCount64
///   so jumping the system clock forward cannot reset the daily skip quota.
/// </summary>
public sealed class DailySkipQuotaTracker
{
    public const int MaxSkipsPerDay = 1;
    public const int MinSkipMinutes = 15;
    public const int MaxSkipMinutes = 60;
    public const string SealedQuotaSettingKey = "wakeup_daily_skip_quota_sealed_v1";

    private static readonly TimeSpan ForwardClockTamperTolerance = TimeSpan.FromMinutes(30);

    private readonly object _sync = new();
    private PersistedSkipQuotaState _state = new();

    private sealed class PersistedSkipQuotaState
    {
        public string? LastSkipLocalDate { get; set; }
        public DateTimeOffset? LastSkipUtc { get; set; }
        public long LastSkipMonotonicMs { get; set; }
        public int SkipsUsedOnDate { get; set; }
        public bool CompletedFocusSessionSinceLastSkip { get; set; } = true;
    }

    public DailySkipQuotaStatus Evaluate(DateTimeOffset utcNow, DateOnly localToday, long currentMonotonicMs)
    {
        lock (_sync)
        {
            return EvaluateLocked(utcNow, localToday, currentMonotonicMs);
        }
    }

    public DailySkipConsumeResult TryConsumeSkip(
        int requestedMinutes,
        DateTimeOffset utcNow,
        DateOnly localToday,
        long currentMonotonicMs)
    {
        lock (_sync)
        {
            DailySkipQuotaStatus current = EvaluateLocked(utcNow, localToday, currentMonotonicMs);
            if (!current.CanSkipToday)
            {
                return new DailySkipConsumeResult(
                    Allowed: false,
                    ClampedMinutes: 0,
                    QuotaStatus: current,
                    ErrorMessage: current.BlockedReason ?? "Daily skip already used — choose Study, Work, or Timed Gaming to continue.");
            }

            int clamped = Math.Clamp(requestedMinutes, MinSkipMinutes, MaxSkipMinutes);
            _state.LastSkipLocalDate = localToday.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            _state.LastSkipUtc = utcNow;
            _state.LastSkipMonotonicMs = currentMonotonicMs;
            _state.SkipsUsedOnDate = 1;
            _state.CompletedFocusSessionSinceLastSkip = false;

            DailySkipQuotaStatus updated = EvaluateLocked(utcNow, localToday, currentMonotonicMs);
            return new DailySkipConsumeResult(
                Allowed: true,
                ClampedMinutes: clamped,
                QuotaStatus: updated);
        }
    }

    /// <summary>
    /// Unlocks the "No Consecutive Skips" gate ONLY when a real Study or Work session completes cleanly.
    /// Timed Gaming sessions do NOT unlock consecutive skips.
    /// </summary>
    public bool RecordCompletedSession(SessionMode completedMode)
    {
        if (completedMode is not (SessionMode.Study or SessionMode.Work))
        {
            return false;
        }

        lock (_sync)
        {
            if (_state.CompletedFocusSessionSinceLastSkip)
            {
                return false;
            }

            _state.CompletedFocusSessionSinceLastSkip = true;
            return true;
        }
    }

    public string ExportSealedState(ICheckpointKeyProtector? protector = null)
    {
        byte[] utf8;
        lock (_sync)
        {
            utf8 = JsonSerializer.SerializeToUtf8Bytes(_state);
        }

        if (protector is not null)
        {
            try
            {
                byte[] key = protector.GetOrCreateCheckpointKey();
                byte[] nonce = RandomNumberGenerator.GetBytes(12);
                byte[] ciphertext = new byte[utf8.Length];
                byte[] tag = new byte[16];
                using var aes = new AesGcm(key, 16);
                aes.Encrypt(nonce, utf8, ciphertext, tag);

                byte[] combined = new byte[12 + 16 + ciphertext.Length];
                Buffer.BlockCopy(nonce, 0, combined, 0, 12);
                Buffer.BlockCopy(tag, 0, combined, 12, 16);
                Buffer.BlockCopy(ciphertext, 0, combined, 28, ciphertext.Length);
                return "aesgcm:" + Convert.ToBase64String(combined);
            }
            catch
            {
            }
        }

        return "plain:" + Convert.ToBase64String(utf8);
    }

    public void ImportSealedState(string? raw, ICheckpointKeyProtector? protector = null)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        try
        {
            byte[] utf8;
            if (raw.StartsWith("aesgcm:", StringComparison.Ordinal) && protector is not null)
            {
                byte[] combined = Convert.FromBase64String(raw["aesgcm:".Length..]);
                if (combined.Length < 28) return;
                byte[] key = protector.GetOrCreateCheckpointKey();
                byte[] nonce = combined[..12];
                byte[] tag = combined[12..28];
                byte[] ciphertext = combined[28..];
                utf8 = new byte[ciphertext.Length];
                using var aes = new AesGcm(key, 16);
                aes.Decrypt(nonce, ciphertext, tag, utf8);
            }
            else if (raw.StartsWith("plain:", StringComparison.Ordinal))
            {
                utf8 = Convert.FromBase64String(raw["plain:".Length..]);
            }
            else
            {
                utf8 = Encoding.UTF8.GetBytes(raw);
            }

            PersistedSkipQuotaState? parsed = JsonSerializer.Deserialize<PersistedSkipQuotaState>(utf8);
            if (parsed is not null)
            {
                lock (_sync)
                {
                    _state = parsed;
                }
            }
        }
        catch
        {
            // Ignore corrupt state gracefully
        }
    }

    private DailySkipQuotaStatus EvaluateLocked(DateTimeOffset utcNow, DateOnly localToday, long currentMonotonicMs)
    {
        if (string.IsNullOrWhiteSpace(_state.LastSkipLocalDate) || !_state.LastSkipUtc.HasValue)
        {
            return new DailySkipQuotaStatus(
                CanSkipToday: true,
                SkipsUsedToday: 0,
                MaxSkipsPerDay: MaxSkipsPerDay,
                MaxSkipMinutes: MaxSkipMinutes,
                RequiresCompletedFocusSession: false,
                BlockedReason: null);
        }

        // 1. No Consecutive Skips: must complete at least one real Study or Work session since last skip
        if (!_state.CompletedFocusSessionSinceLastSkip)
        {
            return new DailySkipQuotaStatus(
                CanSkipToday: false,
                SkipsUsedToday: 1,
                MaxSkipsPerDay: MaxSkipsPerDay,
                MaxSkipMinutes: MaxSkipMinutes,
                RequiresCompletedFocusSession: true,
                BlockedReason: "Daily skip already used — choose Study, Work, or Timed Gaming to continue.");
        }

        bool parsedDate = DateOnly.TryParseExact(
            _state.LastSkipLocalDate,
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out DateOnly lastSkipDate);

        if (!parsedDate)
        {
            return new DailySkipQuotaStatus(true, 0, MaxSkipsPerDay, MaxSkipMinutes, false, null);
        }

        // 2. Same calendar day (or clock set backwards) -> daily cap still exhausted
        if (localToday <= lastSkipDate)
        {
            return new DailySkipQuotaStatus(
                CanSkipToday: false,
                SkipsUsedToday: Math.Max(1, _state.SkipsUsedOnDate),
                MaxSkipsPerDay: MaxSkipsPerDay,
                MaxSkipMinutes: MaxSkipMinutes,
                RequiresCompletedFocusSession: false,
                BlockedReason: "Daily skip already used — choose Study, Work, or Timed Gaming to continue.");
        }

        // 3. Calendar day advanced: guard against forward system-clock tampering on the same boot!
        if (currentMonotonicMs >= _state.LastSkipMonotonicMs)
        {
            TimeSpan wallElapsed = utcNow - _state.LastSkipUtc.Value;
            TimeSpan monoElapsed = TimeSpan.FromMilliseconds(currentMonotonicMs - _state.LastSkipMonotonicMs);

            if (wallElapsed > monoElapsed + ForwardClockTamperTolerance)
            {
                return new DailySkipQuotaStatus(
                    CanSkipToday: false,
                    SkipsUsedToday: 1,
                    MaxSkipsPerDay: MaxSkipsPerDay,
                    MaxSkipMinutes: MaxSkipMinutes,
                    RequiresCompletedFocusSession: false,
                    BlockedReason: "System clock jump detected — daily skip remains locked until real time elapses.");
            }
        }

        // Next day reached legitimately AND a real Study/Work session was completed -> quota reset!
        return new DailySkipQuotaStatus(
            CanSkipToday: true,
            SkipsUsedToday: 0,
            MaxSkipsPerDay: MaxSkipsPerDay,
            MaxSkipMinutes: MaxSkipMinutes,
            RequiresCompletedFocusSession: false,
            BlockedReason: null);
    }
}
