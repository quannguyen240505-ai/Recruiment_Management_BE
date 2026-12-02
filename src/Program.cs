using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Recruitment.Api.Data;
using Microsoft.AspNetCore.Identity;
using Recruitment.Api.Entities;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using System.Text;
using Microsoft.OpenApi.Models;
using Recruitment.Api.Services.Auth;
using Recruitment.Api.Services.Jobs;
using Recruitment.Api.Services.Favorites;
using Recruitment.Api.Services.Cvs;
using Recruitment.Api.Services.Applications;


var builder = WebApplication.CreateBuilder(args);

// ---- Services (DI) ----
builder.Services
    .AddControllers()
    .AddJsonOptions(o =>
    {
        // Enum trß║ú vß╗ü dß║íng OPEN, FULL_TIME... (khß╗¢p API Specification)
        o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseUpper));
    });

builder.Services.AddEndpointsApiExplorer();

// 1. Cß║ñU H├îNH SWAGGER ─Éß╗é NHß║¼P TOKEN (Th├¬m mß╗¢i)
builder.Services.AddSwaggerGen(c =>
{
    c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Description = "Nhß║¡p JWT Token theo format: Bearer {token}",
        Name = "Authorization",
        In = ParameterLocation.Header,
        Type = SecuritySchemeType.ApiKey,
        Scheme = "Bearer"
    });
    c.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference
                {
                    Type = ReferenceType.SecurityScheme,
                    Id = "Bearer"
                }
            },
            new string[] {}
        }
    });
});

builder.Services.AddHealthChecks();

// --- Cß║ñU H├îNH DATABASE & Bß║óO Mß║¼T (SCRUM-128) ---
builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlServer(builder.Configuration.GetConnectionString("DefaultConnection")));

builder.Services.AddScoped<IPasswordHasher<User>, PasswordHasher<User>>();
builder.Services.AddScoped<IAuthService, AuthService>();
builder.Services.AddScoped<JwtTokenService>();
builder.Services.AddScoped<IGoogleTokenValidator, GoogleTokenValidator>();

builder.Services.AddDataProtection();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddOptions<PasswordResetOptions>()
    .Bind(builder.Configuration.GetSection("PasswordReset"))
    .Validate(o => o.TokenLifetimeMinutes is >= 1 and <= 60, "Token lifetime must be 1ΓÇô60 minutes.")
    .Validate(o => o.SmtpPort is >= 1 and <= 65535, "SMTP port is invalid.")
    .ValidateOnStart();
builder.Services.AddScoped<IPasswordResetEmailSender, SmtpPasswordResetEmailSender>();
builder.Services.AddScoped<IPasswordResetService, PasswordResetService>();
builder.Services.AddScoped<PasswordResetDeliveryService>();
builder.Services.AddHostedService<PasswordResetDeliveryWorker>();
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("password-reset", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10, Window = TimeSpan.FromMinutes(1), QueueLimit = 0
            }));
});

// --- Cß║ñU H├îNH CORS (Cho ph├⌐p Angular gß╗ìi API) ---
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowAngular", policy =>
    {
        policy.WithOrigins("http://localhost:4200") // Cß╗òng mß║╖c ─æß╗ïnh cß╗ºa Angular
              .AllowAnyHeader()
              .AllowAnyMethod()
              .AllowCredentials();
    });
});

// --- Cß║ñU H├îNH JWT AUTHENTICATION ---
var jwtKey = builder.Configuration["Jwt:Key"] ?? throw new InvalidOperationException("JWT Key is not configured.");
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = builder.Configuration["Jwt:Issuer"],
            ValidAudience = builder.Configuration["Jwt:Audience"],
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey))
        };
        // Check the current credential state only after normal JWT signature/lifetime validation.
        options.Events = new JwtBearerEvents
        {
            OnTokenValidated = async context =>
            {
                var userId = context.Principal?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
                    ?? context.Principal?.FindFirst("sub")?.Value;
                var stamp = context.Principal?.FindFirst(JwtTokenService.PasswordSessionClaim)?.Value;
                if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(stamp))
                {
                    context.Fail("Session is invalid. Please sign in again.");
                    return;
                }

                var db = context.HttpContext.RequestServices.GetRequiredService<AppDbContext>();
                var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(
                    u => u.UserId == userId, context.HttpContext.RequestAborted);
                if (user == null || !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(stamp),
                    Encoding.UTF8.GetBytes(JwtTokenService.CreatePasswordSession(user, jwtKey))))
                {
                    context.Fail("Session is invalid. Please sign in again.");
                }
            }
        };
    });

// 2. Cß║ñU H├îNH PH├éN QUYß╗ÇN POLICIES (Th├¬m mß╗¢i)
builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("RequireCandidateRole", policy => policy.RequireRole("CANDIDATE"));
    options.AddPolicy("RequireRecruiterRole", policy => policy.RequireRole("RECRUITER"));
    options.AddPolicy("RequireAdminRole", policy => policy.RequireRole("ADMIN"));
});

// 3. Cß║ñU H├îNH QUY ╞»ß╗ÜC Lß╗ûI CHUß║¿N (Th├¬m mß╗¢i)
builder.Services.AddProblemDetails();

builder.Services.AddScoped<IJobService, JobService>();
builder.Services.AddScoped<IFavoriteJobService, FavoriteJobService>();
builder.Services.AddScoped<ICvService, CvService>();
builder.Services.AddScoped<IJobApplicationService, JobApplicationService>();
builder.Services.AddScoped<ApplicationService>();
builder.Services.AddScoped<Recruitment.Api.Services.Candidate.CandidateProfileService>();

var app = builder.Build();

// ---- Middleware pipeline ----
// 4. Xß╗¼ L├¥ Lß╗ûI TO├ÇN Cß╗ñC (Th├¬m mß╗¢i)
app.UseExceptionHandler();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseHttpsRedirection();

app.UseRouting();
app.UseCors("AllowAngular");

app.UseRateLimiter();

app.UseAuthentication();
app.UseAuthorization(); // ─É├ú x├│a d├▓ng bß╗ï lß║╖p lß║íi

app.MapControllers();
app.MapHealthChecks("/health");   // d├╣ng cho kiß╗âm tra hß║í tß║ºng / CI

app.Run();

// Entry point exposed for in-process HTTP integration tests.
public partial class Program { }
