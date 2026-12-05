#:sdk Microsoft.NET.Sdk.Web
#:project ../../backend/PhotoApp.Api/PhotoApp.Api.csproj
#:property NoWarn=NU1903
#:property PublishAot=false

// Step 9B.4: S3 configuration, the completed Factory Method and the S3 client's lifetime. NO database, NO S3 service,
// NO AWS account. Nothing here sends a request to S3: building a client sends nothing, and every client points to
// 127.0.0.1 or is never used.
//   Part 1  Storage:S3 settings: required values, bucket and region rules, ServiceUrl (HTTPS, HTTP only on loopback),
//           ForcePathStyle, the credential pair, credentials refused in appsettings files. No value in any message.
//   Part 2  Provider selection and the Factory Method with both creators; the resolved client configuration
//           (endpoint, region, retries, timeout, credentials) even when hostile AWS_* variables are set.
//   Part 3  Ownership: the storage owns its client and releases it once, however often Dispose is called.
//   Part 4  The real application (tests/output/api-build) with S3 settings. A harness-owned listener on 127.0.0.1
//           stands in for the database and one for S3, so the harness can SEE whether startup connects to either:
//           wrong settings must stop before any database connection, and valid S3 settings must not contact S3.
// AWS isolation: before anything else, every AWS_* variable is removed, AWS_CONFIG_FILE and
// AWS_SHARED_CREDENTIALS_FILE point to files that do not exist inside HARNESS_WORK, and EC2 metadata is disabled.
// Started by tests/scripts/run-tests.sh (suite "s3-config-harness"). Writes only inside HARNESS_WORK.
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Logging.Abstractions;
using PhotoApp.Api.Photos;

string work, apiDll;
try
{
    (work, apiDll) = ConfigHarnessGuard.Verify();
    AwsIsolation.Apply(work);
}
catch (HarnessGuardException error)
{
    Console.WriteLine($"REFUSED: {error.Message}");
    return 2;
}

int pass = 0, fail = 0;
void Check(string name, bool ok, string detail = "") { if (ok) pass++; else fail++; Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}{(!ok && detail != "" ? "  -> " + detail : "")}"); }
Exception? Catch(Action action) { try { action(); return null; } catch (Exception exception) { return exception; } }
async Task<Exception?> CatchAsync(Func<Task> action) { try { await action(); return null; } catch (Exception exception) { return exception; } }

// Synthetic values only. None of them may ever appear in a message or a log line.
const string Bucket = "photoapp-config-test";
const string KeyId = "SyntheticKeyId7f3a91";
const string Secret = "Synthetic-Secret-Value-7f3a91";
const string SecretLike = "Secret-Like-Value-7f3a91";
var logs = new CapturedLogs();

Dictionary<string, string?> Valid(string serviceUrl = "http://127.0.0.1:9") => new()
{
    ["Storage:Provider"] = "S3",
    ["Storage:S3:BucketName"] = Bucket,
    ["Storage:S3:Region"] = "us-east-1",
    ["Storage:S3:ServiceUrl"] = serviceUrl,
    ["Storage:S3:ForcePathStyle"] = "true",
    ["Storage:S3:AccessKeyId"] = KeyId,
    ["Storage:S3:SecretAccessKey"] = Secret,
};
IConfiguration Config(Dictionary<string, string?> values) => new ConfigurationBuilder().AddInMemoryCollection(values).Build();
Dictionary<string, string?> With(Dictionary<string, string?> values, string key, string? value)
{
    var copy = new Dictionary<string, string?>(values);
    if (value is null) copy.Remove(key); else copy[key] = value;
    return copy;
}
// A leak is a configured sensitive value: a key id or secret, or a configured endpoint. Every endpoint configured in
// this harness has a host with a port (127.0.0.1:..., localhost:..., [::1]:...) or a non-loopback host, so these are
// searched. The bare text "127.0.0.1" is NOT a leak: the plain-HTTP message names it as general guidance.
bool Leaks(string text) => new[] { KeyId, Secret, SecretLike, "127.0.0.1:", "localhost:", "[::1]", "s3.example", "192.168.", "ftp://" }
    .Any(v => text.Contains(v, StringComparison.OrdinalIgnoreCase));

// =====================================================================================
Console.WriteLine("== Part 1: Storage:S3 settings");

var settings = S3StorageCreator.ReadSettings(Config(Valid("http://127.0.0.1:5436")));
Check("complete settings are accepted and read exactly",
    settings is { BucketName: Bucket, Region: "us-east-1", ForcePathStyle: true, AccessKeyId: KeyId, SecretAccessKey: Secret } && settings.ServiceUrl?.AbsoluteUri == "http://127.0.0.1:5436/");
Check("without ServiceUrl and ForcePathStyle: the AWS endpoint of the region, virtual-hosted style",
    S3StorageCreator.ReadSettings(Config(With(With(Valid(), "Storage:S3:ServiceUrl", null), "Storage:S3:ForcePathStyle", null))) is { ServiceUrl: null, ForcePathStyle: false });

void Refused(string label, Dictionary<string, string?> values, string expected)
{
    var error = Catch(() => S3StorageCreator.ReadSettings(Config(values)));
    Check($"{label} -> PhotoStorageConfigurationException ('{expected}')", error is PhotoStorageConfigurationException { Message: var m } && m.Contains(expected), error?.Message ?? "no error");
    Check($"... {label}: the message repeats no configured value", error is not null && !Leaks(error.Message) && !error.Message.Contains(Bucket), error?.Message ?? "");
}

