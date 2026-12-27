# VPN / local-service protocol

Status: Draft.

This document specifies the protocol between a Client and a Server (local-service)
for VPN claim, exit, transport, play gating, stream-list discovery, and route
marking. The key words MUST, MUST NOT, SHOULD, SHOULD NOT, and MAY are to be
interpreted as described in RFC 2119.

Each requirement has a stable rule ID. `SRV-*` is a Server requirement. `CLI-*`
is a Client requirement. Conformance tests identify the rule under test with that
ID. **MUST** and **MUST NOT** rules are binding. **SHOULD** and **SHOULD NOT**
rules are binding where the behaviour is observable.

Header names, path components, field names, and wire stage names are specified
literally. Placeholders follow RFC 2606
(`example.invalid`) or the form `<origin>`, `<exit-endpoint>`.

---

## 1. Parties and terms

| Term | Meaning |
|---|---|
| **Server** (local-service) | The process that accepts the messages in §4, stores the profile, holds the claim, originates fetches on behalf of a Client, and relays through the Exit. |
| **Client** | A process identified by `X-Vardy-Connection: <id>` (one identifier per process). |
| **Identity Provider** | The issuer of the bearer presented on Server routes (SRV-SEC-01). |
| **Owner** / **Exit** | The Client holding the claim. Its tunnel is the network exit for every Client that wants VPN. |
| **Watcher** | A Client that wants VPN and is not the Owner. It uses the live Exit. |
| **Origin** | A remote host from which a stream page or related first-party resources are obtained. |
| **Player Host** | A remote host that serves playback media or a player. |
| **Tracker Host** | A remote host used for analytics, advertising, or other non-playback traffic. |
| **profile** | The single tunnel configuration for the shared VPN key, stored sealed by the Server. |
| **claim** | The Server's record that one Client runs the tunnel for the key (`Enabled`). |
| **live Exit** | The claim is enabled, the Owner has marked it ready with the tunnel token, and the Owner's carrier is connected. |
| **focus-keyed Client** | A Client whose platform reports when it enters and leaves the foreground. Other Clients are always treated as in the foreground. |
| **focused key holder** | A focus-keyed Owner in the foreground with its own tunnel running (`ownerKeepsKey: true`). |
| **carrier** | A Client WebSocket to `/vpn/tunnel`. The Server sends relay `open` frames on it; the Client dials the Exit for them. |
| **measurement tunnel** | A second tunnel the Exit runs, to another server of the same provider, on its own key. Only measurement traffic crosses it (§8). |
| **server measurement** | Testing servers to recommend one (§8). It changes nothing by itself. |
| **tunnel token** | A random secret of length `TunnelTokenLength`, minted per claim. It proves claim ownership and authorises the Owner's exit proxy. |
| **VPN preference** | The Client's local setting for whether it wants VPN. Until it is loaded, the Client treats VPN as wanted. |

---

## 2. Timing parameters

| Name | Value | Used by |
|---|---|---|
| `TunnelTokenLength` | 32 bytes | §1, SRV-SEC-03 |
| `ExitCertSha256Length` | 64 hexadecimal characters | SRV-MSG-02 |
| `OwnerGoneGrace` | 30 seconds (monotonic clock) | SRV-GR-01 |
| `StaleClaimGrace` | 30 seconds | CLI-KEY-03 |
| `StageMinimumDwell` | 700 milliseconds | CLI-ST-01 |
| `ConnectFailureThreshold` | 3 | CLI-ST-04 |
| `ConnectFailureWindow` | 20 seconds | CLI-ST-04 |
| `MaxConcurrentDials` | 8 | CLI-RLY-01 |
| `FailuresBeforeBackoff` | 3 | CLI-RLY-01 |
| `RelayBackoff` | 30 seconds | CLI-RLY-01 |
| `DialAttempts` | 2 | CLI-RLY-02 |
| `ChipWait` | 120 seconds | SRV-V2-01 (window backstop only) |
| `WakeBackstop` | 10 seconds | SRV-V2-01 (maximum idle wait, never past the remaining window) |
| `MinCompleteTextLength` | 1500 characters | SRV-V2-02 |
| `NoPlayerAfterComplete` | 8 seconds | SRV-V2-02 |
| `IncompleteReloadAfter` | 12 seconds | SRV-V2-02 |
| `MaxIncompleteReloads` | 2 | SRV-V2-02 |
| `WithoutVpnWindow` | 30 days | CLI-RB-02 |
| `MeasureTunnelStartTimeout` | 20 seconds | CLI-MSR-03 |
| `MeasureTunnelAnswerTimeout` | 25 seconds | SRV-MSR-04 |
| `MeasureTunnelCloseTimeout` | 5 seconds | SRV-MSR-04, CLI-MSR-08 |
| `MeasureTunnelMaxLife` | 6 minutes (from `measure-opened`) | SRV-MSR-04, CLI-MSR-05 |
| `MeasureWatcherIdle` | 60 seconds | CLI-MSR-05 |
| `MeasureWatcherBytes` | 1 MiB | CLI-MSR-05 |
| `MeasureRunTimeout` | 20 minutes | SRV-MSR-06 |
| `MinMeasureSamples` | 4 | SRV-MSR-06 |

