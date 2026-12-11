using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace LocalFileIntelligence.Infrastructure.Identity;

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct TokenLuid(uint LowPart, int HighPart);

internal enum WindowsLogonType : uint
{
    Unspecified = 0,
    Interactive = 2,
    Network,
    Batch,
    Service,
    Proxy,
    Unlock,
    NetworkCleartext,
    NewCredentials,
    RemoteInteractive,
    CachedInteractive,
    CachedRemoteInteractive,
    CachedUnlock,
}

internal sealed record ServiceTokenFacts(
    string UserSid, TokenLuid AuthenticationId, string[] GroupSids, string[] Privileges);

internal sealed record ServiceLogonFacts(WindowsLogonType Type, string? UserSid, string? Name, string? Domain);

internal sealed record LocalAccountDomain(string Sid, string Name);

internal interface IServiceTokenFactsReader
{
    ServiceTokenFacts ReadPrimaryToken(CancellationToken cancellationToken);
    ServiceLogonFacts ReadLogon(TokenLuid authenticationId, CancellationToken cancellationToken);
    LocalAccountDomain ReadAccountDomain(CancellationToken cancellationToken);
    bool IsUnlinkedLocalUser(string name, string expectedSid, CancellationToken cancellationToken);
    string ReadLocalAppData(CancellationToken cancellationToken);
}

[SupportedOSPlatform("windows")]
internal sealed class WindowsServiceTokenFactsReader : IServiceTokenFactsReader
{
    private const uint TokenQuery = 0x0008, TokenDuplicate = 0x0002, TokenImpersonate = 0x0004;
    private const int TokenUser = 1, TokenGroups = 2, TokenPrivileges = 3, TokenStatistics = 10;
    private const int ErrorInsufficientBuffer = 122, ErrorNoSuchPrivilege = 1313, UserNotFound = 2221;
    private const uint PolicyViewLocalInformation = 1;
    private const int PolicyAccountDomainInformation = 5;
    private static readonly Guid LocalAppData = new("f1b32785-6fba-4fcf-9d55-7b8e7f157091");

    public ServiceTokenFacts ReadPrimaryToken(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SafeAccessTokenHandle token = OpenPrimaryToken(TokenQuery);
        string sid = ReadToken(token, TokenUser, buffer => RequiredSid(ReadStruct<SidAndAttributes>(buffer).Sid),
            cancellationToken);
        TokenLuid authenticationId = ReadToken(token, TokenStatistics,
            buffer => ReadStruct<TokenStatisticsPrefix>(buffer).AuthenticationId, cancellationToken);
        string[] groups = ReadToken(token, TokenGroups, ReadAllGroupSids, cancellationToken);
        TokenLuid[] privileges = ReadToken(token, TokenPrivileges, ReadAllPrivilegeLuids, cancellationToken);
        string[] names = new string[privileges.Length];
        for (int i = 0; i < privileges.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TokenLuid luid = privileges[i];
            StringBuilder name = new(128);
            int length = name.Capacity;
            if (!LookupPrivilegeName(null, in luid, name, ref length))
            {
                int error = Marshal.GetLastPInvokeError();
                if (error != ErrorNoSuchPrivilege)
                {
                    throw new Win32Exception(error);
                }

                names[i] = string.Empty;
                continue;
            }

            names[i] = name.ToString();
        }

        return new(sid, authenticationId, groups, names);
    }

    internal static string ReadPrimaryUserSid()
    {
        using SafeAccessTokenHandle token = OpenPrimaryToken(TokenQuery);
        return ReadToken(token, TokenUser, buffer => RequiredSid(ReadStruct<SidAndAttributes>(buffer).Sid),
            CancellationToken.None);
    }

    // The policy needs every entry, including deny-only groups and disabled privileges.
    internal static string[] ReadAllGroupSids(ReadOnlySpan<byte> buffer)
    {
        int offset = Marshal.OffsetOf<GroupArray>(nameof(GroupArray.First)).ToInt32();
        ReadOnlySpan<SidAndAttributes> entries = ReadArray<SidAndAttributes>(buffer, offset);
        string[] sids = new string[entries.Length];
        for (int i = 0; i < entries.Length; i++)
        {
            sids[i] = RequiredSid(entries[i].Sid);
        }

        return sids;
    }

    internal static TokenLuid[] ReadAllPrivilegeLuids(ReadOnlySpan<byte> buffer)
    {
        ReadOnlySpan<PrivilegeAndAttributes> entries = ReadArray<PrivilegeAndAttributes>(buffer, sizeof(uint));
        TokenLuid[] luids = new TokenLuid[entries.Length];
        for (int i = 0; i < entries.Length; i++)
        {
            luids[i] = entries[i].Luid;
        }

        return luids;
    }

