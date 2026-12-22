using System;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Ports;
using Mailer.Transport.Ses;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused tests for the SES v2 adapter options: the pinned SDK is adapter-only, the options
/// type carries no credentials, remote options validate their region and endpoint, and local
/// local/test runtimes reject every real-client option shape in favour of the injected mock seam.
/// Local fixture only; no real SES, credentials, DNS or network.
/// </summary>
public sealed class SesOptionsTests
{
    private const string ContentHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private static TransportSubmission CreateRequest() => new()
    {
        TenantId = "tenant_local_fixture",
        MessageId = "message_local_fixture",
        AttemptId = "attempt_local_fixture",
        RouteVersionId = "route_local_v1",
        SenderIdentityId = "sender_local_fixture",
        Recipient = new TransportRecipient
        {
            RecipientId = "recipient_local_fixture",
            Address = "recipient@example.invalid"
        },
        ContentRef = "content_local_fixture",
        ContentHash = ContentHash,
        RenderedMime = Encoding.UTF8.GetBytes("Subject: fixture\r\n\r\nfixture body"),
        ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
        Metadata = new Dictionary<string, string>()
    };

    private sealed class RecordingSubmitClient : ISesSubmitClient
    {
        public TransportSubmission? LastRequest { get; private set; }

        public int CallCount { get; private set; }

        public Task<SesSubmitReceipt> SubmitAsync(TransportSubmission request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CallCount++;
            LastRequest = request;

            return Task.FromResult(new SesSubmitReceipt
            {
                TransportInstanceId = "ses_mock_injected",
                ReceiptId = "receipt-injected-mock",
                AcceptedAt = DateTimeOffset.UtcNow
            });
        }
    }

    [Theory]
    [InlineData("us-east-1")]
    [InlineData("eu-west-1")]
    [InlineData("ap-southeast-2")]
    [InlineData("us-gov-west-1")]
    [InlineData("il-central-1")]
    public void Create_remote_accepts_canonical_aws_regions(string region)
    {
        SesClientOptions options = SesClientOptions.Create(SesRuntimeMode.Remote, region);

        Assert.Equal(region, options.Region);
        Assert.Null(options.ServiceUrl);
    }

    [Fact]
    public void Create_remote_accepts_an_https_service_url()
    {
        const string serviceUrl = "https://email.us-east-1.amazonaws.com";

        SesClientOptions options = SesClientOptions.Create(SesRuntimeMode.Remote, "us-east-1", serviceUrl);

        Assert.Equal("us-east-1", options.Region);
        Assert.Equal(serviceUrl, options.ServiceUrl);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Create_remote_treats_a_blank_service_url_as_the_default_endpoint(string? serviceUrl)
    {
        SesClientOptions options = SesClientOptions.Create(SesRuntimeMode.Remote, "us-east-1", serviceUrl);

        Assert.Null(options.ServiceUrl);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("localhost")]
    [InlineData("http://localhost:8080")]
    [InlineData("ses-local")]
    [InlineData("US-EAST-1")]
    [InlineData("us east 1")]
    [InlineData("us-east-1.amazonaws.com")]
    [InlineData("https://email.example.com")]
    public void Create_remote_rejects_non_region_values(string region)
    {
        Assert.Throws<ArgumentException>(() => SesClientOptions.Create(SesRuntimeMode.Remote, region));
    }

    [Theory]
    [InlineData("http://email.example.com")]
    [InlineData("https://user:secret@example.com")]
    [InlineData("not a url")]
    [InlineData("mailto:email@example.com")]
    public void Create_remote_rejects_malformed_or_credential_bearing_service_urls(string serviceUrl)
    {
        Assert.Throws<ArgumentException>(
            () => SesClientOptions.Create(SesRuntimeMode.Remote, "us-east-1", serviceUrl));
    }

    [Theory]
    [InlineData("us-east-1", null)]
    [InlineData("us-east-1", "https://email.us-east-1.amazonaws.com")]
    [InlineData("", null)]
    public void Create_local_rejects_every_real_client_option_shape(string region, string? serviceUrl)
    {
        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(
            () => SesClientOptions.Create(SesRuntimeMode.Local, region, serviceUrl));

        Assert.Contains("mock", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Create_rejects_an_unsupported_runtime_mode()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => SesClientOptions.Create((SesRuntimeMode)99, "us-east-1"));
    }

    [Fact]
    public void Create_rejects_overlong_region_and_service_url()
    {
        Assert.Throws<ArgumentException>(
            () => SesClientOptions.Create(SesRuntimeMode.Remote, new string('a', 65)));
        Assert.Throws<ArgumentException>(
            () => SesClientOptions.Create(
                SesRuntimeMode.Remote,
                "us-east-1",
                new string('a', 2049)));
    }

    [Fact]
    public void Options_expose_no_credential_material_and_no_unvalidated_public_constructor()
    {
        Type type = typeof(SesClientOptions);
        string[] forbiddenTokens =
        [
            "AccessKey", "SecretKey", "SessionToken", "Credential", "Password", "Token", "Secret"
        ];

        PropertyInfo[] properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance);
        Assert.Equal(
            new[] { "Region", "ServiceUrl" },
            properties.Select(property => property.Name).OrderBy(name => name, StringComparer.Ordinal));

        foreach (PropertyInfo property in properties)
        {
            Assert.DoesNotContain(
                forbiddenTokens,
                token => property.Name.Contains(token, StringComparison.OrdinalIgnoreCase));
        }

        foreach (ConstructorInfo constructor in type.GetConstructors(BindingFlags.Public | BindingFlags.Instance))
        {
            foreach (ParameterInfo parameter in constructor.GetParameters())
            {
                Assert.DoesNotContain(
                    forbiddenTokens,
                    token => parameter.Name?.Contains(token, StringComparison.OrdinalIgnoreCase) == true);
            }
        }

        // The options type itself never mentions the SES SDK: it is provider-neutral.
        Assert.Empty(
            type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
                .SelectMany(method => method.GetParameters().Concat(new[] { method.ReturnParameter }))
                .Where(parameter => parameter.ParameterType?.Assembly.GetName().Name?
                    .StartsWith("AWSSDK", StringComparison.Ordinal) == true)
                .ToArray());
    }

