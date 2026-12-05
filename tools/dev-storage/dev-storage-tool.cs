#:sdk Microsoft.NET.Sdk.Web
#:project ../../backend/PhotoApp.Api/PhotoApp.Api.csproj
#:property NoWarn=NU1903
#:property PublishAot=false

// Development storage tool: copies photos between the local uploads folder and the development MinIO bucket.
// It is a helper for regular development, not part of the application, and never runs in tests.
//
// Run it from anywhere inside the repository:
//   dotnet run --file tools/dev-storage/dev-storage-tool.cs <command>
//
// Commands:
//   create-bucket  creates the private bucket "photoapp" if it does not exist, then checks that it is private
//   plan           read-only: lists the local files with SHA-256 and says what "copy" would do
//   copy           uploads local files that are not in the bucket yet, under exactly the same key
//   verify         read-only: every local file must be in the bucket with the same SHA-256
//   copy-to-local  downloads objects that are not in the local folder yet, under exactly the same file name
//
// Safety rules:
//   - Only the development MinIO on http://127.0.0.1:9000 and the bucket "photoapp". The settings are read from the
//     same place as the application (User Secrets of PhotoApp.Api, then environment variables) and must name exactly
//     this endpoint and bucket, or the tool stops before the first request.
//   - Nothing is ever overwritten: uploads are conditional (If-None-Match: *), and local files are created only when
//     the name is free. An existing file with the same SHA-256 is reported as "identical", a different one as a
//     "conflict"; both are left untouched.
//   - Nothing is ever deleted, neither local files nor S3 objects. (copy-to-local removes only its own temporary
//     download in the system temp folder.)
//   - Only flat keys that the application itself accepts (PhotoFileNames) with a .jpg, .jpeg, .png or .bmp extension.
//     Folders, symbolic links and junctions in the uploads folder are refused, and "copy" then copies nothing.
//   - Contents are compared by SHA-256 of the whole file, never by size or ETag.
//   - No database access. Credentials are never printed.
//
// Exit codes: 0 everything fine, 1 wrong usage, 2 refused or failed, 3 finished but with conflicts or differences.

using System.Net;
using System.Security.Cryptography;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using PhotoApp.Api.Photos;

const string Endpoint = "http://127.0.0.1:9000";
const string Bucket = "photoapp";
const string UserSecretsId = "a476c40b-299a-470a-95d4-3a0dec032fdb"; // the UserSecretsId of PhotoApp.Api.csproj
const string Usage = "usage: dotnet run --file tools/dev-storage/dev-storage-tool.cs create-bucket | plan | copy | verify | copy-to-local";

string[] commands = ["create-bucket", "plan", "copy", "verify", "copy-to-local"];

if (args.Length != 1 || !commands.Contains(args[0]))
{
    Console.WriteLine(Usage);
    return 1;
}

try
{
    var uploads = FindUploadsFolder();
    using var client = CreateDevelopmentClient();
    Console.WriteLine($"development storage: {Endpoint}, bucket {Bucket}; local folder: {uploads}");

    return args[0] switch
    {
        "create-bucket" => await CreateBucket(client),
        "plan" => await Plan(client, uploads),
        "copy" => await Copy(client, uploads),
        "verify" => await Verify(client, uploads),
        _ => await CopyToLocal(client, uploads),
    };
}
catch (Exception error) when (error is InvalidOperationException or PhotoStorageConfigurationException)
{
    // Our own messages: they never contain configured values.
    Console.WriteLine($"REFUSED: {error.Message}");
    return 2;
}
catch (Exception error) when (error is AmazonServiceException or AmazonClientException or HttpRequestException or IOException)
{
    // Only the type and the S3 error code: SDK messages may contain addresses or request details.
    var code = error is AmazonServiceException s3 ? $" {s3.ErrorCode} {(int)s3.StatusCode}" : "";
    Console.WriteLine($"FAILED: {error.GetType().Name}{code}. Is photoapp-minio running? Nothing was deleted.");
    return 2;
}

// ---------------------------------------------------------------------------------------------------------------
// Commands

static async Task<int> CreateBucket(IAmazonS3 client)
{
    var buckets = await client.ListBucketsAsync();

    if (buckets.Buckets?.Any(b => b.BucketName == Bucket) == true)
    {
        Console.WriteLine($"bucket {Bucket} already exists; it was left unchanged");
    }
    else
    {
        await client.PutBucketAsync(new PutBucketRequest { BucketName = Bucket });
        Console.WriteLine($"bucket {Bucket} created");
    }

    await EnsurePrivateBucket(client);
    return 0;
}

