namespace NinjaPricer;

using GameHelper.Plugin.Price;

public sealed class NinjaPriceProvider(string pluginDirectory) : IPriceSnapshotProvider
{
    private readonly string pluginDirectory = pluginDirectory ?? throw new ArgumentNullException(nameof(pluginDirectory));
    private volatile Snapshot? cached;

    public PriceProviderStatus Status => CaptureSnapshot().Status;

    public IPriceSnapshot CaptureSnapshot()
    {
        var (book, fetching) = PriceFetcher.GetStatus();
        var view = cached;
        if (view == null || view.Revision != book.Revision || view.Status.IsFetching != fetching)
        {
            view = new Snapshot(book, fetching);
            cached = view;
        }
        return view;
    }

    public bool TryGetPrice(PriceQuery query, out PriceQuote quote) => CaptureSnapshot().TryGetPrice(query, out quote);

    public bool TryResolveDisplayName(PriceQuery query, out string displayName) =>
        CaptureSnapshot().TryResolveDisplayName(query, out displayName);

    public bool IsGenericLookupName(string itemName) => PriceFetcher.IsGenericLookupName(itemName);

    public bool HasPriceDataForName(string itemName) => PriceFetcher.HasPriceDataForName(itemName);

    public void RequestRefresh() => PriceFetcher.ForceRefresh(this.pluginDirectory);

    private sealed class Snapshot(PriceFetcher.PriceBook book, bool fetching) : IPriceSnapshot
    {
        public long Revision => book.Revision;
        public decimal ChaosPerDivine { get; } = (decimal)book.ChaosPerDivine;
        public decimal ChaosPerExalted { get; } = (decimal)book.ChaosPerExalted;
        public PriceProviderStatus Status { get; } = new("NinjaPricer", book.Source, book.League,
            fetching, book.ItemCount, new DateTimeOffset(book.LastFetchUtc, TimeSpan.Zero));

        public bool TryGetPrice(PriceQuery query, out PriceQuote quote)
        {
            ArgumentNullException.ThrowIfNull(query);
            var chaos = book.LookupChaos(query.ItemName, query.ExplicitMods, query.InternalPathBasename,
                query.FullItemPath, query.ScoutText);
            if (chaos <= 0)
            {
                quote = null!;
                return false;
            }

            var converted = PriceConversion.FromChaos((decimal)chaos, ChaosPerDivine, ChaosPerExalted);
            quote = new PriceQuote(converted.Chaos, converted.Divine, converted.Exalted, book.Source);
            return true;
        }

        public bool TryResolveDisplayName(PriceQuery query, out string displayName)
        {
            ArgumentNullException.ThrowIfNull(query);
            return book.TryResolveDisplayName(query.InternalPathBasename, out displayName);
        }

        public bool IsGenericLookupName(string itemName) => PriceFetcher.IsGenericLookupName(itemName);

        public bool HasPriceDataForName(string itemName) => book.HasPriceDataForName(itemName);
    }
}
