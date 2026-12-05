#:sdk Microsoft.NET.Sdk.Web
#:project ../../backend/PhotoApp.Api/PhotoApp.Api.csproj
#:property NoWarn=NU1903
#:property PublishAot=false

// Step 9B.3: storage configuration (Storage:Provider) and the Factory Method creators. NO database, NO network.
//   Part 1  StorageProviderSettings: missing, Local in any case or with spaces, empty, S3, unknown values.
//   Part 2  AddPhotoStorage (provider selection) and the Factory Method (PhotoStorageCreator / LocalStorageCreator):
//           the right concrete product, one instance behind all four interfaces, no silent fallback, nothing written.
//   Part 3  PhotoStorage:RootPath: default "uploads", relative and absolute paths, precedence (appsettings.json <
//           environment variables < command line), invalid values; PhotoUpload:TempPath checks.
//   Part 4  The real application (tests/output/api-build) started with wrong storage settings: it must stop at
//           startup with a clear message that does not repeat the value. Production environment (no user secrets,
//           no .env), and a connection string to 127.0.0.1 port 1, where nothing listens, so it can never reach a
//           database. Each process is started by this harness and stopped by it if it is still running.
// Started by tests/scripts/run-tests.sh (suite "storage-config-harness"). Writes only inside HARNESS_WORK.
using System.Diagnostics;
using PhotoApp.Api.Photos;

string work, apiDll;
try
{
    (work, apiDll) = ConfigHarnessGuard.Verify();
}
catch (HarnessGuardException error)
{
    Console.WriteLine($"REFUSED: {error.Message}");
    return 2;
}

int pass = 0, fail = 0;
void Check(string name, bool ok, string detail = "") { if (ok) pass++; else fail++; Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}{(!ok && detail != "" ? "  -> " + detail : "")}"); }
Exception? Catch(Action action) { try { action(); return null; } catch (Exception exception) { return exception; } }

const string SecretLike = "Secret-Like-Value-7f3a91";   // used as a wrong value; it must never appear in a message
var logs = new CapturedLogs();

IConfiguration Config(params (string Key, string? Value)[] values) =>
    new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

// =====================================================================================
Console.WriteLine("== Part 1: Storage:Provider values");
Check("not set -> Local (the default)", StorageProviderSettings.Read(Config()) == "Local");
foreach (var value in new[] { "Local", "local", "LOCAL", "lOcAl", " Local ", "\tlocal\n" })
{
    Check($"'{value.Replace("\t", "\\t").Replace("\n", "\\n")}' -> Local (case and surrounding spaces do not matter)", StorageProviderSettings.Read(Config(("Storage:Provider", value))) == "Local");
}
foreach (var value in new[] { "S3", "s3", " S3 " })
{
    Check($"'{value}' -> S3 (recognised; S3 is a supported provider since Step 9B.4)", StorageProviderSettings.Read(Config(("Storage:Provider", value))) == "S3");
}
foreach (var value in new[] { "", " ", "\t" })
{
    var error = Catch(() => StorageProviderSettings.Read(Config(("Storage:Provider", value))));
    Check($"set but empty ('{value.Replace("\t", "\\t")}') -> PhotoStorageConfigurationException, not Local",
        error is PhotoStorageConfigurationException { Message: var m } && m.Contains("Storage:Provider is set but empty"), error?.Message ?? "no error");
}
foreach (var value in new[] { "Locale", "Local2", "Local storage", "Azure", "FileSystem", "S3Storage", "Lo cal", SecretLike })
{
    var error = Catch(() => StorageProviderSettings.Read(Config(("Storage:Provider", value))));
    Check($"unknown value '{value}' -> PhotoStorageConfigurationException 'unsupported value'",
        error is PhotoStorageConfigurationException { Message: var m } && m.Contains("Storage:Provider has an unsupported value"), error?.Message ?? "no error");
    Check($"... the message does not repeat the value '{value}'", error is not null && !error.Message.Contains(value, StringComparison.OrdinalIgnoreCase));
}

// =====================================================================================
Console.WriteLine("\n== Part 2: provider selection and the Factory Method");

