using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// MLR-0091: core reference boundaries. Every project under services/mailer/src is parsed and
/// classified (core, application, adapter/infra, host), then validated against the layering rule:
/// core references core only, application references core only, adapters reference core/application
/// only, the server client references contracts only, and vendor packages appear only in adapter/infra projects with a pinned expected inventory.
/// Deliberately invalid fixtures are fed through the same loader and rules and must be rejected.
/// Local fixture evidence only; no provider, network, or real delivery is exercised.
/// </summary>
public sealed class ArchitectureDependencyTests
{
    private const string SolutionFileName = "Mailer.sln";

    private const string CoreRootMarker = "Mailer.Domain";

    private static readonly string[] CoreProjectIds =
    [
        "Mailer.Domain",
        "Mailer.Contracts",
        "Mailer.Ports"
    ];

    private static readonly string[] ApplicationProjectIds =
    [
        "Mailer.Application"
    ];

    private static readonly string[] AdapterInfraProjectIds =
    [
        "Mailer.Infrastructure",
        "Mailer.Persistence.PostgreSql",
        "Mailer.Transport.Fake",
        "Mailer.Transport.Ses"
    ];

    private static readonly string[] HostProjectIds =
    [
        "Mailer.Api",
        "Mailer.Worker",
        "Mailer.Feedback.Worker"
    ];

    private const string ServerClientProjectId = "Mailer.Clients.DotNet";

