using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using LocalFileIntelligence.Contracts.V1;

namespace LocalFileIntelligence.UnitTests;

public sealed class ArchitectureTests
{
    private const string NonIpcReference = @"\bInfrastructure\b\s*(?:;|\.\s*(?!\s*Ipc\b)\w)";
    private const string NonIpcImport = @"(?:\A|;)\s*(?:global::)?LocalFileIntelligence\.Infrastructure\s*(?:;|\z|\.\s*(?!\s*Ipc\b)\w)";
    private const string McpDisallowedApi = """
        (?ix)
        \b IpcEndpoint \s* \. \s* Control \b
        | \b using \s+ (?: static \s+ | \w+ \s* = \s* ) [^;]* \b IpcEndpoint \s* ;
        | \b (?:ControlOperations|OpenControlSessionAsync|I?RootManagementClient|I?OwnerSettingsClient|DashboardStatusReader|OwnerActivityReader) \b
        | \b (?:File|Directory) \s* \.
        | \b System \s* \. \s* IO \s* \. \s* (?:File|Directory) \b
        | \b (?:FileStream|FileInfo|DirectoryInfo|SafeFileHandle|CreateFile[AW]?) \b
        | \b (?:ServiceController|OpenSCManager[AW]?|StartService[AW]?|ProcessStartInfo) \b
        | \b Process \s* \. \s* Start \b
        | "runas"
        """;

