#if WINDOWS
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ai.Tlbx.Ade.Common.Logging;

namespace Ai.Tlbx.Ade.Server.Services.Secrets;

[SupportedOSPlatform("windows")]
public sealed class WindowsSecretStorage : ISecretStorage
{
    private readonly string _secretsPath;
    private readonly DataProtectionScope _scope;
    private readonly Lock _lock = new();
    private Dictionary<string, string>? _cache;

    public bool LoadFailed { get; private set; }
    public string? LoadError { get; private set; }

    public WindowsSecretStorage(string settingsDirectory, bool isServiceMode)
    {
        _secretsPath = Path.Combine(settingsDirectory, "secrets.bin");
        _scope = isServiceMode ? DataProtectionScope.LocalMachine : DataProtectionScope.CurrentUser;
    }

    // Keep the long-lived vault key out of the mutable secrets.bin cache. A concurrent
    // settings writer with an older cache must never be able to discard this key.
    internal byte[] OpenVaultKey(Guid id, bool create)
    {
        var directory = Path.Combine(Path.GetDirectoryName(_secretsPath)!, "vault-keys");
        var path = Path.Combine(directory, $"{id:N}.dpapi");
        var entropy = id.ToByteArray();
        if (create)
        {
            // In service mode DPAPI uses machine scope. Restrict key access to the
            // service identity and administrators even if settings are broadly readable.
            FileRecoveryStorage.EnsurePrivate(directory);
            var key = RandomNumberGenerator.GetBytes(32);
            try
            {
                var blob = ProtectedData.Protect(key, entropy, _scope);
                using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                output.Write(blob);
                output.Flush(flushToDisk: true);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
            }
        }

        var result = ProtectedData.Unprotect(File.ReadAllBytes(path), entropy, _scope);
        if (result.Length != 32) throw new CryptographicException("Invalid vault key.");
        return result;
    }

    public string? GetSecret(string key)
    {
        lock (_lock)
        {
            EnsureLoaded();
            if (_cache!.TryGetValue(key, out var encryptedBase64))
            {
                try
                {
                    var encrypted = Convert.FromBase64String(encryptedBase64);
                    var decrypted = ProtectedData.Unprotect(encrypted, null, _scope);
                    return Encoding.UTF8.GetString(decrypted);
                }
                catch (CryptographicException ex)
                {
                    Log.Error(() => $"Failed to decrypt secret '{key}': {ex.Message}");
                    return null;
                }
            }
            return null;
        }
    }

    public void SetSecret(string key, string value)
    {
        lock (_lock)
        {
            EnsureLoaded();
            var plainBytes = Encoding.UTF8.GetBytes(value);
            var encrypted = ProtectedData.Protect(plainBytes, null, _scope);
            _cache![key] = Convert.ToBase64String(encrypted);
            SaveToFile();
        }
    }

    public void DeleteSecret(string key)
    {
        lock (_lock)
        {
            EnsureLoaded();
            if (_cache!.Remove(key))
            {
                SaveToFile();
            }
        }
    }

    private void EnsureLoaded()
    {
        if (_cache is not null)
        {
            return;
        }

        _cache = new Dictionary<string, string>(StringComparer.Ordinal);

        if (!File.Exists(_secretsPath))
        {
            return;
        }

        try
        {
            // Use FileStream with sharing to allow concurrent access
            using var stream = new FileStream(_secretsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            var json = reader.ReadToEnd();
            var data = JsonSerializer.Deserialize(json, SecretsJsonContext.Default.DictionaryStringString);
            if (data is not null)
            {
                _cache = data;
            }
        }
        catch (Exception ex)
        {
            LoadFailed = true;
            LoadError = $"Failed to load secrets file '{_secretsPath}': {ex.Message}";
            Log.Error(() => LoadError);
        }
    }

    private void SaveToFile()
    {
        try
        {
            var dir = Path.GetDirectoryName(_secretsPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var json = JsonSerializer.Serialize(_cache, SecretsJsonContext.Default.DictionaryStringString);

            // Use FileStream with sharing to allow concurrent access
            using var stream = new FileStream(_secretsPath, FileMode.Create, FileAccess.Write, FileShare.Read);
            using var writer = new StreamWriter(stream);
            writer.Write(json);
        }
        catch (Exception ex)
        {
            Log.Error(() => $"Failed to save secrets file: {ex.Message}");
            throw;
        }
    }
}
#endif
