using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Saturn.Core.Platform;
using Saturn.Core.Utils;

namespace Saturn.Platform.iOS;

/// <summary>Keychain persistence seam (supports App Group Keychain Sharing on device).</summary>
public interface IIosKeychainBridge
{
    void Save(string service, string account, string accessGroup, string value);
    string? Load(string service, string account, string accessGroup);
}

/// <summary>
/// Encrypts secrets at rest using AES-256-GCM backed by an iOS Keychain master key
/// shared via Keychain Sharing with the NEPacketTunnelProvider extension.
/// </summary>
public sealed class iOSSecretProtector : ISecretProtector
{
    public const string Prefix = "ios1:";
    public const string DefaultService = "org.saturn.ui.ios.vault";
    public const string DefaultAccount = "master-key";
    public const string DefaultAccessGroup = "group.org.saturn.ui";
    private const int MaxPreservedUndecryptable = 1024;

    private readonly IIosKeychainBridge _keychain;
    private readonly string _accessGroup;
    private readonly ConcurrentDictionary<string, byte> _preservedUndecryptable = new(StringComparer.Ordinal);

    public iOSSecretProtector(IIosKeychainBridge? keychain = null, string accessGroup = DefaultAccessGroup)
    {
        _keychain = keychain ?? new InMemoryIosKeychain();
        _accessGroup = accessGroup;
    }

    public bool HasUnprotectFailures => !_preservedUndecryptable.IsEmpty;
    public int UndecryptableCount => _preservedUndecryptable.Count;

    public string Protect(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        if (_preservedUndecryptable.ContainsKey(value)) return value;

        var key = GetOrCreateMasterKey();
        var plaintext = Encoding.UTF8.GetBytes(value);
        try
        {
            var nonce = RandomNumberGenerator.GetBytes(12);
            var tag = new byte[16];
            var ciphertext = new byte[plaintext.Length];
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(nonce, plaintext, ciphertext, tag);

            var payload = new byte[12 + 16 + ciphertext.Length];
            nonce.CopyTo(payload, 0);
            tag.CopyTo(payload, 12);
            ciphertext.CopyTo(payload, 28);
            return Prefix + Convert.ToBase64String(payload);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public string Unprotect(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";

        if (value.StartsWith(Base64SecretProtector.Prefix, StringComparison.Ordinal))
        {
            byte[]? legacyBytes = null;
            try
            {
                legacyBytes = Convert.FromBase64String(value[Base64SecretProtector.Prefix.Length..]);
                return Encoding.UTF8.GetString(legacyBytes);
            }
            catch (FormatException ex)
            {
                AppLog.Warn("security", "Preserving undecryptable legacy secret record: " + ex.Message);
                RememberUndecryptable(value);
                return value;
            }
            finally
            {
                if (legacyBytes != null) CryptographicOperations.ZeroMemory(legacyBytes);
            }
        }

        if (!value.StartsWith(Prefix, StringComparison.Ordinal)) return value;

        byte[] payload;
        try
        {
            payload = Convert.FromBase64String(value[Prefix.Length..]);
        }
        catch (FormatException ex)
        {
            AppLog.Warn("security", "Preserving malformed iOS secret record: " + ex.Message);
            RememberUndecryptable(value);
            return value;
        }

        if (payload.Length < 28)
        {
            CryptographicOperations.ZeroMemory(payload);
            AppLog.Warn("security", "Preserving truncated iOS secret record.");
            RememberUndecryptable(value);
            return value;
        }

        var key = TryGetMasterKey();
        if (key == null)
        {
            CryptographicOperations.ZeroMemory(payload);
            AppLog.Warn("security", "iOS Keychain master key unavailable; preserving encrypted record.");
            RememberUndecryptable(value);
            return value;
        }

        var plaintext = new byte[payload.Length - 28];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(payload.AsSpan(0, 12), payload.AsSpan(28), payload.AsSpan(12, 16), plaintext);
            return Encoding.UTF8.GetString(plaintext);
        }
        catch (Exception ex)
        {
            AppLog.Warn("security", $"Failed to decrypt iOS secret record ({ex.GetType().Name}); preserving encrypted record.");
            RememberUndecryptable(value);
            return value;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(payload);
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private byte[]? TryGetMasterKey()
    {
        string? existing;
        try
        {
            existing = _keychain.Load(DefaultService, DefaultAccount, _accessGroup);
        }
        catch (Exception ex)
        {
            AppLog.Warn("security", "Failed to read iOS Keychain master key: " + ex.Message);
            return null;
        }

        if (existing == null) return null;

        try
        {
            var bytes = Convert.FromBase64String(existing.Trim());
            if (bytes.Length == 32) return bytes;
            CryptographicOperations.ZeroMemory(bytes);
            AppLog.Warn("security", "Invalid iOS Keychain master key length.");
            return null;
        }
        catch (FormatException ex)
        {
            AppLog.Warn("security", "Invalid iOS Keychain master key format: " + ex.Message);
            return null;
        }
    }

    private byte[] GetOrCreateMasterKey()
    {
        var existing = _keychain.Load(DefaultService, DefaultAccount, _accessGroup);
        if (existing != null)
        {
            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(existing.Trim());
            }
            catch (FormatException ex)
            {
                throw new CryptographicException("Invalid iOS Keychain master key format.", ex);
            }
            if (bytes.Length != 32)
            {
                CryptographicOperations.ZeroMemory(bytes);
                throw new CryptographicException("Invalid iOS Keychain master key length.");
            }
            return bytes;
        }

        var created = RandomNumberGenerator.GetBytes(32);
        try
        {
            _keychain.Save(DefaultService, DefaultAccount, _accessGroup, Convert.ToBase64String(created));
            return created;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(created);
            throw;
        }
    }

    private void RememberUndecryptable(string record)
    {
        if (_preservedUndecryptable.Count >= MaxPreservedUndecryptable)
            _preservedUndecryptable.Clear();
        _preservedUndecryptable[record] = 0;
    }

    private sealed class InMemoryIosKeychain : IIosKeychainBridge
    {
        private readonly Dictionary<string, string> _items = new();
        public void Save(string service, string account, string accessGroup, string value) =>
            _items[$"{accessGroup}:{service}:{account}"] = value;
        public string? Load(string service, string account, string accessGroup) =>
            _items.TryGetValue($"{accessGroup}:{service}:{account}", out var val) ? val : null;
    }
}
