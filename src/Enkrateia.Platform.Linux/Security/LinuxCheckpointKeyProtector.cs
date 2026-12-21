using System.Security.Cryptography;
using System.Text;
using Enkrateia.Core.Abstractions;

namespace Enkrateia.Platform.Linux.Security;

/// <summary>
/// Linux AES-256 checkpoint key protector backed by a root-only (0600) key file combined with /etc/machine-id.
/// </summary>
public sealed class LinuxCheckpointKeyProtector : ICheckpointKeyProtector
{
    private readonly string _keyFilePath;
    private readonly object _sync = new();
    private byte[]? _cachedKey;

    public LinuxCheckpointKeyProtector(string keyFilePath)
    {
        _keyFilePath = keyFilePath;
    }

    public byte[] GetOrCreateCheckpointKey()
    {
        lock (_sync)
        {
            if (_cachedKey is not null) return _cachedKey;

            string? dir = Path.GetDirectoryName(_keyFilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            byte[] rawSeed;
            if (File.Exists(_keyFilePath))
            {
                rawSeed = File.ReadAllBytes(_keyFilePath);
            }
            else
            {
                rawSeed = RandomNumberGenerator.GetBytes(32);
                File.WriteAllBytes(_keyFilePath, rawSeed);
                if (OperatingSystem.IsLinux())
                {
                    try
                    {
                        File.SetUnixFileMode(_keyFilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                    }
                    catch
                    {
                    }
                }
            }

            string machineId = File.Exists("/etc/machine-id")
                ? File.ReadAllText("/etc/machine-id").Trim()
                : Environment.MachineName;

            byte[] salt = Encoding.UTF8.GetBytes($"enkrateia-linux-v1:{machineId}");
            _cachedKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, rawSeed, 32, salt);
            return _cachedKey;
        }
    }
}