// The application's registration in a fresh builder with the given settings. Content root = the work folder.
WebApplicationBuilder NewBuilder(string contentRoot, params (string Key, string? Value)[] values)
{
    Directory.CreateDirectory(contentRoot);
    var b = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = contentRoot, EnvironmentName = "Production" });
    b.Configuration.Sources.Clear();
    b.Configuration.AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value)));
    b.Logging.ClearProviders();
    b.Logging.AddProvider(logs);
    return b;
}
var storageTypes = new[] { typeof(IPhotoStorage), typeof(IPhotoFileReader), typeof(IPhotoFileWriter), typeof(IPhotoFileDeleter), typeof(PhotoStorageCreator) };

// Wrong provider values stop the registration itself, before anything else, and register nothing.
foreach (var (label, value, expected) in new (string, string?, string)[]
{
    ("an unknown value", SecretLike, "unsupported value"),
    ("an empty value", "", "set but empty"),
})
{
    var b = NewBuilder(Path.Combine(work, "selection"), ("Storage:Provider", value));
    var error = Catch(() => b.Services.AddPhotoStorage(b.Configuration));
    Check($"{label}: AddPhotoStorage stops with PhotoStorageConfigurationException ('{expected}')",
        error is PhotoStorageConfigurationException { Message: var m } && m.Contains(expected), error?.Message ?? "no error");
    Check($"{label}: no storage service was registered (no silent fallback to Local)", !b.Services.Any(d => storageTypes.Contains(d.ServiceType)));
    Check($"{label}: the message does not contain the secret-like test value", error is not null && !error.Message.Contains(SecretLike));
}

// Step 9B.4: S3 is selected, not refused. Without its Storage:S3 settings the S3 creator stops when the storage is
// created (startup), and Local is never used instead. (Replaces the two 9B.3 rows "S3 storage is not available".)
foreach (var (label, value) in new[] { ("S3", "S3"), ("s3 (any case)", " s3 ") })
{
    var b = NewBuilder(Path.Combine(work, "selection"), ("Storage:Provider", value));
    b.Services.AddPhotoStorage(b.Configuration);
    Check($"{label}: AddPhotoStorage registers S3StorageCreator, not LocalStorageCreator (no silent fallback to Local)",
        b.Services.Single(d => d.ServiceType == typeof(PhotoStorageCreator)).ImplementationType == typeof(S3StorageCreator));
    logs.Clear();
    var s3App = b.Build();
    var error = Catch(() => s3App.Services.GetRequiredService<IPhotoStorage>());
    Check($"{label}: without Storage:S3 settings, creating the storage stops with PhotoStorageConfigurationException ('Storage:S3:BucketName is not set')",
        error is PhotoStorageConfigurationException { Message: var m } && m.Contains("Storage:S3:BucketName is not set"), error?.Message ?? "no error");
    Check($"{label}: no storage was activated instead (no 'Photo storage provider' log line)", logs.Count(m => m.Contains("Photo storage provider")) == 0);
    await s3App.DisposeAsync();
}

// Local: explicit, and by default.
foreach (var (label, settings) in new (string, (string, string?)[])[]
{
    ("explicit Local", [("Storage:Provider", "Local")]),
    ("provider not set (default)", []),
    ("' local ' (case and spaces)", [("Storage:Provider", " local ")]),
})
{
    var contentRoot = Path.Combine(work, "local-" + Guid.NewGuid().ToString("N")[..8]);
    var b = NewBuilder(contentRoot, settings);
    b.Services.AddPhotoStorage(b.Configuration);
    Check($"{label}: the registered creator is LocalStorageCreator (singleton)",
        b.Services.Single(d => d.ServiceType == typeof(PhotoStorageCreator)) is { ImplementationType: var t, Lifetime: ServiceLifetime.Singleton } && t == typeof(LocalStorageCreator));
    Check($"{label}: IPhotoStorage and its three parts are singletons", storageTypes.Take(4).All(type => b.Services.Single(d => d.ServiceType == type).Lifetime == ServiceLifetime.Singleton));
    Check($"{label}: the concrete LocalPhotoStorage is not registered (nobody can depend on it directly)", !b.Services.Any(d => d.ServiceType == typeof(LocalPhotoStorage)));
    logs.Clear();
    var app = b.Build();
    Check($"{label}: building the application creates no storage yet (nothing logged)", logs.Count(m => m.Contains("Photo storage provider")) == 0);
    var storage = app.Services.GetRequiredService<IPhotoStorage>();
    Check($"{label}: the product is a LocalPhotoStorage", storage is LocalPhotoStorage);
    Check($"{label}: reader, writer, deleter and IPhotoStorage are the SAME object",
        ReferenceEquals(storage, app.Services.GetRequiredService<IPhotoFileReader>()) && ReferenceEquals(storage, app.Services.GetRequiredService<IPhotoFileWriter>())
        && ReferenceEquals(storage, app.Services.GetRequiredService<IPhotoFileDeleter>()) && ReferenceEquals(storage, app.Services.GetRequiredService<IPhotoStorage>()));
    Check($"{label}: the storage was created exactly once and the provider logged once: 'Photo storage provider: Local'",
        logs.Count(m => m == "Photo storage provider: Local") == 1 && logs.Count(m => m.Contains("Photo storage provider")) == 1);
    Check($"{label}: the startup log contains no path", !logs.Any(m => m.Contains(contentRoot, StringComparison.OrdinalIgnoreCase) || m.Contains(":\\")));
    Check($"{label}: creating the storage wrote nothing (the uploads folder is created by the first upload)", !Directory.Exists(Path.Combine(contentRoot, "uploads")));
    await app.DisposeAsync();
}

