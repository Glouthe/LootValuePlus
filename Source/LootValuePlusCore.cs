using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text.RegularExpressions;
using GameHelper;
using GameHelper.Plugin;
using GameHelper.RemoteEnums;
using GameHelper.RemoteObjects.Components;
using GameHelper.RemoteObjects.States.InGameStateObjects;
using GameHelper.RemoteObjects.UiElement;
using GameOffsets.Objects.UiElement;
using ImGuiNET;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace LootValuePlus;

public sealed partial class LootValuePlusCore : PCore<LootValuePlusSettings>
{
	private readonly struct LootLabel(uint entityId, Render render, string text, uint color, bool highlight)
	{
		public uint EntityId { get; } = entityId;

		public Render Render { get; } = render;

		public string Text { get; } = text;

		public uint Color { get; } = color;

		public bool Highlight { get; } = highlight;
	}

	private readonly struct SlotInfo(nint itemAddress, Vector2 position, Vector2 size, string valueText, ScrollBinding scroll,
		nint elementAddress = 0, int itemAddressOffset = 0, nint rectAddress = 0)
	{
		public nint ItemAddress { get; } = itemAddress;

		public Vector2 Position { get; } = position;

		public Vector2 Size { get; } = size;

		public string ValueText { get; } = valueText;

		public ScrollBinding Scroll { get; } = scroll;
		public nint ElementAddress { get; } = elementAddress;
		public int ItemAddressOffset { get; } = itemAddressOffset;
		public nint RectAddress { get; } = rectAddress;
	}

	private readonly struct ExchangePriceLabel(Vector2 position, string text, uint color, bool highlight)
	{
		public Vector2 Position { get; } = position;

		public string Text { get; } = text;

		public uint Color { get; } = color;

		public bool Highlight { get; } = highlight;
	}

	private readonly struct SlotElementCandidate(nint elementAddress, nint parentAddress, ScrollBinding scroll, int itemAddressOffset)
	{
		public nint ElementAddress { get; } = elementAddress;

		public nint ParentAddress { get; } = parentAddress;

		public ScrollBinding Scroll { get; } = scroll;
		public int ItemAddressOffset { get; } = itemAddressOffset;
	}

	private readonly struct ScrollBinding(nint holderAddress, nint thumbAddress, float contentHeight, float scanOffsetY, float clipTop, float clipBottom)
	{
		public bool IsActive
		{
			get
			{
				if (HolderAddress != IntPtr.Zero)
				{
					return ThumbAddress != IntPtr.Zero;
				}
				return false;
			}
		}

		public nint HolderAddress { get; } = holderAddress;

		public nint ThumbAddress { get; } = thumbAddress;

		public float ContentHeight { get; } = contentHeight;

		public float ScanOffsetY { get; } = scanOffsetY;

		public float ClipTop { get; } = clipTop;

		public float ClipBottom { get; } = clipBottom;
	}

	private readonly struct ScrollFrameState
	{
		public static ScrollFrameState None { get; } = new ScrollFrameState(IntPtr.Zero, 0f, float.NegativeInfinity, float.PositiveInfinity);

		public nint HolderAddress { get; }

		public float OffsetDeltaY { get; }

		public float ClipTop { get; }

		public float ClipBottom { get; }

		public ScrollFrameState(nint holderAddress, float offsetDeltaY, float clipTop, float clipBottom)
		{
			HolderAddress = holderAddress;
			OffsetDeltaY = offsetDeltaY;
			ClipTop = clipTop;
			ClipBottom = clipBottom;
		}
	}

	private sealed class SlotScanReport
	{
		public const int MaxSamples = 8;

		private readonly HashSet<nint> sampledPointers = new HashSet<nint>();

		public nint PanelAddress { get; }
		public int ItemAddressOffset { get; }

		public int VisitedElements { get; set; }

		public int NonZeroPointers { get; set; }

		public int UniquePointers { get; set; }

		public int ScrollContainers { get; set; }

		public float ScrollOffsetY { get; set; }

		public int ValidItems { get; set; }
		public int UniqueOffers { get; set; }

		public int PricedCandidates { get; set; }

		public int VisibleSlots { get; set; }

		public int RejectedCandidates { get; private set; }

		public List<string> RejectedSamples { get; } = new List<string>();
		public List<string> UnpricedSamples { get; } = new List<string>();
		public int FallbackPointers { get; set; }

		public SlotScanReport(nint panelAddress, int itemAddressOffset = UiElementItemAddressOffset)
		{
			PanelAddress = panelAddress;
			ItemAddressOffset = itemAddressOffset;
		}

		public void AddRejected(nint elementAddress, nint itemAddress, string reason)
		{
			RejectedCandidates++;
			if (RejectedSamples.Count < 8 && sampledPointers.Add(itemAddress))
			{
				RejectedSamples.Add($"ui=0x{((IntPtr)elementAddress).ToInt64():X}  candidate=0x{((IntPtr)itemAddress).ToInt64():X}  {reason}");
			}
		}
	}

	private readonly struct TagChip(nint elementAddress, string text, uint color, bool highlight)
	{
		public nint ElementAddress { get; } = elementAddress;

		public string Text { get; } = text;

		public uint Color { get; } = color;

		public bool Highlight { get; } = highlight;
	}

	private readonly struct Tracked(Vector2 pos, Vector2 vel)
	{
		public Vector2 Pos { get; } = pos;

		public Vector2 Vel { get; } = vel;
	}

	private const string ItemPathPrefix = "Metadata/Items";

	private const string PreviousDefaultLeague = "Forbidden Rites";

	private const int CurrentLeagueMigrationVersion = 2;

	private const int UiElementItemAddressOffset = 0x4E0;

	private static readonly int[] CurrencyExchangeRootPath = new int[3] { 114, 20, 6 };

	private static readonly int[] RitualRewardGridPath = [80, 13]; // GameHelper v3.0.8 / PoE2 1.0.0c
	private static readonly int[] LegacyRitualRewardGridPath = [76, 13];

	private readonly List<LootLabel> cachedLabels = new List<LootLabel>();

	private readonly Dictionary<uint, Tracked> trackWorld = new Dictionary<uint, Tracked>();

	private DateTime nextRecomputeUtc = DateTime.MinValue;

	private readonly List<string> diagSamples = new List<string>();

	private string diagSummary = string.Empty;

	private DateTime nextDiagUtc = DateTime.MinValue;

	private readonly List<TagChip> cachedTagChips = new List<TagChip>();

	private readonly Dictionary<nint, Tracked> trackTag = new Dictionary<nint, Tracked>();

	private DateTime nextTagScanUtc = DateTime.MinValue;

	private object? handleObj;
	private static readonly PropertyInfo? GameProcessHandleProperty = typeof(GameProcess).GetProperty("Handle", BindingFlags.Instance | BindingFlags.NonPublic);

	private object? uiParentsObj;

	private MethodInfo? readUiOffsetMethod;

	private MethodInfo? readStdVectorMethod;

	private MethodInfo? readIntPtrMethod;

	private readonly Dictionary<string, List<int>> groundDropsByName = new(StringComparer.OrdinalIgnoreCase);

	private SlotScanReport leftSlotReport = new SlotScanReport(IntPtr.Zero);

	private SlotScanReport rightSlotReport = new SlotScanReport(IntPtr.Zero);

	private SlotScanReport ritualSlotReport = new SlotScanReport(IntPtr.Zero);

	private List<SlotInfo> cachedLeftSlots = new List<SlotInfo>();

	private List<SlotInfo> cachedRightSlots = new List<SlotInfo>();

	private List<SlotInfo> cachedRitualSlots = new List<SlotInfo>();

	private nint cachedLeftPanelAddress;

	private nint cachedRightPanelAddress;

	private nint cachedRitualGridAddress;

	private DateTime nextSlotScanUtc = DateTime.MinValue;

	private readonly List<ExchangePriceLabel> cachedExchangeLabels = new List<ExchangePriceLabel>();

	private DateTime nextExchangeScanUtc = DateTime.MinValue;

	public override IReadOnlyCollection<string> ConflictsWith => new string[] { "RitualHelper", "LootValue", "LootValueTest" };

	public override int ConflictPriority => 110;

	private string SettingPathname => Path.Join(DllDirectory, "config", "settings.txt");

	public override void OnEnable(bool isGameOpened)
	{
		MigrateLootValueTestFiles();
		bool flag = true;
		bool flag2 = false;
		if (File.Exists(SettingPathname))
		{
			try
			{
				string text = File.ReadAllText(SettingPathname);
				flag = JObject.Parse(text)["ShowStashOverlay"] == null;
				Settings = JsonConvert.DeserializeObject<LootValuePlusSettings>(text) ?? new LootValuePlusSettings();
			}
			catch (Exception ex)
			{
				Console.WriteLine("[LootValuePlus] Failed to load settings: " + ex.Message);
				Settings = new LootValuePlusSettings();
			}
		}
		flag2 |= TryMigrateLeagueDefault();
		flag2 |= Settings.MigrateValueSummaryDefaults();
		if (flag2 | (flag && TryMigrateStashValueSettings()))
		{
			SaveSettings();
		}
		PoeNinjaPriceFetcher.Configure(Settings.PriceSource, Settings.League ?? string.Empty, Settings.RefreshIntervalMin);
		PoeNinjaPriceFetcher.Initialize(DllDirectory);
	}

	private void MigrateLootValueTestFiles()
	{
		try
		{
			string parent = Path.GetDirectoryName(Path.GetFullPath(DllDirectory));
			if (string.IsNullOrEmpty(parent)) return;
			string oldRoot = Path.Combine(parent, "LootValueTest");
			foreach (string relative in new[] { Path.Combine("config", "settings.txt"), "price_cache.json" })
			{
				string source = Path.Combine(oldRoot, relative), destination = Path.Combine(DllDirectory, relative);
				if (!File.Exists(source) || File.Exists(destination)) continue;
				Directory.CreateDirectory(Path.GetDirectoryName(destination));
				File.Copy(source, destination);
			}
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			Console.WriteLine("[LootValuePlus] Settings migration: " + ex.Message);
		}
	}

	private bool TryMigrateLeagueDefault()
	{
		if (Settings.LeagueMigrationVersion >= 2)
		{
			return false;
		}
		if (string.Equals(Settings.League, "Forbidden Rites", StringComparison.OrdinalIgnoreCase) || (!Settings.LeagueMigrationVersion.HasValue && string.Equals(Settings.League, "Runes of Aldur", StringComparison.OrdinalIgnoreCase)))
		{
			Settings.League = "Conquerors of Wraeclast";
		}
		Settings.LeagueMigrationVersion = 2;
		return true;
	}

