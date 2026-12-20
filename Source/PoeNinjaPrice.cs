namespace LootValuePlus;

public class PoeNinjaPrice
{
	public double Price { get; set; }

	public double PriceChaos { get; set; }
	internal bool IsEstimated { get; init; }

	internal double ChaosPerExalted { get; init; }

	internal double ChaosPerDivine { get; init; }

	internal PoeNinjaPrice ForQuantity(long quantity) => new()
	{
		Price = Price * quantity,
		PriceChaos = PriceChaos * quantity,
		IsEstimated = IsEstimated,
		ChaosPerExalted = ChaosPerExalted,
		ChaosPerDivine = ChaosPerDivine
	};

	public string Currency { get; set; } = "ex";

	public double? MaxVolumeRate { get; set; }

	public string MaxVolumeCurrency { get; set; } = string.Empty;

	public double? TotalChange { get; set; }

	public double? Volume { get; set; }

	public string ExchangeRateDisplay { get; set; } = string.Empty;

	public string ChangePercentDisplay { get; set; } = string.Empty;

	public string VolumeDisplay { get; set; } = string.Empty;
}
