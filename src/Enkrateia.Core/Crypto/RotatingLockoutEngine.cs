using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Enkrateia.Core.Crypto;

/// <summary>
/// Publicly observable, non-secret status of the active cryptographic lockout engine.
/// Never contains the plaintext passcode or raw ephemeral AES key.
/// </summary>
public sealed record LockoutStatus(
    bool IsLocked,
    Guid? SessionId,
    int RotationIndex,
    TimeSpan NextRotationIn,
    byte[] PasscodeSalt,
    byte[] PasscodeSaltedSha256);

/// <summary>
/// Anti-self-sabotage cryptographic lockout engine:
/// - Generates a 256-bit CSPRNG passcode when a session starts and overwrites/rotates it every 10 minutes.
/// - Immediately discards the plaintext passcode from memory, storing ONLY its 256-bit salted SHA-256 hash.
/// - Seals the active internal lockout state inside memory using an ephemeral 256-bit AES-256-GCM key.
/// </summary>
public sealed class RotatingLockoutEngine : IDisposable
{
    public static readonly TimeSpan DefaultRotationInterval = TimeSpan.FromMinutes(10);
    private const int SaltSizeBytes = 32;
    private const int PasscodeEntropyBytes = 32;

    private readonly object _sync = new();
    private readonly TimeSpan _rotationInterval;
    private byte[] _ephemeralAesKey;
    private AesGcmEnvelope? _encryptedInternalState;
    private Guid? _activeSessionId;
    private bool _disposed;

    private sealed record InternalLockoutPayload(
        Guid SessionId,
        int RotationIndex,
        long LastRotationElapsedMs,
        long NextRotationElapsedMs,
        byte[] Salt,
        byte[] SaltedSha256Hash);

    public RotatingLockoutEngine(TimeSpan? rotationInterval = null)
    {
        TimeSpan interval = rotationInterval ?? DefaultRotationInterval;
        if (interval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(rotationInterval), "Rotation interval must be positive.");
        }

