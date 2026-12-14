using Xunit;

// Отключаем параллельный запуск коллекций в xUnit, т.к. static Serilog.Log.Logger
// разделяется между всеми инстансами WebApplicationFactory в одном процессе.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace DocumentControl.Verifier.Tests.Infrastructure;

[CollectionDefinition("VerifierIntegrationTests")]
public class VerifierTestCollection : ICollectionFixture<VerifierWebApplicationFactory>
{
    // Класс служит только маркером для xUnit Collection Fixture.
    // Все тесты с атрибутом [Collection("VerifierIntegrationTests")]
    // делят один экземпляр VerifierWebApplicationFactory и выполняются последовательно,
    // что исключает состояние гонки в статическом Serilog логгере.
}