    [Fact]
    public void ContractsDependsOnlyOnTheBclAndExposesWireTypes()
    {
        XDocument project = XDocument.Load(Path.Combine(AppContext.BaseDirectory,
            "Fixtures", "Projects", "LocalFileIntelligence.Contracts.csproj"));
        Assert.Equal("net10.0", Assert.Single(project.Descendants("TargetFramework")).Value);
        string[] disallowed =
        [
            "TargetFrameworks", "ProjectReference", "PackageReference", "FrameworkReference",
            "UseWPF", "UseWinUI", "UseWindowsForms",
        ];
        Assert.DoesNotContain(project.Descendants(), element => disallowed.Contains(element.Name.LocalName, StringComparer.Ordinal));

        Assembly contracts = typeof(IpcProtocolVersion).Assembly;
        string[] bcl =
        [
            "System.Runtime", "System.Collections", "System.Collections.Immutable", "System.Linq",
            "System.Memory", "System.Security.Cryptography",
            "System.Text.Encoding.Extensions", "System.Text.Encodings.Web", "System.Text.Json",
        ];
        Assert.All(contracts.GetReferencedAssemblies(), reference => Assert.Contains(reference.Name, bcl));
        Assert.DoesNotContain(typeof(IpcVersionPolicy), contracts.GetExportedTypes());
        const BindingFlags publicDeclared = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        foreach (Type type in contracts.GetExportedTypes())
        {
            Assert.Equal("LocalFileIntelligence.Contracts.V1", type.Namespace);
            foreach (Type memberType in type.GetProperties(publicDeclared).Select(property => property.PropertyType)
                .Concat(type.GetFields(publicDeclared).Select(field => field.FieldType))
                .Concat(type.GetConstructors(publicDeclared).SelectMany(constructor => constructor.GetParameters())
                    .Select(parameter => parameter.ParameterType))
                .Concat(type.GetMethods(publicDeclared).Where(method => !method.IsSpecialName
                    && !method.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false))
                    .SelectMany(method => method.GetParameters().Select(parameter => parameter.ParameterType).Append(method.ReturnType))))
            {
                Assert.NotEqual(typeof(IpcVersionPolicy), memberType);
                Assert.True(IsWireType(memberType, contracts)
                    || (type == typeof(IpcJson) && (memberType == typeof(ReadOnlyMemory<byte>) || memberType == typeof(byte[]))),
                    $"{type.Name} exposes {memberType}, which is not an allowed IPC type.");
            }
        }
    }

    [Fact]
    public void ContractsDoesNotReferenceIoHandleTypesOrNativeModules()
    {
        using FileStream assembly = File.OpenRead(typeof(IpcProtocolVersion).Assembly.Location);
        using PEReader pe = new(assembly, PEStreamOptions.LeaveOpen);
        MetadataReader metadata = pe.GetMetadataReader();
        Assert.Equal(0, metadata.GetTableRowCount(TableIndex.ModuleRef));
        Assert.Equal(0, metadata.GetTableRowCount(TableIndex.ImplMap));
        foreach (TypeReferenceHandle handle in metadata.TypeReferences)
        {
            TypeReference type = metadata.GetTypeReference(handle);
            string typeNamespace = metadata.GetString(type.Namespace);
            Assert.False(typeNamespace is "System.IO" or "Microsoft.Win32.SafeHandles"
                || typeNamespace.StartsWith("System.IO.", StringComparison.Ordinal)
                || typeNamespace.StartsWith("Microsoft.Win32.SafeHandles.", StringComparison.Ordinal),
                $"Contracts references {typeNamespace}.{metadata.GetString(type.Name)}.");
        }
    }

    [Theory]
    [InlineData("LocalFileIntelligence.Desktop")]
    [InlineData("LocalFileIntelligence.McpServer")]
    [InlineData("LocalFileIntelligence.Infrastructure")]
    [InlineData("LocalFileIntelligence.ServiceAdmin")]
    public void ClientsAndOperatorCannotReachStorageOrServiceProjects(string entryPoint)
    {
        Dictionary<string, XDocument> projects = Directory
            .GetFiles(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Projects"), "*.csproj")
            .ToDictionary(path => Path.GetFileNameWithoutExtension(path), XDocument.Load);
        HashSet<string> visited = new(StringComparer.Ordinal);
        Queue<string> pending = new([entryPoint]);

        while (pending.TryDequeue(out string? project))
        {
            if (!visited.Add(project))
            {
                continue;
            }

            Assert.DoesNotContain(project, new[]
            {
                "LocalFileIntelligence.Storage",
                "LocalFileIntelligence.WindowsService",
                "LocalFileIntelligence.Indexer"
            });
            if (entryPoint == "LocalFileIntelligence.ServiceAdmin")
            {
                Assert.NotEqual("LocalFileIntelligence.Infrastructure", project);
            }

            foreach (XElement package in projects[project].Descendants("PackageReference"))
            {
                string name = package.Attribute("Include")?.Value ?? throw new InvalidDataException("Missing package name.");
                Assert.False(name.Contains("Sqlite", StringComparison.OrdinalIgnoreCase), "Clients and operator tooling cannot depend on SQLite.");
            }

            foreach (XElement reference in projects[project].Descendants("ProjectReference"))
            {
                string path = reference.Attribute("Include")?.Value ?? throw new InvalidDataException("Missing project reference.");
                string normalizedPath = path.Replace('\\', Path.DirectorySeparatorChar);
                pending.Enqueue(Path.GetFileNameWithoutExtension(normalizedPath));
            }
        }
    }

    [Fact]
    public void NoProductionProjectShipsTheUnisolatedPdfParser()
    {
        string[] projects = Directory.GetFiles(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "Projects"), "*.csproj");
        Assert.Contains(projects, path => Path.GetFileNameWithoutExtension(path) == "LocalFileIntelligence.PdfParsing");

        Assert.All(projects.SelectMany(path => XDocument.Load(path).Descendants()
                .Where(element => element.Name.LocalName is "ProjectReference" or "PackageReference")
                .Select(element => (Project: Path.GetFileNameWithoutExtension(path), Include: element.Attribute("Include")?.Value))),
            reference =>
            {
                Assert.DoesNotContain("LocalFileIntelligence.PdfParsing", reference.Include, StringComparison.OrdinalIgnoreCase);
                if (reference.Project != "LocalFileIntelligence.PdfParsing")
                {
                    Assert.NotEqual("PdfPig", reference.Include, StringComparer.OrdinalIgnoreCase);
                }
            });
    }

    [Fact]
    public void NoProductionProjectShipsTheUnisolatedOfficeParser()
    {
        string[] projects = Directory.GetFiles(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "Projects"), "*.csproj");
        Assert.Contains(projects, path => Path.GetFileNameWithoutExtension(path) == "LocalFileIntelligence.OfficeParsing");

        Assert.All(projects.SelectMany(path => XDocument.Load(path).Descendants("ProjectReference")
                .Select(element => element.Attribute("Include")?.Value)),
            reference => Assert.DoesNotContain("LocalFileIntelligence.OfficeParsing", reference, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void DesktopSourcesUseOnlyTheIpcNamespaceFromInfrastructure()
    {
        string fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures");
        string[] sources = Directory.GetFiles(Path.Combine(fixtures, "Desktop"), "*.cs", SearchOption.AllDirectories);
        Assert.NotEmpty(sources);
        foreach (string source in sources)
        {
            Assert.DoesNotMatch(NonIpcReference, File.ReadAllText(source));
        }

        foreach (string xaml in Directory.GetFiles(Path.Combine(fixtures, "Desktop"), "*.xaml", SearchOption.AllDirectories))
        {
            XDocument markup = XDocument.Load(xaml);
            Assert.All(markup.Descendants().SelectMany(element => element.Attributes())
                .Where(attribute => attribute.IsNamespaceDeclaration)
                .Select(attribute => attribute.Value),
                mapping => Assert.False(IsDisallowedDesktopXamlNamespace(mapping), $"{xaml} maps XAML namespace {mapping}."));
        }

        foreach (string project in new[] { "LocalFileIntelligence.Desktop.csproj", "Directory.Build.props" })
        {
            XDocument configuration = XDocument.Load(Path.Combine(fixtures, "Projects", project));
            Assert.All(configuration.Descendants("Using").Attributes("Include"),
                import => Assert.DoesNotMatch(NonIpcImport, import.Value));
        }
    }

    [Fact]
    public void McpSourcesUseOnlyTheQueryIpcBoundary()
    {
        string fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures");
        string[] sources = Directory.GetFiles(Path.Combine(fixtures, "McpServer"), "*.cs", SearchOption.AllDirectories);
        Assert.NotEmpty(sources);
        foreach (string source in sources)
        {
            Assert.False(IsDisallowedMcpSource(File.ReadAllText(source)), $"{source} uses a disallowed adapter API.");
        }

        foreach (string project in new[] { "LocalFileIntelligence.McpServer.csproj", "Directory.Build.props" })
        {
            XDocument configuration = XDocument.Load(Path.Combine(fixtures, "Projects", project));
            foreach (XElement import in configuration.Descendants("Using"))
            {
                if (import.Attribute("Include") is not { } name)
                {
                    continue;
                }

                Assert.DoesNotMatch(NonIpcImport, name.Value);
                string prefix = import.Attribute("Alias") is { } alias ? $"{alias.Value} = "
                    : (bool?)import.Attribute("Static") == true ? "static " : "";
                Assert.False(IsDisallowedMcpSource($"using {prefix}{name.Value};"));
            }
        }
    }

    [Theory]
    [InlineData("global using Reader = global::LocalFileIntelligence.Infrastructure.Enumeration.WindowsVerifiedPathReader;", true)]
    [InlineData("using static LocalFileIntelligence.Infrastructure.Watching.WindowsRootWatcherFactory;", true)]
    [InlineData("var endpoint = IpcEndpoint . Control;", true)]
    [InlineData("using Endpoint = LocalFileIntelligence.Contracts.V1.IpcEndpoint;", true)]
    [InlineData("await client.OpenControlSessionAsync(token);", true)]
    [InlineData("RootManagementClient owner = new();", true)]
    [InlineData("File.OpenRead(path);", true)]
    [InlineData("using static global::System.IO.Directory;", true)]
    [InlineData("global::System.Diagnostics.Process.Start(command);", true)]
    [InlineData("""new ProcessStartInfo { Verb = "RunAs" };""", true)]
    [InlineData("using LocalFileIntelligence.Infrastructure.Ipc;", false)]
    [InlineData("await client.OpenQuerySessionAsync(token);", false)]
    [InlineData("var kind = EntryType.File; var op = QueryOperations.GetFileMetadata;", false)]
    public void McpSourceGuardRecognizesAdapterBoundary(string source, bool disallowed) =>
        Assert.Equal(disallowed, IsDisallowedMcpSource(source));

    [Theory]
    [InlineData("clr-namespace:LocalFileIntelligence.Storage", true)]
    [InlineData("using:LocalFileIntelligence.Core", true)]
    [InlineData("using:LocalFileIntelligence.Application.Search", true)]
    [InlineData("clr-namespace:LocalFileIntelligence", true)]
    [InlineData("using:LocalFileIntelligence.Desktop.Search", false)]
    [InlineData("using:LocalFileIntelligence.Desktop.SearchEvil", true)]
    [InlineData("using:LocalFileIntelligence.Desktop.Search.Child", true)]
    [InlineData("using:LocalFileIntelligence.Desktop.Explorer", true)]
    [InlineData("using:LocalFileIntelligence.ContractsEvil", true)]
    [InlineData("using:LocalFileIntelligence.Infrastructure.IpcEvil", true)]
    [InlineData("using:LocalFileIntelligence.Contracts", false)]
    [InlineData("using:LocalFileIntelligence.Contracts.V1", false)]
    [InlineData("clr-namespace:LocalFileIntelligence.Infrastructure.Ipc", false)]
    [InlineData("clr-namespace:LocalFileIntelligence.Infrastructure.Ipc.Client", false)]
    [InlineData("using:Microsoft.UI.Xaml.Controls", false)]
    public void DesktopXamlNamespaceMappingGuardRecognizesTheBoundary(string mapping, bool disallowed)
    {
        Assert.Equal(disallowed, IsDisallowedDesktopXamlNamespace(mapping));
    }

    [Fact]
    public void DesktopSearchHasNoActiveMarkupForUntrustedResults()
    {
        XDocument window = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Desktop", "MainWindow.xaml"));
        XName name = XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml");
        var search = Assert.Single(window.Descendants(), element => element.Attribute(name)?.Value == "SearchSection");
        Assert.DoesNotContain(search.Descendants(), element => element.Name.LocalName is "Hyperlink" or "HyperlinkButton" or "RichTextBlock" or "WebView2");
    }

    private static bool IsDisallowedDesktopXamlNamespace(string mapping)
    {
        string? namespaceName = null;
        foreach (string prefix in new[] { "clr-namespace:", "using:" })
        {
            if (mapping.StartsWith(prefix, StringComparison.Ordinal))
            {
                namespaceName = mapping[prefix.Length..].Split(';', 2)[0];
                break;
            }
        }

        if (namespaceName is null)
        {
            return false;
        }

        return namespaceName == "LocalFileIntelligence"
            || (namespaceName.StartsWith("LocalFileIntelligence.", StringComparison.Ordinal)
                && namespaceName != "LocalFileIntelligence.Desktop.Search"
                && !IsNamespaceOrDescendant(namespaceName, "LocalFileIntelligence.Contracts")
                && !IsNamespaceOrDescendant(namespaceName, "LocalFileIntelligence.Infrastructure.Ipc"));
    }

    private static bool IsNamespaceOrDescendant(string namespaceName, string allowedNamespace) =>
        namespaceName == allowedNamespace || namespaceName.StartsWith(allowedNamespace + ".", StringComparison.Ordinal);

    private static bool IsDisallowedMcpSource(string source) =>
        Regex.IsMatch(source, NonIpcReference, RegexOptions.CultureInvariant)
        || Regex.IsMatch(source, McpDisallowedApi, RegexOptions.CultureInvariant);

    private static bool IsWireType(Type type, Assembly contracts)
    {
        if (type.IsByRef)
        {
            return type.GetElementType() is { } element && IsWireType(element, contracts);
        }

        if (type.IsGenericType)
        {
            Type definition = type.GetGenericTypeDefinition();
            return (definition.Assembly == contracts || definition == typeof(Nullable<>) || definition == typeof(IReadOnlyList<>))
                && type.GetGenericArguments().All(argument => IsWireType(argument, contracts));
        }

        return type.Assembly == contracts || type.IsGenericParameter
            || type == typeof(void) || type == typeof(bool) || type == typeof(int) || type == typeof(long)
            || type == typeof(double) || type == typeof(string) || type == typeof(Guid)
            || type == typeof(DateTimeOffset) || type == typeof(JsonElement);
    }
}
