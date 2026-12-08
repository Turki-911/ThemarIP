using System;
using System.Collections.Generic;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;
using ThemarIP.API.Middleware;
using ThemarIP.Application.Common.Interfaces;
using ThemarIP.Application.Services;
using ThemarIP.Infrastructure.Persistence;
using ThemarIP.Infrastructure.Security;
using ThemarIP.Infrastructure.ExternalApis;
using ThemarIP.Application.Interfaces.Statements;
using ThemarIP.Infrastructure.Services.Statements;

var builder = WebApplication.CreateBuilder(args);

var portEnv = Environment.GetEnvironmentVariable("PORT");
if (!string.IsNullOrEmpty(portEnv))
{
    builder.WebHost.UseUrls($"http://0.0.0.0:{portEnv}");
}

// 1. Add CORS Support
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        policy.AllowAnyOrigin()
              .AllowAnyHeader()
              .AllowAnyMethod();
    });
});

// 2. Add Database Context (Supports Sqlite with persistent volume or bundled themarip.db)
var sqliteConnectionString = builder.Configuration.GetConnectionString("SqliteConnection") ?? "Data Source=themarip.db";
var railwayVolumePath = Environment.GetEnvironmentVariable("RAILWAY_VOLUME_MOUNT_PATH");
if (!string.IsNullOrEmpty(railwayVolumePath) && System.IO.Directory.Exists(railwayVolumePath))
{
    var volumeDbFile = System.IO.Path.Combine(railwayVolumePath, "themarip.db");
    if (!System.IO.File.Exists(volumeDbFile) && System.IO.File.Exists("themarip.db"))
    {
        System.IO.File.Copy("themarip.db", volumeDbFile, overwrite: false);
    }
    sqliteConnectionString = $"Data Source={volumeDbFile}";
}

builder.Services.AddDbContext<ApplicationDbContext>(options =>
{
    options.UseSqlite(sqliteConnectionString, b => b.MigrationsAssembly(typeof(ApplicationDbContext).Assembly.FullName));
    options.ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.PendingModelChangesWarning));
});

builder.Services.AddScoped<IApplicationDbContext>(provider => provider.GetRequiredService<ApplicationDbContext>());

// 3. Add Security Services
builder.Services.AddScoped<IPasswordHasher, BcryptPasswordHasher>();
builder.Services.AddScoped<IJwtTokenGenerator, JwtTokenGenerator>();

// 4. Add Application Services
builder.Services.AddScoped<IAuthService, AuthService>();
builder.Services.AddScoped<IPdfExtractorService, PdfExtractorService>();
builder.Services.AddScoped<IBankDetectorService, BankDetectorService>();
builder.Services.AddScoped<ITransactionNormalizerService, TransactionNormalizerService>();
builder.Services.AddScoped<IStatementService, StatementService>();
builder.Services.AddScoped<ITransactionService, TransactionService>();
builder.Services.AddScoped<ISubscriptionService, SubscriptionService>();
builder.Services.AddScoped<IAdminService, AdminService>();
builder.Services.AddScoped<INboConfigService, NboConfigService>();
builder.Services.AddScoped<IBankMuscatPdfParser, BankMuscatPdfParser>();
builder.Services.AddScoped<IStatementExtractionService, StatementExtractionService>();
builder.Services.AddScoped<IBankNotificationParserService, BankNotificationParserService>();
builder.Services.AddScoped<IMailboxPullerService, MailboxPullerService>();
builder.Services.AddScoped<ThemarIP.Application.DTOs.Sms.ISmsProcessingService, ThemarIP.Infrastructure.Services.Sms.SmsProcessingService>();
builder.Services.AddScoped<ThemarIP.Application.Common.Interfaces.IBankTransactionMessageParserService, ThemarIP.Infrastructure.Services.Sms.BankTransactionMessageParserService>();
builder.Services.AddScoped<ThemarIP.Application.Common.Interfaces.ITransactionNotificationService, ThemarIP.Infrastructure.Services.Notifications.TransactionNotificationService>();

// 4b. Add NBO API Service
builder.Services.AddHttpClient("NboApi", client =>
{
    client.DefaultRequestHeaders.Add("Accept", "application/json");
}).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.HttpClientHandler
{
    ServerCertificateCustomValidationCallback = (message, cert, chain, errors) => true // sandbox self-signed cert
});
builder.Services.AddScoped<INboApiService, NboApiService>();

// 5. Add Controllers
builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles;
    });

// 6. Configure JWT Authentication
var secretKey = builder.Configuration["JwtSettings:Secret"] ?? "ThemarIPSecretKeyForJWTAuthentication2026SuperSecureKey!";
var issuer = builder.Configuration["JwtSettings:Issuer"] ?? "ThemarIP.API";
var audience = builder.Configuration["JwtSettings:Audience"] ?? "ThemarIP.Client";

builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
})
.AddJwtBearer(options =>
{
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = true,
        ValidateAudience = true,
        ValidateLifetime = false, // Allow background SMS listeners & iOS Shortcuts tokens to continue ingesting without 24h expiry drops
        ValidateIssuerSigningKey = true,
        ValidIssuer = issuer,
        ValidAudience = audience,
        IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secretKey))
    };

    options.Events = new JwtBearerEvents
    {
        OnMessageReceived = context =>
        {
            var authHeader = context.Request.Headers["Authorization"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(authHeader))
            {
                if (authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                {
                    context.Token = authHeader.Substring("Bearer ".Length).Trim();
                }
                else
                {
                    context.Token = authHeader.Trim();
                }
            }

            if (string.IsNullOrEmpty(context.Token))
            {
                var apiKeyHeader = context.Request.Headers["X-API-Key"].FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(apiKeyHeader))
                {
                    context.Token = apiKeyHeader.Trim();
                }
                else if (context.Request.Query.TryGetValue("token", out var queryToken))
                {
                    context.Token = queryToken.FirstOrDefault()?.Trim();
                }
            }

            return Task.CompletedTask;
        }
    };
});

builder.Services.AddAuthorization();

// 7. Configure Swagger with OpenAPI
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "ThemarIP Web API",
        Version = "v1",
        Description = "Core Web API for Themar Card Management & Statement Processing built with Clean Architecture."
    });

    var securityScheme = new OpenApiSecurityScheme
    {
        Name = "Authorization",
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        In = ParameterLocation.Header,
        Description = "Enter JWT Bearer token"
    };

    options.AddSecurityDefinition("Bearer", securityScheme);

    options.AddSecurityRequirement((doc) => new OpenApiSecurityRequirement
    {
        [new OpenApiSecuritySchemeReference("Bearer", doc)] = new List<string>()
    });
});

var app = builder.Build();

// 8. Auto-migrate and Seed Database
using (var scope = app.Services.CreateScope())
{
    var services = scope.ServiceProvider;
    try
    {
        var dbContext = services.GetRequiredService<ApplicationDbContext>();
        var passwordHasher = services.GetRequiredService<IPasswordHasher>();
        await DbInitializer.SeedAsync(dbContext, passwordHasher);
        var messageParser = services.GetRequiredService<ThemarIP.Application.Common.Interfaces.IBankTransactionMessageParserService>();
        await messageParser.BackfillExistingTransactionsAsync();
    }
    catch (Exception ex)
    {
        var logger = services.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Program>>();
        logger.LogError(ex, "An error occurred during database migration / seeding.");
    }
}

// 9. Configure Request Pipeline
app.UseMiddleware<GlobalExceptionHandlingMiddleware>();

if (app.Environment.IsDevelopment() || app.Environment.IsProduction())
{
    app.UseSwagger();
    app.UseSwaggerUI(c =>
    {
        c.SwaggerEndpoint("/swagger/v1/swagger.json", "ThemarIP.API v1");
        c.RoutePrefix = "swagger";
    });
}

app.UseCors();

var contentTypeProvider = new Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider();
contentTypeProvider.Mappings[".wasm"] = "application/wasm";
contentTypeProvider.Mappings[".apk"] = "application/vnd.android.package-archive";
contentTypeProvider.Mappings[".json"] = "application/json";

app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    ContentTypeProvider = contentTypeProvider,
    ServeUnknownFileTypes = true,
    OnPrepareResponse = ctx =>
    {
        var path = ctx.File.Name;
        if (path.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".js", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".css", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Context.Response.Headers["Cache-Control"] = "no-cache, no-store, must-revalidate";
            ctx.Context.Response.Headers["Pragma"] = "no-cache";
            ctx.Context.Response.Headers["Expires"] = "0";
        }
        if (path.Equals("themarip.apk", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Context.Response.Headers["Content-Disposition"] = "attachment; filename=\"ThemarIP-v1.0.6.apk\"";
        }
    }
});

app.UseAuthentication();
app.UseAuthorization();
app.MapGet("/admin", () => Results.Redirect("/admin/index.html"));
app.MapGet("/admin/", () => Results.Redirect("/admin/index.html"));
app.MapGet("/app/themarip.apk", () => Results.Redirect("/themarip.apk"));
app.MapGet("/admin/themarip.apk", () => Results.Redirect("/themarip.apk"));
app.MapGet("/themarip-sms.apk", () => Results.Redirect("/themarip.apk"));
app.MapGet("/privacy", () => Results.Redirect("/legal/privacy.html"));
app.MapGet("/terms", () => Results.Redirect("/legal/terms.html"));
app.MapGet("/account-deletion", () => Results.Redirect("/legal/account-deletion.html"));
app.MapControllers();
app.MapFallbackToFile("index.html");

// 10. Health & Infrastructure Diagnostics Endpoint
app.MapGet("/api/health", async (ApplicationDbContext db) =>
{
    try
    {
        var canConnect = await db.Database.CanConnectAsync();
        var catCount = await db.PfmCategories.CountAsync();
        var txCount = await db.PfmTransactions.CountAsync();
        return Results.Ok(new
        {
            status = "Healthy",
            service = "ThemarIP.API",
            version = "2.4.0",
            timestamp = DateTime.UtcNow,
            database = new
            {
                provider = "Sqlite",
                connected = canConnect,
                categories = catCount,
                transactions = txCount
            }
        });
    }
    catch (Exception ex)
    {
        return Results.Json(new
        {
            status = "Degraded",
            service = "ThemarIP.API",
            error = ex.Message,
            timestamp = DateTime.UtcNow
        }, statusCode: 500);
    }
});

app.Run();