Refused("BucketName missing", With(Valid(), "Storage:S3:BucketName", null), "Storage:S3:BucketName is not set, but Storage:Provider is S3");
Refused("BucketName empty", With(Valid(), "Storage:S3:BucketName", " "), "Storage:S3:BucketName is set but empty");
foreach (var name in new[] { "ab", "Upper-Case", "bucket_name", "-starts-with-hyphen", "ends-with-hyphen-", "two..dots", "dot.-hyphen", "192.168.10.20", "xn--reserved", "reserved-s3alias", new string('a', 64), "has space", "bucket/key", SecretLike.ToLowerInvariant() + "/x" })
{
    Refused($"BucketName '{name}'", With(Valid(), "Storage:S3:BucketName", name), "Storage:S3:BucketName is not a valid S3 bucket name");
}
foreach (var name in new[] { "abc", "photoapp-regression-test", "my.bucket.1", new string('a', 63), "0numbers1" })
{
    Check($"BucketName '{(name.Length > 20 ? name[..20] + "..." : name)}' is accepted", S3StorageCreator.IsValidBucketName(name));
}
Refused("Region missing", With(Valid(), "Storage:S3:Region", null), "Storage:S3:Region is not set");
Refused("Region empty", With(Valid(), "Storage:S3:Region", ""), "Storage:S3:Region is set but empty");
foreach (var region in new[] { "EU-CENTRAL-1", "eu_central_1", "central", "eu-central", "us-east-1;x", "eu-central-1/" + SecretLike })
{
    Refused($"Region '{region}'", With(Valid(), "Storage:S3:Region", region), "Storage:S3:Region is not a valid region name");
}
foreach (var region in new[] { "eu-central-1", "us-east-1", "us-gov-west-1", "ap-southeast-2" })
{
    Check($"Region '{region}' is accepted", Catch(() => S3StorageCreator.ReadSettings(Config(With(Valid(), "Storage:S3:Region", region)))) is null);
}
Refused("ServiceUrl empty", With(Valid(), "Storage:S3:ServiceUrl", " "), "Storage:S3:ServiceUrl is set but empty");
Refused("ServiceUrl not a URL", With(Valid(), "Storage:S3:ServiceUrl", "not a url " + SecretLike), "Storage:S3:ServiceUrl must be an absolute http or https address");
Refused("ServiceUrl ftp://", With(Valid(), "Storage:S3:ServiceUrl", "ftp://127.0.0.1:21"), "Storage:S3:ServiceUrl must be an absolute http or https address");
Refused("ServiceUrl with user and password", With(Valid(), "Storage:S3:ServiceUrl", $"https://user:{SecretLike}@s3.example.com"), "Storage:S3:ServiceUrl must not contain a user name or password");
Refused("ServiceUrl with a path", With(Valid(), "Storage:S3:ServiceUrl", "http://127.0.0.1:5436/bucket"), "Storage:S3:ServiceUrl must be only scheme, host and port");
Refused("ServiceUrl with a query", With(Valid(), "Storage:S3:ServiceUrl", $"https://s3.example.com/?token={SecretLike}"), "Storage:S3:ServiceUrl must be only scheme, host and port");
Refused("plain HTTP to another computer (name)", With(Valid(), "Storage:S3:ServiceUrl", "http://s3.example.com"), "Storage:S3:ServiceUrl uses plain HTTP");
Refused("plain HTTP to another computer (LAN address)", With(Valid(), "Storage:S3:ServiceUrl", "http://192.168.1.10:9000"), "Storage:S3:ServiceUrl uses plain HTTP");
Check("the plain-HTTP message names only the general rule (localhost or 127.0.0.1), never the configured host or port",
    Catch(() => S3StorageCreator.ReadSettings(Config(With(Valid(), "Storage:S3:ServiceUrl", "http://192.168.1.10:9000"))))?.Message is { } httpMessage
    && httpMessage.Contains("(localhost or 127.0.0.1)") && !httpMessage.Contains("192.168") && !httpMessage.Contains("9000"));
foreach (var url in new[] { "https://s3.example.com", "https://s3.example.com:8443", "http://localhost:5436", "http://127.0.0.1:5436", "http://[::1]:5436" })
{
    Check($"ServiceUrl '{url}' is accepted (HTTPS anywhere, HTTP only on this computer)", Catch(() => S3StorageCreator.ReadSettings(Config(With(Valid(), "Storage:S3:ServiceUrl", url)))) is null);
}
Refused("ForcePathStyle 'yes'", With(Valid(), "Storage:S3:ForcePathStyle", "yes"), "Storage:S3:ForcePathStyle must be true or false");
Refused("ForcePathStyle '1'", With(Valid(), "Storage:S3:ForcePathStyle", "1"), "Storage:S3:ForcePathStyle must be true or false");
Check("ForcePathStyle ' FALSE ' is read as false", S3StorageCreator.ReadSettings(Config(With(Valid(), "Storage:S3:ForcePathStyle", " FALSE "))).ForcePathStyle == false);
Refused("no credentials at all", With(With(Valid(), "Storage:S3:AccessKeyId", null), "Storage:S3:SecretAccessKey", null), "Storage:S3:AccessKeyId and Storage:S3:SecretAccessKey are not set");
Refused("only AccessKeyId (half a pair)", With(Valid(), "Storage:S3:SecretAccessKey", null), "Only one of Storage:S3:AccessKeyId and Storage:S3:SecretAccessKey is set");
Refused("only SecretAccessKey (half a pair)", With(Valid(), "Storage:S3:AccessKeyId", null), "Only one of Storage:S3:AccessKeyId and Storage:S3:SecretAccessKey is set");
Refused("AccessKeyId empty", With(Valid(), "Storage:S3:AccessKeyId", ""), "Storage:S3:AccessKeyId is not a valid access key id");
Refused("AccessKeyId with a space", With(Valid(), "Storage:S3:AccessKeyId", KeyId + " "), "Storage:S3:AccessKeyId is not a valid access key id");
Refused("SecretAccessKey too short", With(Valid(), "Storage:S3:SecretAccessKey", "short"), "Storage:S3:SecretAccessKey is not a valid secret access key");
Refused("SecretAccessKey with a line break", With(Valid(), "Storage:S3:SecretAccessKey", Secret + "\n"), "Storage:S3:SecretAccessKey is not a valid secret access key");

