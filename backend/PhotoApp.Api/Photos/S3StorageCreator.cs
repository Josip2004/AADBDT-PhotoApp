using System.Text.RegularExpressions;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Microsoft.Extensions.Configuration.Json;

namespace PhotoApp.Api.Photos;

// Factory Method pattern: the concrete creator for Amazon S3 (or an S3-compatible service).
// It is the only class that knows the S3 settings and how an S3 client is built. It checks the settings, builds ONE
// client, and creates the concrete product, an S3PhotoStorage, which then owns that client.
//
// Settings (section Storage:S3):
//   BucketName       required. The bucket must already exist; the application never creates it. It must belong to
//                    this application alone: nobody else may write to it or delete from it (see S3PhotoStorage).
//   Region           required, for example "eu-central-1". Also the signing region for a ServiceUrl.
//   ServiceUrl       optional. Only for an S3-compatible service; without it the AWS endpoint of the Region is used,
//                    always with HTTPS. Plain HTTP is only accepted for an endpoint on this computer (loopback).
//   ForcePathStyle   optional, "true" or "false" (default false). S3-compatible test services usually need true.
//   AccessKeyId      required, together with SecretAccessKey. Both must be set, or the application does not start.
//   SecretAccessKey  required, together with AccessKeyId.
// The two keys must come from environment variables (Storage__S3__AccessKeyId, Storage__S3__SecretAccessKey) or from
// "dotnet user-secrets" during development; they are refused in appsettings files. Credentials are always explicit:
// the SDK's own search (AWS profiles, AWS_* credential variables, EC2 instance metadata) is never used.
//
// Checking writes nothing and sends nothing: the bucket is not contacted at startup. Whether S3 is reachable and the
// keys are accepted only shows at the first real request (configuration check != service availability).
// No error message repeats a configured value.
public sealed class S3StorageCreator : PhotoStorageCreator
{
    public const string Section = "Storage:S3";

    // Bounded waiting: one request may take at most 60 seconds (uploads are at most about 30 MB), and the SDK
    // retries a failed request at most twice. No retry logic of our own.
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(60);
    public const int MaxRetries = 2;

    private static readonly Regex RegionPattern = new(@"^[a-z]{2}(-[a-z]+)+-[0-9]{1,2}$");

    private readonly IConfiguration _configuration;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<S3StorageCreator> _logger;

    public S3StorageCreator(IConfiguration configuration, ILoggerFactory loggerFactory)
        : base(loggerFactory.CreateLogger<PhotoStorageCreator>())
    {
        _configuration = configuration;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<S3StorageCreator>();
    }

    public override string ProviderName => StorageProviderSettings.S3;

    // The checked S3 settings. Only this creator and its tests see them.
    public sealed record Settings(string BucketName, string Region, Uri? ServiceUrl, bool ForcePathStyle, string AccessKeyId, string SecretAccessKey);

    protected override IPhotoStorage CreateStorage()
    {
        var settings = ReadSettings(_configuration);
        var client = CreateClient(settings);

        try
        {
            // From here on the storage owns the client and releases it when it is disposed.
            var storage = new S3PhotoStorage(client, settings.BucketName, _loggerFactory.CreateLogger<S3PhotoStorage>());
            _logger.LogInformation("S3 storage endpoint: {S3Endpoint}", DescribeEndpoint(settings));
            return storage;
        }
        catch
        {
            // Nothing owns the client yet, so it is released here and not leaked.
            client.Dispose();
            throw;
        }
    }

    // Checks every S3 setting and throws PhotoStorageConfigurationException for the first problem.
    public static Settings ReadSettings(IConfiguration configuration)
    {
        var bucketName = Required(configuration, "BucketName").Trim();

        if (!IsValidBucketName(bucketName))
        {
            throw Invalid("BucketName", "is not a valid S3 bucket name (3 to 63 lower-case letters, digits, dots and hyphens)");
        }

        var region = Required(configuration, "Region").Trim();

        if (!RegionPattern.IsMatch(region))
        {
            throw Invalid("Region", "is not a valid region name (for example eu-central-1)");
        }

        var serviceUrl = ReadServiceUrl(configuration);
        var forcePathStyle = ReadForcePathStyle(configuration);
        var (accessKeyId, secretAccessKey) = ReadCredentials(configuration);

        return new Settings(bucketName, region, serviceUrl, forcePathStyle, accessKeyId, secretAccessKey);
    }

    // The client the storage uses for its whole life. Every value that matters is set here explicitly, so settings
    // in AWS_* environment variables or AWS config files cannot change the endpoint, the retries or the timeouts.
    // Building the client sends nothing.
    public static AmazonS3Client CreateClient(Settings settings)
    {
        var config = new AmazonS3Config
        {
            ForcePathStyle = settings.ForcePathStyle,
            Timeout = RequestTimeout,
            MaxErrorRetry = MaxRetries,
            RetryMode = RequestRetryMode.Standard,
            DefaultConfigurationMode = DefaultConfigurationMode.Standard,
            // AWS_ENDPOINT_URL and endpoint_url in AWS config files are ignored: only ServiceUrl can change the endpoint.
            IgnoreConfiguredEndpointUrls = true,
            UseHttp = false,
            UseDualstackEndpoint = false,
            UseFIPSEndpoint = false,
        };

        if (settings.ServiceUrl is not null)
        {
            config.ServiceURL = settings.ServiceUrl.AbsoluteUri;
            config.AuthenticationRegion = settings.Region;
        }
        else
        {
            config.RegionEndpoint = RegionEndpoint.GetBySystemName(settings.Region);
        }

        // Explicit credentials: the SDK never looks for credentials anywhere else.
        return new AmazonS3Client(new BasicAWSCredentials(settings.AccessKeyId, settings.SecretAccessKey), config);
    }

