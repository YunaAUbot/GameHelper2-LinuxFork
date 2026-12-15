using System;
using System.Globalization;
using GameHelper.Plugin.Price;

namespace LootValue;

internal sealed class PriceDecisions
{
	public int UnknownName { get; set; }
	public int AmbiguousName { get; set; }
	public int NoProvider { get; set; }
	public int NoPriceData { get; set; }
	public int InvalidQuote { get; set; }
	public int ProviderError { get; set; }
	public int Priced { get; set; }
	public int BelowThreshold { get; set; }
	public PriceDecisions Snapshot() => (PriceDecisions)MemberwiseClone();
}

internal readonly struct LootValuePricingPass
{
	private readonly IPriceProvider? provider;
	private readonly IPriceSnapshot? snapshot;
	private readonly PriceProviderStatus? status;

	private LootValuePricingPass(IPriceProvider? provider)
	{
		this.provider = provider;
		snapshot = (provider as IPriceSnapshotProvider)?.CaptureSnapshot();
		status = snapshot?.Status ?? provider?.Status;
	}

	public long? Revision => snapshot?.Revision;
	public DateTimeOffset? LastFetchUtc => status?.LastFetchUtc;

	public bool SameIdentity(LootValuePricingPass other) => ReferenceEquals(provider, other.provider)
		&& status?.Source == other.status?.Source && status?.League == other.status?.League;

	public bool SameGeneration(LootValuePricingPass other) => SameIdentity(other)
		&& Revision == other.Revision && LastFetchUtc == other.LastFetchUtc;

	// Legacy providers cannot pin a price book. Discard quotes if their publication
	// changed during the call; the next frame will also discard all earlier results.
	public bool IsCurrent()
	{
		if (snapshot != null || provider == null) return true;
		try
		{
			var live = provider.Status;
			return live?.League == status?.League && live?.Source == status?.Source &&
				live?.LastFetchUtc == status?.LastFetchUtc;
		}
		catch (Exception)
		{
			return false;
		}
	}

	public static LootValuePricingPass Capture(Func<IPriceProvider?> getProvider)
	{
		ArgumentNullException.ThrowIfNull(getProvider, "getProvider");
		try
		{
			return new LootValuePricingPass(getProvider());
		}
		catch (Exception)
		{
			return new LootValuePricingPass(null);
		}
	}

	public void RequestRefreshSafely()
	{
		try
		{
			provider?.RequestRefresh();
		}
		catch (Exception)
		{
		}
	}

	public bool TryPrice(PriceQuery query, long stack, int displayCurrency, out LootValuePrice result, PriceDecisions? decisions = null)
	{
		result = default;
		if (provider == null || stack <= 0)
		{
			if (decisions != null)
			{
				if (provider == null) decisions.NoProvider++;
				else decisions.InvalidQuote++;
			}
			return false;
		}
		try
		{
			PriceQuote quote;
			bool found = snapshot != null ? snapshot.TryGetPrice(query, out quote) : provider.TryGetPrice(query, out quote);
			if (!found)
			{
				if (decisions != null) decisions.NoPriceData++;
				return false;
			}
			if (quote == null || !IsValid(quote) || !IsCurrent())
			{
				if (decisions != null) decisions.InvalidQuote++;
				return false;
			}
			decimal d = quote.ChaosValue * (decimal)stack;
			decimal d2 = quote.DivineValue * (decimal)stack;
			decimal num = quote.ExaltedValue * (decimal)stack;
			(decimal Value, string Currency) pair = displayCurrency switch
			{
				2 => (decimal.Round(d, 1), "chaos"),
				1 => (decimal.Round(num, 1), "ex"),
				_ => (decimal.Round(d2, 3), "divine"),
			};
			decimal item = pair.Value;
			string item2 = pair.Currency;
			result = new LootValuePrice(num, item, FormatValue(item, item2));
			if (decisions != null) decisions.Priced++;
			return true;
		}
		catch (Exception)
		{
			if (decisions != null) decisions.ProviderError++;
			return false;
		}
	}

	public bool TryResolveDisplayName(string lookupKey, out string displayName)
	{
		displayName = string.Empty;
		if (provider == null || string.IsNullOrWhiteSpace(lookupKey))
		{
			return false;
		}
		try
		{
			PriceQuery query = new PriceQuery(lookupKey, Array.Empty<string>(), lookupKey, string.Empty, lookupKey);
			return (snapshot != null ? snapshot.TryResolveDisplayName(query, out displayName) :
				provider.TryResolveDisplayName(query, out displayName)) && !string.IsNullOrWhiteSpace(displayName);
		}
		catch (Exception)
		{
			displayName = string.Empty;
			return false;
		}
	}

	public bool IsGenericLookupName(string itemName)
	{
		try
		{
			return snapshot?.IsGenericLookupName(itemName) ?? provider?.IsGenericLookupName(itemName) ?? true;
		}
		catch (Exception)
		{
			return true;
		}
	}

	public bool HasPriceDataForName(string itemName)
	{
		try
		{
			return snapshot?.HasPriceDataForName(itemName) ?? provider?.HasPriceDataForName(itemName) ?? false;
		}
		catch (Exception)
		{
			return false;
		}
	}

	public bool TryGetStatus(out PriceProviderStatus status)
	{
		status = this.status!;
		return status != null;
	}

	private static bool IsValid(PriceQuote quote)
	{
		if (quote.ChaosValue > 0m && quote.DivineValue > 0m && quote.ExaltedValue > 0m)
		{
			return !string.IsNullOrWhiteSpace(quote.SourceName);
		}
		return false;
	}

	private static string FormatValue(decimal value, string currency)
	{
		if (!(currency == "divine"))
		{
			if (currency == "chaos")
			{
				return value.ToString("0.#", CultureInfo.InvariantCulture) + " c";
			}
			return value.ToString("0.#", CultureInfo.InvariantCulture) + " ex";
		}
		return value.ToString("0.00", CultureInfo.InvariantCulture) + " div";
	}
}
