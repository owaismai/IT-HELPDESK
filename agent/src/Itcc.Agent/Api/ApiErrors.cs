// The ways a call to the ITCC server can end badly, as exceptions the agent's loops understand: a refusal with the
// server's error code, a PC the server has retired (stop for good), or a server that stayed unreachable.
namespace Itcc.Agent.Api;

public class ApiException(int status, string? code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string? Code { get; } = code;
}

/// <summary>410 retired: the server has retired this PC. The agent stops talking to it.</summary>
public sealed class DeviceRetiredException() : ApiException(410, "retired", "The server has retired this PC; the agent stops.");

/// <summary>Network failure or 5xx answer that outlasted the allowed retries.</summary>
public sealed class ServerUnavailableException(string message, Exception? inner = null) : Exception(message, inner);
