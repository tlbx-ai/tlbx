using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Ai.Tlbx.Ade.Server.Services.Secrets;

public sealed class SecretVault(string settingsDirectory, ISecretStorage storage)
{
    public VaultInfo[] List() => Run(db => db.ReadAll(entry =>
        new VaultInfo(entry.Name, entry.Description, entry.Tags, [.. entry.Fields.Keys], entry.BinaryFields))
        .OrderBy(info => info.Name, StringComparer.Ordinal).ToArray());

    public VaultEntry Get(string name) => Run(db => db.Get(name));

    public void Set(VaultEntry entry, string? originalName)
    {
        Validate(entry);
        Run(db =>
        {
            if (originalName is not null && !db.Exists(originalName)) throw new KeyNotFoundException();
            if (originalName != entry.Name && db.Exists(entry.Name))
            {
                throw new InvalidOperationException("Vault entry already exists.");
            }
            if (originalName is not null && originalName != entry.Name) db.Delete(originalName);
            db.Put(entry);
            return true;
        });
    }

    public void Delete(string name) => Run(db => db.Delete(name));

    public VaultArchive Export() => Run(db => new VaultArchive(1, db.ReadAll(entry => entry)));

    public VaultImportResult Import(VaultArchive archive, string conflict)
    {
        // Never drop import support for ANY released export version. Convert old schemas
        // before validation and retain regression fixtures for every historical format.
        if (archive is not { SchemaVersion: 1, Entries: not null } || conflict is not ("skip" or "overwrite" or "rename"))
        {
            throw new ArgumentException("Unsupported archive or conflict policy.");
        }
        var reserved = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in archive.Entries)
        {
            Validate(entry);
            if (!reserved.Add(entry.Name)) throw new ArgumentException("Duplicate entry in archive.");
        }

