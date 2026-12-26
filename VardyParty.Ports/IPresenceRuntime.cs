namespace VardyParty.Ports;

/// <summary>Starts the presence socket and listens to the player. Safe to call twice.</summary>
public interface IPresenceRuntime
{
    void Start();
}
