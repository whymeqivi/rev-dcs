namespace DocumentControl.Verifier.Security;

using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

/// <summary>
/// Middleware изоляции сетевых периметров (Dual AllowedHosts \u0026 Physical IP Perimeter).
///
/// ПАСПОРТ:
/// - Защищает внутренний периметр Sync API (/api/v1/*) от несанкционированного доступа.
/// - Физическая проверка IP-периметра по RemoteIpAddress (loopback, доверенные подсети, совпадение с разрешённым хостом).
///   Предотвращает обход периметра через спуфинг HTTP-заголовка Host (Host: 127.0.0.1).
/// - Проверка заголовка Host: внутренний периметр проверяется по списку `Sync:AllowedHosts` (по умолчанию: 127.0.0.1;localhost;::1).
/// - Инвариант Stealth 404: при обращении к /api/v1/* с запрещённым IP или Host немедленно возвращает 404 Not Found.
/// - Публичный периметр (/) защищается корневым AllowedHosts через стандартный Kestrel HostFiltering.
/// </summary>
public sealed class DualAllowedHostsMiddleware
{
    private readonly RequestDelegate _next;
    private readonly string[] _syncAllowedHosts;
    private readonly bool _allowAnySyncHost;
    private readonly bool _hasIpAllowlist;
    private readonly List<IPAddress> _allowedIps = new();
    private readonly List<IPNetwork> _allowedSubnets = new();
    private readonly List<string> _wildcardIpPatterns = new();
    private readonly ILogger<DualAllowedHostsMiddleware> _logger;

    public DualAllowedHostsMiddleware(
        RequestDelegate next,
        IConfiguration configuration,
        ILogger<DualAllowedHostsMiddleware> logger)
    {
        _next = next;
        _logger = logger;

        string? syncHosts = configuration["Sync:AllowedHosts"]
            ?? configuration["Sync:ApiAllowedHosts"]
            ?? configuration["ApiAllowedHosts"];
        if (string.IsNullOrWhiteSpace(syncHosts) || syncHosts.Trim() == "*")
        {
            _syncAllowedHosts = Array.Empty<string>();
            _allowAnySyncHost = true;
        }
        else
        {
            _syncAllowedHosts = syncHosts
                .Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            _allowAnySyncHost = _syncAllowedHosts.Length == 0 || _syncAllowedHosts.Any(h => h == "*");
            if (_allowAnySyncHost)
            {
                _syncAllowedHosts = Array.Empty<string>();
            }
        }

        // Загрузка разрешённых подсетей/IP из Sync:AllowedSubnets и Sync:AllowedIps
        string?[] ipAllowlistSources =
        [
            configuration["Sync:AllowedSubnets"],
            configuration["Sync:AllowedIps"]
        ];
        foreach (string? source in ipAllowlistSources)
        {
            if (string.IsNullOrWhiteSpace(source))
                continue;

            _hasIpAllowlist = true;
            var entries = source.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var entry in entries)
            {
                if (IPNetwork.TryParse(entry, out var network))
                {
                    _allowedSubnets.Add(network);
                }
                else if (IPAddress.TryParse(entry, out var ip))
                {
                    _allowedIps.Add(ip);
                }
                else if (entry.Contains('*'))
                {
                    _wildcardIpPatterns.Add(entry);
                }
                else
                {
                    _logger.LogWarning("DualAllowedHostsMiddleware: Ignoring invalid IP/subnet entry '{Entry}' in Sync IP allowlist.", entry);
                }
            }
        }
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (context.Request.Path.StartsWithSegments("/api/v1", StringComparison.OrdinalIgnoreCase))
        {
            var remoteIp = context.Connection.RemoteIpAddress;
            string clientIp = remoteIp?.ToString() ?? "unknown";

            // 1. Физическая валидация IP-периметра (выполняется ВСЕГДА, если задан IP-allowlist,
            //    независимо от того, равен ли AllowedHosts "*" или пуст)
            if (_hasIpAllowlist)
            {
                if (remoteIp is null || !IsRemoteIpAllowed(remoteIp))
                {
                    _logger.LogWarning("Stealth 404: Sync API request rejected due to missing or unauthorized remote IP: '{Ip}', IP={ClientIp}", remoteIp, clientIp);
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
            }
            else if (!_allowAnySyncHost && remoteIp is not null && !IsRemoteIpAllowed(remoteIp))
            {
                _logger.LogWarning("Stealth 404: Sync API request rejected due to unauthorized remote IP: '{Ip}', IP={ClientIp}", remoteIp, clientIp);
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            // 2. Валидация Host-заголовка
            if (!_allowAnySyncHost)
            {
                string host = context.Request.Host.Host;
                if (!IsHostAllowed(host, _syncAllowedHosts))
                {
                    _logger.LogWarning("Stealth 404: Sync API request rejected due to disallowed Host header: '{Host}', IP={ClientIp}", host, clientIp);
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
            }
        }

        await _next(context);
    }

    private bool IsRemoteIpAllowed(IPAddress remoteIp)
    {
        var normalizedIp = remoteIp.IsIPv4MappedToIPv6 ? remoteIp.MapToIPv4() : remoteIp;

        // Loopback адреса (127.0.0.1, ::1)
        if (IPAddress.IsLoopback(normalizedIp))
            return true;

        // Явно разрешённые отдельные IP-адреса
        foreach (var allowedIp in _allowedIps)
        {
            var normAllowed = allowedIp.IsIPv4MappedToIPv6 ? allowedIp.MapToIPv4() : allowedIp;
            if (normAllowed.Equals(normalizedIp))
                return true;
        }

        // Разрешённые CIDR-подсети
        foreach (var subnet in _allowedSubnets)
        {
            if (subnet.Contains(normalizedIp))
                return true;
        }

        // Паттерны с подстановочными знаками (например, 10.0.0.*)
        string ipStr = normalizedIp.ToString();
        foreach (var pattern in _wildcardIpPatterns)
        {
            if (IsHostAllowed(ipStr, new[] { pattern }))
                return true;
        }

        // Проверка совпадения IP с разрешёнными хостами (только если не задан явный IP-allowlist)
        if (!_hasIpAllowlist && !_allowAnySyncHost)
        {
            foreach (var pattern in _syncAllowedHosts)
            {
                if (pattern == "*")
                    continue;

                if (IsHostAllowed(ipStr, new[] { pattern }))
                    return true;
            }
        }

        return false;
    }

    private static bool IsHostAllowed(string host, string[] allowedHosts)
    {
        foreach (var pattern in allowedHosts)
        {
            if (pattern.Equals("*", StringComparison.OrdinalIgnoreCase))
                return true;

            if (pattern.StartsWith("*.", StringComparison.OrdinalIgnoreCase))
            {
                string suffix = pattern[1..];
                if (host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            else if (pattern.EndsWith(".*", StringComparison.OrdinalIgnoreCase))
            {
                string prefix = pattern[..^1];
                if (host.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            else if (string.Equals(host, pattern, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
