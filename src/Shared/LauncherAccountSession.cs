using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LauncherVI.Engine;

namespace LauncherVI;

/// <summary>
/// 落盘的登录状态：令牌可能为空（旧部署只回资料），资料本身也要留着。
/// <para>
/// <see cref="ExpiresAt"/> 是令牌的到期时刻（UTC）。有站点下发的 <c>expiresIn</c> 时按它算，
/// 拿不到就按"登录时刻 + 12 小时"估算（站点 <c>_launcher-auth.js</c> 里
/// <c>LAUNCHER_TOKEN_TTL_MS = 12 * 60 * 60_000</c>）。旧版会话文件没有这一项，
/// 反序列化后是 <c>null</c>，调用方按"未知有效期"处理。
/// </para>
/// </summary>
internal sealed record LauncherStoredSession(string? Token, LauncherAccount Profile, DateTimeOffset? ExpiresAt = null);

/// <summary>
/// 登录状态的本地保存。
/// <para>
/// 以前账号只活在一个静态字段里，关掉启动器就没了；关闭时还会主动 revoke，
/// 所以每次重启（含每次构建后重启）都会退回游客。这里把令牌与账号资料用
/// DPAPI（当前用户）加密后落盘，下次启动直接续用；只有显式「退出登录」才删。
/// </para>
/// <para>
/// 令牌失效或被站点撤掉时只清令牌、**不清资料**：昵称 / 头像 / 徽章留着，
/// 账号页可以说明"需要重新登录"，而不是让用户连自己上次登的是谁都看不到。
/// </para>
/// </summary>
internal static class LauncherAccountSession
{
    private static readonly byte[] Entropy = Encoding.ASCII.GetBytes("LauncherVI.AccountSession.v1");

    private static string FilePath => Path.Combine(LauncherPaths.DataDir, "account-session.bin");

    internal static LauncherStoredSession? Load()
    {
        try
        {
            if (!File.Exists(FilePath))
                return null;
            byte[] prot = File.ReadAllBytes(FilePath);
            if (prot.Length is 0 or > 64 * 1024)
                return null;
            byte[] plain = Unprotect(prot);
            var stored = JsonSerializer.Deserialize<LauncherStoredSession>(plain, LauncherData.Json);
            if (stored?.Profile is null || string.IsNullOrWhiteSpace(stored.Profile.Username))
                return null;
            return stored;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
                                          or CryptographicException or NotSupportedException)
        {
            return null;
        }
    }

    internal static void Save(string? token, LauncherAccount profile, DateTimeOffset? expiresAt = null)
    {
        try
        {
            Directory.CreateDirectory(LauncherPaths.DataDir);
            byte[] plain = JsonSerializer.SerializeToUtf8Bytes(new LauncherStoredSession(token, profile, expiresAt),
                LauncherData.Json);
            byte[] prot = Protect(plain);
            string temporary = FilePath + ".tmp";
            File.WriteAllBytes(temporary, prot);
            File.Move(temporary, FilePath, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException
                                          or NotSupportedException)
        {
            LauncherLog.Write("account", $"登录状态保存失败：{error.Message}");
        }
    }

    internal static void Clear()
    {
        try
        {
            if (File.Exists(FilePath))
                File.Delete(FilePath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            LauncherLog.Write("account", $"登录状态清除失败：{error.Message}");
        }
    }

    // ---------------- DPAPI（当前用户） ----------------

    private const int CryptProtectUiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DataBlob input, string? description, ref DataBlob entropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description, ref DataBlob entropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr handle);

    private static byte[] Protect(byte[] plain) => Transform(plain, protect: true);

    private static byte[] Unprotect(byte[] prot) => Transform(prot, protect: false);

    private static byte[] Transform(byte[] input, bool protect)
    {
        var source = new DataBlob();
        var entropy = new DataBlob();
        IntPtr sourcePtr = IntPtr.Zero;
        IntPtr entropyPtr = IntPtr.Zero;
        IntPtr outputPtr = IntPtr.Zero;
        try
        {
            sourcePtr = Marshal.AllocHGlobal(input.Length);
            Marshal.Copy(input, 0, sourcePtr, input.Length);
            source.Size = input.Length;
            source.Data = sourcePtr;

            entropyPtr = Marshal.AllocHGlobal(Entropy.Length);
            Marshal.Copy(Entropy, 0, entropyPtr, Entropy.Length);
            entropy.Size = Entropy.Length;
            entropy.Data = entropyPtr;

            bool ok = protect
                ? CryptProtectData(ref source, "LauncherVI account session", ref entropy, IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden, out DataBlob output)
                : CryptUnprotectData(ref source, IntPtr.Zero, ref entropy, IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden, out output);
            outputPtr = output.Data;
            if (!ok)
                throw new CryptographicException(Marshal.GetLastWin32Error());

            var result = new byte[output.Size];
            Marshal.Copy(output.Data, result, 0, output.Size);
            return result;
        }
        finally
        {
            if (outputPtr != IntPtr.Zero)
                LocalFree(outputPtr);
            if (sourcePtr != IntPtr.Zero)
                Marshal.FreeHGlobal(sourcePtr);
            if (entropyPtr != IntPtr.Zero)
                Marshal.FreeHGlobal(entropyPtr);
        }
    }
}