        return Run(db =>
        {
            var skipped = 0;
            var renamed = 0;
            foreach (var entry in archive.Entries)
            {
                var name = entry.Name;
                if (conflict != "overwrite" && db.Exists(name))
                {
                    if (conflict == "skip")
                    {
                        skipped++;
                        continue;
                    }
                    var suffix = 2;
                    do
                    {
                        name = FormattableString.Invariant($"{entry.Name} ({suffix++})");
                    } while (reserved.Contains(name) || db.Exists(name));
                    renamed++;
                }
                db.Put(entry with { Name = name });
            }
            return new VaultImportResult(archive.Entries.Length - skipped, skipped, renamed);
        });
    }

    private static void Validate(VaultEntry entry)
    {
        static bool Invalid(string name) => string.IsNullOrWhiteSpace(name) || name.Trim() != name || name.Any(char.IsControl);

        if (entry is null || Invalid(entry.Name) || entry.Description is null ||
            entry.Tags is null || entry.Tags.Any(tag => tag is null) ||
            entry.Fields is not { Count: > 0 } || entry.Fields.Any(pair => Invalid(pair.Key) || pair.Value is null) ||
            entry.BinaryFields is null || entry.BinaryFields.Distinct(StringComparer.Ordinal).Count() != entry.BinaryFields.Length ||
            entry.BinaryFields.Any(field => field is null || !entry.Fields.TryGetValue(field, out var value) || !Base64.IsValid(value)))
        {
            throw new ArgumentException("Invalid vault entry.");
        }
    }

    private T Run<T>(Func<Records, T> operation)
    {
        SqliteNativeLoader.EnsureProvider(settingsDirectory);
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(settingsDirectory, "secrets.db"),
            Pooling = false
        }.ToString());
        connection.Open();
        // An immediate transaction serializes key initialization, name checks and writes
        // across server processes. An exception rolls back the entire operation.
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT count(*) FROM sqlite_schema WHERE type='table'";
        var create = (long)command.ExecuteScalar()! == 0;
        if (create)
        {
            command.CommandText = """
                CREATE TABLE vault (id TEXT PRIMARY KEY, verifier BLOB NOT NULL);
                CREATE TABLE entries (id BLOB PRIMARY KEY, payload BLOB NOT NULL);
                """;
            command.ExecuteNonQuery();
        }

        command.CommandText = "SELECT id FROM vault";
        var id = create ? Guid.NewGuid() : Guid.ParseExact((string)command.ExecuteScalar()!, "N");
        var key = VaultKey.Open(storage, id, create);
        try
        {
            var verifier = SHA256.HashData(key);
            if (create)
            {
                command.CommandText = "INSERT INTO vault (id, verifier) VALUES ($id, $verifier)";
                command.Parameters.AddWithValue("$id", id.ToString("N"));
                command.Parameters.AddWithValue("$verifier", verifier);
                command.ExecuteNonQuery();
            }
            else
            {
                command.CommandText = "SELECT verifier FROM vault";
                if (!CryptographicOperations.FixedTimeEquals(verifier, (byte[])command.ExecuteScalar()!))
                {
                    throw new CryptographicException("Incorrect vault key.");
                }
            }

            using var records = new Records(transaction, key);
            var result = operation(records);
            transaction.Commit();
            return result;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    // Only opaque keyed indexes and authenticated ciphertext ever enter SQLite, including
    // its rollback journal. Bind each payload to its index so rows cannot be swapped.
    private sealed class Records : IDisposable
    {
        private const int NonceLength = 12;
        private const int TagLength = 16;
        private const int HeaderLength = NonceLength + TagLength;
        private readonly SqliteTransaction _transaction;
        private readonly byte[] _indexKey;
        private readonly AesGcm _cipher;

        public Records(SqliteTransaction transaction, byte[] key)
        {
            _transaction = transaction;
            _indexKey = HMACSHA256.HashData(key, "tlbx.vault.index.v1"u8);
            _cipher = new AesGcm(key, TagLength);
        }

        public void Dispose()
        {
            _cipher.Dispose();
            CryptographicOperations.ZeroMemory(_indexKey);
        }

        private SqliteCommand Command(string sql, byte[]? id = null)
        {
            var command = _transaction.Connection!.CreateCommand();
            command.Transaction = _transaction;
            command.CommandText = sql;
            if (id is not null) command.Parameters.AddWithValue("$id", id);
            return command;
        }

        private byte[] Index(string name) => HMACSHA256.HashData(_indexKey, Encoding.UTF8.GetBytes(name));

        public bool Exists(string name)
        {
            using var command = Command("SELECT 1 FROM entries WHERE id=$id", Index(name));
            return command.ExecuteScalar() is not null;
        }

        public VaultEntry Get(string name)
        {
            var id = Index(name);
            using var command = Command("SELECT payload FROM entries WHERE id=$id", id);
            return Decrypt(id, (byte[]?)command.ExecuteScalar() ?? throw new KeyNotFoundException());
        }

        public T[] ReadAll<T>(Func<VaultEntry, T> select)
        {
            using var command = Command("SELECT id, payload FROM entries");
            using var reader = command.ExecuteReader();
            var entries = new List<T>();
            while (reader.Read()) entries.Add(select(Decrypt((byte[])reader[0], (byte[])reader[1])));
            return [.. entries];
        }

        public int Delete(string name)
        {
            using var command = Command("DELETE FROM entries WHERE id=$id", Index(name));
            var changed = command.ExecuteNonQuery();
            return changed == 1 ? changed : throw new KeyNotFoundException();
        }

        public void Put(VaultEntry entry)
        {
            var id = Index(entry.Name);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(entry, VaultJsonContext.Default.VaultEntry);
            try
            {
                var payload = new byte[HeaderLength + bytes.Length];
                var nonce = payload.AsSpan(0, NonceLength);
                RandomNumberGenerator.Fill(nonce);
                _cipher.Encrypt(nonce, bytes, payload.AsSpan(HeaderLength), payload.AsSpan(NonceLength, TagLength), id);
                using var command = Command("INSERT OR REPLACE INTO entries(id, payload) VALUES ($id, $payload)", id);
                command.Parameters.AddWithValue("$payload", payload);
                command.ExecuteNonQuery();
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }

        private VaultEntry Decrypt(byte[] id, byte[] payload)
        {
            if (payload.Length < HeaderLength) throw new CryptographicException("Invalid vault record.");
            var bytes = new byte[payload.Length - HeaderLength];
            try
            {
                _cipher.Decrypt(payload.AsSpan(0, NonceLength), payload.AsSpan(HeaderLength),
                    payload.AsSpan(NonceLength, TagLength), bytes, id);
                return JsonSerializer.Deserialize(bytes, VaultJsonContext.Default.VaultEntry)
                    ?? throw new CryptographicException("Invalid vault record.");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }
    }
}
