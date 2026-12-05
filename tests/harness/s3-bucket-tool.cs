#:sdk Microsoft.NET.Sdk.Web
#:project ../../backend/PhotoApp.Api/PhotoApp.Api.csproj
#:property NoWarn=NU1903
#:property PublishAot=false

// Step 9B.4: prepares and checks the bucket of the DISPOSABLE S3-compatible test service. Used only by
// tests/scripts/s3-env.sh. Commands:
//   create   creates the bucket photoapp-regression-test (it must not exist yet) and writes this run's marker object
//   verify   checks that the bucket holds this run's marker (read-only)
// Same guard as s3-storage-tests.cs: exact loopback endpoint, exact bucket, synthetic credentials of this run, no AWS
// configuration of this computer, and the client's resolved endpoint is checked before the first request.
using System.Text.RegularExpressions;
using Amazon.S3;
using Amazon.S3.Model;
using PhotoApp.Api.Photos;

const string MarkerKey = "photoapp-regression-marker.txt";
string Need(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : throw new InvalidOperationException($"{name} is missing");

try
{
    var command = args.SingleOrDefault() ?? throw new InvalidOperationException("usage: s3-bucket-tool.cs create | verify");
    var endpoint = Need("S3_TEST_ENDPOINT");
    var bucket = Need("S3_TEST_BUCKET");
    var accessKey = Need("S3_TEST_ACCESS_KEY");
    var secretKey = Need("S3_TEST_SECRET_KEY");
    var runId = Need("S3_TEST_RUN_ID");
    var work = Path.GetFullPath(Need("HARNESS_WORK"));
    if (endpoint != "http://127.0.0.1:5436") throw new InvalidOperationException("S3_TEST_ENDPOINT must be exactly http://127.0.0.1:5436");
    if (bucket != "photoapp-regression-test") throw new InvalidOperationException("S3_TEST_BUCKET must be exactly photoapp-regression-test");
    if (!Regex.IsMatch(accessKey, "^photoapp-test-[0-9a-f]{16}$") || !Regex.IsMatch(secretKey, "^[0-9a-f]{40}$")) throw new InvalidOperationException("only the synthetic credentials of a test run are allowed");
    if (!Regex.IsMatch(runId, @"^run-\d{8}T\d{6}Z$")) throw new InvalidOperationException("S3_TEST_RUN_ID is not a test run id");

    foreach (var key in Environment.GetEnvironmentVariables().Keys.Cast<string>().Where(k => k.StartsWith("AWS_", StringComparison.OrdinalIgnoreCase)).ToList())
    {
        Environment.SetEnvironmentVariable(key, null);
    }
    Environment.SetEnvironmentVariable("AWS_CONFIG_FILE", Path.Combine(work, "no-aws-config"));
    Environment.SetEnvironmentVariable("AWS_SHARED_CREDENTIALS_FILE", Path.Combine(work, "no-aws-credentials"));
    Environment.SetEnvironmentVariable("AWS_EC2_METADATA_DISABLED", "true");
    Amazon.AWSConfigs.AWSProfilesLocation = Path.Combine(work, "no-aws-credentials");

    using var client = S3StorageCreator.CreateClient(new S3StorageCreator.Settings(bucket, "us-east-1", new Uri(endpoint), true, accessKey, secretKey));
    var resolved = client.DetermineServiceOperationEndpoint(new GetObjectRequest { BucketName = bucket, Key = MarkerKey }).URL;
    if (!resolved.StartsWith($"http://127.0.0.1:5436/{bucket}", StringComparison.Ordinal)) throw new InvalidOperationException("the resolved endpoint is not the test service");

    switch (command)
    {
        case "create":
            var existing = await client.ListBucketsAsync();
            if (existing.Buckets?.Count > 0) throw new InvalidOperationException("the test service already has buckets; it is not fresh");
            await client.PutBucketAsync(new PutBucketRequest { BucketName = bucket });
            await client.PutObjectAsync(new PutObjectRequest { BucketName = bucket, Key = MarkerKey, ContentBody = runId, IfNoneMatch = "*" });
            Console.WriteLine($"bucket {bucket} created with the marker of {runId}");
            break;

        case "verify":
            using (var response = await client.GetObjectAsync(bucket, MarkerKey))
            using (var reader = new StreamReader(response.ResponseStream))
            {
                if ((await reader.ReadToEndAsync()).Trim() != runId) throw new InvalidOperationException("the bucket's marker does not belong to this run");
            }
            Console.WriteLine($"OK: bucket {bucket} holds the marker of {runId}");
            break;

        default:
            throw new InvalidOperationException("usage: s3-bucket-tool.cs create | verify");
    }
    return 0;
}
catch (Exception error) when (error is InvalidOperationException or AmazonS3Exception or HttpRequestException or PhotoStorageConfigurationException)
{
    // Only the type and our own text: SDK messages may contain addresses.
    Console.WriteLine($"REFUSED: {(error is InvalidOperationException ? error.Message : error.GetType().Name + (error is AmazonS3Exception s3 ? $" {s3.ErrorCode} {(int)s3.StatusCode}" : ""))}");
    return 2;
}
