using Microsoft.Extensions.Options;

namespace DocumentControl.Tests.Harness;

public sealed class MockHttpMessageHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> _handler;

    public MockHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> handler)
    {
        _handler = handler;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        return Task.FromResult(_handler(request, cancellationToken));
    }
}

public sealed class TestOptionsMonitor<T> : IOptionsMonitor<T>
{
    private T _currentValue;

    public TestOptionsMonitor(T currentValue)
    {
        _currentValue = currentValue;
    }

    public T CurrentValue => _currentValue;

    public T Get(string? name) => _currentValue;

    public IDisposable? OnChange(Action<T, string?> listener) => null;

    public void Update(T newValue)
    {
        _currentValue = newValue;
    }
}

public static class TestEntityHelper
{
    public static void SetVersionId(DocumentControl.Domain.Entities.DocumentVersion version, int id)
    {
        typeof(DocumentControl.Domain.Entities.DocumentVersion)
            .GetProperty("Id")!
            .SetValue(version, id);
    }
}