	private bool TryMigrateStashValueSettings()
	{
		string text = Directory.GetParent(DllDirectory)?.FullName;
		if (text == null)
		{
			return false;
		}
		string[] array = new string[2] { "StashValueByZx0", "StashValue" };
		foreach (string text2 in array)
		{
			string path = Path.Join(text, text2, "config", "settings.txt");
			if (File.Exists(path))
			{
				try
				{
					JObject jObject = JObject.Parse(File.ReadAllText(path));
					Settings.ShowStashOverlay = jObject.Value<bool?>("ShowOverlay") ?? Settings.ShowStashOverlay;
					Settings.ShowInventoryOverlay = jObject.Value<bool?>("ShowInventoryOverlay") ?? Settings.ShowInventoryOverlay;
					Settings.HideSlotPricesOnHover = jObject.Value<bool?>("HidePriceOnHover") ?? Settings.HideSlotPricesOnHover;
					Settings.ShowSlotDebugInfo = jObject.Value<bool?>("ShowDebugInfo") ?? Settings.ShowSlotDebugInfo;
					Settings.SlotFontScale = jObject.Value<float?>("PriceFontScale") ?? Settings.SlotFontScale;
					Settings.SlotOffsetX = jObject.Value<float?>("PriceOffsetX") ?? Settings.SlotOffsetX;
					Settings.SlotOffsetY = jObject.Value<float?>("PriceOffsetY") ?? Settings.SlotOffsetY;
					return true;
				}
				catch (Exception ex)
				{
					Console.WriteLine("[LootValuePlus] Failed to migrate " + text2 + " settings: " + ex.Message);
				}
			}
		}
		return false;
	}

	public override void OnDisable()
	{
		ClearValueSummaries();
		cachedLabels.Clear();
		cachedTagChips.Clear();
		trackWorld.Clear();
		trackTag.Clear();
		nextRecomputeUtc = DateTime.MinValue;
		nextTagScanUtc = DateTime.MinValue;
		handleObj = null;
		uiParentsObj = null;
		readUiOffsetMethod = null;
		readStdVectorMethod = null;
		readIntPtrMethod = null;
		groundDropsByName.Clear();
		ClearSeerOffers();
		cachedShopSlots.Clear();
		cachedShopGridAddress = 0;
		cachedWarSpoilsSlots?.Clear();
		cachedWarSpoilsContainerAddress = 0;
		cachedLeftSlots.Clear();
		cachedRightSlots.Clear();
		cachedLeftPanelAddress = IntPtr.Zero;
		cachedRightPanelAddress = IntPtr.Zero;
		ClearSeerOffers();
		ClearRitualRewards();
		nextSlotScanUtc = DateTime.MinValue;
		cachedExchangeLabels.Clear();
		nextExchangeScanUtc = DateTime.MinValue;
		ClearRuneshapePrices();
	}

	public override void SaveSettings()
	{
		try
		{
			Directory.CreateDirectory(Path.GetDirectoryName(SettingPathname) ?? string.Empty);
			File.WriteAllText(SettingPathname, JsonConvert.SerializeObject(Settings, Formatting.Indented));
		}
		catch (Exception ex)
		{
			Console.WriteLine("[LootValuePlus] Failed to save settings: " + ex.Message);
		}
	}

	public override void DrawSettings()
	{
		DrawValueSummarySettings();
		ImGui.Checkbox(PluginText.Label("settings.show_overlay", "Show value over ground items", "LootValuePlusShowOverlay"), ref Settings.ShowOverlay);
		ImGui.Checkbox(PluginText.Label("settings.anchor_to_loot_tags", "Anchor to loot labels (no overlap when items pile up)", "LootValuePlusAnchorToLootTags"), ref Settings.AnchorToLootTags);
		ImGui.Checkbox(PluginText.Label("settings.show_stash_overlay", "Show value over stash items", "LootValuePlusShowStashOverlay"), ref Settings.ShowStashOverlay);
		ImGui.Checkbox(PluginText.Label("settings.compact_values", "Abbreviate thousands (1k)", "LootValuePlusCompactValues"), ref Settings.CompactValues);
		ImGui.Checkbox(PluginText.Label("settings.show_shop_overlay", "Show value over shop items", "LootValuePlusShowShopOverlay"), ref Settings.ShowShopOverlay);
		ImGui.Checkbox(PluginText.Label("settings.show_war_spoils_overlay", "Show value over War Spoils rewards", "LootValuePlusShowWarSpoilsOverlay"), ref Settings.ShowWarSpoilsOverlay);
		ImGui.Checkbox(PluginText.Label("settings.show_seer_overlay", "Show value over Nameless Seer gifts", "LootValuePlusShowSeerOverlay"), ref Settings.ShowSeerOverlay);
		ImGui.Checkbox(PluginText.Label("settings.show_inventory_overlay", "Show value over inventory items", "LootValuePlusShowInventoryOverlay"), ref Settings.ShowInventoryOverlay);
		ImGui.Checkbox(PluginText.Label("settings.show_ritual_overlay", "Show value over Ritual rewards", "LootValuePlusShowRitualOverlay"), ref Settings.ShowRitualOverlay);
		ImGui.Checkbox(PluginText.Label("settings.show_runeshape_overlay", "Show values in Runeshape Combinations and Runeshape Tome", "LootValuePlusShowRuneshapeOverlay"), ref Settings.ShowRuneshapeOverlay);
		ImGui.Checkbox(PluginText.Label("settings.show_currency_exchange_overlay", "Show owned-stack values in Currency Exchange", "LootValuePlusShowCurrencyExchangeOverlay"), ref Settings.ShowCurrencyExchangeOverlay);
		ImGui.Checkbox(PluginText.Label("settings.hide_when_game_unfocused", "Hide values when game is not focused", "LootValuePlusHideWhenGameUnfocused"), ref Settings.HideWhenGameInBackground);
		ImGui.Checkbox(PluginText.Label("settings.hide_slot_prices_on_hover", "Hide item-panel values while hovering an item", "LootValuePlusHideSlotPricesOnHover"), ref Settings.HideSlotPricesOnHover);
		ImGui.Checkbox(PluginText.Label("settings.reveal_unidentified_uniques", "Reveal unidentified uniques (by art)", "LootValuePlusRevealUnidentifiedUniques"), ref Settings.RevealUnidentifiedUniques);
		ImGui.Checkbox(PluginText.Label("settings.diagnostics_window", "Diagnostics window", "LootValuePlusDiagnosticsWindow"), ref Settings.DiagnosticsMode);
		ImGui.Checkbox(PluginText.Label("settings.slot_diagnostics", "Item-panel slot diagnostics", "LootValuePlusSlotDiagnostics"), ref Settings.ShowSlotDebugInfo);
		ImGui.Separator();
		ImGui.Text(PluginText.T("section.display", "Display"));
		if (ImGui.RadioButton(PluginText.Label("currency.chaos", "Chaos", "LootValuePlusCurrencyChaos"), Settings.DisplayCurrency == 2))
		{
			Settings.DisplayCurrency = 2;
		}
		ImGui.SameLine();
		if (ImGui.RadioButton(PluginText.Label("currency.exalted", "Exalted", "LootValuePlusCurrencyExalted"), Settings.DisplayCurrency == 1))
		{
			Settings.DisplayCurrency = 1;
		}
		ImGui.SameLine();
		if (ImGui.RadioButton(PluginText.Label("currency.divine", "Divine", "LootValuePlusCurrencyDivine"), Settings.DisplayCurrency == 0))
		{
			Settings.DisplayCurrency = 0;
		}
		ImGui.SliderFloat(PluginText.Label("settings.min_value_to_show", "Min value to show (ex)", "LootValuePlusMinValueToShow"), ref Settings.MinValueEx, 0f, 50f, "%.2f");
		ImGui.SliderFloat(PluginText.Label("settings.highlight_from", "Highlight from (ex)", "LootValuePlusHighlightFrom"), ref Settings.HighlightMinEx, 0f, 200f, "%.1f");
		ImGui.SliderFloat(PluginText.Label("settings.font_size", "Font size", "LootValuePlusFontSize"), ref Settings.FontSize, 8f, 48f, "%.0f");
		ImGui.SliderFloat(PluginText.Label("settings.highlight_font_size", "Highlight font size", "LootValuePlusHighlightFontSize"), ref Settings.HighlightFontSize, 8f, 64f, "%.0f");
		ImGui.Checkbox(PluginText.Label("settings.highlight_bold", "Highlight bold", "LootValuePlusHighlightBold"), ref Settings.HighlightBold);
		ImGui.SliderFloat(PluginText.Label("settings.vertical_offset", "Vertical offset", "LootValuePlusVerticalOffset"), ref Settings.OffsetY, -50f, 50f);
		ImGui.SliderFloat(PluginText.Label("settings.slot_font_scale", "Stash/inventory font scale", "LootValuePlusSlotFontScale"), ref Settings.SlotFontScale, 0.5f, 2f, "%.2f");
		ImGui.SliderFloat(PluginText.Label("settings.slot_horizontal_offset", "Stash/inventory horizontal offset", "LootValuePlusSlotOffsetX"), ref Settings.SlotOffsetX, -50f, 50f);
		ImGui.SliderFloat(PluginText.Label("settings.slot_vertical_offset", "Stash/inventory vertical offset", "LootValuePlusSlotOffsetY"), ref Settings.SlotOffsetY, -50f, 50f);
		ImGui.Checkbox(PluginText.Label("settings.smooth_label_motion", "Smooth label motion (velocity tracking)", "LootValuePlusSmoothLabelMotion"), ref Settings.InterpolatePosition);
		if (Settings.InterpolatePosition)
		{
			ImGui.SliderInt(PluginText.Label("settings.jitter_filter", "Jitter filter (lower=stronger, no lag)", "LootValuePlusJitterFilter"), ref Settings.InterpolationRate, 1, 1000);
		}
		ImGui.SliderInt(PluginText.Label("settings.rescan_interval", "Rescan interval (ms)", "LootValuePlusRescanInterval"), ref Settings.RescanIntervalMs, 16, 1000);
		ImGui.TextDisabled(PluginText.T("settings.rescan_interval.tooltip", "Positions redraw every frame; rescan only re-detects items/prices."));
		ImGui.SliderInt(PluginText.Label("settings.slot_rescan_interval", "Stash/inventory rescan interval (ms)", "LootValuePlusSlotRescanInterval"), ref Settings.SlotRescanIntervalMs, 100, 2000);
		ImGui.TextDisabled(PluginText.T("settings.slot_rescan_interval.tooltip", "Cached slot values draw every frame; panel traversal and pricing run at this interval."));
		ImGui.ColorEdit4(PluginText.Label("settings.text_color", "Text color", "LootValuePlusTextColor"), ref Settings.TextColor);
		ImGui.ColorEdit4(PluginText.Label("settings.highlight_color", "Highlight color", "LootValuePlusHighlightColor"), ref Settings.HighlightColor);
		ImGui.Separator();
		ImGui.Text(PluginText.T("section.price_source", "Price source"));
		if (ImGui.RadioButton("poe2scout", Settings.PriceSource == 1))
		{
			Settings.PriceSource = 1;
		}
		ImGui.SameLine();
		if (ImGui.RadioButton("poe.ninja", Settings.PriceSource == 0))
		{
			Settings.PriceSource = 0;
		}
		if (PoeNinjaPriceFetcher.IsUsingFallback)
		{
			ImGui.TextColored(new Vector4(0.9f, 0.7f, 0.2f, 1f), PluginText.F("status.automatic_fallback", "Automatic fallback active: {0}", PoeNinjaPriceFetcher.ActiveSourceName));
		}
		ImGui.InputText(PluginText.Label("settings.league", "League", "LootValuePlusLeague"), ref Settings.League, 64u);
		ImGui.SliderInt(PluginText.Label("settings.refresh_interval", "Refresh interval (min)", "LootValuePlusRefreshInterval"), ref Settings.RefreshIntervalMin, 1, 120);
		if (ImGui.Button(PluginText.Label("button.refresh_prices_now", "Refresh prices now", "LootValuePlusRefreshPricesNow")))
		{
			PoeNinjaPriceFetcher.Configure(Settings.PriceSource, Settings.League ?? string.Empty, Settings.RefreshIntervalMin);
			PoeNinjaPriceFetcher.ForceRefresh(DllDirectory, ignoreCooldown: true);
		}
		ImGui.SameLine();
		if (PoeNinjaPriceFetcher.IsFetching)
		{
			string fmt = (PoeNinjaPriceFetcher.IsFailingOver ? PluginText.F("status.switching_provider", "Switching to {0}...", PoeNinjaPriceFetcher.ActiveSourceName) : PluginText.F("status.loading_provider", "Loading from {0}...", PoeNinjaPriceFetcher.ActiveSourceName));
			ImGui.TextColored(new Vector4(0.7f, 0.7f, 0.2f, 1f), fmt);
		}
		else if (PoeNinjaPriceFetcher.LastFetchUtc > DateTime.MinValue)
		{
			int num = Math.Max(0, (int)(DateTime.UtcNow - PoeNinjaPriceFetcher.LastFetchUtc).TotalMinutes);
			ImGui.TextColored(new Vector4(0.5f, 0.8f, 0.5f, 1f), PluginText.F("status.loaded_items", "{0} items | {1} min ago", PoeNinjaPriceFetcher.LoadedItemCount, num));
		}
		else
		{
			ImGui.TextUnformatted(PluginText.T("status.prices_unavailable", "No market data for the selected league yet."));
		}
		if (PoeNinjaPriceFetcher.IsPartialSnapshot)
			ImGui.TextColored(new Vector4(1f, .75f, .35f, 1f), "Partial market refresh. Recent known prices may be retained.");
	}

