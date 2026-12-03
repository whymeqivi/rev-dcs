using Xunit;

namespace DocumentControl.Verifier.Tests.Load;

[CollectionDefinition("VerifierLoadTests")]
public class VerifierLoadTestCollection : ICollectionFixture<LoadTestWebApplicationFactory>
{
    // Маркер xUnit Collection Fixture для стресс- и нагрузочных тестов (Stage 4).
    // Позволяет всем тестам в коллекции разделять один экземпляр LoadTestWebApplicationFactory,
    // обеспечивая прогретое состояние ASP.NET Core хоста и SQLite WAL пула.
}
