using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Video2Subtitle.Core.Settings;

internal static partial class Dpapi
{
    internal static string Protect(string key) => Convert.ToBase64String(Transform(Encoding.UTF8.GetBytes(key), protect: true));

    internal static string Unprotect(string ciphertext)
    {
        byte[] encrypted;
        try { encrypted = Convert.FromBase64String(ciphertext); }
        catch (FormatException) { throw new InvalidOperationException(Messages.InvalidDPAPICiphertextSetTheAPIKeyAgain); }
        byte[] clear = Transform(encrypted, protect: false);
        try { return Encoding.UTF8.GetString(clear); }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    // 使用当前用户范围，禁止系统弹出交互式凭据窗口。
    private static byte[] Transform(byte[] bytes, bool protect)
    {
        const uint forbidUi = 1;
        var pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        Blob output = default;
        try
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException(Messages.DPAPIRequiresWindows);
            var input = new Blob { Size = bytes.Length, Data = pinned.AddrOfPinnedObject() };
            bool ok = protect
                ? CryptProtectData(ref input, 0, 0, 0, 0, forbidUi, out output)
                : CryptUnprotectData(ref input, 0, 0, 0, 0, forbidUi, out output);
            if (!ok) throw new InvalidOperationException(Messages.TheCurrentWindowsAccountCannotAccessTheDPAPI);
            byte[] result = new byte[output.Size];
            Marshal.Copy(output.Data, result, 0, result.Length);
            return result;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            pinned.Free();
            if (output.Data != 0)
            {
                if (!protect) Marshal.Copy(new byte[output.Size], 0, output.Data, output.Size);
                LocalFree(output.Data);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob
    {
        internal int Size;
        internal nint Data;
    }

    [LibraryImport("crypt32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptProtectData(ref Blob input, nint description, nint entropy, nint reserved,
        nint prompt, uint flags, out Blob output);

    [LibraryImport("crypt32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptUnprotectData(ref Blob input, nint description, nint entropy, nint reserved,
        nint prompt, uint flags, out Blob output);

    [LibraryImport("kernel32.dll")]
    private static partial nint LocalFree(nint memory);
}
