using System;
using System.Numerics;
using GameHelper.Plugin;

namespace LootValuePlus;

public sealed class LootValuePlusSettings : IPSettings
{
	public bool ShowOverlay = true;

	public bool ShowStashOverlay = true;

	public bool ShowShopOverlay = true;
	public bool ShowWarSpoilsOverlay = true;

	public bool ShowSeerOverlay = true;

	public bool CompactValues = true;

	public float MinStashTotalEx;

	public bool ShowInventoryOverlay;
	public ValueSummarySettings StashSummary = new() { XPercent = ValueSummarySettings.DefaultStashX };
	public ValueSummarySettings InventorySummary = new() { XPercent = ValueSummarySettings.DefaultBackpackX };

	public bool ShowRitualOverlay = true;

	public bool ShowRuneshapeOverlay = true;

	public bool ShowCurrencyExchangeOverlay = true;

	public bool HideWhenGameInBackground = true;

	public bool HideSlotPricesOnHover = true;

	public bool ShowSlotDebugInfo;

	public bool AnchorToLootTags = true;

	public int PriceSource = PoeNinjaPriceFetcher.SourcePoe2Scout;
	public int? DefaultsMigrationVersion;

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

	internal bool MigrateValueSummaryDefaults()
	{
		if (DefaultsMigrationVersion >= 1) return false;
		PriceSource = PoeNinjaPriceFetcher.SourcePoe2Scout;
		StashSummary ??= new ValueSummarySettings { XPercent = ValueSummarySettings.DefaultStashX };
		InventorySummary ??= new ValueSummarySettings { XPercent = ValueSummarySettings.DefaultBackpackX };
		if (!InventorySummary.HorizontalPixels && Math.Abs(InventorySummary.XPercent - 51f) < .001f)
			InventorySummary.XPercent = ValueSummarySettings.DefaultBackpackX;
		foreach (var summary in new[] { StashSummary, InventorySummary })
			if (Math.Abs(summary.Background.W - .91f) < .001f) summary.Background.W = ValueSummarySettings.DefaultBackgroundAlpha / 255f;
		DefaultsMigrationVersion = 1;
		return true;
	}
}

public enum SummaryVisibilityMode
{
	Always,
	Toggle,
	Hold
}

public sealed class ValueSummarySettings
{
	internal const float DefaultStashX = 34.6f;
	internal const float DefaultBackpackX = 50.6f;
	internal const float DefaultY = 72f;
	internal const int DefaultBackgroundAlpha = 169;
	public bool Enabled = true;
	public SummaryVisibilityMode VisibilityMode = SummaryVisibilityMode.Always;
	public int VisibilityKey;
	public bool ShowBackground = true;
	public bool ShowExalted = true;
	public bool ShowChaos = true;
	public bool ShowDivine = true;
	public bool ShowCounts = true;
	public bool ShowQuantity = true;
	public int TopCount = 4;
	public int TopCurrency = 1;
	public int RefreshMs = 500;
	public float XPercent;
	public float YPercent = DefaultY;
	public bool HorizontalPixels;
	public bool VerticalPixels;
	public float XPixels;
	public float YPixels;
	public float Width = 285;
	public float FontScale = 1;
	public float Padding = 10;
	public Vector4 Background = new(.035f, .045f, .055f, DefaultBackgroundAlpha / 255f);
	public Vector4 Text = new(.94f, .94f, .94f, 1f);
	public Vector4 Accent = new(1f, .8f, .4f, 1f);

	internal static float ResolveAxis(bool pixels, float pixelValue, float percent, float screenSize, float panelSize)
	{
		float position = pixels ? pixelValue : percent * screenSize / 100f;
		return Math.Clamp(float.IsFinite(position) ? position : 0, 0, Math.Max(0, screenSize - panelSize));
	}
}