	public override void DrawUI()
	{
		bool inGame = Core.States.GameCurrentState == GameStateTypes.InGameState;
		if (!inGame || !Core.Process.Foreground)
		{
			stashHotkey.Suspend();
			backpackHotkey.Suspend();
		}
		if (!inGame) return;
		PoeNinjaPriceFetcher.Configure(Settings.PriceSource, Settings.League ?? string.Empty, Settings.RefreshIntervalMin);
		PoeNinjaPriceFetcher.RefreshIfNeeded();
		if (Settings.DiagnosticsMode)
		{
			RunDiagnostics();
			DrawDiagnosticsWindow();
		}
		if (Settings.HideWhenGameInBackground && !Core.Process.Foreground)
		{
			return;
		}
		DateTime utcNow = DateTime.UtcNow;
		if (Settings.ShowOverlay && Settings.AnchorToLootTags)
		{
			if (EnsureReflection())
			{
				if (utcNow >= nextTagScanUtc)
				{
					nextTagScanUtc = utcNow.AddMilliseconds(Math.Max(16, Settings.RescanIntervalMs));
					ScanLootTags();
				}
				DrawTagChips();
			}
		}
		else if (Settings.ShowOverlay)
		{
			if (utcNow >= nextRecomputeUtc)
			{
				nextRecomputeUtc = utcNow.AddMilliseconds(Math.Max(16, Settings.RescanIntervalMs));
				RecomputeLabels();
			}
			DrawLabels();
		}
		if (Settings.ShowStashOverlay || Settings.ShowShopOverlay || Settings.ShowWarSpoilsOverlay || Settings.ShowSeerOverlay || Settings.ShowInventoryOverlay || Settings.ShowRitualOverlay || Settings.ShowSlotDebugInfo)
		{
			DrawItemSlotValues();
		}
		DrawValueSummaries();
		if (Settings.ShowCurrencyExchangeOverlay)
		{
			DrawCurrencyExchangeValues();
		}
		if (Settings.ShowRuneshapeOverlay)
		{
			DrawRuneshapePrices();
		}
		else if (runeshapePanel != 0)
		{
			ClearRuneshapePrices();
		}
	}

	private void RecomputeLabels()
	{
		cachedLabels.Clear();
		foreach (Entity value in Core.States.InGameStateObject.CurrentAreaInstance.AwakeEntities.Values)
		{
			if (value.TryGetComponent<WorldItem>(out WorldItem component) && component.ItemEntityAddress != IntPtr.Zero && value.TryGetComponent<Render>(out Render component2))
			{
				Item item = ReadFreshItem(component.ItemEntityAddress);
				if (item != null && TryPriceItem(item, out double valueEx, out string label) && !(valueEx < (double)Settings.MinValueEx))
				{
					bool flag = valueEx >= (double)Settings.HighlightMinEx;
					uint color = ImGui.ColorConvertFloat4ToU32(flag ? Settings.HighlightColor : Settings.TextColor);
					cachedLabels.Add(new LootLabel(value.Id, component2, label, color, flag));
				}
			}
		}
		if (trackWorld.Count <= 0)
		{
			return;
		}
		HashSet<uint> live = new HashSet<uint>(cachedLabels.Count);
		foreach (LootLabel cachedLabel in cachedLabels)
		{
			live.Add(cachedLabel.EntityId);
		}
		trackWorld.Keys.Where((uint k) => !live.Contains(k)).ToList().ForEach((uint k) =>
		{
			trackWorld.Remove(k);
		});
	}

	private void DrawLabels()
	{
		if (cachedLabels.Count == 0)
		{
			return;
		}
		ImDrawListPtr backgroundDrawList = ImGui.GetBackgroundDrawList();
		ImFontPtr font = ImGui.GetFont();
		float fontSize = ImGui.GetFontSize();
		WorldData currentWorldInstance = Core.States.InGameStateObject.CurrentWorldInstance;
		foreach (LootLabel cachedLabel in cachedLabels)
		{
			Vector2 vector = currentWorldInstance.WorldToScreen(cachedLabel.Render.WorldPosition, cachedLabel.Render.TerrainHeight);
			if (!(vector == Vector2.Zero))
			{
				if (Settings.InterpolatePosition)
				{
					vector = Track(trackWorld, cachedLabel.EntityId, vector, Settings.InterpolationRate);
				}
				float num = (cachedLabel.Highlight ? Settings.HighlightFontSize : Settings.FontSize);
				float num2 = ImGui.CalcTextSize(cachedLabel.Text).X * (num / fontSize);
				Vector2 pos = new Vector2(vector.X - num2 / 2f, vector.Y + Settings.OffsetY);
				DrawValueLabel(backgroundDrawList, font, fontSize, pos, cachedLabel.Text, cachedLabel.Color, cachedLabel.Highlight);
			}
		}
	}

	private void DrawValueLabel(ImDrawListPtr fg, ImFontPtr font, float baseSize, Vector2 pos, string text, uint color, bool highlight)
	{
		float num = (highlight ? Settings.HighlightFontSize : Settings.FontSize);
		bool num2 = highlight && Settings.HighlightBold;
		fg.AddRectFilled(p_max: pos + new Vector2(ImGui.CalcTextSize(text).X * (num / baseSize) + 3f, num + 1f), p_min: pos - new Vector2(3f, 1f), col: 2952790016u, rounding: 3f);
		fg.AddText(font, num, pos + new Vector2(1f, 1f), 3422552064u, text);
		fg.AddText(font, num, pos, color, text);
		if (num2)
		{
			fg.AddText(font, num, pos + new Vector2(1f, 0f), color, text);
		}
	}

	private bool EnsureReflection()
	{
		object? currentHandle = GameProcessHandleProperty?.GetValue(Core.Process);
		if (currentHandle != null && ReferenceEquals(handleObj, currentHandle))
		{
			return true;
		}
		handleObj = currentHandle;
		ClearValueSummaries();
		uiParentsObj = null;
		readUiOffsetMethod = readStdVectorMethod = readIntPtrMethod = readUiIdMethod = null;
		ClearRitualRewards();
		cachedLeftPanelAddress = cachedRightPanelAddress = 0;
		nextSlotScanUtc = nextTagScanUtc = nextExchangeScanUtc = DateTime.MinValue;
		lastRewardUiRoot = 0;
		ClearRuneshapePrices();
		if (handleObj == null)
		{
			return false;
		}
		MethodInfo[] methods = handleObj.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
		MethodInfo methodInfo = methods.First((MethodInfo m) => m.Name == "ReadMemory" && m.IsGenericMethod && m.GetParameters().Length == 1);
		MethodInfo methodInfo2 = methods.First((MethodInfo m) => m.Name == "ReadStdVector" && m.IsGenericMethod);
		readUiOffsetMethod = methodInfo.MakeGenericMethod(typeof(UiElementBaseOffset));
		readStdVectorMethod = methodInfo2.MakeGenericMethod(typeof(nint));
		readIntPtrMethod = methodInfo.MakeGenericMethod(typeof(nint));
		return true;
	}

	private void ScanLootTags()
	{
		cachedTagChips.Clear();
		var drops = CollectGroundDrops();
		if (drops.Count == 0 || groundDropsByName.Count == 0)
		{
			trackTag.Clear();
			return;
		}

		var gameUi = Core.States.InGameStateObject.GameUi;
		var root = gameUi.Address;
		var leftPanel = gameUi.LeftPanel.Address;
		var rightPanel = gameUi.RightPanel.Address;
		var chatParent = gameUi.ChatParent.Address;
		if (root == IntPtr.Zero || readUiOffsetMethod == null || readStdVectorMethod == null) return;

		var candidates = new List<TagCandidate>();
		var queue = new Queue<IntPtr>();
		var visited = new HashSet<IntPtr>();
		queue.Enqueue(root);
		while (queue.Count > 0 && visited.Count < 20000)
		{
			var el = queue.Dequeue();
			if (el == IntPtr.Zero || !visited.Add(el)) continue;
			// Stash, inventory, vendor, chat, and other panel subtrees cannot contain ground loot labels.
			if (el != root && (el == leftPanel || el == rightPanel || el == chatParent)) continue;
			if (readUiOffsetMethod.Invoke(handleObj, new object[] { el }) is not UiElementBaseOffset off) continue;
			if (el != root && !UiElementBaseFuncs.IsVisibleChecker(off.Flags)) continue;

			if (readStdVectorMethod.Invoke(handleObj, new object[] { off.ChildrensPtr }) is IntPtr[] kids)
			{
				foreach (var k in kids) queue.Enqueue(k);
			}

			var text = UiElementBase.ReadLabelText(el);
			if (text.Length < 3) continue;
			var newline = text.IndexOf('\n');
			var firstLine = (newline < 0 ? text : text[..newline]).Trim();
			if (firstLine.Length < 3) continue;

			if (!TryParseTagLabel(firstLine, out var count, out var name)) continue;
			if (!groundDropsByName.ContainsKey(name)) continue;
			if (!PluginUiElementReflection.TryGetAbsoluteRect(el, out var pos, out var size)) continue;
			if (size.X <= 0f || pos == Vector2.Zero) continue;

			candidates.Add(new TagCandidate(el, name, count, pos + (size * 0.5f)));
		}

		MatchLootTagCandidates(candidates, drops, cachedTagChips);

		// Drop tracker state for labels that are gone (item picked up / left the area).
		if (trackTag.Count > 0)
		{
			var live = new HashSet<IntPtr>(cachedTagChips.Count);
			foreach (var c in cachedTagChips) live.Add(c.ElementAddress);
			trackTag.Keys.Where(k => !live.Contains(k)).ToList().ForEach(k => trackTag.Remove(k));
		}
	}

