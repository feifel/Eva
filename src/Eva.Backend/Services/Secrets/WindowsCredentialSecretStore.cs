using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Eva.Backend.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Secrets;

/// <summary>
/// Reads, writes and deletes generic credentials in the Windows Credential Manager (DPAPI-protected, per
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

    private const int CredPersistLocalMachine = 2;
    private const int MaxBlobBytes = 5 * 512; // CRED_MAX_CREDENTIAL_BLOB_SIZE

    public bool CanWrite => true;

    public void Write(string name, string secret)
    {
        var bytes = secret.Length * sizeof(char);
        if (bytes > MaxBlobBytes)
            throw new InvalidOperationException("Secret is too large for Windows Credential Manager.");

        var target = Marshal.StringToHGlobalUni(name);
        var user = Marshal.StringToHGlobalUni("eva");
        var blob = Marshal.StringToHGlobalUni(secret);
        try
        {
            var credential = new Credential
            {
                Type = CredTypeGeneric,
                TargetName = target,
                UserName = user,
                CredentialBlob = blob,
                CredentialBlobSize = bytes,
                Persist = CredPersistLocalMachine,
            };
            if (!CredWrite(ref credential, 0))
                throw new InvalidOperationException(
                    $"Credential Manager write failed (Win32 error {Marshal.GetLastPInvokeError()}).");
        }
        finally
        {
            Marshal.FreeHGlobal(target);
            Marshal.FreeHGlobal(user);
            Marshal.ZeroFreeGlobalAllocUnicode(blob);
        }
    }

    public void Delete(string name)
    {
        if (!CredDelete(name, CredTypeGeneric, 0) && Marshal.GetLastPInvokeError() is var error && error != ErrorNotFound)
            throw new InvalidOperationException($"Credential Manager delete failed (Win32 error {error}).");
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

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", SetLastError = true)]
    private static extern bool CredWrite(ref Credential credential, int flags);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDelete(string targetName, int type, int flags);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr buffer);
}