// Credentials in a committed appsettings file are refused, even when an environment variable overrides them.
var jsonRoot = Path.Combine(work, "appsettings-credentials");
Directory.CreateDirectory(jsonRoot);
File.WriteAllText(Path.Combine(jsonRoot, "appsettings.json"),
    $$"""{ "Storage": { "Provider": "S3", "S3": { "BucketName": "{{Bucket}}", "Region": "us-east-1", "AccessKeyId": "{{KeyId}}", "SecretAccessKey": "{{SecretLike}}" } } }""");
IConfiguration JsonAndEnvironment() => WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = jsonRoot, EnvironmentName = "Production" }).Configuration;
var fromJson = Catch(() => S3StorageCreator.ReadSettings(JsonAndEnvironment()));
Check("credentials in appsettings.json -> refused ('must not be stored in an appsettings file')",
    fromJson is PhotoStorageConfigurationException { Message: var jm } && jm.Contains("must not be stored in an appsettings file") && !Leaks(jm), fromJson?.Message ?? "no error");
Environment.SetEnvironmentVariable("Storage__S3__SecretAccessKey", Secret);
try
{
    var overridden = Catch(() => S3StorageCreator.ReadSettings(JsonAndEnvironment()));
    Check("... still refused when an environment variable overrides the value from the file", overridden is PhotoStorageConfigurationException { Message: var om } && om.Contains("appsettings"), overridden?.Message ?? "no error");
}
finally
{
    Environment.SetEnvironmentVariable("Storage__S3__SecretAccessKey", null);
}
File.WriteAllText(Path.Combine(jsonRoot, "appsettings.json"), $$"""{ "Storage": { "Provider": "S3", "S3": { "BucketName": "{{Bucket}}", "Region": "us-east-1" } } }""");
Environment.SetEnvironmentVariable("Storage__S3__AccessKeyId", KeyId);
Environment.SetEnvironmentVariable("Storage__S3__SecretAccessKey", Secret);
try
{
    Check("credentials from environment variables, the rest from appsettings.json -> accepted",
        Catch(() => S3StorageCreator.ReadSettings(JsonAndEnvironment())) is null);
}
finally
{
    Environment.SetEnvironmentVariable("Storage__S3__AccessKeyId", null);
    Environment.SetEnvironmentVariable("Storage__S3__SecretAccessKey", null);
}

// =====================================================================================
Console.WriteLine("\n== Part 2: provider selection, the Factory Method and the resolved S3 client");

// Hostile AWS settings for this part: if the SDK used any of them, the checks below would see it.
var hostile = new Dictionary<string, string>
{
    ["AWS_ENDPOINT_URL"] = "http://127.0.0.2:9", ["AWS_ENDPOINT_URL_S3"] = "http://127.0.0.3:9", ["AWS_REGION"] = "ap-south-1",
    ["AWS_DEFAULT_REGION"] = "ap-south-1", ["AWS_MAX_ATTEMPTS"] = "9", ["AWS_RETRY_MODE"] = "adaptive",
    ["AWS_ACCESS_KEY_ID"] = "HostileKeyIdNotToUse", ["AWS_SECRET_ACCESS_KEY"] = "Hostile-Secret-Not-To-Use", ["AWS_PROFILE"] = "hostile-profile",
};
foreach (var (key, value) in hostile) Environment.SetEnvironmentVariable(key, value);

WebApplicationBuilder NewBuilder(Dictionary<string, string?> values)
{
    var root = Path.Combine(work, "builder-" + Guid.NewGuid().ToString("N")[..8]);
    Directory.CreateDirectory(root);
    var b = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = root, EnvironmentName = "Production" });
    b.Configuration.Sources.Clear();
    b.Configuration.AddInMemoryCollection(values);
    b.Logging.ClearProviders();
    b.Logging.AddProvider(logs);
    return b;
}
IAmazonS3 ClientOf(IPhotoStorage storage) => (IAmazonS3)typeof(S3PhotoStorage).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(storage)!;
string? CredentialKeyId(IAmazonS3 client)
{
    // The credentials the client signs with (found by type, so the check does not depend on an SDK field name).
    for (var type = client.GetType(); type is not null; type = type.BaseType)
    {
        foreach (var member in type.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).Where(f => typeof(AWSCredentials).IsAssignableFrom(f.FieldType)))
        {
            if (member.GetValue(client) is AWSCredentials c) return c.GetCredentials().AccessKey;
        }
        foreach (var member in type.GetProperties(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).Where(p => typeof(AWSCredentials).IsAssignableFrom(p.PropertyType) && p.GetIndexParameters().Length == 0))
        {
            if (member.GetValue(client) is AWSCredentials c) return c.GetCredentials().AccessKey;
        }
    }
    return null;
}
string Endpoint(IAmazonS3 client) => ((AmazonS3Client)client).DetermineServiceOperationEndpoint(new GetObjectRequest { BucketName = Bucket, Key = "probe.jpg" }).URL;

