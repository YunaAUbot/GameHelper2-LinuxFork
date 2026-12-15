// <copyright file="IPriceProvider.cs" company="GameHelper">
// Copyright (c) GameHelper. All rights reserved.
// </copyright>

namespace GameHelper.Plugin.Price
{
    /// <summary>
    /// Provides host-wide item price lookups across plugin load contexts.
    /// </summary>
    public interface IPriceProvider
    {
        PriceProviderStatus Status { get; }

        bool TryGetPrice(PriceQuery query, out PriceQuote quote);

        bool TryResolveDisplayName(PriceQuery query, out string displayName);

        bool IsGenericLookupName(string itemName);

        bool HasPriceDataForName(string itemName);

        void RequestRefresh();
    }

    /// <summary>
    /// Optional provider capability for consumers whose work spans multiple calls or frames.
    /// </summary>
    public interface IPriceSnapshotProvider : IPriceProvider
    {
        IPriceSnapshot CaptureSnapshot();
    }

    /// <summary>
    /// A read-only view of one published generation. Status, resolution, rates and quotes
    /// remain fixed even across provider refreshes. Revision is local to the provider.
    /// </summary>
    public interface IPriceSnapshot
    {
        long Revision { get; }

        PriceProviderStatus Status { get; }

        decimal ChaosPerDivine { get; }

        decimal ChaosPerExalted { get; }

        bool TryGetPrice(PriceQuery query, out PriceQuote quote);

        bool TryResolveDisplayName(PriceQuery query, out string displayName);

        bool IsGenericLookupName(string itemName);

        bool HasPriceDataForName(string itemName);
    }
}
