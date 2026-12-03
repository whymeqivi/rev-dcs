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
        if (string.IsNullOrWhiteSpace(syncHosts) || syncHosts == "*")
        {
            _syncAllowedHosts = Array.Empty<string>();
            _allowAnySyncHost = true;
        }
        else
        {
            _syncAllowedHosts = syncHosts
                .Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            _allowAnySyncHost = false;
        }

        // Загрузка разрешённых подсетей из Sync:AllowedSubnets
        string? allowedSubnetsConfig = configuration["Sync:AllowedSubnets"]
            ?? configuration["Sync:AllowedIps"];
        if (!string.IsNullOrWhiteSpace(allowedSubnetsConfig))
        {
            var entries = allowedSubnetsConfig.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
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
            }
        }
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (context.Request.Path.StartsWithSegments("/api/v1", StringComparison.OrdinalIgnoreCase))
        {
            if (!_allowAnySyncHost)
            {
                // 1. Физическая валидация IP-периметра
                var remoteIp = context.Connection.RemoteIpAddress;
                string clientIp = remoteIp?.ToString() ?? "unknown";
                if (remoteIp != null)
                {
                    if (!IsRemoteIpAllowed(remoteIp))
                    {
                        _logger.LogWarning("Stealth 404: Sync API request rejected due to unauthorized remote IP: '{Ip}', IP={ClientIp}", remoteIp, clientIp);
                        context.Response.StatusCode = StatusCodes.Status404NotFound;
                        return;
                    }
                }

                // 2. Валидация Host-заголовка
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

        // Проверка совпадения IP с разрешёнными хостами (если в Sync:AllowedHosts задан IP или wildcard IP)
        if (IsHostAllowed(ipStr, _syncAllowedHosts))
            return true;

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
