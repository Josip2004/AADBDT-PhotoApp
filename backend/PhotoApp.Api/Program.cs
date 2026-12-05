using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using PhotoApp.Api.Activity;
using PhotoApp.Api.Admin;
using PhotoApp.Api.Auth;
using PhotoApp.Api.Commands;
using PhotoApp.Api.Data;
using PhotoApp.Api.Models;
using PhotoApp.Api.Photos;
using PhotoApp.Api.Subscription;

var builder = WebApplication.CreateBuilder(args);

if (builder.Environment.IsDevelopment())
{
    EnvFileLoader.Load(builder.Environment.ContentRootPath);
}

// The React app's origin (Frontend:Origin in appsettings.json). Checked at startup.
var frontendOrigin = FrontendOrigin.Read(builder.Configuration);

// Optional override, for example ConnectionStrings__PhotoApp in tests that use a disposable database.
// When it is not set, the normal local database from .env is used, exactly as before.
var connectionString = builder.Configuration.GetConnectionString("PhotoApp") ??
    $"Host=localhost;Port=5434;" +
    $"Database={Environment.GetEnvironmentVariable("POSTGRES_DB")};" +
    $"Username={Environment.GetEnvironmentVariable("POSTGRES_USER")};" +
    $"Password={Environment.GetEnvironmentVariable("POSTGRES_PASSWORD")}";

builder.Services.AddDbContext<AppDbContext>(options => options.UseNpgsql(connectionString));

builder.Services
    .AddIdentityCore<ApplicationUser>(options =>
    {
        options.Password.RequiredLength = 8;
        options.Password.RequireUppercase = true;
        options.Password.RequireLowercase = true;
        options.Password.RequireDigit = true;
        options.Password.RequireNonAlphanumeric = false;
        options.User.RequireUniqueEmail = true;
    })
    .AddRoles<IdentityRole>()
    .AddEntityFrameworkStores<AppDbContext>()
    .AddSignInManager()
    .AddDefaultTokenProviders();

// Bearer tokens (API clients) and the browser session cookie, chosen per request; see Auth/AuthenticationSetup.cs.
// Google and GitHub are added only when enabled and configured;
// their client IDs and secrets come from "dotnet user-secrets", never from files in the repository.
var externalProviders = builder.Services.AddPhotoAppAuthentication(builder.Configuration, frontendOrigin);

builder.Services.AddAuthorization();

builder.Services.AddSingleton<ISubscriptionStrategy, FreeStrategy>();
builder.Services.AddSingleton<ISubscriptionStrategy, ProStrategy>();
builder.Services.AddSingleton<ISubscriptionStrategy, GoldStrategy>();
builder.Services.AddScoped<SubscriptionService>();
builder.Services.AddScoped<PhotoUploadService>();
builder.Services.AddScoped<HashtagService>();
builder.Services.AddScoped<PhotoQueryService>();
builder.Services.AddScoped<PhotoEditService>();
builder.Services.AddScoped<PhotoDeleteService>();
builder.Services.AddScoped<PhotoDownloadService>();
// Google and GitHub accounts: find, register and link (used by the external sign-in endpoints from Step 9A.4).
builder.Services.AddScoped<ExternalLoginService>();
builder.Services.AddSingleton<ImageProcessor>();
// Photo storage, chosen by Storage:Provider (default Local: the folder PhotoStorage:RootPath, default "uploads").
// A wrong provider value stops the application right here. One storage object serves IPhotoStorage and its three
// parts; each class asks only for the part it needs (reader, writer or deleter).
builder.Services.AddPhotoStorage(builder.Configuration);
// Temporary files for encoding uploads (PhotoUpload:TempPath, default: the system temp folder; never the storage folder).
builder.Services.AddSingleton<UploadTempFolder>();

// Administrator features: read-only queries, and the Command pattern for changes.
builder.Services.AddScoped<AdminUserQueryService>();
builder.Services.AddScoped<AdminPhotoQueryService>();
builder.Services.AddScoped<AdminCommandFactory>();
builder.Services.AddScoped<AdminCommandInvoker>();
builder.Services.AddScoped<AdminActivityQueryService>();
builder.Services.AddScoped<AdminUserStatisticsService>();

// Observer pattern: these are the observers of the activity publisher.
// Registering one more IActivityObserver here is all it takes to add another observer.
builder.Services.AddScoped<IActivityObserver, DatabaseActivityObserver>();
builder.Services.AddScoped<IActivityObserver, ApplicationLogObserver>();
builder.Services.AddScoped<ActivityPublisher>();

builder.Services.AddControllers();
builder.Services.AddOpenApi();

// Two CORS policies for the one frontend origin; see Auth/CorsPolicies.cs.
builder.Services.AddPhotoAppCors(frontendOrigin);

var app = builder.Build();

// Development-only CLI command: dotnet run -- promote-admin user@example.com
// It exits here, so the web server never starts when this command is used.
if (args.FirstOrDefault() == "promote-admin")
{
    Environment.ExitCode = await PromoteAdminCommand.RunAsync(app, args);
    return;
}

foreach (var message in externalProviders.StartupMessages)
{
    app.Logger.LogInformation("{ExternalAuthMessage}", message);
}

// The storage settings are checked now, at startup, and not only at the first upload: this creates the storage
// (and logs its provider) and checks the upload temp folder. Nothing is written. A wrong setting stops the application.
app.Services.GetRequiredService<IPhotoStorage>();
app.Services.GetRequiredService<UploadTempFolder>();

using (var scope = app.Services.CreateScope())
{
    var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();

    foreach (var roleName in new[] { "User", "Admin" })
    {
        if (!await roleManager.RoleExistsAsync(roleName))
        {
            await roleManager.CreateAsync(new IdentityRole(roleName));
        }
    }
}

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

// Records one activity per logged request. It is first, so it also sees 401, 403 and 500 responses.
app.UseMiddleware<ActivityMiddleware>();

// Unexpected errors: ASP.NET Core logs the exception once, and the client only gets a short message.
// This runs in Development too, so stack traces, SQL errors and file paths are never sent.
// The middleware itself skips requests the client cancelled and responses that have already started.
app.UseExceptionHandler(new ExceptionHandlerOptions
{
    ExceptionHandler = async context =>
    {
        context.Response.ContentType = "text/plain; charset=utf-8";
        await context.Response.WriteAsync("An unexpected error occurred. Please try again.");
    }
});

app.UseHttpsRedirection();

app.UseCors(CorsPolicies.Frontend);

app.UseAuthentication();
// CSRF protection for the browser session cookie (exact frontend Origin). After authentication, because it must know
// whether a bearer token was valid; before authorization and the controllers, so a refused request changes nothing.
app.UseSessionOriginGuard();
app.UseAuthorization();

app.MapControllers();

app.Run();
