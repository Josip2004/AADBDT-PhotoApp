using System.Text.RegularExpressions;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Microsoft.Extensions.Configuration.Json;

namespace PhotoApp.Api.Photos;

public sealed class S3StorageCreator : PhotoStorageCreator
{
    public const string Section = "Storage:S3";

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

    public sealed record Settings(string BucketName, string Region, Uri? ServiceUrl, bool ForcePathStyle, string AccessKeyId, string SecretAccessKey);

    protected override IPhotoStorage CreateStorage()
    {
        var settings = ReadSettings(_configuration);
        var client = CreateClient(settings);

        try
        {
            var storage = new S3PhotoStorage(client, settings.BucketName, _loggerFactory.CreateLogger<S3PhotoStorage>());
            _logger.LogInformation("S3 storage endpoint: {S3Endpoint}", DescribeEndpoint(settings));
            return storage;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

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

    public static AmazonS3Client CreateClient(Settings settings)
    {
        var config = new AmazonS3Config
        {
            ForcePathStyle = settings.ForcePathStyle,
            Timeout = RequestTimeout,
            MaxErrorRetry = MaxRetries,
            RetryMode = RequestRetryMode.Standard,
            DefaultConfigurationMode = DefaultConfigurationMode.Standard,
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

        return new AmazonS3Client(new BasicAWSCredentials(settings.AccessKeyId, settings.SecretAccessKey), config);
    }

    public static string DescribeEndpoint(Settings settings)
    {
        if (settings.ServiceUrl is null)
        {
            return "AWS (HTTPS)";
        }

        return settings.ServiceUrl.Scheme == Uri.UriSchemeHttps ? "custom endpoint (HTTPS)" : "custom endpoint on this computer (HTTP)";
    }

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

        if (accessKeyId is null || secretAccessKey is null)
        {
            throw new PhotoStorageConfigurationException(
                $"Only one of {Section}:AccessKeyId and {Section}:SecretAccessKey is set. Set both, or neither for another provider.");
        }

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
