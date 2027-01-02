using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Scoreboard.WebApp.Components;
using Scoreboard.WebApp.Data;
using Scoreboard.WebApp.Endpoints;
using Scoreboard.WebApp.Middlewares;
using Scoreboard.WebApp.Observability;
using Scoreboard.WebApp.Security;
using Scoreboard.WebApp.Services;
using System.Security.Claims;

var builder = WebApplication.CreateBuilder(args);

const string clientCorsPolicy = "Client";

builder.Services.AddOpenApi();

builder.Services.AddDbContext<DataContext>(options =>
{
    options.UseNpgsql(builder.Configuration.GetConnectionString("Default"), npgsql => npgsql.MigrationsHistoryTable("MigrationHistory"));
    if (builder.Environment.IsDevelopment())
    {
        options.EnableSensitiveDataLogging().EnableDetailedErrors();
    }
});

builder.Services.AddAppHealthChecks();
builder.Services.AddSingleton<Loc>();
builder.Services.AddSingleton<LoginThrottle>();
builder.Services.AddSingleton<SessionRevalidator>();
builder.Services.AddScoped<AuthenticationStateProvider, RevalidatingAuthenticationStateProvider>();
builder.Services.AddCredentialRateLimiting();
builder.Services.AddScoped<AuthService>();
builder.Services.AddScoped<MobileAuthService>();
builder.Services.AddScoped<PasswordResetService>();
builder.Services.AddSingleton<IPasswordResetNotifier, LoggingPasswordResetNotifier>();

var jwt = builder.Configuration.GetSection("Jwt").Get<JwtSettings>() ?? new JwtSettings();
if (string.IsNullOrWhiteSpace(jwt.Key) && builder.Environment.IsDevelopment())
{
    jwt.Key = "development-only-signing-key-change-me-0123456789";
}

if (jwt.Key.Length < 32)
{
    throw new InvalidOperationException("Jwt:Key must be configured with at least 32 characters.");
}

builder.Services.AddSingleton(jwt);
builder.Services.AddSingleton<JwtTokenService>();
builder.Services.AddScoped<ClubService>();
builder.Services.AddScoped<TeamService>();
builder.Services.AddScoped<PlayerService>();
builder.Services.AddScoped<TableService>();
builder.Services.AddScoped<PricingService>();
builder.Services.AddScoped<ProductService>();
builder.Services.AddScoped<AssociationService>();
builder.Services.AddScoped<RegionService>();
builder.Services.AddScoped<CountryService>();
builder.Services.AddScoped<CityService>();
builder.Services.AddScoped<GeoSeedService>();
builder.Services.AddSingleton<OrganizationRunner>();
builder.Services.AddScoped<Scoreboard.WebApp.Services.Tournaments.CupService>();
builder.Services.AddScoped<StatsService>();
builder.Services.AddScoped<ExternalMatchService>();
builder.Services.AddScoped<PlayerProfileService>();
builder.Services.AddScoped<OrderService>();
builder.Services.AddScoped<ClientIdService>();
builder.Services.AddScoped<DevelopmentSeedService>();
builder.Services.AddScoped<SystemPlayerService>();
builder.Services.AddScoped<ScoreboardDataService>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<OrganizationService>();
builder.Services.AddScoped<IOrganizationService>(sp => sp.GetRequiredService<OrganizationService>());
builder.Services.AddScoped<TenantContext>();
builder.Services.AddScoped<ScopedRunner>();

builder.Services.AddCors(options =>
    options.AddPolicy(clientCorsPolicy, policy => policy
        .WithOrigins(builder.Configuration.GetSection("ClientOrigins").Get<string[]>() ??
            ["https://localhost:7272", "http://localhost:5098"])
        .AllowAnyHeader()
        .AllowAnyMethod()));

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.LoginPath = "/login";
        options.Cookie.Name = "BilliardIQAuth";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = builder.Environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
        options.ExpireTimeSpan = TimeSpan.FromDays(30);
        options.SlidingExpiration = true;
        options.Events.OnValidatePrincipal = CookieSessionValidation.ValidateAsync;
        options.Events.OnRedirectToLogin = context =>
        {
            if (context.Request.Path.StartsWithSegments("/api"))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Task.CompletedTask;
            }

            context.Response.Redirect(context.RedirectUri);
            return Task.CompletedTask;
        };
        options.Events.OnRedirectToAccessDenied = context =>
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        };
    });