---

## 3. Messages, headers, and status codes

All `/vpn*`, `/play`, and `/mp` routes require a valid stream-viewer bearer from
the Identity Provider (SRV-SEC-01). A **secret** is the profile, the tunnel
token, or a request that presents the token. Routes marked **secret** are served
only over HTTPS or loopback (SRV-SEC-02).

### 3.1 Headers

| Header | Sent by | Meaning |
|---|---|---|
| `Authorization: Bearer <token>` | Client | Identity Provider bearer (SRV-SEC-01). |
| `X-Vardy-Connection: <id>` | Client | Process identifier. |
| `X-Vardy-Tunnel-Token: <token>` | Owner (and a Client presenting a token it holds) | Claim ownership. |
| `X-Vardy-Vpn: 0` | Client | VPN preference is off. The header MUST be absent while VPN preference is on or not yet loaded. Absence means the Client wants VPN (CLI-OFF-01, SRV-OFF-01). |
| `X-Vardy-Carrier-Features: measure` | Exit (on `GET /vpn/tunnel`) | This carrier is the Exit itself and can run a measurement tunnel (CLI-MSR-01). |

### 3.2 HTTP and WebSocket messages

| Message | Direction | Body / headers | Answers |
|---|---|---|---|
| `GET /vpn` | C→S | — | `enabled`, `hasProfile`, `exitReady`, `exitDevice`, `serverLabel`, `listenHost`, `listenPort`, `ownerKeepsKey`, `exitCertSha256`, `exitStage{stage,failedAt,reason,atUtc}`, `releaseReason`, `releasedAtUtc`, `egress{…}`, `relayHosts[…]`, `measurement{…}` (§8). MUST NOT carry `tunnelToken` or the profile (SRV-SEC-03). |
| `PUT /vpn/profile` **secret** | C→S | `{conf, takeover}` | 200 stored · 409 `exit profile is in use` + `exitDevice` · 400 bad profile |
| `GET /vpn/profile` **secret** | C→S | — | 200 `{conf}` · 404 none · 503 unreadable |
| `DELETE /vpn/profile?takeover=` **secret** | C→S | `X-Vardy-Tunnel-Token` | 200 · 409 in use |
| `POST /vpn/enable` **secret** | C→S | `{listenHost` (local-network literal), `listenPort, takeover, ownerKeepsKey, exitCertSha256` (`ExitCertSha256Length` hex)`}` + token when rotating | 200 `{tunnelToken, …}` · 409 in use / no profile · 400 bad host, port, or pin |
| `POST /vpn/ready` **secret** | Owner→S | `{ready}` + `X-Vardy-Tunnel-Token` + `X-Vardy-Connection` | 200 `{exitReady}` · 401 wrong token · 409 vpn is off |
| `POST /vpn/stage` **secret** | Owner→S | `{stage, failedAt?, reason?}` + token | 200 · 400 unknown stage · 401 · 409 |
| `POST /vpn/disable` **secret** | C→S | `{takeover}` + token (release-with-token) | 200 `{enabled:false}` · 409 in use |
| `GET /vpn/tunnel` (WebSocket) **secret** | C↔S | Identity Provider bearer + `X-Vardy-Connection` | Frames: S→C `open{id,host,port}`, `data`, `close{id}`; C→S `opened{id}`, `open-failed{id}`, `data`, `close{id}`. Measurement frames: §8. |
| `POST /vpn/self-test` | C→S | `X-Vardy-Connection` | Hop report (`conf.valid`, `connection.id`, `tunnel.connected`, `exit.ready`, `proxy.open`, `egress.probe`) |
| `POST /vpn/measure` **secret** | Owner→S | `X-Vardy-Connection` + `X-Vardy-Tunnel-Token`. Asking states that nothing is playing on the Exit. | 202 started · 401 `not-the-exit-owner` · 409 `already-running`, `playing`, `exit-not-ready`, `exit-cannot-measure`, `no-scraper`, `browser-installing`, `too-few-recent-links` |
| `DELETE /vpn/measure` **secret** | Owner→S | token | 200 stopped (also when no run is under way) · 401 |
| `GET /play/{url}` · `POST /mp` | C→S | `X-Vardy-Connection`; `X-Vardy-Vpn: 0` only while VPN preference is off | 200 stream · **503** while VPN is wanted and the Exit is not live |
| Exit proxy `CONNECT <origin>:<port>` | S or Watcher → Owner | TLS pinned to `exitCertSha256`. The Identity Provider bearer or tunnel token is sent only after the handshake. | 200 tunnel · 403 privileged port · 502 refused upstream |

