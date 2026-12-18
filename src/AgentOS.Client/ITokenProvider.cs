namespace AgentOS.Client;

/// <summary>Supplies the bearer token for each request. Implementations are called concurrently and must not log tokens.</summary>
public interface ITokenProvider
{
    /// <summary>A token that is valid now.</summary>
    /// <param name="rejectedToken">
    /// A token the server has just refused as invalid, or null. A provider holding that same token must get a new one.
    /// </param>
    /// <param name="cancellationToken">Cancels the request for a token.</param>
    ValueTask<string> GetTokenAsync(string? rejectedToken, CancellationToken cancellationToken);
}