static async Task<int> Plan(IAmazonS3 client, string uploads)
{
    await EnsurePrivateBucket(client);
    var (files, refused) = await ScanLocalFolder(uploads);
    var objects = await ListObjectKeys(client);

    PrintRefused(refused);
    Console.WriteLine($"\n== local inventory: {files.Count} files ({files.Count(f => IsThumbnail(f.Key))} thumbnails), sha256sum format");
    foreach (var file in files)
    {
        Console.WriteLine($"{file.Sha256} *{file.Key}");
    }

    Console.WriteLine("\n== what copy would do");
    int toCopy = 0, identical = 0, conflicts = 0;
    foreach (var file in files)
    {
        if (!objects.Contains(file.Key))
        {
            toCopy++;
            Console.WriteLine($"copy       {file.Key} ({file.Size} bytes, {file.ContentType})");
            continue;
        }

        if (await Sha256OfObject(client, file.Key) == file.Sha256)
        {
            identical++;
            Console.WriteLine($"identical  {file.Key} (already in the bucket)");
        }
        else
        {
            conflicts++;
            Console.WriteLine($"CONFLICT   {file.Key} (the bucket has different content; it would be left untouched)");
        }
    }

    PrintBucketOnly(objects, files);
    Console.WriteLine($"\nRESULT plan: {files.Count} local files; would copy {toCopy}, identical {identical}, conflicts {conflicts}, refused {refused.Count}");
    return refused.Count == 0 && conflicts == 0 ? 0 : 3;
}

static async Task<int> Copy(IAmazonS3 client, string uploads)
{
    await EnsurePrivateBucket(client);
    var (files, refused) = await ScanLocalFolder(uploads);

    if (refused.Count > 0)
    {
        PrintRefused(refused);
        Console.WriteLine("\nRESULT copy: nothing was copied because the uploads folder contains entries that are not allowed");
        return 2;
    }

    var objects = await ListObjectKeys(client);
    int copied = 0, identical = 0, conflicts = 0;

    foreach (var file in files)
    {
        var stored = false;

        if (!objects.Contains(file.Key))
        {
            try
            {
                await using var content = OpenForReading(file.Path);
                await client.PutObjectAsync(new PutObjectRequest
                {
                    BucketName = Bucket,
                    Key = file.Key,
                    InputStream = content,
                    ContentType = file.ContentType,
                    IfNoneMatch = "*", // the server refuses the upload if the key already exists: no overwrite
                });
                stored = true;
            }
            catch (AmazonS3Exception error) when (error.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict)
            {
                // The object appeared after the listing; it is compared below and never overwritten.
            }
        }

        var objectSha = await Sha256OfObject(client, file.Key);

        if (stored)
        {
            if (objectSha != file.Sha256)
            {
                // Also catches a local file that changed after it was scanned. Nothing is deleted.
                throw new InvalidOperationException($"{file.Key}: the uploaded object does not match the scanned local file; stopping");
            }

            copied++;
            Console.WriteLine($"copied     {file.Key}");
        }
        else if (objectSha == file.Sha256)
        {
            identical++;
            Console.WriteLine($"identical  {file.Key} (already in the bucket)");
        }
        else
        {
            conflicts++;
            Console.WriteLine($"CONFLICT   {file.Key} (the bucket has different content; left untouched)");
        }
    }

    Console.WriteLine($"\nRESULT copy: {files.Count} local files; copied {copied}, identical {identical}, conflicts {conflicts}");
    return conflicts == 0 ? 0 : 3;
}

static async Task<int> Verify(IAmazonS3 client, string uploads)
{
    await EnsurePrivateBucket(client);
    var (files, refused) = await ScanLocalFolder(uploads);
    var objects = await ListObjectKeys(client);
    int matched = 0, missing = 0, different = 0;

    PrintRefused(refused);
    foreach (var file in files)
    {
        var objectSha = objects.Contains(file.Key) ? await Sha256OfObject(client, file.Key) : null;

        if (objectSha is null)
        {
            missing++;
            Console.WriteLine($"MISSING    {file.Key}");
        }
        else if (objectSha != file.Sha256)
        {
            different++;
            Console.WriteLine($"DIFFERENT  {file.Key}");
        }
        else
        {
            matched++;
        }
    }

    PrintBucketOnly(objects, files);
    Console.WriteLine($"\nRESULT verify: {files.Count} local files ({files.Count(f => IsThumbnail(f.Key))} thumbnails); "
        + $"matched {matched}, missing {missing}, different {different}, refused {refused.Count}; objects in the bucket {objects.Count}");
    return refused.Count == 0 && missing == 0 && different == 0 ? 0 : 3;
}

