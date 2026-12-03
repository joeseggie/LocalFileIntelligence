using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace LocalFileIntelligence.ServiceAdmin;

[SupportedOSPlatform("windows")]
internal static unsafe class LocalOwner
{
    private const string Right = "SeServiceLogonRight";
    private const string Deny = "SeDenyServiceLogonRight";
    private const string PolicyTemplate = @"GroupPolicy\Machine\Microsoft\Windows NT\SecEdit\GptTmpl.inf";
    private const uint LookupNames = 0x800;
    private const uint CreateAccount = 0x10;

    internal static bool NeedsRight(string user, string ownerSid, string data)
    {
        VerifyStandalone();
        VerifyProfile(ownerSid, data);
        HashSet<string> sids = GetAccountSids(user, ownerSid);
        using PolicyHandle policy = OpenPolicy(LookupNames);
        bool allowed = false;
        foreach (string sid in sids)
        {
            HashSet<string> rights = ReadRights(policy, sid);
            if (rights.Contains(Deny))
            {
                throw new InstallException("INSTALL_SERVICE_LOGON_DENIED");
            }

            allowed |= rights.Contains(Right);
        }

        // These memberships can be logon-dependent. Do not rely on them for an allow.
        foreach (string possible in new[] { "S-1-5-32-545", "S-1-2-0", "S-1-5-15" })
        {
            if (sids.Contains(possible))
            {
                continue;
            }

            HashSet<string> rights = ReadRights(policy, possible);
            if (rights.Contains(Deny))
            {
                throw new InstallException("INSTALL_SERVICE_LOGON_DENIED");
            }

            if (!allowed && rights.Contains(Right))
            {
                throw new InstallException("INSTALL_SERVICE_LOGON_POLICY_UNVERIFIED");
            }
        }

        return !allowed;
    }

    private static void VerifyStandalone()
    {
        uint status = NetGetJoinInformation(null, out nint name, out uint join);
        FreeNetBuffer(name);
        if (status != 0 || join != 2) // NetSetupWorkgroupName
        {
            throw new InstallException("INSTALL_STANDALONE_REQUIRED", unchecked((int)status));
        }

        int hr = NetGetAadJoinInformation(null, out nint aad);
        if (aad != 0)
        {
            NetFreeAadJoinInformation(aad);
        }

        if (hr != 0 || aad != 0)
        {
            throw new InstallException("INSTALL_STANDALONE_REQUIRED", hr);
        }

        hr = IsDeviceRegisteredWithManagement(out int mdm, 0, 0);
        if (hr != 0 || mdm != 0)
        {
            throw new InstallException("INSTALL_STANDALONE_REQUIRED", hr);
        }

        try
        {
            _ = File.GetAttributes(Path.Combine(Environment.SystemDirectory, PolicyTemplate));
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return;
        }

        throw new InstallException("INSTALL_LOCAL_SECURITY_POLICY_REQUIRES_REVIEW");
    }