        _rotationInterval = interval;
        _ephemeralAesKey = RandomNumberGenerator.GetBytes(Aes256GcmCrypto.KeySizeBytes);
    }

    public TimeSpan RotationInterval => _rotationInterval;

    public bool IsLocked
    {
        get
        {
            lock (_sync)
            {
                ThrowIfDisposed();
                return _encryptedInternalState is not null && _activeSessionId.HasValue;
            }
        }
    }

    /// <summary>
    /// Activates the cryptographic lockout for a newly started or resumed session at the given monotonic elapsed time.
    /// The generated high-entropy CSPRNG passcode is immediately hashed and zeroed out of memory.
    /// </summary>
    public LockoutStatus Engage(Guid sessionId, TimeSpan currentSessionElapsed, int initialRotationIndex = 1)
    {
        if (sessionId == Guid.Empty)
        {
            throw new ArgumentException("SessionId cannot be empty.", nameof(sessionId));
        }

        lock (_sync)
        {
            ThrowIfDisposed();

            // Rotate the ephemeral in-memory AES-256-GCM key on every new session engagement.
            CryptographicOperations.ZeroMemory(_ephemeralAesKey);
            _ephemeralAesKey = RandomNumberGenerator.GetBytes(Aes256GcmCrypto.KeySizeBytes);
            _activeSessionId = sessionId;

            long elapsedMs = Math.Max(0L, (long)currentSessionElapsed.TotalMilliseconds);
            long nextRotationMs = elapsedMs + (long)_rotationInterval.TotalMilliseconds;

            (byte[] salt, byte[] hash) = GenerateAndDiscardPasscode();

            var payload = new InternalLockoutPayload(
                SessionId: sessionId,
                RotationIndex: Math.Max(1, initialRotationIndex),
                LastRotationElapsedMs: elapsedMs,
                NextRotationElapsedMs: nextRotationMs,
                Salt: salt,
                SaltedSha256Hash: hash);

            SealPayload(payload);
            return ToStatus(payload, elapsedMs);
        }
    }

    /// <summary>
    /// Advances the lockout engine to the current monotonic session elapsed time.
    /// Automatically rotates and overwrites the passcode every 10 minutes (or multiple intervals if hibernated).
    /// Returns true if a rotation occurred on this tick.
    /// </summary>
    public bool AdvanceAndRotateIfDue(TimeSpan currentSessionElapsed, out LockoutStatus status)
    {
        lock (_sync)
        {
            ThrowIfDisposed();

            if (_encryptedInternalState is null || !_activeSessionId.HasValue)
            {
                status = new LockoutStatus(false, null, 0, TimeSpan.Zero, Array.Empty<byte>(), Array.Empty<byte>());
                return false;
            }

            InternalLockoutPayload payload = UnsealPayload();
            long elapsedMs = Math.Max(0L, (long)currentSessionElapsed.TotalMilliseconds);

            if (elapsedMs < payload.NextRotationElapsedMs)
            {
                status = ToStatus(payload, elapsedMs);
                return false;
            }

            long intervalMs = Math.Max(1L, (long)_rotationInterval.TotalMilliseconds);
            long intervalsPassed = ((elapsedMs - payload.NextRotationElapsedMs) / intervalMs) + 1;
            int newRotationIndex = checked(payload.RotationIndex + (int)intervalsPassed);
            long newNextRotationMs = payload.NextRotationElapsedMs + (intervalsPassed * intervalMs);

            (byte[] newSalt, byte[] newHash) = GenerateAndDiscardPasscode();

            var rotatedPayload = new InternalLockoutPayload(
                SessionId: payload.SessionId,
                RotationIndex: newRotationIndex,
                LastRotationElapsedMs: elapsedMs,
                NextRotationElapsedMs: newNextRotationMs,
                Salt: newSalt,
                SaltedSha256Hash: newHash);

            SealPayload(rotatedPayload);
            status = ToStatus(rotatedPayload, elapsedMs);
            return true;
        }
    }

    /// <summary>
    /// Reads the current lockout status by authenticating and decrypting the ephemeral AES-256-GCM state.
    /// </summary>
    public LockoutStatus GetStatus(TimeSpan currentSessionElapsed)
    {
        lock (_sync)
        {
            ThrowIfDisposed();

            if (_encryptedInternalState is null || !_activeSessionId.HasValue)
            {
                return new LockoutStatus(false, null, 0, TimeSpan.Zero, Array.Empty<byte>(), Array.Empty<byte>());
            }

            InternalLockoutPayload payload = UnsealPayload();
            long elapsedMs = Math.Max(0L, (long)currentSessionElapsed.TotalMilliseconds);
            return ToStatus(payload, elapsedMs);
        }
    }

    /// <summary>
    /// Constant-time salted SHA-256 verification against the currently active rotating passcode hash.
    /// Since the CSPRNG passcode is discarded immediately on generation and rotated every 10 minutes,
    /// user guesses always fail in constant time.
    /// </summary>
    public bool VerifyPasscode(ReadOnlySpan<char> candidatePasscode)
    {
        if (candidatePasscode.IsEmpty)
        {
            return false;
        }

        lock (_sync)
        {
            ThrowIfDisposed();
            if (_encryptedInternalState is null || !_activeSessionId.HasValue)
            {
                return false;
            }

            InternalLockoutPayload payload = UnsealPayload();
            byte[] candidateHash = ComputeSaltedSha256(payload.Salt, candidatePasscode);
            try
            {
                return CryptographicOperations.FixedTimeEquals(candidateHash, payload.SaltedSha256Hash);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(candidateHash);
            }
        }
    }

    /// <summary>
    /// Releases the lockout ONLY when the entire scheduled session naturally completes (00:00:00).
    /// </summary>
    public void ReleaseOnNaturalCompletion()
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            _encryptedInternalState = null;
            _activeSessionId = null;
            CryptographicOperations.ZeroMemory(_ephemeralAesKey);
            _ephemeralAesKey = RandomNumberGenerator.GetBytes(Aes256GcmCrypto.KeySizeBytes);
        }
    }

    internal static byte[] ComputeSaltedSha256(ReadOnlySpan<byte> salt, ReadOnlySpan<char> passcode)
    {
        int maxUtf8Bytes = Encoding.UTF8.GetMaxByteCount(passcode.Length);
        byte[] combined = new byte[salt.Length + maxUtf8Bytes];
        try
        {
            salt.CopyTo(combined);
            int written = Encoding.UTF8.GetBytes(passcode, combined.AsSpan(salt.Length));
            return SHA256.HashData(combined.AsSpan(0, salt.Length + written));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(combined);
        }
    }

    private static (byte[] Salt, byte[] Hash) GenerateAndDiscardPasscode()
    {
        byte[] rawPasscodeEntropy = RandomNumberGenerator.GetBytes(PasscodeEntropyBytes);
        byte[] salt = RandomNumberGenerator.GetBytes(SaltSizeBytes);
        char[] passcodeChars = Convert.ToHexString(rawPasscodeEntropy).ToCharArray();

        try
        {
            byte[] hash = ComputeSaltedSha256(salt, passcodeChars);
            return (salt, hash);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(rawPasscodeEntropy);
            Array.Clear(passcodeChars, 0, passcodeChars.Length);
        }
    }

    private void SealPayload(InternalLockoutPayload payload)
    {
        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        try
        {
            byte[] aad = payload.SessionId.ToByteArray();
            _encryptedInternalState = Aes256GcmCrypto.Encrypt(_ephemeralAesKey, jsonBytes, aad);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(jsonBytes);
        }
    }

    private InternalLockoutPayload UnsealPayload()
    {
        if (_encryptedInternalState is null || !_activeSessionId.HasValue)
        {
            throw new InvalidOperationException("Lockout state is not active.");
        }

        byte[] aad = _activeSessionId.Value.ToByteArray();
        byte[] jsonBytes = Aes256GcmCrypto.Decrypt(_ephemeralAesKey, _encryptedInternalState, aad);
        try
        {
            return JsonSerializer.Deserialize<InternalLockoutPayload>(jsonBytes)
                ?? throw new CryptographicException("Failed to deserialize decrypted lockout state.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(jsonBytes);
        }
    }

    private static LockoutStatus ToStatus(InternalLockoutPayload payload, long currentElapsedMs)
    {
        long remainingMs = Math.Max(0L, payload.NextRotationElapsedMs - currentElapsedMs);
        return new LockoutStatus(
            IsLocked: true,
            SessionId: payload.SessionId,
            RotationIndex: payload.RotationIndex,
            NextRotationIn: TimeSpan.FromMilliseconds(remainingMs),
            PasscodeSalt: (byte[])payload.Salt.Clone(),
            PasscodeSaltedSha256: (byte[])payload.SaltedSha256Hash.Clone());
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            CryptographicOperations.ZeroMemory(_ephemeralAesKey);
            _encryptedInternalState = null;
            _activeSessionId = null;
            _disposed = true;
        }
    }
}
