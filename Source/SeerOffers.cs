using System;
using System.Collections.Generic;
using System.Linq;
using GameHelper.Plugin;
using GameHelper.RemoteObjects.UiElement;

namespace LootValuePlus;

public sealed partial class LootValuePlusCore
{
	private List<SlotInfo> cachedSeerSlots = new();
	private SlotScanReport seerReport = new(0);
	private nint seerPanel, seerRoot, seerLeft, seerRight, seerShop;
	private DateTime nextSeerScanUtc, seerPriceTime;
	private string seerStatus = "Waiting for gifts";

	private void ClearSeerOffers()
	{
		cachedSeerSlots.Clear();
		seerReport = new(0);
		seerPanel = seerRoot = seerLeft = seerRight = seerShop = 0;
		nextSeerScanUtc = DateTime.MinValue;
		seerStatus = "Waiting for gifts";
	}

	private void UpdateSeerOffers(nint root, nint left, nint right, nint shop)
	{
		if (!Settings.ShowSeerOverlay && !Settings.ShowSlotDebugInfo)
		{
			if (seerRoot != 0) ClearSeerOffers();
			return;
		}

		if (root == 0)
		{
			ClearSeerOffers();
			return;
		}
		var now = DateTime.UtcNow;
		var prices = PoeNinjaPriceFetcher.LastFetchUtc;
		if (seerRoot != root || seerLeft != left || seerRight != right || seerShop != shop || seerPriceTime != prices)
		{
			nextSeerScanUtc = DateTime.MinValue;
			seerRoot = root;
			seerLeft = left;
			seerRight = right;
			seerShop = shop;
			seerPriceTime = prices;
		}
		if (seerPanel != 0 && (!TryGetVisibleChildren(seerPanel, out _)
			|| (seerPanel != left && seerPanel != right && seerPanel != shop && !IsDescendantOf(seerPanel, root))))
		{
			cachedSeerSlots.Clear();
			seerPanel = 0;
			nextSeerScanUtc = DateTime.MinValue;
		}
		if (now < nextSeerScanUtc) return;

		cachedSeerSlots.Clear();
		seerPanel = 0;
		seerReport = new(0);
		seerStatus = "Waiting for gifts";
		nextSeerScanUtc = now.AddMilliseconds(Math.Clamp(Settings.SlotRescanIntervalMs, 250, 1000));

		// The Take Gift window may use the vendor grid or its own nested reward panel.
		// Exclude ordinary containers even when a stash tab happens to contain only uniques.
		foreach (var panel in new[] { left, right })
		{
			if (panel == 0 || !TryGetVisibleChildren(panel, out _)) continue;
			var nodes = ReadRewardTree(panel, 360, readIds: true).ToList();
			if (nodes.Any(node => SeerPanelMatcher.IsContainer(node.Id))) continue;
			if (nodes.Any(IsSeerHeading))
			{
				if (ScanSeerPanel(panel, true)) return;
				continue;
			}
			if (shop == 0 && nodes.Any(node => SeerPanelMatcher.IsVendor(node.Id)) && ScanSeerPanel(panel, false)) return;
		}

		if (shop != 0 && ScanSeerPanel(shop, false)) return;

		// Share discovery with Ritual and Runeshape for standalone windows outside the two side panels.
		RefreshRewardNodes(root);
		HashSet<nint>? checkedPanels = null;
		foreach (var node in rewardNodes)
		{
			if (node.Address == root || node.Address == left || node.Address == right || node.Address == shop) continue;
			bool named = SeerPanelMatcher.IsSeerId(node.Id)
				|| (SeerPanelMatcher.IsHeadingId(node.Id) && IsSeerHeading(node));
			if (!named && !SeerPanelMatcher.IsVendor(node.Id)) continue;
			if (shop != 0 && !named) continue;
			if ((left != 0 && IsDescendantOf(node.Address, left)) || (right != 0 && IsDescendantOf(node.Address, right))) continue;
			checkedPanels ??= new HashSet<nint> { root, left, right, shop };
			// In a standalone window the title and the gift grid may be siblings.
			nint candidate = node.Address;
			for (int depth = 0; candidate != 0 && candidate != root && depth < (named ? 6 : 1); depth++)
			{
				if (!checkedPanels.Add(candidate)) break;
				if (!IsDescendantOf(candidate, root)) break;
				if (ScanSeerPanel(candidate, named)) return;
				var parent = rewardNodes.FirstOrDefault(entry => entry.Address == candidate).Parent;
				if (parent == 0 || parent == left || parent == right || parent == shop) break;
				candidate = parent;
			}
		}
	}

