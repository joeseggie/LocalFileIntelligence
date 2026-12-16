using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace LocalFileIntelligence.Infrastructure.Ipc;

internal readonly record struct PipeCreateArguments(uint OpenMode, uint PipeMode, uint Instances)
{
    private const uint Duplex = 0x00000003, Overlapped = 0x40000000, FirstInstance = 0x00080000;
    private const uint BytePipe = 0, RejectRemoteClients = 0x00000008;

    internal static PipeCreateArguments For(uint instances, bool first) =>
        new(Duplex | Overlapped | (first ? FirstInstance : 0), BytePipe | RejectRemoteClients, instances);
}

[SupportedOSPlatform("windows")]
internal static class WindowsPipeHandles
{
    internal const int AccessDenied = 5, BrokenPipe = 109, NoData = 232, NotConnected = 233;
    private const int SystemRights = (int)(PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize);
    private const int OwnerRights = SystemRights | (int)PipeAccessRights.CreateNewInstance;
    private const uint BufferBytes = 4096;

    internal static byte[] SecurityDescriptor(string ownerSid)
    {
        RawSecurityDescriptor descriptor = new($"O:{ownerSid}D:P(A;;0x{OwnerRights:X};;;{ownerSid})(A;;0x{SystemRights:X};;;SY)");
        byte[] bytes = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes, 0);
        return bytes;
    }

    internal static bool HasExpectedSecurity(NamedPipeClientStream pipe, SecurityIdentifier owner)
    {
        RawSecurityDescriptor descriptor = new(pipe.GetAccessControl().GetSecurityDescriptorBinaryForm(), 0);
        const ControlFlags required = ControlFlags.DiscretionaryAclPresent | ControlFlags.DiscretionaryAclProtected;
        if (descriptor.Owner != owner || (descriptor.ControlFlags & required) != required
            || descriptor.DiscretionaryAcl is not { Count: 2 } acl)
        {
            return false;
        }

        SecurityIdentifier system = new(WellKnownSidType.LocalSystemSid, null);
        return Matches(acl[0], owner, OwnerRights) && Matches(acl[1], system, SystemRights)
            || Matches(acl[0], system, SystemRights) && Matches(acl[1], owner, OwnerRights);

        static bool Matches(GenericAce ace, SecurityIdentifier sid, int mask) =>
            ace is CommonAce { AceFlags: AceFlags.None, AceQualifier: AceQualifier.AccessAllowed, IsCallback: false } rule
            && rule.SecurityIdentifier == sid && rule.AccessMask == mask;
    }

    internal static unsafe NamedPipeServerStream Create(string name, PipeCreateArguments arguments, byte[] descriptor)
    {
        fixed (byte* security = descriptor)
        {
            SecurityAttributes attributes = new()
            {
                Length = sizeof(SecurityAttributes),
                Descriptor = security,
                InheritHandle = 0,
            };
            SafePipeHandle handle = CreateNamedPipeW(name, arguments.OpenMode, arguments.PipeMode, arguments.Instances,
                BufferBytes, BufferBytes, 0, in attributes);
            int error = Marshal.GetLastPInvokeError();
            try
            {
                if (handle.IsInvalid)
                {
                    throw new Win32Exception(error);
                }

                return new(PipeDirection.InOut, isAsync: true, isConnected: false, handle);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }
    }

    internal static void ResetUnaccepted(SafePipeHandle handle)
    {
        if (!DisconnectNamedPipe(handle))
        {
            int error = Marshal.GetLastPInvokeError();
            if (error != NotConnected)
            {
                throw new Win32Exception(error);
            }
        }
    }

    internal static bool IsDisconnected(int? error) => error is BrokenPipe or NoData or NotConnected;

    internal static int? PeekFailure(SafePipeHandle handle) =>
        PeekNamedPipe(handle, 0, 0, 0, 0, 0) ? null : Marshal.GetLastPInvokeError();

    internal static int? ErrorCode(Exception error) => error switch
    {
        Win32Exception native => native.NativeErrorCode,
        IOException or UnauthorizedAccessException when (error.HResult & unchecked((int)0xffff0000u)) == unchecked((int)0x80070000u)
            => error.HResult & 0xffff,
        _ => null,
    };

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct SecurityAttributes
    {
        internal int Length;
        internal byte* Descriptor;
        internal int InheritHandle;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafePipeHandle CreateNamedPipeW(string name, uint openMode, uint pipeMode, uint maxInstances,
        uint outputBufferSize, uint inputBufferSize, uint defaultTimeout, in SecurityAttributes security);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DisconnectNamedPipe(SafePipeHandle pipe);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekNamedPipe(SafePipeHandle pipe, nint buffer, uint bufferSize,
        nint bytesRead, nint bytesAvailable, nint bytesLeftInMessage);
}
