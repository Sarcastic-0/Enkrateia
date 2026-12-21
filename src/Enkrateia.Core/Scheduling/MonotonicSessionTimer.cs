using System.Security.Cryptography;
using System.Text.Json;
using Enkrateia.Core.Abstractions;
using Enkrateia.Core.Crypto;
using Enkrateia.Core.Models;

namespace Enkrateia.Core.Scheduling;

/// <summary>
/// Encrypted checkpoint payload persisted to SQLite so active study sessions survive hard PC reboots
/// without trusting the user-modifiable system wall clock.
/// </summary>
public sealed record SessionCheckpointPayload(
    Guid SessionId,
    SessionPlan Plan,
    long AccumulatedElapsedMs,
    long LastBootTickMs,
    EnforcementState LastKnownState,
    long? GraceStartedAtElapsedMs,
    int LockoutRotationIndex,
    DateTimeOffset SavedUtc);

/// <summary>
/// Sealed AES-256-GCM representation stored on disk in SQLite.
/// </summary>
public sealed record EncryptedSessionCheckpoint(
    Guid SessionId,
    byte[] Nonce,
    byte[] Ciphertext,
    byte[] AuthTag,
    DateTimeOffset UpdatedUtc);

/// <summary>
/// Tracks monotonic session elapsed time using IMonotonicClock (Environment.TickCount64) and creates
/// AES-256-GCM authenticated checkpoints so neither system clock tampering nor PC reboots can bypass a session.
/// </summary>
public sealed class MonotonicSessionTimer
{
    private readonly IMonotonicClock _clock;
    private readonly ICheckpointKeyProtector _keyProtector;
    private readonly object _sync = new();

    private Guid? _sessionId;
    private SessionPlan? _plan;
    private long _baseAccumulatedMs;
    private long _anchorBootTickMs;
    private bool _isRunning;

    public MonotonicSessionTimer(IMonotonicClock clock, ICheckpointKeyProtector keyProtector)
    {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _keyProtector = keyProtector ?? throw new ArgumentNullException(nameof(keyProtector));
    }

    public bool IsRunning
    {
        get
        {
            lock (_sync)
            {
                return _isRunning;
            }
        }
    }

    public Guid? ActiveSessionId
    {
        get
        {
            lock (_sync)
            {
                return _sessionId;
            }
        }
    }

    public void StartNew(Guid sessionId, SessionPlan plan)
    {
        if (sessionId == Guid.Empty)
        {
            throw new ArgumentException("SessionId cannot be empty.", nameof(sessionId));
        }
        ArgumentNullException.ThrowIfNull(plan);

        lock (_sync)
        {
            _sessionId = sessionId;
            _plan = plan;
            _baseAccumulatedMs = 0L;
            _anchorBootTickMs = _clock.ElapsedMilliseconds;
            _isRunning = true;
        }
    }

