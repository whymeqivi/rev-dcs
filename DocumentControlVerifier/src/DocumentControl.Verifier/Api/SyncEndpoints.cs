namespace DocumentControl.Verifier.Api;

using System.Security.Cryptography;
using System.Text.Json;
using DocumentControl.Verifier.Data;
using DocumentControl.Verifier.Security;
using DocumentControl.Verifier.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

/// <summary>
/// Регистрация конечных точек Sync API и Health Check с динамической Stealth-маршрутизацией.
/// 
/// ПАСПОРТ:
/// - Маршрутизация: /api/v1/sync-{token} и /api/v1/health-{token}.
/// - Инвариант Stealth 404: любые ошибки аутентификации, подписи, формата или валидации
///   возвращают HTTP 404 Not Found без утечки деталей наружу.
/// - двухфазная валидация Nonce (CheckTimestampAndNonce -> Verify -> CommitNonce).
/// - ограничение размера тела запроса до 10 МБ для предотвращения LOH-фрагментации и DoS.
/// - строгая валидация формата Nonce.
/// </summary>
public static class SyncEndpoints
{
    private const long MaxBodyBytes = 10 * 1024 * 1024; 

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static IEndpointRouteBuilder MapSyncEndpoints(this IEndpointRouteBuilder app, IConfiguration configuration)
    {
        string? configuredSyncToken = configuration["Sync:RouteToken"];
        if (string.IsNullOrWhiteSpace(configuredSyncToken))
        {
            configuredSyncToken = configuration["DCS_SYNC_ROUTE_TOKEN"];
        }

        string syncRouteToken = !string.IsNullOrWhiteSpace(configuredSyncToken)
            ? configuredSyncToken.Trim()
            : "sec-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

        string? configuredHealthToken = configuration["Sync:HealthRouteToken"];
        if (string.IsNullOrWhiteSpace(configuredHealthToken))
        {
            configuredHealthToken = configuration["DCS_HEALTH_ROUTE_TOKEN"];
        }

        string healthRouteToken = !string.IsNullOrWhiteSpace(configuredHealthToken)
            ? configuredHealthToken.Trim()
            : "sec-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

        if (healthRouteToken.Equals(syncRouteToken, StringComparison.OrdinalIgnoreCase))
        {
            healthRouteToken = "health-" + healthRouteToken;
        }

        string syncPath = $"/api/v1/sync-{syncRouteToken}";
        string healthPath = $"/api/v1/health-{healthRouteToken}";

        
        app.Map(syncPath, async (
            HttpRequest request,
            IEd25519SignatureVerifier signatureVerifier,
            IReplayProtectionService replayService,
            SyncValidationService validationService,
            IVerificationRepository repository,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            if (!HttpMethods.IsPost(request.Method))
            {
                return Results.NotFound();
            }
            return await HandleSyncAsync(request, signatureVerifier, replayService, validationService, repository, loggerFactory, ct);
        })
        .WithName("PostSync")
        .WithDescription("Приём подписанных пакетов синхронизации от DCS Master");

        app.Map(healthPath, async (
            HttpRequest request,
            IVerificationRepository repository,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method))
            {
                return Results.NotFound();
            }
            return await HandleHealthAsync(request, repository, loggerFactory, ct);
        })
        .WithName("GetHealth")
        .WithDescription("Проверка доступности сервера и соединения с базой данных SQLite");

        return app;
    }

    private static async Task<IResult> HandleSyncAsync(
        HttpRequest request,
        IEd25519SignatureVerifier signatureVerifier,
        IReplayProtectionService replayService,
        SyncValidationService validationService,
        IVerificationRepository repository,
        ILoggerFactory loggerFactory,
        CancellationToken ct)
    {
        var logger = loggerFactory.CreateLogger("DocumentControl.Verifier.Api.Sync");
        string clientIp = request.HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";

        // 1. Проверка обязательных заголовков безопасности
        if (!request.Headers.TryGetValue("X-DCS-Signature", out var sigHeader) || string.IsNullOrWhiteSpace(sigHeader) ||
            !request.Headers.TryGetValue("X-DCS-Timestamp", out var tsHeader) || !long.TryParse(tsHeader, out long timestamp) ||
            !request.Headers.TryGetValue("X-DCS-Nonce", out var nonceHeader) || string.IsNullOrWhiteSpace(nonceHeader))
        {
            logger.LogWarning("Stealth 404: Sync request rejected due to missing or invalid security headers. IP={ClientIp}", clientIp);
            return Results.NotFound();
        }

        string signature = sigHeader.ToString();
        string nonce = nonceHeader.ToString();

        // 1.1 Проверка лимита размера тела запроса (максимум 10 МБ)
        if (request.ContentLength.HasValue && request.ContentLength.Value > MaxBodyBytes)
        {
            logger.LogWarning("Stealth 404: Sync request rejected due to Content-Length exceeding 10MB limit: {Length} bytes. IP={ClientIp}", request.ContentLength.Value, clientIp);
            return Results.NotFound();
        }

        var maxBodySizeFeature = request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (maxBodySizeFeature != null && !maxBodySizeFeature.IsReadOnly)
        {
            maxBodySizeFeature.MaxRequestBodySize = MaxBodyBytes;
        }

        // 2. Pre-Auth: Проверка свежести временной метки и формата/уникальности Nonce (Read-only)
        if (!replayService.CheckTimestampAndNonce(timestamp, nonce))
        {
            logger.LogWarning("Stealth 404: Replay protection pre-auth check rejected request (nonce '{Nonce}', timestamp {Ts}). IP={ClientIp}", nonce, timestamp, clientIp);
            return Results.NotFound();
        }

        // 3. Считывание тела запроса с ограничением в 10 МБ
        string bodyText;
        using (var ms = new MemoryStream())
        {
            var buffer = new byte[81920];
            long totalRead = 0;
            int read;
            while ((read = await request.Body.ReadAsync(buffer, 0, buffer.Length, ct)) > 0)
            {
                totalRead += read;
                if (totalRead > MaxBodyBytes)
                {
                    logger.LogWarning("Stealth 404: Sync request body stream exceeded 10MB limit during read. IP={ClientIp}", clientIp);
                    return Results.NotFound();
                }
                ms.Write(buffer, 0, read);
            }
            bodyText = System.Text.Encoding.UTF8.GetString(ms.ToArray());
        }

        if (string.IsNullOrWhiteSpace(bodyText))
        {
            logger.LogWarning("Stealth 404: Sync request body is empty. IP={ClientIp}", clientIp);
            return Results.NotFound();
        }

        // 4. Проверка асимметричной криптографической подписи Ed25519
        ///<summary> Канонический формат строки подписи: "{timestamp}:{nonce}:{body}" </summary>
        string canonicalPayload = $"{timestamp}:{nonce}:{bodyText}";
        if (!signatureVerifier.Verify(canonicalPayload, signature))
        {
            logger.LogWarning("Stealth 404: Ed25519 signature verification failed. IP={ClientIp}", clientIp);
            return Results.NotFound();
        }

        // 4.1 Post-Auth: Фиксация Nonce в кэше строго ПОСЛЕ успешной проверки подписи
        if (!replayService.CommitNonce(nonce))
        {
            logger.LogWarning("Stealth 404: Nonce '{Nonce}' commit failed (duplicate/concurrent race). IP={ClientIp}", nonce, clientIp);
            return Results.NotFound();
        }

        // 5. Десериализация полезной нагрузки (поддерживает { "versions": [...] }, [ {...} ] или { ... })
        List<SyncVersionItemDto>? items = ParsePayload(bodyText);
        if (items is null || items.Count == 0)
        {
            logger.LogWarning("Stealth 404: Failed to parse sync payload or items count is 0. IP={ClientIp}", clientIp);
            return Results.NotFound();
        }

        // 6. Валидация входных данных через SyncValidationService
        var validation = validationService.Validate(items);
        if (!validation.IsValid)
        {
            logger.LogWarning("Stealth 404: Sync validation failed: {Errors}. IP={ClientIp}", string.Join("; ", validation.Errors), clientIp);
            return Results.NotFound();
        }

        // 7. Преобразование в сущности БД и пакетная вставка (Batch Upsert) в транзакции
        DateTime syncedAt = DateTime.UtcNow;
        var entities = items.Select(x => SyncValidationService.ToEntity(x, syncedAt)).ToList();

        int processed = await repository.UpsertBatchAsync(entities, ct);
        int total = await repository.GetCountAsync(ct);

        logger.LogInformation("Successfully synced {Count} versions. Total in registry: {Total}. IP={ClientIp}", processed, total, clientIp);

        return Results.Ok(new SyncResponseDto
        {
            Success = true,
            ProcessedCount = processed,
            TotalRecords = total,
            Timestamp = syncedAt
        });
    }

    private static async Task<IResult> HandleHealthAsync(
        HttpRequest request,
        IVerificationRepository repository,
        ILoggerFactory loggerFactory,
        CancellationToken ct)
    {
        var logger = loggerFactory.CreateLogger("DocumentControl.Verifier.Api.Health");
        string clientIp = request.HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        try
        {
            int count = await repository.GetCountAsync(ct);
            return Results.Ok(new HealthResponseDto
            {
                Status = "Healthy",
                Version = "1.0.0",
                RecordCount = count,
                Timestamp = DateTime.UtcNow
            });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Stealth 404: Health check probe failed. IP={ClientIp}", clientIp);
            return Results.NotFound();
        }
    }

    private static List<SyncVersionItemDto>? ParsePayload(string json)
    {
        try
        {
            string trimmed = json.Trim();

            // Массив: [ { ... }, { ... } ]
            if (trimmed.StartsWith('['))
            {
                return JsonSerializer.Deserialize<List<SyncVersionItemDto>>(trimmed, JsonOptions);
            }

            // Объект: { "versions": [ ... ] } или { "id": ... }
            if (trimmed.StartsWith('{'))
            {
                var wrapped = JsonSerializer.Deserialize<SyncRequestDto>(trimmed, JsonOptions);
                if (wrapped?.Versions is not null && wrapped.Versions.Count > 0)
                {
                    return wrapped.Versions;
                }

                var single = JsonSerializer.Deserialize<SyncVersionItemDto>(trimmed, JsonOptions);
                if (single is not null && single.Id > 0)
                {
                    return new List<SyncVersionItemDto> { single };
                }
            }
        }
        catch
        {
            return null;
        }

        return null;
    }
}
