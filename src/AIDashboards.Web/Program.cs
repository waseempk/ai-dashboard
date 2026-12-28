using AIDashboards.Data;
using AIDashboards.Web.Components;
using AIDashboards.Web.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using MudBlazor.Services;

var resetting = args is [PasswordReset.Command, ..];
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    // The command is typed in any folder, and must find the installed settings.
    ContentRootPath = resetting ? AppContext.BaseDirectory : null,
});
// Does nothing unless Windows started the app as a service.
builder.Host.UseWindowsService(o => o.ServiceName = "AIDashboards");

var configured = builder.Configuration["DataDirectory"];
var dataDirectory = Path.GetFullPath(
    string.IsNullOrWhiteSpace(configured)
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AIDashboards")
        : configured,
    builder.Environment.ContentRootPath);
if (resetting) return await PasswordReset.RunAsync(args, dataDirectory, PasswordReset.AskHidden, Console.Out);
Directory.CreateDirectory(dataDirectory);

var errorFile = Path.Combine(dataDirectory, NetworkRules.ErrorFile);
string? problem;
try
{
    builder.Configuration.AddJsonFile(Path.Combine(dataDirectory, NetworkRules.SettingsFile), optional: true, reloadOnChange: false);
    // What was typed to start the app still wins.
    builder.Configuration.AddCommandLine(args);
    problem = NetworkRules.Problem(builder.Configuration);
}
catch (InvalidDataException error)
{
    problem = $"{NetworkRules.SettingsFile} cannot be read. {error.GetBaseException().Message}";
}
if (problem is not null)
{
    // A service has no window to show this in.
    File.WriteAllText(errorFile, problem);
    Console.Error.WriteLine($"AI Dashboards did not start. {problem}");
    return 1;
}
File.Delete(errorFile);

var keys = builder.Services.AddDataProtection()
    .SetApplicationName("AIDashboards")
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(dataDirectory, "keys")));
// Without this, keys saved to a folder are stored unencrypted.
if (OperatingSystem.IsWindows()) keys.ProtectKeysWithDpapi();

builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddMudServices();
builder.Services.AddDbContextFactory<AppDbContext>(o => o.UseSqlite($"Data Source={Path.Combine(dataDirectory, "app.db")}"));
builder.Services.AddSingleton(new AppPaths(dataDirectory));
builder.Services.AddSingleton<LoginThrottle>();
builder.Services.AddScoped<AccountService>();
builder.Services.AddScoped<ICurrentUser, CurrentUser>();
builder.Services.AddScoped<DashboardService>();
builder.Services.AddScoped<ConnectionService>();
builder.Services.AddScoped<AiSettingsService>();
builder.Services.AddScoped<ReviewService>();
builder.Services.AddScoped<AuditService>();
builder.Services.AddScoped<BackupService>();
builder.Services.AddHostedService<RefreshTimer>();

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(o =>
{
    o.LoginPath = "/login";
    // A page above the person's role sends them to their dashboard.
    o.AccessDeniedPath = "/";
    o.Cookie.Name = "aidashboards";
    o.Cookie.SameSite = SameSiteMode.Strict;
    // Always over https. Plain http only ever answers on this computer.
    o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
    o.ExpireTimeSpan = TimeSpan.FromDays(7);
    // A switched-off account, or one whose password changed, is signed out on its next request.
    o.Events.OnValidatePrincipal = async context =>
    {
        var factory = context.HttpContext.RequestServices.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        if (await AccountService.FindAsync(db, context.Principal!) is null) context.RejectPrincipal();
    };
});
builder.Services.AddAntiforgery(o => o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest);
builder.Services.AddAuthorization();
builder.Services.AddCascadingAuthenticationState();

var app = builder.Build();

await using (var db = await app.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
    await AppDatabase.UpgradeAsync(db);

if (!app.Environment.IsDevelopment())
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);

app.Use((context, next) =>
{
    context.Response.Headers.XContentTypeOptions = "nosniff";
    context.Response.Headers.XFrameOptions = "DENY";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    return next();
});

app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

app.MapStaticAssets().AllowAnonymous();
app.MapPost("/logout", async (HttpContext context) =>
{
    await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.LocalRedirect("/login");
});
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();

app.Run();
return 0;
