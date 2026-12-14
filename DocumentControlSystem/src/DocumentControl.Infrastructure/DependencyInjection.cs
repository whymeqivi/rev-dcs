using DocumentControl.Application.Security;
using DocumentControl.Infrastructure.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DocumentControl.Infrastructure;

/// <summary>
/// Service registration extensions for Security and Ed25519 cryptography.
/// </summary>
public static class DependencyInjection
{
    /// <summary>
    /// Registers KeyPermissionValidator, IEd25519KeyProvider, and IEd25519Signer.
    /// </summary>
    public static IServiceCollection AddSecurityServices(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddSingleton<KeyPermissionValidator>();
        services.AddSingleton<IEd25519KeyProvider, Ed25519KeyProvider>();
        services.AddSingleton<IEd25519Signer, Ed25519SignerService>();
        return services;
    }
}
