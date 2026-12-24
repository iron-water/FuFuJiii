using System.Globalization;
using System.Text;
using System.Text.Json;
using Android.Content;
using Android.Database.Sqlite;
using Android.Security.Keystore;
using Android.Util;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;
using FuFuJiii.Core.Agent;
using FuFuJiii.Core.Storage;
using FuFuJiii.Core.Wellbeing;

namespace FuFuJiii.Android.Storage;

internal sealed record StoredModelConnection(
    string Endpoint,
    string ModelId,
    ModelProtocolKind Protocol,
    string ProviderLabel,
    bool AppendV1Suffix,
    bool RouteThroughTailscale,
    bool RequiresKey,
    bool Active,
    IReadOnlyList<MinisModelEntry> Models);

internal sealed class AndroidKeyValueStore(ISharedPreferences prefs) : IKeyValueStore
{
    public bool ContainsKey(string key) => prefs.Contains(key);
    public string? GetString(string key, string? defaultValue = null) => prefs.GetString(key, defaultValue);
    public bool GetBool(string key, bool defaultValue = false) => prefs.GetBoolean(key, defaultValue);

    public bool Commit(IReadOnlyDictionary<string, object?> updates, IReadOnlyCollection<string>? removals = null)
    {
        using var editor = prefs.Edit();
        if (editor is null)
            return false;
        if (removals is not null)
        {
            foreach (var key in removals)
                editor.Remove(key);
        }
        foreach (var (key, value) in updates)
        {
            switch (value)
            {
                case null:
                    editor.Remove(key);
                    break;
                case string s:
                    editor.PutString(key, s);
                    break;
                case bool b:
                    editor.PutBoolean(key, b);
                    break;
                case int i:
                    editor.PutInt(key, i);
                    break;
                case long l:
                    editor.PutLong(key, l);
                    break;
                default:
                    editor.PutString(key, value.ToString());
                    break;
            }
        }
        return editor.Commit();
    }
}

/// <summary>
/// Hardware-backed Android Keystore AES-256-GCM secret storage (fufujiii_secrets_v1).
/// Opt-in device-bound persistence; corrupt or key-invalidated ciphertext is discarded cleanly.
/// </summary>
internal sealed class AndroidSecretStore : ISecretStore
{
    private const string PrefsName = "fufujiii_secrets_v1";
    private const string KeyAlias = "fufujiii_agent_secret_aes_gcm_v1";
    private const string EntryApiKey = "agentApiKey";
    private const string EntryConnection = "modelConnection";
    private const string Transformation = "AES/GCM/NoPadding";
    private const int IvLength = 12;
    private const int TagBits = 128;
    private const int MaxSecretLength = 4096;

    private readonly ISharedPreferences _prefs;

