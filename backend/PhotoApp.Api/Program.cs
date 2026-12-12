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

var frontendOrigin = FrontendOrigin.Read(builder.Configuration);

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
builder.Services.AddScoped<ExternalLoginService>();
builder.Services.AddSingleton<ImageProcessor>();
builder.Services.AddPhotoStorage(builder.Configuration);
builder.Services.AddSingleton<UploadTempFolder>();

builder.Services.AddScoped<AdminUserQueryService>();
builder.Services.AddScoped<AdminPhotoQueryService>();
builder.Services.AddScoped<AdminCommandFactory>();
builder.Services.AddScoped<AdminCommandInvoker>();
builder.Services.AddScoped<AdminActivityQueryService>();
builder.Services.AddScoped<AdminUserStatisticsService>();

builder.Services.AddScoped<IActivityObserver, DatabaseActivityObserver>();
builder.Services.AddScoped<IActivityObserver, ApplicationLogObserver>();
builder.Services.AddScoped<ActivityPublisher>();

builder.Services.AddControllers();
builder.Services.AddOpenApi();

builder.Services.AddPhotoAppCors(frontendOrigin);

var app = builder.Build();

if (args.FirstOrDefault() == "promote-admin")
{
    Environment.ExitCode = await PromoteAdminCommand.RunAsync(app, args);
    return;
}

foreach (var message in externalProviders.StartupMessages)
{
    app.Logger.LogInformation("{ExternalAuthMessage}", message);
}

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

app.UseMiddleware<ActivityMiddleware>();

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
app.UseSessionOriginGuard();
app.UseAuthorization();

app.MapControllers();

app.Run();
