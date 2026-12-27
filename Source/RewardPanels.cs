using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text.RegularExpressions;
using GameHelper;
using GameHelper.Plugin;
using GameHelper.RemoteObjects.UiElement;
using GameOffsets.Objects.UiElement;
using ImGuiNET;

namespace LootValuePlus;

public sealed partial class LootValuePlusCore
{
	private const int PanelSearchLimit = 2500;
	private const int RewardSearchLimit = 1800;
	private const int PanelSearchDepth = 12;
	private const int RitualTileItemAddressOffset = 0x4F8;
	private readonly record struct RewardNode(nint Address, nint Parent, string Id);
	private readonly record struct RuneshapeReward(nint Address, string RawText, string Name, long Amount);
	private readonly List<RuneshapeReward> runeshapeRewards = new();
	private nint runeshapePanel;
	private nint lastRewardUiRoot;
	private DateTime nextRuneshapeScanUtc;
	private DateTime nextRewardDiscoveryUtc;
	private DateTime nextRitualScanUtc;
	private DateTime nextRitualDiscoveryUtc;
	private DateTime ritualPriceSnapshotUtc;
	private nint ritualUiRoot;
	private nint observedRitualGrid;
	private MethodInfo? readUiIdMethod;
	private List<RewardNode> rewardNodes = new();

	private void UpdateRitualRewards(nint root, DateTime now)
	{
		if (root == 0)
		{
			if (ritualUiRoot != 0 || cachedRitualGridAddress != 0) ClearRitualRewards();
			return;
		}
		if (root != ritualUiRoot)
		{
			ClearRitualRewards();
			ritualUiRoot = root;
		}
		nint currentGrid = ResolveVisibleRitualGrid(root, RitualRewardGridPath);
		if (currentGrid != observedRitualGrid)
		{
			observedRitualGrid = currentGrid;
			nextRitualDiscoveryUtc = nextRewardDiscoveryUtc = DateTime.MinValue;
			nextRitualScanUtc = DateTime.MinValue;
		}
		DateTime priceSnapshot = PoeNinjaPriceFetcher.LastFetchUtc;
		if (priceSnapshot != ritualPriceSnapshotUtc)
		{
			ritualPriceSnapshotUtc = priceSnapshot;
			nextRitualScanUtc = DateTime.MinValue;
		}
		if (cachedRitualGridAddress != 0 && !PluginUiElementReflection.TryGetAbsoluteRect(cachedRitualGridAddress, out _, out _))
		{
			cachedRitualSlots.Clear();
			cachedRitualGridAddress = 0;
			nextRitualScanUtc = nextRitualDiscoveryUtc = DateTime.MinValue;
		}
		if (now < nextRitualScanUtc) return;

		ScanRitualRewards(root, currentGrid, now);
		// The board can keep the same address while its rewards are replaced during a reroll.
		int delay = cachedRitualGridAddress == 0 || ritualSlotReport.ValidItems == 0
			|| ritualSlotReport.RejectedCandidates > 0 ? 100 : Math.Clamp(Settings.SlotRescanIntervalMs, 100, 250);
		nextRitualScanUtc = now.AddMilliseconds(delay);
	}

	private void ClearRitualRewards()
	{
		cachedRitualSlots.Clear();
		cachedRitualGridAddress = observedRitualGrid = ritualUiRoot = 0;
		nextRitualScanUtc = nextRitualDiscoveryUtc = DateTime.MinValue;
		ritualPriceSnapshotUtc = DateTime.MinValue;
		ritualSlotReport = new SlotScanReport(0);
	}

	private nint ReadSlotPointer(nint element, int offset) =>
		element != 0 && readIntPtrMethod?.Invoke(handleObj, new object[] { element + offset }) is nint pointer ? pointer : 0;

	private nint ResolveVisibleRitualGrid(nint root, IReadOnlyList<int> path)
	{
		nint grid = ResolveUiPath(root, path);
		return IsVisibleRitualGrid(grid) ? grid : 0;
	}

