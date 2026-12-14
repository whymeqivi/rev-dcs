using DocumentControl.Application.Interfaces;
using DocumentControl.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DocumentControl.Tests.Tier1_FeatureCoverage;

/// <summary>
/// Регрессия: сервисы, регистрируемые AddInfrastructure, должны успешно создаваться DI-контейнером.
/// Ранее два публичных конструктора (IOptions&lt;T&gt; и IOptionsMonitor&lt;T&gt;) у PdfQrStampService
/// приводили к FATAL "constructors are ambiguous" при старте Web и Worker.
/// </summary>
public sealed class DiContainerActivationTests
{
    [Fact]
    public void Infrastructure_SingletonServices_AreActivatable()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"dcs_di_{Guid.NewGuid():N}.db");
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["StampOptions:BadgeText"] = "DCS",
                ["UserActionsLog:IsEnabled"] = "false"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(config);
        services.AddInfrastructure(config, dbPath);

        using var provider = services.BuildServiceProvider();

        Assert.NotNull(provider.GetRequiredService<IPdfQrStampService>());
        Assert.NotNull(provider.GetRequiredService<IUserActionAuditService>());
        Assert.NotNull(provider.GetRequiredService<IUserAuthService>());
        Assert.NotNull(provider.GetRequiredService<IBackupService>());
    }
}
