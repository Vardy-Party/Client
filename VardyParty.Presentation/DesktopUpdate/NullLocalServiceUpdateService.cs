namespace VardyParty.Presentation;

public sealed class NullLocalServiceUpdateService : ILocalServiceUpdateService
{
    public LocalServiceUpdateOffer? Offer => null;

    public event Action<LocalServiceUpdateOffer?>? OfferChanged
    {
        add { }
        remove { }
    }

    public event Action<string>? ApplyFailed
    {
        add { }
        remove { }
    }

    public event Action<LocalServiceUpdateStage>? StageChanged
    {
        add { }
        remove { }
    }

    public void Start()
    {
    }

    public Task InstallAsync(LocalServiceUpdateOffer offer, CancellationToken cancellationToken) =>
        Task.CompletedTask;
}