    // For the startup log: what kind of endpoint is used, never its address.
    public static string DescribeEndpoint(Settings settings)
    {
        if (settings.ServiceUrl is null)
        {
            return "AWS (HTTPS)";
        }

        return settings.ServiceUrl.Scheme == Uri.UriSchemeHttps ? "custom endpoint (HTTPS)" : "custom endpoint on this computer (HTTP)";
    }

    // AWS rules for general purpose buckets, slightly simplified.
    public static bool IsValidBucketName(string name)
    {
        if (name.Length is < 3 or > 63 || !char.IsAsciiLetterLower(name[0]) && !char.IsAsciiDigit(name[0])
            || !char.IsAsciiLetterLower(name[^1]) && !char.IsAsciiDigit(name[^1]))
        {
            return false;
        }

        if (name.Any(c => !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c is not ('.' or '-')))
        {
            return false;
        }

        // No "..", no ".-" or "-." , not shaped like an IP address, and no prefixes or suffixes AWS reserves.
        if (name.Contains("..") || name.Contains(".-") || name.Contains("-.") || Regex.IsMatch(name, @"^\d+\.\d+\.\d+\.\d+$"))
        {
            return false;
        }

        return !name.StartsWith("xn--") && !name.StartsWith("sthree-") && !name.EndsWith("-s3alias") && !name.EndsWith("--ol-s3");
    }

    private static Uri? ReadServiceUrl(IConfiguration configuration)
    {
        var value = configuration[$"{Section}:ServiceUrl"];

        if (value is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            throw Invalid("ServiceUrl", "is set but empty (remove it to use AWS)");
        }

        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp
            || string.IsNullOrEmpty(url.Host))
        {
            throw Invalid("ServiceUrl", "must be an absolute http or https address");
        }

        if (url.UserInfo.Length > 0)
        {
            throw Invalid("ServiceUrl", "must not contain a user name or password");
        }

        if (url.AbsolutePath != "/" || url.Query.Length > 0 || url.Fragment.Length > 0)
        {
            throw Invalid("ServiceUrl", "must be only scheme, host and port (no path, query or fragment)");
        }

        // Plain HTTP would send every photo and request unencrypted, so it is only accepted when the traffic never
        // leaves this computer: a local development or isolated test service.
        if (url.Scheme == Uri.UriSchemeHttp && !url.IsLoopback)
        {
            throw Invalid("ServiceUrl", "uses plain HTTP, which is only allowed for an endpoint on this computer (localhost or 127.0.0.1); use HTTPS");
        }

        return url;
    }

    private static bool ReadForcePathStyle(IConfiguration configuration)
    {
        var value = configuration[$"{Section}:ForcePathStyle"];

        if (value is null)
        {
            return false;
        }

        if (bool.TryParse(value.Trim(), out var result))
        {
            return result;
        }

        throw Invalid("ForcePathStyle", "must be true or false");
    }

    private static (string AccessKeyId, string SecretAccessKey) ReadCredentials(IConfiguration configuration)
    {
        var accessKeyId = configuration[$"{Section}:AccessKeyId"];
        var secretAccessKey = configuration[$"{Section}:SecretAccessKey"];

        if (accessKeyId is null && secretAccessKey is null)
        {
            throw new PhotoStorageConfigurationException(
                $"{Section}:AccessKeyId and {Section}:SecretAccessKey are not set. Set both (environment variables or user secrets).");
        }

        // Half a credential pair is always a mistake; it is never completed from anywhere else.
        if (accessKeyId is null || secretAccessKey is null)
        {
            throw new PhotoStorageConfigurationException(
                $"Only one of {Section}:AccessKeyId and {Section}:SecretAccessKey is set. Set both, or neither for another provider.");
        }

        // A space or line break is a copy mistake; a credential is never trimmed or changed.
        if (accessKeyId.Length is < 3 or > 128 || accessKeyId.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            throw Invalid("AccessKeyId", "is not a valid access key id (3 to 128 characters, no spaces)");
        }

        if (secretAccessKey.Length is < 8 or > 128 || secretAccessKey.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            throw Invalid("SecretAccessKey", "is not a valid secret access key (8 to 128 characters, no spaces)");
        }

        if (ComesFromAppSettingsFile(configuration, "AccessKeyId") || ComesFromAppSettingsFile(configuration, "SecretAccessKey"))
        {
            throw new PhotoStorageConfigurationException(
                $"S3 credentials must not be stored in an appsettings file. Use environment variables or user secrets.");
        }

        return (accessKeyId, secretAccessKey);
    }

    // True if an appsettings*.json file contains the setting (the committed configuration files). User secrets and
    // environment variables are other configuration sources and are allowed.
    private static bool ComesFromAppSettingsFile(IConfiguration configuration, string name)
    {
        if (configuration is not IConfigurationRoot root)
        {
            return false;
        }

        return root.Providers.OfType<JsonConfigurationProvider>().Any(provider =>
            Path.GetFileName(provider.Source.Path ?? "").StartsWith("appsettings", StringComparison.OrdinalIgnoreCase)
            && provider.TryGet($"{Section}:{name}", out _));
    }

    private static string Required(IConfiguration configuration, string name)
    {
        var value = configuration[$"{Section}:{name}"];

        if (value is null)
        {
            throw new PhotoStorageConfigurationException($"{Section}:{name} is not set, but {StorageProviderSettings.ConfigurationKey} is S3.");
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            throw new PhotoStorageConfigurationException($"{Section}:{name} is set but empty.");
        }

        return value;
    }

    private static PhotoStorageConfigurationException Invalid(string name, string problem)
    {
        return new PhotoStorageConfigurationException($"{Section}:{name} {problem}.");
    }
}