	private static bool TryParseTagLabel(string text, out int count, out string name)
	{
		count = 1;
		name = text;
		var m = Regex.Match(text, @"^(\d+)\s*x\s+(.+)$", RegexOptions.IgnoreCase);
		if (m.Success)
		{
			if (!int.TryParse(m.Groups[1].Value, out count) || count < 1)
			{
				count = 1;
			}

			name = m.Groups[2].Value;
		}

		name = name.Trim();
		return name.Length >= 3;
	}

	/// <summary>Collects all live ground WorldItem entities (both priced and unpriced) along with
	/// their match names, stack counts, and projected screen positions for 1-to-1 label pairing.</summary>
	private List<GroundDrop> CollectGroundDrops()
	{
		groundDropsByName.Clear();
		var drops = new List<GroundDrop>();
		var area = Core.States.InGameStateObject.CurrentAreaInstance;
		var world = Core.States.InGameStateObject.CurrentWorldInstance;

		foreach (var entity in area.AwakeEntities.Values)
		{
			if (!entity.TryGetComponent<WorldItem>(out var worldItem) || worldItem.ItemEntityAddress == IntPtr.Zero) continue;
			var screenPos = entity.TryGetComponent<Render>(out var render)
				? world.WorldToScreen(render.WorldPosition, render.TerrainHeight)
				: Vector2.Zero;

			if (screenPos == Vector2.Zero || !float.IsFinite(screenPos.X) || !float.IsFinite(screenPos.Y)) continue;
			var item = ReadFreshItem(worldItem.ItemEntityAddress);
			if (item == null) continue;

			var matchNames = new List<string>(3);
			var baseName = string.Empty;
			if (item.TryGetComponent<Base>(out var baseComp) && !string.IsNullOrWhiteSpace(baseComp.BaseItemName))
			{
				baseName = baseComp.BaseItemName.Trim();
				AddGroundMatchName(matchNames, baseName);
			}

			var rarity = item.TryGetComponent<Mods>(out var mods) ? mods.Rarity : Rarity.Normal;
			if (rarity == Rarity.Unique && item.TryGetComponent<RenderItem>(out var renderItem))
			{
				var artBasename = ExtractArtBasename(renderItem.ResourcePath);
				if (TryResolveUniqueName(artBasename, allowPriceKeyFallback: false, out var uniqueName))
				{
					var trimmedUnique = uniqueName.Trim();
					AddGroundMatchName(matchNames, trimmedUnique);

					// Multi-base uniques (e.g. "Grand Spectrum Ruby") display only the item name
					// ("Grand Spectrum") on line 1 of an identified ground loot label.
					if (!string.IsNullOrEmpty(baseName) &&
						trimmedUnique.EndsWith($" {baseName}", StringComparison.OrdinalIgnoreCase))
					{
						var plainUnique = trimmedUnique[..^(baseName.Length + 1)].Trim();
						if (plainUnique.Length >= 3)
						{
							AddGroundMatchName(matchNames, plainUnique);
						}
					}
				}
			}

			if (matchNames.Count == 0) continue;

			var stack = item.TryGetComponent<Stack>(out var stackComp) && stackComp.Count > 1 ? stackComp.Count : 1;
			foreach (var name in matchNames)
			{
				if (!groundDropsByName.TryGetValue(name, out var indices))
					groundDropsByName[name] = indices = new List<int>();
				indices.Add(drops.Count);
			}

			drops.Add(new GroundDrop(stack, screenPos, item));
		}

		return drops;
	}

	private static void AddGroundMatchName(List<string> matchNames, string name)
	{
		if (!matchNames.Contains(name, StringComparer.OrdinalIgnoreCase))
		{
			matchNames.Add(name);
		}
	}

	private void MatchLootTagCandidates(
		IReadOnlyList<TagCandidate> candidates,
		IReadOnlyList<GroundDrop> drops,
		List<TagChip> chips)
	{
		if (candidates.Count == 0 || drops.Count == 0) return;

		// Prefer a missing chip to pricing a different stack or a filtered nearby drop.
		var maxDistance = Math.Clamp(ImGui.GetIO().DisplaySize.Y / 6f, 120f, 320f);
		var nearestDrop = new Nearest[candidates.Count];
		var nearestLabel = new Nearest[drops.Count];
		for (var c = 0; c < candidates.Count; c++)
		{
			var candidate = candidates[c];
			if (!groundDropsByName.TryGetValue(candidate.Name, out var indices)) continue;
			foreach (var d in indices)
			{
				var drop = drops[d];
				if (candidate.Count != drop.StackCount) continue;
				var distance = Vector2.DistanceSquared(candidate.Center, drop.ScreenPos);
				if (!(distance <= maxDistance * maxDistance)) continue;
				nearestDrop[c].Consider(d, distance);
				nearestLabel[d].Consider(c, distance);
			}
		}

		for (var c = 0; c < candidates.Count; c++)
		{
			if (!nearestDrop[c].IsClear) continue;
			var d = nearestDrop[c].Index;
			if (!nearestLabel[d].IsClear || nearestLabel[d].Index != c) continue;
			if (!TryPriceItem(drops[d].Item, out var valueEx, out var label) ||
				valueEx < Settings.MinValueEx) continue;
			var highlight = valueEx >= Settings.HighlightMinEx;
			var color = ImGui.ColorConvertFloat4ToU32(highlight ? Settings.HighlightColor : Settings.TextColor);
			chips.Add(new TagChip(candidates[c].ElementAddress, label, color, highlight));
		}
	}

	private readonly struct TagCandidate
	{
		public TagCandidate(IntPtr elementAddress, string name, int count, Vector2 center)
		{
			this.ElementAddress = elementAddress;
			this.Name = name;
			this.Count = count;
			this.Center = center;
		}

		public IntPtr ElementAddress { get; }

		public string Name { get; }

		public int Count { get; }

		public Vector2 Center { get; }
	}

	private readonly record struct GroundDrop(int StackCount, Vector2 ScreenPos, Item Item);

	private struct Nearest
	{
		private bool found;
		private float best;
		private float second;
		public int Index { get; private set; }

		// Require mutual nearest neighbours with at least four pixels of separation.
		public bool IsClear => this.found && MathF.Sqrt(this.second) - MathF.Sqrt(this.best) >= 4f;

		public void Consider(int index, float distanceSquared)
		{
			if (!this.found || distanceSquared < this.best)
			{
				this.second = this.found ? this.best : float.PositiveInfinity;
				this.best = distanceSquared;
				this.Index = index;
				this.found = true;
			}
			else
			{
				this.second = MathF.Min(this.second, distanceSquared);
			}
		}
	}
	private static bool TryResolveUniqueName(string artBasename, bool allowPriceKeyFallback, out string uniqueName, bool strictArt = false)
	{
		uniqueName = string.Empty;
		if (string.IsNullOrWhiteSpace(artBasename)) return false;

		foreach (var key in ArtKeyVariants(artBasename))
		{
			if (PoeNinjaPriceFetcher.TryResolveUniqueDisplayName(key, out var resolved, strictArt) &&
				!PoeNinjaPriceFetcher.IsGenericLookupName(resolved))
			{
				uniqueName = resolved;
				return true;
			}

			if (!strictArt && allowPriceKeyFallback && PoeNinjaPriceFetcher.HasPriceDataForName(key))
			{
				uniqueName = key;
				return true;
			}
		}

		return false;
	}

	private void DrawTagChips()
	{
		if (cachedTagChips.Count == 0)
		{
			return;
		}
		if (uiParentsObj == null)
		{
			uiParentsObj = PluginUiElementReflection.CreateParents();
		}
		if (uiParentsObj == null)
		{
			return;
		}
		ImDrawListPtr backgroundDrawList = ImGui.GetBackgroundDrawList();
		ImFontPtr font = ImGui.GetFont();
		float fontSize = ImGui.GetFontSize();
		foreach (TagChip cachedTagChip in cachedTagChips)
		{
			if (!(readUiOffsetMethod.Invoke(handleObj, new object[1] { cachedTagChip.ElementAddress }) is UiElementBaseOffset uiElementBaseOffset) || (uiElementBaseOffset.Self != IntPtr.Zero && uiElementBaseOffset.Self != cachedTagChip.ElementAddress) || !UiElementBaseFuncs.IsVisibleChecker(uiElementBaseOffset.Flags))
			{
				continue;
			}
			try
			{
				object obj = PluginUiElementReflection.CreateUiElement(cachedTagChip.ElementAddress, uiParentsObj);
				if (obj == null)
				{
					continue;
				}
				Vector2 vector = (Vector2)PluginUiElementReflection.UiElementPositionProperty.GetValue(obj);
				Vector2 vector2 = (Vector2)PluginUiElementReflection.UiElementSizeProperty.GetValue(obj);
				if (!(vector2.X <= 0f) && !(vector == Vector2.Zero))
				{
					float num = (cachedTagChip.Highlight ? Settings.HighlightFontSize : Settings.FontSize);
					Vector2 vector3 = new Vector2(vector.X + vector2.X + 6f, vector.Y + (vector2.Y - num) / 2f);
					if (Settings.InterpolatePosition)
					{
						vector3 = Track(trackTag, cachedTagChip.ElementAddress, vector3, Settings.InterpolationRate);
					}
					DrawValueLabel(backgroundDrawList, font, fontSize, vector3, cachedTagChip.Text, cachedTagChip.Color, cachedTagChip.Highlight);
				}
			}
			catch
			{
			}
		}
	}

	private void DrawCurrencyExchangeValues()
	{
		if (!EnsureReflection())
		{
			return;
		}
		DateTime utcNow = DateTime.UtcNow;
		if (utcNow >= nextExchangeScanUtc)
		{
			nextExchangeScanUtc = utcNow.AddMilliseconds(Math.Clamp(Settings.SlotRescanIntervalMs, 100, 2000));
			ScanCurrencyExchange();
		}
		if (cachedExchangeLabels.Count == 0)
		{
			return;
		}
		ImDrawListPtr backgroundDrawList = ImGui.GetBackgroundDrawList();
		ImFontPtr font = ImGui.GetFont();
		float fontSize = ImGui.GetFontSize();
		foreach (ExchangePriceLabel cachedExchangeLabel in cachedExchangeLabels)
		{
			DrawValueLabel(backgroundDrawList, font, fontSize, cachedExchangeLabel.Position, cachedExchangeLabel.Text, cachedExchangeLabel.Color, cachedExchangeLabel.Highlight);
		}
	}

