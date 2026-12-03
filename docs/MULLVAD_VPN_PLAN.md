# Mullvad VPN through the local-service

One Mullvad profile is live at a time. The desktop or phone that supplies it is the exit device and keeps the WireGuard tunnel up. The profile is stored on the local-service. Every Auth0-signed-in client of that local-service, including Android TV, uses that exit while **Use VPN** is on.

The local-service reaches the exit device on the tunnel the watching client already holds. On Android TV that is the TV's tunnel. The local-service does not open a second connection to the exit device.

A Mullvad account holds five keys. Each key can be live on one device. This plan uses one key: the exit device.

## Supply the profile

Android scans the QR code on the Mullvad account page. Windows, Linux, and Mac drop the `.conf`. Android TV does not supply a profile.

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
    participant Mullvad
    participant LocalService
    Phone->>Mullvad: Scan the QR on the account page
    Mullvad-->>Phone: WireGuard profile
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

A later supply replaces the stored profile. The previous exit device closes its tunnel.

## API

The local-service checks the Auth0 JWT locally, the same way it checks `/play` and `/mp` (`StreamViewerAuthorization`). It does not call Auth0 again on each VPN request.

| Call | Who | Result |
| --- | --- | --- |
| `PUT /vpn/profile` | The desktop or phone that just loaded the profile | Stores the conf and turns the exit off until enable. The private key is not logged. |
| `POST /vpn/enable` | That same device | Body is the LAN address and port of its CONNECT proxy. The address is the IPv4 interface that routes to the local-service, inside 10/8, 172.16/12, or 192.168/16. Returns a tunnel token. |
| `POST /vpn/ready` | That exit device, after its `/vpn/tunnel` websocket is open | Header `X-Vardy-Tunnel-Token`. The device stays disabled unless the body says `exitReady` is true. Ready is forgotten when the local-service restarts. |
| `GET /vpn` | Any signed-in client, including Android TV | `enabled`, exit device, server label, and, while enabled, the listen address and tunnel token. No private key. A client with no tunnel token does not turn Use VPN on. |
| WebSocket `/vpn/tunnel` | The exit and every watching client that has the tunnel token | Headers `Authorization`, `X-Vardy-Connection`, and `X-Vardy-Tunnel-Token`. The local-service sends `CONNECT` here. The client carries it to the exit. |
| `POST /vpn/disable` | A signed-in client | Stops forcing VPN. The exit device closes the tunnel. The saved profile can stay. |
| `DELETE /vpn/profile` | A signed-in client | Removes the stored conf. |

The client bundles the SHA-256-verified userspace `wireproxy` binary inside its Windows MSIX (`wireproxy.exe`), Linux package (`wireproxy`), and Android APK (`lib/<abi>/libwireproxy.so` with `android:extractNativeLibs="true"`), so no separate install is required. When **Use VPN** is on, all VardyParty Client internet requests (API, Auth0 refreshes, stream probes, and media playback on Windows, Android ExoPlayer, and Linux LibVLC) route through the active Mullvad tunnel without creating an OS-wide VPN. Loopback and private LAN hosts bypass the tunnel.

- **Standalone (no local-service on LAN):** the client runs its bundled `wireproxy` locally on `127.0.0.1`, stores the profile in OS-protected storage, and routes its own internet traffic through Mullvad.
- **With local-service on LAN:** the exit device also opens its LAN-facing authenticated CONNECT proxy (`VpnExitProxy`) and registers with `local-service`. Watching clients (including Android TV) route both `local-service` scrapes and their own internet HTTP/video traffic through that LAN exit proxy using the tunnel token, so every device shares one Mullvad exit IP.

DNS-over-HTTPS stays off for tunneled connections. Hostnames are sent directly over `CONNECT` so the exit resolves DNS inside the WireGuard tunnel using the profile's `DNS` line. If the tunnel is unavailable while VPN is enabled, internet connections fail closed rather than falling back to the ISP network.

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

## Android TV

Two tunnels:

1. The TV tunnel, from the Android TV to the exit device. The local-service sends the hostname `CONNECT` along this tunnel.
2. The Mullvad tunnel, from the exit device to Mullvad. One profile, so every client of that local-service shares this exit.

Calls between the TV and the local-service stay ordinary Auth0 HTTP on the LAN. A second Android TV adds a tunnel of its own to the same exit device and still uses that one Mullvad tunnel.

```mermaid
sequenceDiagram
    participant TV
    participant LocalService
    participant Exit as Exit device
    participant Mullvad
    participant CDN
    TV->>Exit: Tunnel is up
    TV->>LocalService: GET /vpn
    LocalService-->>TV: enabled
    TV->>LocalService: POST /mp and the video request
    LocalService->>TV: CONNECT hostname
    TV->>Exit: CONNECT hostname, carried on the TV tunnel
    Exit->>Exit: Resolve with the profile DNS
    Exit->>Mullvad: WireGuard
    Mullvad->>CDN: The request
    CDN-->>Exit: Response
    Exit-->>TV: Response on the same tunnel
    TV-->>LocalService: Response
    LocalService-->>TV: Playlist and video
```

If the exit device is offline, the local-service fails the stream. It does not fetch on the normal network.

## DNS

While **Use VPN** is on, DNS-over-HTTPS is suspended for connections that use the exit. The saved DoH switch is left as the user set it and applies again after VPN is turned off.

`PlayDns.SuppressWhenPopProxy` already clears the client DoH template when a pop proxy is set. VPN uses that proxy, so Chrome on the local-service does not resolve the name itself. The exit device resolves with the `DNS` value in the Mullvad profile, inside the tunnel. That line is what carries Mullvad content blocking. Generate the profile with content blocking set to **None** so a blocker does not drop a CDN the player needs.

```mermaid
flowchart TD
    start[Stream connection] --> vpn{Use VPN enabled?}
    vpn -->|no| doh[Client DNS-over-HTTPS preference]
    vpn -->|yes| clear[Clear the DoH template]
    clear --> connect[Send the hostname along the TV tunnel]
    connect --> tunnel[Exit device resolves with the profile DNS inside the Mullvad tunnel]
```

## Turn VPN off

`POST /vpn/disable` stops forcing clients through the exit. The exit device closes the Mullvad tunnel. The stored profile can remain until `DELETE /vpn/profile`. Clients go back to their own network, and the saved DoH preference applies again.