// The Factory Method itself: a concrete creator decides the concrete product; the abstract creator does the rest.
var env = new FakeEnvironment(Path.Combine(work, "creator"));
Directory.CreateDirectory(env.ContentRootPath);
using (var loggerFactory = LoggerFactory.Create(l => l.AddProvider(logs)))
{
    PhotoStorageCreator creator = new LocalStorageCreator(Config(("PhotoStorage:RootPath", "store")), env, loggerFactory);
    logs.Clear();
    var product = creator.CreateConfiguredStorage();
    Check("Factory Method: a LocalStorageCreator used as a PhotoStorageCreator returns a LocalPhotoStorage", product is LocalPhotoStorage);
    Check("Factory Method: ProviderName is 'Local' and the shared operation logged it", creator.ProviderName == "Local" && logs.Count(m => m == "Photo storage provider: Local") == 1);
    Check("Factory Method: every call creates a new product (dependency injection keeps only one)", !ReferenceEquals(product, creator.CreateConfiguredStorage()));
    Check("Factory Method: the factory method CreateStorage is protected (only creators can call it)",
        typeof(PhotoStorageCreator).GetMethod("CreateStorage", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic) is { IsFamily: true, IsAbstract: true });
    Check("Factory Method: PhotoStorageCreator is abstract and LocalStorageCreator derives from it",
        typeof(PhotoStorageCreator).IsAbstract && typeof(LocalStorageCreator).BaseType == typeof(PhotoStorageCreator));
    // The product really works (unchanged local behaviour): save, read back byte for byte, delete.
    var bytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(4096);
    await product.SaveAsync("creator-test.bin", new MemoryStream(bytes), "application/octet-stream");
    await using (var read = await product.OpenReadAsync("creator-test.bin"))
    {
        var copy = new MemoryStream(); await read!.CopyToAsync(copy);
        Check("the created storage saves into the configured folder and reads back the same bytes",
            copy.ToArray().AsSpan().SequenceEqual(bytes) && File.Exists(Path.Combine(env.ContentRootPath, "store", "creator-test.bin")));
    }
    await product.DeleteAsync("creator-test.bin");
    Check("... and deletes it again; a missing file reads as null", await product.OpenReadAsync("creator-test.bin") is null);
}

// =====================================================================================
Console.WriteLine("\n== Part 3: PhotoStorage:RootPath and PhotoUpload:TempPath");

// The folder a storage really uses, found by saving one file and looking where it went.
async Task<string?> WhereDoesItSave(IPhotoStorage storage, string searchRoot)
{
    var key = $"where-{Guid.NewGuid():N}.bin";
    await storage.SaveAsync(key, new MemoryStream([1]), "application/octet-stream");
    var found = Directory.GetFiles(searchRoot, key, SearchOption.AllDirectories).SingleOrDefault();
    await storage.DeleteAsync(key);
    return found is null ? null : Path.GetDirectoryName(found);
}
IPhotoStorage BuildStorage(WebApplicationBuilder b) { b.Services.AddPhotoStorage(b.Configuration); return b.Build().Services.GetRequiredService<IPhotoStorage>(); }