	private void ScanCurrencyExchange()
	{
		cachedExchangeLabels.Clear();
		nint num = ResolveUiPath(Core.States.InGameStateObject.GameUi.Address, CurrencyExchangeRootPath);
		if (num == IntPtr.Zero || !TryGetVisibleChildren(num, out nint[] children) || children.Length <= 1)
		{
			return;
		}
		nint address = children[1];
		if (!TryGetVisibleChildren(address, out nint[] children2) || !PluginUiElementReflection.TryGetAbsoluteRect(num, out var position, out var size))
		{
			return;
		}
		Vector2 vector = position + size;
		nint[] array = children2;
		foreach (nint address2 in array)
		{
			if (!TryGetVisibleChildren(address2, out nint[] children3))
			{
				continue;
			}
			nint[] array2 = children3;
			foreach (nint address3 in array2)
			{
				if (!TryGetVisibleChildren(address3, out nint[] children4))
				{
					continue;
				}
				for (int k = 1; k < children4.Length; k++)
				{
					nint address4 = children4[k];
					if (!TryGetVisibleChildren(address4, out nint[] children5) || children5.Length <= 1)
					{
						continue;
					}
					nint labelAddress = children5[0];
					nint address5 = children5[1];
					if (!TryGetVisibleChildren(address5, out nint[] children6) || children6.Length == 0)
					{
						continue;
					}
					string text = UiElementBase.ReadLabelText(labelAddress).Split('\n')[0].Trim();
					string text2 = UiElementBase.ReadLabelText(children6[0]);
					if (text.Length >= 2 && TryParseOwnedAmount(text2, out var amount) && amount > 0 && TryPriceNamedStack(text, amount, out string text3, out uint color, out bool highlight) && PluginUiElementReflection.TryGetAbsoluteRect(address5, out var position2, out var size2))
					{
						Vector2 vector2 = position2 + size2 * 0.5f;
						if (!(vector2.X < position.X) && !(vector2.X > vector.X) && !(vector2.Y < position.Y) && !(vector2.Y > vector.Y))
						{
							float num2 = (highlight ? Settings.HighlightFontSize : Settings.FontSize);
							Vector2 position3 = new Vector2(position2.X + Settings.SlotOffsetX, position2.Y + size2.Y - num2 + Settings.SlotOffsetY);
							cachedExchangeLabels.Add(new ExchangePriceLabel(position3, text3, color, highlight));
						}
					}
				}
			}
		}
	}

	private bool TryGetVisibleChildren(nint address, out nint[] children)
	{
		return TryGetChildren(address, requireVisible: true, out children);
	}

	private bool TryGetChildren(nint address, bool requireVisible, out nint[] children)
	{
		children = Array.Empty<nint>();
		if (address == IntPtr.Zero || readUiOffsetMethod == null || readStdVectorMethod == null || !(readUiOffsetMethod.Invoke(handleObj, new object[1] { address }) is UiElementBaseOffset uiElementBaseOffset) || (uiElementBaseOffset.Self != 0 && uiElementBaseOffset.Self != address) || (requireVisible && !UiElementBaseFuncs.IsVisibleChecker(uiElementBaseOffset.Flags)))
		{
			return false;
		}
		children = (readStdVectorMethod.Invoke(handleObj, new object[1] { uiElementBaseOffset.ChildrensPtr }) as nint[]) ?? Array.Empty<nint>();
		return true;
	}

	private nint ResolveUiPath(nint root, IReadOnlyList<int> path)
	{
		nint num = root;
		foreach (int item in path)
		{
			if (!TryGetChildren(num, requireVisible: false, out nint[] children) || item < 0 || item >= children.Length)
			{
				return IntPtr.Zero;
			}
			num = children[item];
		}
		return num;
	}

	private static bool TryParseOwnedAmount(string text, out long amount)
	{
		amount = 0L;
		if (string.IsNullOrWhiteSpace(text))
		{
			return false;
		}
		string text2 = Regex.Replace(text, "[^0-9]", string.Empty);
		if (text2.Length > 0)
		{
			return long.TryParse(text2, NumberStyles.None, CultureInfo.InvariantCulture, out amount);
		}
		return false;
	}

	private bool TryPriceNamedStack(string itemName, long amount, out string text, out uint color, out bool highlight, bool applyMinimum = true)
	{
		text = string.Empty;
		color = 0u;
		highlight = false;
		PoeNinjaPrice price = applyMinimum ? PoeNinjaPriceFetcher.GetPrice(itemName) : PoeNinjaPriceFetcher.GetNamedRewardPrice(itemName);
		if (price == null)
		{
			return false;
		}
		PoeNinjaPrice price2 = price.ForQuantity(amount);
		double item = PoeNinjaPriceFetcher.GetDisplayPrice(price2, 1, preservePrecision: !applyMinimum).Value;
		if (applyMinimum && item < Settings.MinValueEx)
		{
			return false;
		}
		(double Value, string Currency) displayPrice = PoeNinjaPriceFetcher.GetDisplayPrice(price2, Settings.DisplayCurrency, preservePrecision: !applyMinimum);
		double item2 = displayPrice.Value;
		string item3 = displayPrice.Currency;
		text = (price2.IsEstimated ? "~" : "") + FormatValue(item2, item3, showSmallValues: !applyMinimum);
		highlight = item >= (double)Settings.HighlightMinEx;
		color = ImGui.ColorConvertFloat4ToU32(highlight ? Settings.HighlightColor : Settings.TextColor);
		return true;
	}

	private static ReadOnlySpan<int> ShopGridPath => [86, 7, 1, 0, 0];

	private const int MaxGridTiles = 256;
	private const int MaxWarSpoilsNodes = 256;
	private static ReadOnlySpan<int> WarSpoilsGridRelPath => [3, 2];
	private SlotScanReport warSpoilsSlotReport = new(IntPtr.Zero);
	private List<SlotInfo> cachedWarSpoilsSlots = new();
	private IntPtr cachedWarSpoilsContainerAddress;

	private List<SlotInfo> cachedShopSlots = new();
	private nint cachedShopGridAddress;
	private SlotScanReport shopSlotReport = new(0);

	private IntPtr ResolveVisibleGrid(IntPtr root, ReadOnlySpan<int> path)
	{
		// Hidden windows can retain locally visible tiles. Check every ancestor before drawing.
		foreach (var index in path)
		{
			if (!TryGetVisibleChildren(root, out var children) || index >= children.Length)
				return IntPtr.Zero;
			root = children[index];
		}

		return TryGetVisibleChildren(root, out var tiles) && tiles.Length is > 0 and <= MaxGridTiles
			? root : IntPtr.Zero;
	}

	private readonly record struct OfferGrid(IntPtr Address, Vector2 Position, Vector2 Size);

	private OfferGrid ResolveWarSpoilsGrid(IntPtr container)
	{
		if (container == IntPtr.Zero) return default;

		var candidate = ResolveVisibleGrid(container, WarSpoilsGridRelPath);
		var grid = ValidateOfferGrid(candidate);
		if (grid.Address != IntPtr.Zero) return grid;

		// Allow layout shifts within the visible container. Bound the queue as well as the reads.
		var queue = new Queue<IntPtr>();
		var visited = new HashSet<IntPtr> { container };
		queue.Enqueue(container);
		while (queue.TryDequeue(out var current))
		{
			if (!TryGetVisibleChildren(current, out var children)) continue;
			if (current != candidate)
			{
				grid = ValidateOfferGrid(current, children);
				if (grid.Size.X >= 40f && grid.Size.Y >= 40f) return grid;
			}

			foreach (var child in children)
			{
				if (visited.Count >= MaxWarSpoilsNodes) break;
				if (child != IntPtr.Zero && visited.Add(child)) queue.Enqueue(child);
			}
		}

		return default;
	}

	// All offer grids must have a valid direct item tile. Only validate at the rescan interval.
	private OfferGrid ValidateOfferGrid(IntPtr address, IntPtr[]? tiles = null)
	{
		if (address == IntPtr.Zero) return default;
		if (tiles == null && !TryGetVisibleChildren(address, out tiles)) return default;
		if (tiles.Length is 0 or > MaxGridTiles) return default;

		foreach (var tile in tiles)
		{
			if (!HasValidItemPointer(tile)) continue;
			return PluginUiElementReflection.TryGetAbsoluteRect(address, out var position, out var size)
				? new OfferGrid(address, position, size) : default;
		}

		return default;
	}

	private bool HasValidItemPointer(IntPtr element)
	{
		if (element == IntPtr.Zero || readIntPtrMethod == null) return false;
		var pointerValue = readIntPtrMethod.Invoke(handleObj, new object[] { element + UiElementItemAddressOffset });
		return pointerValue is IntPtr itemAddress &&
			   itemAddress != IntPtr.Zero &&
			   PluginUiElementReflection.TryValidateItemAddress(itemAddress, out _, out _);
	}

	private void ScanOfferGrid(IntPtr address, ref List<SlotInfo> slots, out SlotScanReport report, bool isWarSpoils = false)
	{
		var grid = isWarSpoils ? ResolveWarSpoilsGrid(address) : ValidateOfferGrid(address);
		if (grid.Address != IntPtr.Zero)
		{
			slots = ScanItemSlots(grid.Address, grid.Position, grid.Size, out report);
			return;
		}

		// Hot Reload can add the shop cache to an already running plugin instance.
		slots ??= new List<SlotInfo>();
		slots.Clear();
		report = new SlotScanReport(address);
	}

