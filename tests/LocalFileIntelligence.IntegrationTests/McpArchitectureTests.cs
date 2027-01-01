using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using LocalFileIntelligence.McpServer.Ipc;

namespace LocalFileIntelligence.IntegrationTests;

public sealed class McpArchitectureTests
{
    [Fact]
    public void AdapterAssemblyReferencesOnlyTheQueryClientBoundary()
    {
        using FileStream assembly = File.OpenRead(typeof(McpQueryOutcome).Assembly.Location);
        using PEReader pe = new(assembly, PEStreamOptions.LeaveOpen);
        MetadataReader metadata = pe.GetMetadataReader();
        Assert.Equal(0, metadata.GetTableRowCount(TableIndex.ModuleRef));
        Assert.Equal(0, metadata.GetTableRowCount(TableIndex.ImplMap));
        foreach (TypeReferenceHandle handle in metadata.TypeReferences)
        {
            TypeReference type = metadata.GetTypeReference(handle);
            string ns = metadata.GetString(type.Namespace), name = metadata.GetString(type.Name);
            Assert.False(HasPrefix(ns, "LocalFileIntelligence.Infrastructure") && !HasPrefix(ns, "LocalFileIntelligence.Infrastructure.Ipc")
                || HasPrefix(ns, "System.IO.Pipes") || HasPrefix(ns, "System.ServiceProcess") || HasPrefix(ns, "Microsoft.Data.Sqlite")
                || ns == "System.IO" && name is "File" or "FileStream" or "Directory" or "FileInfo" or "DirectoryInfo"
                || ns == "Microsoft.Win32.SafeHandles" && name == "SafeFileHandle"
                || ns == "System.Diagnostics" && name is "Process" or "ProcessStartInfo"
                || ns == "LocalFileIntelligence.Infrastructure.Ipc" && name is
                    "RootManagementClient" or "IRootManagementClient" or "OwnerSettingsClient" or "IOwnerSettingsClient"
                    or "DashboardStatusReader" or "OwnerActivityReader",
                $"McpServer references {ns}.{name}.");
        }

        foreach (MemberReferenceHandle handle in metadata.MemberReferences)
        {
            MemberReference member = metadata.GetMemberReference(handle);
            Assert.DoesNotContain(metadata.GetString(member.Name),
                new[] { "OpenControlSessionAsync", "CreateInstalledControlForCurrentUser", "CreateInstalledControl" });
        }
    }

    private static bool HasPrefix(string ns, string prefix) =>
        ns == prefix || ns.StartsWith(prefix + ".", StringComparison.Ordinal);
}
