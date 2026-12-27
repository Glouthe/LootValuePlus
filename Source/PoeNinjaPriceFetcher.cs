using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GameHelper.Utils;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace LootValuePlus;

public static class PoeNinjaPriceFetcher
{
	private readonly struct ProviderResult(RatePair rates, bool success, bool complete)
	{
		public RatePair Rates { get; } = rates;

		public bool Success { get; } = success;
		public bool Complete { get; } = complete;
	}

	private readonly struct RatePair(double divChaos, double exChaos)
	{
		public double DivChaos { get; } = divChaos;

		public double ExChaos { get; } = exChaos;
	}

	private sealed class ProviderFetchState
	{
		private const int FailureThreshold = 2;

		public int SuccessfulRequests { get; private set; }

		public int ConsecutiveFailures { get; private set; }
		public int FailedRequests { get; private set; }

		public bool FailedRepeatedly => ConsecutiveFailures >= 2;

		public void RecordSuccess()
		{
			SuccessfulRequests++;
			ConsecutiveFailures = 0;
		}

		public void RecordRateLimit()
		{
			FailedRequests++;
			ConsecutiveFailures = 2;
		}

		public void RecordFailure()
		{
			FailedRequests++;
			ConsecutiveFailures++;
		}
	}

	public const int SourcePoeNinja = 0;

	public const int SourcePoe2Scout = 1;

	private const string ScoutApiBaseUrl = "https://api.poe2scout.com/poe2";

	// v5 separates unique artwork aliases and splits unique prices by base type.
	private const int CacheSchemaVersion = 5;

	private static readonly string[] ScoutCurrencyCategories = new string[17]
	{
		"currency", "ritual", "runes", "idol", "essences", "fragments", "abyss", "breach", "delirium", "expedition",
		"incursion", "ultimatum", "vaal", "vaultkeys", "verisium", "uncutgems", "lineagesupportgems"
	};

	private static readonly string[] ScoutUniqueCategories = new string[7] { "weapon", "armour", "accessory", "flask", "jewel", "map", "sanctum" };

	private static readonly string[] NinjaExchangeTypes = new string[]
	{
		"Currency", "Ritual", "Runes", "Idols", "Essences", "Fragments", "Abyss", "Breach",
		"Delirium", "Expedition", "Ultimatum", "UncutGems", "Forgemarks", "Verisium",
		"LineageSupportGems", "SoulCores"
	};

	private static readonly string[] NinjaStashTypes = new string[] { "UniqueArmours", "UniqueAccessories", "UniqueCharms", "UniqueWeapons", "UniqueJewels", "UniqueFlasks", "UniqueTablets", "PrecursorTablets" };

	private static readonly HashSet<string> GenericLookupNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
	{
		"Charm", "Ring", "Belt", "Wand", "Staff", "Bow", "Spear", "Gloves", "Boots", "Helmet",
		"Shield", "Quiver", "Amulet", "Focus", "Body Armour", "Quarterstaff", "Sceptre", "Mace", "Map", "Idol",
		"Omen", "Gem", "Flask", "Currency", "Rune"
	};

	// Different tiers share artwork. These are game item IDs, not icon-derived aliases.
	private static readonly Dictionary<string, string> CurrencyItemNames = new(StringComparer.OrdinalIgnoreCase)
	{
		["CurrencyAddModToRare"] = "Exalted Orb",
		["CurrencyAddModToRare2"] = "Greater Exalted Orb",
		["CurrencyAddModToRare3"] = "Perfect Exalted Orb",
		["CurrencyRerollRare"] = "Chaos Orb",
		["CurrencyRerollRare2"] = "Greater Chaos Orb",
		["CurrencyRerollRare3"] = "Perfect Chaos Orb",
		["CurrencyAddModToMagic"] = "Orb of Augmentation",
		["CurrencyAddModToMagic2"] = "Greater Orb of Augmentation",
		["CurrencyAddModToMagic3"] = "Perfect Orb of Augmentation",
		["CurrencyUpgradeToMagic"] = "Orb of Transmutation",
		["CurrencyUpgradeToMagic2"] = "Greater Orb of Transmutation",
		["CurrencyUpgradeToMagic3"] = "Perfect Orb of Transmutation",
		["CurrencyUpgradeMagicToRare"] = "Regal Orb",
		["CurrencyUpgradeMagicToRare2"] = "Greater Regal Orb",
		["CurrencyUpgradeMagicToRare3"] = "Perfect Regal Orb",
		["CurrencyModValues"] = "Divine Orb"
	};

	private static readonly Dictionary<string, string> ExactCurrencyNames =
		CurrencyItemNames.Values.ToDictionary(NormalizeKey);

	private static readonly Dictionary<string, string> DefaultPathBasenames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
	{
		["goldenuniquecharm"] = "Rite of Passage",
		["silveruniquecharm"] = "The Fall of the Axe",
		["stoneuniquecharm"] = "For Utopia",
		["thawinguniquecharm"] = "Nascent Hope",
		["dousinguniquecharm"] = "Beira's Anguish",
		["topazuniquecharm"] = "Valako's Roar",
		["staunchinguniquecharm"] = "Sanguis Heroum",
		["groundinguniquecharm"] = "The Black Cat",
		["rubyuniquecharm"] = "Ngamahu's Chosen",
		["chaosuniquecharm"] = "Forsaken Bangle",
		["antidoteuniquecharm"] = "Arakaali's Gift",
		["sapphireuniquecharm"] = "Breath of the Mountains"
	};

	private static readonly HttpClient Http = CreateHttpClient();

	private static readonly object Gate = new object();

	private static Dictionary<string, double> flatPricesChaos = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

	private static Dictionary<string, List<UniquePriceListing>> uniqueListingsByName = new Dictionary<string, List<UniquePriceListing>>(StringComparer.OrdinalIgnoreCase);

	private static Dictionary<string, string> uniqueArtBasenameToItemName = new(StringComparer.OrdinalIgnoreCase);

	private static Dictionary<string, string> pathBasenameToItemName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

	private static bool isFetching;

	private static bool isFailingOver;

	private static string pluginDir = string.Empty;

	private static string cacheFilePath = string.Empty;

	private static DateTime nextFetchAttemptUtc;
	private static DateTime lastFetchTime = DateTime.MinValue;
	private static DateTime lastCompleteFetchTime = DateTime.MinValue;
	private static int publishedSource = 1;
	private static readonly TimeSpan PartialRetention = TimeSpan.FromMinutes(30);

	private static int configuredSource = 1;

	private static int activeSource = 1;

	private static string configuredLeague = "Conquerors of Wraeclast";

	private static int configuredRefreshMinutes = 5;

	private static double chaosPerDivine;

	private static double chaosPerExalted;