	private void DrawItemSlotValues()
	{
		ImportantUiElements gameUi = Core.States.InGameStateObject.GameUi;
		if (gameUi.Address == IntPtr.Zero || !EnsureReflection())
		{
			return;
		}
		bool scanLeft = Settings.ShowStashOverlay || Settings.ShowSlotDebugInfo;
		bool flag = Settings.ShowInventoryOverlay || Settings.ShowSlotDebugInfo;
		bool flag2 = Settings.ShowRitualOverlay || Settings.ShowSlotDebugInfo;
		nint num2 = ((scanLeft && gameUi.LeftPanel.IsVisible) ? gameUi.LeftPanel.Address : IntPtr.Zero);
		nint num3 = ((flag && gameUi.RightPanel.IsVisible) ? gameUi.RightPanel.Address : IntPtr.Zero);
		var shop = (Settings.ShowShopOverlay || Settings.ShowSeerOverlay || Settings.ShowSlotDebugInfo) ? ResolveVisibleGrid(gameUi.Address, ShopGridPath) : 0;
		var container = gameUi.GenericItemContainer;
		var warSpoils = (Settings.ShowWarSpoilsOverlay || Settings.ShowSlotDebugInfo) && container.Address != 0 && container.IsVisible
			? container.Address : IntPtr.Zero;
		var left = gameUi.LeftPanel.IsVisible ? gameUi.LeftPanel.Address : 0;
		var right = gameUi.RightPanel.IsVisible ? gameUi.RightPanel.Address : 0;
		UpdateSeerOffers(gameUi.Address, left, right, shop);
		if (!Settings.ShowShopOverlay && !Settings.ShowSlotDebugInfo) shop = 0;
		if (seerPanel != 0)
		{
			if (left != 0 && (IsDescendantOf(seerPanel, left) || IsDescendantOf(left, seerPanel))) num2 = 0;
			if (right != 0 && (IsDescendantOf(seerPanel, right) || IsDescendantOf(right, seerPanel))) num3 = 0;
			if (shop != 0 && (IsDescendantOf(seerPanel, shop) || IsDescendantOf(shop, seerPanel))) shop = 0;
		}
		// The vendor grid and its parent must not both draw a price over the same item.
		if (shop != 0) num2 = 0;
		if (shop != cachedShopGridAddress || warSpoils != cachedWarSpoilsContainerAddress || num2 != cachedLeftPanelAddress || num3 != cachedRightPanelAddress)
		{
			cachedShopGridAddress = shop;
			cachedWarSpoilsContainerAddress = warSpoils;
			cachedLeftPanelAddress = num2;
			cachedRightPanelAddress = num3;
			nextSlotScanUtc = DateTime.MinValue;
		}
		DateTime utcNow = DateTime.UtcNow;
		if (utcNow >= nextSlotScanUtc)
		{
			nextSlotScanUtc = utcNow.AddMilliseconds(Math.Clamp(Settings.SlotRescanIntervalMs, 100, 2000));
			ScanOfferGrid(warSpoils, ref cachedWarSpoilsSlots, out warSpoilsSlotReport, isWarSpoils: true);
			if (shop != 0) ScanOfferGrid(shop, ref cachedShopSlots, out shopSlotReport);
			else if (cachedShopSlots.Count != 0 || shopSlotReport.PanelAddress != 0)
			{
				cachedShopSlots.Clear();
				shopSlotReport = new(0);
			}
			if (num2 != IntPtr.Zero)
			{
				cachedLeftSlots = ScanItemSlots(num2, gameUi.LeftPanel.Position, gameUi.LeftPanel.Size, out leftSlotReport);
			}
			else
			{
				cachedLeftSlots.Clear();
				leftSlotReport = new SlotScanReport(IntPtr.Zero);
			}
			if (num3 != IntPtr.Zero)
			{
				cachedRightSlots = ScanItemSlots(num3, gameUi.RightPanel.Position, gameUi.RightPanel.Size, out rightSlotReport);
			}
			else
			{
				cachedRightSlots.Clear();
				rightSlotReport = new SlotScanReport(IntPtr.Zero);
			}
		}
		UpdateRitualRewards(flag2 ? gameUi.Address : 0, utcNow);
		ScrollFrameState scrollFrameState = GetScrollFrameState(cachedLeftSlots);
		ScrollFrameState scrollFrameState2 = GetScrollFrameState(cachedRightSlots);
		ScrollFrameState scrollFrameState3 = GetScrollFrameState(cachedRitualSlots);
		var shopScroll = GetScrollFrameState(cachedShopSlots);
		var warSpoilsScroll = GetScrollFrameState(cachedWarSpoilsSlots);
		var seerScroll = GetScrollFrameState(cachedSeerSlots);
		bool hidePrices = Settings.HideSlotPricesOnHover && (IsAnySlotHovered(cachedLeftSlots, scrollFrameState) || IsAnySlotHovered(cachedRightSlots, scrollFrameState2)
			|| IsAnySlotHovered(cachedWarSpoilsSlots, warSpoilsScroll)
			|| IsAnySlotHovered(cachedShopSlots, shopScroll) || IsAnySlotHovered(cachedRitualSlots, scrollFrameState3));
		DrawItemSlots(cachedSeerSlots, Settings.ShowSeerOverlay, hidePrices, seerScroll, hideHoveredOnly: Settings.HideSlotPricesOnHover);
		DrawItemSlots(cachedShopSlots, Settings.ShowShopOverlay, hidePrices, shopScroll);
		DrawItemSlots(cachedWarSpoilsSlots, Settings.ShowWarSpoilsOverlay, hidePrices, warSpoilsScroll);
		DrawItemSlots(cachedLeftSlots, Settings.ShowStashOverlay, hidePrices, scrollFrameState);
		DrawItemSlots(cachedRightSlots, Settings.ShowInventoryOverlay, hidePrices, scrollFrameState2);
		if (flag2 && cachedRitualGridAddress != 0 && PluginUiElementReflection.TryGetAbsoluteRect(cachedRitualGridAddress, out _, out _))
		{
			DrawItemSlots(cachedRitualSlots, Settings.ShowRitualOverlay, hidePrices, scrollFrameState3);
		}
		if (Settings.ShowSlotDebugInfo)
		{
			DrawSlotDiagnosticsWindow();
		}
	}

	private List<SlotInfo> ScanItemSlots(nint panelAddress, Vector2 panelPosition, Vector2 panelSize, out SlotScanReport report,
		bool applyMinimum = true, int itemAddressOffset = UiElementItemAddressOffset, int fallbackItemAddressOffset = 0, bool seer = false)
	{
		report = new SlotScanReport(panelAddress, itemAddressOffset);
		Dictionary<nint, List<SlotElementCandidate>> dictionary = new Dictionary<nint, List<SlotElementCandidate>>();
		if (panelAddress == IntPtr.Zero || readUiOffsetMethod == null || readStdVectorMethod == null || readIntPtrMethod == null)
		{
			return new List<SlotInfo>();
		}
		Queue<(nint, nint, ScrollBinding)> queue = new Queue<(nint, nint, ScrollBinding)>();
		HashSet<nint> hashSet = new HashSet<nint>();
		queue.Enqueue((panelAddress, IntPtr.Zero, default));
		while (queue.Count > 0 && hashSet.Count < 5000)
		{
			var (num, parentAddress, scrollBinding) = queue.Dequeue();
			if (num == IntPtr.Zero || !hashSet.Add(num))
			{
				continue;
			}
			report.VisitedElements++;
			if (!(readUiOffsetMethod.Invoke(handleObj, new object[1] { num }) is UiElementBaseOffset uiElementBaseOffset) || (uiElementBaseOffset.Self != 0 && uiElementBaseOffset.Self != num) || !UiElementBaseFuncs.IsVisibleChecker(uiElementBaseOffset.Flags))
			{
				continue;
			}
			if (readStdVectorMethod.Invoke(handleObj, new object[1] { uiElementBaseOffset.ChildrensPtr }) is nint[] array)
			{
				bool flag = TryGetScrollContainer(array, out var itemsAddress, out var scroll);
				if (flag)
				{
					report.ScrollContainers++;
					report.ScrollOffsetY = scroll.ScanOffsetY;
				}
				nint[] array2 = array;
				foreach (nint num2 in array2)
				{
					if (flag && num2 == itemsAddress)
					{
						queue.Enqueue((num2, num, scroll));
					}
					else
					{
						queue.Enqueue((num2, num, scrollBinding));
					}
				}
			}
			int selectedOffset = itemAddressOffset;
			nint num3 = ReadSlotPointer(num, selectedOffset);
			if (!applyMinimum && num == panelAddress) continue;
			if (fallbackItemAddressOffset != 0 && (num3 == 0 || !PluginUiElementReflection.TryValidateItemAddress(num3, out _, out _)))
			{
				selectedOffset = fallbackItemAddressOffset;
				num3 = ReadSlotPointer(num, selectedOffset);
				if (num3 != 0 && PluginUiElementReflection.TryValidateItemAddress(num3, out _, out _)) report.FallbackPointers++;
				else num3 = 0;
			}
			if (num3 != IntPtr.Zero)
			{
				report.NonZeroPointers++;
				if (!dictionary.TryGetValue(num3, out var value))
				{
					value = (dictionary[num3] = new List<SlotElementCandidate>());
				}
				value.Add(new SlotElementCandidate(num, parentAddress, scrollBinding, selectedOffset));
			}
		}
		report.UniquePointers = dictionary.Count;
		Vector2 vector = panelPosition + panelSize;
		List<SlotInfo> list2 = new List<SlotInfo>();
		foreach (var (num6, list4) in dictionary)
		{
			bool flag2 = false;
			Vector2 position = Vector2.Zero;
			Vector2 size = Vector2.Zero;
			ScrollBinding scroll2 = default;
			nint elementAddress = list4[0].ElementAddress;
			nint rectAddress = 0;
			int selectedOffset = list4[0].ItemAddressOffset;
			foreach (SlotElementCandidate item2 in list4)
			{
				if (TryGetSlotRect(item2, out var position2, out var size2, out nint resolvedRect, preferElement: fallbackItemAddressOffset != 0))
				{
					Vector2 vector2 = position2 + size2 * 0.5f;
					if (!(vector2.X < panelPosition.X) && !(vector2.X > vector.X) && (item2.Scroll.IsActive || (!(vector2.Y < panelPosition.Y) && !(vector2.Y > vector.Y))))
					{
						elementAddress = item2.ElementAddress;
						selectedOffset = item2.ItemAddressOffset;
						rectAddress = resolvedRect;
						position = position2;
						size = size2;
						scroll2 = item2.Scroll;
						flag2 = true;
						break;
					}
				}
			}
			if (!flag2)
			{
				continue;
			}
			if (!PluginUiElementReflection.TryValidateItemAddress(num6, out string _, out string failureReason))
			{
				report.AddRejected(elementAddress, num6, failureReason);
				continue;
			}
			Item item = ReadFreshItem(num6);
			if (item == null || string.IsNullOrEmpty(item.Path) || !item.Path.StartsWith("Metadata/Items", StringComparison.OrdinalIgnoreCase))
			{
				report.AddRejected(elementAddress, num6, "item changed after validation");
				continue;
			}
			report.ValidItems++;
			if (seer)
			{
				bool unique = item.TryGetComponent<Mods>(out var giftMods) && giftMods.Rarity == Rarity.Unique;
				if (unique || (giftMods == null && item.TryGetComponent<RenderItem>(out var giftArt)
					&& TryResolveUniqueName(ExtractArtBasename(giftArt.ResourcePath), false, out _, strictArt: true)))
					report.UniqueOffers++;
			}
			if (TryPriceItem(item, out double valueEx, out string label, includeUniqueName: false, reward: !applyMinimum, seer: seer))
			{
				bool show = !applyMinimum || valueEx >= Settings.MinValueEx;
				if (show) report.PricedCandidates++;
				if (show || Settings.HideSlotPricesOnHover)
				{
					list2.Add(new SlotInfo(num6, position, size, show ? label : string.Empty, scroll2,
						fallbackItemAddressOffset != 0 ? elementAddress : 0, selectedOffset,
						fallbackItemAddressOffset != 0 ? rectAddress : 0));
				}
			}
			else
			{
				if (!applyMinimum && report.UnpricedSamples.Count < SlotScanReport.MaxSamples)
					report.UnpricedSamples.Add(seer && item.TryGetComponent<RenderItem>(out var render)
						? $"{item.Path}  art={ExtractArtBasename(render.ResourcePath)}" : item.Path);
				if (seer && Settings.ShowSeerOverlay && PoeNinjaPriceFetcher.LoadedItemCount > 0)
					list2.Add(new SlotInfo(num6, position, size, "?", scroll2, elementAddress, selectedOffset, rectAddress));
				else if (Settings.HideSlotPricesOnHover)
					list2.Add(new SlotInfo(num6, position, size, string.Empty, scroll2,
						fallbackItemAddressOffset != 0 ? elementAddress : 0, selectedOffset,
						fallbackItemAddressOffset != 0 ? rectAddress : 0));
			}
		}
		report.VisibleSlots = list2.Count;
		return list2;
	}

