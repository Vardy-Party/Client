namespace VardyParty.Kernel;

/// <summary>
/// The Games API answered, or the request failed, without giving a catalogue the app can use: a status
/// such as 429, an empty or unreadable body. Not an empty catalogue, so the board stays (Client#465).
/// </summary>
public class ApiBadAnswerException : Exception
{
    public ApiBadAnswerException() : base("The Games API gave no usable catalogue")
    {
    }

    public ApiBadAnswerException(string message) : base(message)
    {
    }

    public ApiBadAnswerException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
