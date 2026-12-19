# LootValuePlus

Community plugin for GameHelper 3.0.9. Based on the LootValue plugin in [Gordin/GameHelper2](https://github.com/Gordin/GameHelper2), with custom market pricing, UI recovery and summary panels.

Install in GameHelper with Plugins > Add from GitHub using this repository URL. Downloadable releases contain the plugin DLL and plugin.json.

Build with the .NET 10 SDK and an extracted GameHelper installation. For example:

```powershell
dotnet build Source/LootValuePlus.csproj -c Release -p:GameHelperRoot="C:/Games/GameHelper" -p:Version=1.0.1
```

The Publish release workflow builds against the selected GameHelper version and prepares a versioned GitHub release. Local game settings and market caches are excluded.

## Upstream maintenance

The daily Sync upstream LootValue workflow tracks stable Gordin/GameHelper2 releases, merges changes against the recorded upstream baseline, builds against the matching GameHelper binary, and opens a maintenance pull request. Conflicts stop the workflow before any source files are modified. After validating a merged PR, run Publish release with a new plugin version and matching upstream tag. Enable the repository Actions setting that allows GitHub Actions to create pull requests.