	private bool TryGetScrollContainer(nint[] children, out nint itemsAddress, out ScrollBinding scroll)
	{
		itemsAddress = IntPtr.Zero;
		scroll = default;
		if (children.Length <= 2 || children[1] == IntPtr.Zero || children[2] == IntPtr.Zero || readUiOffsetMethod == null || readStdVectorMethod == null)
		{
			return false;
		}
		nint num = children[1];
		nint num2 = children[2];
		if (!(readUiOffsetMethod.Invoke(handleObj, new object[1] { num2 }) is UiElementBaseOffset uiElementBaseOffset) || !UiElementBaseFuncs.IsVisibleChecker(uiElementBaseOffset.Flags) || !(readStdVectorMethod.Invoke(handleObj, new object[1] { uiElementBaseOffset.ChildrensPtr }) is nint[] array) || array.Length == 0 || array[0] == IntPtr.Zero)
		{
			return false;
		}
		nint num3 = array[0];
		if (!PluginUiElementReflection.TryGetAbsoluteRect(num, out var position, out var size) || !PluginUiElementReflection.TryGetAbsoluteRect(num2, out var position2, out var size2) || !PluginUiElementReflection.TryGetAbsoluteRect(num3, out var position3, out var size3))
		{
			return false;
		}
		if (size2.X < 4f || size2.X > 64f || size2.Y < 40f || size3.X < 2f || size3.X > size2.X * 1.5f || size3.Y < 8f || size3.Y >= size2.Y || size.Y <= size2.Y + 1f || position2.X < position.X || position3.Y < position2.Y - 2f || position3.Y + size3.Y > position2.Y + size2.Y + 2f)
		{
			return false;
		}
		float num4 = size2.Y - size3.Y;
		float num5 = size.Y - size2.Y;
		if (num4 <= 0f || num5 <= 0f)
		{
			return false;
		}
		float num6 = Math.Clamp((position3.Y - position2.Y) / num4, 0f, 1f);
		itemsAddress = num;
		scroll = new ScrollBinding(num2, num3, size.Y, num6 * num5, position2.Y, position2.Y + size2.Y);
		if (float.IsFinite(scroll.ScanOffsetY))
		{
			return scroll.ClipBottom > scroll.ClipTop;
		}
		return false;
	}

	private static bool TryGetSlotRect(SlotElementCandidate candidate, out Vector2 position, out Vector2 size, out nint rectAddress, bool preferElement)
	{
		rectAddress = candidate.ElementAddress;
		if (!PluginUiElementReflection.TryGetAbsoluteRect(candidate.ElementAddress, out position, out size))
		{
			return false;
		}
		if ((!preferElement || size.X < 12f || size.Y < 12f) && candidate.ParentAddress != IntPtr.Zero
			&& PluginUiElementReflection.TryGetAbsoluteRect(candidate.ParentAddress, out var position2, out var size2)
			&& size2.X >= 20f && size2.Y >= 20f && ((size2.X <= 160f && size2.Y <= 256f) || (size2.X <= 256f && size2.Y <= 160f)))
		{
			position = position2;
			size = size2;
			rectAddress = candidate.ParentAddress;
		}
		position.Y -= candidate.Scroll.ScanOffsetY;
		return true;
	}

	private static bool IsAnySlotHovered(IReadOnlyList<SlotInfo> slots, ScrollFrameState scroll)
	{
		Vector2 mousePos = ImGui.GetIO().MousePos;
		foreach (SlotInfo slot in slots)
		{
			Vector2 liveSlotPosition = GetLiveSlotPosition(slot, scroll);
			float num = liveSlotPosition.Y + slot.Size.Y * 0.5f;
			if (!(num < scroll.ClipTop) && !(num > scroll.ClipBottom) && mousePos.X >= liveSlotPosition.X && mousePos.X <= liveSlotPosition.X + slot.Size.X && mousePos.Y >= liveSlotPosition.Y && mousePos.Y <= liveSlotPosition.Y + slot.Size.Y)
			{
				return true;
			}
		}
		return false;
	}

	private static ScrollFrameState GetScrollFrameState(IReadOnlyList<SlotInfo> slots)
	{
		foreach (SlotInfo slot in slots)
		{
			ScrollBinding scroll = slot.Scroll;
			if (scroll.IsActive)
			{
				if (!PluginUiElementReflection.TryGetAbsoluteRect(scroll.HolderAddress, out var position, out var size) || !PluginUiElementReflection.TryGetAbsoluteRect(scroll.ThumbAddress, out var position2, out var size2))
				{
					return new ScrollFrameState(scroll.HolderAddress, 0f, scroll.ClipTop, scroll.ClipBottom);
				}
				float num = size.Y - size2.Y;
				float num2 = scroll.ContentHeight - size.Y;
				if (num <= 0f || num2 <= 0f)
				{
					return new ScrollFrameState(scroll.HolderAddress, 0f, position.Y, position.Y + size.Y);
				}
				float num3 = Math.Clamp((position2.Y - position.Y) / num, 0f, 1f) * num2;
				return new ScrollFrameState(scroll.HolderAddress, num3 - scroll.ScanOffsetY, position.Y, position.Y + size.Y);
			}
		}
		return ScrollFrameState.None;
	}

	private static Vector2 GetLiveSlotPosition(SlotInfo slot, ScrollFrameState scroll)
	{
		if (!slot.Scroll.IsActive || slot.Scroll.HolderAddress != scroll.HolderAddress)
		{
			return slot.Position;
		}
		return slot.Position - new Vector2(0f, scroll.OffsetDeltaY);
	}

	private void DrawSlotDiagnosticsWindow()
	{
		ImGui.SetNextWindowSize(new Vector2(720f, 420f), ImGuiCond.FirstUseEver);
		if (ImGui.Begin(PluginText.Title("diagnostics.slots.window_title", "LootValuePlus Slot Diagnostics", "LootValuePlusSlotDiagnostics"), ref Settings.ShowSlotDebugInfo))
		{
			DrawSlotScanReport(PluginText.T("diagnostics.slots.left_panel", "Left panel (stash)"), leftSlotReport);
			ImGui.Separator();
			DrawSlotScanReport(PluginText.T("diagnostics.slots.right_panel", "Right panel (inventory)"), rightSlotReport);
			ImGui.Separator();
			DrawSlotScanReport(PluginText.T("diagnostics.slots.ritual_rewards", "Ritual rewards"), ritualSlotReport);
			ImGui.Separator();
			DrawSlotScanReport(PluginText.T("diagnostics.slots.shop", "Shop items"), shopSlotReport);
			ImGui.Separator();
			DrawSlotScanReport(PluginText.T("diagnostics.slots.war_spoils", "War Spoils"), warSpoilsSlotReport);
			ImGui.Separator();
			ImGui.TextUnformatted($"Nameless Seer: {seerStatus}");
			DrawSlotScanReport("Seer gifts", seerReport);
		}
		ImGui.End();
	}

	private void DrawSlotScanReport(string label, SlotScanReport report)
	{
		ImGui.TextUnformatted($"{label}: 0x{((IntPtr)report.PanelAddress).ToInt64():X}");
		ImGui.TextUnformatted(PluginText.F("diagnostics.slots.summary", "UI elements={0}  non-zero +0x{1:X}={2}  unique pointers={3}  valid items={4}  priced={5}  visible={6}  scroll views={7}  scroll Y={8:0.0}", report.VisitedElements, report.ItemAddressOffset, report.NonZeroPointers, report.UniquePointers, report.ValidItems, report.PricedCandidates, report.VisibleSlots, report.ScrollContainers, report.ScrollOffsetY));
		ImGui.TextUnformatted(PluginText.F("diagnostics.slots.rejected", "Rejected candidates={0} (showing up to {1})", report.RejectedCandidates, 8));
		foreach (string rejectedSample in report.RejectedSamples)
		{
			ImGui.TextUnformatted(rejectedSample);
		}
		if (report.FallbackPointers > 0)
			ImGui.TextUnformatted($"Slots using alternate offset: {report.FallbackPointers}");
		foreach (string path in report.UnpricedSamples)
			ImGui.TextUnformatted($"{PluginText.T("diagnostics.no_price", "NO PRICE")}  {path}");
	}

	private void DrawItemSlots(IReadOnlyList<SlotInfo> slots, bool drawPrices, bool hidePrices, ScrollFrameState scroll, bool hideHoveredOnly = false)
	{
		ImDrawListPtr backgroundDrawList = ImGui.GetBackgroundDrawList();
		ImFontPtr font = ImGui.GetFont();
		float num = ImGui.GetFontSize() * Settings.SlotFontScale;
		uint col = ImGui.ColorConvertFloat4ToU32(Settings.TextColor);
		foreach (SlotInfo slot in slots)
		{
			if (slot.ElementAddress != 0 && ReadSlotPointer(slot.ElementAddress, slot.ItemAddressOffset) != slot.ItemAddress)
			{
				nextRitualScanUtc = DateTime.MinValue;
				continue;
			}
			Vector2 liveSlotPosition = GetLiveSlotPosition(slot, scroll);
			Vector2 liveSlotSize = slot.Size;
			if (slot.RectAddress != 0)
			{
				if (!PluginUiElementReflection.TryGetAbsoluteRect(slot.RectAddress, out liveSlotPosition, out liveSlotSize))
				{
					nextRitualScanUtc = DateTime.MinValue;
					continue;
				}
				if (slot.Scroll.IsActive && slot.Scroll.HolderAddress == scroll.HolderAddress)
					liveSlotPosition.Y -= slot.Scroll.ScanOffsetY + scroll.OffsetDeltaY;
			}
			float num2 = liveSlotPosition.Y + liveSlotSize.Y * 0.5f;
			if (!(num2 < scroll.ClipTop) && !(num2 > scroll.ClipBottom))
			{
				if (Settings.ShowSlotDebugInfo)
				{
					backgroundDrawList.AddRect(liveSlotPosition, liveSlotPosition + liveSlotSize, 4294902015u, 0f, ImDrawFlags.None, 2f);
					backgroundDrawList.AddText(font, num, liveSlotPosition, uint.MaxValue, $"E: {((IntPtr)slot.ItemAddress).ToInt64():X}");
				}
				// The Seer offers a choice: keep the other prices visible while comparing a tooltip.
				if (hideHoveredOnly && ImGui.IsMouseHoveringRect(liveSlotPosition, liveSlotPosition + liveSlotSize, false)) continue;
				if (drawPrices && !hidePrices && slot.ValueText.Length > 0)
				{
					float num3 = ImGui.CalcTextSize(slot.ValueText).X * Settings.SlotFontScale;
					Vector2 vector = new Vector2(liveSlotPosition.X + Settings.SlotOffsetX, liveSlotPosition.Y + liveSlotSize.Y - num + Settings.SlotOffsetY);
					backgroundDrawList.AddRectFilled(vector - new Vector2(3f, 1f), vector + new Vector2(num3 + 3f, num + 1f), 2952790016u, 3f);
					backgroundDrawList.AddText(font, num, vector + new Vector2(1f, 1f), 3422552064u, slot.ValueText);
					backgroundDrawList.AddText(font, num, vector, col, slot.ValueText);
				}
			}
		}
	}

