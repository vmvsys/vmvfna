using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using FieldNetworkAssistant.Core;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Security;

namespace FieldNetworkAssistant.Windows;

/// <summary>
/// Remembered device credentials in the Windows Credential Manager, which encrypts them for the signed-in user. They
/// can be seen and removed under "Credential Manager - Windows Credentials".
/// </summary>
public sealed class WindowsCredentialStore(IAppLog? log = null) : ICredentialStore
{
    private const uint TypeGeneric = 1;
    private const uint PersistLocalMachine = 2;
    private const int ErrorNotFound = 1168;
    private const int MaxSecretBytes = 512;

    private readonly IAppLog _log = log ?? NullLog.Instance;

    public bool IsAvailable => true;

    public static string TargetName(string key) => $"{BuildInfo.ProductName}:{key}";

    public DeviceCredential? Read(string key)
    {
        if (!CredReadW(TargetName(key), TypeGeneric, 0, out var pointer))
        {
            var error = Marshal.GetLastPInvokeError();
            if (error != ErrorNotFound)
            {
                _log.Warn("A stored credential could not be read", ("error", error));
            }

            return null;
        }

        try
        {
            var native = Marshal.PtrToStructure<Credential>(pointer);
            var secret = new byte[native.CredentialBlobSize];
            if (secret.Length > 0)
            {
                Marshal.Copy(native.CredentialBlob, secret, 0, secret.Length);
            }

            return new DeviceCredential(Marshal.PtrToStringUni(native.UserName) ?? string.Empty, Encoding.Unicode.GetString(secret));
        }
        finally
        {
            CredFree(pointer);
        }
    }

    public bool Save(string key, DeviceCredential credential)
    {
        var secret = Encoding.Unicode.GetBytes(credential.Password);
        if (secret.Length > MaxSecretBytes)
        {
            return false;
        }

        var target = Marshal.StringToHGlobalUni(TargetName(key));
        var user = Marshal.StringToHGlobalUni(credential.UserName);
        var blob = Marshal.AllocHGlobal(Math.Max(1, secret.Length));
        try
        {
            Marshal.Copy(secret, 0, blob, secret.Length);
            var native = new Credential
            {
                Type = TypeGeneric,
                TargetName = target,
                UserName = user,
                CredentialBlob = blob,
                CredentialBlobSize = (uint)secret.Length,
                Persist = PersistLocalMachine,
            };
            if (CredWriteW(in native, 0))
            {
                return true;
            }

            _log.Warn("A credential could not be stored", ("error", Marshal.GetLastPInvokeError()));
            return false;
        }
        finally
        {
            // The plain copy of the password does not stay in memory longer than necessary.
            for (var i = 0; i < secret.Length; i++)
            {
                Marshal.WriteByte(blob, i, 0);
            }

            Array.Clear(secret);
            Marshal.FreeHGlobal(blob);
            Marshal.FreeHGlobal(target);
            Marshal.FreeHGlobal(user);
        }
    }

    public void Delete(string key)
    {
        if (!CredDeleteW(TargetName(key), TypeGeneric, 0) && Marshal.GetLastPInvokeError() is var error and not ErrorNotFound)
        {
            throw new Win32Exception(error);
        }
    }

    /// <summary>CREDENTIALW.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Credential
    {
        public uint Flags;
        public uint Type;
        public IntPtr TargetName;
        public IntPtr Comment;
        public FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public IntPtr TargetAlias;
        public IntPtr UserName;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredReadW(string target, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWriteW(in Credential credential, uint flags);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDeleteW(string target, uint type, uint flags);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr buffer);
}
