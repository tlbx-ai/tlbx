using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace Ai.Tlbx.Ade.Server.Services.Secrets;

internal static class VaultKey
{
    // Each new database gets a unique slot. Never replace an unavailable or unreadable key.
    public static byte[] Open(ISecretStorage storage, Guid id, bool create)
    {
#if WINDOWS
        if (OperatingSystem.IsWindows() && storage is WindowsSecretStorage windows)
        {
            return windows.OpenVaultKey(id, create);
        }
#endif
        if ((OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD())
            && storage is UnixFileSecretStorage)
        {
            return OpenUnixKey(id, create);
        }

        var slot = $"tlbx.vault.{id:N}";
        var value = storage.GetSecret(slot);
        if (storage.LoadFailed || (create && value is not null))
        {
            throw new CryptographicException("Vault key storage unavailable.");
        }

        if (create)
        {
            var key = RandomNumberGenerator.GetBytes(32);
            try
            {
                var encoded = Convert.ToBase64String(key);
                storage.SetSecret(slot, encoded);
                value = storage.GetSecret(slot);
                if (value != encoded || storage.LoadFailed)
                {
                    throw new CryptographicException("Vault key write could not be verified.");
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
            }
        }

        var result = new byte[32];
        if (value is null || !Convert.TryFromBase64String(value, result, out var length) || length != result.Length)
        {
            throw new CryptographicException("Vault key missing or invalid.");
        }
        return result;
    }

    // UnixFileSecretStorage uses settings/secrets.json. Keep vault keys separate from
    // settings backups, even in headless mode. The service account must protect both.
    [UnsupportedOSPlatform("windows")]
    private static byte[] OpenUnixKey(Guid id, bool create)
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify);
        var directory = Path.Combine(string.IsNullOrEmpty(root) ? "/var/lib" : root, "tlbx-vault-keys");
        const UnixFileMode fileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        const UnixFileMode directoryMode = fileMode | UnixFileMode.UserExecute;
        if (create) Directory.CreateDirectory(directory, directoryMode);
        if (new DirectoryInfo(directory).LinkTarget is not null || File.GetUnixFileMode(directory) != directoryMode)
        {
            throw new CryptographicException("Vault key directory must be private.");
        }

        var path = Path.Combine(directory, $"{id:N}.key");
        if (create)
        {
            using var output = new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                UnixCreateMode = fileMode
            });
            Span<byte> key = stackalloc byte[32];
            RandomNumberGenerator.Fill(key);
            try
            {
                output.Write(key);
                output.Flush(flushToDisk: true);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
            }
        }

        using var input = File.OpenRead(path);
        if (new FileInfo(path).LinkTarget is not null || File.GetUnixFileMode(input.SafeFileHandle) != fileMode || input.Length != 32)
        {
            throw new CryptographicException("Vault key must be private and valid.");
        }
        var result = new byte[32];
        input.ReadExactly(result);
        return result;
    }
}
