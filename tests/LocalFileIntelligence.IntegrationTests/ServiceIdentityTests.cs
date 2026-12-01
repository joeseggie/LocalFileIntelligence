using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using LocalFileIntelligence.Infrastructure.Identity;
using LocalFileIntelligence.WindowsService;
using static LocalFileIntelligence.IntegrationTests.SqliteConnectionFactoryTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed class ServiceIdentityTests
{
    [Fact]
    public async Task MatchingStandardServiceLogonMayHoldOrdinaryServicePrivileges()
    {
        ServiceTokenFactsFixture fixture = new();
        await new ServiceIdentityValidator(fixture).ValidateAsync(ServiceTokenFactsFixture.OwnerSid, CancellationToken.None);
    }

    [Theory]
    [InlineData("owner", "HOST_OWNER_MISMATCH")]
    [InlineData("interactive", "HOST_LOGON_UNSUPPORTED")]
    [InlineData("session-sid", "HOST_LOGON_UNSUPPORTED")]
    [InlineData("session-sid-mismatch", "HOST_LOGON_UNSUPPORTED")]
    [InlineData("session-domain-mismatch", "HOST_ACCOUNT_UNSUPPORTED")]
    [InlineData("session-name-empty", "HOST_ACCOUNT_UNSUPPORTED")]
    [InlineData("session-name-whitespace", "HOST_ACCOUNT_UNSUPPORTED")]
    [InlineData("system", "HOST_ACCOUNT_UNSUPPORTED")]
    [InlineData("admin", "HOST_ACCOUNT_UNSUPPORTED")]
    [InlineData("privileged-group", "HOST_ACCOUNT_UNSUPPORTED")]
    [InlineData("backup", "HOST_PRIVILEGE_UNSUPPORTED")]
    [InlineData("unexpected-privilege", "HOST_PRIVILEGE_UNSUPPORTED")]
    [InlineData("domain", "HOST_ACCOUNT_UNSUPPORTED")]
    [InlineData("entra", "HOST_ACCOUNT_UNSUPPORTED")]
    [InlineData("linked", "HOST_ACCOUNT_UNSUPPORTED")]
    [InlineData("native-denied", "HOST_ACCOUNT_UNSUPPORTED")]
    public async Task UnsupportedServiceIdentityIsRejected(string scenario, string code)
    {
        ServiceTokenFactsFixture fixture = new();
        string expected = ServiceTokenFactsFixture.OwnerSid;
        switch (scenario)
        {
            case "owner": expected = ServiceTokenFactsFixture.DomainSid + "-1002"; break;
            case "interactive": fixture.Logon = fixture.Logon with { Type = WindowsLogonType.Interactive }; break;
            case "session-sid": fixture.Logon = fixture.Logon with { UserSid = null }; break;
            case "session-sid-mismatch": fixture.Logon = fixture.Logon with { UserSid = ServiceTokenFactsFixture.DomainSid + "-1002" }; break;
            case "session-domain-mismatch": fixture.Logon = fixture.Logon with { Domain = "OtherSyntheticDomain" }; break;
            case "session-name-empty": fixture.Logon = fixture.Logon with { Name = string.Empty }; break;
            case "session-name-whitespace": fixture.Logon = fixture.Logon with { Name = " " }; break;
            case "system": fixture.Token = fixture.Token with { UserSid = "S-1-5-18" }; break;
            case "admin": fixture.Token = fixture.Token with { GroupSids = ["S-1-5-32-544"] }; break;
            case "privileged-group": fixture.Token = fixture.Token with { GroupSids = ["S-1-5-32-578"] }; break;
            case "backup": fixture.Token = fixture.Token with { Privileges = ["SeBackupPrivilege"] }; break;
            case "unexpected-privilege": fixture.Token = fixture.Token with { Privileges = ["SeSystemtimePrivilege"] }; break;
            case "domain": fixture.Domain = fixture.Domain with { Sid = "S-1-5-21-9-8-7" }; break;
            case "entra": fixture.Token = fixture.Token with { UserSid = "S-1-12-1-1-2-3-4" }; break;
            case "linked": fixture.Unlinked = false; break;
            case "native-denied": fixture.BeforeLocalUser = _ => throw new Win32Exception(5); break;
            default: throw new ArgumentOutOfRangeException(nameof(scenario));
        }

        ServiceIdentityException failure = await Assert.ThrowsAsync<ServiceIdentityException>(
            () => new ServiceIdentityValidator(fixture).ValidateAsync(expected, CancellationToken.None));
        Assert.Equal(code, WorkerCommand.DescribeFailure(failure.Failure).Code);
    }

    [Fact]
    public async Task RetriesOnlyBoundedTransientAccountLookupAndHonorsCancellation()
    {
        int calls = 0;
        ServiceTokenFactsFixture fixture = new() { BeforeLocalUser = _ => { calls++; throw new Win32Exception(1722); } };
        ServiceIdentityValidator validator = new(fixture);
        ServiceIdentityException failure = await Assert.ThrowsAsync<ServiceIdentityException>(
            () => validator.ValidateAsync(ServiceTokenFactsFixture.OwnerSid, CancellationToken.None));
        Assert.Equal(WorkerFailure.IdentityUnavailable, failure.Failure);
        Assert.Equal(2, calls);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => validator.ValidateAsync(ServiceTokenFactsFixture.OwnerSid, new CancellationToken(canceled: true)));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task CallerCancellationDuringIdentityValidationPreservesCallerToken()
    {
        using CancellationTokenSource stop = new();
        ServiceTokenFactsFixture fixture = new() { BeforeLocalUser = _ => stop.Cancel() };

        OperationCanceledException error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new ServiceIdentityValidator(fixture).ValidateAsync(ServiceTokenFactsFixture.OwnerSid, stop.Token));

        Assert.Equal(stop.Token, error.CancellationToken);
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public void ReadsNativeFactsForCurrentProcessAndMachine()
    {
        WindowsServiceTokenFactsReader reader = new();
        ServiceTokenFacts token = reader.ReadPrimaryToken(CancellationToken.None);
        using WindowsIdentity current = WindowsIdentity.GetCurrent();
        Assert.True(current.User?.Value == token.UserSid, "The primary token SID does not match the test process identity.");
        Assert.NotEqual(default, token.AuthenticationId);
        LocalAccountDomain domain = reader.ReadAccountDomain(CancellationToken.None);
        Assert.True(ServiceIdentityValidator.IsCanonicalAccountSid(domain.Sid + "-1000"), "Expected a canonical machine account-domain SID.");
        Assert.False(string.IsNullOrWhiteSpace(domain.Name), "Expected a local account-domain name.");

        if (!current.IsSystem)
        {
            // Windows does not maintain a real logon session for LocalSystem.
            ServiceLogonFacts logon = reader.ReadLogon(token.AuthenticationId, CancellationToken.None);
            Assert.True(Enum.IsDefined(logon.Type));
            string expectedProfile = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolderOption.DoNotVerify);
            Assert.True(string.Equals(expectedProfile, reader.ReadLocalAppData(CancellationToken.None), StringComparison.OrdinalIgnoreCase),
                "The explicit token resolved a different LocalAppData folder.");

            if (token.UserSid.StartsWith(domain.Sid + "-", StringComparison.Ordinal))
            {
                Assert.False(string.IsNullOrWhiteSpace(logon.Name), "Expected the local session to have an account name.");
                _ = reader.IsUnlinkedLocalUser(logon.Name, token.UserSid, CancellationToken.None);
            }
        }
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public void TokenBuffersRetainDenyOnlyGroupsAndDisabledPrivileges()
    {
        const string administrators = "S-1-5-32-544";
        const uint useForDenyOnly = 0x10;
        SecurityIdentifier sid = new(administrators);
        byte[] binarySid = new byte[sid.BinaryLength];
        sid.GetBinaryForm(binarySid, 0);
        nint sidAddress = Marshal.AllocHGlobal(binarySid.Length);
        try
        {
            Marshal.Copy(binarySid, 0, sidAddress, binarySid.Length);
            // TOKEN_GROUPS aligns the first entry to a pointer boundary.
            Span<byte> groups = stackalloc byte[3 * IntPtr.Size];
            groups.Clear();
            BinaryPrimitives.WriteUInt32LittleEndian(groups, 1);
            MemoryMarshal.Write(groups[IntPtr.Size..], in sidAddress);
            BinaryPrimitives.WriteUInt32LittleEndian(groups[(2 * IntPtr.Size)..], useForDenyOnly);
            Assert.Equal(administrators, Assert.Single(WindowsServiceTokenFactsReader.ReadAllGroupSids(groups)));
        }
        finally
        {
            Marshal.FreeHGlobal(sidAddress);
        }

        TokenLuid privilege = new(8, 3);
        Span<byte> privileges = stackalloc byte[4 * sizeof(uint)];
        BinaryPrimitives.WriteUInt32LittleEndian(privileges, 1);
        BinaryPrimitives.WriteUInt32LittleEndian(privileges[sizeof(uint)..], privilege.LowPart);
        BinaryPrimitives.WriteInt32LittleEndian(privileges[(2 * sizeof(uint))..], privilege.HighPart);
        BinaryPrimitives.WriteUInt32LittleEndian(privileges[(3 * sizeof(uint))..], 0);
        Assert.Equal(privilege, Assert.Single(WindowsServiceTokenFactsReader.ReadAllPrivilegeLuids(privileges)));
    }
}