    /// <summary>
    /// Decrypts and authenticates an AES-256-GCM checkpoint and resumes monotonic tracking.
    /// Automatically detects whether an OS reboot occurred (currentBootTick &lt; checkpoint.LastBootTickMs)
    /// or the service restarted within the same OS boot session.
    /// </summary>
    public SessionCheckpointPayload ResumeFromEncryptedCheckpoint(EncryptedSessionCheckpoint encryptedCheckpoint)
    {
        ArgumentNullException.ThrowIfNull(encryptedCheckpoint);

        byte[] key = _keyProtector.GetOrCreateCheckpointKey();
        byte[] plaintext;
        try
        {
            var envelope = new AesGcmEnvelope(
                encryptedCheckpoint.Nonce,
                encryptedCheckpoint.Ciphertext,
                encryptedCheckpoint.AuthTag);
            byte[] aad = encryptedCheckpoint.SessionId.ToByteArray();
            plaintext = Aes256GcmCrypto.Decrypt(key, envelope, aad);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }

        SessionCheckpointPayload payload = JsonSerializer.Deserialize<SessionCheckpointPayload>(plaintext)
            ?? throw new CryptographicException("Failed to deserialize session checkpoint payload.");

        if (payload.SessionId != encryptedCheckpoint.SessionId)
        {
            throw new CryptographicException("Checkpoint session identifier mismatch.");
        }

        lock (_sync)
        {
            long currentBootTick = _clock.ElapsedMilliseconds;

            // If currentBootTick >= LastBootTickMs, we may still be in the same OS boot (e.g., service auto-restarted
            // within milliseconds by SCM failure recovery). Count the monotonic delta during service restart.
            // If currentBootTick < LastBootTickMs, the PC rebooted: preserve AccumulatedElapsedMs and re-anchor to currentBootTick.
            if (currentBootTick >= payload.LastBootTickMs)
            {
                long sameBootDelta = currentBootTick - payload.LastBootTickMs;
                _baseAccumulatedMs = checked(payload.AccumulatedElapsedMs + sameBootDelta);
            }
            else
            {
                _baseAccumulatedMs = Math.Max(0L, payload.AccumulatedElapsedMs);
            }

            _anchorBootTickMs = currentBootTick;
            _sessionId = payload.SessionId;
            _plan = payload.Plan;
            _isRunning = true;

            return payload with { AccumulatedElapsedMs = _baseAccumulatedMs, LastBootTickMs = currentBootTick };
        }
    }

    public TimeSpan GetElapsed()
    {
        lock (_sync)
        {
            if (!_isRunning)
            {
                return TimeSpan.Zero;
            }

            long currentTick = _clock.ElapsedMilliseconds;
            long delta = Math.Max(0L, currentTick - _anchorBootTickMs);
            return TimeSpan.FromMilliseconds(checked(_baseAccumulatedMs + delta));
        }
    }

    /// <summary>
    /// Creates an AES-256-GCM encrypted checkpoint of the current monotonic session state.
    /// </summary>
    public EncryptedSessionCheckpoint CreateEncryptedCheckpoint(
        EnforcementState currentState,
        TimeSpan? graceStartedAtElapsed,
        int lockoutRotationIndex)
    {
        SessionCheckpointPayload payload;
        lock (_sync)
        {
            if (!_isRunning || !_sessionId.HasValue || _plan is null)
            {
                throw new InvalidOperationException("Cannot create a checkpoint when no session is running.");
            }

            long currentTick = _clock.ElapsedMilliseconds;
            long delta = Math.Max(0L, currentTick - _anchorBootTickMs);
            _baseAccumulatedMs = checked(_baseAccumulatedMs + delta);
            _anchorBootTickMs = currentTick;

            payload = new SessionCheckpointPayload(
                SessionId: _sessionId.Value,
                Plan: _plan,
                AccumulatedElapsedMs: _baseAccumulatedMs,
                LastBootTickMs: currentTick,
                LastKnownState: currentState,
                GraceStartedAtElapsedMs: graceStartedAtElapsed.HasValue
                    ? (long)graceStartedAtElapsed.Value.TotalMilliseconds
                    : null,
                LockoutRotationIndex: lockoutRotationIndex,
                SavedUtc: _clock.UtcNow);
        }

        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        byte[] key = _keyProtector.GetOrCreateCheckpointKey();
        try
        {
            byte[] aad = payload.SessionId.ToByteArray();
            AesGcmEnvelope envelope = Aes256GcmCrypto.Encrypt(key, jsonBytes, aad);
            return new EncryptedSessionCheckpoint(
                SessionId: payload.SessionId,
                Nonce: envelope.Nonce,
                Ciphertext: envelope.Ciphertext,
                AuthTag: envelope.Tag,
                UpdatedUtc: payload.SavedUtc);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(jsonBytes);
        }
    }

    public void Stop()
    {
        lock (_sync)
        {
            _isRunning = false;
            _sessionId = null;
            _plan = null;
            _baseAccumulatedMs = 0L;
            _anchorBootTickMs = 0L;
        }
    }
}