	private bool IsVisibleRitualGrid(nint grid) => grid != 0
		&& TryGetVisibleChildren(grid, out nint[] children) && children.Length is >= 1 and <= 32
		&& PluginUiElementReflection.TryGetAbsoluteRect(grid, out _, out _);

	private void ScanRitualRewards(nint root, nint currentGrid, DateTime now)
	{
		nint previousGrid = cachedRitualGridAddress;
		ritualSlotReport = new SlotScanReport(0);

		// Prefer the current official grid even when discovery would find another visible item panel.
		if (TryScanRitualGrid(currentGrid, allowKnownEmpty: currentGrid == previousGrid)) return;
		if (previousGrid != currentGrid && IsDescendantOf(previousGrid, root)
			&& TryScanRitualGrid(previousGrid, allowKnownEmpty: currentGrid == 0)) return;
		nint legacyGrid = ResolveVisibleRitualGrid(root, LegacyRitualRewardGridPath);
		if (legacyGrid != currentGrid && legacyGrid != previousGrid && HasDirectRitualItems(legacyGrid)
			&& TryScanRitualGrid(legacyGrid, allowKnownEmpty: false)) return;

		if (now >= nextRitualDiscoveryUtc)
		{
			nextRitualDiscoveryUtc = now.AddMilliseconds(750);
			// The title may identify the containing window, so find an actual reward grid below it.
			var candidates = new HashSet<nint>();
			foreach (nint panel in FindRewardPanels(root, runeshape: false).Take(12))
			{
				foreach (RewardNode node in ReadRewardTree(panel, 450, readIds: false))
					if (node.Address != currentGrid && node.Address != previousGrid && node.Address != legacyGrid
						&& candidates.Add(node.Address) && HasDirectRitualItems(node.Address)
						&& TryScanRitualGrid(node.Address, allowKnownEmpty: false)) return;
			}
		}
		cachedRitualSlots.Clear();
		cachedRitualGridAddress = 0;
	}

	private bool HasDirectRitualItems(nint grid)
	{
		if (!IsVisibleRitualGrid(grid) || !TryGetVisibleChildren(grid, out nint[] children)) return false;
		return children.Any(child => TryReadRitualItemPointer(child, out _, out _));
	}

	private bool TryReadRitualItemPointer(nint element, out nint item, out int offset)
	{
		offset = UiElementItemAddressOffset;
		item = ReadSlotPointer(element, offset);
		if (item != 0 && PluginUiElementReflection.TryValidateItemAddress(item, out _, out _)) return true;
		offset = RitualTileItemAddressOffset;
		item = ReadSlotPointer(element, offset);
		return item != 0 && PluginUiElementReflection.TryValidateItemAddress(item, out _, out _);
	}

	private bool IsDescendantOf(nint address, nint root)
	{
		for (int depth = 0; address != 0 && depth < 32; depth++)
		{
			if (address == root) return true;
			if (readUiOffsetMethod?.Invoke(handleObj, new object[] { address }) is not UiElementBaseOffset element
				|| element.Self != address || !UiElementBaseFuncs.IsVisibleChecker(element.Flags)) return false;
			address = element.ParentPtr;
		}
		return false;
	}

