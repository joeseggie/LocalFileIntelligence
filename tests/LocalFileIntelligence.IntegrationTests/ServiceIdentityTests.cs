using System.ComponentModel;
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
            case "system": fixture.Token = fixture.Token with { UserSid = "S-1-5-18" }; break;
            case "admin": fixture.Token = fixture.Token with { GroupSids = ["S-1-5-32-544"] }; break;
            case "privileged-group": fixture.Token = fixture.Token with { GroupSids = ["S-1-5-32-578"] }; break;
            case "backup": fixture.Token = fixture.Token with { Privileges = ["SeBackupPrivilege"] }; break;
            case "unexpected-privilege": fixture.Token = fixture.Token with { Privileges = ["SeSystemtimePrivilege"] }; break;
            case "domain": fixture.Domain = fixture.Domain with { Sid = "S-1-5-21-9-8-7" }; break;
            case "entra": fixture.Token = fixture.Token with { UserSid = "S-1-12-1-1-2-3-4" }; break;
            case "linked": fixture.Unlinked = false; break;
            case "native-denied": fixture.BeforeLocalUser = () => throw new Win32Exception(5); break;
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
        ServiceTokenFactsFixture fixture = new() { BeforeLocalUser = () => { calls++; throw new Win32Exception(1722); } };
        ServiceIdentityValidator validator = new(fixture);
        ServiceIdentityException failure = await Assert.ThrowsAsync<ServiceIdentityException>(
            () => validator.ValidateAsync(ServiceTokenFactsFixture.OwnerSid, CancellationToken.None));
        Assert.Equal(WorkerFailure.IdentityUnavailable, failure.Failure);
        Assert.Equal(2, calls);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => validator.ValidateAsync(ServiceTokenFactsFixture.OwnerSid, new CancellationToken(canceled: true)));
        Assert.Equal(2, calls);
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public void ReadsCurrentPrimaryTokenAndItsLogonSession()
    {
        WindowsServiceTokenFactsReader reader = new();
        ServiceTokenFacts token = reader.ReadPrimaryToken(CancellationToken.None);
        using WindowsIdentity current = WindowsIdentity.GetCurrent();
        Assert.Equal(current.User?.Value, token.UserSid);
        Assert.NotEqual(default, token.AuthenticationId);
        if (!current.IsSystem)
        {
            // Windows does not maintain a real logon session for LocalSystem.
            Assert.True(Enum.IsDefined(reader.ReadLogon(token.AuthenticationId, CancellationToken.None).Type));
        }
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
    internal Action? BeforeLocalUser { get; set; }
    internal string? LocalAppData { get; set; }

    public ServiceTokenFacts ReadPrimaryToken(CancellationToken cancellationToken) => Token;

    public ServiceLogonFacts ReadLogon(TokenLuid authenticationId, CancellationToken cancellationToken) => Logon;

    public LocalAccountDomain ReadAccountDomain(CancellationToken cancellationToken) => Domain;

    public bool IsUnlinkedLocalUser(string name, string expectedSid, CancellationToken cancellationToken)
    {
        BeforeLocalUser?.Invoke();
        return Unlinked;
    }

    public string ReadLocalAppData(CancellationToken cancellationToken) =>
        LocalAppData ?? throw new InvalidOperationException("The synthetic profile was not configured.");
}