builder.Services.AddAuthentication().AddJwtBearer(JwtSettings.Scheme, options =>
{
    options.MapInboundClaims = false;
    options.Events = new JwtBearerEvents { OnTokenValidated = JwtSessionValidation.ValidateAsync };
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = true,
        ValidIssuer = jwt.Issuer,
        ValidateAudience = true,
        ValidAudience = jwt.Audience,
        ValidateIssuerSigningKey = true,
        IssuerSigningKey = jwt.SigningKey,
        ValidateLifetime = true,
        ClockSkew = TimeSpan.FromMinutes(1),
        NameClaimType = ClaimTypes.Name,
        RoleClaimType = ClaimTypes.Role
    };
});
builder.Services.AddAuthorizationBuilder()
    .SetDefaultPolicy(new AuthorizationPolicyBuilder(CookieAuthenticationDefaults.AuthenticationScheme)
        .RequireAuthenticatedUser()
        .RequireAssertion(c => c.User.IsStaff())
        .Build())
    .AddPolicy(AuthClaims.StaffPolicy, policy => policy
        .AddAuthenticationSchemes(CookieAuthenticationDefaults.AuthenticationScheme)
        .RequireAuthenticatedUser()
        .RequireAssertion(c => c.User.IsStaff()))
    .AddPolicy(AuthClaims.StatsPolicy, policy => policy
        .AddAuthenticationSchemes(CookieAuthenticationDefaults.AuthenticationScheme)
        .RequireAuthenticatedUser()
        .RequireAssertion(c => c.User.IsStaff() || (c.User.IsPlayer() && !c.User.MustChangePassword())))
    .AddPolicy(AuthClaims.PlayerAccountPolicy, policy => policy
        .AddAuthenticationSchemes(CookieAuthenticationDefaults.AuthenticationScheme)
        .RequireAuthenticatedUser()
        .RequireAssertion(c => c.User.IsPlayer()))
    .AddPolicy(AuthClaims.ManagePolicy, policy => policy
        .AddAuthenticationSchemes(CookieAuthenticationDefaults.AuthenticationScheme)
        .RequireAuthenticatedUser()
        .RequireAssertion(c => c.User.IsStaff())
        .RequireRole(nameof(StaffRole.Owner), nameof(StaffRole.Manager)))
    .AddPolicy(JwtSettings.MobileAnyPolicy, policy => policy
        .AddAuthenticationSchemes(JwtSettings.Scheme)
        .RequireAuthenticatedUser())
    .AddPolicy(JwtSettings.MobilePolicy, policy => policy
        .AddAuthenticationSchemes(JwtSettings.Scheme)
        .RequireAuthenticatedUser()
        .RequireAssertion(c => c.User.HasOrganization() && c.User.FindFirst(MobileClaims.MustChangePassword) is null))
    .AddPolicy(JwtSettings.MobileManagerPolicy, policy => policy
        .AddAuthenticationSchemes(JwtSettings.Scheme)
        .RequireAuthenticatedUser()
        .RequireAssertion(c => c.User.HasOrganization() && c.User.FindFirst(MobileClaims.MustChangePassword) is null
            && (c.User.IsInRole(MobileClaims.Admin) || c.User.IsInRole(MobileClaims.Manager))))
    .AddPolicy(JwtSettings.MobileAdminPolicy, policy => policy
        .AddAuthenticationSchemes(JwtSettings.Scheme)
        .RequireAuthenticatedUser()
        .RequireAssertion(c => c.User.HasOrganization() && c.User.FindFirst(MobileClaims.MustChangePassword) is null
            && c.User.IsInRole(MobileClaims.Admin)))
    .AddPolicy(JwtSettings.MobilePlayerPolicy, policy => policy
        .AddAuthenticationSchemes(JwtSettings.Scheme)
        .RequireAuthenticatedUser()
        .RequireAssertion(c => c.User.HasOrganization() && c.User.FindFirst(MobileClaims.MustChangePassword) is null
            && c.User.IsInRole(MobileClaims.Player)));
builder.Services.AddCascadingAuthenticationState();

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

var keysPath = builder.Configuration["DataProtection:KeysPath"];
if (!string.IsNullOrWhiteSpace(keysPath))
{
    builder.Services.AddDataProtection()
        .PersistKeysToFileSystem(new DirectoryInfo(keysPath))
        .SetApplicationName("BilliardIQ");
}

builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
});

builder.AddTelemetry();

var app = builder.Build();

if (app.Configuration.GetValue("Database:MigrateOnStartup", app.Environment.IsDevelopment()))
{
    using var scope = app.Services.CreateScope();
    var migrationContext = scope.ServiceProvider.GetRequiredService<DataContext>();
    var migratorConnection = app.Configuration.GetConnectionString("Migrator");
    if (!string.IsNullOrWhiteSpace(migratorConnection))
    {
        migrationContext.Database.SetConnectionString(migratorConnection);
    }

    await migrationContext.Database.MigrateAsync();
}

using (var backfillScope = app.Services.CreateScope())
{
    await backfillScope.ServiceProvider.GetRequiredService<ClientIdService>().EnsureAllAsync();
    await backfillScope.ServiceProvider.GetRequiredService<SystemPlayerService>().EnsureAllAsync();
    await backfillScope.ServiceProvider.GetRequiredService<GeoSeedService>().EnsureAllAsync();
}

