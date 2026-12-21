using System.Security.Cryptography;
using Enkrateia.Core.Abstractions;

namespace Enkrateia.Platform.Windows.Security;

/// <summary>
/// Windows LocalMachine DPAPI protector for sealing persistent session checkpoint encryption keys
/// so an active study session survives hard PC reboots under NT AUTHORITY\SYSTEM without exposing plaintext keys.
/// </summary>
public sealed class WindowsDpapiCheckpointKeyProtector : ICheckpointKeyProtector
{
    private static readonly byte[] AdditionalEntropy = "Enkrateia.Checkpoint.AES256GCM.v1"u8.ToArray();
    private readonly string _sealedKeyPath;

    public WindowsDpapiCheckpointKeyProtector(string sealedKeyPath)
    {
        _sealedKeyPath = sealedKeyPath;
    }

    public byte[] GetOrCreateCheckpointKey()
    {
        if (File.Exists(_sealedKeyPath))
        {
            byte[] protectedBytes = File.ReadAllBytes(_sealedKeyPath);
            return ProtectedData.Unprotect(protectedBytes, AdditionalEntropy, DataProtectionScope.LocalMachine);
        }

        string? directory = Path.GetDirectoryName(_sealedKeyPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        byte[] newKey = RandomNumberGenerator.GetBytes(32);
        byte[] encrypted = ProtectedData.Protect(newKey, AdditionalEntropy, DataProtectionScope.LocalMachine);
        File.WriteAllBytes(_sealedKeyPath, encrypted);
        return newKey;
    }
}