var rootsDir = Path.Combine(work, "roots");
Check("RootPath not set: the default 'uploads' folder inside the content root (unchanged)",
    await WhereDoesItSave(BuildStorage(NewBuilder(Path.Combine(rootsDir, "a"))), rootsDir) == Path.Combine(rootsDir, "a", "uploads"));
Check("RootPath relative ('photos'): inside the content root (unchanged)",
    await WhereDoesItSave(BuildStorage(NewBuilder(Path.Combine(rootsDir, "b"), ("PhotoStorage:RootPath", "photos"))), rootsDir) == Path.Combine(rootsDir, "b", "photos"));
Check("RootPath absolute: exactly that folder (unchanged)",
    await WhereDoesItSave(BuildStorage(NewBuilder(Path.Combine(rootsDir, "c"), ("PhotoStorage:RootPath", Path.Combine(rootsDir, "absolute")))), rootsDir) == Path.Combine(rootsDir, "absolute"));
Check("RootPath with a trailing separator: the same folder (unchanged)",
    await WhereDoesItSave(BuildStorage(NewBuilder(Path.Combine(rootsDir, "d"), ("PhotoStorage:RootPath", "photos" + Path.DirectorySeparatorChar))), rootsDir) == Path.Combine(rootsDir, "d", "photos"));

// Precedence, with the real default configuration sources of an ASP.NET Core application:
// appsettings.json < environment variables < command line.
var precedenceRoot = Path.Combine(rootsDir, "precedence");
Directory.CreateDirectory(precedenceRoot);
File.WriteAllText(Path.Combine(precedenceRoot, "appsettings.json"), """{ "Storage": { "Provider": "Local" }, "PhotoStorage": { "RootPath": "from-json" } }""");
WebApplicationBuilder RealSources(params string[] commandLine)
{
    var b = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = precedenceRoot, EnvironmentName = "Production", Args = commandLine });
    b.Logging.ClearProviders();
    return b;
}
Environment.SetEnvironmentVariable("PhotoStorage__RootPath", null);
Environment.SetEnvironmentVariable("Storage__Provider", null);
Check("precedence: appsettings.json alone -> its RootPath", await WhereDoesItSave(BuildStorage(RealSources()), rootsDir) == Path.Combine(precedenceRoot, "from-json"));
Environment.SetEnvironmentVariable("PhotoStorage__RootPath", "from-env");
try
{
    Check("precedence: an environment variable overrides appsettings.json", await WhereDoesItSave(BuildStorage(RealSources()), rootsDir) == Path.Combine(precedenceRoot, "from-env"));
    Check("precedence: the command line overrides the environment variable",
        await WhereDoesItSave(BuildStorage(RealSources("--PhotoStorage:RootPath=from-args")), rootsDir) == Path.Combine(precedenceRoot, "from-args"));
}
finally
{
    Environment.SetEnvironmentVariable("PhotoStorage__RootPath", null);
}
Environment.SetEnvironmentVariable("Storage__Provider", "S3");
try
{
    var fromEnvironment = RealSources();
    var overridden = Catch(() => fromEnvironment.Services.AddPhotoStorage(fromEnvironment.Configuration));
    Check("precedence: Storage__Provider=S3 in the environment overrides 'Local' in appsettings.json (S3StorageCreator is registered)",
        overridden is null && fromEnvironment.Services.Single(d => d.ServiceType == typeof(PhotoStorageCreator)).ImplementationType == typeof(S3StorageCreator), overridden?.Message ?? "");
}
finally
{
    Environment.SetEnvironmentVariable("Storage__Provider", null);
}