    private static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> ExpectedVendorPackages =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            ["Mailer.Infrastructure"] = new HashSet<string>(StringComparer.Ordinal)
            {
                "AWSSDK.SQS",
                "MimeKit"
            },
            ["Mailer.Persistence.PostgreSql"] = new HashSet<string>(StringComparer.Ordinal)
            {
                "Microsoft.EntityFrameworkCore",
                "Npgsql.EntityFrameworkCore.PostgreSQL"
            },
            ["Mailer.Transport.Fake"] = new HashSet<string>(StringComparer.Ordinal),
                        ["Mailer.Transport.Ses"] = new HashSet<string>(StringComparer.Ordinal)
                        {
                            "AWSSDK.SimpleEmailV2"
                        }
        };

    private static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> ExpectedHostPackages =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            ["Mailer.Api"] = new HashSet<string>(StringComparer.Ordinal),
            ["Mailer.Worker"] = new HashSet<string>(StringComparer.Ordinal),
            ["Mailer.Feedback.Worker"] = new HashSet<string>(StringComparer.Ordinal)
            {
                "Microsoft.Extensions.Hosting.WindowsServices"
            }
        };

    [Fact]
    public void Core_projects_reference_only_core_projects()
    {
        IReadOnlyList<ProjectSnapshot> projects = LoadSolutionProjects();

        List<Violation> violations = Validate(projects);

        Assert.DoesNotContain(violations, violation => violation.Rule == Rule.ReferenceOutsideBoundary);

        foreach (ProjectSnapshot project in projects.Where(candidate => CoreProjectIds.Contains(candidate.Id, StringComparer.Ordinal)))
        {
            foreach (string referenced in project.ProjectReferences)
            {
                Assert.True(
                    CoreProjectIds.Contains(referenced, StringComparer.Ordinal),
                    $"{project.Id} is a core project and must reference only core projects, but references {referenced}.");
            }
        }
    }

    [Fact]
    public void Vendor_libraries_are_declared_only_in_adapter_or_infra_projects()
    {
        IReadOnlyList<ProjectSnapshot> projects = LoadSolutionProjects();
        Dictionary<string, ProjectSnapshot> byId = projects.ToDictionary(project => project.Id, StringComparer.Ordinal);

        List<Violation> violations = Validate(projects);

        Assert.DoesNotContain(violations, violation => violation.Rule == Rule.VendorInNonAdapter);
        Assert.DoesNotContain(violations, violation => violation.Rule == Rule.UnknownVendorPackage);

        foreach (ProjectSnapshot project in projects.Where(candidate => AdapterInfraProjectIds.Contains(candidate.Id, StringComparer.Ordinal)))
        {
            Assert.True(
                ExpectedVendorPackages.TryGetValue(project.Id, out IReadOnlySet<string>? expected),
                $"No expected vendor inventory is declared for adapter {project.Id}.");

            Assert.Equal(expected!.OrderBy(name => name, StringComparer.Ordinal), project.PackageReferences.OrderBy(name => name, StringComparer.Ordinal));
        }

        foreach (ProjectSnapshot project in projects.Where(candidate => HostProjectIds.Contains(candidate.Id, StringComparer.Ordinal)))
        {
            Assert.True(
                ExpectedHostPackages.TryGetValue(project.Id, out IReadOnlySet<string>? expected),
                $"No expected host package inventory is declared for host {project.Id}.");

            Assert.Equal(expected!.OrderBy(name => name, StringComparer.Ordinal), project.PackageReferences.OrderBy(name => name, StringComparer.Ordinal));
        }

        foreach (ProjectSnapshot project in projects.Where(candidate =>
                     CoreProjectIds.Contains(candidate.Id, StringComparer.Ordinal)
                     || ApplicationProjectIds.Contains(candidate.Id, StringComparer.Ordinal)))
        {
            Assert.True(project.PackageReferences.Count == 0,
                $"{project.Id} is not an adapter/infra or approved host project and must not declare vendor packages.");
        }

        Assert.True(byId.Count > 0);
    }

    [Fact]
    public void A_deliberately_invalid_core_reference_is_rejected()
    {
        IReadOnlyList<ProjectSnapshot> projects = LoadSolutionProjects();
        ProjectSnapshot validDomain = projects.Single(project => project.Id == "Mailer.Domain");

        Assert.Empty(Validate(projects));

        string fixtureDirectory = CreateFixtureDirectory();
        try
        {
            string fixturePath = Path.Combine(fixtureDirectory, "Mailer.Domain.csproj");
            File.WriteAllText(fixturePath, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net11.0</TargetFramework>
                  </PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="..\Mailer.Transport.Ses\Mailer.Transport.Ses.csproj" />
                    <PackageReference Include="AWSSDK.SimpleEmailV2" />
                  </ItemGroup>
                </Project>
                """);

            ProjectSnapshot invalidDomain = LoadSnapshot(fixturePath);
            List<ProjectSnapshot> mutated = projects
                .Where(project => project.Id != "Mailer.Domain")
                .Append(invalidDomain)
                .ToList();

            List<Violation> violations = Validate(mutated);

            Violation reference = Assert.Single(violations, violation => violation.Rule == Rule.ReferenceOutsideBoundary && violation.Project == "Mailer.Domain");
            Assert.Equal("Mailer.Transport.Ses", reference.Detail);

            Violation vendor = Assert.Single(violations, violation => violation.Rule == Rule.VendorInNonAdapter && violation.Project == "Mailer.Domain");
            Assert.Equal("AWSSDK.SimpleEmailV2", vendor.Detail);

            Assert.DoesNotContain(violations, violation => violation.Project != "Mailer.Domain");
        }
        finally
        {
            TryDeleteDirectory(fixtureDirectory);
        }

        Assert.Equal("Mailer.Domain", validDomain.Id);
    }

    [Fact]
    public void A_deliberately_invalid_adapter_reference_is_rejected()
    {
        string fixtureDirectory = CreateFixtureDirectory();
        try
        {
            string fixturePath = Path.Combine(fixtureDirectory, "Mailer.Infrastructure.csproj");
            File.WriteAllText(fixturePath, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net11.0</TargetFramework>
                  </PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="..\Mailer.Api\Mailer.Api.csproj" />
                    <PackageReference Include="AWSSDK.SQS" />
                    <PackageReference Include="MimeKit" />
                  </ItemGroup>
                </Project>
                """);

            List<Violation> violations = Validate([LoadSnapshot(fixturePath), .. LoadSolutionProjects().Where(project => project.Id != "Mailer.Infrastructure")]);

            Violation violation = Assert.Single(violations, candidate => candidate.Rule == Rule.ReferenceOutsideBoundary && candidate.Project == "Mailer.Infrastructure");
            Assert.Equal("Mailer.Api", violation.Detail);
        }
        finally
        {
            TryDeleteDirectory(fixtureDirectory);
        }
    }

    [Fact]
    public void An_unexpected_host_package_is_rejected()
    {
        string fixtureDirectory = CreateFixtureDirectory();
        try
        {
            string fixturePath = Path.Combine(fixtureDirectory, "Mailer.Feedback.Worker.csproj");
            File.WriteAllText(fixturePath, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net11.0</TargetFramework>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="Microsoft.Extensions.Hosting.WindowsServices" />
                    <PackageReference Include="AWSSDK.SQS" />
                  </ItemGroup>
                </Project>
                """);

            List<Violation> violations = Validate([LoadSnapshot(fixturePath), .. LoadSolutionProjects().Where(project => project.Id != "Mailer.Feedback.Worker")]);

            Violation violation = Assert.Single(violations, candidate => candidate.Rule == Rule.UnknownVendorPackage && candidate.Project == "Mailer.Feedback.Worker");
            Assert.Equal("AWSSDK.SQS", violation.Detail);
        }
        finally
        {
            TryDeleteDirectory(fixtureDirectory);
        }
    }

    private static IReadOnlyList<ProjectSnapshot> LoadSolutionProjects()
    {
        string servicesRoot = FindServicesMailerRoot();
        string srcRoot = Path.Combine(servicesRoot, "src");
        Assert.True(Directory.Exists(srcRoot), $"Missing source root: {srcRoot}");

        string[] projectFiles = Directory.GetFiles(srcRoot, "*.csproj", SearchOption.AllDirectories);

        List<ProjectSnapshot> projects = projectFiles
            .Select(LoadSnapshot)
            .OrderBy(project => project.Id, StringComparer.Ordinal)
            .ToList();
        IEnumerable<string> expectedIds = CoreProjectIds
            .Concat(ApplicationProjectIds)
            .Concat(AdapterInfraProjectIds)
            .Concat(HostProjectIds)
            .Append(ServerClientProjectId)
            .OrderBy(id => id, StringComparer.Ordinal);
        Assert.Equal(expectedIds, projects.Select(project => project.Id));
        Assert.Equal(new[] { "Mailer.Contracts" }, projects.Single(project => project.Id == ServerClientProjectId).ProjectReferences);

        return projects;
    }

    private static string FindServicesMailerRoot()
    {
        DirectoryInfo? directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, SolutionFileName))
                && Directory.Exists(Path.Combine(directory.FullName, "src", CoreRootMarker)))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException(
            $"Could not locate a directory containing {SolutionFileName} and src/{CoreRootMarker} from {AppContext.BaseDirectory}.");
    }

    private static ProjectSnapshot LoadSnapshot(string projectPath)
    {
        XDocument document = XDocument.Load(projectPath);

        string id = Path.GetFileNameWithoutExtension(projectPath);

        List<string> projectReferences = document
            .Descendants()
            .Where(element => element.Name.LocalName == "ProjectReference")
            .Select(element => element.Attribute("Include")?.Value ?? string.Empty)
            .Where(value => value.Length > 0)
            .Select(ResolveProjectId)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToList();

        List<string> packageReferences = document
            .Descendants()
            .Where(element => element.Name.LocalName == "PackageReference")
            .Select(element => element.Attribute("Include")?.Value ?? string.Empty)
            .Where(value => value.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToList();

        return new ProjectSnapshot(id, projectReferences, packageReferences);
    }

    private static string ResolveProjectId(string include)
    {
        string normalized = include.Replace('\\', '/');

        return Path.GetFileNameWithoutExtension(normalized[(normalized.LastIndexOf('/') + 1)..]);
    }

    private static List<Violation> Validate(IReadOnlyList<ProjectSnapshot> projects)
    {
        Dictionary<string, ProjectSnapshot> byId = projects.ToDictionary(project => project.Id, StringComparer.Ordinal);

        List<Violation> violations = [];

        foreach (ProjectSnapshot project in projects)
        {
            string[]? tier = Tier(project.Id);

            if (tier is null)
            {
                violations.Add(new Violation(Rule.UnknownProject, project.Id, project.Id));
                continue;
            }

            foreach (string referenced in project.ProjectReferences)
            {
                if (!byId.ContainsKey(referenced))
                {
                    violations.Add(new Violation(Rule.MissingProject, project.Id, referenced));
                    continue;
                }

                string[] referencedTier = Tier(referenced) ?? [];
                bool allowed = tier switch
                {
                    ["core"] => referencedTier.SequenceEqual(["core"]),
                    ["application"] => referencedTier.SequenceEqual(["core"]),
                    ["client"] => referenced == "Mailer.Contracts",
                    ["adapter"] => referencedTier.SequenceEqual(["core"])
                        || (referencedTier.Length == 1 && referencedTier[0] == "application"),
                    ["host"] => referencedTier.Length == 1 && referencedTier[0] is "core" or "application" or "adapter",
                    _ => false
                };

                if (!allowed)
                {
                    violations.Add(new Violation(Rule.ReferenceOutsideBoundary, project.Id, referenced));
                }
            }

            bool adapter = AdapterInfraProjectIds.Contains(project.Id, StringComparer.Ordinal);
            foreach (string package in project.PackageReferences)
            {
                if (!adapter && !HostProjectIds.Contains(project.Id, StringComparer.Ordinal))
                {
                    violations.Add(new Violation(Rule.VendorInNonAdapter, project.Id, package));
                }
            }

            if (adapter)
            {
                if (!ExpectedVendorPackages.TryGetValue(project.Id, out IReadOnlySet<string>? expected))
                {
                    violations.Add(new Violation(Rule.UnknownAdapter, project.Id, string.Empty));
                }
                else
                {
                    foreach (string package in project.PackageReferences.Except(expected, StringComparer.Ordinal))
                    {
                        violations.Add(new Violation(Rule.UnknownVendorPackage, project.Id, package));
                    }

                    foreach (string package in expected.Except(project.PackageReferences, StringComparer.Ordinal))
                    {
                        violations.Add(new Violation(Rule.MissingVendorPackage, project.Id, package));
                    }
                }
            }
            else if (HostProjectIds.Contains(project.Id, StringComparer.Ordinal))
            {
                if (!ExpectedHostPackages.TryGetValue(project.Id, out IReadOnlySet<string>? expected))
                {
                    violations.Add(new Violation(Rule.UnknownAdapter, project.Id, string.Empty));
                }
                else
                {
                    foreach (string package in project.PackageReferences.Except(expected, StringComparer.Ordinal))
                    {
                        violations.Add(new Violation(Rule.UnknownVendorPackage, project.Id, package));
                    }

                    foreach (string package in expected.Except(project.PackageReferences, StringComparer.Ordinal))
                    {
                        violations.Add(new Violation(Rule.MissingVendorPackage, project.Id, package));
                    }
                }
            }
        }

        return violations;
    }

    private static string[]? Tier(string projectId) => projectId switch
    {
        _ when CoreProjectIds.Contains(projectId, StringComparer.Ordinal) => ["core"],
        _ when ApplicationProjectIds.Contains(projectId, StringComparer.Ordinal) => ["application"],
        _ when AdapterInfraProjectIds.Contains(projectId, StringComparer.Ordinal) => ["adapter"],
        _ when HostProjectIds.Contains(projectId, StringComparer.Ordinal) => ["host"],
        ServerClientProjectId => ["client"],
        _ => null
    };

    private static string CreateFixtureDirectory()
    {
        string directory = Path.Combine(Path.GetTempPath(), "mlr-0091-boundary-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static void TryDeleteDirectory(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private enum Rule
    {
        ReferenceOutsideBoundary,
        VendorInNonAdapter,
        UnknownVendorPackage,
        MissingVendorPackage,
        UnknownProject,
        MissingProject,
        UnknownAdapter
    }

    private sealed record Violation(Rule Rule, string Project, string Detail);

    private sealed record ProjectSnapshot(string Id, IReadOnlyList<string> ProjectReferences, IReadOnlyList<string> PackageReferences);
}