var s3Builder = NewBuilder(Valid("http://127.0.0.1:5436"));
s3Builder.Services.AddPhotoStorage(s3Builder.Configuration);
var storageTypes = new[] { typeof(IPhotoStorage), typeof(IPhotoFileReader), typeof(IPhotoFileWriter), typeof(IPhotoFileDeleter) };
Check("S3: the registered creator is S3StorageCreator (singleton)",
    s3Builder.Services.Single(d => d.ServiceType == typeof(PhotoStorageCreator)) is { ImplementationType: var t, Lifetime: ServiceLifetime.Singleton } && t == typeof(S3StorageCreator));
Check("S3: the concrete S3PhotoStorage and the S3 client are not registered (nobody can depend on them directly)",
    !s3Builder.Services.Any(d => d.ServiceType == typeof(S3PhotoStorage) || d.ServiceType == typeof(IAmazonS3) || d.ServiceType == typeof(AmazonS3Client)));
Check("S3: IPhotoStorage and its three parts are singletons", storageTypes.All(type => s3Builder.Services.Single(d => d.ServiceType == type).Lifetime == ServiceLifetime.Singleton));
logs.Clear();
var s3App = s3Builder.Build();
Check("S3: building the application creates no storage yet (nothing logged)", logs.Count(m => m.Contains("Photo storage provider") || m.Contains("S3 storage endpoint")) == 0);
var s3Storage = s3App.Services.GetRequiredService<IPhotoStorage>();
Check("S3: the product is an S3PhotoStorage", s3Storage is S3PhotoStorage);
Check("S3: reader, writer, deleter and IPhotoStorage are the SAME object",
    storageTypes.All(type => ReferenceEquals(s3Storage, s3App.Services.GetRequiredService(type))));
Check("S3: created once; logged 'Photo storage provider: S3' and 'S3 storage endpoint: custom endpoint on this computer (HTTP)' once each",
    logs.Count(m => m == "Photo storage provider: S3") == 1 && logs.Count(m => m == "S3 storage endpoint: custom endpoint on this computer (HTTP)") == 1);
Check("S3: no log line contains the bucket, the endpoint address, the key id or the secret", !logs.Any(m => Leaks(m) || m.Contains(Bucket)));

var client = ClientOf(s3Storage);
var config = (AmazonS3Config)client.Config;
Check("resolved client: the configured endpoint exactly (path style), not AWS_ENDPOINT_URL / AWS_ENDPOINT_URL_S3",
    Endpoint(client).StartsWith("http://127.0.0.1:5436/" + Bucket, StringComparison.Ordinal), Endpoint(client));
Check("resolved client: ServiceURL, signing region us-east-1 (not AWS_REGION), ForcePathStyle, IgnoreConfiguredEndpointUrls",
    config.ServiceURL == "http://127.0.0.1:5436/" && config.AuthenticationRegion == "us-east-1" && config.ForcePathStyle && config.IgnoreConfiguredEndpointUrls,
    $"{config.ServiceURL} {config.AuthenticationRegion} {config.ForcePathStyle}");
Check("resolved client: bounded waiting - timeout 60 s, at most 2 retries, standard retry mode (not AWS_MAX_ATTEMPTS / AWS_RETRY_MODE)",
    config.Timeout == TimeSpan.FromSeconds(60) && config.MaxErrorRetry == 2 && config.RetryMode == RequestRetryMode.Standard, $"{config.Timeout} {config.MaxErrorRetry} {config.RetryMode}");
Check("resolved client: signs with the configured key id, not AWS_ACCESS_KEY_ID or a profile", CredentialKeyId(client) == KeyId, CredentialKeyId(client) ?? "credentials not found");

var awsSettings = S3StorageCreator.ReadSettings(Config(With(With(Valid(), "Storage:S3:ServiceUrl", null), "Storage:S3:Region", "eu-central-1")));
using (var awsClient = S3StorageCreator.CreateClient(awsSettings))
{
    Check("AWS (no ServiceUrl): the resolved endpoint is HTTPS in eu-central-1 (not AWS_REGION, not an endpoint variable)",
        Endpoint(awsClient).StartsWith("https://", StringComparison.Ordinal) && Endpoint(awsClient).Contains("eu-central-1") && awsClient.Config.RegionEndpoint?.SystemName == "eu-central-1",
        Endpoint(awsClient));
    Check("AWS: the startup log describes it as 'AWS (HTTPS)'", S3StorageCreator.DescribeEndpoint(awsSettings) == "AWS (HTTPS)");
}
Check("HTTPS custom endpoint: described as 'custom endpoint (HTTPS)'",
    S3StorageCreator.DescribeEndpoint(S3StorageCreator.ReadSettings(Config(With(Valid(), "Storage:S3:ServiceUrl", "https://s3.example.com")))) == "custom endpoint (HTTPS)");