// Invalid RootPath values stop the application when the storage is created (Program.cs does that at startup).
var aFile = Path.Combine(rootsDir, "i-am-a-file");
File.WriteAllText(aFile, "x");
foreach (var (label, value, expected) in new (string, string, string)[]
{
    ("empty", "", "PhotoStorage:RootPath is set but empty"),
    ("only spaces", "   ", "PhotoStorage:RootPath is set but empty"),
    ("an existing file", aFile, "PhotoStorage:RootPath must be a folder"),
    ("a NUL character", "bad\0path", "PhotoStorage:RootPath is not a valid folder path"),
})
{
    var b = NewBuilder(Path.Combine(rootsDir, "invalid"), ("Storage:Provider", "Local"), ("PhotoStorage:RootPath", value));
    b.Services.AddPhotoStorage(b.Configuration);
    var app = b.Build();
    var error = Catch(() => app.Services.GetRequiredService<IPhotoStorage>());
    Check($"RootPath {label}: creating the storage stops with PhotoStorageConfigurationException ('{expected}')",
        error is PhotoStorageConfigurationException { Message: var m } && m.Contains(expected), error?.Message ?? "no error");
    Check($"RootPath {label}: the message contains no path", error is not null && !error.Message.Contains(rootsDir) && !error.Message.Contains(":\\"));
    Check($"RootPath {label}: the other interfaces fail the same way (no storage object exists)", Catch(() => app.Services.GetRequiredService<IPhotoFileReader>()) is PhotoStorageConfigurationException);
}
Check("the existing file named as RootPath was not changed", File.ReadAllText(aFile) == "x");

// The upload temp folder rules from Step 9B.2 are unchanged.
var tempRoot = Path.Combine(rootsDir, "temp-checks");
foreach (var (label, temp, ok) in new (string, string?, bool)[]
{
    ("inside the storage folder", Path.Combine(tempRoot, "uploads", "tmp"), false),
    ("the storage folder itself", Path.Combine(tempRoot, "uploads"), false),
    ("a separate folder", Path.Combine(tempRoot, "upload-temp"), true),
})
{
    var b = NewBuilder(tempRoot, ("Storage:Provider", "Local"), ("PhotoUpload:TempPath", temp));
    b.Services.AddPhotoStorage(b.Configuration);
    b.Services.AddSingleton<UploadTempFolder>();
    var error = Catch(() => b.Build().Services.GetRequiredService<UploadTempFolder>());
    Check($"PhotoUpload:TempPath {label}: {(ok ? "accepted" : "refused at startup")}", ok ? error is null : error is InvalidOperationException, error?.Message ?? "no error");
}

// =====================================================================================
Console.WriteLine("\n== Part 4: the real application stops at startup with wrong storage settings");

