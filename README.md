# LootValuePlus

LootValuePlus is a market-price overlay for **Path of Exile 2**, built for [GameHelper2](https://github.com/Gordin/GameHelper2). It extends the original LootValue plugin with reward-panel pricing, price-source fallback, and independently configurable stash and backpack summaries.

Use it to see the estimated value of loot while mapping, inspect rewards before choosing them, and check what the items in your current stash tab or inventory are worth.

## Installation and updates

1. Open GameHelper and select **Plugins > Add from GitHub**.
2. Paste `https://github.com/Glouthe/LootValuePlus` and click **Add**.
3. Enable **LootValuePlus** and open its settings under **Plugin Settings**.
4. Select your league and preferred price source. Allow the initial market download to finish.

To update, use **Plugins > Check for updates**. The [Releases page](https://github.com/Glouthe/LootValuePlus/releases) lists compatibility information, downloadable packages and changes for each version. GameHelper checks the required host version through the bundled `plugin.json` manifest.

LootValuePlus replaces the price overlay provided by LootValue. Disable conflicting price plugins such as LootValue, LootValueTest and RitualHelper before enabling it.

## Where prices appear

| Feature | What it shows |
| --- | --- |
| Ground loot | Individual or stack values attached to loot labels, with an optional highlight for valuable drops. |
| Stash and inventory | Individual item and stack values inside the corresponding game panels. |
| Ritual rewards | Estimated market value of offered items in the Ritual reward window. |
| Nameless Seer | Prices for unique gifts, including offers below the normal market filter. A question mark means there is no reliable price match. |
| Runeshape Combinations | Market value of expedition rewards listed on a selected Remnant. |
| Runeshape Tome | Market value of the recipes' rewards in the Tome (usually opened with `B`). |
| Currency Exchange | Estimated total value of owned currency stacks shown in the exchange. |
| Container summaries | A separate total and most valuable items list for the active stash tab and the backpack. |

Each overlay can be toggled individually. The inventory item labels and backpack summary have separate controls.

## Price sources and accuracy

- [poe2scout](https://poe2scout.com/) is the default provider. [poe.ninja](https://poe.ninja/poe2/economy/) is also selectable and provides supplementary stash-market data.
- Prices use the selected league's exchange rates, so Exalted, Chaos and Divine values are converted consistently. Stack values include the quantity of items in the stack.
- Automatic provider fallback and a local market cache keep prices available during some provider interruptions. The settings page reports the active provider, refresh age and partial-data status.
- Currency item identifiers and known unique artwork help distinguish similar-looking items. Unique prices can be compared using available modifier data.
- Non-unique Precursor Tablets are priced by their Normal, Magic or Rare rarity. Sparse listings, insufficient price history and thin-market price spikes are filtered. When a Normal tablet lacks a reliable price, a same-base estimate may be used. A `~` prefix identifies an estimated value.

Market data describes comparable listed items and changes over time. Unusual modifier combinations, corrupted items and rare equipment can have different actual trade values. Items without usable pricing data are omitted. A container labelled **subtotal** contains items that could not be priced.

## Stash and backpack summaries

Open **Container value summaries** in LootValuePlus settings. The **Active stash tab** and **Backpack** panels can be configured independently.

- Set **Show panel** separately for each summary. **Always visible** follows the open container. **Toggle** starts hidden and switches on each press. **Hold** shows the summary while you hold its key.
- Choose a **Keybind** for Toggle or Hold. Assign the same key to control both panels together or pick different keys. For example, leave the stash on **Always visible** and use **Hold** with **Mouse 4** for the backpack. The key also reaches the game.
- Show Exalted, Chaos and Divine totals in any combination.
- Choose how many of the most valuable items to list (0–20), the ranking display currency and whether to show stack quantities.
- Display the number of priced items out of the total.
- Position each summary horizontally and vertically using screen percentages or pixel coordinates.
- Customize width, padding, font scale, colors, background opacity and refresh interval, or turn off the background entirely.

The stash summary follows the selected tab. The backpack summary covers the main inventory grid. Both use the same item-pricing logic as the individual labels.

## Display settings

| Setting | Purpose |
| --- | --- |
| Display currency | Choose the currency used by item price labels. |
| Min value to show / Highlight from | Set Exalted-denominated thresholds for ordinary and highlighted labels. |
| Font size, colors and offsets | Customize the appearance and placement of individual prices. |
| Anchor to loot labels / Smooth label motion | Control ground-label positioning and motion smoothing. |
| Stash/inventory font scale and offsets | Fit labels to the size of game item slots. |
| Rescan intervals | Balance UI responsiveness and the frequency of item detection. |
| Price source, League, Refresh interval | Control market downloads and price refreshes. |
| Diagnostics | Inspect market and item-panel scanning when a label is missing. |

If prices are missing, confirm the correct league, the relevant overlay toggle, and that market data has loaded. **Refresh prices now** requests a fresh download. A game or GameHelper update can change the UI layout, so use the latest compatible plugin release and include the diagnostics output when reporting a problem.

## Türkçe hızlı başlangıç

GameHelper'ın **Plugins > Add from GitHub** bölümüne depo bağlantısını yapıştırarak kur. LootValuePlus ayarlarından ligini, fiyat kaynağını ve göstermek istediğin ekranları seç. Stash ve çanta toplamları **Container value summaries** bölümünden ayrı ayrı özelleştirilebilir. Yeni sürümleri **Check for updates** ile alabilirsin.

## Development and upstream maintenance

The project is based on the original LootValue plugin in [Gordin/GameHelper2](https://github.com/Gordin/GameHelper2). It uses the .NET 10 SDK and references an extracted GameHelper installation.

```powershell
dotnet build Source/LootValuePlus.csproj -c Release -p:GameHelperRoot="C:/Games/GameHelper"
```

The **Sync upstream LootValue** workflow tracks stable GameHelper releases and prepares upstream changes for review against the recorded baseline. Conflicts stop the merge. After reviewing and merging, the **Publish release** workflow builds against the selected GameHelper tag and packages the plugin DLL and manifest. Local settings and price caches are excluded from release packages.

See [GitHub Releases](https://github.com/Glouthe/LootValuePlus/releases) for version history and release-specific changes. This README is the general product and usage guide.