// The Factory Method with both concrete creators, used only through the abstract creator.
var creatorEnv = new FakeEnvironment(Path.Combine(work, "creators"));
Directory.CreateDirectory(creatorEnv.ContentRootPath);
using (var loggerFactory = LoggerFactory.Create(l => l.AddProvider(logs)))
{
    var creators = new (PhotoStorageCreator Creator, Type Product, string Name)[]
    {
        (new LocalStorageCreator(Config(new() { ["PhotoStorage:RootPath"] = "store" }), creatorEnv, loggerFactory), typeof(LocalPhotoStorage), "Local"),
        (new S3StorageCreator(Config(Valid()), loggerFactory), typeof(S3PhotoStorage), "S3"),
    };
    foreach (var (creator, product, name) in creators)
    {
        var first = creator.CreateConfiguredStorage();
        var second = creator.CreateConfiguredStorage();
        Check($"Factory Method: {creator.GetType().Name} used as a PhotoStorageCreator returns a {product.Name} (ProviderName '{name}')",
            first.GetType() == product && creator.ProviderName == name);
        Check($"Factory Method: {creator.GetType().Name} creates a new product per call (dependency injection keeps only one)", !ReferenceEquals(first, second));
        (first as IDisposable)?.Dispose();
        (second as IDisposable)?.Dispose();
    }
    Check("Factory Method: both concrete creators are sealed, derive from the abstract PhotoStorageCreator and override CreateStorage",
        new[] { typeof(LocalStorageCreator), typeof(S3StorageCreator) }.All(type => type.IsSealed && type.BaseType == typeof(PhotoStorageCreator)
            && type.GetMethod("CreateStorage", BindingFlags.Instance | BindingFlags.NonPublic)?.DeclaringType == type));
    Check("Factory Method: both products implement IPhotoStorage; S3PhotoStorage is also IDisposable (it owns a client)",
        typeof(IPhotoStorage).IsAssignableFrom(typeof(LocalPhotoStorage)) && typeof(IPhotoStorage).IsAssignableFrom(typeof(S3PhotoStorage)) && typeof(IDisposable).IsAssignableFrom(typeof(S3PhotoStorage)));
}

// Local needs no S3 settings, and wrong S3 settings do not matter while Local is selected.
foreach (var (label, values) in new (string, Dictionary<string, string?>)[]
{
    ("Local without any S3 settings", new() { ["Storage:Provider"] = "Local" }),
    ("Local with a broken Storage:S3 section", new() { ["Storage:Provider"] = "Local", ["Storage:S3:BucketName"] = "Bad_Bucket", ["Storage:S3:ServiceUrl"] = "http://192.168.1.10", ["Storage:S3:AccessKeyId"] = KeyId }),
})
{
    var b = NewBuilder(values);
    b.Services.AddPhotoStorage(b.Configuration);
    var app = b.Build();
    Check($"{label}: the storage is a LocalPhotoStorage, no error", Catch(() => app.Services.GetRequiredService<IPhotoStorage>()) is null && app.Services.GetRequiredService<IPhotoStorage>() is LocalPhotoStorage);
    await app.DisposeAsync();
}

// Invalid S3 settings stop when the storage is created and never fall back to Local.
foreach (var (label, values, expected) in new (string, Dictionary<string, string?>, string)[]
{
    ("S3 with half a credential pair", With(Valid(), "Storage:S3:SecretAccessKey", null), "Only one of"),
    ("S3 with plain HTTP to another computer", With(Valid(), "Storage:S3:ServiceUrl", "http://192.168.1.10:9000"), "uses plain HTTP"),
    ("S3 without a bucket", With(Valid(), "Storage:S3:BucketName", null), "Storage:S3:BucketName is not set"),
})
{
    logs.Clear();
    var b = NewBuilder(values);
    b.Services.AddPhotoStorage(b.Configuration);
    var app = b.Build();
    var error = Catch(() => app.Services.GetRequiredService<IPhotoStorage>());
    Check($"{label}: stops with PhotoStorageConfigurationException ('{expected}')", error is PhotoStorageConfigurationException { Message: var m } && m.Contains(expected), error?.Message ?? "no error");
    Check($"{label}: no storage was activated (no Local fallback, no provider log line), nothing leaked", logs.Count(m => m.Contains("Photo storage provider")) == 0 && !logs.Any(Leaks));
    await app.DisposeAsync();
}

foreach (var key in hostile.Keys) Environment.SetEnvironmentVariable(key, null);

// =====================================================================================
Console.WriteLine("\n== Part 3: the storage owns its client and releases it exactly once");

var counting = new CountingClient();
var owned = new S3PhotoStorage(counting, Bucket, NullLogger<S3PhotoStorage>.Instance);
owned.Dispose(); owned.Dispose(); owned.Dispose(); owned.Dispose();
Check("Dispose called four times: the client was disposed exactly once", counting.Disposals == 1, $"{counting.Disposals}");
Check("after Dispose, read, save and delete throw ObjectDisposedException and send nothing",
    await CatchAsync(() => owned.OpenReadAsync("a.jpg")) is ObjectDisposedException && await CatchAsync(() => owned.SaveAsync("a.jpg", new MemoryStream([1]), "image/jpeg")) is ObjectDisposedException
    && await CatchAsync(() => owned.DeleteAsync("a.jpg")) is ObjectDisposedException && counting.Requests == 0);

// Through the real DI registrations: the four registrations share one storage; stopping the application releases the
// client once. A test creator (a third concrete creator) hands the storage a counting client.
var diClient = new CountingClient();
var diBuilder = NewBuilder(new() { ["Storage:Provider"] = "Local" });
diBuilder.Services.AddPhotoStorage(diBuilder.Configuration);
diBuilder.Services.AddSingleton<PhotoStorageCreator>(new CountingS3Creator(diClient));
var diApp = diBuilder.Build();
var diStorage = diApp.Services.GetRequiredService<IPhotoStorage>();
Check("DI: all four interfaces resolve to the one S3PhotoStorage", diStorage is S3PhotoStorage && storageTypes.All(type => ReferenceEquals(diStorage, diApp.Services.GetRequiredService(type))));
await diApp.DisposeAsync();
Check("DI: stopping the application released the client exactly once (the container may dispose the storage several times)", diClient.Disposals == 1, $"{diClient.Disposals}");

