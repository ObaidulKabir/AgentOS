using System.Net;

namespace AgentOS.Client;

/// <summary>Anything the client reports itself. No message holds a token or a client secret.</summary>
public class AgentOsException(string message, Exception? innerException = null) : Exception(message, innerException);

/// <summary>
/// The server refused a request. <see cref="DecidingStage"/> names what refused it: the admission stage the server reports,
/// such as <c>Policy</c> or <c>Budget</c>, or one of <see cref="RefusalStages"/> when the request never reached admission.
/// </summary>
public class AgentOsApiException(HttpStatusCode status, string decidingStage, string? rule, string? rejectionCode, string message)
    : AgentOsException($"{decidingStage} refused the request ({(int)status}): {message}")
{
    public HttpStatusCode Status { get; } = status;

    public string DecidingStage { get; } = decidingStage;

    /// <summary>The rule that decided, when admission did.</summary>
    public string? Rule { get; } = rule;

    /// <summary>Admission's rejection code, when admission decided.</summary>
    public string? RejectionCode { get; } = rejectionCode;
}

/// <summary>401: the server does not accept who the caller says it is.</summary>
public sealed class UnauthenticatedException(string decidingStage, string? rule, string? rejectionCode, string message)
    : AgentOsApiException(HttpStatusCode.Unauthorized, decidingStage, rule, rejectionCode, message);

/// <summary>403: the caller's token is valid, but the caller is not registered or may not do this.</summary>
public sealed class ForbiddenException(string decidingStage, string? rule, string? rejectionCode, string message)
    : AgentOsApiException(HttpStatusCode.Forbidden, decidingStage, rule, rejectionCode, message);

/// <summary>404: no such execution or application, or it belongs to another tenant; the server does not say which.</summary>
public sealed class NotFoundException(string decidingStage, string? rule, string? rejectionCode, string message)
    : AgentOsApiException(HttpStatusCode.NotFound, decidingStage, rule, rejectionCode, message);

/// <summary>Admission rejected the command, for example by policy, by budget, or because it conflicts with the execution's state.</summary>
public sealed class CommandRejectedException(HttpStatusCode status, string decidingStage, string? rule, string? rejectionCode, string message)
    : AgentOsApiException(status, decidingStage, rule, rejectionCode, message);

/// <summary>The connection kept failing. Follow again from <see cref="LastSequence"/> to continue where it stopped.</summary>
public sealed class AgentOsConnectionException(string message, long lastSequence, Exception? innerException)
    : AgentOsException(message, innerException)
{
    public long LastSequence { get; } = lastSequence;
}

/// <summary>No token could be obtained, and asking again will not help until the configuration changes.</summary>
public sealed class AgentOsTokenException(string message) : AgentOsException(message);

/// <summary>What refused a request that admission did not decide.</summary>
public static class RefusalStages
{
    /// <summary>The host did not accept the caller's token.</summary>
    public const string Authentication = "Authentication";

    /// <summary>The caller is not registered, or has no right to read the execution.</summary>
    public const string Permission = "Permission";

    /// <summary>The execution or application was not found.</summary>
    public const string Lookup = "Lookup";

    /// <summary>The request itself was not acceptable.</summary>
    public const string Request = "Request";

    /// <summary>The host failed or was unavailable.</summary>
    public const string Host = "Host";
}
