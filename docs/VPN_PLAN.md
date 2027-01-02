# VPN through the local-service

One VPN profile is live at a time. The device that supplies it (a desktop, a phone, or Android TV) is the exit device and keeps the WireGuard tunnel up. The profile is stored on the local-service. Every Auth0-signed-in client of that local-service, including Android TV, uses that exit while **Use VPN** is on.

> **Stop-gap note:** This single shared profile is a stop-gap until there is a profile per Auth0 user or profile management.

The local-service reaches the exit device on the tunnel the watching client already holds. On Android TV that is the TV's tunnel. The local-service does not open a second connection to the exit device.

A VPN provider account can hold several keys. Each key can be live on one device. This plan uses one key: the exit device.

## Supply the profile

An Android phone scans the QR code on the provider's account page. Windows and Linux drop the `.conf`. Android TV runs the tunnel itself with the profile fetched via `GET /vpn/profile` and never shows a picker. iOS and Mac Catalyst do not supply.

Which head does what:

| Head | Supplies the profile | Watches the exit and routes its own traffic |
| --- | --- | --- |
| Windows | Yes | Yes |
| Linux | Yes | Yes |
| Android phone | Yes | Yes |
| Android TV | Yes. Runs the tunnel itself with the profile from `GET /vpn/profile`. Never shows a picker | Yes |
| iOS and Mac Catalyst | No. No tunnel program is bundled and the sandbox forbids one | No. `IOSVideoPlayerService` uses `NSUrlSessionHandler`, which never sees the VPN transport, so media would bypass the exit. These heads are not shipped as a product today |

The private key is stored on the local-service and on the exit device. It is not written to logs. `GET /vpn` does not return it.

The local-service copy is AES-GCM ciphertext. The key is sealed for the local-service account and is not in the profile file. The account that uploaded the profile is not granted the file or the key. The save fails, and any file already written is removed, if the profile cannot be sealed that way.

| Platform | At rest |
| --- | --- |
| Windows | Ciphertext in `ProgramData`. The key is DPAPI-sealed for Network Service or LocalSystem. The file ACL grants that service account only |
| Linux | Ciphertext and key under `/var/lib/vardyparty-local-service`, mode `0600`, owned by root. The service runs as root |
| macOS | Same directory and mode. The service is a system LaunchDaemon running as root |

```mermaid
sequenceDiagram
    participant Phone
    participant Provider
    participant LocalService
    Phone->>Provider: Scan the QR on the account page
    Provider-->>Phone: WireGuard profile
    Phone->>Phone: Start wireproxy, then listen on the LAN interface that reaches the local-service
    Phone->>LocalService: PUT /vpn/profile with Auth0 Bearer
    LocalService-->>Phone: Stored. The previous exit is off
    Phone->>LocalService: POST /vpn/enable
    LocalService-->>Phone: Tunnel token
    Phone->>LocalService: WebSocket /vpn/tunnel with the tunnel token
    Phone->>LocalService: POST /vpn/ready with the tunnel token
    LocalService-->>Phone: exitReady true. This phone is the exit for every client
```

```mermaid
sequenceDiagram
    participant Desktop
    participant LocalService
    Desktop->>Desktop: Use VPN on, drop the .conf, start wireproxy
    Desktop->>LocalService: PUT /vpn/profile with Auth0 Bearer
    LocalService-->>Desktop: Stored. The previous exit is off
    Desktop->>LocalService: POST /vpn/enable
    LocalService-->>Desktop: Tunnel token
    Desktop->>LocalService: WebSocket /vpn/tunnel with the tunnel token
    Desktop->>LocalService: POST /vpn/ready with the tunnel token
    LocalService-->>Desktop: exitReady true. This desktop is the exit for every client
```

While the profile is **enabled** (or a live exit is ready), LocalService refuses another Client's `PUT /vpn/profile` with `409` and `{error:"exit profile is in use", exitDevice}` unless `takeover: true`. `POST /vpn/enable` refuses only while `exitReady` (so the exit owner can rotate listen host/token after a tunnel restart). Clients probe `GET /vpn` before starting `wireproxy`: adopt a live exit, or wait fail-closed if enabled but not ready — never start a second tunnel process on a claimed profile. Caller-cancelled CONNECTs (handler rotate / request abort) must not latch the reconnecting toast.