// The real creator: after the application stops, its storage refuses work (its real client was released).
var realApp = NewBuilder(Valid());
realApp.Services.AddPhotoStorage(realApp.Configuration);
var realBuilt = realApp.Build();
var realStorage = realBuilt.Services.GetRequiredService<IPhotoStorage>();
await realBuilt.DisposeAsync();
Check("real S3StorageCreator: after the application stopped, the storage throws ObjectDisposedException", await CatchAsync(() => realStorage.OpenReadAsync("a.jpg")) is ObjectDisposedException);

// A failure while the product is being built is a clear startup error (the creator then releases the client; code inspection).
using (var failingLoggers = new FailingLoggerFactory(typeof(S3PhotoStorage).FullName!))
{
    var error = Catch(() => new S3StorageCreator(Config(Valid()), failingLoggers).CreateConfiguredStorage());
    Check("a failure while the storage is created -> PhotoStorageConfigurationException 'The S3 photo storage could not be set up.'",
        error is PhotoStorageConfigurationException { Message: "The S3 photo storage could not be set up." }, error?.Message ?? "no error");
}

// =====================================================================================
Console.WriteLine("\n== Part 4: the real application with S3 settings (harness-owned listeners stand in for the database and S3)");

using var fakeDatabase = new CountingListener();
using var fakeS3 = new CountingListener();

