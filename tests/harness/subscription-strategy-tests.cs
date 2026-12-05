#:sdk Microsoft.NET.Sdk.Web
#:project ../../backend/PhotoApp.Api/PhotoApp.Api.csproj
#:property NoWarn=NU1903
#:property PublishAot=false

// Step 10A.2: the package strategies decide whether an upload is allowed (Subscription/SubscriptionStrategy.cs).
// Offline only: no database, no Docker, no network, no files. The strategies are plain objects.
// Run:  dotnet run --file subscription-strategy-tests.cs

using PhotoApp.Api.Subscription;

int pass = 0, fail = 0;
void Check(string name, bool ok, string detail = "") { if (ok) pass++; else fail++; Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}{(!ok && detail != "" ? "  -> " + detail : "")}"); }
void Section(string name) => Console.WriteLine($"\n== {name}");

var packages = new (ISubscriptionStrategy Strategy, string Name, long MaxBytes, int PerDay, int Total)[]
{
    (new FreeStrategy(), "FREE", 5_000_000, 3, 20),
    (new ProStrategy(), "PRO", 15_000_000, 10, 100),
    (new GoldStrategy(), "GOLD", 30_000_000, 30, 500),
};

// ---------------------------------------------------------------------------------------------------------
Section("1. The limits of every package are unchanged");
foreach (var (strategy, name, maxBytes, perDay, total) in packages)
{
    Check($"{name}: name and limits", strategy.PackageName == name && strategy.MaxPhotoSizeBytes == maxBytes
        && strategy.MaxUploadsPerDay == perDay && strategy.MaxTotalPhotos == total);
    Check($"{name}: is a SubscriptionStrategy (the checks are written once)", strategy is SubscriptionStrategy);
}

// ---------------------------------------------------------------------------------------------------------
Section("2. Boundaries and exact messages");
foreach (var (strategy, name, maxBytes, perDay, total) in packages)
{
    var sizeMessage = $"The file is too large. Your {name} package allows up to {maxBytes / 1_000_000} MB per photo.";
    Check($"{name}: size at the limit is allowed", strategy.CheckFileSize(maxBytes) is null);
    Check($"{name}: one byte over the limit is refused with the original message", strategy.CheckFileSize(maxBytes + 1) == sizeMessage, strategy.CheckFileSize(maxBytes + 1) ?? "null");
    Check($"{name}: a 1-byte file is allowed", strategy.CheckFileSize(1) is null);

    var dayMessage = $"Your {name} package allows {perDay} uploads per day. Please try again after 00:00 UTC.";
    Check($"{name}: {perDay - 1} uploads today, one more is allowed", strategy.CheckUploadsToday(perDay - 1) is null);
    Check($"{name}: {perDay} uploads today, refused with the original message", strategy.CheckUploadsToday(perDay) == dayMessage, strategy.CheckUploadsToday(perDay) ?? "null");
    Check($"{name}: 0 uploads today is allowed", strategy.CheckUploadsToday(0) is null);

    var totalMessage = $"Your {name} package allows {total} photos in total.";
    Check($"{name}: {total - 1} photos, one more is allowed", strategy.CheckTotalPhotos(total - 1) is null);
    Check($"{name}: {total} photos, refused with the original message", strategy.CheckTotalPhotos(total) == totalMessage, strategy.CheckTotalPhotos(total) ?? "null");
    Check($"{name}: above the total (for example after a downgrade) is refused", strategy.CheckTotalPhotos(total + 5) == totalMessage);
}

// ---------------------------------------------------------------------------------------------------------
Section("3. Same decision as the code before Step 10A.2, for every combination (also several limits exceeded)");
long[] sizeOffsets = [-1_000_000, -1, 0, 1, 1_000_000];
int[] countOffsets = [-2, -1, 0, 1, 7];
int combinations = 0, mismatches = 0, countedLaterWhenSizeFails = 0;
string firstMismatch = "";
foreach (var (strategy, name, maxBytes, perDay, total) in packages)
foreach (var sizeOffset in sizeOffsets)
foreach (var dayOffset in countOffsets)
foreach (var totalOffset in countOffsets)
{
    var size = Math.Max(1, maxBytes + sizeOffset);
    var today = Math.Max(0, perDay + dayOffset);
    var owned = Math.Max(0, total + totalOffset);

    var (expected, oldCounts) = OldCheck(strategy, size, today, owned);
    var (actual, newCounts) = NewCheck(strategy, size, today, owned);
    combinations++;

    if (expected != actual || oldCounts != newCounts)
    {
        if (mismatches++ == 0) firstMismatch = $"{name} size={size} today={today} owned={owned}: '{expected}' ({oldCounts}) vs '{actual}' ({newCounts})";
    }

    if (actual is not null && actual.StartsWith("The file is too large") && newCounts != 0) countedLaterWhenSizeFails++;
}
Check($"{combinations} combinations: same message (or null) as before", mismatches == 0, $"{mismatches} mismatches; {firstMismatch}");
Check("same number of usage counts as before (each count only when it is needed)", mismatches == 0);
Check("a file that is too large is refused before any usage is counted", countedLaterWhenSizeFails == 0);

