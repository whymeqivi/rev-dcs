using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;

namespace DocumentControl.Tests.Harness;

public sealed class TestRemoteIpStartupFilter : IStartupFilter
{
    private readonly IPAddress _remoteIp;

    public TestRemoteIpStartupFilter(IPAddress remoteIp)
    {
        _remoteIp = remoteIp;
    }

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
    {
        return app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                context.Connection.RemoteIpAddress = _remoteIp;
                return nextMiddleware();
            });
            next(app);
        };
    }
}
