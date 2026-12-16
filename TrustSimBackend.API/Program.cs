using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using TrustSimBackend.API.Hubs;
using TrustSimBackend.API.Middlewares;
using TrustSimBackend.API.Services;
using TrustSimBackend.Application;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Auction.Hubs;
using TrustSimBackend.Infrastructure;
using TrustSimBackend.Infrastructure.Persistence;

// ─── 0. Nạp biến môi trường từ file .env (nếu có) ──────────────────────────────
var seedDemo = args.Contains("--seed-demo", StringComparer.Ordinal);
var demoEnvironment = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") == "Demo"
    || Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT") == "Demo";
var currentDir = Directory.GetCurrentDirectory();
var candidatePaths = new[]
{
    Path.Combine(currentDir, ".env"),
    Path.Combine(currentDir, "..", ".env"),
    Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".env"),
    Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "..", ".env")
};

foreach (var path in seedDemo || demoEnvironment || Environment.GetEnvironmentVariable("TRUSTSIM_API_TEST_MODE") == "isolated" ? Array.Empty<string>() : candidatePaths)
{
    if (File.Exists(path))
    {
        foreach (var line in File.ReadAllLines(path))
        {
            var trimmed = line.Trim();
            if (string.IsNullOrWhiteSpace(trimmed) || trimmed.StartsWith("#")) continue;
            var parts = trimmed.Split('=', 2);
            if (parts.Length == 2)
            {
                Environment.SetEnvironmentVariable(parts[0].Trim(), parts[1].Trim());
            }
        }
        break;
    }
}

var builder = WebApplication.CreateBuilder(args.Where(arg => arg != "--seed-demo").ToArray());
builder.Configuration.AddEnvironmentVariables();

// ─── 1. Đăng ký tầng Application & Infrastructure vào DI Container ─────────────
builder.Services.AddMemoryCache();
builder.Services.AddApplicationServices();
builder.Services.AddInfrastructureServices(builder.Configuration);

// ─── 2. Cấu hình Forwarded Headers (ngrok / Reverse Proxy) & CORS Hỗ trợ Truyền Cookie (Credentials) ──
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor
        | ForwardedHeaders.XForwardedProto
        | ForwardedHeaders.XForwardedHost;
    options.KnownNetworks.Clear();
    options.KnownProxies.Clear();
});

var corsSettings = builder.Configuration.GetSection(CorsSettings.SectionName).Get<CorsSettings>() ?? new CorsSettings();
var configuredCorsOrigins = corsSettings.AllowedOrigins
    .Where(o => !string.IsNullOrWhiteSpace(o))
    .Select(o => o.Trim().TrimEnd('/'))
    .ToHashSet(StringComparer.OrdinalIgnoreCase);

builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowTrustSimClients", policy =>
    {
        if (configuredCorsOrigins is { Count: > 0 })
        {
            policy.WithOrigins(configuredCorsOrigins.ToArray())
                .AllowAnyHeader()
                .AllowAnyMethod()
                .AllowCredentials();
        }
        else
        {
            policy.SetIsOriginAllowed(origin => true)
                .AllowAnyHeader()
                .AllowAnyMethod()
                .AllowCredentials();
        }
    });
});

// ─── 3. Cấu hình JWT Authentication Hỗ trợ Cả Header & HttpOnly Cookie ─────────
var jwtSettings = builder.Configuration.GetSection(JwtSettings.SectionName).Get<JwtSettings>()
    ?? throw new InvalidOperationException("Thiếu section cấu hình JwtSettings.");
if (string.IsNullOrWhiteSpace(jwtSettings.SecretKey) || jwtSettings.SecretKey.Length < 32)
{
    throw new InvalidOperationException("JwtSettings:SecretKey phải được cấu hình với độ dài tối thiểu 32 ký tự.");
}

builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
})
.AddJwtBearer(options =>
{
    options.RequireHttpsMetadata = false;
    options.SaveToken = true;
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuerSigningKey = true,
        IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSettings.SecretKey)),
        ValidateIssuer = true,
        ValidIssuer = jwtSettings.Issuer,
        ValidateAudience = true,
        ValidAudience = jwtSettings.Audience,
        ValidateLifetime = true,
        ClockSkew = TimeSpan.Zero,
        RoleClaimType = ClaimTypes.Role,
        NameClaimType = ClaimTypes.Name
    };

    // Cơ chế Hybrid Token Extraction: Query param (SignalR) -> Header Authorization -> HttpOnly Cookie
    options.Events = new JwtBearerEvents
    {
        OnMessageReceived = context =>
        {
            // 1. Kiểm tra access_token trong Query String (dành cho kết nối WebSocket SignalR)
            var accessToken = context.Request.Query["access_token"];
            var path = context.HttpContext.Request.Path;
            if (!string.IsNullOrEmpty(accessToken) && path.StartsWithSegments("/hubs"))
            {
                context.Token = accessToken;
                return Task.CompletedTask;
            }

            // 2. Kiểm tra Authorization Header (dành cho Mobile App / Postman / Swagger Authorize Modal)
            var authHeader = context.Request.Headers.Authorization.FirstOrDefault();
            if (!string.IsNullOrEmpty(authHeader) && authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                context.Token = authHeader["Bearer ".Length..].Trim();
                return Task.CompletedTask;
            }

            // 3. Nếu không có Header, trích xuất từ Cookie 'accessToken'
            if (context.Request.Cookies.TryGetValue("accessToken", out var cookieToken) && !string.IsNullOrWhiteSpace(cookieToken))
            {
                context.Token = cookieToken;
            }

            return Task.CompletedTask;
        }
    };
});

builder.Services.AddAuthorization();

// ─── 3.1. Cấu hình SignalR Hub & Realtime Services ──────────────────────────────
var signalRSettings = builder.Configuration.GetSection(SignalRSettings.SectionName).Get<SignalRSettings>() ?? new SignalRSettings();
builder.Services.AddSignalR(options =>
{
    options.EnableDetailedErrors = builder.Environment.IsDevelopment();
    options.KeepAliveInterval = TimeSpan.FromSeconds(signalRSettings.KeepAliveSeconds);
});
builder.Services.AddScoped<IAuctionRealtimeNotifier, AuctionRealtimeNotifier>();
builder.Services.AddScoped<IChatRealtimeService, SignalRChatRealtimeService>();

// ─── 4. Controllers và Swagger với hỗ trợ JWT Bearer, Cookie & XML Comments ──────
builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
    });
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "TrustSim API",
        Version = "v1",
        Description = "Hệ thống sàn giao dịch và đấu giá SIM số đẹp an toàn TrustSim tích hợp cổng SePay (Hỗ trợ xác thực qua HttpOnly Cookie & Bearer Token)"
    });

    // Cấu hình nút Authorize (hình ổ khóa) trên giao diện Swagger UI
    c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Description = "Nhập Token theo cú pháp: Bearer {your_token}. Lưu ý: Khi test trên Swagger UI, sau khi gọi Login/Register thành công, Swagger sẽ tự động gửi kèm HttpOnly Cookie nên không bắt buộc phải nhập Token vào đây.",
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
            Array.Empty<string>()
        }
    });

    // Tránh xung đột SchemaId khi có các DTO cùng tên ở các namespace khác nhau
    c.CustomSchemaIds(type => type.FullName?.Replace("+", ".") ?? type.Name);

    // Nạp XML Documentation để hiển thị ghi chú mô tả API trên Swagger
    var xmlFile = $"{Assembly.GetExecutingAssembly().GetName().Name}.xml";
    var xmlPath = Path.Combine(AppContext.BaseDirectory, xmlFile);
    if (File.Exists(xmlPath))
    {
        c.IncludeXmlComments(xmlPath);
    }
});

var app = builder.Build();

// ─── 5. Seed dữ liệu ban đầu khi ứng dụng khởi động ────────────────────────────
if (seedDemo && !app.Environment.IsEnvironment("Demo"))
    throw new InvalidOperationException("--seed-demo requires the Demo environment.");