var free = new FreeStrategy();
Check("everything exceeded: the size message wins", NewCheck(free, 6_000_000, 3, 20).Error!.StartsWith("The file is too large"));
Check("daily and total exceeded: the daily message wins", NewCheck(free, 1, 3, 20).Error!.Contains("uploads per day"));
Check("only total exceeded: the total message", NewCheck(free, 1, 0, 20).Error!.Contains("photos in total"));
Check("nothing exceeded: allowed", NewCheck(free, 1, 0, 0).Error is null);

// ---------------------------------------------------------------------------------------------------------
Section("4. SubscriptionService asks the strategy, in the original order (source)");
var source = File.ReadAllText(Path.Combine("..", "..", "backend", "PhotoApp.Api", "Subscription", "SubscriptionService.cs"));
var method = source[source.IndexOf("public async Task<string?> CheckUploadLimitsAsync", StringComparison.Ordinal)..];
method = method[..method.IndexOf("\n    }", StringComparison.Ordinal)];
int At(string text) => method.IndexOf(text, StringComparison.Ordinal);
Check("pending packages are activated first", At("ActivatePendingPackageAsync(userId, now)") is > 0 and var a && a < At("strategy.CheckFileSize"));
// Each count is the argument of its check, so it is made only after the previous check passed.
var sizeCheck = At("strategy.CheckFileSize(fileSizeBytes)");
var dayCheck = At("strategy.CheckUploadsToday(await CountUploadsSinceAsync(userId, today))");
var totalCheck = At("strategy.CheckTotalPhotos(await _context.Photos.CountAsync(p => p.OwnerId == userId))");
Check("size first, then today's uploads are counted and checked, then all photos are counted and checked",
    sizeCheck > 0 && sizeCheck < dayCheck && dayCheck < totalCheck, $"{sizeCheck} {dayCheck} {totalCheck}");
Check("each count appears exactly once in the method",
    method.Split("CountUploadsSinceAsync(").Length == 2 && method.Split("_context.Photos.CountAsync(").Length == 2);
Check("the service no longer compares limits or writes the messages itself",
    At("MaxPhotoSizeBytes") < 0 && At("MaxUploadsPerDay") < 0 && At("MaxTotalPhotos") < 0 && At("package allows") < 0);
var strategyFile = File.ReadAllText(Path.Combine("..", "..", "backend", "PhotoApp.Api", "Subscription", "SubscriptionStrategy.cs"));
Check("the strategies know nothing about EF Core, the database or storage",
    !System.Text.RegularExpressions.Regex.IsMatch(strategyFile, "EntityFrameworkCore|AppDbContext|IPhotoFile|IPhotoStorage|using "));

Console.WriteLine($"\nRESULT subscription-strategy-harness: {pass} passed, {fail} failed");
return fail == 0 ? 0 : 1;

// The checks of SubscriptionService.CheckUploadLimitsAsync before Step 10A.2, kept as the reference.
// Counts: 0 = no usage counted, 1 = today's uploads counted, 2 = both counted.
static (string? Error, int Counts) OldCheck(ISubscriptionStrategy strategy, long fileSizeBytes, int photosToday, int totalPhotos)
{
    if (fileSizeBytes > strategy.MaxPhotoSizeBytes)
    {
        return ($"The file is too large. Your {strategy.PackageName} package allows up to {strategy.MaxPhotoSizeBytes / 1_000_000} MB per photo.", 0);
    }

    if (photosToday >= strategy.MaxUploadsPerDay)
    {
        return ($"Your {strategy.PackageName} package allows {strategy.MaxUploadsPerDay} uploads per day. Please try again after 00:00 UTC.", 1);
    }

    if (totalPhotos >= strategy.MaxTotalPhotos)
    {
        return ($"Your {strategy.PackageName} package allows {strategy.MaxTotalPhotos} photos in total.", 2);
    }

    return (null, 2);
}

// The same steps as the new SubscriptionService.CheckUploadLimitsAsync, with the database counts given.
static (string? Error, int Counts) NewCheck(ISubscriptionStrategy strategy, long fileSizeBytes, int photosToday, int totalPhotos)
{
    var error = strategy.CheckFileSize(fileSizeBytes);
    if (error is not null) return (error, 0);

    error = strategy.CheckUploadsToday(photosToday);
    if (error is not null) return (error, 1);

    return (strategy.CheckTotalPhotos(totalPhotos), 2);
}
