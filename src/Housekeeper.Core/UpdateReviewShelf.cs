namespace Housekeeper.Core;

/// Each open app window can confirm its own short-lived offer once. No global mutable "latest" is installed.
public sealed class UpdateReviewShelf(TimeProvider time)
{
    readonly Dictionary<string, (SelfUpdateStatus Offer, DateTimeOffset Expires)> offers = new();
    bool inProgress;
    void Prune()
    {
        var now = time.GetUtcNow();
        foreach (var key in offers.Where(p => p.Value.Expires <= now).Select(p => p.Key).ToArray()) offers.Remove(key);
    }
    public string? Remember(SelfUpdateStatus offer)
    {
        lock (offers)
        {
            Prune();
            if (!offer.UpdateAvailable || string.IsNullOrEmpty(offer.ExpectedSha256)) return null;
            while (offers.Count >= 8) offers.Remove(offers.MinBy(p => p.Value.Expires).Key);
            var ticket = Guid.NewGuid().ToString("N"); offers.Add(ticket, (offer, time.GetUtcNow().AddMinutes(15))); return ticket;
        }
    }
    public SelfUpdateStatus? Begin(string? ticket)
    {
        lock (offers)
        {
            Prune();
            if (inProgress || ticket == null || !offers.Remove(ticket, out var item)) return null;
            inProgress = true; return item.Offer;
        }
    }
    public void End() { lock (offers) { inProgress = false; } }
}
