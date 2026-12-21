using System.Security.Cryptography;
using Enkrateia.Core.Abstractions;

namespace Enkrateia.Core.Crypto;

/// <summary>
/// Ephemeral in-memory 256-bit key provider for unit tests and non-Windows fallback environments.
/// </summary>
public sealed class InMemoryCheckpointKeyProtector : ICheckpointKeyProtector
{
    private readonly byte[] _key;

    public InMemoryCheckpointKeyProtector(byte[]? existingKey = null)
    {
        if (existingKey is not null)
        {
            if (existingKey.Length != 32)
            {
                throw new ArgumentException("AES-256-GCM key must be exactly 32 bytes.", nameof(existingKey));
            }
            _key = (byte[])existingKey.Clone();
        }
        else
        {
            _key = RandomNumberGenerator.GetBytes(32);
        }
    }

    public byte[] GetOrCreateCheckpointKey() => (byte[])_key.Clone();
}

/// <summary>
/// Authenticated AES-256-GCM envelope for encrypting active lockout state and session checkpoints.
/// </summary>
public sealed record AesGcmEnvelope(
    byte[] Nonce,
    byte[] Ciphertext,
    byte[] Tag);

/// <summary>
/// Helper for AES-256-GCM (96-bit nonce, 128-bit authentication tag) authenticated encryption.
/// </summary>
public static class Aes256GcmCrypto
{
    public const int KeySizeBytes = 32;
    public const int NonceSizeBytes = 12;
    public const int TagSizeBytes = 16;

    public static AesGcmEnvelope Encrypt(
        ReadOnlySpan<byte> key,
        ReadOnlySpan<byte> plaintext,
        ReadOnlySpan<byte> associatedData = default)
    {
        if (key.Length != KeySizeBytes)
        {
            throw new ArgumentException("AES-256-GCM requires a 32-byte key.", nameof(key));
        }

        byte[] nonce = RandomNumberGenerator.GetBytes(NonceSizeBytes);
        byte[] ciphertext = new byte[plaintext.Length];
        byte[] tag = new byte[TagSizeBytes];

        using var aesGcm = new AesGcm(key, TagSizeBytes);
        aesGcm.Encrypt(nonce, plaintext, ciphertext, tag, associatedData);

        return new AesGcmEnvelope(nonce, ciphertext, tag);
    }

    public static byte[] Decrypt(
        ReadOnlySpan<byte> key,
        AesGcmEnvelope envelope,
        ReadOnlySpan<byte> associatedData = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        if (key.Length != KeySizeBytes)
        {
            throw new ArgumentException("AES-256-GCM requires a 32-byte key.", nameof(key));
        }
        if (envelope.Nonce.Length != NonceSizeBytes)
        {
            throw new CryptographicException("Invalid AES-GCM nonce length.");
        }
        if (envelope.Tag.Length != TagSizeBytes)
        {
            throw new CryptographicException("Invalid AES-GCM tag length.");
        }

        byte[] plaintext = new byte[envelope.Ciphertext.Length];
        using var aesGcm = new AesGcm(key, TagSizeBytes);
        aesGcm.Decrypt(envelope.Nonce, envelope.Ciphertext, envelope.Tag, plaintext, associatedData);
        return plaintext;
    }
}
