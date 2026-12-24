using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using GameHelper;
using GameHelper.Plugin;
using GameHelper.RemoteEnums;
using GameHelper.RemoteObjects.States.InGameStateObjects;
using GameHelper.RemoteObjects.UiElement;
using GameOffsets.Natives;
using GameOffsets.Objects.States.InGameState;
using ImGuiNET;

namespace LootValuePlus;

public sealed partial class LootValuePlusCore
{
	private sealed record ValuedStack(string Name, int Quantity, double Chaos, bool Estimated);
	private sealed record ContainerValue(int Count, ValuedStack[] Items, string Source)
	{
		internal double TotalChaos => Items.Sum(item => item.Chaos);
	}
	private readonly SummaryHotkey stashHotkey = new();
	private readonly SummaryHotkey backpackHotkey = new();
	private ContainerValue? stashValue, inventoryValue;
	private DateTime nextStashValue, nextInventoryValue, summaryPriceTime;
	private nint summaryLeft, summaryRight, summaryArea;
	private object? summaryHandle;
	private MethodInfo? summaryReadMethod, summaryVectorMethod;
	private delegate bool SummaryRead<T>(nint address, out T value) where T : unmanaged;
	private readonly Dictionary<Type, Delegate> summaryReaders = new();
	private readonly Dictionary<Type, Delegate> summaryVectors = new();
	private void ClearValueSummaries()
	{
		stashHotkey.Reset();
		backpackHotkey.Reset();
		stashValue = inventoryValue = null;
		summaryLeft = summaryRight = summaryArea = 0;
		nextStashValue = nextInventoryValue = DateTime.MinValue;
		summaryPriceTime = DateTime.MinValue;
		summaryHandle = null;
		summaryReaders.Clear(); summaryVectors.Clear();
	}

	private void DrawValueSummarySettings()
	{
		Settings.StashSummary ??= new ValueSummarySettings { XPercent = ValueSummarySettings.DefaultStashX };
		Settings.InventorySummary ??= new ValueSummarySettings { XPercent = ValueSummarySettings.DefaultBackpackX };
		if (!ImGui.TreeNode("Container value summaries##LootValuePlus")) return;
		ImGui.InputFloat(PluginText.Label("settings.min_stash_total", "Minimum stash tab total (ex)", "LootValuePlusMinStashTotal"), ref Settings.MinStashTotalEx, 1, 100, "%.2f");
		Settings.MinStashTotalEx = Math.Max(0, Settings.MinStashTotalEx);
		DrawSummarySettings("Active stash tab", Settings.StashSummary, ValueSummarySettings.DefaultStashX);
		DrawSummarySettings("Backpack", Settings.InventorySummary, ValueSummarySettings.DefaultBackpackX);
		ImGui.TreePop();
	}

	private string summaryKeyFilter = string.Empty;

