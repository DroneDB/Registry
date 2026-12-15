using System;

namespace Registry.Ports.DroneDB;

/// <summary>
/// libddb rejected an argument (native result <c>DDBERR_INVALIDARGS</c>, returned by the ABI 2.0
/// exports): the same call can never succeed, so the HTTP API answers 400 with <c>noRetry</c>.
/// </summary>
public class DdbInvalidArgumentsException : DdbException
{
    /// <summary><c>DDBGetLastErrorReason()</c> values of a refused argument (names are only ever added).</summary>
    public static class Reasons
    {
        /// <summary>The output the call would write is larger than the <c>maxBytes</c> it was given.</summary>
        public const string OutputTooLarge = "outputTooLarge";
    }

    public DdbInvalidArgumentsException()
    {
    }

    public DdbInvalidArgumentsException(string message) : base(message)
    {
    }

    public DdbInvalidArgumentsException(string message, Exception innerException) : base(message, innerException)
    {
    }

    public DdbInvalidArgumentsException(string message, string? reason) : base(message)
    {
        Reason = reason;
    }

    /// <summary>The machine-readable reason (<see cref="Reasons"/>), or null when libddb gave none.</summary>
    public string? Reason { get; }
}
