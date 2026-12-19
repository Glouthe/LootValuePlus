using System.Numerics;
using GameHelper.Plugin;

namespace LootValuePlus;

public sealed class LootValuePlusSettings : IPSettings
{
	public bool ShowOverlay = true;

	public bool ShowStashOverlay = true;

	public bool ShowInventoryOverlay;
	public ValueSummarySettings StashSummary = new() { XPercent = 34.6f, YPercent = 72f };
	public ValueSummarySettings InventorySummary = new() { XPercent = 51f, YPercent = 72f };

	public bool ShowRitualOverlay = true;

	public bool ShowRuneshapeOverlay = true;

	public bool ShowCurrencyExchangeOverlay = true;

	public bool HideWhenGameInBackground = true;

	public bool HideSlotPricesOnHover = true;

	public bool ShowSlotDebugInfo;

	public bool AnchorToLootTags = true;

	public int PriceSource = 1;

	internal const string DefaultLeague = "Conquerors of Wraeclast";

	public string League = "Conquerors of Wraeclast";

	public int? LeagueMigrationVersion;

	public int RefreshIntervalMin = 5;

	public int DisplayCurrency = 1;

	public float MinValueEx = 1f;

	public float HighlightMinEx = 10f;

	public bool RevealUnidentifiedUniques = true;

	public bool DiagnosticsMode;

	public float FontSize = 16f;

	public float HighlightFontSize = 22f;

	public bool HighlightBold = true;

	public float OffsetY = -10f;

	public float SlotFontScale = 1f;

	public float SlotOffsetX = 5f;

	public float SlotOffsetY = -5f;

	public bool InterpolatePosition = true;

	public int InterpolationRate = 110;

	public int RescanIntervalMs = 200;

	public int SlotRescanIntervalMs = 750;

	public Vector4 TextColor = new Vector4(1f, 235f / 255f, 140f / 255f, 1f);

	public Vector4 HighlightColor = new Vector4(0.4f, 1f, 0.4f, 1f);
}

public sealed class ValueSummarySettings
{
	public bool Enabled = true;
	public bool ShowExalted = true;
	public bool ShowChaos = true;
	public bool ShowDivine = true;
	public bool ShowCounts = true;
	public bool ShowQuantity = true;
	public int TopCount = 4;
	public int TopCurrency = 1;
	public int RefreshMs = 500;
	public float XPercent;
	public float YPercent = 72;
	public float Width = 285;
	public float FontScale = 1;
	public float Padding = 10;
	public Vector4 Background = new(.035f, .045f, .055f, .91f);
	public Vector4 Text = new(.94f, .94f, .94f, 1f);
	public Vector4 Accent = new(1f, .8f, .4f, 1f);
}