	private void DrawSummarySettings(string title, ValueSummarySettings settings, float defaultX)
	{
		ImGui.PushID(title);
		ImGui.Checkbox("Enable " + title, ref settings.Enabled);
		int mode = (int)settings.VisibilityMode;
		if (ImGui.Combo("Show panel", ref mode, SummaryHotkey.Modes, SummaryHotkey.Modes.Length))
			settings.VisibilityMode = (SummaryVisibilityMode)mode;
		if (settings.VisibilityMode != SummaryVisibilityMode.Always)
		{
			if (ImGui.BeginCombo("Keybind", SummaryHotkey.KeyName(settings.VisibilityKey)))
			{
				if (ImGui.IsWindowAppearing()) summaryKeyFilter = string.Empty;
				ImGui.SetNextItemWidth(-1);
				ImGui.InputTextWithHint("##filter", "Search keys", ref summaryKeyFilter, 48);
				foreach (var (code, label) in SummaryHotkey.Options)
				{
					if (!label.Contains(summaryKeyFilter, StringComparison.OrdinalIgnoreCase)) continue;
					if (ImGui.Selectable(label, settings.VisibilityKey == code)) settings.VisibilityKey = code;
				}
				ImGui.EndCombo();
			}
			if (settings.VisibilityKey == 0) ImGui.TextDisabled("Select a key to show this panel.");
		}
		if (ImGui.TreeNode("Customize##summary"))
		{
			ImGui.Checkbox("Exalted", ref settings.ShowExalted);
			ImGui.SameLine(); ImGui.Checkbox("Chaos", ref settings.ShowChaos);
			ImGui.SameLine(); ImGui.Checkbox("Divine", ref settings.ShowDivine);
			ImGui.Checkbox("Show priced / total items", ref settings.ShowCounts);
			ImGui.Checkbox("Show stack quantities", ref settings.ShowQuantity);
			ImGui.SliderInt("Top items", ref settings.TopCount, 0, 20);
			ImGui.Combo("Top item currency", ref settings.TopCurrency, new[] { "Divine", "Exalted", "Chaos" }, 3);
			Vector2 screen = ImGui.GetIO().DisplaySize;
			DrawPositionAxis("Horizontal", ref settings.HorizontalPixels, ref settings.XPercent, ref settings.XPixels, screen.X);
			DrawPositionAxis("Vertical", ref settings.VerticalPixels, ref settings.YPercent, ref settings.YPixels, screen.Y);
			ImGui.SliderFloat("Panel width", ref settings.Width, 180, 550);
			ImGui.SliderFloat("Font scale", ref settings.FontScale, .7f, 1.7f);
			ImGui.SliderFloat("Padding", ref settings.Padding, 4, 24);
			ImGui.SliderInt("Refresh interval (ms)", ref settings.RefreshMs, 200, 3000);
			ImGui.Checkbox("Show background and border", ref settings.ShowBackground);
			if (settings.ShowBackground)
			{
				Vector3 rgb = new(settings.Background.X, settings.Background.Y, settings.Background.Z);
				if (ImGui.ColorEdit3("Background color", ref rgb)) settings.Background = new Vector4(rgb, settings.Background.W);
				int opacity = (int)MathF.Round(Math.Clamp(settings.Background.W, 0, 1) * 255);
				if (ImGui.SliderInt("Background alpha (0–255)", ref opacity, 0, 255)) settings.Background.W = opacity / 255f;
			}
			ImGui.ColorEdit4("Text", ref settings.Text);
			ImGui.ColorEdit4("Accent", ref settings.Accent);
			if (ImGui.Button("Reset position"))
			{
				settings.HorizontalPixels = settings.VerticalPixels = false;
				settings.XPercent = defaultX;
				settings.YPercent = ValueSummarySettings.DefaultY;
			}
			ImGui.TreePop();
		}
		ImGui.PopID();
	}

	private static void DrawPositionAxis(string title, ref bool usePixels, ref float percent, ref float pixels, float screenSize)
	{
		ImGui.PushID(title);
		int unit = usePixels ? 1 : 0;
		if (ImGui.Combo(title + " units", ref unit, new[] { "Percent (%)", "Pixels (px)" }, 2))
		{
			if (screenSize > 0)
			{
				if (unit == 1) pixels = percent * screenSize / 100f;
				else percent = Math.Clamp(pixels * 100f / screenSize, 0, 100);
			}
			usePixels = unit == 1;
		}
		if (usePixels) ImGui.SliderFloat(title + " position (px)", ref pixels, 0, Math.Max(1, screenSize), "%.0f");
		else ImGui.SliderFloat(title + " position (%)", ref percent, 0, 100, "%.1f");
		ImGui.PopID();
	}