    public AndroidSecretStore(Context context)
    {
        _prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private)!;
    }

    public bool HasApiKey() => !string.IsNullOrWhiteSpace(_prefs.GetString(EntryApiKey, null));

    public StoredModelConnection? ReadConnection()
    {
        var encoded = _prefs.GetString(EntryConnection, null);
        if (string.IsNullOrWhiteSpace(encoded))
            return null;
        try
        {
            return JsonSerializer.Deserialize<StoredModelConnection>(encoded);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public void SaveConnection(StoredModelConnection connection, string? keyToRemember)
    {
        var encrypted = keyToRemember is null ? null : EncryptApiKey(keyToRemember);
        using var editor = _prefs.Edit()!;
        editor.PutString(EntryConnection, JsonSerializer.Serialize(connection));
        if (encrypted is null)
            editor.Remove(EntryApiKey);
        else
            editor.PutString(EntryApiKey, encrypted);
        if (!editor.Commit())
            throw new IOException("无法保存模型连接配置。");
    }

    public void DeactivateConnection()
    {
        if (ReadConnection() is not { Active: true } connection)
            return;
        using var editor = _prefs.Edit()!;
        editor.PutString(EntryConnection, JsonSerializer.Serialize(connection with { Active = false }));
        if (!editor.Commit())
            throw new IOException("无法保存离线模式。");
    }

    public string? ReadApiKey()
    {
        var encoded = _prefs.GetString(EntryApiKey, null);
        if (string.IsNullOrWhiteSpace(encoded))
            return null;
        try
        {
            var raw = Base64.Decode(encoded, Base64Flags.NoWrap);
            if (raw is null || raw.Length <= IvLength + 16)
            {
                ForgetApiKey();
                return null;
            }
            var iv = new byte[IvLength];
            var cipherBytes = new byte[raw.Length - IvLength];
            Buffer.BlockCopy(raw, 0, iv, 0, IvLength);
            Buffer.BlockCopy(raw, IvLength, cipherBytes, 0, cipherBytes.Length);

            var key = GetOrCreateSecretKey(createIfMissing: false);
            if (key is null)
            {
                ForgetApiKey();
                return null;
            }

            var cipher = Cipher.GetInstance(Transformation)!;
            cipher.Init(CipherMode.DecryptMode, key, new GCMParameterSpec(TagBits, iv));
            var plain = cipher.DoFinal(cipherBytes);
            if (plain is null || plain.Length == 0)
                return null;
            var text = Encoding.UTF8.GetString(plain).Trim();
            return text.Length == 0 ? null : text;
        }
        catch
        {
            ForgetApiKey();
            return null;
        }
    }

    public void RememberApiKey(string apiKey)
    {
        var encoded = EncryptApiKey(apiKey);
        using var editor = _prefs.Edit()!;
        editor.PutString(EntryApiKey, encoded);
        if (!editor.Commit())
            throw new IOException("写入加密凭据失败。");
    }

    private static string EncryptApiKey(string apiKey)
    {
        var clean = apiKey.Trim();
        if (clean.Length is 0 or > MaxSecretLength || clean.Contains('\r') || clean.Contains('\n'))
            throw new ArgumentException("API Key 格式无效或超长。", nameof(apiKey));

        var key = GetOrCreateSecretKey(createIfMissing: true)
            ?? throw new InvalidOperationException("无法创建 Android Keystore 密钥。");
        var cipher = Cipher.GetInstance(Transformation)!;
        cipher.Init(CipherMode.EncryptMode, key);
        var iv = cipher.GetIV() ?? throw new InvalidOperationException("缺少 GCM IV。");
        var encrypted = cipher.DoFinal(Encoding.UTF8.GetBytes(clean))
            ?? throw new InvalidOperationException("加密失败。");

        var combined = new byte[iv.Length + encrypted.Length];
        Buffer.BlockCopy(iv, 0, combined, 0, iv.Length);
        Buffer.BlockCopy(encrypted, 0, combined, iv.Length, encrypted.Length);
        return Base64.EncodeToString(combined, Base64Flags.NoWrap)!;
    }

    public void ForgetApiKey()
    {
        using var editor = _prefs.Edit();
        editor?.Remove(EntryApiKey);
        editor?.Commit();
    }

    private static ISecretKey? GetOrCreateSecretKey(bool createIfMissing)
    {
        var ks = KeyStore.GetInstance("AndroidKeyStore")!;
        ks.Load(null);
        if (ks.ContainsAlias(KeyAlias))
            return ks.GetKey(KeyAlias, null) as ISecretKey;
        if (!createIfMissing)
            return null;

        var gen = KeyGenerator.GetInstance(KeyProperties.KeyAlgorithmAes, "AndroidKeyStore")!;
        var spec = new KeyGenParameterSpec.Builder(KeyAlias, KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt)
            .SetBlockModes(KeyProperties.BlockModeGcm)
            .SetEncryptionPaddings(KeyProperties.EncryptionPaddingNone)
            .SetKeySize(256)
            .SetRandomizedEncryptionRequired(true)
            .Build();
        gen.Init(spec);
        return gen.GenerateKey();
    }
}

/// <summary>
/// Local SQLite 3 database for Wellbeing audit / restrictions backup support,
/// interoperable with pure-C# DatabaseBackupCoordinator.
/// </summary>
internal sealed class AndroidWellbeingDatabase : SQLiteOpenHelper
{
    public const string DbFileName = "fufujiii_wellbeing.db";
    private const int DbVersion = 1;
    private readonly Context _context;
    // Serializes schema initialization, writes, helper-owned close and the backup file copy.
    private readonly object _gate = new();

    public AndroidWellbeingDatabase(Context context) : base(context, DbFileName, null, DbVersion)
    {
        _context = context;
    }

    public string LivePath => _context.GetDatabasePath(DbFileName)!.AbsolutePath;

    public override void OnCreate(SQLiteDatabase? db)
    {
        if (db is null)
            throw new InvalidOperationException("无法创建本机专注数据库结构。");
        db.ExecSQL("""
            CREATE TABLE IF NOT EXISTS focus_logs (
                id TEXT PRIMARY KEY,
                label TEXT NOT NULL,
                started_at_ms INTEGER NOT NULL,
                ends_at_ms INTEGER NOT NULL,
                status TEXT NOT NULL
            );
            """);
        db.ExecSQL("""
            CREATE TABLE IF NOT EXISTS restriction_audit (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                package_name TEXT NOT NULL,
                daily_minutes INTEGER NOT NULL,
                updated_at_ms INTEGER NOT NULL
            );
            """);
    }

    public override void OnUpgrade(SQLiteDatabase? db, int oldVersion, int newVersion) { }

    public void EnsureInitialized()
    {
        lock (_gate)
            EnsureOpenLocked();
    }

    /// <summary>Opens (and creates) the schema through the helper without disposing its owned connection.</summary>
    private SQLiteDatabase EnsureOpenLocked() =>
        WritableDatabase ?? throw new InvalidOperationException("无法打开本机专注数据库。");

    public void RecordFocusEvent(FocusSession session, string status)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (_gate)
        {
            // SQLiteOpenHelper owns this connection; disposing it would close the helper's cached database.
            var db = EnsureOpenLocked();
            using var values = new ContentValues();
            values.Put("id", session.Id);
            values.Put("label", session.Label);
            values.Put("started_at_ms", session.StartedAtMs);
            values.Put("ends_at_ms", session.EndsAtMs);
            values.Put("status", status);
            var rowId = db.InsertWithOnConflict("focus_logs", null, values, Conflict.Replace);
            if (rowId < 0)
                throw new InvalidOperationException("写入专注记录失败。");
        }
    }

    public string ExportSnapshotBackup()
    {
        lock (_gate)
        {
            EnsureOpenLocked();
            var backupDir = Path.Combine(_context.FilesDir!.AbsolutePath, "backups");
            Directory.CreateDirectory(backupDir);
            var dest = NextBackupPathLocked(backupDir);
            // Close() releases the helper-owned database so SQLite flushes before the snapshot copy.
            Close();
            DatabaseBackupCoordinator.ExportBackup(LivePath, dest);
            DatabaseBackupCoordinator.ValidateSqliteFile(dest);
            return dest;
        }
    }

    private static string NextBackupPathLocked(string backupDir)
    {
        // Include milliseconds and never overwrite an earlier backup made within the same second.
        var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
        var path = Path.Combine(backupDir, $"fufujiii-wellbeing-{stamp}.db");
        for (var suffix = 2; File.Exists(path); suffix++)
            path = Path.Combine(backupDir, $"fufujiii-wellbeing-{stamp}-{suffix}.db");
        return path;
    }
}
