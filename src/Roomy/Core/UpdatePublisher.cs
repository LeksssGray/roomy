using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;

namespace Roomy.Core;

internal static class UpdatePublisher
{
    static readonly Guid AuthenticodePolicy = new("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");

    // Keep the trust provider open until its verified leaf certificate has been copied.
    public static X509Certificate2? Verify(string path)
    {
        var file = new TrustFile
        {
            Size = (uint)Marshal.SizeOf<TrustFile>(),
            Path = path,
        };
        var filePointer = Marshal.AllocHGlobal(Marshal.SizeOf<TrustFile>());
        Marshal.StructureToPtr(file, filePointer, false);
        var data = new TrustData
        {
            Size = (uint)Marshal.SizeOf<TrustData>(),
            Ui = 2,                      // WTD_UI_NONE
            Revocation = 1,              // WTD_REVOKE_WHOLECHAIN
            Subject = 1,                 // WTD_CHOICE_FILE
            File = filePointer,
            Action = 1,                  // WTD_STATEACTION_VERIFY
            Flags = 0x80,                // WTD_REVOCATION_CHECK_CHAIN_EXCLUDE_ROOT
        };
        var policy = AuthenticodePolicy;
        try
        {
            if (WinVerifyTrust(new IntPtr(-1), ref policy, ref data) != 0) return null;
            var provider = WTHelperProvDataFromStateData(data.State);
            if (provider == IntPtr.Zero) return null;
            var signer = WTHelperGetProvSignerFromChain(provider, 0, false, 0);
            if (signer == IntPtr.Zero) return null;
            var cert = WTHelperGetProvCertFromChain(signer, 0);
            if (cert == IntPtr.Zero) return null;
            var context = Marshal.PtrToStructure<ProviderCertificate>(cert).Context;
            if (context == IntPtr.Zero) return null;
            var leaf = Marshal.PtrToStructure<CertificateContext>(context);
            if (leaf.Length is <= 0 or > 1024 * 1024 || leaf.Encoded == IntPtr.Zero) return null;
            var encoded = new byte[leaf.Length];
            Marshal.Copy(leaf.Encoded, encoded, 0, encoded.Length);
            return X509CertificateLoader.LoadCertificate(encoded);
        }
        finally
        {
            if (data.State != IntPtr.Zero)
            {
                data.Action = 2;         // WTD_STATEACTION_CLOSE
                WinVerifyTrust(new IntPtr(-1), ref policy, ref data);
            }
            Marshal.DestroyStructure<TrustFile>(filePointer);
            Marshal.FreeHGlobal(filePointer);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct TrustFile
    {
        public uint Size;
        [MarshalAs(UnmanagedType.LPWStr)] public string Path;
        public IntPtr Handle, KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct TrustData
    {
        public uint Size;
        public IntPtr PolicyData, SipData;
        public uint Ui, Revocation, Subject;
        public IntPtr File;
        public uint Action;
        public IntPtr State, Url;
        public uint Flags, UiContext;
        public IntPtr SignatureSettings;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ProviderCertificate
    {
        public uint Size;
        public IntPtr Context;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct CertificateContext
    {
        public uint Encoding;
        public IntPtr Encoded;
        public int Length;
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    static extern int WinVerifyTrust(IntPtr hwnd, ref Guid policy, ref TrustData data);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    static extern IntPtr WTHelperProvDataFromStateData(IntPtr state);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr provider, uint index, [MarshalAs(UnmanagedType.Bool)] bool counter, uint counterIndex);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    static extern IntPtr WTHelperGetProvCertFromChain(IntPtr signer, uint index);
}