	private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10L);

	public static double DivineToExaltedRate { get; private set; } = 80.0;

	public static int LoadedItemCount { get; private set; }

	public static DateTime LastFetchUtc => lastFetchTime;
	public static bool IsPartialSnapshot { get; private set; }

	public static bool IsFetching => isFetching;

	public static bool IsFailingOver => isFailingOver;

	public static bool IsUsingFallback => activeSource != configuredSource;

	public static string ActiveSourceName => SourceName(activeSource);

	private static HttpClient CreateHttpClient()
	{
		return new HttpClient
		{
			Timeout = Timeout.InfiniteTimeSpan,
			DefaultRequestHeaders = { { "User-Agent", "LootValuePlus-GameHelper-Plugin" } }
		};
	}

	private static async Task<string?> TryGetStringAsync(string url, ProviderFetchState health)
	{
		if (new Uri(url).Host == "poe.ninja")
		{
			using (CancellationTokenSource timeout = new CancellationTokenSource(RequestTimeout))
			{
				using HttpResponseMessage reply = await PoeNinjaRequests.GetAsync(Http, url, timeout.Token).ConfigureAwait(continueOnCapturedContext: false);
				if (reply == null)
				{
					health.RecordRateLimit();
					return null;
				}
				if (!reply.IsSuccessStatusCode)
				{
					health.RecordFailure();
					return null;
				}
				string text = await reply.Content.ReadAsStringAsync().ConfigureAwait(continueOnCapturedContext: false);
				if (!LooksLikeJson(text))
				{
					health.RecordFailure();
					return null;
				}
				health.RecordSuccess();
				return text;
			}
		}
		using CancellationTokenSource requestCancellation = new CancellationTokenSource();
		Task<string> stringAsync = Http.GetStringAsync(url, requestCancellation.Token);
		Task<string> safeRequest = stringAsync.ContinueWith((Task<string> completedRequest) =>
		{
			if (completedRequest.Status == TaskStatus.RanToCompletion)
			{
				return completedRequest.Result;
			}
			_ = completedRequest.Exception;
			return (string)null;
		}, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
		if (await Task.WhenAny(safeRequest, Task.Delay(RequestTimeout)).ConfigureAwait(continueOnCapturedContext: false) != safeRequest)
		{
			requestCancellation.Cancel();
			health.RecordFailure();
			Console.WriteLine($"[LootValuePlus] {new Uri(url).Host} request timed out after {RequestTimeout.TotalSeconds:0}s ({health.ConsecutiveFailures}/2 consecutive failures).");
			return null;
		}
		string text2 = await safeRequest.ConfigureAwait(continueOnCapturedContext: false);
		if (text2 == null)
		{
			health.RecordFailure();
			Console.WriteLine($"[LootValuePlus] {new Uri(url).Host} request failed ({health.ConsecutiveFailures}/2 consecutive failures).");
		}
		else
		{
			if (!LooksLikeJson(text2))
			{
				health.RecordFailure();
				Console.WriteLine($"[LootValuePlus] {new Uri(url).Host} returned a non-JSON response ({health.ConsecutiveFailures}/2 consecutive failures).");
				return null;
			}
			health.RecordSuccess();
		}
		return text2;
	}

	private static bool LooksLikeJson(string response)
	{
		foreach (char c in response)
		{
			if (!char.IsWhiteSpace(c))
			{
				if (c == '"' || c == '[' || c == '{')
				{
					return true;
				}
				return false;
			}
		}
		return false;
	}

	public static void Configure(int priceSource, string league, int refreshIntervalMinutes)
	{
		int num = ((priceSource != 0) ? 1 : 0);
		string a = (string.IsNullOrWhiteSpace(league) ? "Conquerors of Wraeclast" : league.Trim());
		lock (Gate)
		{
			if (num != configuredSource || !string.Equals(a, configuredLeague, StringComparison.OrdinalIgnoreCase))
			{
				activeSource = num;
				publishedSource = num;
				flatPricesChaos.Clear();
				uniqueListingsByName.Clear();
				pathBasenameToItemName.Clear();
				uniqueArtBasenameToItemName.Clear();
				LoadedItemCount = 0;
				lastFetchTime = DateTime.MinValue;
				lastCompleteFetchTime = DateTime.MinValue;
				IsPartialSnapshot = false;
				nextFetchAttemptUtc = DateTime.MinValue;
			}
			configuredSource = num;
			configuredLeague = a;
			configuredRefreshMinutes = Math.Max(1, refreshIntervalMinutes);
		}
	}

	public static void Initialize(string pluginDirectory)
	{
		pluginDir = pluginDirectory;
		cacheFilePath = Path.Combine(pluginDirectory, "price_cache.json");
		if (TryLoadCacheFromDisk())
		{
			if (NeedsPathIndexRebuild() || DateTime.UtcNow - lastFetchTime >= TimeSpan.FromMinutes(configuredRefreshMinutes))
			{
				StartFetch();
			}
		}
		else
		{
			StartFetch();
		}
	}

	public static void RefreshIfNeeded()
	{
		if (!isFetching && pluginDir != null && pluginDir.Length != 0 && DateTime.UtcNow >= nextFetchAttemptUtc && !(DateTime.UtcNow - lastFetchTime < TimeSpan.FromMinutes(configuredRefreshMinutes)))
		{
			StartFetch();
		}
	}

	public static void ForceRefresh(string pluginDirectory, bool ignoreCooldown = false)
	{
		if (!isFetching && (ignoreCooldown || !(DateTime.UtcNow - lastFetchTime < TimeSpan.FromSeconds(30L))))
		{
			pluginDir = pluginDirectory;
			cacheFilePath = Path.Combine(pluginDirectory, "price_cache.json");
			StartFetch();
		}
	}

	public static bool TryResolveUniqueDisplayName(string artBasename, out string displayName, bool strictArt = false)
	{
		lock (Gate)
		{
			return TryResolveUniqueDisplayNameCore(artBasename, out displayName, strictArt);
		}
	}

	private static bool TryResolveUniqueDisplayNameCore(string artBasename, out string displayName, bool strictArt)
	{
		displayName = string.Empty;
		if (string.IsNullOrWhiteSpace(artBasename)) return false;

		var normalizedKey = NormalizeKey(artBasename);
		if (DefaultPathBasenames.TryGetValue(normalizedKey, out var defaultName))
		{
			displayName = defaultName;
			return true;
		}

		if (uniqueArtBasenameToItemName.TryGetValue(normalizedKey, out var uniqueName) &&
			!string.IsNullOrWhiteSpace(uniqueName))
		{
			displayName = uniqueName;
			return true;
		}

		if (strictArt) return false;

		if (pathBasenameToItemName.TryGetValue(normalizedKey, out var resolvedName) &&
			!string.IsNullOrWhiteSpace(resolvedName))
		{
			displayName = resolvedName;
			return true;
		}

		return false;
	}

	public static bool TryResolveDisplayName(string internalPathBasename, out string displayName)
	{
		lock (Gate)
		{
			return TryResolveDisplayNameCore(internalPathBasename, out displayName);
		}
	}

	private static bool TryResolveDisplayNameCore(string internalPathBasename, out string displayName)
	{
		displayName = string.Empty;
		if (string.IsNullOrWhiteSpace(internalPathBasename))
		{
			return false;
		}
		if (CurrencyItemNames.TryGetValue(internalPathBasename, out string currencyName))
		{
			displayName = currencyName;
			return true;
		}
		if (DefaultPathBasenames.TryGetValue(NormalizeKey(internalPathBasename), out string value))
		{
			displayName = value;
			return true;
		}
		if (pathBasenameToItemName.TryGetValue(NormalizeKey(internalPathBasename), out string value2) && !string.IsNullOrWhiteSpace(value2))
		{
			displayName = value2;
			return true;
		}
		return false;
	}

	public static bool IsGenericLookupName(string? name)
	{
		if (string.IsNullOrWhiteSpace(name))
		{
			return true;
		}
		string text = name.Trim();
		if (text.Length < 4)
		{
			return true;
		}
		if (GenericLookupNames.Contains(text))
		{
			return true;
		}
		if (text.StartsWith("Item ", StringComparison.Ordinal))
		{
			return true;
		}
		return false;
	}

	public static bool HasPriceDataForName(string? name)
	{
		lock (Gate)
		{
			return HasPriceDataForNameUnlocked(name);
		}
	}

	private static bool HasPriceDataForNameUnlocked(string? name)
	{
		if (string.IsNullOrWhiteSpace(name))
		{
			return false;
		}
		string text = NormalizeKey(name);
		if (text.Length == 0)
		{
			return false;
		}
		if (!flatPricesChaos.ContainsKey(text))
		{
			return uniqueListingsByName.ContainsKey(text);
		}
		return true;
	}

	public static double GetDivineValue(PoeNinjaPrice price)
	{
		if (price == null)
		{
			return 0.0;
		}
		if (chaosPerDivine <= 0.0)
		{
			return 0.0;
		}
		return price.PriceChaos / chaosPerDivine;
	}

	public static double GetChaosPerDivine()
	{
		lock (Gate)
		{
			return chaosPerDivine;
		}
	}

	public static (double Value, string Currency) GetDisplayPrice(PoeNinjaPrice price, int displayCurrency, bool preservePrecision = false)
	{
		if (price == null)
		{
			return (Value: 0.0, Currency: "divine");
		}
		double exalted = price.ChaosPerExalted > 0 ? price.ChaosPerExalted : chaosPerExalted;
		double divine = price.ChaosPerDivine > 0 ? price.ChaosPerDivine : chaosPerDivine;
		var (value, currency) = displayCurrency switch
		{
			2 => (Value: price.PriceChaos, Currency: "chaos"),
			1 => (Value: exalted > 0 ? price.PriceChaos / exalted : price.Price, Currency: "ex"),
			_ => (Value: divine > 0 ? price.PriceChaos / divine : price.Price, Currency: "divine"),
		};
		return (preservePrecision ? value : Math.Round(value, displayCurrency is 1 or 2 ? 1 : 3), currency);
	}

	public static PoeNinjaPrice? GetPrice(string itemName, IReadOnlyList<string>? mods = null, string? internalPathBasename = null, string? fullItemPath = null, string? scoutText = null, string? itemRarity = null, string? baseType = null)
	{
		if (string.IsNullOrWhiteSpace(itemName) && string.IsNullOrWhiteSpace(internalPathBasename) && string.IsNullOrWhiteSpace(scoutText) && (mods == null || mods.Count == 0))
		{
			return null;
		}
		lock (Gate)
		{
			if (!string.Equals(itemRarity, "Unique", StringComparison.OrdinalIgnoreCase) &&
				(TabletPricePolicy.IsBaseName(itemName) || TabletPricePolicy.IsTabletPath(fullItemPath)))
			{
				string tabletName = itemName;
				if (!TabletPricePolicy.IsBaseName(tabletName) && internalPathBasename != null &&
					TryResolveDisplayNameCore(internalPathBasename, out string resolved)) tabletName = resolved;
				return LookupTabletPrice(tabletName, itemRarity);
			}
			string? currencyName = GetExactCurrencyName(itemName, internalPathBasename, fullItemPath);
			if (currencyName != null)
			{
				return LookupExactCurrencyPrice(currencyName);
			}
			// The item's actual currency name is more specific than a shared artwork alias.
			if (fullItemPath?.StartsWith("Metadata/Items/Currency/", StringComparison.OrdinalIgnoreCase) == true
				&& !IsGenericLookupName(itemName) && flatPricesChaos.TryGetValue(NormalizeKey(itemName), out double exactPrice))
				return FromChaos(exactPrice);
			foreach (string item in BuildNameCandidates(itemName, internalPathBasename, fullItemPath, scoutText, baseType))
			{
				if (!HasPriceDataForNameUnlocked(item))
				{
					continue;
				}
				PoeNinjaPrice poeNinjaPrice = LookupPrice(item, mods);
				if (poeNinjaPrice != null)
				{
					return poeNinjaPrice;
				}
				if (mods != null && mods.Count > 0)
				{
					PoeNinjaPrice poeNinjaPrice2 = LookupByModsForName(item, mods);
					if (poeNinjaPrice2 != null)
					{
						return poeNinjaPrice2;
					}
				}
			}
			return null;
		}
	}

	internal static PoeNinjaPrice? GetNamedRewardPrice(string name)
	{
		string key = NormalizeKey(name);
		if (key.Length == 0 || IsGenericLookupName(name))
		{
			return null;
		}
		lock (Gate)
		{
			if (TabletPricePolicy.IsBaseName(name)) return LookupTabletPrice(name, null);
			string? currencyName = GetExactCurrencyName(name, null, null);
			if (currencyName != null)
			{
				return LookupExactCurrencyPrice(currencyName);
			}
			if (flatPricesChaos.TryGetValue(key, out double price))
			{
				return FromChaos(price);
			}
			if (uniqueListingsByName.TryGetValue(key, out var listings))
			{
				return FromChaos(GetMedianListingPrice(listings));
			}
			if (key.EndsWith('s') && flatPricesChaos.TryGetValue(key[..^1], out price))
			{
				return FromChaos(price);
			}
			return null;
		}
	}

	private static PoeNinjaPrice? LookupTabletPrice(string name, string? rarity)
	{
		return TabletPricePolicy.TryGetPrice(flatPricesChaos, name, rarity, out double price, out bool estimated)
			? FromChaos(price, estimated) : null;
	}

	private static string? GetExactCurrencyName(string name, string? basename, string? path)
	{
		if (path?.StartsWith("Metadata/Items/Currency/", StringComparison.OrdinalIgnoreCase) == true)
		{
			basename = path[(path.LastIndexOf('/') + 1)..];
		}
		if (basename != null && CurrencyItemNames.TryGetValue(basename, out string fromPath))
		{
			return fromPath;
		}
		string key = NormalizeKey(name);
		if (ExactCurrencyNames.TryGetValue(key, out string fromName))
		{
			return fromName;
		}
		return key.EndsWith('s') && ExactCurrencyNames.TryGetValue(key[..^1], out string singular) ? singular : null;
	}

	private static PoeNinjaPrice? LookupExactCurrencyPrice(string name)
	{
		if (LoadedItemCount == 0)
		{
			return null;
		}
		return name switch
		{
			"Exalted Orb" => FromChaos(chaosPerExalted),
			"Divine Orb" => FromChaos(chaosPerDivine),
			"Chaos Orb" => FromChaos(1),
			_ => flatPricesChaos.TryGetValue(NormalizeKey(name), out double price) ? FromChaos(price) : null
		};
	}

	private static List<string> BuildNameCandidates(
		string itemName,
		string? internalPathBasename,
		string? fullItemPath,
		string? scoutText,
		string? baseType)
	{
		var candidates = new List<string>();
		var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		void add(string? value)
		{
			if (string.IsNullOrWhiteSpace(value)) return;
			var trimmed = value.Trim();
			if (IsGenericLookupName(trimmed)) return;
			if (seen.Add(trimmed)) candidates.Add(trimmed);
		}

		void addVariantCandidates(string? name)
		{
			if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(baseType)) return;
			var trimmedName = name.Trim();
			var trimmedBase = baseType.Trim();
			if (IsGenericLookupName(trimmedName)) return;

			if (trimmedBase.Contains("Runeforged", StringComparison.OrdinalIgnoreCase))
				add($"{trimmedName} Runeforged");
			else if (trimmedBase.Contains("Runemastered", StringComparison.OrdinalIgnoreCase))
				add($"{trimmedName} Runemastered");

			else if (fullItemPath?.Contains("Verisium", StringComparison.OrdinalIgnoreCase) == true)
			{
				// Localized base names may lack the English prefix. Never guess between two variants.
				var forged = $"{trimmedName} Runeforged";
				var mastered = $"{trimmedName} Runemastered";
				var hasForged = flatPricesChaos.ContainsKey(NormalizeKey(forged));
				if (hasForged != flatPricesChaos.ContainsKey(NormalizeKey(mastered)))
					add(hasForged ? forged : mastered);
			}

			var withBase = $"{trimmedName} {trimmedBase}";
			if (!trimmedName.EndsWith($" {trimmedBase}", StringComparison.OrdinalIgnoreCase) &&
				flatPricesChaos.ContainsKey(NormalizeKey(withBase)))
			{
				add(withBase);
			}
		}

		void addPathBasename(string? basename)
		{
			if (string.IsNullOrWhiteSpace(basename)) return;
			if (TryResolveDisplayNameCore(basename, out var mapped))
			{
				addVariantCandidates(mapped);
				add(mapped);
			}
			add(basename);
		}

		addVariantCandidates(itemName);
		addVariantCandidates(scoutText);
		add(scoutText);
		addPathBasename(internalPathBasename);

		if (!string.IsNullOrWhiteSpace(fullItemPath))
		{
			foreach (var segment in fullItemPath.Split('/', StringSplitOptions.RemoveEmptyEntries))
				addPathBasename(segment);
		}

		add(itemName);
		return candidates;
	}

	private static PoeNinjaPrice? LookupPrice(string itemName, IReadOnlyList<string>? mods)
	{
		if (string.IsNullOrWhiteSpace(itemName))
		{
			return null;
		}
		double val = 0.0;
		if (mods != null && mods.Count > 0 && uniqueListingsByName.TryGetValue(NormalizeKey(itemName), out List<UniquePriceListing> value) && value.Count > 0)
		{
			val = ResolveUniquePrice(value, mods);
		}
		flatPricesChaos.TryGetValue(NormalizeKey(itemName), out var value2);
		double num = Math.Max(val, value2);
		if (num > 0.0)
		{
			return FromChaos(num);
		}
		return null;
	}

	private static PoeNinjaPrice? LookupByModsForName(string itemName, IReadOnlyList<string> mods)
	{
		if (string.IsNullOrWhiteSpace(itemName) || mods == null || mods.Count == 0)
		{
			return null;
		}
		if (!uniqueListingsByName.TryGetValue(NormalizeKey(itemName), out List<UniquePriceListing> value) || value.Count == 0)
		{
			return null;
		}
		UniquePriceListing uniquePriceListing = PickBestListingByMods(value, mods);
		if (uniquePriceListing == null)
		{
			return null;
		}
		flatPricesChaos.TryGetValue(NormalizeKey(itemName), out var value2);
		double num = Math.Max(uniquePriceListing.PriceChaos, value2);
		if (!(num > 0.0))
		{
			return null;
		}
		return FromChaos(num);
	}

	private static double ResolveUniquePrice(List<UniquePriceListing> listings, IReadOnlyList<string>? mods)
	{
		if (listings == null || listings.Count == 0)
		{
			return 0.0;
		}
		if (mods != null && mods.Count > 0)
		{
			return PickBestListingByMods(listings, mods)?.PriceChaos ?? GetMedianListingPrice(listings);
		}
		return GetMedianListingPrice(listings);
	}

	private static double GetMedianListingPrice(IEnumerable<UniquePriceListing> listings)
	{
		List<double> list = new List<double>();
		foreach (UniquePriceListing listing in listings)
		{
			if (listing.PriceChaos > 0.0)
			{
				list.Add(listing.PriceChaos);
			}
		}
		if (list.Count == 0)
		{
			return 0.0;
		}
		list.Sort();
		return list[list.Count / 2];
	}

	private static UniquePriceListing? PickBestListingByMods(IEnumerable<UniquePriceListing> listings, IReadOnlyList<string> mods)
	{
		UniquePriceListing uniquePriceListing = null;
		int num = 0;
		foreach (UniquePriceListing listing in listings)
		{
			int num2 = ScoreModMatch(mods, listing.ExplicitMods);
			if (num2 > num)
			{
				num = num2;
				uniquePriceListing = listing;
			}
		}
		int num3 = ((mods.Count >= 4) ? 2 : 3);
		if (uniquePriceListing == null || num < num3)
		{
			return null;
		}
		return uniquePriceListing;
	}

	private static int ScoreModMatch(IReadOnlyList<string> itemMods, IReadOnlyList<string> listingMods)
	{
		if (itemMods == null || listingMods == null || itemMods.Count == 0 || listingMods.Count == 0)
		{
			return 0;
		}
		int num = 0;
		foreach (string itemMod in itemMods)
		{
			string text = NormalizeMod(itemMod);
			if (text.Length < 4)
			{
				continue;
			}
			foreach (string listingMod in listingMods)
			{
				string text2 = NormalizeMod(listingMod);
				if (text2 == text)
				{
					num += 3;
					break;
				}
				if (text2.Contains(text) || text.Contains(text2))
				{
					num += 2;
					break;
				}
				List<int> list = ExtractNumbers(itemMod);
				List<int> second = ExtractNumbers(listingMod);
				if (list.Count > 0 && list.SequenceEqual(second))
				{
					num++;
					break;
				}
			}
		}
		return num;
	}

	private static List<int> ExtractNumbers(string text)
	{
		List<int> list = new List<int>();
		foreach (Match item in Regex.Matches(text ?? string.Empty, "-?\\d+"))
		{
			if (int.TryParse(item.Value, out var result))
			{
				list.Add(result);
			}
		}
		return list;
	}

	private static string NormalizeMod(string mod)
	{
		if (string.IsNullOrWhiteSpace(mod))
		{
			return string.Empty;
		}
		return Regex.Replace(mod.ToLowerInvariant(), "\\s+", " ").Trim();
	}

	private static PoeNinjaPrice? FromChaos(double chaosValue, bool estimated = false)
	{
		if (!double.IsFinite(chaosValue) || chaosValue <= 0)
		{
			return null;
		}
		PoeNinjaPrice poeNinjaPrice = new PoeNinjaPrice
		{
			PriceChaos = chaosValue,
			IsEstimated = estimated,
			ChaosPerExalted = chaosPerExalted,
			ChaosPerDivine = chaosPerDivine
		};
		if (chaosPerDivine > 0.0 && chaosValue >= chaosPerDivine)
		{
			poeNinjaPrice.Price = chaosValue / chaosPerDivine;
			poeNinjaPrice.Currency = "divine";
			return poeNinjaPrice;
		}
		if (chaosPerExalted > 0.0 && chaosValue >= chaosPerExalted)
		{
			poeNinjaPrice.Price = chaosValue / chaosPerExalted;
			poeNinjaPrice.Currency = "ex";
			return poeNinjaPrice;
		}
		poeNinjaPrice.Price = chaosValue;
		poeNinjaPrice.Currency = "chaos";
		return poeNinjaPrice;
	}

	private static bool NeedsPathIndexRebuild()
	{
		lock (Gate)
		{
			return pathBasenameToItemName.Count == 0 && (flatPricesChaos.Count > 0 || uniqueListingsByName.Count > 0);
		}
	}

	private static void StartFetch()
	{
		lock (Gate)
		{
			if (isFetching)
			{
				return;
			}
			isFailingOver = false;
			isFetching = true;
			nextFetchAttemptUtc = DateTime.UtcNow.AddMinutes(1);
			int source = configuredSource;
			string league = configuredLeague;
			Task.Run(() => FetchPricesAsync(source, league));
		}
	}

	private static async Task FetchPricesAsync(int requestedSource, string league)
	{
		try
		{
			Dictionary<string, double> flat = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
			Dictionary<string, List<UniquePriceListing>> uniques = new Dictionary<string, List<UniquePriceListing>>(StringComparer.OrdinalIgnoreCase);
			var uniqueArtNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			Dictionary<string, string> pathNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			double divChaos = 0;
			double exChaos = 0;
			int source = requestedSource;
			ProviderResult providerResult = await FetchProviderAsync(source, league, flat, uniques, pathNames, uniqueArtNames, divChaos, exChaos).ConfigureAwait(continueOnCapturedContext: false);
			if (!providerResult.Success)
			{
				int source2 = 1 - source;
				lock (Gate)
				{
					if (requestedSource != configuredSource || !string.Equals(league, configuredLeague, StringComparison.OrdinalIgnoreCase))
					{
						return;
					}
					activeSource = source2;
				}
				isFailingOver = true;
				Console.WriteLine($"[LootValuePlus] {SourceName(source)} returned no usable prices or failed repeatedly; switching automatically to {SourceName(source2)}.");
				flat = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
				uniques = new Dictionary<string, List<UniquePriceListing>>(StringComparer.OrdinalIgnoreCase);
				pathNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
				uniqueArtNames.Clear();
				providerResult = await FetchProviderAsync(source2, league, flat, uniques, pathNames, uniqueArtNames, divChaos, exChaos).ConfigureAwait(continueOnCapturedContext: false);
				source = source2;
			}
			if (!providerResult.Success)
			{
				return;
			}
			divChaos = providerResult.Rates.DivChaos;
			exChaos = providerResult.Rates.ExChaos;
			lock (Gate)
			{
				if (requestedSource != configuredSource || !string.Equals(league, configuredLeague, StringComparison.OrdinalIgnoreCase))
				{
					return;
				}
				DateTime now = DateTime.UtcNow;
				bool retainPrevious = LoadedItemCount > 0 && now - lastCompleteFetchTime <= PartialRetention;
				if (!providerResult.Complete && retainPrevious && source != publishedSource)
				{
					// A partial fallback must not replace a recent full snapshot from another provider.
					activeSource = publishedSource;
					IsPartialSnapshot = true;
					return;
				}
				if (!providerResult.Complete && retainPrevious && source == publishedSource)
				{
					RetainMissingPrices(flat, flatPricesChaos.Where(entry => !TabletPricePolicy.IsKey(entry.Key)));
					RetainMissingPrices(uniques, uniqueListingsByName);
					RetainMissingPrices(pathNames, pathBasenameToItemName);
					RetainMissingPrices(uniqueArtNames, uniqueArtBasenameToItemName);
				}
				activeSource = publishedSource = source;
				flatPricesChaos = flat;
				uniqueListingsByName = uniques;
				pathBasenameToItemName = pathNames;
				uniqueArtBasenameToItemName = uniqueArtNames;
				chaosPerDivine = ((divChaos > 0.0) ? divChaos : chaosPerDivine);
				chaosPerExalted = ((exChaos > 0.0) ? exChaos : chaosPerExalted);
				if (chaosPerExalted > 0.0)
				{
					DivineToExaltedRate = chaosPerDivine / chaosPerExalted;
				}
				LoadedItemCount = flat.Count + uniques.Values.Sum((List<UniquePriceListing> v) => v.Count);
				lastFetchTime = now;
				IsPartialSnapshot = !providerResult.Complete;
				if (providerResult.Complete) lastCompleteFetchTime = now;
			}
			SaveCacheToDisk(requestedSource, league);
		}
		catch
		{
		}
		finally
		{
			activeSource = publishedSource;
			isFailingOver = false;
			isFetching = false;
		}
	}

	internal static void RetainMissingPrices<T>(Dictionary<string, T> current, IEnumerable<KeyValuePair<string, T>> previous)
	{
		foreach (var entry in previous) current.TryAdd(entry.Key, entry.Value);
	}

	private static async Task<ProviderResult> FetchProviderAsync(int source, string league, Dictionary<string, double> flat, Dictionary<string, List<UniquePriceListing>> uniques, Dictionary<string, string> pathNames, Dictionary<string, string> uniqueArtNames, double divChaos, double exChaos)
	{
		ProviderFetchState health = new ProviderFetchState();
		bool supplementalComplete = true;
		RatePair rates;
		if (source == SourcePoe2Scout)
		{
			rates = await FetchFromScoutAsync(league, flat, uniques, pathNames, uniqueArtNames, divChaos, exChaos, health).ConfigureAwait(continueOnCapturedContext: false);
			if (!health.FailedRepeatedly && HasUsablePrices(flat, uniques))
			{
				ProviderFetchState health2 = new ProviderFetchState();
				rates = await FetchNinjaStashOverviewsAsync(league, flat, pathNames, uniqueArtNames, rates.DivChaos, rates.ExChaos, health2).ConfigureAwait(continueOnCapturedContext: false);
				if (!health2.FailedRepeatedly)
					await FetchNinjaExchangeOverviewsAsync(league, flat, pathNames, rates.DivChaos, rates.ExChaos, health2, onlyIfMissing: true).ConfigureAwait(false);
				supplementalComplete = health2.FailedRequests == 0;
			}
		}
		else
		{
			rates = await FetchFromNinjaAsync(league, flat, pathNames, uniqueArtNames, divChaos, exChaos, health).ConfigureAwait(continueOnCapturedContext: false);
		}
		bool success = health.SuccessfulRequests > 0 && IsRate(rates.DivChaos) && IsRate(rates.ExChaos) && HasUsablePrices(flat, uniques);
		if (success)
		{
			flat[NormalizeKey("Chaos Orb")] = 1;
			flat[NormalizeKey("Divine Orb")] = rates.DivChaos;
			flat[NormalizeKey("Exalted Orb")] = rates.ExChaos;
		}
		return new ProviderResult(rates, success, success && health.FailedRequests == 0 && supplementalComplete);
	}

	private static bool HasUsablePrices(Dictionary<string, double> flat, Dictionary<string, List<UniquePriceListing>> uniques)
	{
		if (flat.Count <= 0)
		{
			return uniques.Values.Any((List<UniquePriceListing> list) => list.Count > 0);
		}
		return true;
	}

	private static async Task<RatePair> FetchFromScoutAsync(string leagueName, Dictionary<string, double> flat, Dictionary<string, List<UniquePriceListing>> uniques, Dictionary<string, string> pathNames, Dictionary<string, string> uniqueArtNames, double divChaos, double exChaos, ProviderFetchState health)
	{
		string league = Uri.EscapeDataString(leagueName);
		RatePair result = await UpdateScoutRatesAsync(leagueName, league, divChaos, exChaos, health).ConfigureAwait(continueOnCapturedContext: false);
		divChaos = result.DivChaos;
		exChaos = result.ExChaos;
		if (health.FailedRepeatedly)
		{
			return result;
		}
		string[] scoutCurrencyCategories = ScoutCurrencyCategories;
		foreach (string category in scoutCurrencyCategories)
		{
			await FetchScoutCurrencyCategoryAsync(league, category, flat, pathNames, health).ConfigureAwait(continueOnCapturedContext: false);
			if (health.FailedRepeatedly)
			{
				return new RatePair(divChaos, exChaos);
			}
		}
		scoutCurrencyCategories = ScoutUniqueCategories;
		foreach (string category2 in scoutCurrencyCategories)
		{
			await FetchScoutUniqueCategoryAsync(league, category2, uniques, pathNames, uniqueArtNames, health).ConfigureAwait(continueOnCapturedContext: false);
			if (health.FailedRepeatedly)
			{
				return new RatePair(divChaos, exChaos);
			}
		}
		return new RatePair(divChaos, exChaos);
	}

	private static async Task<RatePair> UpdateScoutRatesAsync(string leagueName, string leagueEscaped, double divChaos, double exChaos, ProviderFetchState health)
	{
		try
		{
			string text = await TryGetStringAsync("https://api.poe2scout.com/poe2/Leagues", health).ConfigureAwait(continueOnCapturedContext: false);
			if (text != null)
			{
				JToken jToken = ParseScoutResponse(text);
				JArray jArray = jToken as JArray;
				if (jArray == null && jToken is JObject jObject)
				{
					jArray = (jObject["value"] as JArray) ?? (jObject["Value"] as JArray);
				}
				if (jArray == null)
				{
					return new RatePair(divChaos, exChaos);
				}
				foreach (JToken item in jArray)
				{
					if (string.Equals(item["Value"]?.ToString(), leagueName, StringComparison.OrdinalIgnoreCase))
					{
						JToken? jToken2 = item["ChaosDivinePrice"];
						double valueOrDefault = ((jToken2 != null) ? jToken2.Value<double?>() : ((double?)null)).GetValueOrDefault();
						if (valueOrDefault > 0.0)
						{
							divChaos = valueOrDefault;
						}
						JToken? jToken3 = item["DivinePrice"];
						double valueOrDefault2 = ((jToken3 != null) ? jToken3.Value<double?>() : ((double?)null)).GetValueOrDefault();
						if (valueOrDefault2 > 0.0 && valueOrDefault > 0.0)
						{
							exChaos = valueOrDefault / valueOrDefault2;
						}
						break;
					}
				}
			}
		}
		catch
		{
		}
		if (health.FailedRepeatedly)
		{
			return new RatePair(divChaos, exChaos);
		}
		try
		{
			string text2 = await TryGetStringAsync("https://api.poe2scout.com/poe2/Leagues/" + leagueEscaped + "/Currencies/ByCategory?Category=currency&ReferenceCurrency=chaos&PerPage=250&Page=1", health).ConfigureAwait(continueOnCapturedContext: false);
			if (text2 == null)
			{
				return new RatePair(divChaos, exChaos);
			}
			if ((ParseScoutResponse(text2) as JObject)?["Items"] is JArray jArray2)
			{
				foreach (JToken item2 in jArray2)
				{
					string text3 = item2["Text"]?.ToString();
					JToken? jToken4 = item2["CurrentPrice"];
					double valueOrDefault3 = ((jToken4 != null) ? jToken4.Value<double?>() : ((double?)null)).GetValueOrDefault();
					if (!string.IsNullOrEmpty(text3) && !(valueOrDefault3 <= 0.0))
					{
						if (text3.Equals("Divine Orb", StringComparison.OrdinalIgnoreCase))
						{
							divChaos = valueOrDefault3;
						}
						if (text3.Equals("Exalted Orb", StringComparison.OrdinalIgnoreCase))
						{
							exChaos = valueOrDefault3;
						}
					}
				}
			}
		}
		catch
		{
		}
		return new RatePair(divChaos, exChaos);
	}

	private static JToken ParseScoutResponse(string json)
	{
		JToken jToken = JToken.Parse(json);
		if (jToken.Type == JTokenType.String)
		{
			string text = jToken.Value<string>();
			if (text != null)
			{
				jToken = JToken.Parse(text);
			}
		}
		return jToken;
	}

	private static async Task FetchScoutCurrencyCategoryAsync(string leagueEscaped, string category, Dictionary<string, double> flat, Dictionary<string, string> pathNames, ProviderFetchState health)
	{
		int page = 1;
		for (int num = 1; page <= num; page++)
		{
			try
			{
				string text = await TryGetStringAsync($"{"https://api.poe2scout.com/poe2"}/Leagues/{leagueEscaped}/Currencies/ByCategory?Category={category}&ReferenceCurrency=chaos&PerPage=250&Page={page}", health).ConfigureAwait(continueOnCapturedContext: false);
				if (text == null) break;
				if (!(ParseScoutResponse(text) is JObject jObject))
				{
					health.RecordFailure();
					break;
				}
				JToken? jToken = jObject["Pages"];
				num = ((jToken != null) ? jToken.Value<int?>() : ((int?)null)) ?? 1;
				if (!(jObject["Items"] is JArray source))
				{
					health.RecordFailure();
					break;
				}
				foreach (JObject item in source.OfType<JObject>())
				{
					JToken? jToken2 = item["CurrentPrice"];
					double valueOrDefault = ((jToken2 != null) ? jToken2.Value<double?>() : ((double?)null)).GetValueOrDefault();
					if (!(valueOrDefault <= 0.0))
					{
						string text2 = item["Text"]?.ToString();
						JObject jObject2 = item["ItemMetadata"] as JObject;
						AddFlatPrice(flat, text2, valueOrDefault);
						AddFlatPrice(flat, item["ApiId"]?.ToString(), valueOrDefault);
						AddFlatPrice(flat, jObject2?["name"]?.ToString(), valueOrDefault);
						AddFlatPrice(flat, jObject2?["base_type"]?.ToString(), valueOrDefault);
						IndexPathName(pathNames, item["ApiId"]?.ToString(), text2);
						IndexPathName(pathNames, ExtractIconBasename(item["IconUrl"]?.ToString()), text2);
					}
				}
			}
			catch
			{
				health.RecordFailure();
				break;
			}
		}
	}

	private static async Task FetchScoutUniqueCategoryAsync(string leagueEscaped, string category, Dictionary<string, List<UniquePriceListing>> uniques, Dictionary<string, string> pathNames, Dictionary<string, string> uniqueArtNames, ProviderFetchState health)
	{
		int page = 1;
		for (int num = 1; page <= num; page++)
		{
			try
			{
				string text = await TryGetStringAsync($"{"https://api.poe2scout.com/poe2"}/Leagues/{leagueEscaped}/Uniques/ByCategory?Category={category}&ReferenceCurrency=chaos&PerPage=250&Page={page}", health).ConfigureAwait(continueOnCapturedContext: false);
				if (text == null) break;
				if (!(ParseScoutResponse(text) is JObject jObject))
				{
					health.RecordFailure();
					break;
				}
				JToken? jToken = jObject["Pages"];
				num = ((jToken != null) ? jToken.Value<int?>() : ((int?)null)) ?? 1;
				if (!(jObject["Items"] is JArray source))
				{
					health.RecordFailure();
					break;
				}
				foreach (JObject item in source.OfType<JObject>())
				{
					JToken? jToken2 = item["CurrentPrice"];
					double valueOrDefault = ((jToken2 != null) ? jToken2.Value<double?>() : ((double?)null)).GetValueOrDefault();
					if (!(valueOrDefault <= 0.0))
					{
						JObject jObject2 = item["ItemMetadata"] as JObject;
						UniquePriceListing uniquePriceListing = new UniquePriceListing
						{
							Name = (item["Name"]?.ToString() ?? string.Empty),
							Text = (item["Text"]?.ToString() ?? string.Empty),
							BaseType = (item["Type"]?.ToString() ?? jObject2?["base_type"]?.ToString() ?? string.Empty),
							PriceChaos = valueOrDefault,
							ExplicitMods = CombineModLists(ReadScoutModList(jObject2?["implicit_mods"]), ReadScoutModList(jObject2?["explicit_mods"]))
						};
						AddUniqueListing(uniques, uniquePriceListing);
						IndexPathName(uniqueArtNames, ExtractIconBasename(item["IconUrl"]?.ToString()), uniquePriceListing.Name);
						IndexPathName(uniqueArtNames, uniquePriceListing.Name, uniquePriceListing.Name);
						IndexPathName(pathNames, ExtractIconBasename(item["IconUrl"]?.ToString()), uniquePriceListing.Name);
						IndexPathName(pathNames, uniquePriceListing.Name, uniquePriceListing.Name);
					}
				}
			}
			catch
			{
				health.RecordFailure();
				break;
			}
		}
	}

	private static string SourceName(int source)
	{
		if (source != 0)
		{
			return "poe2scout";
		}
		return "poe.ninja";
	}

	private static List<string> ReadScoutModList(JToken? token)
	{
		List<string> list = new List<string>();
		if (!(token is JArray jArray))
		{
			return list;
		}
		foreach (JToken item in jArray)
		{
			string text;
			if (item is JValue jValue)
			{
				if (jValue.Type != JTokenType.String)
				{
					goto IL_006f;
				}
				text = jValue.Value<string>();
			}
			else
			{
				if (!(item is JObject jObject))
				{
					goto IL_006f;
				}
				text = jObject["description"]?.ToString();
			}
			goto IL_0072;
			IL_0072:
			string text2 = text;
			if (!string.IsNullOrWhiteSpace(text2))
			{
				list.Add(text2.Trim());
			}
			continue;
			IL_006f:
			text = null;
			goto IL_0072;
		}
		return list;
	}

	private static List<string> CombineModLists(IReadOnlyList<string>? first, IReadOnlyList<string>? second)
	{
		List<string> list = new List<string>();
		if (first != null)
		{
			list.AddRange(first);
		}
		if (second != null)
		{
			list.AddRange(second);
		}
		return list;
	}

	private static void IndexPathName(Dictionary<string, string> pathNames, string? pathBasename, string? displayName, bool onlyIfMissing = false)
	{
		if (!string.IsNullOrWhiteSpace(pathBasename) && !string.IsNullOrWhiteSpace(displayName))
		{
			if (onlyIfMissing && pathNames.ContainsKey(NormalizeKey(pathBasename))) return;
			pathNames[NormalizeKey(pathBasename)] = CurrencyItemNames.TryGetValue(pathBasename, out string canonical)
				? canonical : displayName.Trim();
		}
	}

	private static string ExtractIconBasename(string? iconUrl)
	{
		if (string.IsNullOrWhiteSpace(iconUrl))
		{
			return string.Empty;
		}
		string text = iconUrl.Split('?')[0].Split('/').LastOrDefault();
		if (string.IsNullOrWhiteSpace(text))
		{
			return string.Empty;
		}
		int num = text.LastIndexOf('.');
		if (num <= 0)
		{
			return text;
		}
		return text.Substring(0, num);
	}

	private static void AddFlatPrice(Dictionary<string, double> flat, string? key, double price)
	{
		if (!string.IsNullOrWhiteSpace(key) && double.IsFinite(price) && price > 0)
		{
			string key2 = NormalizeKey(key);
			if (!flat.ContainsKey(key2) || flat[key2] < price)
			{
				flat[key2] = price;
			}
		}
	}

	private static void AddUniqueListing(Dictionary<string, List<UniquePriceListing>> uniques, UniquePriceListing listing)
	{
		if (!string.IsNullOrWhiteSpace(listing.Name))
		{
			add(listing.Name);
			add(listing.Text);
			if (!string.IsNullOrWhiteSpace(listing.BaseType))
			{
				add(listing.Name + " " + listing.BaseType);
			}
		}
		void add(string key)
		{
			if (!string.IsNullOrWhiteSpace(key))
			{
				string key2 = NormalizeKey(key);
				if (!uniques.TryGetValue(key2, out List<UniquePriceListing> value))
				{
					value = new List<UniquePriceListing>();
					uniques[key2] = value;
				}
				value.Add(listing);
			}
		}
	}

	private static async Task<RatePair> FetchFromNinjaAsync(string league, Dictionary<string, double> flat, Dictionary<string, string> pathNames, Dictionary<string, string> uniqueArtNames, double divChaos, double exChaos, ProviderFetchState health)
	{
		var rates = await FetchNinjaExchangeOverviewsAsync(league, flat, pathNames, divChaos, exChaos, health, onlyIfMissing: false).ConfigureAwait(false);
		if (health.FailedRepeatedly) return rates;
		return await FetchNinjaStashOverviewsAsync(league, flat, pathNames, uniqueArtNames, rates.DivChaos, rates.ExChaos, health).ConfigureAwait(false);
	}

	private static async Task<RatePair> FetchNinjaExchangeOverviewsAsync(string league, Dictionary<string, double> flat,
		Dictionary<string, string> pathNames, double divChaos, double exChaos, ProviderFetchState health, bool onlyIfMissing)
	{
		var leagueParam = Uri.EscapeDataString(league).Replace("%20", "+");
		var rates = new RatePair(divChaos, exChaos);
		foreach (var category in NinjaExchangeTypes)
		{
			var url = $"https://poe.ninja/poe2/api/economy/exchange/current/overview?league={leagueParam}&type={category}";
			rates = await FetchNinjaExchangeApi(url, flat, pathNames, rates.DivChaos, rates.ExChaos, health, onlyIfMissing).ConfigureAwait(false);
			if (health.FailedRepeatedly) break;
		}
		return rates;
	}

	private static async Task<RatePair> FetchNinjaStashOverviewsAsync(string league, Dictionary<string, double> flat, Dictionary<string, string> pathNames, Dictionary<string, string> uniqueArtNames, double divChaos, double exChaos, ProviderFetchState health)
	{
		string leagueParam = Uri.EscapeDataString(league).Replace("%20", "+");
		string[] ninjaStashTypes = NinjaStashTypes;
		foreach (string text in ninjaStashTypes)
		{
			exChaos = await FetchNinjaStashApi("https://poe.ninja/poe2/api/economy/stash/current/item/overview?league=" + leagueParam + "&type=" + text, text == "PrecursorTablets", flat, pathNames, uniqueArtNames, divChaos, exChaos, health).ConfigureAwait(continueOnCapturedContext: false);
			if (health.FailedRepeatedly)
			{
				break;
			}
		}
		return new RatePair(divChaos, exChaos);
	}

	private static async Task<RatePair> FetchNinjaExchangeApi(string url, Dictionary<string, double> flat, Dictionary<string, string> pathNames, double divChaos, double exChaos, ProviderFetchState health, bool onlyIfMissing)
	{
		try
		{
			string text = await TryGetStringAsync(url, health).ConfigureAwait(continueOnCapturedContext: false);
			if (text == null)
			{
				return new RatePair(divChaos, exChaos);
			}
			JObject jObject = JObject.Parse(text);
			string primaryCurrency = jObject["core"]?["primary"]?.ToString() ?? string.Empty;
			RatePair rates = IsRate(divChaos) && IsRate(exChaos)
				? new RatePair(divChaos, exChaos)
				: ReadNinjaRates(jObject["core"], new RatePair(divChaos, exChaos));
			divChaos = rates.DivChaos;
			exChaos = rates.ExChaos;
			if (!IsRate(rates.DivChaos) || !IsRate(rates.ExChaos) || string.IsNullOrEmpty(primaryCurrency) || jObject["lines"] is not JArray)
			{
				health.RecordFailure();
				return new RatePair(divChaos, exChaos);
			}
			Dictionary<string, string> dictionary = new Dictionary<string, string>();
			Dictionary<string, string> dictionary2 = new Dictionary<string, string>();
			if ((jObject["items"] ?? jObject["core"]?["items"]) is JArray jArray)
			{
				foreach (JToken item in jArray)
				{
					string text2 = item["id"]?.ToString();
					if (text2 != null)
					{
						string text3 = item["name"]?.ToString();
						if (text3 != null)
						{
							dictionary[text2] = text3;
						}
						string value = item["image"]?.ToString() ?? item["icon"]?.ToString();
						if (!string.IsNullOrEmpty(value))
						{
							dictionary2[text2] = value;
						}
					}
				}
			}
			if (jObject["lines"] is JArray jArray2)
			{
				foreach (JToken item2 in jArray2)
				{
					string text4 = item2["id"]?.ToString();
					if (text4 == null || !dictionary.TryGetValue(text4, out var value2))
					{
						continue;
					}
					JToken? jToken2 = item2["primaryValue"];
					double num2 = ((jToken2 != null) ? jToken2.Value<double>() : 0.0);
					if (!(num2 <= 0.0))
					{
						double num3 = PrimaryValueToChaos(num2, primaryCurrency, divChaos, exChaos);
						if (!onlyIfMissing || !flat.ContainsKey(NormalizeKey(value2)))
							AddFlatPrice(flat, value2, num3);
						if (dictionary2.TryGetValue(text4, out var value3))
						{
							IndexPathName(pathNames, ExtractIconBasename(value3), value2, onlyIfMissing);
						}
					}
				}
			}
		}
		catch
		{
			health.RecordFailure();
		}
		return new RatePair(divChaos, exChaos);
	}

	private static async Task<double> FetchNinjaStashApi(string url, bool isTablets, Dictionary<string, double> flat, Dictionary<string, string> pathNames, Dictionary<string, string> uniqueArtNames, double divChaos, double exChaos, ProviderFetchState health)
	{
		try
		{
			string text = await TryGetStringAsync(url, health).ConfigureAwait(continueOnCapturedContext: false);
			if (text == null)
			{
				return exChaos;
			}
			JObject jObject = JObject.Parse(text);
			string primaryCurrency = jObject["core"]?["primary"]?.ToString() ?? string.Empty;
			RatePair rates = IsRate(divChaos) && IsRate(exChaos)
				? new RatePair(divChaos, exChaos)
				: ReadNinjaRates(jObject["core"], new RatePair(divChaos, exChaos));
			if (!IsRate(rates.DivChaos) || !IsRate(rates.ExChaos) || string.IsNullOrEmpty(primaryCurrency) || jObject["lines"] is not JArray)
			{
				health.RecordFailure();
				return exChaos;
			}
			if (jObject["lines"] is JArray jArray)
			{
				var multiBase = jArray.OfType<JObject>().Where(row => !string.IsNullOrWhiteSpace((string?)row["name"]) &&
					!string.IsNullOrWhiteSpace((string?)row["baseType"]) && !IsRunicVariant((string)row["baseType"]))
					.GroupBy(row => (string)row["name"], StringComparer.OrdinalIgnoreCase)
					.Where(group => group.Select(row => (string)row["baseType"]).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any())
					.Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
				foreach (JToken item in jArray)
				{
					string text2 = item["name"]?.ToString();
					string baseType = item["baseType"]?.ToString() ?? string.Empty;
					JToken? jToken2 = item["primaryValue"];
					double num2 = ((jToken2 != null) ? jToken2.Value<double>() : 0.0);
					if (!string.IsNullOrEmpty(text2) && !(num2 <= 0.0))
					{
						double price = PrimaryValueToChaos(num2, primaryCurrency, rates.DivChaos, rates.ExChaos);
						string iconUrl = item["icon"]?.ToString() ?? item["image"]?.ToString();
						if (isTablets)
						{
							string tabletName = TabletPricePolicy.IsBaseName(baseType) ? baseType : text2;
							IndexPathName(pathNames, ExtractIconBasename(iconUrl), tabletName);
							string? tabletKey = TabletPricePolicy.Key(tabletName, item["variant"]?.ToString());
							if (tabletKey != null && TabletPricePolicy.IsReliable(item) && double.IsFinite(price) && price > 0)
								flat[tabletKey] = price;
							continue;
						}
						string key = BuildStashCacheKey(text2, baseType, multiBase.Contains(text2));
						AddFlatPrice(flat, key, price);
						var artName = IsRunicVariant(baseType) ? text2 : key;
						IndexPathName(uniqueArtNames, ExtractIconBasename(iconUrl), artName);
						IndexPathName(pathNames, ExtractIconBasename(iconUrl), artName);
					}
				}
			}
		}
		catch
		{
			health.RecordFailure();
		}
		return exChaos;
	}

	internal static bool IsRate(double value) => double.IsFinite(value) && value > 0 && value < 1_000_000;

	private static RatePair ReadNinjaRates(JToken? core, RatePair previous)
	{
		string? primary = core?["primary"]?.Value<string>();
		JToken? rates = core?["rates"];
		double Units(string currency) => primary == currency ? 1 : rates?[currency]?.Value<double>() ?? 0;

		double chaos = Units("chaos");
		double divine = Units("divine");
		double exalted = Units("exalted");
		return new RatePair(
			IsRate(chaos / divine) ? chaos / divine : previous.DivChaos,
			IsRate(chaos / exalted) ? chaos / exalted : previous.ExChaos);
	}

	private static double PrimaryValueToChaos(double value, string primaryCurrency, double divChaos, double exChaos)
	{
		return primaryCurrency switch
		{
			"divine" when IsRate(divChaos) => value * divChaos,
			"exalted" when IsRate(exChaos) => value * exChaos,
			"chaos" => value,
			_ => 0
		};
	}

	private static bool IsRunicVariant(string baseType) =>
		baseType.Contains("Runeforged", StringComparison.OrdinalIgnoreCase) ||
		baseType.Contains("Runemastered", StringComparison.OrdinalIgnoreCase);

	private static string BuildStashCacheKey(string name, string baseType, bool isMultiBase = false)
	{
		if (baseType.Contains("Runeforged", StringComparison.OrdinalIgnoreCase))
			return $"{name} Runeforged";

		if (baseType.Contains("Runemastered", StringComparison.OrdinalIgnoreCase))
			return $"{name} Runemastered";

		if (isMultiBase && !string.IsNullOrWhiteSpace(baseType))
			return $"{name} {baseType.Trim()}";

		return name;
	}

	private static string NormalizeKey(string key)
	{
		if (string.IsNullOrWhiteSpace(key))
		{
			return string.Empty;
		}
		return Regex.Replace(key.Trim().ToLowerInvariant(), "[^a-z0-9]+", "");
	}

	private static bool TryLoadCacheFromDisk()
	{
		if (string.IsNullOrEmpty(cacheFilePath) || !File.Exists(cacheFilePath))
		{
			return false;
		}
		try
		{
			PriceCacheSnapshot? priceCacheSnapshot = JsonConvert.DeserializeObject<PriceCacheSnapshot>(File.ReadAllText(cacheFilePath));
			if (priceCacheSnapshot == null || priceCacheSnapshot.CacheVersion != CacheSchemaVersion
				|| priceCacheSnapshot.FlatPricesChaos == null || !IsRate(priceCacheSnapshot.ChaosPerDivine)
				|| !IsRate(priceCacheSnapshot.ChaosPerExalted))
			{
				return false;
			}
			if (priceCacheSnapshot.PriceSource != configuredSource)
			{
				return false;
			}
			if (!string.Equals(priceCacheSnapshot.League, configuredLeague, StringComparison.OrdinalIgnoreCase))
			{
				return false;
			}
			lock (Gate)
			{
				flatPricesChaos = new Dictionary<string, double>(priceCacheSnapshot.FlatPricesChaos, StringComparer.OrdinalIgnoreCase);
				uniqueListingsByName = ((priceCacheSnapshot.UniqueListings != null) ? new Dictionary<string, List<UniquePriceListing>>(priceCacheSnapshot.UniqueListings, StringComparer.OrdinalIgnoreCase) : new Dictionary<string, List<UniquePriceListing>>(StringComparer.OrdinalIgnoreCase));
				uniqueArtBasenameToItemName = new(priceCacheSnapshot.UniqueArtBasenameToItemName ?? new(), StringComparer.OrdinalIgnoreCase);
				pathBasenameToItemName = ((priceCacheSnapshot.PathBasenameToItemName != null) ? new Dictionary<string, string>(priceCacheSnapshot.PathBasenameToItemName, StringComparer.OrdinalIgnoreCase) : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
				chaosPerDivine = ((priceCacheSnapshot.ChaosPerDivine > 0.0) ? priceCacheSnapshot.ChaosPerDivine : chaosPerDivine);
				chaosPerExalted = ((priceCacheSnapshot.ChaosPerExalted > 0.0) ? priceCacheSnapshot.ChaosPerExalted : chaosPerExalted);
				if (chaosPerExalted > 0.0)
				{
					DivineToExaltedRate = chaosPerDivine / chaosPerExalted;
				}
				lastFetchTime = priceCacheSnapshot.LastFetchUtc;
				lastCompleteFetchTime = priceCacheSnapshot.LastCompleteFetchUtc ?? priceCacheSnapshot.LastFetchUtc;
				publishedSource = activeSource = priceCacheSnapshot.ActiveSource ?? priceCacheSnapshot.PriceSource;
				IsPartialSnapshot = priceCacheSnapshot.IsPartialSnapshot;
				LoadedItemCount = flatPricesChaos.Count + uniqueListingsByName.Values.Sum((List<UniquePriceListing> v) => v.Count);
			}
			return true;
		}
		catch
		{
			return false;
		}
	}

	private static void SaveCacheToDisk(int source, string league)
	{
		if (string.IsNullOrEmpty(cacheFilePath))
		{
			return;
		}
		try
		{
			PriceCacheSnapshot value;
			lock (Gate)
			{
				if (source != configuredSource || !string.Equals(league, configuredLeague, StringComparison.OrdinalIgnoreCase))
				{
					return;
				}
				value = new PriceCacheSnapshot
				{
					CacheVersion = CacheSchemaVersion,
					PriceSource = source,
					ActiveSource = publishedSource,
					League = league,
					LastFetchUtc = lastFetchTime,
					LastCompleteFetchUtc = lastCompleteFetchTime,
					IsPartialSnapshot = IsPartialSnapshot,
					ChaosPerDivine = chaosPerDivine,
					ChaosPerExalted = chaosPerExalted,
					FlatPricesChaos = new Dictionary<string, double>(flatPricesChaos, StringComparer.OrdinalIgnoreCase),
					UniqueListings = new Dictionary<string, List<UniquePriceListing>>(uniqueListingsByName, StringComparer.OrdinalIgnoreCase),
					UniqueArtBasenameToItemName = new(uniqueArtBasenameToItemName, StringComparer.OrdinalIgnoreCase),
					PathBasenameToItemName = new Dictionary<string, string>(pathBasenameToItemName, StringComparer.OrdinalIgnoreCase)
				};
			}
			string temporaryPath = cacheFilePath + ".tmp";
			File.WriteAllText(temporaryPath, JsonConvert.SerializeObject(value, Formatting.Indented));
			File.Move(temporaryPath, cacheFilePath, overwrite: true);
		}
		catch
		{
		}
	}
}
