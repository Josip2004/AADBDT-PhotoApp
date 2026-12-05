using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using PhotoApp.Api.Activity;
using PhotoApp.Api.Admin;
using PhotoApp.Api.Commands;
using PhotoApp.Api.Data;
using PhotoApp.Api.Models;
using PhotoApp.Api.Photos;
using PhotoApp.Api.Subscription;

var builder = WebApplication.CreateBuilder(args);

var frontendOrigin = "http://localhost:5173";

if (builder.Environment.IsDevelopment())
{
    EnvFileLoader.Load(builder.Environment.ContentRootPath);
}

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

builder.Services
    .AddAuthentication(IdentityConstants.BearerScheme)
    .AddBearerToken(IdentityConstants.BearerScheme);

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

builder.Services.AddCors(options =>
{
    options.AddPolicy("Frontend", policy =>
    {
        policy.WithOrigins(frontendOrigin)
              .AllowAnyHeader()
              .AllowAnyMethod()
              // Lets the React app read the download file name sent by the API.
              .WithExposedHeaders("Content-Disposition");
    });
});

var app = builder.Build();

// Development-only CLI command: dotnet run -- promote-admin user@example.com
// It exits here, so the web server never starts when this command is used.
if (args.FirstOrDefault() == "promote-admin")
{
    Environment.ExitCode = await PromoteAdminCommand.RunAsync(app, args);
    return;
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

app.UseCors("Frontend");

app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();

app.Run();
