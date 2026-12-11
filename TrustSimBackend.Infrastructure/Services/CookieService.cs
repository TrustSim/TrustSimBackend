using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;

namespace TrustSimBackend.Infrastructure.Services;

/// <summary>
/// Triển khai ICookieService quản lý trích xuất và đính kèm HttpOnly Cookies cho Access Token và Refresh Token.
/// Tự động hỗ trợ SameSite=None; Secure; HttpOnly (kèm Partitioned) khi request đi qua HTTPS cross-site (vd: ngrok)
/// và giữ SameSite=Strict/Lax an toàn cho môi trường same-site.
/// </summary>
public class CookieService : ICookieService
{
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly IHostEnvironment _environment;
    private readonly AuthCookieSettings _settings;

    public CookieService(
        IHttpContextAccessor httpContextAccessor,
        IHostEnvironment environment,
        IOptions<AuthCookieSettings>? cookieOptions = null)
    {
        _httpContextAccessor = httpContextAccessor;
        _environment = environment;
        _settings = cookieOptions?.Value ?? new AuthCookieSettings();
    }

    public void SetAuthCookies(string accessToken, DateTime accessTokenExpiresAt, string refreshToken, DateTime refreshTokenExpiresAt)
    {
        var context = _httpContextAccessor.HttpContext;
        if (context == null) return;

        // 1. Cấu hình Cookie cho Access Token
        var accessCookieOptions = BuildCookieOptions(context, "/", new DateTimeOffset(accessTokenExpiresAt));
        context.Response.Cookies.Append("accessToken", accessToken, accessCookieOptions);

        // 2. Cấu hình Cookie cho Refresh Token (giới hạn Path=/api/auth để giảm bề mặt phơi nhiễm)
        var refreshCookieOptions = BuildCookieOptions(context, "/api/auth", new DateTimeOffset(refreshTokenExpiresAt));
        context.Response.Cookies.Append("refreshToken", refreshToken, refreshCookieOptions);
    }

    public void ClearAuthCookies()
    {
        var context = _httpContextAccessor.HttpContext;
        if (context == null) return;

        context.Response.Cookies.Delete("accessToken", BuildCookieOptions(context, "/", expires: null));
        context.Response.Cookies.Delete("refreshToken", BuildCookieOptions(context, "/api/auth", expires: null));
    }

    public string? GetRefreshToken()
    {
        return _httpContextAccessor.HttpContext?.Request.Cookies["refreshToken"];
    }

    public string? GetAccessToken()
    {
        return _httpContextAccessor.HttpContext?.Request.Cookies["accessToken"];
    }

    internal CookieOptions BuildCookieOptions(HttpContext context, string path, DateTimeOffset? expires)
    {
        var isProduction = _environment.IsProduction();
        var isHttps = IsHttpsRequest(context.Request);
        var isCrossSite = IsCrossSiteRequest(context.Request);

        var mode = (_settings.SameSiteMode ?? "Auto").Trim();
        SameSiteMode sameSite;
        bool secure;

        if (mode.Equals("None", StringComparison.OrdinalIgnoreCase))
        {
            sameSite = SameSiteMode.None;
            secure = true; // Trình duyệt bắt buộc Secure=true khi SameSite=None
        }
        else if (mode.Equals("Strict", StringComparison.OrdinalIgnoreCase))
        {
            sameSite = SameSiteMode.Strict;
            secure = isProduction || isHttps;
        }
        else if (mode.Equals("Lax", StringComparison.OrdinalIgnoreCase))
        {
            sameSite = SameSiteMode.Lax;
            secure = isProduction || isHttps;
        }
        else
        {
            // Auto: phân biệt HTTPS cross-site (vd: localhost/LAN gọi API qua ngrok) với same-site
            if (isHttps && isCrossSite)
            {
                sameSite = SameSiteMode.None;
                secure = true;
            }
            else if (isProduction)
            {
                sameSite = SameSiteMode.Strict;
                secure = true;
            }
            else
            {
                sameSite = SameSiteMode.Lax;
                secure = isHttps;
            }
        }

        var options = new CookieOptions
        {
            HttpOnly = true,
            Secure = secure,
            SameSite = sameSite,
            Path = path,
            Expires = expires
        };

        if (sameSite == SameSiteMode.None && secure && _settings.PartitionedWhenCrossSite)
        {
            options.Extensions.Add("Partitioned");
        }

        return options;
    }

    private static bool IsHttpsRequest(HttpRequest request)
    {
        if (request.IsHttps) return true;

        var forwardedProto = request.Headers["X-Forwarded-Proto"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(forwardedProto))
        {
            var firstProto = forwardedProto.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
            if (string.Equals(firstProto, "https", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsCrossSiteRequest(HttpRequest request)
    {
        var originHeader = request.Headers.Origin.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(originHeader) || !Uri.TryCreate(originHeader, UriKind.Absolute, out var originUri))
        {
            return false;
        }

        var requestHost = request.Headers["X-Forwarded-Host"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(requestHost))
        {
            requestHost = requestHost.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        }
        else
        {
            requestHost = request.Host.Host;
        }

        if (string.IsNullOrWhiteSpace(requestHost))
        {
            return false;
        }

        // Tách bỏ port nếu X-Forwarded-Host có port
        var hostOnly = requestHost.Contains(':') && !requestHost.StartsWith('[')
            ? requestHost[..requestHost.IndexOf(':')]
            : requestHost;

        return !string.Equals(originUri.Host, hostOnly, StringComparison.OrdinalIgnoreCase);
    }
}