Picking a different profile on the device that runs the live exit switches it at once (Client#268): the device blocks its own traffic, stops its tunnel, starts it on the new profile and re-claims with `takeover: true` (its own claim). Another device's live exit is still adopted, never taken. The new profile is saved only once its tunnel is up. If it will not start, the previous profile stays saved and is restarted, with traffic blocked in between, and the status says the new one was not applied. If the previous one does not restart either, Use VPN stays on, traffic stays blocked and the poll retries; nothing goes direct until the viewer turns Use VPN off. If the pick cannot be applied at all (service silent or sign-in refused, or another device taking the claim), the running exit is left as it is and the status says why.

## API

The local-service checks the Auth0 JWT locally, the same way it checks `/play` and `/mp` (`StreamViewerAuthorization`). It does not call Auth0 again on each VPN request.

| Call | Who | Result |
| --- | --- | --- |
| `PUT /vpn/profile` | The device supplying the profile (desktop, phone, or Android TV) | Stores the conf and turns the exit off until enable. `409` when another Client already holds a live exit unless `takeover: true`. The private key is not logged. |
| `GET /vpn/profile` | A signed-in client (Bearer), including Android TV, when it is about to run the tunnel | `{conf, exitDevice, serverLabel}`. `404` with `{"error":"WireGuard profile is not stored"}` when none is stored. `503` when the stored profile cannot be read. The conf is never logged. |
| `POST /vpn/enable` | That same device | Body is the LAN address and port of its CONNECT proxy (and optional `takeover`). The address is the IPv4 interface that routes to the local-service, inside 10/8, 172.16/12, or 192.168/16. When the device found the local-service on itself (loopback), it is the device's own Ethernet or Wi-Fi address with a gateway, preferring the default route's. With no such interface it takes the default route's address, unless that belongs to an adapter that is not Ethernet or Wi-Fi (Client#363). Returns a tunnel token. `409` when a live exit is already owned unless `takeover: true`. |
| `POST /vpn/ready` | That exit device, after its `/vpn/tunnel` websocket is open | Header `X-Vardy-Tunnel-Token`. The device stays disabled unless the body says `exitReady` is true. Ready is forgotten when the local-service restarts. |
| `GET /vpn` | Any signed-in client, including Android TV | `enabled`, exit device, server label, and, while enabled, the listen address and the exit proxy certificate fingerprint (`exitCertSha256`). The tunnel token is **not** returned on this route (it is HTTP). No private key. A never-adopted client that gets neither a fingerprint nor a token stays direct and shows `VPN exit is not available.` (see [When traffic is blocked and when it is direct](#when-traffic-is-blocked-and-when-it-is-direct)). |
| WebSocket `/vpn/tunnel` | The exit and every watching signed-in client | Headers `Authorization` and `X-Vardy-Connection` (the tunnel token header is optional). Auth0 is sufficient: the token does not need to be published on `GET /vpn`. The local-service sends `CONNECT` here. The client carries it to the exit over TLS, pinning `exitCertSha256` and presenting its Auth0 access token only after the handshake. |
| `POST /vpn/disable` | Any signed-in client, including one that cannot supply | Stops forcing VPN for every device of the local-service. The exit device closes the tunnel. The saved profile can stay. |
| `POST /vpn/self-test` | Any signed-in client (same `X-Vardy-Connection` as its `/vpn/tunnel`) | Walks each hop LocalService needs to fetch through that client's VPN tunnel (same path as `/play` and `/mp`), then probes a public IP. Returns `{ok, viaVpn, failedHop, error, ip, city, region, country, hops[]}`. Stops at the first broken hop so `failedHop` is precise (`vpn.enabled`, `profile.readable`, `conf.valid`, `connection.id`, `tunnel.connected`, `exit.ready`, `proxy.open`, `egress.probe`). `conf.valid` unseals the stored WireGuard file, parses it as a single WireGuard peer (PrivateKey / Address / DNS / PublicKey / Endpoint), and checks labels match — never returns the private key. The Client calls it automatically when VPN fails (including tunnel CONNECT timeouts that HTTP retries past; not when this device's tunnel did not start and no exit is left, Client#489) and from the **Run VPN diagnostics** menu button; result goes onto `VpnStatus` only (and also validates the conf this device feeds wireproxy as `conf.local`). |
| `DELETE /vpn/profile` | A signed-in client | Removes the stored conf. |

The client bundles the SHA-256-verified userspace `wireproxy` binary inside its Windows MSIX (`wireproxy.exe`), Linux package (`wireproxy`), and Android APK (`lib/<abi>/libwireproxy.so` with `android:extractNativeLibs="true"`), so no separate install is required. When **Use VPN** is on, the Client's outbound traffic that is about what the viewer watches routes through the active VPN tunnel without creating an OS-wide VPN: stream probes and playlist or segment fetches, media playback (Windows, Android ExoPlayer, Linux LibVLC), local-service scrapes, the geo and exit-description probes and update downloads. First-party API-host calls follow the policy below. Loopback and private LAN hosts bypass the tunnel.

**Ready means the program answered.** A start is ready only when the running tunnel program reports, in its own output, a request the Client sent to its loopback port (a method made up for that start, which the program refuses without dialling). Another program answering on that port does not count, and a program that has exited is never ready (Client#430). A start that does not get there fails; it does not fall back to going direct. A program that is still running gets 20s to answer (Client#552: 5s was not enough on a busy device), and a start that runs out is tried once more for 5s, so that both stay under the 30s after which another device may take an exit that is not ready; one that exits is reported at once. Re-attaching an exit has one 20s budget for the claim and the start together, so there a hung program is cancelled sooner and is not tried again.

**Connected means proven.** Installing a route resets its proof. When this device's own tunnel becomes the route, the Client immediately dials the traffic-check address (an IP, no DNS) through the dialer it just installed (`UseOwnTunnelRoute`); only a completed connect marks the route verified, so the chip reads Connected within seconds on an idle device instead of waiting for an unrelated app connection (the 26 to 54 s wait seen on Android TV). The probe is the only traffic check (the stage monitor only watches WireGuard stats), retries up to three times while its route stays installed because wireproxy may still be handshaking, and logs one Warning if all attempts fail. A failed probe changes nothing: the route stays unverified and fail-closed, and any app connection through the route still proves it. A proof from a replaced or cleared route never counts: each install takes its own generation, and the generation check and the proof are made atomically under one lock; replacing the route also cancels the old probe. The dialer for this device's own tunnel port is built in one place (the coordinator's dialer factory), which is the single seam tests replace. Pinned by `VpnRouteProofTests`, `VpnCoordinatorScenarioTests` (every install path, plus a loopback HTTP CONNECT end-to-end) and `NoRealTunnelDialsInTests`.

**First-party API calls: VPN when up, ordinary gateway otherwise.** Owner decision (10 Dec 2026): non-local traffic uses the VPN when it is up, and the ordinary gateway when it is off, not connected, reconnecting, or the exit is down. One policy, `FirstPartyApiRoutingHandler` (`VardyParty.Hosting/Infrastructure/Http`), is the primary handler of the six HTTP clients listed below that call the first-party API host, and it decides **per request, at send time**:

| Situation at send time | Route |
| --- | --- |
| VPN `Connected` (route verified, transport active) and the request carries an access token | Through the VPN transport |
| VPN off, not connected, reconnecting, or exit down | Direct. Never blocked by the fail-closed dialer |
| **Token exception:** the Auth0 sign-in and token-refresh client (always), and any request with no access token available (no bearer header) | Direct, even when the VPN is up |
| **BBC fixtures** (token-less public metadata, see below): VPN `Connected` | Through the VPN transport, with or without a bearer |

The clients on the policy are the BBC fixtures client (`IBbcFixturesService`, the one client that sends no token and still follows the VPN, see below), the Auth0 sign-in client (`Auth0HttpClients`), the games API (`ApiService`, which also serves `IGamesCatalogApi`), `IStreamHealthService`, `IRemoteComputeController` and the LocalService update catalogue (`LocalServiceUpdateService`). `FirstPartyHttpClientsRoutingTests` lists them, and a second test fails if any client that uses the Auth0 token handler is registered without the policy. The one exception is not an HTTP client: the guest relay socket of `RemoteComputeRelay` (a `ClientWebSocket` to the API host) is on neither route, because it opens its own socket and never passes through `FirstPartyApiRoutingHandler` or the VPN transport. It connects directly, so the API sees the real IP on that socket. Routing it is a separate change.

The token exception exists because a device that uses another device's exit cannot reach it without a valid Auth0 access token (the exit asks for it inside TLS). Sending the token refresh through that exit needs the very token being refreshed, and the board then read *Can't reach the games service while VPN is on* with nothing else wrong. Once a valid token exists, calls go through the VPN again. The home-screen banner uses the VPN wording only while the state is `Connected`; with the VPN reconnecting or off the games API is direct and the exit is not the cause, so the generic text shows.

> **What this means for privacy.** While the VPN is not connected, the games API, the stream-health reports, the remote-compute calls, the update catalogue and Auth0 see this device's **real IP address**, together with the signed-in Auth0 identity and which game is looked up. This is the owner's explicit choice: the games API and sign-in must keep working while the exit is down. The same is true for the token-less requests while the VPN is up (sign-in and token refresh always show the real IP). BBC also sees the real IP while there is no verified exit; it receives no account identity and no game other than the date of the page. Per-request routing means a request in flight when the VPN drops is not retried; if the exit goes down between the routing decision and the dial, that one request fails. If the API ever forwards the caller IP to a resolver or signs a playback URL to the requester's IP, that URL is minted for the real IP when the VPN is down and then fetched through the exit once it is up, which the CDN can refuse (see the playback URL reuse discussion on PR 184).

**BBC fixtures: VPN when a verified exit exists, direct otherwise (Client#232, owner decision 20 Dec 2026).** The scores and fixtures page (`https://www.bbc.com/sport/football/scores-fixtures/<date>`) is public metadata about the matches, not about what the viewer streams, and a direct fetch from a UK address worked without a VPN (HTTP 200). Fail-closed meant that with the VPN on and no live exit the board lost its scores for as long as the exit was down. `BbcFixturesService` now uses `FirstPartyApiRoutingHandler` with `requiresToken: false`, so every BBC request goes through the VPN **only while the VPN is `Connected` (a verified exit exists)** and over the ordinary gateway otherwise. It is never blocked by the fail-closed dialer and it never goes direct while a verified exit exists. A fetch that fails for every page throws `BbcFixturesUnavailableException`, so `EnrichedGameService` keeps the enrichment it already has (a total failure used to return an empty list and blank it). Pinned by `FirstPartyHttpClientsRoutingTests` (the business-rule table: direct only with no verified exit, never with one), `BbcFixturesServiceTests` and `EnrichedGameServiceTests`. Two limits: the direct path is only proven from a UK address, so BBC may refuse or redirect a non-UK device with no verified exit, which then gets no BBC enrichment (the fetch fails and the kept cache, if any, stays). And the kept enrichment is the last successful fetch with no age limit: scores and live minutes stay frozen at those values until a fetch succeeds again. That staleness is accepted for now (a stale score beats a blank one); ageing it out would be a separate ticket.

**The provider's public relay list (Client#457, owner decision 30 Dec 2026).** `VpnExitDescriber` reads it under the same token-less policy as BBC: through the VPN while a verified exit exists, direct otherwise, so a start can use it before any tunnel is up. The provider's API then sees this device's real IP and no account identity. The video panel never fetches it while VPN is off. Nothing that calls a Vardy Party endpoint or BBC waits for the VPN.

**Stream, candidate, playback and probe traffic stays fail-closed.** `PlaybackHttpClients.Probe`, `Media`, `StreamApi`, the stream health checker, the race and switch-back probes keep the VPN transport with no direct fallback, and a test asserts that none of them take the first-party policy.

**The Client's own link to local-service is not fail-closed (Client#454, owner decision 29 Dec 2026).** It is on the LAN: play calls, discovery, health checks and the `/vpn` calls connect directly and never wait for the VPN, whatever state it is in. What local-service then fetches from the internet for a VPN caller still goes through the exit.

**On return to the app (Client#454).** `AppForegroundRefresh` fetches the games and checks local-service at once, without waiting for the VPN. A games fetch from before the return does not hold up the new one. Its late answer is dropped once a newer one has been shown, and its late failure once a newer fetch has started. Scores are fetched at once too (Client#461): an unanswered scores fetch from before the return does not hold up the new one, and its late answer is dropped once a newer one has been applied. A warning from before the return is cleared, and nothing is checked while the app is in the background. On a start or a return with the VPN wanted and not yet connected or failed, a check that gets no answer is retried every 2 s and reported only once the VPN has settled, or after 30 s. A refusal (401, 403, certificate) is reported at once.


- **Standalone (no local-service on LAN):** the client runs its bundled `wireproxy` locally on `127.0.0.1`, stores the profile in OS-protected storage, and routes its own viewing traffic through the VPN (first-party API calls follow the policy above).
- **With local-service on LAN:** the exit device also opens its LAN-facing TLS CONNECT proxy (`VpnExitProxy`) and registers with `local-service`, including the per-session certificate fingerprint. Watching clients (including Android TV) route both `local-service` scrapes and their own internet HTTP/video traffic through that proxy after pinning the fingerprint and presenting their Auth0 access token inside TLS, so every device shares one VPN exit IP. Authorised callers may reach any remote host through that exit (no host allow-list).

### Firewall rules for a LAN exit

`VpnExitProxy` binds an ephemeral TCP port on the exit device's LAN IPv4 address (`0` lets the OS pick a free port), so LAN clients must be permitted to reach that port inbound:

- **Windows (MSIX):** `VardyParty/Platforms/Windows/Package.appxmanifest` declares a `desktop2:FirewallRules` (`windows.firewallRules`) package extension allowing inbound TCP on `domainAndPrivate` profiles for the app executable.
- **Linux (`ufw`):** Because the proxy port is ephemeral, allow inbound TCP from the private LAN subnet on a Linux exit when `ufw` is enabled (adjust the CIDR to match your LAN):

  ```bash
  sudo ufw allow from 192.168.0.0/16 to any proto tcp
  ```

  (Use `10.0.0.0/8` or `172.16.0.0/12` if your LAN uses those RFC1918 ranges.)

DNS-over-HTTPS stays off for tunneled connections. Hostnames are sent directly over `CONNECT` so the exit resolves DNS inside the WireGuard tunnel using the profile's `DNS` line. If the tunnel is unavailable on a device that is committed to the exit, its internet connections fail closed rather than falling back to the ISP network (rules below).

## When traffic is blocked and when it is direct

Fail closed has one rule, stated once:

> Fail closed applies to the **exit owner** and to any device that has **routed through the exit in this process** (an *adopted* device). A device that has never adopted an exit stays direct, does not turn Use VPN on, and shows `VPN exit is not available.` A saved or switched **On** is blocked all the same (see the end of this section).

The code keeps this as one latch, `_hasAdoptedExit` in `VpnCoordinator`. It is set where the route is installed (a watcher installs the remote exit dialer, or an owner finishes supplying) and reset when VPN is turned off or the exit is cleared. A displaced owner (another device became the exit) keeps the latch, so a device that was routing through the VPN exit never silently goes direct.

**An exit that goes away never sends a device direct (Client#531, owner decision 1 Jan 2027).** With **Use VPN** on, saved or by default, a device on another device's exit that loses it (the exit reports off, or its claim goes stale past the grace) fetches the profile from local-service (`GET /vpn/profile`) if it holds none, starts its own tunnel and becomes the exit; several watchers race and the others use the winner. Traffic is blocked until that tunnel is up. A start that fails, or no profile anywhere, leaves the switch on and traffic blocked, says why, and is retried after the retry pause. A device with no tunnel program (iOS, Mac Catalyst) stays blocked. Turning Use VPN off goes direct at once.

```mermaid
stateDiagram-v2
    [*] --> Direct: app starts (latch clear)
    Direct --> Adopted: complete enabled snapshot, route installed
    Direct --> Direct: incomplete snapshot or directory error (status only)
    Adopted --> Adopted: transient directory or carrier error (keep the last route)
    Adopted --> Blocked: enabled snapshot without a tunnel token
    Blocked --> Adopted: next complete snapshot restores the route
    Adopted --> Blocked: authoritative off snapshot, until this device's own tunnel is up
    Blocked --> Adopted: this device's own tunnel is up
    Adopted --> Direct: Use VPN turned off
    Blocked --> Direct: Use VPN turned off
```

| Situation | Never-adopted device | Adopted device or exit owner |
| --- | --- | --- |
| Enabled snapshot with no certificate fingerprint | Direct. `Enabled` stays false. `VPN exit is not available.` | Blocked. `VPN is on. Waiting for a tunnel token; traffic is blocked.` |
| `GET /vpn` fails or times out | Direct. The error text is the status. | Watcher keeps its last route and says `(retrying)`. The attached exit stops its tunnel and is blocked if this lasts 20 s (see *Who holds the key*). A watcher whose route was already dropped is blocked. |
| Tunnel process dies (owner) | Not applicable | Blocked while it restarts (`VPN is reconnecting.`), with backoff of 1s, 2s, 4s and up to 30s before every attempt. The failure streak resets only after the process stayed up for 30s. A saved On stays blocked; with no saved choice, the default still goes back to direct after 45s without verified traffic, including while restarts keep failing. An exit while VPN is turning on, this device is taking the exit over, or a restart is running is kept and acted on once that start has finished; until then the status does not say VPN is on. While the tunnel is gone the LAN exit refuses connections, is not newly attached and is not marked ready again; an exit already attached may still be advertised ready. If the restarted tunnel cannot be attached as the LAN exit again, the device keeps its claim and latest token, closes the carrier and tries again on each poll (stopping its tunnel after 20 s); if another device holds the exit, the poll runs at once and the device stands down as usual. |
| Another device becomes the exit (owner displaced) | Not applicable | A device that does not keep the key is blocked, then routed through the new exit when its snapshot is complete. A focused Android that keeps the key takes the claim back with its tunnel running, and stops it only if that fails, unless the live claim's owner also keeps the key (first holder wins; the later device stands down). |

**Startup window.** The latch is per process. After an app restart a device is never-adopted until its first complete snapshot. The first poll starts at app startup (`MauiProgram` for Windows and Android, `App` for Linux) and runs immediately, not after the first 5s tick, but unless **On** is saved (below), HTTP the app sends before that poll finishes goes direct. That is by design: a device cannot fail closed for an exit it has not heard of yet.

**A saved or switched On holds the block (Client#309, owner decision 23 Dec 2026).** With **Use VPN** saved as On, or once the viewer switches it on, nothing goes direct until a route is up or the switch is turned off, on every device and whether or not it has adopted an exit. The block is installed when the app starts, before the first poll, so the startup window above and the never-adopted rule do not apply to a saved **On**. No local-service, an error from it, another device's claim that is not ready, a tunnel that fails to start, no profile anywhere and a cancelled profile choice all leave the switch on and traffic blocked. This holds while the device becomes the exit too (its claim on another device released, or stale): the route it drops is replaced by the block, not by a direct one (Client#528). First-party API calls still follow the policy above.

## Use VPN default

Same rule on every head (Windows, Android and Android TV, Linux, and `Tools/VardyParty.ProtocolAgent`). `IVpnUsePreferencesStore.LoadUseVpn()` returns `bool?`: **no saved choice until the user picks**. Nothing in the app ever writes the automatic value.

- **No choice, profile known to work: on.** While the coordinator has no saved choice it turns **Use VPN** on by itself only when LocalService reports a stored profile **and** the profile is known to work: a live, ready exit exists (adopt it), or this device's own tunnel is already up. A device that `CanSupply` and finds no live exit tries to start the tunnel from the profile, as an explicit On would, and stays on only if its own traffic check verifies (`MarkRouteVerified`, a TCP connect through the tunnel). The poll gives the new tunnel a grace window of `StageMonitorBudget` (45s) from when it was first seen unverified; past it, an unverified tunnel goes back to direct, saves nothing and waits `AutoStartRetry` before the next automatic start. The same check applies when a verified default tunnel later stops carrying traffic. The snapshot is not evidence for a device's own exit (it shows as ready the moment it attaches). A stored but dead profile (revoked key, no handshake) leaves the app direct. The check never applies to an explicit On, which stays on and fails closed.
- **Otherwise direct**, for a device that has not been on an exit. No profile, no live exit, or a failed start: Use VPN stays off. A failed supplier start goes back to direct and retries after 30s (`AutoStartRetry`).
- **An explicit choice always wins.** Once the user picks On or Off it is saved and the default is never consulted again.
- **Auto-on whose own tunnel does not carry traffic goes back to direct.** The device tears its route down, logs `VPN default turned off`, and does not retry in a loop beyond the 30s supplier retry. An explicit On keeps retrying and fails closed (rules above).
- **Auto-on that loses another device's exit does not go direct (Client#531).** VPN is held on until this device's own traffic verifies or Use VPN goes off; with no tunnel up and no exit, traffic is blocked (rules above). A server recommendation or move does not end the hold, and neither does pausing the app (Android in the background): the device remembers it was on an exit. Nothing is saved.
- **`LocalServiceConnection.WantsVpn` follows the saved choice from construction.** A saved On starts `true` (fail-closed from the first call); a saved Off starts `false`. With **no saved choice it starts `false`**: the default turns on only for a profile known to work, so a device claims the VPN only after its first complete snapshot (or its own verified tunnel) says so. Until then play calls go out with `X-Vardy-Vpn: 0`, the same by-design startup window as app HTTP above. Once the default is on, or the user chose On, stream and candidate traffic fails closed. Pinned by `Constructor_WhenNoChoiceWasSaved_DoesNotClaimTheVpnBeforeTheFirstSnapshot` and `Constructor_WhenOnWasSaved_StaysFailClosedFromTheStart`.
- **One Mullvad key = one live tunnel.** A second device adopts the live exit instead of starting its own (see "Who holds the key"). The Android app releases the exit and stops its tunnel while backgrounded and re-establishes it on return.

## Exit-device load protection

The device that is the exit (the TV, in the 12 Dec 2026 report) also relays the local-service scraper's connections. Each relay used to open a pinned TLS session to the device's own LAN listener (two handshakes and a token check in one process), which with hundreds of relays drove JNI pressure and explicit GCs: playback stuttered and the TV hit two ANRs. Three limits keep the relay from starving playback:

| Limit | Where | Rule |
| --- | --- | --- |
| Direct tunnel dial | `VpnCarrierRequest.LocalExit` | When this device is the exit, the carrier dials the same Mullvad (wireproxy) dialer as the listener directly, with no LAN hop. A down tunnel still fails closed. |
| Relay cap | `VpnRelayGuard.TryEnterRelay` | At most 24 relays (`MaxActiveRelays`) open at once for hosts that have never opened. Hosts of a family that already opened (the page, the stream) are never refused. The guard remembers at most 512 failing hosts (`MaxTrackedHosts`: stale, un-backed-off hosts first, then the oldest) and 256 opened families (`MaxKnownFamilies`, oldest first). The family is a heuristic, not the public suffix list: a country-code second level or one of a short list of shared-hosting suffixes keeps one more label, so one customer site there does not vouch for its neighbours; an unlisted shared-hosting suffix still groups its customers. |
| Download budget | `VpnRelayThrottle` | One shared 1.5 MB/s budget for relayed downloads across all relays. |

The stream the device itself plays does not go through the carrier, so none of these limits apply to playback.

## Who holds the key

There is one VPN profile and therefore one session at a time. Who may run that session:

- **Android in the background** releases the LocalService exit claim and stops its own tunnel process and the stream. Use VPN stays on (it is never persisted off). On resume the tunnel restarts if Use VPN is still on, and this device re-attaches only if the exit is free, with no takeover of another device's live exit.
- **A focused Android on its own tunnel keeps the key.** No other device becomes the exit while that is true, and a claim local-service shows as someone else's is taken back with the tunnel running. It stops only as the next bullet says.
- **An exit runs its tunnel only while local-service holds its claim ready (Client#439, Client#444, every platform, focused Android included).** This is one rule for every state; it accepts that a problem with local-service blocks this device's traffic, also in a home with one device. The device blocks its traffic, stops its tunnel, keeps Use VPN on (an unsaved default included) and tries again each 5s poll:
  - **At once** when another device can take the exit at once: an attach fails at turn-on or when local-service first appears (the tunnel stops before the failed claim is released), local-service has released the claim, or the claim is now another device's (a focused key holder takes it back first with its tunnel running, and stops if that fails).
  - **20 s after** the claim may have stopped being ready (10 s short of the 30 s stale-claim grace): the tunnel exited, the carrier to local-service dropped, the claim reads not ready, or local-service did not answer. One timer, on the monotonic clock, ended only by a confirmed claim. A refused read while the carrier is up does not count.
The tunnel is started again only once local-service has accepted this device's claim, and before the exit is marked ready. If the claim is another device's by then, this device watches it. Turning VPN off and on with no local-service starts the tunnel alone, as before. A local-service that answers with an error (401, 403, 503) at turn-on or to a device running alone counts as a failed attach (Client#453); a failure before anything is sent, such as having no token, is not an answer. A device to which nothing answers (not found, or its certificate refused) runs alone, and so again does one that never held a claim once nothing answers two polls in a row.
- **A device that does not keep the key** (Windows, or an Android that is not in front) stops its own tunnel and routes through a live exit (`StandDownForLiveExitAsync`) instead of keeping a second session on the same key. While the TV holds the key, Windows plays through the TV's exit. Other clients show the existing "no LocalService running" status when no exit is available; there is no new waiting state or message.
- **Two focused Android devices:** the first holder keeps the key. The claim records `ownerKeepsKey` (set on enable, echoed by `GET /vpn`; older LocalService omits it, treated as false). A second focused Android that finds another key holder's live claim does not take it over: it stands down and plays through the winner's exit. A focused key holder still takes the claim back from a non-holder (for example Windows, briefly, after a LocalService restart). A first holder whose claim is not live for the stale grace is taken over.

```mermaid
sequenceDiagram
    participant Client
    participant LocalService
    participant Auth0Keys as Auth0 signing keys
    Client->>LocalService: GET /vpn with Bearer
    LocalService->>Auth0Keys: Validate JWT
    Auth0Keys-->>LocalService: Signature and stream-viewer role
    LocalService-->>Client: enabled, exit device, server label
```


## Exit proxy authentication

The LAN exit proxy listens with TLS and a per-session self-signed certificate. LocalService publishes the certificate's SHA-256 fingerprint on the Auth0-protected `GET /vpn` and `POST /vpn/enable` responses (`exitCertSha256`). Clients pin that fingerprint (`RemoteExitProxyDialer`) and send `Proxy-Authorization: Bearer <Auth0 access token>` only after the handshake; a wrong fingerprint is refused before credentials are written. The proxy does not accept the tunnel token as a credential: it asks LocalService `GET /vpn` with the presented Bearer, which enforces the same Auth0 issuer, audience, signature, and expiry checks as the other protected routes.

`GET /vpn` never includes `tunnelToken`. The token is still returned on `POST /vpn/enable` so the owner can `POST /vpn/ready` (the route is Auth0-protected, and the token cannot be used at the exit proxy). That hop, and the Auth0 access tokens on every LocalService call, now travel over pinned HTTPS (see "LocalService over HTTPS"). Wireproxy on loopback stays clear and tokenless.

Hardening of the pre-authentication path:

- **Fail closed without a pin.** A bearer is only ever sent inside TLS to a pinned certificate. `HttpConnectTunnel.DialAsync` throws before opening a socket if it is given a bearer and no pin, and a snapshot without `exitCertSha256` is not a live exit (no adoption, no carrier).
- **Fresh token per connection.** The dialer and the carrier take a token *provider* and resolve the Auth0 access token on every dial or relay open, so a refreshed token flows through and nothing is frozen at connect time.
- **Limits.** The proxy caps total connections (256) and connections not yet authorised (64); excess sockets are closed before the TLS handshake. The handshake and the request header share one 10 s budget; a header over 8 KiB gets `431` and the bearer is never passed on.
- **Authenticator.** Each distinct bearer triggers at most one in-flight LocalService call (single flight); accepted results are cached for 30 s, denials for 5 s, the cache holds at most 1024 entries (expired entries pruned first, nothing cached if still full) and bearers over 4096 characters are refused without a call.
- **Certificate.** ECDSA P-256 (cheap handshake). The key is generated in memory; Windows Schannel cannot use an ephemeral key set for a server key, so it round-trips through the default key set, which Windows deletes when the certificate is disposed. `Stop()` disposes the certificate (idempotent); a crash can leave an orphaned user key-store file, which is never reused because every start makes a new key.


## LocalService over HTTPS

LocalService now serves HTTPS with its own certificate, and every Client talks to it over HTTPS and pins that certificate. This closes the gap noted above (Auth0 access tokens, the enable response and the `/vpn/tunnel` upgrade used to cross the LAN in clear).

**LocalService side (M3U8-resolver).** The certificate is self-generated, ECDSA P-256, valid for 20 years. Nothing trusts it by chain or by date; clients pin the SHA-256 of its DER, so validity only has to outlast the install. It is sealed with the same Data Protection keys as the saved host-share credentials (`tls-cert.dat` beside `host-share.dat`, owner-only, DPAPI-wrapped keys on Windows), never in source or in a package, so the fingerprint is stable across restarts. Deleting the file is the explicit way to rotate; a file that is confirmed corrupt or cannot be unsealed is replaced and logged (every pinned client then refuses it until its user trusts the new one). A transient read failure is retried and, if it still fails, leaves the file and serves an in-memory certificate for that run so the next start can recover the same identity. The HTTPS port is the next free one of 5020, 5138, 5274, 5418 and 5572, all inside the existing 5019-5573 firewall range (the Windows service also opens a rule for the exact port). Kestrel owns the sockets, so Windows needs no http.sys URL ACL or certificate binding. Discovery replies carry `httpsPort` and `certSha256`; `/health` carries the same.

**How a Client learns the pin: trust on first use (TOFU).** The options, in the order asked for:

1. *Auth0-authenticated Vardy Party API.* LocalService does not register with the API today: it has no identity there and only receives the user's API token when a Client shares it for relay hosting. A pin from the API would need a new API endpoint and a LocalService identity, so it is not available without an API change.
2. *An existing authenticated pairing step.* There is none for LAN Client to LocalService. Discovery is an unauthenticated UDP broadcast (and mDNS), and the invite-code pairing is the user-to-user relay, not this link.
3. *TOFU with a stored pin* (chosen). On first contact the Client does a TLS handshake that carries no credential and records the SHA-256 of the certificate presented. If the discovery reply announced a fingerprint it must equal the presented certificate, otherwise nothing is pinned. The pin is stored per device (MAUI Preferences on Android, Android TV, Windows, iOS and Mac Catalyst; a JSON file on Linux) and only changes when the user taps **Reset trusted local-service** in the menu. A different certificate afterwards is refused with no credential sent and the menu says why. An unreadable pin file refuses everything until reset.

Residual risk: a machine on the LAN that answers the very first discovery and presents its own certificate before the real LocalService has been trusted gets pinned, and would receive credentials. Before this change every Client sent its bearer in clear to whoever answered discovery, so this is strictly stronger, but it is not as strong as option 1. Option 1 (LocalService registers its fingerprint with the API under the user's Auth0 identity) is the follow-up that removes it and needs a decision.

**New clients are HTTPS-only.** A Client never sends an Auth0 bearer, or any other credential, to LocalService over plain HTTP, pinned or not. `LocalServiceTlsGuardHandler` throws before the request is sent, discovery ignores a LocalService that offers only HTTP (it keeps reading so a later HTTPS responder can still be chosen), a cached `http://` endpoint is dropped, and first contact is always a credential-free TLS handshake. The menu note says the local-service needs updating when an HTTP-only responder is all that answered; otherwise the existing "Local service unavailable" message stands. The VPN carrier uses `wss://` pinned to the same certificate and refuses a cleartext `ws://` once trust is wired. The deprecated plain-HTTP listener on LocalService remains for older Clients only.

**Plain HTTP stays for one release** for older Clients. It is marked deprecated: every response over it carries `Deprecation: true` and a `Warning: 299` header, `/health` reports `httpDeprecated`, and the startup log says so. `Tls:HttpEnabled=false` turns LAN HTTP off now; a loopback listener stays so remote-compute self-calls to `http://127.0.0.1` keep working. Keeping it does not weaken the new Clients (they never use it once pinned); it only leaves older Clients as exposed as they were.

**Platforms.** One code path serves all of them: Android and Android TV, Windows, Linux, macOS (Mac Catalyst) and iOS use `LocalServiceHttp` (a `SocketsHttpHandler` with the pin as its certificate callback) for LocalService calls and `ClientWebSocket` with the pin for the carrier. LocalService is covered on the Windows MSIX service, the Linux snap and the tarball: certificate storage follows the host-share file, the firewall range already covers the HTTPS ports. The Linux snaps are `confinement: classic`, so their interface plugs (`network-bind`, `avahi-observe`) are not enforced; inbound reachability is controlled by the host firewall (see "Firewall rules for a LAN exit").

## Android TV

Android TV runs the tunnel itself with the profile fetched via `GET /vpn/profile`. It never shows a picker. The TV bundles `libwireproxy.so` and supplies through the same `VpnCoordinator` path as a desktop or phone (`WireProxyHost`). iOS and Mac Catalyst stay excluded: they do not supply and they do not route.

Turning **Use VPN** on is the only place a profile is supplied. The 5s poll only adopts and watches an exit that is already live.

| What the TV finds | Switch and status |
| --- | --- |
| Another device already owns a live exit | Adopts that exit. On, `VPN is on. Using another device's exit: <device>.` (the device that is the exit reads `VPN is on. This device is the exit: <device>.`) The TV does not take the exit over. |
| No live exit, and a profile on this device or from `GET /vpn/profile` | Starts the tunnel and becomes the LAN exit. |
| No profile on this device and none from the local-service | Off. `No WireGuard profile available from the local-service.` No picker is raised. |

When the TV is watching an exit another device runs, there are two tunnels:

1. The TV tunnel, from the Android TV to the exit device. The local-service sends the hostname `CONNECT` along this tunnel.
2. The VPN tunnel, from the exit device to the provider. One profile, so every client of that local-service shares this exit.

When the TV itself is the exit, the VPN tunnel runs on the TV and the local-service reaches it on the LAN exit proxy. Calls between the TV and the local-service stay ordinary Auth0 HTTP on the LAN. A second client adds a tunnel of its own to that same exit and still uses that one VPN tunnel.

```mermaid
sequenceDiagram
    participant TV
    participant LocalService
    participant Exit as Exit device
    participant Provider
    participant CDN
    TV->>Exit: Tunnel is up
    TV->>LocalService: GET /vpn
    LocalService-->>TV: enabled
    TV->>LocalService: POST /mp and the video request
    LocalService->>TV: CONNECT hostname
    TV->>Exit: CONNECT hostname, carried on the TV tunnel
    Exit->>Exit: Resolve with the profile DNS
    Exit->>Provider: WireGuard
    Provider->>CDN: The request
    CDN-->>Exit: Response
    Exit-->>TV: Response on the same tunnel
    TV-->>LocalService: Response
    LocalService-->>TV: Playlist and video
```

If the exit device is offline, the local-service fails the stream. It does not fetch on the normal network.

## DNS

While **Use VPN** is on, DNS-over-HTTPS is suspended for connections that use the exit. The saved DoH switch is left as the user set it and applies again after VPN is turned off.

`PlayDns.SuppressWhenPopProxy` already clears the client DoH template when a pop proxy is set. VPN uses that proxy, so Chrome on the local-service does not resolve the name itself. The exit device resolves with the `DNS` value in the VPN profile, inside the tunnel. That line is what carries provider content blocking. If the provider's profile generator offers content blocking, set it to **None** so a blocker does not drop a CDN the player needs.

```mermaid
flowchart TD
    start[Stream connection] --> vpn{Use VPN enabled?}
    vpn -->|no| doh[Client DNS-over-HTTPS preference]
    vpn -->|yes| clear[Clear the DoH template]
    clear --> connect[Send the hostname along the TV tunnel]
    connect --> tunnel[Exit device resolves with the profile DNS inside the VPN tunnel]
```

## Turn VPN off

`POST /vpn/disable` stops forcing clients through the exit. The exit device closes the VPN tunnel. The stored profile can remain until `DELETE /vpn/profile`. Clients go back to their own network, and the saved DoH preference applies again.

Off is **per-Client**, not household. This single shared profile is a stop-gap until there is a profile per Auth0 user or profile management. Turning **Use VPN** off on a device that is watching the exit (e.g. Android TV) only detaches its own route, stays at `VPN is off.` (or `VPN is off. A profile is available to use.` when the local-service holds a profile), flips the DoH row back on immediately, persists "off" for that device, and never calls `POST /vpn/disable` — the shared exit stays up for the other devices. Turning the same switch on again re-adopts the still-live exit (even on a device that can supply a profile, so it does not hijack a live exit). Only the exit owner stops the shared exit: `POST /vpn/disable` stops forcing clients through the exit, the exit device closes the VPN tunnel, and the stored profile can remain until `DELETE /vpn/profile`. Clients go back to their own network, and the saved DoH preference applies again. The persisted per-device opt-out also survives an app restart: a device that turned VPN off does not silently re-adopt when the next complete snapshot arrives.

## Bundled wireproxy

The tunnel program is a pinned, SHA-256-verified `wireproxy` build (a fork of the upstream project). `Directory.WireProxy.targets` obtains it at build time into `%TEMP%/vardyparty-wireproxy-v<version>` and packages it with the Windows MSIX, the Linux package and snap, and the Android APK.

- **Every platform** builds windtf/wireproxy from the pinned, SHA-256-verified source archive with `Tools/wireproxy-android/build.ps1` (Windows x64, Linux x64/arm64 and the three Android ABIs) and checks each built file against its pin.
- **Open-failure reason (local-service#49):** `0003-open-failure-reason.patch` makes the HTTP proxy answer a failed dial with `502` and `X-Vardy-Open-Failed: dns|refused|timeout|no-route` (no header when it is none of those). The exit proxy passes the header on, and the carrier adds it as `reason` on `open-failed`; only those four values are ever sent. `smoke.ps1` checks the built program against a tunnel on the same machine.
- **Android:** do **not** ship the Linux ELF renamed as `libwireproxy.so`. That binary calls Landlock at startup; Android seccomp kills it with `SIGSYS` (exit 2), so Use VPN as exit fails. The build for `GOOS=android` adds a drop-sandbox patch (skip Landlock / pledge on Android). `armeabi-v7a` and `x86_64` need the Android NDK (cgo); `arm64-v8a` is pure Go. On 32-bit Android (API ≤ 10) the Go 1.26 runtime must also avoid `futex_time64` — app seccomp kills that with exit 159 instead of returning ENOSYS (`golang/go#83366`); the build script patches a private GOROOT for those ABIs. Output SHA-256 values are pinned in `Directory.WireProxy.targets` — bump them together when the tag, patch, Go toolchain, or NDK changes.
- The version and per-platform SHA-256 values are pinned together in `Directory.WireProxy.targets`. Bump them in the same change and refresh every hash.
- Building needs `pwsh`, `git`, `tar` and Go (on `PATH` or in the default install folder) on the build machine; Go fetches toolchain 1.26.0 itself. Android cgo ABIs also need an NDK under `%LOCALAPPDATA%\Android\Sdk\ndk` or `ANDROID_NDK_HOME`.
- Pass `-p:BundleWireProxy=false` for an offline build. The app then resolves the program from `VARDY_WIREPROXY`, beside the app, or on `PATH`.
- At runtime the config (which holds the private key) is written to a per-run folder named `vardy-vpn-<process id>-<guid>` with owner-only permissions on Unix. On Windows the Job Object (kill on close) takes the process tree down with the app, even after a crash. A start sweeps folders left behind by processes that no longer exist. On Android API 28 the binary is staged under app private storage before exec; API 29+ W^X may later require exec from `nativeLibraryDir` instead.

## Code layout: `VpnCoordinator` and its collaborators (13 Dec 2026)

`IVpnCoordinator` is one facade, and `VpnCoordinator` still owns the shared state (the `_hasAdoptedExit` latch, `_weAreExit`, the tunnel token, `_conf`, the `_gate` lock) and the rules that derive `ConnectionState` and `Status`. Three internal collaborators in `VardyParty.Hosting/Infrastructure/Vpn` hold the behaviour that used to be inline. The code was moved, not changed: `VpnProfileSupply` and `VpnCarrierLifecycle` reach the coordinator's state through the `_c` reference, so the rules in this document still read as one machine.

| Type | Owns |
| --- | --- |
| `VpnStatusPublisher` | The `Changed` event, the count of changes announced (`ChangeCount`) and the last published state key that suppresses repeats. No I/O and no VPN rules. `VpnCoordinator.PublishStateIfMoved` still derives the state, computes the key and does the logging and exit-stage reporting around it; `VpnStatusPublisher.TryMove` stores the key and `Announce` / `Raise` notify subscribers. |
| `VpnProfileSupply` | Storing a WireGuard profile and turning Use VPN on and off: `SetEnabledAsync`, `SupplyProfileAsync`, `DisableAsync`. |
| `VpnCarrierLifecycle` | The directory refresh and probe, attaching this device's exit to LocalService, adopting or watching another device's live exit, becoming the exit, and starting the carrier or detaching on reconnect. |

```mermaid
flowchart LR
  ui[UI, home chip, toast] -->|IVpnCoordinator| facade[VpnCoordinator]
  facade --> supply[VpnProfileSupply]
  facade --> carrier[VpnCarrierLifecycle]
  facade --> pub[VpnStatusPublisher]
  supply -->|state through _c| facade
  carrier -->|state through _c| facade
  facade -->|PublishStateIfMoved: key moved| pub
  pub -->|Changed| ui
  pub -->|Changed| transport[IVpnClientTransport and PlaybackCookieJar]
```

The playback side relies on this: the route (`IVpnClientTransport.IsActive`) is installed before `Changed` is raised for `Connected`, and the block before it is raised for `Reconnecting`, which is what `PlaybackCookieJar` and the Windows attach route rule read (see `STREAM_PLAYBACK_RULES.md`, "Windows attach"). A known cost of the split is that the collaborators write coordinator fields directly; a `VpnState` object that owns those fields is tracked as a follow-up.

## Location in the video overlay

The overlay shows an exit location only while VPN is on. `GeoLocationProbe` asks a public IP/geo JSON host through the VPN-aware HTTP transport (a provider exit-assert URL only when the loaded WireGuard Endpoint is a known provider relay — same rule as LocalService `egress.probe`), at most once every 10 minutes and only when `IVpnCoordinator.ConnectionState` is `VpnConnectionState.Connected`. When VPN is off, `EnsureFreshAsync` returns without making a network request so the device's real ISP IP is never sent. A failure is silent. Turning VPN off clears the cached result immediately (and discards any in-flight response), switching the tunnel drops the old result so a stale exit is never shown, and `PlayerChromeText` omits the `Location:` row whenever VPN is not on.

## VPN indicator on the home screen

The home header shows a small chip left of the clock + menu on every head (Android and Android TV, Windows, Linux all host the same `HomeView`). It is drawn from `IVpnCoordinator.ConnectionState` through the pure mapping `VpnIndicator.From` in `VardyParty.Presentation`, never from the **Use VPN** switch's persisted preference. The chip is **drawn only while Use VPN is on**, with one exception below (the coordinator is committed — `_vpn.Enabled`, the same value the switch reads): while the switch is off — or the probe found no exit and the switch snapped back — the header shows no chip at all, and the status row carries the reason (`VPN exit is not available.` etc).

| `ConnectionState` | Chip | Meaning |
| --- | --- | --- |
| `Connected` | green, `✓ VPN connected` | A real tunnel or exit is the installed route and the blocking dialer is not. This is the coordinator's existing success path (tunnel up and, for a watcher, the exit dialer installed). |
| `Reconnecting` | amber, `⚠ VPN not connected · reconnecting` | Traffic is blocked while the tunnel or exit comes back (exit not ready, waiting for a token, tunnel restart, exit check failed). |
| `Off` | *no chip* | VPN is off, or this device never adopted an exit (`VPN exit is not available.`), so traffic goes direct. The header is chip-free; the muted `○ VPN off` look is no longer rendered by the header. |
| `Off` with `StartFailed` | amber, `⚠ VPN off · it could not start, trying again` | The VPN that turns itself on could not start and will be tried again (Client#457). It goes once a retry works or nothing would be retried: no profile, no local-service, another device's claim, or a choice by the viewer. |

On the device that holds the exit, the connected chip also says when other devices are using it: `✓ VPN connected · shared with 1 other device` (or `N other devices`). The count is `IVpnCoordinator.ExitClientCount`, fed by `VpnExitProxy` through `ExitPeerTracker`: a caller counts while it holds a relayed connection and for 30 s after its last one. It counts **addresses, not devices**: two devices behind one address read as one. This device's own addresses (loopback and every address on its own interfaces) are never counted, because its own carrier and a LocalService on the same machine dial the proxy that way, so a single-device setup shows plain ✓ VPN connected. The count is zero on a device that is not the exit, and the extra wording is only added to the connected look. Each time the exit proxy restarts it gets a fresh tracker, so a connection closing late on the old proxy cannot change the new count.

Only `Connected` is drawn as connected, and the chip claims no more than the coordinator measures: there is no extra network probe behind it. The route is installed before `Changed` is raised for `Connected` and the block is installed before it is raised for `Reconnecting` (`VpnCoordinator.PublishStateIfMoved`, announcing through `VpnStatusPublisher`), so the chip does not show connected ahead of a working dialer. Each look differs by glyph and wording as well as colour. The chip is not focusable, so it never joins the Android TV D-pad chain. The same state also drives the "VPN reconnecting" toast over the picture (`VpnReconnectToastPolicy`).

## Self-test on VPN failure

When the Client hits a VPN failure (exit not ready while traffic is blocked, directory/carrier errors while VPN is wanted, or a tunnel CONNECT failure even if HTTP later retries successfully), `VpnCoordinator` calls `POST /vpn/self-test` once (one in flight) and replaces `Status` with the hop-aware diagnostic. **No UI interaction is required** — including on Android TV with a D-pad remote. When this device's tunnel does not start and no exit is left, no self-test runs: the reason stays on the status line and **Run VPN diagnostics** still asks (Client#489, Client#502). A failed takeover of a stale claim says traffic is blocked instead and still runs it. A CONNECT failure also latches `ConnectionState` to `Reconnecting` until a dial succeeds (or VPN is turned off). A failed self-test hop (including from a manual **Run VPN diagnostics**) does the same only where it is about this device's own path: a device on another device's exit takes every tunnel-path hop, the attached exit owner only `proxy.*` and `egress.*`, and every other device none (Client#485), so local-service saying its own VPN is off never fails a tunnel it is not part of; those are shown as a `local-service reports:` line. An answer that arrives after this device has attached its exit since the run asked is dropped and the check is asked again (Client#488). Any `VPN self-test…` / `VPN CONNECT failed…` / `Running VPN diagnostics…` status is held against the 5s directory poll so it is not wiped by a healthy exit line before it can be read. Home also has a **Run VPN diagnostics** menu button, shown only while Use VPN is on (hidden when off so TV D-pad skips it), focusable in the settings drawer for remotes, that triggers the same path on demand. Status text is shown on `VpnStatus` only.

The service checks hops in order and stops at the first break:

1. `vpn.enabled` — VPN requires the exit
2. `profile.readable` — sealed WireGuard profile can be read from disk
3. `conf.valid` — stored conf unseals and parses as a single WireGuard peer (Interface PrivateKey / Address / DNS, one Peer PublicKey / Endpoint); session `ServerLabel` / exit device must match the conf. Detail is device + Endpoint + DNS only — never the private key
4. `connection.id` — `X-Vardy-Connection` present
5. `tunnel.connected` — this client's `/vpn/tunnel` websocket is open
6. `exit.ready` — exit owner marked ready and its tunnel is still up
7. `proxy.open` — LocalService opened the loopback CONNECT proxy for that tunnel
8. `egress.probe` — HTTP geo/IP JSON through the proxy (CONNECT over the client tunnel). Generic WireGuard profiles use a public IP/geo host; when Peer Endpoint is a known provider relay, the provider exit-assert URL is used and a non-exit public IP fails the hop. Status text never names the provider.

The Client additionally validates the conf it loads into wireproxy (`conf.local`) with the same field rules before accepting a green service report, so a truncated or wrong file on the device is named even if LocalService still looks fine.

A failure never collapses to a bare "failed": `failedHop` plus `error` name the break (for example `conf.valid` / "WireGuard profile is missing Peer Endpoint", or `tunnel.connected` / "this client's VPN tunnel websocket is not connected"). When the proxy opened but the probe did not, `viaVpn` is true so the Client can say the proxy was open.

## A saved "Use VPN: On" with no exit (Dec 2026)

A restart with an explicit saved On and no live exit anywhere used to leave the device waiting: the
chip hid (state Off while `Enabled` was false), LocalService still refused every ask with 503
"vpn exit is offline", and nothing started the exit. Now:

- A cold start with a saved On, no live exit, no other device's live claim, a profile on LocalService,
  and the exit role not suspended (not in the background) starts this device's exit like the toggle
  does. It stays fail-closed until traffic is proven through the route. A failed start keeps Use VPN on,
  says why on the status line, also while it waits out the retry pause (Client#529), and retries on the 30 s
  `AutoStartRetry` pause. Nothing new is saved. Traffic stays blocked through the failed start and its
  pause (Client#293). A start that fails because another device's claim was released waits the same pause
  (Client#532); it does not hold back using another device's exit.
- A saved On with its own stored profile does not need LocalService (Client#294): after two polls in which
  nothing answers, or its certificate is refused, this device starts its own tunnel (standalone) and attaches
  when the service is back. A restart also takes back its own unready claim at once, without the 30 s grace.
- When LocalService refuses to store the profile (403, Client#298), this device stops its tunnel and blocks its
  traffic (Client#444), the status says the service's reason, and a
  search the service refuses says the service's reason. A search refused outright ends after its two
  retries without sweeping every catalog page again.
- The header (`X-Vardy-Vpn`), the chip and the Menu switch all follow the choice: wants VPN and no exit
  is `Reconnecting`, never `Off`.
- A 503 `vpn exit is offline`, `no vpn profile on this local-service` or `vpn egress not verified` on
  /play, /v2 or /mp is `LocalServiceUnavailableReason.VpnRefused`: Deferred, never a stream verdict,
  never marks a row dead, never counted as tested, and the walk stops at the first refusal. The session ends with its own outcome
  (`VpnRefused`, banner "VPN is on but no exit is available yet. Try again in a moment."), not "local service
  unavailable": the service is healthy. When the refusal was only "vpn exit is offline", the same game is picked again by itself, once, when the exit
  connects within 2 minutes (`VpnExitRetry`, Client#210); picking anything else, turning Use VPN off, signing out, or the game leaving the board drops it.
- Media playback follows the wish, not the live state: while Use VPN is on the player never uses the platform's own
  data source, even with no exit up (`PlaybackSourcePolicy`). The stream, playback and probe HTTP clients refuse a
  request rather than send it direct while Use VPN is wanted and no route or block is installed. This covers a
  never-adopted device too; its other traffic still follows the rule in "When traffic is blocked".
- Startup logs one "VPN startup decision" line (choice, can-supply, has-profile, will-start and why);
  a wanted-but-no-exit state older than 10 s logs a warning (at most one a minute).

## The best server (Client#424)

The owner publishes the best server **name**, one value that all accounts read, from
the tester tool; the Client only reads it and has no way to publish. It asks the API
(`GET /api/vpn/best-server`, `{ "server": "<name>", "measuredAt": "<UTC>" }`,
404 when none). `VpnServerFollower` looks the name up in the provider's public
relay list and rewrites the `[Peer]` PublicKey and Endpoint of this device's own
profile (`WireGuardPeerSwap`). `[Interface]` never changes and the API never
supplies a key or address.

**At start (Client#457).** Before the first tunnel a process starts for itself,
`VpnStartServer` asks for the recommendation and reads the relay list, both
without waiting for the VPN, for at most 5 seconds, and the tunnel connects once:
to the recommended server, else to the saved one. A profile picked by hand is
not replaced, and nothing is asked. The saved profile changes only once the new
route has carried traffic; if it carries none within 45 seconds, the saved server
is started again and that recommendation is not tried for an hour, while the app
runs: this is not remembered across a restart. Finds and players wait meanwhile. An answer that comes too late is acted on by the rules below. A tunnel
started because the viewer switches VPN on or picks a profile is not affected.

After that it asks every 5 minutes, and at once when the presence socket announces a saved
server (Client#455, see "Announced changes" in `ARCHITECTURE.md`). The
announcement changes only when it asks: the conditions below are the same. An
answer older than one already used (by `X-Change-Version`, a missing one
included) is ignored for 7 minutes after that version was first seen (the API's
5 minute override window and KV propagation). After that it applies, so a header
that stops coming does not keep the old recommendation until a restart
(Client#466); with the 5 minute poll that is within 10 minutes. A request that
gets no answer never replaces an answer that carried a version. While an
announced server is still being asked for, nothing moves.

It moves as soon as it is told (Client#456), when all of these hold:

- Use VPN is on and this device runs a proven tunnel of its own. Watching
  devices follow the exit owner as before. LocalService plays no part.
- No player is open (`ViewingActivity`; a Find or a player started during the
  move waits for it), and no other device relays through this one. A Find that
  runs does not hold the move: it is stopped and run again on the new server.
- Unless this device's own Find runs, no LocalService is fetching through this
  device's exit, on this machine or another: no relay it asked for has opened or moved data, and nothing on this
  device's own address has used the exit proxy, for 30 seconds
  (`ExitPeerTracker.Window`). An idle open relay does not count.
- The viewer has not picked a profile by hand. Replacing a profile already in
  use is a hand pick, recorded once the profile has been applied; the first
  profile on a device is not, and removing the picked profile ends the pick. The
  menu offers **Use the best server automatically** to undo it.
- The current profile is a plain (not multihop) profile for a relay in the list,
  and the recommended name is an active relay in that list.

Traffic is blocked, never direct, while the tunnel restarts; if it will not
restart, the previous profile is put back. A tunnel coming up says nothing about
the server (WireGuard starts without a handshake), so the new route has to carry
traffic within 45 seconds, or the previous profile is restarted. The new profile
is saved only once that happens, so an app closed meanwhile starts on the
previous one, and Finds wait until the matter is settled. A server that was tried
is not tried again for an hour (the app does not remember this across a restart).
A move never ends a Use VPN that is on only by default (no saved choice): the
default does not go back to direct until a tunnel has verified traffic again,
and a failed restart is retried with traffic blocked. A profile picked by hand
that is refused while a new server is unproven changes nothing: the move goes on.
`measuredAt` is not used: a recommendation has no expiry.

A move that is held back is said in the menu, with the reason: something is
playing, other devices or a local-service use the exit, or the
server did not work a moment ago (Client#457). While one is held the client looks
again every 30 seconds. After a move the new server is named in the menu and
video info, in the diagnostics line, and logged.

A tunnel program that is not ready in time is started once more at once. If the
VPN that turns itself on (no saved choice) still cannot start, the device stays
off it, the home chip and status say so, and it is tried again (Client#457).

### After the exit changes (Client#456)

Links and cookies can be tied to the address they were asked from, so after any
change of exit (a move, a profile picked by hand, Use VPN on or off, another
device's exit taken over, lost or moved) nothing resolved through the old one is
used again. `LocalServiceConnection.ExitGeneration` counts the changes; a
blocked route is not one, and neither is the same server's tunnel started again.
The playback rules are in `STREAM_PLAYBACK_RULES.md`, "Exit changes".

- Cookies are cleared with the route.
- Every resolved link carries the generation it was asked under. A cached,
  warmed, harvested or switch-back link from an earlier one is asked for again.
- A Find with no player open is stopped and run again, so every stream is tested
  again. Recent working and failed marks for hosts and pages are forgotten.
- An open player is not touched: not stopped, reloaded or moved. The next switch
  or Next resolves afresh.

Known limits:

- With a player open, an exit change tests again only streams that were in the
  pool. A stream that failed in the search is asked again only by the live-game
  sweep, and a page confirmed empty is not asked again in that session.
- A viewer on another device who pauses for more than 30 seconds, with no
  connection held open, stops counting, so the exit can be moved under the pause.
- A server that carried traffic and stops later is not replaced automatically:
  nothing moves while the tunnel is not verified.