internal sealed class ServiceTokenFactsFixture : IServiceTokenFactsReader
{
    internal const string DomainSid = "S-1-5-21-1-2-3";
    internal const string OwnerSid = DomainSid + "-1001";
    internal ServiceTokenFacts Token { get; set; } = new(OwnerSid, new(1, 0), ["S-1-5-6"],
        ["SeChangeNotifyPrivilege", "SeImpersonatePrivilege", "SeCreateGlobalPrivilege"]);
    internal ServiceLogonFacts Logon { get; set; } = new(WindowsLogonType.Service, OwnerSid, "SyntheticOwner", "Synthetic");
    internal LocalAccountDomain Domain { get; set; } = new(DomainSid, "Synthetic");
    internal bool Unlinked { get; set; } = true;
    internal Action<CancellationToken>? BeforeLocalUser { get; set; }
    internal string? LocalAppData { get; set; }

    public ServiceTokenFacts ReadPrimaryToken(CancellationToken cancellationToken) => Token;

    public ServiceLogonFacts ReadLogon(TokenLuid authenticationId, CancellationToken cancellationToken) => Logon;

    public LocalAccountDomain ReadAccountDomain(CancellationToken cancellationToken) => Domain;

    public bool IsUnlinkedLocalUser(string name, string expectedSid, CancellationToken cancellationToken)
    {
        BeforeLocalUser?.Invoke(cancellationToken);
        return Unlinked;
    }

    public string ReadLocalAppData(CancellationToken cancellationToken) =>
        LocalAppData ?? throw new InvalidOperationException("The synthetic profile was not configured.");
}