	private bool TryScanRitualGrid(nint panel, bool allowKnownEmpty)
	{
		if (!IsVisibleRitualGrid(panel) || !PluginUiElementReflection.TryGetAbsoluteRect(panel, out Vector2 position, out Vector2 size))
		{
			return false;
		}
		var slots = ScanItemSlots(panel, position, size, out SlotScanReport report, applyMinimum: false,
			itemAddressOffset: UiElementItemAddressOffset, fallbackItemAddressOffset: RitualTileItemAddressOffset);
		if (report.VisitedElements > ritualSlotReport.VisitedElements)
		{
			ritualSlotReport = report;
		}
		if (report.ValidItems == 0 && !allowKnownEmpty)
		{
			return false;
		}
		if (panel == cachedRitualGridAddress)
		{
			// Recover a tile skipped by a transient tree read, by re-reading its current item and price.
			// No old price text is carried across a replaced item or a market data refresh.
			foreach (SlotInfo previous in cachedRitualSlots)
			{
				if (slots.Any(slot => slot.ElementAddress == previous.ElementAddress)
					|| previous.ElementAddress == 0 || previous.RectAddress == 0
					|| !IsDescendantOf(previous.ElementAddress, panel)
					|| !TryReadRitualItemPointer(previous.ElementAddress, out nint itemAddress, out int offset)
					|| slots.Any(slot => slot.ItemAddress == itemAddress)
					|| !PluginUiElementReflection.TryGetAbsoluteRect(previous.RectAddress, out Vector2 tilePos, out Vector2 tileSize)) continue;
				Vector2 center = tilePos + tileSize / 2;
				if (center.X < position.X || center.X > position.X + size.X || center.Y < position.Y || center.Y > position.Y + size.Y) continue;
				var item = ReadFreshItem(itemAddress);
				if (item == null || !TryPriceItem(item, out _, out string label, includeUniqueName: false, reward: true)) continue;
				slots.Add(new SlotInfo(itemAddress, tilePos, tileSize, label, previous.Scroll, previous.ElementAddress, offset, previous.RectAddress));
			}
			report.ValidItems = Math.Max(report.ValidItems, slots.Count);
			report.PricedCandidates = report.VisibleSlots = slots.Count;
		}
		cachedRitualGridAddress = panel;
		cachedRitualSlots = slots;
		ritualSlotReport = report;
		return true;
	}

	private void DrawRuneshapePrices()
	{
		nint root = Core.States.InGameStateObject.GameUi.Address;
		if (root == 0 || !EnsureReflection() || PoeNinjaPriceFetcher.LoadedItemCount == 0)
		{
			ClearRuneshapePrices();
			return;
		}

		DateTime now = DateTime.UtcNow;
		if (root != lastRewardUiRoot || now >= nextRuneshapeScanUtc)
		{
			nextRuneshapeScanUtc = now.AddMilliseconds(Math.Clamp(Settings.SlotRescanIntervalMs, 100, 2000));
			ScanRuneshapeRewards(root);
		}
		if (runeshapePanel == 0 || !PluginUiElementReflection.TryGetAbsoluteRect(runeshapePanel, out Vector2 panelPos, out Vector2 panelSize))
		{
			return;
		}

		ImDrawListPtr drawList = ImGui.GetBackgroundDrawList();
		ImFontPtr font = ImGui.GetFont();
		drawList.PushClipRect(panelPos, panelPos + panelSize, true);
		var drawnLines = new List<Vector2>();
		foreach (RuneshapeReward reward in runeshapeRewards)
		{
			if (!PluginUiElementReflection.TryGetAbsoluteRect(reward.Address, out Vector2 position, out Vector2 size)
				|| !string.Equals(UiElementBase.ReadLabelText(reward.Address), reward.RawText, StringComparison.Ordinal)
				|| !TryPriceNamedStack(reward.Name, reward.Amount, out string price, out uint color, out bool highlight, applyMinimum: false))
			{
				continue;
			}
			Vector2 center = position + size / 2;
			if (center.X < panelPos.X || center.X > panelPos.X + panelSize.X
				|| center.Y < panelPos.Y || center.Y > panelPos.Y + panelSize.Y
				|| drawnLines.Any(other => Vector2.DistanceSquared(other, position) < 16))
			{
				continue;
			}

			float fontSize = highlight ? Settings.HighlightFontSize : Settings.FontSize;
			float width = ImGui.CalcTextSize(price).X * fontSize / ImGui.GetFontSize();
			float right = panelPos.X + panelSize.X - width - 8;
			float x = Math.Clamp(position.X + size.X + 8, panelPos.X, Math.Max(panelPos.X, right));
			float y = center.Y - fontSize / 2;
			DrawValueLabel(drawList, font, ImGui.GetFontSize(), new Vector2(x, y), price, color, highlight);
			drawnLines.Add(position);
		}
		drawList.PopClipRect();
	}

