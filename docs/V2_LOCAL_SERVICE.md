# Calling LocalService from this app (v1 / v2)

The VardyParty client does **not** open Chrome. Phone, TV, and desktop call a
LocalService instance on the LAN.

**Strategy is catalog-driven** — use each stream’s `resolutionStrategy` / `source`
(`v2`/`mp` → `POST /v2` or the legacy `POST /mp`, `v1`/`fb` → `GET /play`). Do not sniff page hosts.

**Route by `/health`.** LocalService 1.2+ advertises capability `v2.chrome` and serves
`POST /v2` only (it has no `/mp`). Older services advertise `mp.chrome` and serve
`POST /mp`. The Client reads `/health` and picks the route from the advertised
capability (`V2PageUrl.SupportsV2Chrome` / `V2PageUrl.EndpointPath`); the literals live
as constants on `V2PageUrl`. Elsewhere in the docs and code, "`POST /mp`" is the
protocol name for whichever of the two routes the service serves.

Shared portable packages (from **Strategies**, GitHub Packages):

| PackageId | Strategy | Role |
| --- | --- | --- |
| `VardyParty.LocalService.Abstractions` | — | `IPlaybackTransportPlugin`, chip normalizer contracts |
| `VardyParty.LocalService.V1` | v1 (= fb) | `AddV1TransportPlugin`, play endpoint id |
| `VardyParty.LocalService.V2` | v2 (= mp) | `AddV2TransportPlugin`, CTU rewrite, chip labels |

Do **not** PackageReference scrape packages from Client.

LocalService host (M3U8-resolver) registers scrape plugins separately.

Desktop bring-up docs in m3u8-resolver: `docs/MP_CHROME.md`, `docs/MP_PROTOCOL.md`.

## Playback path (v2)

1. `AddVardyParty` registers `AddV1TransportPlugin` / `AddV2TransportPlugin`.
2. `LocalLanPlayService` selects a transport plugin via `Matches`, then uses
   `LocalServiceEndpoint` (`mp` vs `play`). `mp` requires LocalService capability
   `v2.chrome` (1.2+) or the legacy `mp.chrome`.
3. Client calls `POST /v2` (service advertises `v2.chrome`) or the legacy `POST /mp`
   (service advertises `mp.chrome`) with page URL (+ optional chip) when strategy is v2.
   The route is chosen once per call from the same `/health` capability snapshot that
   chose V2, never re-read later. The paired-phone relay (`RemoteComputeRelay`) still
   posts `/mp`: the paired host's capabilities are not known to the guest.
4. LocalService returns playlist `url` + `requestHeaders` (+ optional `rewrittenSegments` from live capture).
5. Client playback applies `PostProcessPlaylist` when a playlist body is fetched
   (Linux loopback HLS proxy). Resolve still has no playlist body; health-check
   prefers `rewrittenSegments` / rewritten absolute URLs (not playlist-relative `*.json`).
6. Linux also substitutes captured `rewrittenSegments` into decoy URI lines before
   wrapping them through the loopback proxy.

The V2 route (`/v2` or `/mp`) timeout is 90s; `/play` keeps the existing M3U8 timeout. Same-match V2 calls stay sequential.

## Packages

Client consumes Abstractions + V1 + V2 like `LocalService.Client` (GitHub Packages).
`NuGet.config` points at `https://nuget.pkg.github.com/Vardy-Party/index.json`.

Local fallback until a version is on the feed:

```bash
dotnet pack ../Strategies/VardyParty.LocalService.V1/VardyParty.LocalService.V1.csproj -c Release -o ../Strategies/artifacts/nuget
dotnet pack ../Strategies/VardyParty.LocalService.V2/VardyParty.LocalService.V2.csproj -c Release -o ../Strategies/artifacts/nuget
dotnet restore VardyParty.Streaming/VardyParty.Streaming.csproj --configfile NuGet.LocalShared.config
```
