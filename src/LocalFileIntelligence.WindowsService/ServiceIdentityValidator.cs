using System.ComponentModel;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Principal;
using LocalFileIntelligence.Infrastructure.Identity;

namespace LocalFileIntelligence.WindowsService;

internal sealed class ServiceIdentityException(WorkerFailure failure, Exception? cause = null)
    : Exception("The installed service identity could not be verified.", cause)
{
    internal WorkerFailure Failure { get; } = failure;
}

internal sealed class ServiceIdentityValidator(IServiceTokenFactsReader reader)
{
    private static readonly HashSet<string> PrivilegedGroups = new(StringComparer.Ordinal)
    {
        "S-1-5-32-544", "S-1-5-32-547", "S-1-5-32-548", "S-1-5-32-549", "S-1-5-32-550",
        "S-1-5-32-551", "S-1-5-32-578", "S-1-5-32-582",
    };

    private static readonly HashSet<string> OrdinaryPrivileges = new(StringComparer.Ordinal)
    {
        "SeChangeNotifyPrivilege", "SeIncreaseWorkingSetPrivilege", "SeShutdownPrivilege", "SeTimeZonePrivilege",
        "SeUndockPrivilege", "SeImpersonatePrivilege", "SeCreateGlobalPrivilege",
    };

    internal async Task ValidateAsync(string expectedSid, CancellationToken cancellationToken)
    {
        using CancellationTokenSource budget = new(TimeSpan.FromSeconds(5));
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);
        try
        {
            for (int attempt = 0; ; attempt++)
            {
                stop.Token.ThrowIfCancellationRequested();
                try
                {
                    Validate(expectedSid, stop.Token);
                    stop.Token.ThrowIfCancellationRequested();
                    return;
                }
                catch (Win32Exception error) when (IsTransient(error))
                {
                    if (attempt != 0)
                    {
                        throw new ServiceIdentityException(WorkerFailure.IdentityUnavailable, error);
                    }

                    await Task.Delay(TimeSpan.FromMilliseconds(100), stop.Token).ConfigureAwait(false);
                }
                catch (Exception error) when (error is Win32Exception or InvalidDataException or ArgumentException)
                {
                    throw new ServiceIdentityException(WorkerFailure.AccountUnsupported, error);
                }
            }
        }
        catch (OperationCanceledException error) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(error.Message, error, cancellationToken);
        }
        catch (OperationCanceledException error) when (budget.IsCancellationRequested)
        {
            throw new ServiceIdentityException(WorkerFailure.IdentityUnavailable, error);
        }
    }

    [SupportedOSPlatform("windows")]
    internal static bool IsCanonicalAccountSid(string value) =>
        TryReadAccountRid(value, out _) && new SecurityIdentifier(value).Value == value;

    private void Validate(string expectedSid, CancellationToken cancellationToken)
    {
        ServiceTokenFacts token = reader.ReadPrimaryToken(cancellationToken);
        if (!TryReadAccountRid(token.UserSid, out uint rid) || rid < 1000
            || token.GroupSids.Any(PrivilegedGroups.Contains))
        {
            throw new ServiceIdentityException(WorkerFailure.AccountUnsupported);
        }

        if (token.UserSid != expectedSid)
        {
            throw new ServiceIdentityException(WorkerFailure.OwnerMismatch);
        }

        if (token.Privileges.Any(static privilege => !OrdinaryPrivileges.Contains(privilege)))
        {
            throw new ServiceIdentityException(WorkerFailure.PrivilegeUnsupported);
        }

        ServiceLogonFacts logon;
        try
        {
            logon = reader.ReadLogon(token.AuthenticationId, cancellationToken);
        }
        catch (Exception error) when (error is InvalidDataException || error is Win32Exception native && !IsTransient(native))
        {
            throw new ServiceIdentityException(WorkerFailure.LogonUnsupported, error);
        }

        if (logon.Type != WindowsLogonType.Service || logon.UserSid != token.UserSid)
        {
            throw new ServiceIdentityException(WorkerFailure.LogonUnsupported);
        }

        LocalAccountDomain domain = reader.ReadAccountDomain(cancellationToken);
        if (!token.UserSid.AsSpan(0, token.UserSid.LastIndexOf('-')).SequenceEqual(domain.Sid)
            || !string.Equals(logon.Domain, domain.Name, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(logon.Name)
            || !reader.IsUnlinkedLocalUser(logon.Name, token.UserSid, cancellationToken))
        {
            throw new ServiceIdentityException(WorkerFailure.AccountUnsupported);
        }
    }

    private static bool TryReadAccountRid(string value, out uint rid)
    {
        rid = 0;
        return value.Length is >= 16 and <= 52
            && value.Split('-') is ["S", "1", "5", "21", var a, var b, var c, var account]
            && TryReadComponent(a, out _) && TryReadComponent(b, out _) && TryReadComponent(c, out _)
            && TryReadComponent(account, out rid);
    }

    private static bool TryReadComponent(string text, out uint value)
    {
        return uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value)
            && text == value.ToString(CultureInfo.InvariantCulture);
    }

    private static bool IsTransient(Win32Exception error) =>
        error.NativeErrorCode is 1062 or 1722 or 1723 or 1726 or 1727 or 1753;
}