	private void ScanRuneshapeRewards(nint root)
	{
		runeshapeRewards.Clear();
		runeshapePanel = 0;
		foreach (nint panel in FindRewardPanels(root, runeshape: true))
		{
			if (!PluginUiElementReflection.TryGetAbsoluteRect(panel, out _, out _))
			{
				continue;
			}
			foreach (RewardNode node in ReadRewardTree(panel, RewardSearchLimit, readIds: false))
			{
				string rawText = UiElementBase.ReadLabelText(node.Address);
				if (TryParseRuneshapeReward(rawText, out string name, out long amount)
					&& PoeNinjaPriceFetcher.GetNamedRewardPrice(name) != null)
				{
					runeshapeRewards.Add(new RuneshapeReward(node.Address, rawText, name, amount));
				}
			}
			if (runeshapeRewards.Count != 0)
			{
				runeshapePanel = panel;
				return;
			}
		}
	}

	private void ClearRuneshapePrices()
	{
		runeshapePanel = 0;
		runeshapeRewards.Clear();
		nextRuneshapeScanUtc = DateTime.MinValue;
	}

	private void RefreshRewardNodes(nint root)
	{
		DateTime now = DateTime.UtcNow;
		if (root != lastRewardUiRoot || now >= nextRewardDiscoveryUtc)
		{
			lastRewardUiRoot = root;
			nextRewardDiscoveryUtc = now.AddMilliseconds(Math.Clamp(Settings.SlotRescanIntervalMs, 100, 2000));
			rewardNodes = ReadRewardTree(root, PanelSearchLimit, readIds: true).ToList();
		}
	}

	private IEnumerable<nint> FindRewardPanels(nint root, bool runeshape)
	{
		RefreshRewardNodes(root);
		var byAddress = rewardNodes.ToDictionary(node => node.Address);
		var yielded = new HashSet<nint>();
		foreach (RewardNode node in rewardNodes)
		{
			if (node.Address == root)
			{
				continue;
			}
			if (IsRewardPanelId(node.Id, runeshape) && yielded.Add(node.Address))
			{
				yield return node.Address;
			}

			string title = CleanRewardText(UiElementBase.ReadLabelText(node.Address));
			if (!IsRewardPanelTitle(title, runeshape))
			{
				continue;
			}
			nint parent = node.Parent;
			for (int level = 0; level < 8 && parent != root && byAddress.TryGetValue(parent, out RewardNode ancestor); level++)
			{
				if (yielded.Add(parent))
				{
					yield return parent;
				}
				parent = ancestor.Parent;
			}
		}
	}

	private IEnumerable<RewardNode> ReadRewardTree(nint root, int limit, bool readIds)
	{
		var pending = new Queue<(nint Address, nint Parent, int Depth)>();
		var visited = new HashSet<nint>();
		pending.Enqueue((root, 0, 0));
		while (pending.TryDequeue(out var node) && visited.Count < limit)
		{
			if (node.Address == 0 || !visited.Add(node.Address)
				|| readUiOffsetMethod?.Invoke(handleObj, new object[] { node.Address }) is not UiElementBaseOffset data
				|| (data.Self != 0 && data.Self != node.Address)
				|| (node.Depth != 0 && !UiElementBaseFuncs.IsVisibleChecker(data.Flags)))
			{
				continue;
			}

			string id = string.Empty;
			if (readIds && data.StringIdPtr.Length is > 0 and <= 160 && data.StringIdPtr.Capacity >= data.StringIdPtr.Length)
			{
				readUiIdMethod ??= handleObj?.GetType().GetMethod("ReadStdWString", BindingFlags.Instance | BindingFlags.NonPublic);
				id = readUiIdMethod?.Invoke(handleObj, new object[] { data.StringIdPtr }) as string ?? string.Empty;
			}
			yield return new RewardNode(node.Address, node.Parent, id);
			if (node.Depth >= PanelSearchDepth
				|| readStdVectorMethod?.Invoke(handleObj, new object[] { data.ChildrensPtr }) is not nint[] children)
			{
				continue;
			}
			foreach (nint child in children)
			{
				pending.Enqueue((child, node.Address, node.Depth + 1));
			}
		}
	}