Secret routes refused over deprecated cleartext from a non-loopback peer answer
**426** with `Upgrade: TLS/1.2, HTTP/1.1` and a JSON body `{error}`, before any
handler runs (SRV-SEC-02).

### 3.3 Stage wire names

The following names are shared by both sides:

`off`, `config`, `tunnel-up`, `handshake-initiated`, `handshake-complete`,
`verifying-traffic`, `connected`, `failed`.

Client display of in-progress stages uses the generic labels: config, tunnel up,
handshake initiated, handshake complete, traffic verified. `connected` is shown
only as specified in CLI-ST-01 and CLI-ST-02.

---

## 4. State machines and transitions

### 4.1 Claim (Server)

```
            enable (no claim, or takeover of a non-live / non-key-holder claim)
   ┌────────┐ ─────────────────────────────▶ ┌──────────────┐  ready+token & carrier up  ┌──────┐
   │  Free  │                                │ Claimed,     │ ─────────────────────────▶ │ Live │
   └────────┘ ◀───────────────────────────── │ owner unseen │                            └──────┘
        ▲        disable/delete with token   └──────────────┘                              │
        │        (or takeover, SRV-KEY-02/03)       ▲  no timer ever releases it (SRV-GR-02) │ carrier drops
        │                                           │                                     ▼
        │   OwnerGoneGrace with no owner (SRV-GR-01) ┌─────────────────┐  owner back within OwnerGoneGrace
        └─────────────────────────────────── │ Claimed, owner  │ ───────────────────────▶ ┌──────┐
             releaseReason = owner-gone      │ gone (grace)    │                          │ Live │
                                             └─────────────────┘                          └──────┘
```

### 4.2 Client

`Off` → (VPN preference on) → own tunnel stages `config → tunnel-up →
handshake-initiated → handshake-complete → verifying-traffic → connected`,
**or** `watcher` (adopts the live Exit) → `Reconnecting` whenever its route is
not proven. Leaving the foreground stops playback, stops the tunnel, and
releases the claim. VPN preference stays on. The tunnel restarts on return to
the foreground.

### 4.3 Play gate (Server, per request)

| Client header | Claim state | Result |
|---|---|---|
| `X-Vardy-Vpn: 0` | any | direct, no refusals (SRV-OFF-01) |
| absent (wants VPN) | no claim | direct (VPN is off on the Server) |
| absent | claimed but not live, or unreadable profile, or caller's carrier down | **503**, never direct (SRV-FC-01) |
| absent | live, caller's carrier up | via the Exit; egress proven (SRV-FC-02, SRV-EG-01) |

