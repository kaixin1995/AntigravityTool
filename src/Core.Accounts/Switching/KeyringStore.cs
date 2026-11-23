using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Core.Accounts.Models;
using Core.Common.Logging;

namespace Core.Accounts.Switching;

/// <summary>
/// Windows 凭据管理器（对齐 AM integration.rs 的 Win32 CredWriteW 直调）：
/// target = "gemini:antigravity"，user = "antigravity"，payload 为特定 JSON。
/// </summary>
public static class KeyringStore
{
    private const string TargetName = "gemini:antigravity";
    private const string UserName = "antigravity";
    private const uint CredTypeGeneric = 1;
    private const uint CredPersistLocalMachine = 2;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CREDENTIALW
    {
        public uint Flags;
        public uint Type;
        public IntPtr TargetName;
        public IntPtr Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public IntPtr TargetAlias;
        public IntPtr UserName;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CredWriteW")]
    private static extern bool CredWriteW(ref CREDENTIALW credential, uint flags);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CredReadW")]
    private static extern bool CredReadW(string targetName, uint type, uint flags,
        out IntPtr credentialPtr);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CredDeleteW")]
    private static extern bool CredDeleteW(string targetName, uint type, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredFree")]
    private static extern void CredFree(IntPtr cred);

    private class KeyringTokenDetails
    {
        [JsonPropertyName("access_token")] public string AccessToken { get; set; } = "";
        [JsonPropertyName("token_type")] public string TokenType { get; set; } = "Bearer";
        [JsonPropertyName("refresh_token")] public string RefreshToken { get; set; } = "";
        [JsonPropertyName("expiry")] public string Expiry { get; set; } = "";
        [JsonPropertyName("expires_in")] public long? ExpiresIn { get; set; }
    }

    private class KeyringPayload
    {
        [JsonPropertyName("token")] public KeyringTokenDetails Token { get; set; } = new();
        [JsonPropertyName("auth_method")] public string AuthMethod { get; set; } = "consumer";
        [JsonPropertyName("id_token_email")] public string? IdTokenEmail { get; set; }
        [JsonPropertyName("id_token")] public string? IdToken { get; set; }
    }

    /// <summary>构建与 AM 完全一致的 payload JSON。</summary>
    public static string BuildPayload(TokenData token)
    {
        // 过期时间戳统一为秒并格式化为 RFC3339 带微秒
        long expirySecs = token.ExpiryTimestamp > 10_000_000_000
            ? token.ExpiryTimestamp / 1000
            : token.ExpiryTimestamp;
        if (expirySecs <= 0) expirySecs = Account.NowSec() + 3599;
        var expiry = DateTimeOffset.FromUnixTimeSeconds(expirySecs).ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'");

        var payload = new KeyringPayload
        {
            Token = new KeyringTokenDetails
            {
                AccessToken = token.AccessToken,
                TokenType = "Bearer",
                RefreshToken = token.RefreshToken,
                Expiry = expiry,
                ExpiresIn = 3599,
            },
            AuthMethod = "consumer",
            IdTokenEmail = token.Email,
            IdToken = token.IdToken,
        };
        return JsonSerializer.Serialize(payload);
    }

    /// <summary>写入凭据（返回 false 表示 Win32 调用失败）。</summary>
    public static bool Write(TokenData token)
    {
        string secret = BuildPayload(token);
        IntPtr targetPtr = IntPtr.Zero, userPtr = IntPtr.Zero, blobPtr = IntPtr.Zero;
        try
        {
            targetPtr = Marshal.StringToHGlobalUni(TargetName);
            userPtr = Marshal.StringToHGlobalUni(UserName);
            byte[] blob = Encoding.UTF8.GetBytes(secret);
            blobPtr = Marshal.AllocHGlobal(blob.Length);
            Marshal.Copy(blob, 0, blobPtr, blob.Length);

            var cred = new CREDENTIALW
            {
                Flags = 0,
                Type = CredTypeGeneric,
                TargetName = targetPtr,
                Comment = IntPtr.Zero,
                CredentialBlobSize = (uint)blob.Length,
                CredentialBlob = blobPtr,
                Persist = CredPersistLocalMachine,
                AttributeCount = 0,
                Attributes = IntPtr.Zero,
                TargetAlias = IntPtr.Zero,
                UserName = userPtr,
            };
            return CredWriteW(ref cred, 0);
        }
        finally
        {
            if (targetPtr != IntPtr.Zero) Marshal.FreeHGlobal(targetPtr);
            if (userPtr != IntPtr.Zero) Marshal.FreeHGlobal(userPtr);
            if (blobPtr != IntPtr.Zero) Marshal.FreeHGlobal(blobPtr);
        }
    }

    /// <summary>读取凭据 payload JSON（用于客户端状态探测）。</summary>
    public static string? Read()
    {
        if (!CredReadW(TargetName, CredTypeGeneric, 0, out var credPtr))
            return null;
        try
        {
            var cred = Marshal.PtrToStructure<CREDENTIALW>(credPtr);
            if (cred.CredentialBlobSize == 0 || cred.CredentialBlob == IntPtr.Zero) return null;
            var bytes = new byte[cred.CredentialBlobSize];
            Marshal.Copy(cred.CredentialBlob, bytes, 0, bytes.Length);
            return Encoding.UTF8.GetString(bytes);
        }
        finally
        {
            CredFree(credPtr);
        }
    }

    /// <summary>删除凭据。</summary>
    public static void Delete()
    {
        try { CredDeleteW(TargetName, CredTypeGeneric, 0); } catch { /* ignore */ }
    }

    /// <summary>从凭据中提取 refresh_token（探测匹配用）。</summary>
    public static string? ReadRefreshToken()
    {
        var json = Read();
        if (json is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("token", out var token)
                && token.TryGetProperty("refresh_token", out var rt))
                return rt.GetString();
        }
        catch { /* ignore */ }
        return null;
    }
}
