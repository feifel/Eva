using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Eva.Backend.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Secrets;

/// <summary>
/// Reads generic credentials from the Windows Credential Manager (DPAPI-protected, per
/// user). Entries are created with <c>cmdkey /generic:&lt;name&gt; /user:eva /pass</c> or
/// the Credential Manager control panel; both store the password as UTF-16.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsCredentialSecretStore : ISecretStore
{
    private const int CredTypeGeneric = 1;
    private const int ErrorNotFound = 1168;

    private readonly ILogger<WindowsCredentialSecretStore> _logger;

    public WindowsCredentialSecretStore(ILogger<WindowsCredentialSecretStore>? logger = null)
    {
        _logger = logger ?? NullLogger<WindowsCredentialSecretStore>.Instance;
    }

    public string? TryRead(string name)
    {
        if (!CredRead(name, CredTypeGeneric, 0, out var pointer))
        {
            var error = Marshal.GetLastPInvokeError();
            if (error != ErrorNotFound)
                _logger.LogWarning("Credential Manager read of '{Name}' failed (Win32 error {Error})", name, error);
            return null;
        }

        try
        {
            var credential = Marshal.PtrToStructure<Credential>(pointer);
            if (credential.CredentialBlob == IntPtr.Zero)
                return null;
            var secret = Marshal.PtrToStringUni(
                credential.CredentialBlob, credential.CredentialBlobSize / sizeof(char)).Trim();
            return secret.Length == 0 ? null : secret;
        }
        finally
        {
            CredFree(pointer);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Credential
    {
        public int Flags;
        public int Type;
        public IntPtr TargetName;
        public IntPtr Comment;
        public long LastWritten;
        public int CredentialBlobSize;
        public IntPtr CredentialBlob;
        public int Persist;
        public int AttributeCount;
        public IntPtr Attributes;
        public IntPtr TargetAlias;
        public IntPtr UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string targetName, int type, int flags, out IntPtr credential);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr buffer);
}