    public ServiceLogonFacts ReadLogon(TokenLuid authenticationId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int status = LsaGetLogonSessionData(in authenticationId, out nint buffer);
        try
        {
            CheckLsaStatus(status);
            if (buffer == 0 || Marshal.ReadInt32(buffer) < Marshal.SizeOf<LogonSession>())
            {
                throw new InvalidDataException("Windows did not return verifiable logon session data.");
            }

            LogonSession session = Marshal.PtrToStructure<LogonSession>(buffer);
            if (session.LogonId != authenticationId)
            {
                throw new InvalidDataException("Windows returned an unexpected logon session.");
            }

            return new(session.LogonType, session.Sid == 0 ? null : RequiredSid(session.Sid),
                ReadString(session.UserName), ReadString(session.LogonDomain));
        }
        finally
        {
            if (buffer != 0)
            {
                _ = LsaFreeReturnBuffer(buffer);
            }
        }
    }

    public LocalAccountDomain ReadAccountDomain(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LsaObjectAttributes attributes = new() { Length = Marshal.SizeOf<LsaObjectAttributes>() };
        int status = LsaOpenPolicy(0, in attributes, PolicyViewLocalInformation, out nint policy);
        CheckLsaStatus(status);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            status = LsaQueryInformationPolicy(policy, PolicyAccountDomainInformation, out nint buffer);
            try
            {
                CheckLsaStatus(status);
                PolicyDomain domain = ReadNative<PolicyDomain>(buffer);
                return new(RequiredSid(domain.Sid), ReadString(domain.Name)
                    ?? throw new InvalidDataException("Windows did not return the local account domain."));
            }
            finally
            {
                if (buffer != 0)
                {
                    _ = LsaFreeMemory(buffer);
                }
            }
        }
        finally
        {
            _ = LsaClose(policy);
        }
    }

    public bool IsUnlinkedLocalUser(string name, string expectedSid, CancellationToken cancellationToken)
    {
        // Level 24 only defines its SID for Internet-linked users. Bind the local name with level 23.
        return QueryLocalUser(name, 23, buffer => RequiredSid(ReadNative<UserInfo23>(buffer).Sid) == expectedSid,
                cancellationToken)
            && QueryLocalUser(name, 24, buffer => buffer != 0 && Marshal.ReadInt32(buffer) == 0, cancellationToken);
    }

    public string ReadLocalAppData(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SafeAccessTokenHandle token = OpenPrimaryToken(TokenQuery | TokenDuplicate | TokenImpersonate);
        const uint dontVerify = 0x4000;
        // Resolve the owner's profile explicitly; Storage checks the path without following a redirect.
        int status = SHGetKnownFolderPath(in LocalAppData, dontVerify, token, out nint path);
        try
        {
            if (status != 0)
            {
                throw new IOException("Windows could not resolve the owner's local profile folder.", status);
            }

            cancellationToken.ThrowIfCancellationRequested();
            return Marshal.PtrToStringUni(path)
                ?? throw new IOException("Windows did not return the owner's local profile folder.");
        }
        finally
        {
            Marshal.FreeCoTaskMem(path);
        }
    }

    private static bool QueryLocalUser(
        string name, uint level, Func<nint, bool> read, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int status = NetUserGetInfo(null, name, level, out nint buffer);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return status switch
            {
                0 => read(buffer),
                UserNotFound => false,
                _ => throw new Win32Exception(status),
            };
        }
        finally
        {
            if (buffer != 0)
            {
                _ = NetApiBufferFree(buffer);
            }
        }
    }

    private static SafeAccessTokenHandle OpenPrimaryToken(uint access)
    {
        if (OpenProcessToken(GetCurrentProcess(), access, out SafeAccessTokenHandle token))
        {
            return token;
        }

        int error = Marshal.GetLastPInvokeError();
        token.Dispose();
        throw new Win32Exception(error);
    }

    private delegate T TokenReader<T>(ReadOnlySpan<byte> buffer);

    private static unsafe T ReadToken<T>(
        SafeAccessTokenHandle token, int kind, TokenReader<T> read, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (GetTokenInformation(token, kind, null, 0, out int size))
        {
            throw new InvalidDataException("Windows returned unexpected token information.");
        }

        int error = Marshal.GetLastPInvokeError();
        if (error != ErrorInsufficientBuffer)
        {
            throw new Win32Exception(error);
        }

        if (size is <= 0 or > 1024 * 1024)
        {
            throw new InvalidDataException("Windows returned an unsupported token information size.");
        }

        byte[] buffer = new byte[size];
        fixed (byte* pointer = buffer)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!GetTokenInformation(token, kind, pointer, size, out int received))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }

            if (received <= 0 || received > size)
            {
                throw new InvalidDataException("Windows returned malformed token information.");
            }

            return read(buffer.AsSpan(0, received));
        }
    }

    private static T ReadStruct<T>(ReadOnlySpan<byte> buffer) where T : unmanaged =>
        MemoryMarshal.TryRead(buffer, out T value) ? value
            : throw new InvalidDataException("Windows returned truncated token information.");

    private static ReadOnlySpan<T> ReadArray<T>(ReadOnlySpan<byte> buffer, int offset) where T : unmanaged
    {
        uint count = ReadStruct<uint>(buffer);
        if (count == 0)
        {
            return [];
        }

        if (offset > buffer.Length)
        {
            throw new InvalidDataException("Windows returned truncated token information.");
        }

        ReadOnlySpan<T> entries = MemoryMarshal.Cast<byte, T>(buffer[offset..]);
        return count <= entries.Length ? entries[..(int)count]
            : throw new InvalidDataException("Windows returned truncated token information.");
    }

    private static T ReadNative<T>(nint address) where T : struct =>
        address != 0 ? Marshal.PtrToStructure<T>(address)
            : throw new InvalidDataException("Windows did not return account information.");

    private static string RequiredSid(nint sid) =>
        sid != 0 ? new SecurityIdentifier(sid).Value
            : throw new InvalidDataException("Windows did not return a required account SID.");

    private static string? ReadString(LsaString value)
    {
        if (value.Length == 0)
        {
            return null;
        }

        return value.Buffer != 0 && value.Length % sizeof(char) == 0 && value.Length <= value.MaximumLength
            ? Marshal.PtrToStringUni(value.Buffer, value.Length / sizeof(char))
            : throw new InvalidDataException("Windows returned invalid account text.");
    }

    private static void CheckLsaStatus(int status)
    {
        if (status != 0)
        {
            throw new Win32Exception(LsaNtStatusToWinError(status));
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SidAndAttributes { public nint Sid; public uint Attributes; }

    [StructLayout(LayoutKind.Sequential)]
    private struct GroupArray { public uint Count; public SidAndAttributes First; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PrivilegeAndAttributes { public TokenLuid Luid; public uint Attributes; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenStatisticsPrefix { public TokenLuid TokenId, AuthenticationId; }

    [StructLayout(LayoutKind.Sequential)]
    private struct LsaString { public ushort Length, MaximumLength; public nint Buffer; }

    [StructLayout(LayoutKind.Sequential)]
    private struct LogonSession
    {
        public uint Size;
        public TokenLuid LogonId;
        public LsaString UserName, LogonDomain, AuthenticationPackage;
        public WindowsLogonType LogonType;
        public uint Session;
        public nint Sid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LsaObjectAttributes
    {
        public int Length;
        public nint RootDirectory, ObjectName;
        public uint Attributes;
        public nint SecurityDescriptor, SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PolicyDomain { public LsaString Name; public nint Sid; }

    [StructLayout(LayoutKind.Sequential)]
    private struct UserInfo23 { public nint Name, FullName, Comment; public uint Flags; public nint Sid; }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint GetCurrentProcess();

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(nint process, uint access, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool GetTokenInformation(
        SafeAccessTokenHandle token, int kind, byte* buffer, int size, out int received);

    [DllImport("advapi32.dll", EntryPoint = "LookupPrivilegeNameW", CharSet = CharSet.Unicode, ExactSpelling = true,
        SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupPrivilegeName(string? system, in TokenLuid luid, [Out] StringBuilder name, ref int length);

    [DllImport("secur32.dll", ExactSpelling = true)]
    private static extern int LsaGetLogonSessionData(in TokenLuid logonId, out nint buffer);

    [DllImport("secur32.dll", ExactSpelling = true)]
    private static extern int LsaFreeReturnBuffer(nint buffer);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern int LsaOpenPolicy(nint system, in LsaObjectAttributes attributes, uint access, out nint policy);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern int LsaQueryInformationPolicy(nint policy, int kind, out nint information);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern int LsaNtStatusToWinError(int status);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern int LsaFreeMemory(nint address);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern int LsaClose(nint policy);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int NetUserGetInfo(string? server, string user, uint level, out nint buffer);

    [DllImport("netapi32.dll", ExactSpelling = true)]
    private static extern int NetApiBufferFree(nint buffer);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(in Guid id, uint flags, SafeAccessTokenHandle token, out nint path);
}
