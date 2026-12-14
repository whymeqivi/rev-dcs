using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace DocumentControl.Application.Configuration;

/// <summary>
/// Result of validating a Verifier edge node URL or route token against SSRF and URL injection vectors.
/// </summary>
public readonly record struct UrlValidationResult(bool IsValid, string? ErrorMessage = null)
{
    public static UrlValidationResult Success() => new(true);
    public static UrlValidationResult Fail(string message) => new(false, message);
}

/// <summary>
/// Validates Verifier node BaseUrl and dynamic RouteToken/HealthRouteToken values against SSRF and URL injection (M-10).
/// </summary>
public static partial class VerifierNodeUrlValidator
{
    [GeneratedRegex("^[A-Za-z0-9_-]{16,128}$", RegexOptions.Compiled)]
    private static partial Regex StrongRouteTokenRegex();

    [GeneratedRegex("^[A-Za-z0-9_-]{1,128}$", RegexOptions.Compiled)]
    private static partial Regex SafeRouteTokenSegmentRegex();

    /// <summary>
    /// Validates that a route token is a safe URL path segment (no slashes, traversal, query, fragment, percent, or spaces).
    /// </summary>
    public static bool IsValidRouteTokenSegment(string? token, bool requireMinimumLength16 = false)
    {
        if (string.IsNullOrWhiteSpace(token))
            return false;

        if (token.Contains("..", StringComparison.Ordinal) ||
            token.IndexOfAny(['/', '\\', '?', '#', '%']) >= 0 ||
            token.Any(char.IsWhiteSpace))
        {
            return false;
        }

        return requireMinimumLength16
            ? StrongRouteTokenRegex().IsMatch(token)
            : SafeRouteTokenSegmentRegex().IsMatch(token);
    }

