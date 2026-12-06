using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace BugManager.Services;

/// <summary>An OAuth2 client registered on FUMBBL: the id is the public half, the secret the private one.</summary>
public sealed record OAuthClientCredentials(string ClientId, string ClientSecret)
{
    /// <summary>Keeps the secret out of logs, debugger tooltips and exception messages.</summary>
    public override string ToString() => $"OAuthClientCredentials {{ ClientId = {ClientId}, ClientSecret = *** }}";
}

/// <summary>Where the OAuth client credentials live between runs.</summary>
public interface ICredentialStore
{
    /// <summary>The saved credentials, or null when there are none (or they can't be read).</summary>
    OAuthClientCredentials? Read();

    /// <exception cref="CredentialStoreException">The store refused the write.</exception>
    void Save(OAuthClientCredentials credentials);

    /// <summary>Forgets the credentials; nothing saved is not an error.</summary>
    void Delete();
}

/// <summary>Credentials kept only for the life of the object: the default when no real store is given, and for tests.</summary>
public sealed class InMemoryCredentialStore : ICredentialStore
{
    private OAuthClientCredentials? _credentials;

    public InMemoryCredentialStore(OAuthClientCredentials? credentials = null)
    {
        _credentials = credentials;
    }

    public OAuthClientCredentials? Read() => _credentials;

    public void Save(OAuthClientCredentials credentials) => _credentials = credentials;

    public void Delete() => _credentials = null;
}

public sealed class CredentialStoreException : Exception
{
    public CredentialStoreException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}

/// <summary>
/// Keeps the credentials in Windows Credential Manager, as one generic credential whose user name
/// is the client id and whose password is the secret. Windows encrypts it with the user's logon
/// (DPAPI), so it is readable only by this Windows account, and it shows under Control Panel ›
/// Credential Manager › Windows Credentials as <see cref="DefaultTarget"/>, where it can also be
/// inspected or removed by hand.
/// </summary>
/// <remarks>
/// Credential Manager rather than <c>PasswordVault</c>: the app runs unpackaged, and the Win32 API
/// works the same either way. Persisted per machine (<c>CRED_PERSIST_LOCAL_MACHINE</c>) so the secret
/// doesn't roam to other PCs with a roaming profile.
/// </remarks>
public sealed class WindowsCredentialStore : ICredentialStore
{
    public const string DefaultTarget = "BugManager:fumbbl.com OAuth client";

    private const int CredTypeGeneric = 1;
    private const int CredPersistLocalMachine = 2;
    private const int ErrorNotFound = 1168;

    private readonly string _target;

    /// <param name="target">Credential name; overridable so tests don't touch the real entry.</param>
    public WindowsCredentialStore(string? target = null)
    {
        _target = target ?? DefaultTarget;
    }

    public OAuthClientCredentials? Read()
    {
        if (!CredRead(_target, CredTypeGeneric, 0, out var handle))
        {
            return null;
        }

        try
        {
            var credential = Marshal.PtrToStructure<NativeCredential>(handle);
            var clientId = credential.UserName ?? string.Empty;
            var secret = credential.CredentialBlobSize > 0 && credential.CredentialBlob != IntPtr.Zero
                ? Marshal.PtrToStringUni(credential.CredentialBlob, credential.CredentialBlobSize / 2)
                : string.Empty;

            return clientId.Length > 0 && secret.Length > 0 ? new OAuthClientCredentials(clientId, secret) : null;
        }
        finally
        {
            CredFree(handle);
        }
    }

    public void Save(OAuthClientCredentials credentials)
    {
        var secret = Encoding.Unicode.GetBytes(credentials.ClientSecret);
        var blob = Marshal.AllocHGlobal(secret.Length);

        try
        {
            Marshal.Copy(secret, 0, blob, secret.Length);
            var credential = new NativeCredential
            {
                Type = CredTypeGeneric,
                TargetName = _target,
                Comment = "OAuth client for the BugManager desktop app",
                CredentialBlobSize = secret.Length,
                CredentialBlob = blob,
                Persist = CredPersistLocalMachine,
                UserName = credentials.ClientId,
            };

            if (!CredWrite(ref credential, 0))
            {
                var error = new Win32Exception(Marshal.GetLastWin32Error());
                throw new CredentialStoreException("Windows Credential Manager didn't save the credentials: " + error.Message, error);
            }
        }
        finally
        {
            // Don't leave the secret lying in unmanaged memory after the copy has been handed over.
            for (var i = 0; i < secret.Length; i++)
            {
                Marshal.WriteByte(blob, i, 0);
            }

            Marshal.FreeHGlobal(blob);
            Array.Clear(secret);
        }
    }

    public void Delete()
    {
        if (!CredDelete(_target, CredTypeGeneric, 0))
        {
            var code = Marshal.GetLastWin32Error();
            if (code != ErrorNotFound)
            {
                var error = new Win32Exception(code);
                throw new CredentialStoreException("Windows Credential Manager didn't remove the credentials: " + error.Message, error);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredential
    {
        public int Flags;
        public int Type;
        public string TargetName;
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public int CredentialBlobSize;
        public IntPtr CredentialBlob;
        public int Persist;
        public int AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string? UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string target, int type, int flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWrite(ref NativeCredential credential, int flags);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDelete(string target, int type, int flags);

    [DllImport("advapi32.dll", SetLastError = false)]
    private static extern void CredFree(IntPtr buffer);
}
