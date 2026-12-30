namespace AgentOS.Persistence.Tests;

/// <summary>The test classes that recreate the schema of the one test database. A collection runs them one after the other.</summary>
[CollectionDefinition(Name)]
public sealed class PostgresCollection
{
    public const string Name = "postgres";

    public static string ConnectionString { get; } =
        Environment.GetEnvironmentVariable("AGENTOS_POSTGRES")
        ?? "Host=127.0.0.1;Port=55432;Username=postgres;Password=agentos;Database=agentos_spike";
}
