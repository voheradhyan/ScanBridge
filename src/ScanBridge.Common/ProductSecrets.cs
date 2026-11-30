using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.Win32;

namespace ScanBridge.Common;

/// <summary>
/// The local-PC and per-session pre-shared keys for one product, DPAPI-protected under the
/// current user and kept in that product's own HKCU key. <see cref="SecretStore"/> is this
/// class bound to ScanBridge, and also holds the pairing-code material that only ScanBridge
/// uses; see there for why the keys are scoped the way they are.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ProductSecrets
{
    private const string SecretValueName = "Secret";

    private readonly ProductIdentity _identity;

    public ProductSecrets(ProductIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        _identity = identity;
    }

    private string LocalKeyPath => _identity.RegistryKeyPath;

    public string SessionKeyPath(uint sessionId) => $@"{LocalKeyPath}\Session\{sessionId}";

    /// <summary>Key for the local-PC hop: tray agent to the plugin hosted in mstsc.exe.</summary>
    public byte[] GetOrCreateLocalSecret() => GetOrCreate(LocalKeyPath);

    /// <summary>Key for the server hop: per-session agent to the PC-side peer.</summary>
    public byte[] GetOrCreateSessionSecret(uint sessionId) => GetOrCreate(SessionKeyPath(sessionId));

    /// <summary>Removes a session's key material. Called when the session ends.</summary>
    public void ClearSession(uint sessionId)
    {
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(SessionKeyPath(sessionId), throwOnMissingSubKey: false);
        }
        catch (UnauthorizedAccessException)
        {
            // Losing the race with session teardown is not worth failing a shutdown path over.
        }
    }

    private byte[] GetOrCreate(string keyPath)
    {
        using RegistryKey key = Registry.CurrentUser.CreateSubKey(keyPath, writable: true)
            ?? throw new InvalidOperationException($"Cannot open HKCU\\{keyPath}.");

        if (key.GetValue(SecretValueName) is byte[] existing && existing.Length > 0)
        {
            try
            {
                byte[] plaintext = Dpapi.Unprotect(existing);
                if (plaintext.Length == SecretStore.KeyLength) return plaintext;
                CryptographicOperations.ZeroMemory(plaintext);
            }
            catch (CryptographicException)
            {
                // Written by a different user, or the profile was reset. Replacing it is
                // correct: a key we cannot decrypt is a key no peer of ours can be using.
            }
        }

        byte[] secret = RandomNumberGenerator.GetBytes(SecretStore.KeyLength);
        key.SetValue(SecretValueName, Dpapi.Protect(secret, _identity.DpapiDescription), RegistryValueKind.Binary);
        return secret;
    }
}
