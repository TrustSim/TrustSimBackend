using System.Net;
using System.Net.Sockets;

namespace TrustSimBackend.Application.Common.Helpers;

/// <summary>
/// Kiểm tra URL an toàn (chống SSRF: chỉ cho phép HTTP/HTTPS công khai, chặn loopback, link-local và private IP).
/// </summary>
public static class SafeUrlValidator
{
    public static bool IsSafeHttpUrlSyntax(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return false;
        }

        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(uri.Host))
        {
            return false;
        }

        var host = uri.Host.Trim().ToLowerInvariant();
        if (host is "localhost" or "0.0.0.0" or "::1" ||
            host.EndsWith(".local", StringComparison.Ordinal) ||
            host.EndsWith(".internal", StringComparison.Ordinal) ||
            host.EndsWith(".localhost", StringComparison.Ordinal))
        {
            return false;
        }

        if (IPAddress.TryParse(host, out var ip))
        {
            return !IsRestrictedIpAddress(ip);
        }

        return true;
    }

    public static async Task EnsureSafeExternalUrlAsync(string rawUrl, CancellationToken cancellationToken = default)
    {
        if (!IsSafeHttpUrlSyntax(rawUrl))
        {
            throw new InvalidOperationException($"Đường dẫn URL '{rawUrl}' không hợp lệ hoặc bị chặn vì lý do bảo mật (chỉ hỗ trợ HTTP/HTTPS công khai).");
        }

        var uri = new Uri(rawUrl.Trim(), UriKind.Absolute);
        if (IPAddress.TryParse(uri.Host, out var directIp))
        {
            if (IsRestrictedIpAddress(directIp))
            {
                throw new InvalidOperationException($"Không được phép truy cập địa chỉ IP nội bộ/hạn chế: '{uri.Host}'.");
            }
            return;
        }

        IPAddress[] addresses;
        try
        {
            addresses = await Dns.GetHostAddressesAsync(uri.DnsSafeHost, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException($"Không thể phân giải tên miền '{uri.DnsSafeHost}': {ex.Message}", ex);
        }

        if (addresses.Length == 0 || addresses.Any(IsRestrictedIpAddress))
        {
            throw new InvalidOperationException($"Tên miền '{uri.DnsSafeHost}' phân giải tới địa chỉ IP nội bộ hoặc không hợp lệ.");
        }
    }

    private static bool IsRestrictedIpAddress(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip) || IPAddress.Any.Equals(ip) || IPAddress.IPv6Any.Equals(ip) || IPAddress.IPv6None.Equals(ip))
        {
            return true;
        }

        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = ip.GetAddressBytes();
            return bytes[0] switch
            {
                0 => true,                                            // 0.0.0.0/8
                10 => true,                                           // 10.0.0.0/8 (Private)
                100 when bytes[1] >= 64 && bytes[1] <= 127 => true,   // 100.64.0.0/10 (CGNAT)
                127 => true,                                          // 127.0.0.0/8 (Loopback)
                169 when bytes[1] == 254 => true,                     // 169.254.0.0/16 (Link-local / Cloud Metadata)
                172 when bytes[1] >= 16 && bytes[1] <= 31 => true,    // 172.16.0.0/12 (Private)
                192 when bytes[1] == 168 => true,                     // 192.168.0.0/16 (Private)
                _ => false
            };
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast)
            {
                return true;
            }

            var bytes = ip.GetAddressBytes();
            if ((bytes[0] & 0xFE) == 0xFC) // fc00::/7 Unique Local Address
            {
                return true;
            }
        }

        return false;
    }
}