(int ExitCode, string Output, bool Listened) StartApi(string name, Dictionary<string, string> extra)
{
    var folder = Path.Combine(work, "process-" + name);
    Directory.CreateDirectory(folder);
    var start = new ProcessStartInfo("dotnet") { WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
    start.ArgumentList.Add(apiDll);
    start.ArgumentList.Add("--urls");
    start.ArgumentList.Add("http://127.0.0.1:0");
    foreach (var key in start.Environment.Keys.ToList())
    {
        if (new[] { "Storage__", "PhotoStorage__", "PhotoUpload__", "AWS_", "ASPNETCORE_", "DOTNET_ENVIRONMENT", "ConnectionStrings__", "ExternalAuth__" }
            .Any(prefix => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
        {
            start.Environment.Remove(key);
        }
    }
    // Production: no user secrets and no .env file. The database "server" is the harness's own listener, which accepts
    // a connection and never answers, so the application can never reach a real database.
    start.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
    start.Environment["ConnectionStrings__PhotoApp"] = $"Host=127.0.0.1;Port={fakeDatabase.Port};Database=s3_config_none;Username=none;Password=none;Timeout=3";
    start.Environment["POSTGRES_DB"] = start.Environment["POSTGRES_USER"] = start.Environment["POSTGRES_PASSWORD"] = "guard_not_real";
    start.Environment["ExternalAuth__Enabled"] = "false";
    start.Environment["PhotoStorage__RootPath"] = Path.Combine(folder, "uploads");
    start.Environment["PhotoUpload__TempPath"] = Path.Combine(folder, "upload-temp");
    foreach (var (key, value) in AwsIsolation.ChildEnvironment(work)) start.Environment[key] = value;
    foreach (var (key, value) in extra) start.Environment[key] = value;

    using var process = Process.Start(start)!;
    var stdout = process.StandardOutput.ReadToEndAsync();
    var stderr = process.StandardError.ReadToEndAsync();
    if (!process.WaitForExit(60_000))
    {
        process.Kill(entireProcessTree: true);   // only the process this harness started
        process.WaitForExit();
    }
    var output = stdout.Result + stderr.Result;
    // Kept for inspection, with the synthetic credentials replaced (the checks below use the original output).
    File.WriteAllText(Path.Combine(folder, "process-output.txt"),
        output.Replace(KeyId, "[SYNTHETIC-KEY-ID]").Replace(Secret, "[SYNTHETIC-SECRET]").Replace(SecretLike, "[SECRET-LIKE]"));
    return (process.HasExited ? process.ExitCode : -1, output, output.Contains("Now listening"));
}
Dictionary<string, string> S3Env(string? serviceUrl = null) => new()
{
    ["Storage__Provider"] = "S3", ["Storage__S3__BucketName"] = Bucket, ["Storage__S3__Region"] = "us-east-1",
    ["Storage__S3__ServiceUrl"] = serviceUrl ?? $"http://127.0.0.1:{fakeS3.Port}", ["Storage__S3__ForcePathStyle"] = "true",
    ["Storage__S3__AccessKeyId"] = KeyId, ["Storage__S3__SecretAccessKey"] = Secret,
};
Dictionary<string, string> Without(Dictionary<string, string> values, string key) { var copy = new Dictionary<string, string>(values); copy.Remove(key); return copy; }

foreach (var (name, extra, expected) in new (string, Dictionary<string, string>, string)[]
{
    ("s3-no-bucket", Without(S3Env(), "Storage__S3__BucketName"), "Storage:S3:BucketName is not set"),
    ("s3-half-credentials", Without(S3Env(), "Storage__S3__SecretAccessKey"), "Only one of Storage:S3:AccessKeyId and Storage:S3:SecretAccessKey is set"),
    ("s3-http-remote", S3Env("http://192.168.1.10:9000"), "Storage:S3:ServiceUrl uses plain HTTP"),
    ("s3-bad-secret", new Dictionary<string, string>(S3Env()) { ["Storage__S3__SecretAccessKey"] = SecretLike + " x" }, "Storage:S3:SecretAccessKey is not a valid secret access key"),
    ("local-root-is-file", new() { ["Storage__Provider"] = "Local", ["PhotoStorage__RootPath"] = apiDll }, "PhotoStorage:RootPath must be a folder"),
})
{
    var dbBefore = fakeDatabase.Connections;
    var s3Before = fakeS3.Connections;
    var r = StartApi(name, extra);
    Check($"application with {name}: stops at startup (exit code not 0, never listened)", r.ExitCode != 0 && !r.Listened, $"exit {r.ExitCode}");
    Check($"application with {name}: the output names the problem ('{expected}')", r.Output.Contains(expected), r.Output.Length > 300 ? r.Output[..300] : r.Output);
    Check($"application with {name}: the output contains no key id, secret, bucket or endpoint address", !Leaks(r.Output) && !r.Output.Contains(Bucket),
        string.Join(" | ", new[] { "127.0.0.1:", "localhost:", "[::1]", "s3.example", "192.168.", "ftp://", Bucket }.Where(v => r.Output.Contains(v, StringComparison.OrdinalIgnoreCase)))
        + (new[] { KeyId, Secret, SecretLike }.Any(v => r.Output.Contains(v)) ? " | a synthetic credential" : "") + $" (sanitized output: process-{name}{Path.DirectorySeparatorChar}process-output.txt)");
    Check($"application with {name}: no storage was activated (no 'Photo storage provider' line, no Local fallback)", !r.Output.Contains("Photo storage provider"));
    Check($"application with {name}: RUNTIME - no connection to the database was attempted, and none to S3",
        fakeDatabase.Connections == dbBefore && fakeS3.Connections == s3Before, $"database {fakeDatabase.Connections - dbBefore}, S3 {fakeS3.Connections - s3Before}");
}

var good = StartApi("s3-valid", S3Env());
var goodDb = fakeDatabase.Connections;
Check("application with valid S3 settings: logs 'Photo storage provider: S3' and 'S3 storage endpoint: custom endpoint on this computer (HTTP)'",
    good.Output.Contains("Photo storage provider: S3") && good.Output.Contains("S3 storage endpoint: custom endpoint on this computer (HTTP)"), good.Output.Length > 400 ? good.Output[..400] : good.Output);
// (The database error may name 127.0.0.1 and the database stand-in's port; the S3 endpoint must not appear.)
Check("... the output contains no key id, secret, bucket name or S3 endpoint address",
    !new[] { KeyId, Secret, Bucket, $"127.0.0.1:{fakeS3.Port}" }.Any(v => good.Output.Contains(v, StringComparison.OrdinalIgnoreCase)));
Check("... RUNTIME - startup did not contact S3 (the S3 stand-in received no connection)", fakeS3.Connections == 0, $"{fakeS3.Connections}");
Check("... the storage check passed and startup went on to the database (the stand-in saw a connection), then stopped before listening",
    goodDb > 0 && good.ExitCode != 0 && !good.Listened && !good.Output.Contains("PhotoStorageConfigurationException"), $"database connections {goodDb}, exit {good.ExitCode}");
Check("... nothing was written (no uploads or temp folder)",
    !Directory.Exists(Path.Combine(work, "process-s3-valid", "uploads")) && !Directory.Exists(Path.Combine(work, "process-s3-valid", "upload-temp")));

var localWithBrokenS3 = StartApi("local-broken-s3", new() { ["Storage__Provider"] = "Local", ["Storage__S3__BucketName"] = "Bad_Bucket", ["Storage__S3__AccessKeyId"] = KeyId });
Check("application with Local and a broken Storage:S3 section: logs 'Photo storage provider: Local', no S3 error",
    localWithBrokenS3.Output.Contains("Photo storage provider: Local") && !localWithBrokenS3.Output.Contains("Storage:S3"), localWithBrokenS3.Output.Length > 300 ? localWithBrokenS3.Output[..300] : localWithBrokenS3.Output);

Console.WriteLine($"\n{pass} passed, {fail} failed");
return fail == 0 ? 0 : 1;

// ---------------------------------------------------------------------------------------------------------------------

// An S3 client that is never used for a request: it counts requests (there must be none) and disposals.
class CountingClient() : AmazonS3Client(new BasicAWSCredentials("SyntheticKeyId7f3a91", "Synthetic-Secret-Value-7f3a91"),
    new AmazonS3Config { ServiceURL = "http://127.0.0.1:9", ForcePathStyle = true, AuthenticationRegion = "us-east-1", MaxErrorRetry = 0, IgnoreConfiguredEndpointUrls = true })
{
    public int Disposals;
    public int Requests;
    protected override void Dispose(bool disposing) { if (disposing) Interlocked.Increment(ref Disposals); base.Dispose(disposing); }
    public override Task<GetObjectResponse> GetObjectAsync(GetObjectRequest request, CancellationToken cancellationToken = default) { Requests++; throw new InvalidOperationException("no requests in this test"); }
    public override Task<PutObjectResponse> PutObjectAsync(PutObjectRequest request, CancellationToken cancellationToken = default) { Requests++; throw new InvalidOperationException("no requests in this test"); }
    public override Task<DeleteObjectResponse> DeleteObjectAsync(DeleteObjectRequest request, CancellationToken cancellationToken = default) { Requests++; throw new InvalidOperationException("no requests in this test"); }
}

// A third concrete creator, only for this test: shows that the DI wiring works with any creator, and counts disposals.
sealed class CountingS3Creator(CountingClient client) : PhotoStorageCreator(NullLogger<PhotoStorageCreator>.Instance)
{
    public override string ProviderName => "S3";
    protected override IPhotoStorage CreateStorage() => new S3PhotoStorage(client, "photoapp-config-test", NullLogger<S3PhotoStorage>.Instance);
}

// Fails when a logger of the given category is requested, to simulate a failure in the middle of creating the storage.
sealed class FailingLoggerFactory(string failingCategory) : ILoggerFactory
{
    public ILogger CreateLogger(string categoryName) =>
        categoryName == failingCategory ? throw new InvalidOperationException("simulated failure while creating the storage") : NullLogger.Instance;
    public void AddProvider(ILoggerProvider provider) { }
    public void Dispose() { }
}

// A listener on 127.0.0.1 owned by this harness. It accepts connections, counts them and never answers.
sealed class CountingListener : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly List<TcpClient> _accepted = new();
    private int _connections;
    public CountingListener() { _listener.Start(); _ = AcceptLoop(); }
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public int Connections => Volatile.Read(ref _connections);
    private async Task AcceptLoop()
    {
        try { while (true) { var c = await _listener.AcceptTcpClientAsync(); Interlocked.Increment(ref _connections); lock (_accepted) _accepted.Add(c); } }
        catch (Exception) { /* stopped */ }
    }
    public void Dispose() { _listener.Stop(); lock (_accepted) foreach (var c in _accepted) c.Dispose(); }
}

class FakeEnvironment(string contentRoot) : IWebHostEnvironment
{
    public string ContentRootPath { get; set; } = contentRoot;
    public string EnvironmentName { get; set; } = "Production";
    public string ApplicationName { get; set; } = "PhotoApp.Api";
    public string WebRootPath { get; set; } = contentRoot;
    public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
    public Microsoft.Extensions.FileProviders.IFileProvider WebRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
}

class CapturedLogs : ILoggerProvider
{
    private readonly List<string> _messages = new();
    public void Clear() { lock (_messages) _messages.Clear(); }
    public int Count(Func<string, bool> match) { lock (_messages) return _messages.Count(match); }
    public bool Any(Func<string, bool> match) { lock (_messages) return _messages.Any(match); }
    public ILogger CreateLogger(string categoryName) => new Logger(this);
    public void Dispose() { }
    private sealed class Logger(CapturedLogs owner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Debug;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) lock (owner._messages) owner._messages.Add(formatter(state, exception) + (exception is null ? "" : " | " + exception));
        }
    }
}

