# Steam PICS Depot Mappings

Automated collection of Steam depot-to-app mappings using the Product Information and Content System (PICS) via SteamKit2. Updated hourly via GitHub Actions and published to [Releases](https://github.com/antiremy/lancache-pics/releases/latest).

## About this repository

This repository started as a fork of [regix1/lancache-pics](https://github.com/regix1/lancache-pics). Since October 29, 2026, the original has published maps with about 81,000 depots instead of about 250,000, missing most apps with IDs above about 1,050,000 ([regix1/lancache-pics#1](https://github.com/regix1/lancache-pics/issues/1)).

The cause: after about 40,000 apps in one anonymous session, Steam keeps answering PICS requests but leaves out every app's depots. Nothing failed, so the short map was published. This fork:

- Logs in again every 25,000 apps, and whenever a batch comes back with no depots and Counter-Strike 2 (app 730) has none either. A batch is tried 3 times, and a run with a failed batch fails without saving.
- Starts each incremental run from the latest release instead of an empty file.
- Refuses to publish a map with more than 5% fewer depots than the latest release, or a first map with fewer than 200,000.
- Runs on .NET 10, since .NET 8 support ended on November 10, 2026.

The file format is unchanged.

## What is this?

Steam organizes game content into "depots" (content packages) and "apps" (games/applications). This project maintains a comprehensive depot-to-app mapping dataset including app names, types, header images, and ownership data. It's built for lancache management tools, content distribution analysis, and Steam platform research.

## Download

```bash
curl -LO https://github.com/antiremy/lancache-pics/releases/latest/download/pics_depot_mappings.json
```

Or visit the [latest release](https://github.com/antiremy/lancache-pics/releases/latest).

## Data Format

### `pics_depot_mappings.json`

```json
{
  "metadata": {
    "lastUpdated": "2025-10-05T14:47:46Z",
    "totalMappings": 299599,
    "version": "1.1",
    "nextUpdateDue": "2025-10-07T14:47:46Z",
    "lastChangeNumber": 31491124
  },
  "depotMappings": {
    "1": {
      "ownerId": 70,
      "appIds": [70],
      "appNames": ["Half-Life"],
      "appTypes": ["game"],
      "appHeaderImages": ["https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/70/header.jpg"],
      "relationships": [
        {
          "sourceAppId": 70,
          "depotFromAppId": null,
          "dlcAppId": null,
          "hasPublicManifest": true,
          "manifestAppId": 70,
          "licenseAppId": 70
        }
      ],
      "source": "SteamKit2-PICS",
      "discoveredAt": "2025-10-05T14:47:46Z"
    }
  }
}
```

### Fields

| Field | Description |
|-------|-------------|
| `ownerId` | Deterministic owner: explicit `depotfromapp`, else a game source, else a stable AppID |
| `appIds` | All apps that reference this depot. The owner is listed first |
| `appNames` | Corresponding app names |
| `appTypes` | App types: `game`, `dlc`, `demo`, `software`, `video`, `hardware` |
| `appHeaderImages` | Steam CDN header image URLs for each app |
| `relationships` | Schema 1.1 per-source identities. Absent on v1 files |
| `source` | Data source identifier |
| `discoveredAt` | Timestamp when the depot mapping was first collected |

`relationships[]` fields:

| Field | Description |
|-------|-------------|
| `sourceAppId` | App whose PICS record contained the depot |
| `depotFromAppId` | Shared/proxy app from `depotfromapp`, if present |
| `dlcAppId` | Entitlement marker from `dlcappid` |
| `hasPublicManifest` | Whether a public branch manifest exists |
| `manifestAppId` | AppID to request the manifest under: a usable `depotfromapp`, otherwise `sourceAppId` (including DLC apps) |
| `licenseAppId` | App the account must own (`dlcappid` if present) |

Schema 1.1 is backward compatible: v1 consumers can ignore `relationships` and keep using `ownerId` / `appIds`.
Reading is not version gated. `metadata.version` records the schema that wrote the file and nothing checks it on load;
a v1 file loads because every field 1.1 added is optional.
Public manifests whose explicit size and download size are both zero are omitted because they contain no cacheable data.
Incremental and full runs recompute `manifestAppId` and `licenseAppId` from the stored source fields, so older files
heal on the next update without a `--full` rebuild.

### Metadata

| Field | Description |
|-------|-------------|
| `lastUpdated` | When the dataset was last updated |
| `totalMappings` | Number of depot mappings in the file |
| `lastChangeNumber` | PICS change number for incremental tracking |
| `nextUpdateDue` | Scheduled next update time |

## How It Works

The collector connects to Steam anonymously via SteamKit2 and queries the PICS protocol for app and depot data.

### Collection Process

1. **App list retrieval** - Fetches the complete Steam app list via `IStoreService/GetAppList/v1`, which needs a Steam API key. The keyless `ISteamApps/GetAppList/v2` is tried first but now returns 404
2. **PICS enumeration** - Queries `PICSGetProductInfo` in batches of 500 apps, one batch at a time, logging in again every 25,000 apps
3. **Data extraction** - For each app, extracts depot IDs, depot ownership (`depotfromapp`), app type, app name, and header image URL from PICS KeyValue data
4. **DLC discovery** - Reads `listofdlc` from both `common` and `extended` so DLC is found whichever section Steam used
5. **Output** - Writes `pics_depot_mappings.json` to `output/` and uploads to GitHub Releases

### Update Modes

| Mode | Schedule | Description |
|------|----------|-------------|
| **Incremental** | Every hour | Fetches only changes since last `lastChangeNumber` |
| **Full** | Sundays at 04:00 UTC | Rebuilds the entire dataset from all active apps |

Only creates a new release when the data has actually changed (SHA-256 hash comparison against the latest release).

## Run Locally

```bash
git clone https://github.com/antiremy/lancache-pics.git
cd lancache-pics/PicsDataCollector

# Steam API key for the app list
export STEAM_API_KEY="YOUR_KEY_HERE"

dotnet run                                    # auto-detect mode
dotnet run -- --incremental                   # incremental update
dotnet run -- --full                          # full rebuild
dotnet run -- --resolve-depots 123,456        # re-resolve specific depots
dotnet run -- --resolve-depots-file depots.txt # re-resolve depots from file
```

### CLI Arguments

| Argument | Description |
|----------|-------------|
| `--incremental` | Only fetch changes since last PICS change number |
| `--full` | Full enumeration of all active apps |
| `--resolve-depots <ids>` | Comma-separated depot IDs to re-resolve |
| `--resolve-depots-file <path>` | File with one depot ID per line to re-resolve |
| `--known-apps-file <path>` | JSON file of apps to add by hand |

The workflow passes `extra-depots.txt` to every run. It lists depots whose apps Steam leaves out of `IStoreService/GetAppList`, such as Fall Guys, so a normal run never asks about them. Add a depot there when a game you download stays unnamed but Steam shows its app to anonymous logins.

It also passes `known-apps.json`, for games Steam hides from anonymous logins, such as Deadlock. Each entry gives the app's name, type, depots and banner. `headerImage` is the part of the store page's banner link after the app ID, without the `?t=` ending. If Steam starts to show any of an entry's depots, Steam's answer is used and the entry is ignored.

No arguments defaults to auto-detection: incremental if existing data is found, full otherwise.

## GitHub Actions Setup

1. Add your Steam API key as a repository secret:
   - **Settings** > **Secrets and variables** > **Actions**
   - Add secret: `STEAM_KEY` = your Steam API key (from [steamcommunity.com/dev/apikey](https://steamcommunity.com/dev/apikey))

2. The workflow runs automatically on schedule. To trigger manually:
   - Go to [Actions](https://github.com/regix1/lancache-pics/actions)
   - Select **Update PICS Depot Mappings**
   - Click **Run workflow** and choose `incremental` or `full`

### Workflow Details

- **Concurrency**: queued (does not cancel in-progress runs)
- **Timeouts**: 60 minutes (incremental), 240 minutes (full)
- **Change detection**: SHA-256 hash comparison against latest release asset
- **Releases**: tagged `v{YYYY.MM.DD-HHmmss}`, only created when data changes

## Technical Details

- **Runtime**: .NET 10.0
- **Steam connection**: Anonymous login via SteamKit2 (no credentials required for PICS data)
- **Batch size**: 200 apps per PICS request, 150ms between batches
- **Header images**: Resolves `header_image` from PICS `common` section, validates URLs against multiple Steam CDN domains (`shared.akamai.steamstatic.com`, `shared.fastly.steamstatic.com`) and picks the first that responds
- **Dependencies**: [SteamKit2](https://github.com/SteamRE/SteamKit)

## Related Projects

- [SteamKit2](https://github.com/SteamRE/SteamKit) - .NET library for Valve's Steam network
- [SteamDatabase](https://steamdb.info/) - Steam database tracking
- [Lancache](https://lancache.net/) - LAN cache for game downloads

## License

Provided as-is for community use. Steam data belongs to Valve Corporation.
