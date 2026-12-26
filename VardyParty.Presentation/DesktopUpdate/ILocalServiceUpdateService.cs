namespace VardyParty.Presentation;

public interface ILocalServiceUpdateService
{
    LocalServiceUpdateOffer? Offer { get; }

    event Action<LocalServiceUpdateOffer?>? OfferChanged;

    event Action<string>? ApplyFailed;

    event Action<LocalServiceUpdateStage>? StageChanged;

    void Start();

    Task InstallAsync(LocalServiceUpdateOffer offer, CancellationToken cancellationToken);
}
