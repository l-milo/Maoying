using System;
using System.Runtime.InteropServices;
using System.Text;

namespace PlayerShell
{
    // Windows DPAPI (CurrentUser scope) native wrapper via Crypt32.dll.
    // Zero NuGet/extra DLL dependencies; works on any Windows 10/11 out of the box.
    // Blobs encrypted on machine A under user X can ONLY be decrypted by user X on machine A.
    public static class DpapiUtil
    {
        private const uint CRYPTPROTECT_UI_FORBIDDEN = 0x1;

        [StructLayout(LayoutKind.Sequential)]
        private struct DATA_BLOB
        {
            public int cbData;
            public IntPtr pbData;
        }

        [DllImport("Crypt32.dll", SetLastError = true)]
        private static extern bool CryptProtectData(ref DATA_BLOB pDataIn, IntPtr szDataDescr, IntPtr pOptionalEntropy, IntPtr pvReserved, IntPtr pPromptStruct, uint dwFlags, out DATA_BLOB pDataOut);

        [DllImport("Crypt32.dll", SetLastError = true)]
        private static extern bool CryptUnprotectData(ref DATA_BLOB pDataIn, IntPtr ppszDataDescr, IntPtr pOptionalEntropy, IntPtr pvReserved, IntPtr pPromptStruct, uint dwFlags, out DATA_BLOB pDataOut);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr hMem);

        public static string ProtectString(string plain)
        {
            if (string.IsNullOrEmpty(plain)) return "";
            byte[] raw = Encoding.UTF8.GetBytes(plain);
            IntPtr inPtr = IntPtr.Zero;
            DATA_BLOB outBlob = new DATA_BLOB();
            try
            {
                inPtr = Marshal.AllocHGlobal(raw.Length);
                Marshal.Copy(raw, 0, inPtr, raw.Length);
                var inBlob = new DATA_BLOB { cbData = raw.Length, pbData = inPtr };
                if (!CryptProtectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out outBlob))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                byte[] outBytes = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, outBytes, 0, outBytes.Length);
                return "dpapi1:" + Convert.ToBase64String(outBytes);
            }
            finally
            {
                if (outBlob.pbData != IntPtr.Zero) { try { LocalFree(outBlob.pbData); } catch { } }
                if (inPtr != IntPtr.Zero) Marshal.FreeHGlobal(inPtr);
                Array.Clear(raw, 0, raw.Length);
            }
        }

        public static string UnprotectString(string enc)
        {
            if (string.IsNullOrWhiteSpace(enc) || !enc.StartsWith("dpapi1:", StringComparison.Ordinal)) return "";
            byte[] blobBytes;
            try { blobBytes = Convert.FromBase64String(enc.Substring("dpapi1:".Length).Trim()); }
            catch { return ""; }
            if (blobBytes.Length == 0) return "";

            IntPtr inPtr = IntPtr.Zero;
            DATA_BLOB outBlob = new DATA_BLOB();
            try
            {
                inPtr = Marshal.AllocHGlobal(blobBytes.Length);
                Marshal.Copy(blobBytes, 0, inPtr, blobBytes.Length);
                var inBlob = new DATA_BLOB { cbData = blobBytes.Length, pbData = inPtr };
                if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out outBlob))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                byte[] outBytes = new byte[outBlob.cbData];
                if (outBlob.cbData > 0) Marshal.Copy(outBlob.pbData, outBytes, 0, outBlob.cbData);
                return Encoding.UTF8.GetString(outBytes);
            }
            finally
            {
                if (outBlob.pbData != IntPtr.Zero) { try { LocalFree(outBlob.pbData); } catch { } }
                if (inPtr != IntPtr.Zero) Marshal.FreeHGlobal(inPtr);
                Array.Clear(blobBytes, 0, blobBytes.Length);
            }
        }
    }
}
