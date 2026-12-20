#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace LootValuePlus;

internal static class TabletPricePolicy
{
	private const string KeyPrefix = "tablet|";
	private const int MinimumListings = 20;
	private const int MinimumHistorySamples = 3;

	internal static bool IsBaseName(string? name) => name?.Trim().EndsWith(" Tablet", StringComparison.OrdinalIgnoreCase) == true;

	internal static bool IsTabletPath(string? path) => path != null &&
		(path.Contains("/TowerAugment/", StringComparison.OrdinalIgnoreCase) ||
		 path.Contains("/Tablets/", StringComparison.OrdinalIgnoreCase) ||
		 path.Contains("/PrecursorTablets/", StringComparison.OrdinalIgnoreCase));

	internal static bool IsKey(string key) => key.StartsWith(KeyPrefix, StringComparison.Ordinal);

	internal static string? Key(string name, string? rarity)
	{
		string? variant = rarity?.ToLowerInvariant();
		if (!IsBaseName(name) || variant is not ("normal" or "magic" or "rare")) return null;
		string baseName = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "");
		return KeyPrefix + variant + "|" + baseName;
	}

	internal static bool IsReliable(JToken line)
	{
		int listings = line["listingCount"]?.Value<int?>() ?? 0;
		if (listings < MinimumListings || line["sparkLine"]?["data"] is not JArray history) return false;
		var samples = history.Where(t => t.Type is JTokenType.Float or JTokenType.Integer)
			.Select(t => t.Value<double>()).Where(v => double.IsFinite(v) && v > -100).ToArray();
		if (samples.Length < MinimumHistorySamples) return false;
		// Thin markets can show large jumps even when the listing threshold is met.
		if (listings < 100 && samples.Length >= 4)
		{
			double[] previous = samples[..^1].OrderBy(v => v).ToArray();
			double median = previous[previous.Length / 2];
			if ((100 + samples[^1]) / (100 + median) >= 3) return false;
		}
		return true;
	}

	internal static bool TryGetPrice(IReadOnlyDictionary<string, double> prices, string name, string? rarity, out double price, out bool estimated)
	{
		estimated = false;
		price = 0;
		if (!IsBaseName(name)) return false;
		if (rarity == null)
		{
			// A name-only reward/ground tag has no known rarity. Use a conservative estimate.
			price = new[] { "Normal", "Magic", "Rare" }
				.Select(v => prices.TryGetValue(Key(name, v)!, out double p) ? p : 0)
				.Where(p => p > 0).DefaultIfEmpty(0).Min();
			estimated = price > 0;
			return estimated;
		}
		string? exact = Key(name, rarity);
		if (exact == null) return false;
		if (prices.TryGetValue(exact, out price) && price > 0) return true;
		// A missing normal estimate may use the same base's liquid magic/rare market.
		// Never assign a normal price to a magic or rare tablet.
		if (!rarity.Equals("Normal", StringComparison.OrdinalIgnoreCase)) return false;
		foreach (string fallback in new[] { "Magic", "Rare" })
		{
			if (prices.TryGetValue(Key(name, fallback)!, out price) && price > 0)
			{
				estimated = true;
				return true;
			}
		}
		return false;
	}
}