if (app.Environment.IsEnvironment("Demo"))
{
    bool IsDemoHost(string host) => host is "127.0.0.1" or "localhost"
        || (Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true"
            && host is "host.docker.internal" or "postgres" or "redis" or "minio");
    var connection = new Npgsql.NpgsqlConnectionStringBuilder(builder.Configuration.GetConnectionString("DefaultConnection"));
    var redisConnection = builder.Configuration.GetConnectionString("Redis") ?? builder.Configuration["Redis:ConnectionString"];
    var redis = StackExchange.Redis.ConfigurationOptions.Parse(redisConnection ?? "");
    if (!IsDemoHost(connection.Host ?? "")
        || connection.Database?.StartsWith("trustsim_demo_", StringComparison.Ordinal) != true
        || redis.DefaultDatabase is not >= 1
        || redis.EndPoints.Count == 0
        || redis.EndPoints.Any(endpoint => endpoint switch
        {
            System.Net.DnsEndPoint dns => !IsDemoHost(dns.Host),
            System.Net.IPEndPoint ip => !System.Net.IPAddress.IsLoopback(ip.Address),
            _ => true
        }))
        throw new InvalidOperationException("Demo requires a local trustsim_demo_* database and a dedicated Redis database, accessed through localhost or the Docker host gateway.");

    var demoSettings = builder.Configuration.GetSection(DemoSettings.SectionName).Get<DemoSettings>() ?? new DemoSettings();
    if (seedDemo || demoSettings.AutoSeed)
    {
        if (!Uri.TryCreate(builder.Configuration["SoftHsm:BaseUrl"], UriKind.Absolute, out var hsmUri) || !IsDemoHost(hsmUri.Host)
            || !Uri.TryCreate(builder.Configuration["Minio:Endpoint"], UriKind.Absolute, out var minioUri) || !IsDemoHost(minioUri.Host))
            throw new InvalidOperationException("Demo seed requires local SoftHSM and MinIO endpoints.");


        await using var scope = app.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
        await context.Database.MigrateAsync();
        await new DemoDbSeeder(context, scope.ServiceProvider).SeedAsync();
        Console.WriteLine("TrustSim demo dataset ready.");
        if (seedDemo)
            return;
    }
}
else if (app.Environment.IsEnvironment("ApiTesting"))
{
    // Explicitly isolated test host: never load the workspace .env or run the application seeder.
    var testConnection = new Npgsql.NpgsqlConnectionStringBuilder(builder.Configuration.GetConnectionString("DefaultConnection"));
    if (Environment.GetEnvironmentVariable("TRUSTSIM_API_TEST_MODE") != "isolated"
        || testConnection.Database?.StartsWith("trustsim_apitests_", StringComparison.Ordinal) != true
        || testConnection.Host is not ("127.0.0.1" or "localhost"))
        throw new InvalidOperationException("ApiTesting requires an explicitly marked isolated loopback database.");
}
else
{
await using (var scope = app.Services.CreateAsyncScope())
{
    var context = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
    await context.Database.MigrateAsync();
    await DbSeeder.SeedAsync(context, scope.ServiceProvider);
}

}

// ─── 6. Middleware Pipeline ───────────────────────────────────────────────────────
// Middleware bắt lỗi toàn cục và định dạng JSON ApiResponse
// Xử lý X-Forwarded-Proto / X-Forwarded-Host từ ngrok / reverse proxy trước CORS và Cookie
app.UseForwardedHeaders();

app.UseMiddleware<GlobalExceptionMiddleware>();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI(c =>
    {
        c.SwaggerEndpoint("/swagger/v1/swagger.json", "TrustSim API v1");
        // Kích hoạt Swagger UI gửi kèm Cookie trong tất cả các request
        c.ConfigObject.AdditionalItems["withCredentials"] = true;
    });
}

// CORS phải đặt TRƯỚC UseHttpsRedirection để preflight OPTIONS request không bị redirect trước khi có CORS header
app.UseCors("AllowTrustSimClients");

app.UseHttpsRedirection();
app.UseStaticFiles();

// Thứ tự quan trọng: Authentication -> UserContextMiddleware -> Authorization
app.UseAuthentication();
app.UseMiddleware<UserContextMiddleware>();
app.UseAuthorization();

app.MapControllers();
app.MapHub<AuctionHub>("/hubs/auction");
app.MapHub<ChatHub>("/hubs/chat");

app.Run();

// Enables the integration host to exercise the real production pipeline.
public partial class Program { }
