namespace VardyParty.Kernel;

/// <summary>
/// The Games API could not be reached at all (connect or socket failure, no
/// HTTP status, timeout, a blocked VPN route) after the shared retries. Not an
/// empty catalog and not an HTTP error: the caller keeps its last good board
/// and tells the user the service cannot be reached.
/// </summary>
public class ApiUnreachableException : Exception
{
    public ApiUnreachableException() : base("The Games API could not be reached")
    {
    }

    public ApiUnreachableException(string message) : base(message)
    {
    }

    public ApiUnreachableException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