foreach (var account in app.Configuration.GetSection("Seed:Accounts").GetChildren())
{
    var email = account["Email"];
    var password = account["Password"];
    if (string.IsNullOrEmpty(email) || string.IsNullOrEmpty(password)) continue;

    using var scope = app.Services.CreateScope();
    var normalized = email.Trim().ToLowerInvariant();
    var platformAdmin = account.GetValue<bool>("PlatformAdmin");
    var seedDb = scope.ServiceProvider.GetRequiredService<DataContext>();
    if (await seedDb.UserSet.AnyAsync(u => u.Email == normalized))
    {
        if (platformAdmin)
        {
            await seedDb.UserSet.Where(u => u.Email == normalized)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.OrganizationId, (int?)null).SetProperty(x => x.IsPlatformAdmin, true));
        }

        continue;
    }

    var registered = await scope.ServiceProvider.GetRequiredService<AuthService>().RegisterOrganizationAsync(
        account["OrganizationName"] ?? "Demo Salon", account["Name"] ?? "Admin", email, password, account["Country"], account["Currency"], account["Language"]);
    if (platformAdmin)
    {
        await seedDb.UserSet.Where(u => u.Id == registered.User.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.OrganizationId, (int?)null).SetProperty(x => x.IsPlatformAdmin, true));
    }
}

if (app.Environment.IsDevelopment())
{
    foreach (var account in app.Configuration.GetSection("Seed:Accounts").GetChildren())
    {
        if (string.IsNullOrWhiteSpace(account["Email"]) || string.IsNullOrWhiteSpace(account["ClientId"]))
        {
            continue;
        }

        using var scope = app.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<DevelopmentSeedService>()
            .EnsureClientAsync(account["Email"]!, account["ClientId"]!, account.GetValue("ScoreboardTableNo", 1));
    }
}

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}
else
{
    app.UseHsts();
}

if (app.Configuration.GetValue<bool>("Api:AllowHttp"))
{
    app.UseWhen(
        context => !context.Request.Path.StartsWithSegments("/api")
            && !context.Request.Path.StartsWithSegments("/Players")
            && !context.Request.Path.StartsWithSegments(HealthEndpoints.BasePath),
        branch => branch.UseHttpsRedirection());
}
else
{
    app.UseWhen(
        context => !context.Request.Path.StartsWithSegments(HealthEndpoints.BasePath),
        branch => branch.UseHttpsRedirection());
}

var cultures = Loc.Languages.Select(l => l.Code).ToArray();
app.UseRequestLocalization(options => options
    .SetDefaultCulture(Loc.DefaultLanguage)
    .AddSupportedCultures(cultures)
    .AddSupportedUICultures(cultures));

app.UseCors(clientCorsPolicy);

app.UseAntiforgery();

app.Use((context, next) =>
{
    context.Response.Headers.XContentTypeOptions = "nosniff";
    return next(context);
});

app.UseStaticFiles();
app.MapStaticAssets();

app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

app.UseMiddleware<ClientIdMiddleware>();

app.MapHealthEndpoints();
app.MapClubsEndpoints();
app.MapPlayersEndpoints();
app.MapMatchStatsEndpoints();
app.MapTeamsEndpoints();
app.MapAuthEndpoints();
app.MapOrganizationEndpoints();
app.MapScoreboardEndpoints();
app.MapMobileEndpoints();
app.MapMobileManageEndpoints();
app.MapMobileExternalMatchEndpoints();
app.MapMobileStatsEndpoints();
app.MapMobileProfileEndpoints();

app.MapPost("/culture", async (HttpContext context, DataContext db, SystemPlayerService systemPlayers, [FromForm] string lang, [FromForm] string? returnUrl) =>
{
    if (Loc.Languages.Any(l => l.Code == lang))
    {
        if (context.User.IsStaff() && context.User.FindFirst(AuthClaims.OrganizationId) is not null)
        {
            var organizationId = context.User.GetOrganizationId();
            await db.OrganizationSet.Where(o => o.Id == organizationId).ExecuteUpdateAsync(o => o.SetProperty(x => x.Language, lang));
            await systemPlayers.NotifyLanguageChangedAsync(organizationId);
        }

        context.Response.Cookies.Append(
            CookieRequestCultureProvider.DefaultCookieName,
            CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(lang)),
            new CookieOptions { Expires = DateTimeOffset.UtcNow.AddYears(1), IsEssential = true, Path = "/", SameSite = SameSiteMode.Lax });
    }

    var isLocal = !string.IsNullOrEmpty(returnUrl) && returnUrl.StartsWith('/') && !returnUrl.StartsWith("//") && !returnUrl.StartsWith("/\\");
    return Results.LocalRedirect(isLocal ? returnUrl! : "/");
}).DisableAntiforgery();

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();