static async Task<int> CopyToLocal(IAmazonS3 client, string uploads)
{
    await EnsurePrivateBucket(client);
    var (_, refused) = await ScanLocalFolder(uploads);

    if (refused.Count > 0)
    {
        PrintRefused(refused);
        Console.WriteLine("\nRESULT copy-to-local: nothing was copied because the uploads folder contains entries that are not allowed");
        return 2;
    }

    var objects = await ListObjectKeys(client);
    int copied = 0, identical = 0, conflicts = 0, refusedKeys = 0;

    foreach (var key in objects.Order(StringComparer.Ordinal))
    {
        if (!PhotoFileNames.IsValidKey(key) || ContentTypeFor(key) is null)
        {
            refusedKeys++;
            Console.WriteLine($"REFUSED    an object whose key is not a valid photo file name (left in the bucket)");
            continue;
        }

        // A valid key is one flat file name, so the target is always directly inside the uploads folder.
        var target = Path.Combine(uploads, key);

        if (Directory.Exists(target))
        {
            conflicts++;
            Console.WriteLine($"CONFLICT   {key} (a folder with this name exists locally)");
            continue;
        }

        if (!File.Exists(target))
        {
            var created = await DownloadToNewFile(client, key, target);

            if (created)
            {
                copied++;
                Console.WriteLine($"copied     {key}");
                continue;
            }
        }

        // The local file existed (or appeared meanwhile): compare, never overwrite.
        if (await Sha256OfFile(target) == await Sha256OfObject(client, key))
        {
            identical++;
            Console.WriteLine($"identical  {key} (already in the local folder)");
        }
        else
        {
            conflicts++;
            Console.WriteLine($"CONFLICT   {key} (the local file has different content; left untouched)");
        }
    }

    Console.WriteLine($"\nRESULT copy-to-local: {objects.Count} objects; copied {copied}, identical {identical}, conflicts {conflicts}, refused {refusedKeys}");
    return conflicts == 0 && refusedKeys == 0 ? 0 : 3;
}

// ---------------------------------------------------------------------------------------------------------------
// Configuration and the S3 client

// The uploads folder of the application: backend/PhotoApp.Api/uploads in this repository. The folder and its parents
// inside the repository must be real folders (no symbolic link or junction).
static string FindUploadsFolder()
{
    var repository = new DirectoryInfo(Directory.GetCurrentDirectory());

    while (repository is not null && !(File.Exists(Path.Combine(repository.FullName, "compose.yaml"))
        && Directory.Exists(Path.Combine(repository.FullName, "backend", "PhotoApp.Api"))))
    {
        repository = repository.Parent;
    }

    if (repository is null)
    {
        throw new InvalidOperationException("run the tool from inside the PhotoApp repository");
    }

    var uploads = new DirectoryInfo(Path.Combine(repository.FullName, "backend", "PhotoApp.Api", "uploads"));

    if (!uploads.Exists)
    {
        throw new InvalidOperationException("the folder backend/PhotoApp.Api/uploads does not exist");
    }

    for (var folder = uploads; folder is not null && folder.FullName.Length > repository.FullName.Length; folder = folder.Parent)
    {
        if (IsLink(folder))
        {
            throw new InvalidOperationException($"{folder.FullName} is a symbolic link or junction");
        }
    }

    return uploads.FullName;
}

