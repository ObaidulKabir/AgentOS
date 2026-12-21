using AgentOS.Persistence;

namespace AgentOS.Api;

/// <summary>
/// One-shot database migration command (<c>migrate</c>) for container and release upgrades (ADR-0054).
/// Applies all missing migrations and exits 0; running it again against an up-to-date database changes nothing.
/// </summary>
public static class MigrationCommand
{
    public static bool IsMigrateInvocation(string[] args) =>
        args is { Length: > 0 } && string.Equals(args[0], "migrate", StringComparison.OrdinalIgnoreCase);

    public static async Task<int> RunAsync(
        string[] extraArgs,
        string? connectionString,
        TextWriter stdout,
        TextWriter stderr,
        Func<string, CancellationToken, Task<IReadOnlyList<string>>>? applyMigrations = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(extraArgs);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);

        if (extraArgs.Length > 0)
        {
            await stderr.WriteLineAsync("usage: AgentOS.Api migrate").ConfigureAwait(false);
            return 2;
        }

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            await stderr.WriteLineAsync("AGENTOS_POSTGRES is required to run migrations.").ConfigureAwait(false);
            return 2;
        }

        applyMigrations ??= PostgresExecutionStore.ApplyMigrationsAsync;
        try
        {
            var applied = await applyMigrations(connectionString, cancellationToken).ConfigureAwait(false);
            var message = applied.Count == 0
                ? "Database schema is already up to date."
                : $"Applied {applied.Count} migration(s): {string.Join(", ", applied)}.";
            await stdout.WriteLineAsync(message).ConfigureAwait(false);
            return 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            await stderr.WriteLineAsync("Database migration failed: could not connect to or update PostgreSQL.").ConfigureAwait(false);
            return 1;
        }
    }
}