class HarnessGuardException(string message) : Exception(message);

// No AWS configuration of this computer may be used: no AWS_* variables, no shared config or credentials file
// (both point to files that do not exist inside the work folder), no EC2 instance metadata.
static class AwsIsolation
{
    public static Dictionary<string, string> ChildEnvironment(string work) => new()
    {
        ["AWS_CONFIG_FILE"] = Path.Combine(work, "no-aws-config"),
        ["AWS_SHARED_CREDENTIALS_FILE"] = Path.Combine(work, "no-aws-credentials"),
        ["AWS_EC2_METADATA_DISABLED"] = "true",
    };

    public static void Apply(string work)
    {
        foreach (var key in Environment.GetEnvironmentVariables().Keys.Cast<string>().Where(k => k.StartsWith("AWS_", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            Environment.SetEnvironmentVariable(key, null);
        }
        foreach (var (key, value) in ChildEnvironment(work)) Environment.SetEnvironmentVariable(key, value);
        if (File.Exists(Path.Combine(work, "no-aws-config")) || File.Exists(Path.Combine(work, "no-aws-credentials")))
        {
            throw new HarnessGuardException("the isolated AWS config paths must not exist");
        }
        Amazon.AWSConfigs.AWSProfilesLocation = Path.Combine(work, "no-aws-credentials");
    }
}

static class ConfigHarnessGuard
{
    static string Need(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : throw new HarnessGuardException($"{name} is missing");

    static void Require(bool ok, string reason) { if (!ok) throw new HarnessGuardException(reason); }

    public static (string Work, string ApiDll) Verify()
    {
        var outputDir = Path.GetFullPath(Need("TEST_OUTPUT_DIR")).TrimEnd(Path.DirectorySeparatorChar);
        Require(Path.GetFileName(outputDir) == "output" && Path.GetFileName(Path.GetDirectoryName(outputDir)) == "tests", "TEST_OUTPUT_DIR must be the tests/output folder");
        Require(Directory.Exists(outputDir) && !File.GetAttributes(outputDir).HasFlag(FileAttributes.ReparsePoint), "TEST_OUTPUT_DIR must be a real folder");

        var work = Path.GetFullPath(Need("HARNESS_WORK")).TrimEnd(Path.DirectorySeparatorChar);
        var rel = Path.GetRelativePath(outputDir, work);
        Require(rel != "." && !rel.StartsWith("..") && !Path.IsPathRooted(rel), $"path is outside {outputDir}: {work}");
        var current = outputDir;
        foreach (var part in rel.Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, part);
            Require(Path.Exists(current), $"HARNESS_WORK does not exist: {work}");
            Require(!File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint), $"path contains a symbolic link or junction: {current}");
        }
        Require(!Directory.EnumerateFileSystemEntries(work).Any(), "HARNESS_WORK must be empty");

        var apiDll = Path.Combine(outputDir, "api-build", "PhotoApp.Api.dll");
        Require(File.Exists(apiDll), "tests/output/api-build/PhotoApp.Api.dll does not exist (run test-env.sh setup first)");
        Require(File.Exists(Path.Combine(outputDir, "api-build", "AWSSDK.S3.dll")), "tests/output/api-build has no AWSSDK.S3.dll (rebuild it with test-env.sh setup)");
        return (work, apiDll);
    }
}