	private string FormatValue(double value, string currency, bool showSmallValues = false)
	{
		if (showSmallValues && value > 0 && value < (currency == "divine" ? 0.005 : 0.05))
		{
			return currency switch
			{
				"divine" => "<0.01 div",
				"chaos" => "<0.1 c",
				_ => "<0.1 ex"
			};
		}
		var suffix = currency switch
		{
			"divine" => " div",
			"chaos" => " c",
			_ => " ex",
		};

		if (Settings.CompactValues && value >= 1000.0)
		{
			var flooredThousands = Math.Floor((value / 100.0) + 1e-9) / 10.0;
			return flooredThousands.ToString("0.#", CultureInfo.InvariantCulture) + "k" + suffix;
		}

		return currency == "divine"
			? value.ToString("0.00", CultureInfo.InvariantCulture) + suffix
			: value.ToString("0.#", CultureInfo.InvariantCulture) + suffix;
	}

	private static Vector2 Track<TKey>(Dictionary<TKey, Tracked> dict, TKey key, Vector2 measure, int rate) where TKey : notnull
	{
		float num = Math.Clamp((float)rate / 1000f, 0.01f, 1f);
		float num2 = num * num / (2f - num);
		if (dict.TryGetValue(key, out var value))
		{
			Vector2 vector = value.Pos + value.Vel;
			Vector2 vector2 = measure - vector;
			if (vector2.LengthSquared() <= 22500f)
			{
				Vector2 vector3 = vector + vector2 * num;
				Vector2 vel = value.Vel + vector2 * num2;
				dict[key] = new Tracked(vector3, vel);
				return vector3;
			}
		}
		dict[key] = new Tracked(measure, Vector2.Zero);
		return measure;
	}

	private void RunDiagnostics()
	{
		DateTime utcNow = DateTime.UtcNow;
		if (utcNow < nextDiagUtc)
		{
			return;
		}
		nextDiagUtc = utcNow.AddMilliseconds(500.0);
		diagSamples.Clear();
		int num = 0;
		int num2 = 0;
		int num3 = 0;
		int num4 = 0;
		int num5 = 0;
		int num6 = 0;
		int num7 = 0;
		foreach (Entity value4 in Core.States.InGameStateObject.CurrentAreaInstance.AwakeEntities.Values)
		{
			num++;
			string text = value4.Path ?? string.Empty;
			if (text.Contains("WorldItem", StringComparison.Ordinal))
			{
				num2++;
			}
			if (text.StartsWith("Metadata/Items", StringComparison.Ordinal))
			{
				num3++;
			}
			if (!value4.TryGetComponent<WorldItem>(out WorldItem component) || component.ItemEntityAddress == IntPtr.Zero)
			{
				continue;
			}
			num4++;
			Item item = ReadFreshItem(component.ItemEntityAddress);
			if (item == null)
			{
				continue;
			}
			num5++;
			Rarity value = (item.TryGetComponent<Mods>(out Mods component2) ? component2.Rarity : Rarity.Normal);
			string value2 = (item.TryGetComponent<Base>(out Base component3) ? component3.BaseItemName : string.Empty);
			string value3 = (item.TryGetComponent<RenderItem>(out RenderItem component4) ? ExtractArtBasename(component4.ResourcePath) : string.Empty);
			bool flag = TryPriceItem(item, out double valueEx, out string label);
			if (flag)
			{
				num6++;
				if (valueEx < (double)Settings.MinValueEx)
				{
					num7++;
				}
			}
			if (diagSamples.Count < 20)
			{
				diagSamples.Add(flag ? $"{value} {value2} [art={value3}] -> {label} ({valueEx:0.##} ex)" : $"{value} {value2} [art={value3}] -> {PluginText.T("diagnostics.no_price", "NO PRICE")}");
			}
		}
		diagSummary = PluginText.F("diagnostics.summary.ingame", "InGame={0}  PanelOpen={1}", Core.States.GameCurrentState == GameStateTypes.InGameState, Core.States.InGameStateObject.GameUi.IsAnyLargePanelOpen) + "\n" + PluginText.F("diagnostics.summary.awake_entities", "AwakeEntities={0}", num) + "\n" + PluginText.F("diagnostics.summary.paths", "path contains 'WorldItem'={0}    path starts 'Metadata/Items'={1}", num2, num3) + "\n" + PluginText.F("diagnostics.summary.components", "WorldItem component (inner!=0)={0}    inner item read OK={1}", num4, num5) + "\n" + PluginText.F("diagnostics.summary.pricing", "priced={0}    belowFloor(<{1}ex)={2}    would draw={3}", num6, Settings.MinValueEx, num7, num6 - num7) + "\n" + PluginText.F("diagnostics.summary.price_db", "priceDB items={0}  fetching={1}", PoeNinjaPriceFetcher.LoadedItemCount, PoeNinjaPriceFetcher.IsFetching);
	}

	private void DrawDiagnosticsWindow()
	{
		ImGui.SetNextWindowSize(new Vector2(580f, 440f), ImGuiCond.FirstUseEver);
		if (ImGui.Begin(PluginText.Title("diagnostics.window_title", "LootValuePlus Diagnostics", "LootValuePlusDiagnostics"), ref Settings.DiagnosticsMode))
		{
			ImGui.TextUnformatted(diagSummary);
			ImGui.Separator();
			ImGui.TextUnformatted(PluginText.F("diagnostics.samples", "Samples ({0}):", diagSamples.Count));
			foreach (string diagSample in diagSamples)
			{
				ImGui.TextUnformatted(diagSample);
			}
		}
		ImGui.End();
	}

	private bool TryPriceItem(Item item, out double valueEx, out string label, bool includeUniqueName = true, bool reward = false, bool seer = false)
	{
		valueEx = 0.0;
		label = string.Empty;
		if (!TryGetMarketPrice(item, out PoeNinjaPrice price2, out string text3, out _, out Rarity rarity, reward, seer)) return false;
		(double Value, string Currency) displayPrice = PoeNinjaPriceFetcher.GetDisplayPrice(price2, Settings.DisplayCurrency, preservePrecision: reward);
		valueEx = PoeNinjaPriceFetcher.GetDisplayPrice(price2, 1, preservePrecision: reward).Value;
		string text5 = includeUniqueName && rarity == Rarity.Unique && Settings.RevealUnidentifiedUniques ? text3 + " — " : string.Empty;
		label = text5 + (price2.IsEstimated ? "~" : "") + FormatValue(displayPrice.Value, displayPrice.Currency, showSmallValues: reward);
		return true;
	}

	private bool TryGetMarketPrice(Item item, out PoeNinjaPrice totalPrice, out string name, out int quantity, out Rarity rarity, bool reward = false, bool seer = false)
	{
		totalPrice = null;
		name = string.Empty;
		quantity = 1;
		rarity = Rarity.Normal;
		if (item.TryGetComponent<Mods>(out Mods component))
		{
			rarity = component.Rarity;
		}
		string obj = ((!item.TryGetComponent<Base>(out Base component2)) ? string.Empty : (component2.BaseItemName?.Trim() ?? string.Empty));
		string text = (item.TryGetComponent<RenderItem>(out RenderItem component3) ? ExtractArtBasename(component3.ResourcePath) : string.Empty);
		string text2 = item.Path ?? string.Empty;
		string internalPathBasename = (text2.Contains('/') ? text2.Substring(text2.LastIndexOf('/') + 1) : text2);
		string text3 = obj;
		bool identifiedUnique = false;
		if ((rarity == Rarity.Unique || seer) && TryResolveUniqueName(text, true, out var uniqueName, strictArt: seer))
		{
			text3 = uniqueName;
			identifiedUnique = true;
		}
		// A gift's base may be shared by unrelated uniques. Never quote the generic base.
		if (seer)
		{
			if (!identifiedUnique) return false;
			rarity = Rarity.Unique;
		}
		List<string> modLines = ItemModHelper.GetModLines(item);
		PoeNinjaPrice price = reward && identifiedUnique && modLines.Count == 0
			? PoeNinjaPriceFetcher.GetNamedRewardPrice(text3)
			: PoeNinjaPriceFetcher.GetPrice(text3, modLines, seer ? null : internalPathBasename, seer ? null : text2,
				scoutText: reward && identifiedUnique ? text3 : null, itemRarity: rarity.ToString(), baseType: obj);
		if (seer && modLines.Count > 0 && price == null) price = PoeNinjaPriceFetcher.GetNamedRewardPrice(text3);
		if (price == null)
		{
			return false;
		}
		quantity = ((!item.TryGetComponent<Stack>(out Stack component4) || component4.Count <= 1) ? 1 : component4.Count);
		totalPrice = price.ForQuantity(quantity);
		name = string.IsNullOrWhiteSpace(text3) ? internalPathBasename : text3;
		return true;
	}

	private static Item? ReadFreshItem(nint itemAddress)
	{
		if (itemAddress == IntPtr.Zero)
		{
			return null;
		}
		try
		{
			return Activator.CreateInstance(typeof(Item), BindingFlags.Instance | BindingFlags.NonPublic, null, new object[1] { itemAddress }, null) as Item;
		}
		catch
		{
			return null;
		}
	}

	private static string ExtractArtBasename(string? artPath)
	{
		if (string.IsNullOrWhiteSpace(artPath))
		{
			return string.Empty;
		}
		int num = artPath.LastIndexOfAny(new char[2] { '/', '\\' });
		string text = ((num >= 0 && num < artPath.Length - 1) ? artPath.Substring(num + 1) : artPath);
		int num2 = text.LastIndexOf('.');
		if (num2 <= 0)
		{
			return text;
		}
		return text.Substring(0, num2);
	}

	private static IEnumerable<string> ArtKeyVariants(string artBasename)
	{
		if (!string.IsNullOrWhiteSpace(artBasename))
		{
			yield return artBasename;
			if (artBasename.StartsWith("The", StringComparison.OrdinalIgnoreCase) && artBasename.Length > 3)
			{
				yield return artBasename.Substring(3);
			}
			else
			{
				yield return "The" + artBasename;
			}
		}
	}
}
