using System.Text;
using CandidateSearch.Api;
using CandidateSearch.Api.Auth;
using CandidateSearch.Api.Data;
using CandidateSearch.Api.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;

// Load the nearest .env (the repo-root one in local dev) before configuration is built.
// Values already present in the environment (Docker, CI, production) win.
EnvFile.Load();

var builder = WebApplication.CreateBuilder(args);

// ---------- Configuration + startup checks ----------
var jwtOptions = builder.Configuration.GetSection(JwtOptions.SectionName).Get<JwtOptions>() ?? new JwtOptions();
if (jwtOptions.SigningKey.Length < 32 ||
    jwtOptions.SigningKey.StartsWith("replace-me", StringComparison.OrdinalIgnoreCase))
{
    throw new InvalidOperationException(
        "Jwt:SigningKey is missing, too short or still the example placeholder. Set Jwt__SigningKey in the " +
        "environment or the repo-root .env to a random value of at least 32 characters.");
}
if (string.IsNullOrWhiteSpace(jwtOptions.Issuer) || string.IsNullOrWhiteSpace(jwtOptions.Audience) ||
    jwtOptions.AccessTokenMinutes <= 0 || jwtOptions.RefreshTokenDays <= 0)
{
    throw new InvalidOperationException(
        "Jwt:Issuer, Jwt:Audience, Jwt:AccessTokenMinutes and Jwt:RefreshTokenDays must be configured.");
}

builder.Services.Configure<JwtOptions>(builder.Configuration.GetSection(JwtOptions.SectionName));

// ---------- Services ----------
builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("Default")));
builder.Services.AddScoped<TenantContext>();
builder.Services.AddScoped<TenantScope>();
builder.Services.AddScoped<CurrentUser>();
builder.Services.AddScoped<AuthService>();
builder.Services.AddScoped<CandidateSearchService>();
builder.Services.AddSingleton<JwtTokenService>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddControllers();
builder.Services.AddProblemDetails();

// ---------- JWT bearer authentication ----------
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        // Keep the raw claim names ("sub", "tid", ...) instead of remapping them to long WS-* URIs.
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = jwtOptions.Issuer,
            ValidateAudience = true,
            ValidAudience = jwtOptions.Audience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtOptions.SigningKey)),
            ValidateLifetime = true,
            RequireExpirationTime = true,
            ClockSkew = TimeSpan.Zero,
            NameClaimType = JwtClaims.Subject,
        };
        options.Events = new JwtBearerEvents
        {
            // Return a small JSON body with 401 instead of an empty response.
            OnChallenge = async context =>
            {
                context.HandleResponse();
                if (context.Response.HasStarted) return;
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsJsonAsync(new { message = "Unauthorized." });
            },
        };
    });
builder.Services.AddAuthorization();

// ---------- CORS ----------
var allowedOrigin = builder.Configuration["Cors:AllowedOrigin"] ?? "http://localhost:5173";
builder.Services.AddCors(options => options.AddDefaultPolicy(policy =>
    policy.WithOrigins(allowedOrigin).AllowAnyHeader().AllowAnyMethod()));

// ---------- Swagger / OpenAPI ----------
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo { Title = "Candidate Search API", Version = "v1" });
    options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Name = "Authorization",
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        In = ParameterLocation.Header,
        Description = "Paste the access token returned by POST /api/auth/login (Swagger adds the 'Bearer ' prefix).",
    });
    options.AddSecurityRequirement(document => new OpenApiSecurityRequirement
    {
        [new OpenApiSecuritySchemeReference("Bearer", document)] = new List<string>(),
    });
});

var app = builder.Build();

// Optional startup migration for Docker Compose: connects as the schema owner, never as the runtime role.
if (builder.Configuration.GetValue<bool>("Database:MigrateOnStartup"))
{
    using var scope = app.Services.CreateScope();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    var migrationConnection = builder.Configuration.GetConnectionString("Migrations")
        ?? throw new InvalidOperationException(
            "Database:MigrateOnStartup requires ConnectionStrings__Migrations (the schema owner connection).");
    var migrationOptions = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(migrationConnection).Options;
    using var migrationDb = new AppDbContext(migrationOptions, new TenantContext());
    migrationDb.Database.Migrate();
    logger.LogInformation("Database migrations applied.");
}

app.UseExceptionHandler();
app.UseSwagger();
app.UseSwaggerUI();
app.UseCors();
app.UseAuthentication();
app.UseMiddleware<TenantTransactionMiddleware>();
app.UseAuthorization();

app.MapControllers();
app.MapGet("/health", () => Results.Ok(new { status = "ok" })).AllowAnonymous();

app.Run();

// Exposed so the integration test project (WebApplicationFactory<Program>) can start the real app in-process.
public partial class Program;