---

## 5. Server requirements (SRV)

### Security

- **SRV-SEC-01 MUST** refuse every `/vpn*`, `/play`, and `/mp` call without a valid stream-viewer Identity Provider bearer (401), and MUST reveal no Exit details when it does.
- **SRV-SEC-02 MUST** serve the secret routes (`/vpn/profile`, `/vpn/enable`, `/vpn/ready`, `/vpn/stage`, `/vpn/disable`, `/vpn/tunnel`, `/vpn/measure`) only over HTTPS or from loopback (including IPv4-mapped loopback). Over the deprecated cleartext listener from a non-loopback peer they MUST answer **426** before any handler runs, as specified in §3.2. All other routes MAY remain available over that listener.
- **SRV-SEC-03 MUST NOT** put the tunnel token or the profile on `GET /vpn` or in any log line.
- **SRV-SEC-04 MUST** open the carrier on the Identity Provider bearer alone. Only the claim's tunnel token MAY mark the Exit ready.
- **SRV-SEC-05 MUST NOT** restrict which remote hosts an authorised caller reaches through the Exit (no allow-list). The Exit MUST refuse only privileged service ports.

### Claim and key

- **SRV-KEY-01 MUST** hold at most one claim. While it is enabled, an enable or import without the claim's token or takeover MUST be refused with 409 `exit profile is in use`, and the first holder keeps the key.
- **SRV-KEY-02 MUST** end a claim only with its own token or a takeover (`disable`, `delete`).
- **SRV-KEY-03 MUST** refuse a takeover (enable, import, disable, delete) of a **live focused key holder**. Only that holder's own token ends that claim.
- **SRV-KEY-04 MUST** allow a takeover once a key holder is no longer live (its carrier is gone).
- **SRV-KEY-05 MUST** report `exitReady` only while the claim is enabled, the Owner marked it ready with the token, and the Owner's carrier is connected. It MUST clear the moment that carrier closes.
- **SRV-KEY-06 MUST** accept `/vpn/stage` only from the Owner (token), expose it to every Client on `GET /vpn`, and drop it when the claim ends or changes hands.
- **SRV-KEY-07 MUST** route a Watcher through the live Exit only once that Watcher's own carrier is up. Until then its play calls MUST receive 503.

### Grace

- **SRV-GR-01 MUST** release a claim whose Owner was seen live and then lost after `OwnerGoneGrace`, keep the profile, and set `releaseReason: owner-gone`. If the Owner returns within the grace, the claim MUST be kept.
- **SRV-GR-02 MUST NOT** release a claim by timer when no Owner has been seen in it (a fresh enable, or a claim that survived a restart). It ends only by token, takeover, or delete. Clients with VPN preference off are unaffected (SRV-OFF-01).
- **SRV-GR-03 MUST** clear `releaseReason` on the next import, enable, disable, or delete.

### VPN off and fail-closed

- **SRV-OFF-01 MUST** serve `X-Vardy-Vpn: 0` calls directly, with no 503 and no refusals, even while another Client's claim is not live.
- **SRV-FC-01 MUST** answer **503** on `/play` and `/mp` while the caller wants VPN (header absent) and the Exit is not live, the profile is unreadable, or the caller's carrier is down. It MUST NOT probe or fetch directly while VPN is wanted.
- **SRV-FC-02 MUST** send page, probe, and segment fetches for a VPN caller through the Exit proxy, including the playback probe.
- **SRV-EG-01 MUST** prove where VPN play leaves (an address echo through the Exit) and fail closed when the echo shows the Server's own address or network. It SHOULD log the egress proof (egress address and network identifiers).

### Relay

- **SRV-RLY-01 MUST** answer 403 without dialling for Tracker Hosts. It MUST NOT block Player Hosts, Origins, or an Origin's own servers.
- **SRV-RLY-02 MUST** report an Exit refusal as 502 and count it per host (`relayHosts`), naming the host rather than reporting the Exit as offline.

### Messages and transport

