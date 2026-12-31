using System.Runtime.InteropServices;
using System.Text;

namespace DdcBright;

/// <summary>
/// Encrypts and decrypts user secrets (Tapo password, Home Assistant token)
/// using Windows DPAPI (CurrentUser scope) via crypt32.dll so credentials
/// are not stored in plaintext in settings.json.
/// </summary>
internal static class SecretProtector
{
    private const string Prefix = "dpapi:";
    private const uint CryptProtectUiForbidden = 0x01;
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("DdcBright.RoomLighting.v1");

    internal static bool IsProtected(string? value) =>
        value is not null && value.StartsWith(Prefix, StringComparison.Ordinal);

    internal static string Protect(string? plaintext)
    {
        if (string.IsNullOrEmpty(plaintext))
            return string.Empty;

        if (IsProtected(plaintext))
            return plaintext;

        if (!OperatingSystem.IsWindows())
            return plaintext;

        var inputBytes = Encoding.UTF8.GetBytes(plaintext);
        var protectedBytes = TransformData(inputBytes, protect: true);
        return protectedBytes is null ? string.Empty : Prefix + Convert.ToBase64String(protectedBytes);
    }

    internal static string Unprotect(string? stored)
    {
        if (string.IsNullOrEmpty(stored))
            return string.Empty;

        if (!IsProtected(stored))
            return stored;

        if (!OperatingSystem.IsWindows())
            return string.Empty;

        byte[] encryptedBytes;
        try
        {
            encryptedBytes = Convert.FromBase64String(stored[Prefix.Length..]);
        }
        catch (FormatException)
        {
            return string.Empty;
        }

        var decryptedBytes = TransformData(encryptedBytes, protect: false);
        return decryptedBytes is null ? string.Empty : Encoding.UTF8.GetString(decryptedBytes);
    }

    private static byte[]? TransformData(byte[] input, bool protect)
    {
        var inputBlob = new DataBlob();
        var entropyBlob = new DataBlob();
        var outputBlob = new DataBlob();
        try
        {
            inputBlob = AllocBlob(input);
            entropyBlob = AllocBlob(Entropy);

            var ok = protect
                ? CryptProtectData(
                    ref inputBlob,
                    "DDCBright Room Lighting",
                    ref entropyBlob,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    CryptProtectUiForbidden,
                    out outputBlob)
                : CryptUnprotectData(
                    ref inputBlob,
                    IntPtr.Zero,
                    ref entropyBlob,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    CryptProtectUiForbidden,
                    out outputBlob);

            if (!ok || outputBlob.Data == IntPtr.Zero || outputBlob.Length <= 0)
                return null;

            var result = new byte[outputBlob.Length];
            Marshal.Copy(outputBlob.Data, result, 0, outputBlob.Length);
            return result;
        }
        finally
        {
            FreeInputBlob(ref inputBlob);
            FreeInputBlob(ref entropyBlob);
            if (outputBlob.Data != IntPtr.Zero)
                _ = LocalFree(outputBlob.Data);
        }
    }

    private static DataBlob AllocBlob(byte[] bytes)
    {
        var buffer = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, buffer, bytes.Length);
        return new DataBlob
        {
            Length = bytes.Length,
            Data = buffer,
        };
    }

    private static void FreeInputBlob(ref DataBlob blob)
    {
        if (blob.Data != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(blob.Data);
            blob.Data = IntPtr.Zero;
            blob.Length = 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Length;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob dataIn,
        string? dataDescription,
        ref DataBlob optionalEntropy,
        IntPtr reserved,
        IntPtr promptStruct,
        uint flags,
        out DataBlob dataOut);

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob dataIn,
        IntPtr dataDescription,
        ref DataBlob optionalEntropy,
        IntPtr reserved,
        IntPtr promptStruct,
        uint flags,
        out DataBlob dataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