	private void DrawValueSummaries()
	{
		Settings.StashSummary ??= new ValueSummarySettings { XPercent = ValueSummarySettings.DefaultStashX };
		Settings.InventorySummary ??= new ValueSummarySettings { XPercent = ValueSummarySettings.DefaultBackpackX };
		var game = Core.States.InGameStateObject;
		var ui = game.GameUi;
		bool usesKeys = Settings.StashSummary.VisibilityMode != SummaryVisibilityMode.Always
			|| Settings.InventorySummary.VisibilityMode != SummaryVisibilityMode.Always;
		bool allowInput = usesKeys && ui.Address != 0 && Core.Process.Foreground
			&& !Core.IsSettingsMenuOpen && !ui.ChatParent.IsChatActive;
		bool showStash = stashHotkey.IsVisible(Settings.StashSummary, allowInput);
		bool showBackpack = backpackHotkey.IsVisible(Settings.InventorySummary, allowInput);
		if ((!showStash && !showBackpack) || ui.Address == 0
			|| ui.CurrencyExchangePanel.IsVisible || ui.WorldMapPanel.IsVisible || !EnsureReflection())
		{
			stashValue = inventoryValue = null;
			summaryLeft = summaryRight = summaryArea = 0;
			return;
		}
		var left = showStash && ui.LeftPanel.IsVisible ? ui.LeftPanel.Address : 0;
		var right = showBackpack && ui.RightPanel.IsVisible ? ui.RightPanel.Address : 0;
		var area = game.CurrentAreaInstance;
		DateTime now = DateTime.UtcNow;
		if (summaryArea != area.Address || summaryPriceTime != PoeNinjaPriceFetcher.LastFetchUtc)
		{
			summaryArea = area.Address;
			summaryPriceTime = PoeNinjaPriceFetcher.LastFetchUtc;
			nextStashValue = nextInventoryValue = DateTime.MinValue;
			stashValue = inventoryValue = null;
		}
		if (left != summaryLeft) { summaryLeft = left; stashValue = null; nextStashValue = DateTime.MinValue; }
		if (right != summaryRight) { summaryRight = right; inventoryValue = null; nextInventoryValue = DateTime.MinValue; }
		bool updateLeft = left != 0 && now >= nextStashValue;
		bool updateRight = right != 0 && now >= nextInventoryValue;
		if (updateLeft || updateRight)
		{
			try
			{
				ReadSummaryInventories(area.ServerDataObject.Address, out nint main, out nint stash);
				if (updateLeft)
				{
					nextStashValue = now.AddMilliseconds(Math.Clamp(Settings.StashSummary.RefreshMs, 200, 3000));
					IdentifySummaryPanel(left, out bool personalStash, out _, out bool foreign);
					var visible = foreign ? new HashSet<nint>() : ReadVisibleSummaryItems(left);
					var serverItems = ReadSummaryGrid(stash);
					// Validate the server tab against the displayed contents before counting off-screen items.
					bool matched = serverItems != null && visible.Count > 0 && visible.All(serverItems.Contains);
					bool emptyTab = personalStash && visible.Count == 0 && serverItems?.Count == 0;
					if (!personalStash && !matched) stashValue = null;
					else if (matched || emptyTab) stashValue = BuildContainerValue(serverItems, "Active tab");
					else if (visible.Count > 0) stashValue = BuildContainerValue(visible, "Visible tab items");
					else stashValue = new ContainerValue(-1, Array.Empty<ValuedStack>(), "Waiting for tab data");
				}
				if (updateRight)
				{
					nextInventoryValue = now.AddMilliseconds(Math.Clamp(Settings.InventorySummary.RefreshMs, 200, 3000));
					var items = ReadSummaryGrid(main);
					IdentifySummaryPanel(right, out _, out bool inventory, out bool foreign);
					bool matched = !foreign && (inventory || (items != null && items.Overlaps(ReadVisibleSummaryItems(right))));
					inventoryValue = items != null && matched ? BuildContainerValue(items, "Backpack")
						: inventory ? new ContainerValue(-1, Array.Empty<ValuedStack>(), "Waiting for backpack data") : null;
				}
				if (summaryPriceTime != PoeNinjaPriceFetcher.LastFetchUtc)
				{
					stashValue = inventoryValue = null;
					nextStashValue = nextInventoryValue = DateTime.MinValue;
				}
			}
			catch (Exception)
			{
				if (updateLeft) stashValue = null;
				if (updateRight) inventoryValue = null;
			}
		}
		if (left != 0 && stashValue != null && (Settings.MinStashTotalEx <= 0 ||
			PoeNinjaPriceFetcher.GetDisplayPrice(new PoeNinjaPrice { PriceChaos = stashValue.TotalChaos }, 1, true).Value >= Settings.MinStashTotalEx))
			DrawSummaryPanel("STASH VALUE", stashValue, Settings.StashSummary);
		if (right != 0 && inventoryValue != null) DrawSummaryPanel("BACKPACK VALUE", inventoryValue, Settings.InventorySummary);
	}

	private void IdentifySummaryPanel(nint panel, out bool stash, out bool inventory, out bool foreign)
	{
		stash = inventory = false;
		foreign = false;
		foreach (var node in ReadRewardTree(panel, 160, readIds: true))
		{
			string id = PanelIdCharacters.Replace(node.Id, "").ToLowerInvariant();
			string label = UiElementBase.ReadLabelText(node.Address).Trim();
			foreign |= id.Contains("guildstash") || id.Contains("vendor") || label.Equals("Guild Stash", StringComparison.OrdinalIgnoreCase)
				|| label.Equals("Trade", StringComparison.OrdinalIgnoreCase) || label.StartsWith("Trade with ", StringComparison.OrdinalIgnoreCase);
			stash |= id is "stash" or "stashpanel" or "stashwindow" or "stashtabs" or "stashinventory" or "personalstash"
				|| label.Equals("Stash", StringComparison.OrdinalIgnoreCase) || label.Equals("Personal Stash", StringComparison.OrdinalIgnoreCase);
			inventory |= id is "inventory" or "inventorypanel" or "inventorywindow" or "maininventory"
				|| label.Equals("Inventory", StringComparison.OrdinalIgnoreCase);
			if (foreign) { stash = inventory = false; return; }
			if (stash || inventory) return;
		}
	}