- **SRV-MSG-02 MUST** validate `listenHost` (a local-network literal), `listenPort`, and `exitCertSha256` (`ExitCertSha256Length` hex, stored lowercase; a rotation without a pin clears the old pin).
- **SRV-MSG-03 MUST** echo `ownerKeepsKey` and `exitCertSha256` on status, and clear them on disable.
- **SRV-MSG-04 SHOULD** run `/vpn/self-test` hop by hop through the caller's tunnel and name the failed hop.
- **SRV-MSG-05 MUST** keep one carrier per connection identifier. A second socket for an open one MUST be refused.

### Stream-list discovery (V2)

- **SRV-V2-01 MUST** be event-driven. It MUST wake on page mutation events and activate the Origin's stream-list control the moment it appears. It MUST NOT follow a navigation off the current Origin page, and MUST wake by the time the next scheduled step is due (re-click gap, reload, no-player grace). `ChipWait` is only a window backstop. An idle wait MUST NOT exceed `WakeBackstop` and MUST NOT exceed the remaining window.
- **SRV-V2-02 MUST NOT** declare a no-player outcome while the page is incomplete (a loading indicator is present, text length is under `MinCompleteTextLength`, or the Origin's own servers are failing). After `IncompleteReloadAfter` with the Origin's own servers still failing, it MUST reload, at most `MaxIncompleteReloads` times. A no-player outcome on a complete page MUST wait at least `NoPlayerAfterComplete`.
- **SRV-V2-03 MUST** recognise stream-list controls on each layout the Origin presents, including after an Origin-initiated navigation to another page of the same Origin family.

---

## 6. Client requirements (CLI)

### Security

- **CLI-SEC-01 MUST** communicate with the Server only over HTTPS pinned to the Server's certificate. A Server that offers only cleartext HTTP MUST be ignored. No credential is ever sent over cleartext HTTP, pinned or not.
- **CLI-SEC-02 MUST NOT** open the carrier over cleartext (`ws://`) to anything but loopback. To a pinned Server the carrier MUST be `wss://` with that pin.
- **CLI-SEC-03 MUST** dial another Client's Exit only over TLS pinned to `exitCertSha256`. It MUST present the Identity Provider token only after the handshake, resolved again on every dial (tokens expire).
- **CLI-SEC-04 MUST** store the profile before enabling and MUST NOT echo the private key in logs or UI.

### Key

- **CLI-KEY-01 MUST** send `ownerKeepsKey: true` while it is a focused key holder. When two focused Clients both want VPN, the first holder keeps the key and the second stands down to watch it.
- **CLI-KEY-02 MUST** stand down for a live Exit run by another Client and route through it. It MUST NOT take over a live Exit.
- **CLI-KEY-03 MUST** take over only a claim that is not live after `StaleClaimGrace`, or its own earlier claim (process restart). Until then it MUST wait fail-closed.
- **CLI-KEY-04 MUST**, as a displaced focused key holder, keep its tunnel and take the claim back on the next poll.

### Independence and lifecycle

- **CLI-IND-01 MUST** keep its own tunnel independent of the Server. A release, a missing or unreachable Server, a failed re-attach, a not-live claim, or a carrier restart MUST NOT stop the tunnel or change VPN preference.
- **CLI-LIFE-01 MUST**, as a focus-keyed Client, on leaving the foreground, stop playback, end its tunnel, and release its claim with its token. VPN preference stays on. While not in the foreground it MUST NOT start the tunnel or claim the Exit.
- **CLI-LIFE-02 MUST**, as a focus-keyed Client, restart the tunnel on return to the foreground, and re-claim its own claim at once if the release in CLI-LIFE-01 never reached the Server.

### VPN off

- **CLI-OFF-01 MUST** send `X-Vardy-Vpn: 0` on `/play` and `/mp` while VPN preference is off, and MUST NOT send it while preference is on or not yet loaded. Absence means the Client wants VPN, which fails safe.
- **CLI-OFF-02 MUST**, as Exit Owner turning VPN preference off, release with its token. A Watcher turning preference off MUST NOT disable the shared Exit. Every change of preference to off MUST persist on the device and be published locally first.

### Fail-closed

- **CLI-FC-01 MUST** install the fail-closed dialer while VPN is wanted and no route is proven. It MUST NOT fall back to the Client's own network, including for name resolution, and including during any route change (adopting, re-adopting, or leaving an Exit): while VPN is wanted there is never an interval with no dialer installed.

### Status

- **CLI-ST-01 MUST** show the tunnel stages in order (config, tunnel up, handshake initiated, handshake complete, traffic verified, connected). It MUST show each in-progress stage for at least `StageMinimumDwell`, and failures at once with the stage they failed at. It MUST show Connected only after traffic is verified.
- **CLI-ST-02 MUST** show Connected only while traffic is verified **and**, for an attached Exit, its carrier to the Server is up. Otherwise it MUST show Reconnecting.
- **CLI-ST-03 MUST**, as Exit Owner, report each new stage with its token. A Watcher MUST show the Exit device's stage and name, and is Connected only once its own route is proven.
- **CLI-ST-04 MUST NOT** change to Reconnecting on one dial failure. It latches on `ConnectFailureThreshold` failures within `ConnectFailureWindow`, or on a failed health probe.
- **CLI-ST-05 MUST NOT** bounce the VPN preference control. VPN preference persists across restarts, and a carrier restart is silent.

### UI

- **CLI-UI-01 MUST NOT** name a VPN provider in UI or stage logs (the term is "VPN" only). Sources are presented as V1 and V2. The Server is presented as "local-service". Internal source identifiers MUST NOT appear in user-facing text.

### Relay (the Client as Exit)

- **CLI-RLY-01 MUST** cap concurrent relay dials at `MaxConcurrentDials`, and back off a host for `RelayBackoff` after `FailuresBeforeBackoff` failures **only** if its Origin family has never opened. A family that has served the page MUST NOT be backed off and MUST NOT queue behind the cap.
- **CLI-RLY-02 MUST** retry a refused relay open once inside the open timeout (`DialAttempts` total), then answer `open-failed` and count it.

### Find streams

- **CLI-FS-01 MUST** test known-working pages first and demoted hosts last, and deduplicate. The verdict is recorded locally even when data collection is off.

### Route marks

- **CLI-RB-01 MUST** mark a stream "VPN made this stream playable" when it is healthy now, VPN preference is on, and this Client's VPN-off history says its host failed the last time it was tried without VPN. The mark is the identity-row badge "Needs VPN" and the video-info line "VPN made this stream playable" on the VPN lines.
- **CLI-RB-02 MUST** judge only from history. Verdicts are recorded with the route they were taken on, and only VPN-off verdicts feed the mark (`WithoutVpnWindow`, per host). It MUST NOT probe directly while VPN preference is on. With no VPN-off history there is no mark.
- **CLI-RB-03 MUST** show no badge and no line while VPN preference is off or unknown, or while switching streams.

---

## 7. Specified conditions

| Condition | Behaviour |
|---|---|
| Two focused Clients race to enable | The first enable the Server accepts wins (SRV-KEY-01); the second receives 409 and the Client becomes a Watcher (CLI-KEY-01). A later takeover of the live holder is refused (SRV-KEY-03). |
| A Client initiates a takeover of a claim it has judged not live, and the Owner becomes live before the Server accepts it | The Server refuses the takeover of a live focused key holder (SRV-KEY-03). |
| The Owner and its carrier are both gone | A seen Owner is released after `OwnerGoneGrace` (SRV-GR-01). An unseen Owner is held until takeover (SRV-GR-02, SRV-KEY-04). Clients with VPN preference off are served directly throughout (SRV-OFF-01). |
| The Server is unreachable and the Client is up | The Client keeps its tunnel and VPN preference (CLI-IND-01). It re-attaches when the Server is reachable. |
| The Server restarts with a persisted claim | The claim is held with no timer (SRV-GR-02). The Owner re-attaches with its token, or re-claims its own claim (CLI-KEY-03). |
| The Identity Provider token expires during play | Exit dials resolve the token per dial (CLI-SEC-03). An already-authorised carrier remains open. |
| The carrier reconnects during play | The carrier restarts without changing VPN preference (CLI-ST-05). Status shows Reconnecting until the carrier is up (CLI-ST-02). The Server answers 503 to VPN play requests meanwhile (SRV-FC-01). |
| A Client uses the deprecated cleartext listener | Non-secret routes remain available. Secret routes answer 426 (SRV-SEC-02). |
| A Client is offered only cleartext HTTP | It ignores that Server (CLI-SEC-01) and MUST NOT open `ws://` to it except as specified for loopback (CLI-SEC-02). |
| VPN preference has not loaded yet | The Client treats VPN as wanted, the header is absent, and the Server fails closed (CLI-OFF-01). |

---

## 8. Server measurement

The Server tries the server in use and others near the viewer, counts the
playlists each can read, and recommends one. It uses no tunnel of its own: the
Exit runs a measurement tunnel to each other server, one at a time, and the
Server sends relay `open` frames into it. The server in use is measured through
the live tunnel.

### 8.1 Frames on `/vpn/tunnel`

Measurement tunnel identifiers are separate from stream identifiers.

| Frame | Direction | Meaning |
|---|---|---|
| `measure-open{id,publicKey,endpoint}` | S→Exit | Start a measurement tunnel to the server with this public key at this address literal and port. |
| `measure-opened{id}` | Exit→S | The tunnel is ready for `open` frames. |
| `measure-failed{id,reason}` | Exit→S | It did not start: `busy`, `playing`, `bad-peer`, `start-failed` or `not-exit`. |
| `measure-close{id}` | S→Exit | Close it. |
| `measure-closed{id,reason}` | Exit→S | It is closed: `requested`, `playing`, `time-limit`, `claim-ended`, `live-changed` or `tunnel-exited`. |
| `open{id,host,port,tunnel}` | S→Exit | A relay open carried by measurement tunnel `tunnel`. Without `tunnel` it is carried by the live tunnel. `opened`, `open-failed`, `data` and `close` are unchanged. |

A carrier that did not declare `measure` is never sent these frames or the
`tunnel` field: a Client that does not know them would carry the open through
the live tunnel.

`measure-opened` states that the tunnel accepts `open` frames. It does not state
that a handshake with the server has completed.

### 8.2 Status

`measurement` on `GET /vpn` is null until a run starts. It carries:

| Field | Value |
|---|---|
| `state` | `running`, `done`, `cancelled` or `failed`. |
| `reason` | Null, or one of the words below. |
| `startedAtUtc`, `finishedAtUtc` | Times. `finishedAtUtc` is null while the run is under way. |
| `samples` | The number of recent links in the run. |
| `current` | The name of the server in use, a string. Null until it is known. |
| `servers[]` | One object per server dealt with so far, the server in use first, then in the order tried: `server` (its name), `city`, `country`, `readable` (links whose playlist was read), `tried` (links tried; 0 for a server that was not measured). |
| `recommended` | Null until a recommendation is made, else `server`, `city`, `country`, `endpoint` (address literal and port), `publicKey`, `change` (true when it is not the server in use), `reason`. |

`reason` goes with `state` as follows:

| `state` | `reason` |
|---|---|
| `running` | null |
| `done` | null, or `timed-out` (the run ran out of time and recommends from the servers already measured) |
| `cancelled` | `playback-started`, `stopped` (the Owner asked), `exit-changed`, `timed-out` |
| `failed` | `current-server-unknown`, `relay-list-unavailable`, `no-server-measured`, `error` |

`recommended.reason` is `better`, `current-good-enough` or `none-readable`.

### 8.3 Server requirements

- **SRV-MSR-01 MUST** start a run only for the Owner presenting its token, whose own carrier declared `measure`, while no play request is running.
- **SRV-MSR-02 MUST** stop a run when a play request arrives, when the Owner asks, when the claim or carrier changes, or when the Exit reports `playing`, `not-exit`, `claim-ended` or `live-changed`. A carrier that closes and opens again is a change.
- **SRV-MSR-03 MUST NOT** ask for a measurement tunnel to the server the Exit is using, and MUST ask the far end which server that is before each tunnel.
- **SRV-MSR-04 MUST** hold at most one measurement tunnel at a time, send `open` frames into it only after `measure-opened`, and close it when the server has been measured, before `MeasureTunnelMaxLife` ends. It MUST give up on an unanswered `measure-open` after `MeasureTunnelAnswerTimeout`, send `measure-close` for it, and wait no longer than `MeasureTunnelCloseTimeout` for `measure-closed`. It MUST send only the server's public key and address: never the profile or a key of its own.
- **SRV-MSR-05 MUST NOT** fall back to the live tunnel or the direct network for a server whose measurement tunnel failed or closed.
- **SRV-MSR-06 MUST** count a link for a server only when it resolves and its playlist can be read through that server, reading no media segments beyond what resolving the link itself fetches, and relaying none to any player. A run needs at least `MinMeasureSamples` recent links and ends within `MeasureRunTimeout`. A server no measurement tunnel started to MUST be reported with `tried: 0`; when no server but the one in use could be measured, the run MUST fail with `no-server-measured` and recommend nothing.
- **SRV-MSR-07 MUST NOT** change the server in use. A recommendation is advice.

### 8.4 Exit requirements

- **CLI-MSR-01 MUST** declare `measure` only on a carrier that is the Exit itself and only when the device can run a second tunnel. The header is read only when a carrier connects: a Client that becomes the Exit while its carrier is open MUST close it and open it again with the header, and one that stops being the Exit MUST likewise reopen it without.
- **CLI-MSR-02 MUST** build the measurement tunnel from its own profile, replacing only the public key and endpoint of the peer and keeping every other setting, except that a preshared key MUST be left out. It MUST answer `bad-peer` unless the public key is well formed and the endpoint is a public unicast address literal (not loopback, private, link-local or multicast) with a port, and MUST answer `bad-peer` for the public key or the endpoint address of the peer its live tunnel is using. It MUST NOT let a frame add any other setting. Its key never leaves the device.
- **CLI-MSR-03 MUST** run one measurement tunnel at a time (`busy` for a second) and answer within `MeasureTunnelStartTimeout`.
- **CLI-MSR-04 MUST** leave the live tunnel unchanged, and answer `open-failed` to an `open` naming a measurement tunnel that is not open: never the live tunnel or the direct network. It MUST resolve the host of such an `open` inside the measurement tunnel.
- **CLI-MSR-05 MUST** close the measurement tunnel, whether or not the Server asks, when playing starts (`playing`), when the carrier closes, when the claim ends (`claim-ended`), when the live tunnel stops, restarts or changes profile (`live-changed`), and after `MeasureTunnelMaxLife` (`time-limit`). It MUST refuse `measure-open` while playing (`playing`). A tunnel still starting when one of these happens is reported with `measure-closed` and the same reason, and `measure-opened` MUST NOT follow; `measure-failed` `playing` answers only a `measure-open` received while already playing. The Exit is playing while it plays anything itself, or while it carries a Watcher's playback. Only a Watcher's media traffic counts as that, not its health, status or presence traffic. The Exit cannot see inside what it relays, so it MUST judge by volume: a Watcher is playing while the bytes relayed for it through the exit proxy (§3.2) within the last `MeasureWatcherIdle` total at least `MeasureWatcherBytes`. Relay `open` frames on its own carrier are not a Watcher's traffic.
- **CLI-MSR-06 MUST** make every measurement open wait for one of the `MaxConcurrentDials` slots it shares with live opens: the exemption from the cap in CLI-RLY-01 does not apply to it. Each measurement tunnel MUST have its own failure back-off and its own memory of the families that have opened, both empty at its start and discarded with it, so that nothing learnt through one tunnel, live or measurement, counts for or against another.
- **CLI-MSR-07 MUST**, as Exit Owner, send `POST /vpn/measure` only while nothing is playing on the device. A Client that starts playback while it holds the tunnel token MUST send `DELETE /vpn/measure`, without delaying playback for the answer.
- **CLI-MSR-08 MUST** answer every `measure-close` with `measure-closed` (`requested`) within `MeasureTunnelCloseTimeout`, including one for an identifier it does not hold. A tunnel still starting is abandoned and `measure-opened` MUST NOT follow. The relay streams of a closed measurement tunnel end with it. A `measure-open` that follows a `measure-close` MUST NOT be answered `busy` on account of the tunnel being closed.