    private static void VerifyProfile(string sid, string data)
    {
        using RegistryKey? profile = Registry.LocalMachine.OpenSubKey(
            @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\" + sid);
        if (profile?.GetValue("ProfileImagePath") is not string path || !InstallPolicy.IsLiteralPath(path)
            || !data.StartsWith(Path.Combine(path, @"AppData\Local\"), StringComparison.OrdinalIgnoreCase))
        {
            throw new InstallException("INSTALL_OWNER_PROFILE_UNAVAILABLE");
        }
    }

    private static HashSet<string> GetAccountSids(string user, string expectedSid)
    {
        uint status = NetUserGetInfo(null, user, 23, out nint buffer);
        try
        {
            CheckNet(status);
            if (buffer == 0 || ((UserInfo23*)buffer)->Sid == 0 || new SecurityIdentifier(((UserInfo23*)buffer)->Sid).Value != expectedSid
                || (((UserInfo23*)buffer)->Flags & 2) != 0)
            {
                throw new InstallException("INSTALL_OWNER_UNSUPPORTED");
            }
        }
        finally
        {
            FreeNetBuffer(buffer);
        }

        status = NetUserGetInfo(null, user, 24, out buffer);
        try
        {
            CheckNet(status);
            if (buffer == 0 || *(int*)buffer != 0) // USER_INFO_24.usri24_internet_identity
            {
                throw new InstallException("INSTALL_OWNER_UNSUPPORTED");
            }
        }
        finally
        {
            FreeNetBuffer(buffer);
        }

        HashSet<string> sids = new(StringComparer.Ordinal)
        {
            expectedSid, "S-1-1-0", "S-1-5-6", "S-1-5-11", "S-1-5-113",
        };
        status = NetUserGetLocalGroups(null, user, 0, 1, out buffer, 65536, out uint count, out uint total);
        try
        {
            CheckNet(status);
            if (count != total || count > 512 || (buffer == 0 && count != 0))
            {
                throw new InstallException("INSTALL_OWNER_GROUPS_UNVERIFIED");
            }

            for (int i = 0; i < count; i++)
            {
                string group = Marshal.PtrToStringUni(((nint*)buffer)[i])
                    ?? throw new InstallException("INSTALL_OWNER_GROUPS_UNVERIFIED");
                SecurityIdentifier sid = ResolveGroup(group);
                if (InstallPolicy.PrivilegedGroups.Contains(sid.Value))
                {
                    throw new InstallException("INSTALL_OWNER_UNSUPPORTED");
                }

                sids.Add(sid.Value);
            }
        }
        finally
        {
            FreeNetBuffer(buffer);
        }

        return sids;
    }

    private static SecurityIdentifier ResolveGroup(string name)
    {
        IdentityReferenceCollection account = new() { new NTAccount(Environment.MachineName, name), new NTAccount("BUILTIN", name) };
        IdentityReferenceCollection translated = account.Translate(typeof(SecurityIdentifier), forceSuccess: false);
        if (translated[0] is SecurityIdentifier local)
        {
            return translated[1] is SecurityIdentifier builtIn && builtIn != local
                ? throw new InstallException("INSTALL_OWNER_GROUPS_UNVERIFIED") : local;
        }

        return translated[1] as SecurityIdentifier ?? throw new InstallException("INSTALL_OWNER_GROUPS_UNVERIFIED");
    }

    internal static bool Grant(string user, string sid, string data, Guid attempt)
    {
        if (!NeedsRight(user, sid, data))
        {
            return false;
        }

        using RegistryKey record = OpenRecords(create: true) ?? throw new InstallException("INSTALL_RIGHT_RECORD_UNAVAILABLE");
        if (record.GetValue(sid) is not null)
        {
            throw new InstallException("INSTALL_RIGHT_RECORD_ALREADY_EXISTS");
        }

        using PolicyHandle policy = OpenPolicy(LookupNames | CreateAccount);
        byte[] binary = SidBytes(sid);
        fixed (char* name = Right)
        fixed (byte* account = binary)
        {
            LsaString right = new()
            {
                Length = (ushort)(Right.Length * sizeof(char)),
                MaximumLength = (ushort)((Right.Length + 1) * sizeof(char)),
                Buffer = (nint)name,
            };
            if (ReadRights(policy, sid).Contains(Right))
            {
                return false;
            }

            CheckLsa(LsaAddAccountRights(policy, account, &right, 1));
        }

        if (!ReadRights(policy, sid).Contains(Right))
        {
            throw new InstallException("INSTALL_RIGHT_GRANT_UNCONFIRMED");
        }

        try
        {
            record.SetValue(sid, FormattableString.Invariant($"{Right}|{DateTimeOffset.UtcNow:O}|{attempt:D}"), RegistryValueKind.String);
            record.Flush();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            throw new InstallException("INSTALL_RIGHT_RETAINED_WITHOUT_RECORD");
        }

        return true;
    }

    internal static void ReportGrant(string sid)
    {
        using RegistryKey? record = OpenRecords(create: false);
        using PolicyHandle policy = OpenPolicy(LookupNames);
        bool present = ReadRights(policy, sid).Contains(Right);
        if (record?.GetValue(sid) is not { } stored)
        {
            Console.WriteLine(present ? "INSTALL_DIRECT_RIGHT_RETAINED_WITHOUT_PROVENANCE" : "INSTALL_NO_DIRECT_RIGHT_TO_REVOKE");
            return;
        }

        if (stored is not string value || value.Split('|') is not [Right, _, var id] || !Guid.TryParseExact(id, "D", out Guid attempt))
        {
            throw new InstallException("INSTALL_RIGHT_RECORD_UNVERIFIED");
        }

        string code = present ? "INSTALL_RIGHT_RETAINED" : "INSTALL_DIRECT_RIGHT_ABSENT_RECORD_RETAINED";
        Console.WriteLine($"{code} grant_attempt={attempt:D}");
    }

    internal static void ForgetRemovedGrant(string sid, Guid attempt)
    {
        using RegistryKey record = OpenRecords(create: false, writable: true)
            ?? throw new InstallException("INSTALL_RIGHT_RECORD_UNAVAILABLE");
        using PolicyHandle policy = OpenPolicy(LookupNames);
        if (record.GetValue(sid) is not string value || value.Split('|') is not [Right, _, var id]
            || id != attempt.ToString("D") || ReadRights(policy, sid).Contains(Right))
        {
            throw new InstallException("INSTALL_RIGHT_REVOCATION_UNVERIFIED");
        }

        record.DeleteValue(sid);
    }

    private static RegistryKey? OpenRecords(bool create, bool writable = false)
    {
        using RegistryKey software = Registry.LocalMachine.OpenSubKey("SOFTWARE", writable: create)
            ?? throw new InstallException("INSTALL_RIGHT_RECORD_UNAVAILABLE");
        RegistrySecurity security = new();
        security.SetSecurityDescriptorSddlForm("O:BAG:BAD:P(A;;KA;;;SY)(A;;KA;;;BA)");
        using RegistryKey? lfi = create
            ? software.CreateSubKey("LocalFileIntelligence", RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryOptions.None, security)
            : software.OpenSubKey("LocalFileIntelligence", writable);
        if (lfi is null)
        {
            return null;
        }

        VerifyRecordKey(lfi);
        RegistryKey? record = create
            ? lfi.CreateSubKey("Installation", RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryOptions.None, security)
            : lfi.OpenSubKey("Installation", writable);
        if (record is not null)
        {
            try
            {
                VerifyRecordKey(record);
            }
            catch (InstallException)
            {
                record.Dispose();
                throw;
            }
        }

        return record;
    }

    private static void VerifyRecordKey(RegistryKey key)
    {
        RawSecurityDescriptor descriptor = new(key.GetAccessControl().GetSecurityDescriptorBinaryForm(), 0);
        if (!ServiceControl.IsAdministrator(descriptor.Owner?.Value)
            || (descriptor.ControlFlags & ControlFlags.DiscretionaryAclProtected) == 0
            || descriptor.DiscretionaryAcl is not { Count: > 0 } acl)
        {
            throw new InstallException("INSTALL_RIGHT_RECORD_UNSAFE");
        }

        foreach (GenericAce ace in acl)
        {
            if (ace is not CommonAce { AceQualifier: AceQualifier.AccessAllowed, IsCallback: false } rule
                || !ServiceControl.IsAdministrator(rule.SecurityIdentifier.Value))
            {
                throw new InstallException("INSTALL_RIGHT_RECORD_UNSAFE");
            }
        }
    }

    private static HashSet<string> ReadRights(PolicyHandle policy, string sid)
    {
        byte[] binary = SidBytes(sid);
        fixed (byte* account = binary)
        {
            uint status = LsaEnumerateAccountRights(policy, account, out nint names, out uint count);
            try
            {
                HashSet<string> rights = new(StringComparer.OrdinalIgnoreCase);
                if (status == 0xC0000034) // STATUS_OBJECT_NAME_NOT_FOUND
                {
                    return rights;
                }

                CheckLsa(status);
                if (count > 128 || (names == 0 && count != 0))
                {
                    throw new InstallException("INSTALL_ACCOUNT_RIGHTS_UNVERIFIED");
                }

                for (int i = 0; i < count; i++)
                {
                    LsaString name = ((LsaString*)names)[i];
                    if (name.Length is 0 or > 160 || name.Length % 2 != 0 || name.Buffer == 0)
                    {
                        throw new InstallException("INSTALL_ACCOUNT_RIGHTS_UNVERIFIED");
                    }

                    rights.Add(Marshal.PtrToStringUni(name.Buffer, name.Length / sizeof(char)));
                }

                return rights;
            }
            finally
            {
                if (names != 0)
                {
                    _ = LsaFreeMemory(names);
                }
            }
        }
    }

    private static byte[] SidBytes(string text)
    {
        SecurityIdentifier sid = new(text);
        byte[] bytes = new byte[sid.BinaryLength];
        sid.GetBinaryForm(bytes, 0);
        return bytes;
    }

    private static PolicyHandle OpenPolicy(uint access)
    {
        LsaAttributes attributes = new() { Length = (uint)sizeof(LsaAttributes) };
        uint result = LsaOpenPolicy(0, in attributes, access, out PolicyHandle policy);
        if (result != 0)
        {
            policy.Dispose();
            CheckLsa(result);
        }

        return policy;
    }

    private static void CheckLsa(uint status)
    {
        if (status != 0)
        {
            throw new InstallException("INSTALL_ACCOUNT_RIGHTS_UNVERIFIED", unchecked((int)LsaNtStatusToWinError(status)));
        }
    }

    private static void CheckNet(uint status)
    {
        if (status != 0)
        {
            throw new InstallException("INSTALL_OWNER_LOOKUP_FAILED", unchecked((int)status));
        }
    }

    private static void FreeNetBuffer(nint buffer)
    {
        if (buffer != 0)
        {
            _ = NetApiBufferFree(buffer);
        }
    }

    private sealed class PolicyHandle() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
    {
        protected override bool ReleaseHandle() => LsaClose(handle) == 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UserInfo23
    {
        internal nint Name, FullName, Comment;
        internal uint Flags;
        internal nint Sid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LsaAttributes
    {
        internal uint Length;
        internal nint RootDirectory, ObjectName;
        internal uint Attributes;
        internal nint SecurityDescriptor, SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LsaString
    {
        internal ushort Length, MaximumLength;
        internal nint Buffer;
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint NetGetJoinInformation(string? server, out nint name, out uint join);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int NetGetAadJoinInformation(string? tenant, out nint info);

    [DllImport("netapi32.dll", ExactSpelling = true)]
    private static extern void NetFreeAadJoinInformation(nint info);

    [DllImport("mdmregistration.dll", ExactSpelling = true)]
    private static extern int IsDeviceRegisteredWithManagement(out int registered, uint capacity, nint upn);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint NetUserGetInfo(string? server, string user, uint level, out nint info);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint NetUserGetLocalGroups(string? server, string user, uint level, uint flags, out nint groups,
        uint preferredLength, out uint count, out uint total);

    [DllImport("netapi32.dll", ExactSpelling = true)]
    private static extern uint NetApiBufferFree(nint buffer);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint LsaOpenPolicy(nint server, in LsaAttributes attributes, uint access, out PolicyHandle policy);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint LsaEnumerateAccountRights(PolicyHandle policy, byte* sid, out nint rights, out uint count);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint LsaAddAccountRights(PolicyHandle policy, byte* sid, LsaString* rights, uint count);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint LsaNtStatusToWinError(uint status);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint LsaFreeMemory(nint address);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint LsaClose(nint policy);
}