	private HashSet<nint> ReadVisibleSummaryItems(nint panel)
	{
		var items = new HashSet<nint>();
		foreach (var node in ReadRewardTree(panel, 2500, readIds: false))
		{
			nint item = ReadSlotPointer(node.Address, UiElementItemAddressOffset);
			if (item != 0 && !items.Contains(item) && PluginUiElementReflection.TryValidateItemAddress(item, out _, out _)) items.Add(item);
		}
		return items;
	}

	private ContainerValue BuildContainerValue(HashSet<nint>? addresses, string source)
	{
		addresses ??= new HashSet<nint>();
		var priced = new List<ValuedStack>();
		foreach (nint address in addresses)
		{
			if (!PluginUiElementReflection.TryValidateItemAddress(address, out _, out _)) continue;
			Item? item = ReadFreshItem(address);
			if (item != null && TryGetMarketPrice(item, out PoeNinjaPrice price, out string name, out int quantity, out _)
				&& double.IsFinite(price.PriceChaos) && price.PriceChaos > 0)
				priced.Add(new(name, quantity, price.PriceChaos, price.IsEstimated));
		}
		return new(addresses.Count, priced.OrderByDescending(item => item.Chaos).ToArray(), source);
	}

	private void ReadSummaryInventories(nint serverAddress, out nint main, out nint stash)
	{
		main = stash = 0;
		if (handleObj == null) return;
		if (!ReferenceEquals(summaryHandle, handleObj))
		{
			summaryHandle = handleObj;
			summaryReaders.Clear(); summaryVectors.Clear();
			summaryReadMethod = summaryHandle.GetType().GetMethod("TryReadMemory", BindingFlags.Instance | BindingFlags.NonPublic);
			summaryVectorMethod = summaryHandle.GetType().GetMethod("ReadStdVector", BindingFlags.Instance | BindingFlags.NonPublic);
		}
		if (!TrySummaryRead(serverAddress, out ServerDataOffsets server)) return;
		nint[] players = ReadSummaryVector<nint>(server.PlayerServerDataPtr, 4);
		if (players.Length != 1 || !TrySummaryRead(players[0], out ServerDataStructure player)) return;
		foreach (InventoryArrayStruct entry in ReadSummaryVector<InventoryArrayStruct>(player.PlayerInventories, 512))
		{
			if ((InventoryName)entry.InventoryId == InventoryName.MainInventory1) main = entry.InventoryPtr0;
			if ((InventoryName)entry.InventoryId == InventoryName.StashInventoryId) stash = entry.InventoryPtr0;
		}
	}

	private HashSet<nint>? ReadSummaryGrid(nint address)
	{
		if (!TrySummaryRead(address, out InventoryStruct grid)) return null;
		int columns = grid.TotalBoxes.X, rows = grid.TotalBoxes.Y;
		if (columns is < 1 or > 32 || rows is < 1 or > 32) return null;
		nint[] cells = ReadSummaryVector<nint>(grid.ItemList, columns * rows);
		if (cells.Length != columns * rows) return null;
		var items = new HashSet<nint>();
		foreach (nint wrapper in cells.Where(value => value != 0).Distinct())
		{
			if (!TrySummaryRead(wrapper, out InventoryItemStruct entry) || entry.Item == 0) return null;
			items.Add(entry.Item);
		}
		if (!TrySummaryRead(address, out InventoryStruct confirmation) || confirmation.ServerRequestCounter != grid.ServerRequestCounter
			|| confirmation.ItemList.First != grid.ItemList.First || confirmation.ItemList.Last != grid.ItemList.Last) return null;
		return items;
	}

	private bool TrySummaryRead<T>(nint address, out T value) where T : unmanaged
	{
		value = default;
		if (address == 0 || summaryReadMethod == null) return false;
		if (!summaryReaders.TryGetValue(typeof(T), out var reader))
			summaryReaders[typeof(T)] = reader = summaryReadMethod.MakeGenericMethod(typeof(T)).CreateDelegate<SummaryRead<T>>(summaryHandle);
		return ((SummaryRead<T>)reader)(address, out value);
	}

	private T[] ReadSummaryVector<T>(StdVector vector, int limit) where T : unmanaged
	{
		long bytes = vector.Last.ToInt64() - vector.First.ToInt64();
		int size = Marshal.SizeOf<T>();
		if (summaryVectorMethod == null || bytes <= 0 || bytes % size != 0 || bytes / size > limit) return Array.Empty<T>();
		if (!summaryVectors.TryGetValue(typeof(T), out var reader))
			summaryVectors[typeof(T)] = reader = summaryVectorMethod.MakeGenericMethod(typeof(T)).CreateDelegate<Func<StdVector, T[]>>(summaryHandle);
		return ((Func<StdVector, T[]>)reader)(vector);
	}

