using CryptographicOperations = System.Security.Cryptography.CryptographicOperations;
using System.Text.Json;
using Android.Content;
using Android.Security.Keystore;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;
using FuFuJiii.Core.Remote;

namespace FuFuJiii.Android.Remote;

/// <summary>Each host has an independent authenticated record. Only its public id is used as a preference key.</summary>
internal sealed class RemoteCredentialStore(Context context) : IRemoteCredentialStore
{
    private const string Alias = "fufujiii_remote_relay_aes_gcm_v1";
    private const string Transformation = "AES/GCM/NoPadding";
    private const int IvBytes = 12;
    private const int TagBits = 128;
    private readonly ISharedPreferences _prefs = context.GetSharedPreferences("remote-relay-v1", FileCreationMode.Private)!;

    internal sealed record Entry(string Label, RelayCredentials Credentials)
    {
        public override string ToString() => nameof(Entry);
    }

    // A bad entry stays available for explicit removal or re-pairing. Never regenerate a key on read.
    public IEnumerable<(string HostId, string? Label, RelayCredentials? Credentials)> ReadAll()
    {
        foreach (var hostId in _prefs.All!.Keys)
        {
            Entry? value;
            try { value = Read(hostId); }
            catch (Exception)
            {
                global::Android.Util.Log.Warn("MobileRelay", "Unable to read a saved pairing");
                value = null;
            }
            yield return (hostId, value?.Label, value?.Credentials);
        }
    }

    private Entry? Read(string hostId)
    {
        var bytes = Convert.FromBase64String(_prefs.GetString(hostId, null) ?? "");
        if (bytes.Length <= IvBytes + TagBits / 8) return null;
        using var key = GetKey(create: false);
        if (key is null) return null;
        using var cipher = Cipher.GetInstance(Transformation)!;
        using var parameters = new GCMParameterSpec(TagBits, bytes[..IvBytes]);
        cipher.Init(CipherMode.DecryptMode, key, parameters);
        var clear = cipher.DoFinal(bytes[IvBytes..]);
        if (clear is null) return null;
        try
        {
            var entry = JsonSerializer.Deserialize<Entry>(clear);
            return entry?.Credentials is { } credentials && credentials.HostId == hostId &&
                !string.IsNullOrWhiteSpace(credentials.Token) && !string.IsNullOrWhiteSpace(credentials.DeviceId) &&
                !string.IsNullOrWhiteSpace(credentials.Endpoint) && credentials.Scopes is not null ? entry : null;
        }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    public void Save(string label, RelayCredentials credentials)
    {
        using var key = GetKey(create: true) ?? throw new InvalidOperationException("无法初始化远程配对密钥。");
        using var cipher = Cipher.GetInstance(Transformation)!;
        cipher.Init(CipherMode.EncryptMode, key);
        var iv = cipher.GetIV();
        if (iv?.Length != IvBytes) throw new InvalidOperationException("远程配对加密初始化失败。");
        var clear = JsonSerializer.SerializeToUtf8Bytes(new Entry(label, credentials));
        try
        {
            var encrypted = cipher.DoFinal(clear) ?? throw new InvalidOperationException("无法加密远程配对信息。");
            using var edit = _prefs.Edit()!;
            byte[] combined = [.. iv, .. encrypted];
            edit.PutString(credentials.HostId, Convert.ToBase64String(combined));
            if (!edit.Commit()) throw new IOException("无法保存远程配对信息。");
        }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    public void Forget(string hostId)
    {
        using var edit = _prefs.Edit()!;
        edit.Remove(hostId);
        if (!edit.Commit()) throw new IOException("无法移除远程配对信息。");
    }

    // KeyStore.GetKey returns an IKey wrapper on a cold process. Cipher accepts that wrapper directly.
    private static IKey? GetKey(bool create)
    {
        using var store = KeyStore.GetInstance("AndroidKeyStore")!;
        store.Load(null);
        if (store.ContainsAlias(Alias)) return store.GetKey(Alias, null);
        if (!create) return null;
        using var generator = KeyGenerator.GetInstance(KeyProperties.KeyAlgorithmAes, "AndroidKeyStore")!;
        using var spec = new KeyGenParameterSpec.Builder(Alias, KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt)
            .SetBlockModes(KeyProperties.BlockModeGcm)
            .SetEncryptionPaddings(KeyProperties.EncryptionPaddingNone)
            .SetKeySize(256)
            .SetRandomizedEncryptionRequired(true)
            .Build();
        generator.Init(spec);
        return generator.GenerateKey();
    }
}