	private static bool IsRewardPanelId(string id, bool runeshape)
	{
		string key = PanelIdCharacters.Replace(id, "").ToLowerInvariant();
		return runeshape
			? (key.Contains("runeshape") && (key.Contains("combination") || key.Contains("recipe") || key.Contains("list") || key.Contains("tome")))
				|| key.Contains("expeditiontome") || key.Contains("expedition2tome")
			: key.Contains("ritual") && (key.Contains("reward") || key.Contains("favour") || key.Contains("favor"));
	}

	private static bool IsRewardPanelTitle(string title, bool runeshape) => runeshape
		? title.Equals("Runeshape Combinations", StringComparison.OrdinalIgnoreCase)
			|| title.Equals("Available Runeshapes", StringComparison.OrdinalIgnoreCase)
			|| title.Equals("Runeshape Tome", StringComparison.OrdinalIgnoreCase)
			|| title.Equals("Runeshape Recipes", StringComparison.OrdinalIgnoreCase)
		: title.Equals("Ritual Rewards", StringComparison.OrdinalIgnoreCase)
			|| title.Equals("Ritual Favours", StringComparison.OrdinalIgnoreCase)
			|| title.Equals("Ritual Favors", StringComparison.OrdinalIgnoreCase)
			|| title.Equals("Favours", StringComparison.OrdinalIgnoreCase)
			|| title.Equals("Favors", StringComparison.OrdinalIgnoreCase)
			|| title.Contains("rituals remaining", StringComparison.OrdinalIgnoreCase)
			|| title.Contains("tribute to the king", StringComparison.OrdinalIgnoreCase);

	private static readonly Regex PanelIdCharacters = new("[^A-Za-z0-9]", RegexOptions.Compiled);
	private static readonly Regex RewardMarkup = new(@"</?[^<>\r\n]+>", RegexOptions.Compiled);
	private static readonly Regex StackSize = new(
		@"^(?:(?<count>[0-9]{1,6})(?:\s*[x×]\s*|\s+)(?<name>.+?)|[x×](?<count>[0-9]{1,6})\s+(?<name>.+?)|(?<name>.+?)\s*[x×]\s*(?<count>[0-9]{1,6}))$",
		RegexOptions.Compiled | RegexOptions.IgnoreCase);

	private static string CleanRewardText(string text) => RewardMarkup.Replace(text, "").Trim();

	internal static bool TryParseRuneshapeReward(string rawText, out string name, out long amount)
	{
		name = string.Empty;
		amount = 1;
		if (string.IsNullOrWhiteSpace(rawText) || rawText.Length > 200)
		{
			return false;
		}
		string text = CleanRewardText(rawText);
		if (text.StartsWith("Reward:", StringComparison.OrdinalIgnoreCase))
		{
			text = text["Reward:".Length..].Trim();
		}
		if (text.Length == 0 || text.IndexOfAny(new[] { '\r', '\n' }) >= 0)
		{
			return false;
		}
		Match stack = StackSize.Match(text);
		if (stack.Success)
		{
			if (!long.TryParse(stack.Groups["count"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out amount) || amount == 0)
			{
				return false;
			}
			text = stack.Groups["name"].Value.Trim();
		}
		name = text;
		return name.Any(char.IsLetter);
	}
}