    /// <summary>
    /// Returns the normalized authority (lowercase host[:port], omitting default http:80 / https:443 ports)
    /// for an HTTP/HTTPS URL, or null if invalid.
    /// </summary>
    public static string? TryGetNormalizedAuthority(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl) ||
            !Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            string.IsNullOrWhiteSpace(uri.Host))
        {
            return null;
        }

        return FormatNormalizedAuthority(uri);
    }

    /// <summary>
    /// Formats a normalized authority string from an absolute HTTP/HTTPS <see cref="Uri"/>.
    /// </summary>
    public static string FormatNormalizedAuthority(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        string authority = uri.IsDefaultPort
            ? uri.Host
            : $"{uri.Host}:{uri.Port}";
        return authority.ToLowerInvariant();
    }

    /// <summary>
    /// Checks whether a BaseUrl targets a loopback host or IP address.
    /// </summary>
    public static bool IsLoopbackBaseUrl(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl) ||
            !Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        string host = uri.DnsSafeHost;
        if (IsLocalhostName(host))
            return true;

        if (IPAddress.TryParse(host, out var ip))
        {
            if (ip.IsIPv4MappedToIPv6)
                ip = ip.MapToIPv4();
            return IPAddress.IsLoopback(ip);
        }

        return false;
    }

    /// <summary>
    /// Synchronous syntax and IP-literal validation of a Verifier node BaseUrl (without DNS resolution).
    /// </summary>
    public static UrlValidationResult ValidateBaseUrl(string? baseUrl, bool allowLoopback)
    {
        if (!TryParseAndValidateSyntax(baseUrl, out var uri, out var syntaxError))
            return UrlValidationResult.Fail(syntaxError!);

        string host = uri!.DnsSafeHost;
        if (IsLocalhostName(host))
        {
            return allowLoopback
                ? UrlValidationResult.Success()
                : UrlValidationResult.Fail("Loopback-адрес 'localhost' заблокирован политикой защиты от SSRF.");
        }

        if (IPAddress.TryParse(host, out var ip))
        {
            if (IsBlockedIpAddress(ip, allowLoopback, out string? ipError))
                return UrlValidationResult.Fail(ipError!);
        }

        return UrlValidationResult.Success();
    }

    /// <summary>
    /// Full SSRF validation of a Verifier node BaseUrl including DNS resolution of hostnames.
    /// </summary>
    public static async Task<UrlValidationResult> ValidateBaseUrlAsync(
        string? baseUrl,
        bool allowLoopback,
        bool resolveDns = true,
        CancellationToken ct = default)
    {
        if (!TryParseAndValidateSyntax(baseUrl, out var uri, out var syntaxError))
            return UrlValidationResult.Fail(syntaxError!);

        string host = uri!.DnsSafeHost;
        if (IsLocalhostName(host))
        {
            return allowLoopback
                ? UrlValidationResult.Success()
                : UrlValidationResult.Fail("Loopback-адрес 'localhost' заблокирован политикой защиты от SSRF.");
        }

        if (IPAddress.TryParse(host, out var ip))
        {
            return IsBlockedIpAddress(ip, allowLoopback, out string? ipError)
                ? UrlValidationResult.Fail(ipError!)
                : UrlValidationResult.Success();
        }

        if (!resolveDns)
            return UrlValidationResult.Success();

        IPAddress[] addresses;
        try
        {
            addresses = await Dns.GetHostAddressesAsync(host, ct);
        }
        catch (SocketException ex)
        {
            return UrlValidationResult.Fail($"Не удалось разрешить DNS-имя узла '{host}': {ex.Message}");
        }

        if (addresses.Length == 0)
        {
            return UrlValidationResult.Fail($"DNS-имя узла '{host}' не вернуло ни одного IP-адреса.");
        }

        foreach (var resolvedIp in addresses)
        {
            if (IsBlockedIpAddress(resolvedIp, allowLoopback, out string? resolvedError))
            {
                return UrlValidationResult.Fail(
                    $"Хост '{host}' разрешается в запрещённый IP-адрес ({resolvedIp}): {resolvedError}");
            }
        }

        return UrlValidationResult.Success();
    }

    private static bool TryParseAndValidateSyntax(string? baseUrl, out Uri? uri, out string? error)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            error = "BaseUrl узла не задан.";
            return false;
        }

        if (!Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out uri))
        {
            error = $"Некорректный URL узла '{baseUrl}'.";
            return false;
        }

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            error = $"Недопустимый протокол BaseUrl '{uri.Scheme}' (разрешены только http:// и https://).";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            error = "BaseUrl не должен содержать учётные данные (userinfo).";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            error = "BaseUrl не должен содержать query-параметры или фрагменты (#).";
            return false;
        }

        if (string.IsNullOrWhiteSpace(uri.DnsSafeHost))
        {
            error = "BaseUrl должен содержать корректное имя хоста или IP-адрес.";
            return false;
        }

        error = null;
        return true;
    }

    private static bool IsLocalhostName(string host)
    {
        string cleanHost = host.TrimEnd('.');
        return cleanHost.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
               cleanHost.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsBlockedIpAddress(IPAddress ip, bool allowLoopback, out string? reason)
    {
        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
        {
            reason = "Адрес 0.0.0.0 / :: (unspecified) заблокирован политикой SSRF.";
            return true;
        }

        if (ip.Equals(IPAddress.Broadcast))
        {
            reason = "Широковещательный адрес 255.255.255.255 заблокирован политикой SSRF.";
            return true;
        }

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            byte[] bytes = ip.GetAddressBytes();
            // 0.0.0.0/8 ("this host" unspecified network)
            if (bytes[0] == 0)
            {
                reason = "Диапазон 0.0.0.0/8 (unspecified) заблокирован политикой SSRF.";
                return true;
            }

            // 169.254.0.0/16 (link-local / cloud metadata)
            if (bytes[0] == 169 && bytes[1] == 254)
            {
                reason = "Link-local / metadata диапазон 169.254.0.0/16 заблокирован политикой SSRF.";
                return true;
            }

            // 224.0.0.0/4 (multicast)
            if ((bytes[0] & 0xF0) == 0xE0)
            {
                reason = "Multicast диапазон 224.0.0.0/4 заблокирован политикой SSRF.";
                return true;
            }
        }
        else if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            // fe80::/10 (link-local)
            if (ip.IsIPv6LinkLocal)
            {
                reason = "IPv6 link-local диапазон fe80::/10 заблокирован политикой SSRF.";
                return true;
            }

            // ff00::/8 (multicast)
            if (ip.IsIPv6Multicast)
            {
                reason = "IPv6 multicast диапазон ff00::/8 заблокирован политикой SSRF.";
                return true;
            }
        }

        if (IPAddress.IsLoopback(ip) && !allowLoopback)
        {
            reason = "Loopback-адрес (127.0.0.0/8, ::1) заблокирован политикой SSRF в Production.";
            return true;
        }

        // RFC1918 (10.0.0.0/8, 172.16.0.0/12, 192.168.0.0/16) and public IPs are explicitly permitted.
        reason = null;
        return false;
    }
}