// Reads the S3 settings exactly like the application (S3StorageCreator.ReadSettings checks every value and refuses
// incomplete credentials), then requires the development endpoint and bucket. Values are never printed.
static AmazonS3Client CreateDevelopmentClient()
{
    // The AWS settings of this computer (AWS_* variables, profiles, instance metadata) must not change anything.
    foreach (var name in Environment.GetEnvironmentVariables().Keys.Cast<string>().Where(k => k.StartsWith("AWS_", StringComparison.OrdinalIgnoreCase)).ToList())
    {
        Environment.SetEnvironmentVariable(name, null);
    }

    var noAwsFiles = Path.Combine(Path.GetTempPath(), "photoapp-dev-storage-no-aws-files");
    Environment.SetEnvironmentVariable("AWS_CONFIG_FILE", Path.Combine(noAwsFiles, "config"));
    Environment.SetEnvironmentVariable("AWS_SHARED_CREDENTIALS_FILE", Path.Combine(noAwsFiles, "credentials"));
    Environment.SetEnvironmentVariable("AWS_EC2_METADATA_DISABLED", "true");
    Amazon.AWSConfigs.AWSProfilesLocation = Path.Combine(noAwsFiles, "credentials");

    var configuration = new ConfigurationBuilder()
        .AddUserSecrets(UserSecretsId)
        .AddEnvironmentVariables()
        .Build();

    var settings = S3StorageCreator.ReadSettings(configuration);

    if (settings.ServiceUrl?.AbsoluteUri != Endpoint + "/")
    {
        throw new InvalidOperationException($"Storage:S3:ServiceUrl must be exactly {Endpoint} (the development MinIO)");
    }

    if (settings.BucketName != Bucket)
    {
        throw new InvalidOperationException($"Storage:S3:BucketName must be exactly {Bucket}");
    }

    if (!settings.ForcePathStyle)
    {
        throw new InvalidOperationException("Storage:S3:ForcePathStyle must be true for MinIO");
    }

    if (configuration["PhotoStorage:RootPath"] is { } rootPath && rootPath != "uploads")
    {
        throw new InvalidOperationException("PhotoStorage:RootPath is changed; this tool only works with backend/PhotoApp.Api/uploads");
    }

    var client = S3StorageCreator.CreateClient(settings);

    // Last check before any request: the SDK really sends to the development endpoint and bucket.
    var resolved = client.DetermineServiceOperationEndpoint(new GetObjectRequest { BucketName = Bucket, Key = "check.png" }).URL;

    if (!resolved.StartsWith($"{Endpoint}/{Bucket}/", StringComparison.Ordinal))
    {
        client.Dispose();
        throw new InvalidOperationException("the S3 client does not point to the development MinIO");
    }

    return client;
}

// The bucket must exist, have no bucket policy, and refuse a request without credentials.
static async Task EnsurePrivateBucket(IAmazonS3 client)
{
    var buckets = await client.ListBucketsAsync();

    if (buckets.Buckets?.Any(b => b.BucketName == Bucket) != true)
    {
        throw new InvalidOperationException($"the bucket {Bucket} does not exist; run create-bucket first");
    }

    // No policy means only requests with credentials are allowed. MinIO answers 404 NoSuchBucketPolicy; this SDK
    // version does not throw for it but returns the 404 with the error document as "policy" text, so the status code
    // decides. (The exception is also accepted, in case another SDK version throws.)
    try
    {
        var policy = await client.GetBucketPolicyAsync(new GetBucketPolicyRequest { BucketName = Bucket });

        if (policy.HttpStatusCode != HttpStatusCode.NotFound && !string.IsNullOrWhiteSpace(policy.Policy))
        {
            throw new InvalidOperationException($"the bucket {Bucket} has a bucket policy; it may not be private, so the tool stops");
        }
    }
    catch (AmazonS3Exception error) when (error.ErrorCode == "NoSuchBucketPolicy")
    {
    }

    using var anonymous = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(10) };
    using var response = await anonymous.GetAsync($"{Endpoint}/{Bucket}?list-type=2");

    if (response.StatusCode != HttpStatusCode.Forbidden)
    {
        throw new InvalidOperationException($"a request without credentials returned {(int)response.StatusCode} instead of 403; the bucket may not be private");
    }

    Console.WriteLine($"bucket {Bucket} is private (no bucket policy, anonymous listing refused with 403)");
}

// ---------------------------------------------------------------------------------------------------------------
// Local files, objects and checksums

static async Task<(List<LocalFile> Files, List<string> Refused)> ScanLocalFolder(string uploads)
{
    var files = new List<LocalFile>();
    var refused = new List<string>();

    // Hidden and system entries are included on purpose: everything in the folder is checked.
    var options = new EnumerationOptions { AttributesToSkip = 0, RecurseSubdirectories = false, IgnoreInaccessible = false };

    foreach (var entry in new DirectoryInfo(uploads).EnumerateFileSystemInfos("*", options))
    {
        if (IsLink(entry))
        {
            refused.Add($"{entry.Name}: a symbolic link or junction");
        }
        else if (entry is DirectoryInfo)
        {
            refused.Add($"{entry.Name}: a folder");
        }
        else if (!PhotoFileNames.IsValidKey(entry.Name))
        {
            refused.Add($"{entry.Name}: not a valid photo key");
        }
        else if (ContentTypeFor(entry.Name) is not { } contentType)
        {
            refused.Add($"{entry.Name}: not a .jpg, .jpeg, .png or .bmp file");
        }
        else
        {
            files.Add(new LocalFile(entry.Name, entry.FullName, ((FileInfo)entry).Length, await Sha256OfFile(entry.FullName), contentType));
        }
    }

    files.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
    return (files, refused);
}