// Starts tests/output/api-build/PhotoApp.Api.dll. Settings that are not given are removed, so nothing is inherited
// from this machine (Storage, PhotoStorage, AWS and ASPNETCORE/DOTNET variables).
(int ExitCode, string Output, bool Listened) StartApi(string name, Dictionary<string, string> settings, params string[] extraArgs)
{
    var folder = Path.Combine(work, "process-" + name);
    Directory.CreateDirectory(folder);
    var start = new ProcessStartInfo("dotnet") { WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
    start.ArgumentList.Add(apiDll);
    start.ArgumentList.Add("--urls");
    start.ArgumentList.Add("http://127.0.0.1:0");
    foreach (var a in extraArgs) start.ArgumentList.Add(a);
    foreach (var key in start.Environment.Keys.ToList())
    {
        if (key.StartsWith("Storage__", StringComparison.OrdinalIgnoreCase) || key.StartsWith("PhotoStorage__", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("PhotoUpload__", StringComparison.OrdinalIgnoreCase) || key.StartsWith("AWS_", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("ASPNETCORE_", StringComparison.OrdinalIgnoreCase) || key.StartsWith("DOTNET_ENVIRONMENT", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("ConnectionStrings__", StringComparison.OrdinalIgnoreCase) || key.StartsWith("ExternalAuth__", StringComparison.OrdinalIgnoreCase))
        {
            start.Environment.Remove(key);
        }
    }
    // Production: no user secrets and no .env file are read. The connection string goes to a port where nothing
    // listens, and POSTGRES_* cannot work, so the application can never reach a database.
    start.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
    start.Environment["ConnectionStrings__PhotoApp"] = "Host=127.0.0.1;Port=1;Database=storage_config_none;Username=none;Password=none;Timeout=3";
    start.Environment["POSTGRES_DB"] = start.Environment["POSTGRES_USER"] = start.Environment["POSTGRES_PASSWORD"] = "guard_not_real";
    start.Environment["ExternalAuth__Enabled"] = "false";
    start.Environment["PhotoStorage__RootPath"] = Path.Combine(folder, "uploads");
    start.Environment["PhotoUpload__TempPath"] = Path.Combine(folder, "upload-temp");
    foreach (var (key, value) in settings) start.Environment[key] = value;

    using var process = Process.Start(start)!;
    var stdout = process.StandardOutput.ReadToEndAsync();
    var stderr = process.StandardError.ReadToEndAsync();
    if (!process.WaitForExit(60_000))
    {
        process.Kill(entireProcessTree: true);   // only the process this harness started
        process.WaitForExit();
    }
    var output = stdout.Result + stderr.Result;
    return (process.HasExited ? process.ExitCode : -1, output, output.Contains("Now listening"));
}

foreach (var (name, settings, extraArgs, expected, mustNotContain) in new (string, Dictionary<string, string>, string[], string, string?)[]
{
    ("s3", new() { ["Storage__Provider"] = "S3" }, [], "Storage:S3:BucketName is not set", null),
    ("unknown", new() { ["Storage__Provider"] = SecretLike }, [], "Storage:Provider has an unsupported value", SecretLike),
    ("empty", new(), ["--Storage:Provider="], "Storage:Provider is set but empty", null),
    ("root-is-file", new() { ["Storage__Provider"] = "Local", ["PhotoStorage__RootPath"] = aFile }, [], "PhotoStorage:RootPath must be a folder", aFile),
})
{
    var r = StartApi(name, settings, extraArgs);
    Check($"application with {name}: stops at startup (exit code not 0, never listened)", r.ExitCode != 0 && !r.Listened, $"exit {r.ExitCode}");
    Check($"application with {name}: the output names the problem ('{expected}')", r.Output.Contains(expected), r.Output.Length > 300 ? r.Output[..300] : r.Output);
    if (mustNotContain is not null) Check($"application with {name}: the output does not contain the configured value", !r.Output.Contains(mustNotContain));
    Check($"application with {name}: Local storage was NOT activated instead (no 'Photo storage provider' log line)", !r.Output.Contains("Photo storage provider"));
    Check($"application with {name}: no storage folder was created", !Directory.Exists(Path.Combine(work, "process-" + name, "uploads")));
}

// Correct Local settings: the storage check passes and the provider is logged; the application then stops at its
// first database step, because the connection string deliberately points to a port where nothing listens.
var good = StartApi("local", new() { ["Storage__Provider"] = "Local" });
Check("application with Storage__Provider=Local: logs 'Photo storage provider: Local' at startup", good.Output.Contains("Photo storage provider: Local"), good.Output.Length > 400 ? good.Output[..400] : good.Output);
Check("... the provider log line contains no path", good.Output.Split('\n').Where(l => l.Contains("Photo storage provider")).All(l => !l.Contains(":\\")));
Check("... the storage check wrote nothing (no uploads or temp folder created)",
    !Directory.Exists(Path.Combine(work, "process-local", "uploads")) && !Directory.Exists(Path.Combine(work, "process-local", "upload-temp")));
Check("... it then stopped before listening (the deliberately unusable database at 127.0.0.1:1), with no storage error", good.ExitCode != 0 && !good.Listened && !good.Output.Contains("PhotoStorageConfigurationException"));

Console.WriteLine($"\n{pass} passed, {fail} failed");
return fail == 0 ? 0 : 1;

class FakeEnvironment(string contentRoot) : IWebHostEnvironment
{
    public string ContentRootPath { get; set; } = contentRoot;
    public string EnvironmentName { get; set; } = "Production";
    public string ApplicationName { get; set; } = "PhotoApp.Api";
    public string WebRootPath { get; set; } = contentRoot;
    public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
    public Microsoft.Extensions.FileProviders.IFileProvider WebRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
}

// Collects formatted log messages (Information and above).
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
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) lock (owner._messages) owner._messages.Add(formatter(state, exception));
        }
    }
}

class HarnessGuardException(string message) : Exception(message);

// No database here, so the guard is only about files: everything happens inside HARNESS_WORK, a new and empty folder
// inside tests/output with no link or junction on the way, and the application tested is the one in tests/output.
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
        return (work, apiDll);
    }
}