	private string SummaryPrice(double chaos, int currency)
	{
		var value = PoeNinjaPriceFetcher.GetDisplayPrice(new PoeNinjaPrice { PriceChaos = chaos }, currency, preservePrecision: true);
		return FormatValue(value.Value, value.Currency, showSmallValues: true);
	}

	private void DrawSummaryPanel(string title, ContainerValue value, ValueSummarySettings settings)
	{
		Vector2 screen = ImGui.GetIO().DisplaySize;
		if (screen.X < 200 || screen.Y < 200) return;
		float width = Math.Clamp(settings.Width, 180, Math.Min(550, screen.X));
		float padding = Math.Clamp(settings.Padding, 4, 24);
		float fontSize = ImGui.GetFontSize() * Math.Clamp(settings.FontScale, .7f, 1.7f);
		float line = fontSize + 5;
		var totals = new List<string>();
		bool availableValue = value.Count >= 0 && PoeNinjaPriceFetcher.LoadedItemCount > 0;
		if (availableValue)
		{
			string prefix = value.Items.Any(item => item.Estimated) ? "~" : "";
			if (settings.ShowExalted) totals.Add(prefix + SummaryPrice(value.TotalChaos, 1));
			if (settings.ShowChaos) totals.Add(prefix + SummaryPrice(value.TotalChaos, 2));
			if (settings.ShowDivine) totals.Add(prefix + SummaryPrice(value.TotalChaos, 0));
		}
		else totals.Add(value.Count < 0 ? value.Source : "Market data unavailable");
		var top = value.Items.Take(Math.Clamp(settings.TopCount, 0, 20)).ToArray();
		float height = Math.Min(screen.Y, padding * 2 + line * (1 + totals.Count + (settings.ShowCounts ? 1 : 0) + (top.Length > 0 ? 1 + top.Length : 0)) + 8);
		Vector2 pos = new(ValueSummarySettings.ResolveAxis(settings.HorizontalPixels, settings.XPixels, settings.XPercent, screen.X, width),
			ValueSummarySettings.ResolveAxis(settings.VerticalPixels, settings.YPixels, settings.YPercent, screen.Y, height));
		var draw = ImGui.GetBackgroundDrawList();
		var font = ImGui.GetFont();
		uint text = ImGui.ColorConvertFloat4ToU32(settings.Text), accent = ImGui.ColorConvertFloat4ToU32(settings.Accent);
		if (settings.ShowBackground)
		{
			draw.AddRectFilled(pos, pos + new Vector2(width, height), ImGui.ColorConvertFloat4ToU32(settings.Background), 7);
			draw.AddRect(pos, pos + new Vector2(width, height), (accent & 0x00FFFFFFu) | 0x70000000u, 7);
		}
		draw.PushClipRect(pos, pos + new Vector2(width, height), true);
		Vector2 at = pos + new Vector2(padding);
		void Write(string label, uint color)
		{
			draw.AddText(font, fontSize, at, color, label); at.Y += line;
		}
		Write(title + (value.Items.Length < value.Count ? " · subtotal" : ""), accent);
		foreach (string total in totals) Write(total, text);
		if (settings.ShowCounts && value.Count >= 0) Write($"{value.Items.Length}/{value.Count} priced · {value.Source}", text);
		if (top.Length > 0)
		{
			at.Y += 4;
			Write("MOST VALUABLE", accent);
			foreach (ValuedStack item in top)
			{
				string price = (item.Estimated ? "~" : "") + SummaryPrice(item.Chaos, Math.Clamp(settings.TopCurrency, 0, 2));
				float right = pos.X + width - padding - ImGui.CalcTextSize(price).X * fontSize / ImGui.GetFontSize();
				string name = (settings.ShowQuantity && item.Quantity > 1 ? $"{item.Quantity}x " : "") + item.Name;
				float available = right - at.X - 10;
				if (ImGui.CalcTextSize(name).X * fontSize / ImGui.GetFontSize() > available)
				{
					while (name.Length > 1 && ImGui.CalcTextSize(name + "…").X * fontSize / ImGui.GetFontSize() > available) name = name[..^1];
					name += "…";
				}
				draw.AddText(font, fontSize, at, text, name);
				draw.AddText(font, fontSize, new Vector2(right, at.Y), accent, price);
				at.Y += line;
			}
		}
		draw.PopClipRect();
	}
}
