namespace DocumentControl.Web.Services;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Serilog;

/// <summary>
/// Состояние привязки сетевых адресов веб-сервера.
/// Доступно через внедрение зависимостей для отображения предупреждений в веб-интерфейсе.
/// </summary>
public sealed class NetworkBindingState
{
    public bool IsFallbackActive { get; set; }
    public string? ConfiguredUrls { get; set; }
    public string? ActiveUrls { get; set; }
    public string? BindingErrorMessage { get; set; }
    public bool HasPortConflict { get; set; }
    public string? PortConflictWarningMessage { get; set; }
}

/// <summary>
/// Служба предварительной проверки и безопасного разрешения сетевых адресов Kestrel.
/// Предотвращает падение хоста с SocketException 10049 при несовпадении сети и
/// выполняет автоматический переход на резервный локальный адрес.
/// </summary>
public static class NetworkBindingService
{
    /// <summary>
    /// Проверяет заданную строку адресов (Urls) и возвращает гарантированно доступные адреса.
    /// Если настроенный адрес недоступен на данном ПК, логирует ошибку [ERR],
    /// выполняет fallback на localhost и обновляет NetworkBindingState.
    /// </summary>
    public static (string[] UsableUrls, NetworkBindingState State) ResolveUrls(string? rawConfiguredUrls)
    {
        var state = new NetworkBindingState
        {
            ConfiguredUrls = rawConfiguredUrls
        };

        if (string.IsNullOrWhiteSpace(rawConfiguredUrls))
        {
            state.ActiveUrls = "http://localhost:5237";
            return (new[] { state.ActiveUrls }, state);
        }

        var candidateUrls = rawConfiguredUrls.Split(
            new[] { ';', ',' },
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var validUrls = new List<string>();
        var errors = new List<string>();

        foreach (var url in candidateUrls)
        {
            var (canBind, resolvedBindUrl, error) = ProbeAndResolveUrl(url);
            if (canBind)
            {
                validUrls.Add(resolvedBindUrl);
            }
            else
            {
                errors.Add($"'{url}': {error}");
                Log.Error("Сетевой адрес веб-панели недоступен: {Url}. Причина: {Error}", url, error);
            }
        }

        validUrls = DeduplicateConflictingEndpoints(validUrls);

        if (validUrls.Count > 0)
        {
            if (errors.Count > 0)
            {
                state.IsFallbackActive = true;
                state.ActiveUrls = string.Join(";", validUrls);
                state.BindingErrorMessage = string.Join("; ", errors);
                Log.Warning("Часть настроенных сетевых адресов отклонена. Веб-панель запущена на оставшихся адресах: {ActiveUrls}", state.ActiveUrls);
            }
            else
            {
                state.ActiveUrls = string.Join(";", validUrls);
            }

            CheckAndLogPortConflicts(validUrls, state);
            return (validUrls.ToArray(), state);
        }

        // Если ни один из настроенных адресов не доступен — выполняем автоматический аварийный fallback
        int fallbackPort = 5237;
        var firstUrl = candidateUrls.FirstOrDefault();
        if (firstUrl != null && Uri.TryCreate(NormalizeForUri(firstUrl), UriKind.Absolute, out var uri) && uri.Port > 0)
        {
            fallbackPort = uri.Port;
        }

        // Если выбранный порт (например 80/443 без CAP_NET_BIND_SERVICE) недоступен даже на localhost, откатываемся на 5237
        string fallbackUrl = $"http://localhost:{fallbackPort}";
        var (canBindFallback, _, _) = ProbeAndResolveUrl(fallbackUrl);
        if (!canBindFallback && fallbackPort != 5237)
        {
            fallbackPort = 5237;
            fallbackUrl = $"http://localhost:{fallbackPort}";
        }
        state.IsFallbackActive = true;
        state.ActiveUrls = fallbackUrl;
        state.BindingErrorMessage = string.Join("; ", errors);

        Log.Error(
            "Не удалось привязать веб-сервер ни к одному из настроенных адресов ({ConfiguredUrls}). Ошибки: {Errors}",
            rawConfiguredUrls, state.BindingErrorMessage);

        Log.Warning(
            "ВЫПОЛНЕН АВАРИЙНЫЙ РЕЗЕРВНЫЙ ЗАПУСК ВЕБ-ПАНЕЛИ на локальном адресе: {FallbackUrl}. " +
            "Веб-панель доступна локально на этом компьютере. Для внешнего доступа настройте актуальный IP через Конфигуратор.",
            fallbackUrl);

        var finalUrls = new[] { fallbackUrl };
        CheckAndLogPortConflicts(finalUrls, state);
        return (finalUrls, state);
    }

    /// <summary>
    /// Проверяет, можно ли привязать сокет к указанному URL.
    /// </summary>
    public static (bool CanBind, string? Error) ProbeUrl(string url)
    {
        var (canBind, _, error) = ProbeAndResolveUrl(url);
        return (canBind, error);
    }

    /// <summary>
    /// Проверяет доступность URL и при указании доменного имени, привязанного к конкретному
    /// локальному сетевому адаптеру, возвращает точный IP-адрес интерфейса для Kestrel
    /// (чтобы Kestrel не открывал wildcard 0.0.0.0 и не слушал localhost без ведома администратора).
    /// </summary>
    public static (bool CanBind, string ResolvedUrl, string? Error) ProbeAndResolveUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return (false, url, "Пустой URL.");

        string normalized = NormalizeForUri(url);
        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri))
        {
            return (false, url, "Некорректный формат URL.");
        }

        string scheme = uri.Scheme;
        string host = uri.Host;
        int port = uri.Port > 0 ? uri.Port : (scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? 443 : 80);

        // Wildcard и localhost всегда валидны в контексте локального хоста
        if (host == "0.0.0.0" || host == "::" || host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return (true, $"{scheme}://{host}:{port}", null);
        }

        var activeIps = GetActiveLocalIpAddresses();

        if (IPAddress.TryParse(host, out var ip))
        {
            if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
            {
                return (true, $"{scheme}://{host}:{port}", null);
            }

            if (!activeIps.Contains(ip))
            {
                return (false, url, $"IP-адрес '{ip}' не закреплен ни за одним активным сетевым интерфейсом данного компьютера (код 10049: адрес неверен для своего контекста).");
            }
        }

        // Пробная привязка сокета для исключения конфликтов портов и системных ошибок
        try
        {
            IPAddress[] ips = IPAddress.TryParse(host, out var parsed)
                ? new[] { parsed }
                : Dns.GetHostAddresses(host);

            IPAddress? matchedInterfaceIp = null;
            foreach (var addr in ips)
            {
                using var socket = new Socket(addr.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                socket.Bind(new IPEndPoint(addr, port));

                if (matchedInterfaceIp == null && !IPAddress.IsLoopback(addr) && activeIps.Contains(addr))
                {
                    matchedInterfaceIp = addr;
                }
            }

            // Если указано доменное имя, которое разрешается в конкретный локальный сетевой адаптер,
            // передаем в Kestrel точный IP этого адаптера, иначе Kestrel привяжет домен к 0.0.0.0 (включая localhost).
            if (!IPAddress.TryParse(host, out _) && matchedInterfaceIp != null)
            {
                string ipHost = matchedInterfaceIp.AddressFamily == AddressFamily.InterNetworkV6
                    ? $"[{matchedInterfaceIp}]"
                    : matchedInterfaceIp.ToString();
                return (true, $"{scheme}://{ipHost}:{port}", null);
            }

            return (true, $"{scheme}://{host}:{port}", null);
        }
        catch (SocketException ex)
        {
            return (false, url, $"Ошибка сокета ({ex.SocketErrorCode}, код {ex.NativeErrorCode}): {ex.Message}");
        }
        catch (Exception ex)
        {
            return (false, url, ex.Message);
        }
    }

    /// <summary>
    /// Устраняет дублирующиеся и конфликтующие привязки на одном и том же порту
    /// (например, одновременный wildcard 0.0.0.0:5001 и localhost:5001),
    /// которые приводят к падению Kestrel с AddressInUseException.
    /// </summary>
    private static List<string> DeduplicateConflictingEndpoints(List<string> urls)
    {
        var distinct = urls.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (distinct.Count <= 1)
            return distinct;

        var wildcardPorts = new HashSet<int>();
        var parsedItems = new List<(string Raw, string Host, int Port)>();

        foreach (var u in distinct)
        {
            if (Uri.TryCreate(NormalizeForUri(u), UriKind.Absolute, out var uri))
            {
                int port = uri.Port > 0 ? uri.Port : (uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? 443 : 80);
                bool isWildcard = uri.Host == "0.0.0.0" || uri.Host == "::" || u.Contains("://*:") || u.Contains("://+:");
                if (isWildcard)
                    wildcardPorts.Add(port);
                parsedItems.Add((u, uri.Host, port));
            }
            else
            {
                parsedItems.Add((u, "", -1));
            }
        }

        var result = new List<string>();
        var seenWildcardPort = new HashSet<int>();
        foreach (var item in parsedItems)
        {
            if (item.Port > 0 && wildcardPorts.Contains(item.Port))
            {
                bool isWildcard = item.Host == "0.0.0.0" || item.Host == "::" || item.Raw.Contains("://*:") || item.Raw.Contains("://+:");
                if (isWildcard && seenWildcardPort.Add(item.Port))
                {
                    result.Add(item.Raw);
                }
            }
            else
            {
                result.Add(item.Raw);
            }
        }

        return result;
    }

    /// <summary>
    /// Возвращает список активных IP-адресов всех включённых сетевых интерфейсов.
    /// </summary>
    public static List<IPAddress> GetActiveLocalIpAddresses()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(ni => ni.OperationalStatus == OperationalStatus.Up)
                .SelectMany(ni => ni.GetIPProperties().UnicastAddresses)
                .Select(u => u.Address)
                .ToList();
        }
        catch
        {
            return new List<IPAddress>();
        }
    }

    private static void CheckAndLogPortConflicts(IEnumerable<string> targetUrls, NetworkBindingState state)
    {
        try
        {
            var activeListeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
            var checkedPorts = new HashSet<int>();
            var conflictMessages = new List<string>();

            foreach (var rawUrl in targetUrls)
            {
                if (!Uri.TryCreate(NormalizeForUri(rawUrl), UriKind.Absolute, out var uri))
                    continue;

                int port = uri.Port > 0 ? uri.Port : (uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? 443 : 80);
                if (!checkedPorts.Add(port))
                    continue;

                var existingEndpoints = activeListeners
                    .Where(ep => ep.Port == port)
                    .Select(ep => $"{ep.Address}:{ep.Port}")
                    .Distinct()
                    .ToList();

                if (existingEndpoints.Count > 0)
                {
                    var owners = GetListeningProcessDescriptions(port);
                    string ownersText = owners.Count > 0 ? $" (процесс: {string.Join(", ", owners)})" : "";
                    string endpointsText = string.Join(", ", existingEndpoints);

                    Log.Warning(
                        "КОНФЛИКТ ПОРТА {Port}: На порту {Port} уже слушает другой сервис [{Endpoints}]{Owners}! " +
                        "В ОС Windows привязка ЦУ к конкретному адресу (например, 127.0.0.1:{Port}) имеет более высокий приоритет в таблице TCP-маршрутизации, " +
                        "чем wildcard-сокет 0.0.0.0:{Port} (например, Nginx), и будет перехватывать весь локальный трафик на localhost:{Port}. " +
                        "Рекомендуется разнести ЦУ и Nginx по разным портам через Конфигуратор.",
                        port, port, endpointsText, ownersText, port, port, port);

                    conflictMessages.Add($"На порту {port} уже слушает другой сервис ({endpointsText}){ownersText}. Локальный трафик localhost:{port} будет перехватываться ЦУ в обход Nginx.");
                }
            }

            if (conflictMessages.Count > 0)
            {
                state.HasPortConflict = true;
                state.PortConflictWarningMessage = string.Join(" ", conflictMessages);
            }
        }
        catch
        {
            // Диагностика портов не должна прерывать запуск приложения
        }
    }

    private static List<string> GetListeningProcessDescriptions(int port)
    {
        var result = new List<string>();
        if (!OperatingSystem.IsWindows())
            return result;

        try
        {
            int currentPid = Environment.ProcessId;
            var psi = new ProcessStartInfo("netstat", "-ano -p tcp")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc != null)
            {
                string output = proc.StandardOutput.ReadToEnd();
                proc.WaitForExit(1500);
                var pids = new HashSet<int>();
                foreach (var line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!line.Contains("LISTENING", StringComparison.OrdinalIgnoreCase)) continue;
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 5 && parts[1].EndsWith($":{port}", StringComparison.Ordinal))
                    {
                        if (int.TryParse(parts[^1], out int pid) && pid > 0 && pid != currentPid)
                            pids.Add(pid);
                    }
                }

                foreach (int pid in pids)
                {
                    try
                    {
                        using var p = Process.GetProcessById(pid);
                        result.Add($"{p.ProcessName} [PID {pid}]");
                    }
                    catch
                    {
                        result.Add($"PID {pid}");
                    }
                }
            }
        }
        catch { }

        return result;
    }

    private static string NormalizeForUri(string url)
    {
        return url.Replace("://*:", "://0.0.0.0:").Replace("://+:", "://0.0.0.0:");
    }
}
