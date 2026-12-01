using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace LocalFileIntelligence.IntegrationTests;

/// <summary>
/// Makes files created by this test process owned by the current user SID, as they are for the
/// standard service account required by ADR-016. Elevated hosts (such as CI runners) otherwise
/// assign BUILTIN\Administrators, which installed storage correctly rejects. This runs before any
/// test so concurrently created fixtures never observe two different default owners.
/// </summary>
internal static class TestProcessOwner
{
    private const uint TokenQuery = 0x0008, TokenAdjustDefault = 0x0080;
    private const int TokenOwnerClass = 4;

    [ModuleInitializer]
    internal static void UseUserAsDefaultOwner()
    {
        if (OperatingSystem.IsWindows())
        {
            SetDefaultOwnerToUser();
        }
    }

    [SupportedOSPlatform("windows")]
    private static void SetDefaultOwnerToUser()
    {
        SecurityIdentifier user;
        using (WindowsIdentity current = WindowsIdentity.GetCurrent())
        {
            user = current.User ?? throw new InvalidOperationException("The test process has no user SID.");
            if (user == current.Owner)
            {
                return;
            }
        }

        byte[] sid = new byte[user.BinaryLength];
        user.GetBinaryForm(sid, 0);
        GCHandle pinned = GCHandle.Alloc(sid, GCHandleType.Pinned);
        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), TokenQuery | TokenAdjustDefault, out SafeAccessTokenHandle token))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not open the test process token.");
            }

            using (token)
            {
                TokenOwner owner = new(pinned.AddrOfPinnedObject());
                if (!SetTokenInformation(token, TokenOwnerClass, in owner, Marshal.SizeOf<TokenOwner>()))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not set the test process default owner.");
                }
            }
        }
        finally
        {
            pinned.Free();
        }

        using WindowsIdentity updated = WindowsIdentity.GetCurrent();
        if (user != updated.Owner)
        {
            throw new InvalidOperationException("The test process default owner is not the current user.");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct TokenOwner(nint owner)
    {
        public readonly nint Owner = owner;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint GetCurrentProcess();

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(nint process, uint access, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetTokenInformation(SafeAccessTokenHandle token, int kind, in TokenOwner information, int length);
}
