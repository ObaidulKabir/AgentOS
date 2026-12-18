using System.Net;

namespace AgentOS.Client;

/// <summary>Tokens and secrets travel over HTTPS, or over plain HTTP inside this machine only (ADR-0046 decision 8).</summary>
internal static class SecureTransport
{
    public static bool IsSecure(Uri uri) => uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback);

    public static void Require(Uri? uri, string what)
    {
        if (uri is not { IsAbsoluteUri: true } || !IsSecure(uri))
        {
            throw new ArgumentException($"{what} needs an https address; plain http is accepted on this machine only.");
        }
    }
}

/// <summary>Failures that may pass on their own, so following a stream outlives them.</summary>
internal static class Transient
{
    public static bool IsTransient(HttpStatusCode status) =>
        status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)status >= 500;

    /// <summary>A cancellation counts as a timeout here only when the caller did not ask for it.</summary>
    public static bool IsTransient(Exception exception, CancellationToken caller) => exception switch
    {
        OperationCanceledException => !caller.IsCancellationRequested,
        AgentOsApiException api => IsTransient(api.Status),
        HttpRequestException { StatusCode: { } status } => IsTransient(status),
        HttpRequestException or IOException => true,
        _ => false,
    };
}