static async Task<HashSet<string>> ListObjectKeys(IAmazonS3 client)
{
    var keys = new HashSet<string>(StringComparer.Ordinal);
    string? next = null;

    do
    {
        var page = await client.ListObjectsV2Async(new ListObjectsV2Request { BucketName = Bucket, ContinuationToken = next });
        foreach (var item in page.S3Objects ?? [])
        {
            keys.Add(item.Key);
        }

        next = page.IsTruncated == true ? page.NextContinuationToken : null;
    }
    while (next is not null);

    return keys;
}

// Downloads to a temporary file first and copies it into place only if the name is still free (no overwrite), so a
// failed download never leaves a broken photo file in the uploads folder. Returns false if the name was taken.
static async Task<bool> DownloadToNewFile(IAmazonS3 client, string key, string target)
{
    var temporaryFolder = Directory.CreateTempSubdirectory("photoapp-dev-storage-");
    var temporaryFile = Path.Combine(temporaryFolder.FullName, key);

    try
    {
        using (var response = await client.GetObjectAsync(Bucket, key))
        await using (var output = new FileStream(temporaryFile, FileMode.CreateNew, FileAccess.Write))
        {
            await response.ResponseStream.CopyToAsync(output);
        }

        try
        {
            File.Copy(temporaryFile, target, overwrite: false);
        }
        catch (IOException) when (File.Exists(target))
        {
            return false;
        }

        if (await Sha256OfFile(target) != await Sha256OfFile(temporaryFile))
        {
            throw new InvalidOperationException($"{key}: the local copy does not match the downloaded object; stopping");
        }

        return true;
    }
    finally
    {
        // Only the tool's own temporary download is removed.
        temporaryFolder.Delete(recursive: true);
    }
}

static async Task<string> Sha256OfFile(string path)
{
    await using var content = OpenForReading(path);
    return Convert.ToHexStringLower(await SHA256.HashDataAsync(content));
}

static async Task<string?> Sha256OfObject(IAmazonS3 client, string key)
{
    try
    {
        using var response = await client.GetObjectAsync(Bucket, key);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(response.ResponseStream));
    }
    catch (AmazonS3Exception error) when (error.StatusCode == HttpStatusCode.NotFound)
    {
        return null;
    }
}

static FileStream OpenForReading(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read);

static bool IsLink(FileSystemInfo entry) => entry.Attributes.HasFlag(FileAttributes.ReparsePoint) || entry.LinkTarget is not null;

static bool IsThumbnail(string key) => key.EndsWith("_thumb.jpg", StringComparison.Ordinal);

// The same content types the application uses for its formats (ImageProcessor.GetMimeType).
static string? ContentTypeFor(string key) => Path.GetExtension(key).ToLowerInvariant() switch
{
    ".jpg" or ".jpeg" => "image/jpeg",
    ".png" => "image/png",
    ".bmp" => "image/bmp",
    _ => null,
};

static void PrintRefused(List<string> refused)
{
    foreach (var reason in refused)
    {
        Console.WriteLine($"REFUSED    {reason}");
    }
}

static void PrintBucketOnly(HashSet<string> objects, List<LocalFile> files)
{
    var local = files.Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
    var bucketOnly = objects.Where(k => !local.Contains(k)).Order(StringComparer.Ordinal).ToList();

    if (bucketOnly.Count > 0)
    {
        Console.WriteLine($"\n== {bucketOnly.Count} objects are only in the bucket (for example photos uploaded while S3 was active); copy-to-local can copy them");
        foreach (var key in bucketOnly)
        {
            Console.WriteLine(PhotoFileNames.IsValidKey(key) ? $"bucket only {key}" : "bucket only (a key that is not a valid photo file name)");
        }
    }
}

record LocalFile(string Key, string Path, long Size, string Sha256, string ContentType);