	private static bool IsSeerHeading(RewardNode node)
	{
		if (SeerPanelMatcher.IsSeerId(node.Id)) return true;
		string title = UiElementBase.ReadLabelText(node.Address);
		return title is { Length: > 0 and <= 120 } && SeerPanelMatcher.IsTitle(CleanRewardText(title));
	}

	private bool ScanSeerPanel(nint panel, bool named)
	{
		if (!PluginUiElementReflection.TryGetAbsoluteRect(panel, out var position, out var size) ||
			size.X < 20 || size.Y < 20) return false;

		var slots = ScanItemSlots(panel, position, size, out var report, applyMinimum: false,
			fallbackItemAddressOffset: RitualTileItemAddressOffset, seer: true);
		if (named || (report.ValidItems > 0 && seerReport.PanelAddress == 0))
		{
			seerReport = report;
			seerStatus = named ? "Gift window detected" : "Checking vendor grid";
		}
		if (!SeerPanelMatcher.Accept(named, report.ValidItems, report.UniqueOffers)) return false;
		seerStatus = named ? "Gift window" : "Unique vendor offers";
		seerPanel = panel;
		cachedSeerSlots = slots;
		seerReport = report;
		nextSeerScanUtc = DateTime.UtcNow.AddMilliseconds(Math.Clamp(Settings.SlotRescanIntervalMs, 100, 350));
		return true;
	}
}

internal static class SeerPanelMatcher
{
	internal static bool IsSeerId(string id) =>
		id.Contains("NamelessSeer", StringComparison.OrdinalIgnoreCase)
		|| id.Contains("NamelessVendor", StringComparison.OrdinalIgnoreCase)
		|| id.Contains("Nameless_Seer", StringComparison.OrdinalIgnoreCase)
		|| id.Contains("UniqueItemVendor", StringComparison.OrdinalIgnoreCase)
		|| id.Contains("SeerReward", StringComparison.OrdinalIgnoreCase);

	internal static bool IsHeadingId(string id) =>
		id.Contains("title", StringComparison.OrdinalIgnoreCase)
		|| id.Contains("heading", StringComparison.OrdinalIgnoreCase)
		|| id.Contains("header", StringComparison.OrdinalIgnoreCase);

	internal static bool IsTitle(string title) =>
		title.Equals("Nameless Seer", StringComparison.OrdinalIgnoreCase)
		|| title.Equals("The Nameless Seer", StringComparison.OrdinalIgnoreCase)
		|| title.Equals("Take Gift", StringComparison.OrdinalIgnoreCase)
		|| title.Equals("Choose a Unique Item", StringComparison.OrdinalIgnoreCase);

	internal static bool IsVendor(string id) => id.Contains("vendor", StringComparison.OrdinalIgnoreCase)
		|| id.Contains("purchase", StringComparison.OrdinalIgnoreCase)
		|| id.Contains("shop", StringComparison.OrdinalIgnoreCase);

	internal static bool IsContainer(string id) => id.Contains("stash", StringComparison.OrdinalIgnoreCase)
		|| id.Equals("InventoryPanel", StringComparison.OrdinalIgnoreCase)
		|| id.Equals("InventoryWindow", StringComparison.OrdinalIgnoreCase)
		|| id.Equals("MainInventory", StringComparison.OrdinalIgnoreCase)
		|| id.Equals("TradeWindow", StringComparison.OrdinalIgnoreCase);

	internal static bool Accept(bool named, int valid, int unique) => valid > 0 &&
		(named || (unique >= 2 && valid == unique));
}