    [Fact]
    public async Task The_request_seam_is_provider_neutral_and_accepts_an_injected_mock()
    {
        // The seam carries no AWS SDK type in any signature.
        Assert.Empty(
            typeof(ISesSubmitClient).GetMethods()
                .SelectMany(method => method.GetParameters().Concat(new[] { method.ReturnParameter }))
                .Where(parameter => parameter.ParameterType?.Assembly.GetName().Name?
                    .StartsWith("AWSSDK", StringComparison.Ordinal) == true)
                .ToArray());

        SesClientOptions options = SesClientOptions.Create(SesRuntimeMode.Remote, "us-east-1");
        RecordingSubmitClient mock = new();
        TransportSubmission request = CreateRequest();

        SesSubmitReceipt receipt = await mock.SubmitAsync(request, CancellationToken.None);

        Assert.Same(request, mock.LastRequest);
        Assert.Equal(1, mock.CallCount);
        Assert.Equal("ses_mock_injected", receipt.TransportInstanceId);
        Assert.Equal("receipt-injected-mock", receipt.ReceiptId);
        Assert.NotEqual(default, receipt.AcceptedAt);
        SesSubmitReceipt.Invariants.Validate(receipt);
        Assert.False(string.IsNullOrWhiteSpace(options.Region));
    }

    [Fact]
    public void The_ses_sdk_is_pinned_centrally_and_referenced_only_by_the_adapter()
    {
        string root = FindMailerDirectory();
        string centralPackages = File.ReadAllText(Path.Combine(root, "Directory.Packages.props"));

        Assert.Contains(
            "<PackageVersion Include=\"AWSSDK.SimpleEmailV2\" Version=\"4.1.101.1\" />",
            centralPackages);

        string adapterProject = File.ReadAllText(
            Path.Combine(root, "src/Mailer.Transport.Ses/Mailer.Transport.Ses.csproj"));

        Assert.DoesNotContain("<PackageVersion Include=\"AWSSDK.SimpleEmail\"", centralPackages);
        Assert.DoesNotContain("<PackageReference Include=\"AWSSDK.SimpleEmail\"", adapterProject);

        // Central package management: the adapter names the package, the version lives once.
        Assert.Contains("<PackageReference Include=\"AWSSDK.SimpleEmailV2\" />", adapterProject);
        Assert.DoesNotContain("AWSSDK.SimpleEmailV2 Version=", adapterProject);

        string[] otherProjects = Directory
            .EnumerateFiles(Path.Combine(root, "src"), "*.csproj", SearchOption.AllDirectories)
            .Where(path => !path.Contains("Mailer.Transport.Ses", StringComparison.Ordinal))
            .ToArray();

        Assert.DoesNotContain(
            otherProjects,
            path => File.ReadAllText(path).Contains("AWSSDK.SimpleEmail", StringComparison.Ordinal));
    }

    private static string FindMailerDirectory()
    {
        for (DirectoryInfo? dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Mailer.sln")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Could not locate the Mailer solution directory.");
    }
}
