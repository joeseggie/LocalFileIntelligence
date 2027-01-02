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
            Assert.False(IsDisallowedType(ns, name), $"McpServer references {ns}.{name}.");
        }

        foreach (MemberReferenceHandle handle in metadata.MemberReferences)
        {
            MemberReference member = metadata.GetMemberReference(handle);
            Assert.DoesNotContain(metadata.GetString(member.Name),
                new[] { "OpenControlSessionAsync", "CreateInstalledControlForCurrentUser", "CreateInstalledControl" });
        }
    }

    [Theory]
    [InlineData(typeof(File), true)]
    [InlineData(typeof(StreamReader), true)]
    [InlineData(typeof(StreamWriter), true)]
    [InlineData(typeof(FileSystemWatcher), true)]
    [InlineData(typeof(System.IO.MemoryMappedFiles.MemoryMappedFile), true)]
    [InlineData(typeof(System.IO.Enumeration.FileSystemEnumerable<>), true)]
    [InlineData(typeof(System.Runtime.InteropServices.NativeLibrary), true)]
    [InlineData(typeof(System.Diagnostics.Process), true)]
    [InlineData(typeof(Stream), false)]
    [InlineData(typeof(SeekOrigin), false)]
    [InlineData(typeof(TextWriter), false)]
    public void TypeGuardAllowsStdioAbstractionsButNotFileOrNativeAccess(Type type, bool disallowed) =>
        Assert.Equal(disallowed, IsDisallowedType(Assert.IsType<string>(type.Namespace), type.Name));

    private static bool IsDisallowedType(string ns, string name) =>
        HasPrefix(ns, "LocalFileIntelligence.Infrastructure") && !HasPrefix(ns, "LocalFileIntelligence.Infrastructure.Ipc")
        || (HasPrefix(ns, "System.IO") && !(ns == "System.IO" && name is ("Stream" or "TextReader" or "TextWriter" or "IOException" or "SeekOrigin")))
        || HasPrefix(ns, "System.ServiceProcess") || HasPrefix(ns, "Microsoft.Data.Sqlite")
        || ns == "Microsoft.Win32.SafeHandles" && name == "SafeFileHandle"
        || ns == "System.Runtime.InteropServices" && name == "NativeLibrary"
        || ns == "System.Diagnostics" && name is ("Process" or "ProcessStartInfo")
        || ns == "LocalFileIntelligence.Infrastructure.Ipc" && name is
            ("RootManagementClient" or "IRootManagementClient" or "OwnerSettingsClient" or "IOwnerSettingsClient"
            or "DashboardStatusReader" or "OwnerActivityReader");

    private static bool HasPrefix(string ns, string prefix) =>
        ns == prefix || ns.StartsWith(prefix + ".", StringComparison.Ordinal);
}
