# VPN / local-service protocol notes

This file is not part of the protocol. It records weak spots found against
`vpn-localservice-protocol.md`, the corresponding fixes and tests, and known
gaps in coverage. Rule IDs are unchanged.

Conformance tests identify a rule with an xUnit trait:

```csharp
[Fact]
[Trait("Protocol", "SRV-KEY-03")]
public void Takeover_OfALiveFocusedKeyHolder_IsRefused_ForEnableImportDisableAndDelete() { ... }
```

```
dotnet test --filter Protocol=SRV-KEY-03
dotnet test --filter "Protocol~SRV-"
```

## Weak spots found and fixed

| # | Weak spot | Fix | Tests |
|---|---|---|---|
| WS-1 | `/vpn/enable` returned the tunnel token, and `/vpn/profile` the tunnel private key, over the deprecated cleartext listener to any local-network caller. | Secret routes answer 426 unless the request is HTTPS or loopback. | `VpnSecretTransportTests` (SRV-SEC-02) |
| WS-2 | The Client carrier would open `ws://` to an unpinned local-network host with the Identity Provider bearer and the tunnel token in the upgrade headers. | Cleartext is refused except to loopback, and never to a pinned Server. | `VpnCarrierCleartextTests` (CLI-SEC-02) |
| WS-3 | Takeover always won on the Server. The first-holder rule rested on the Client's stale-claim judgement, which can race the Owner's return. | The Server refuses a takeover of a live focused key holder. A holder that is no longer live can still be taken. | `Takeover_OfALiveFocusedKeyHolder_…`, `AKeyHolderWhoseTunnelIsGone_…`, `ALiveExitThatDoesNotKeepTheKey_…` (SRV-KEY-02/03/04) |
| WS-4 | Stream-list discovery slept `WakeBackstop` on a quiet page after a click that emptied the list, so the next due step was late. | The wait ends when the next step is due. | `NextWake_*`, `ListOnly_AStreamsElementThatLeavesThePage_…` (asserts under 12 s) (SRV-V2-01) |
| WS-5 | Stream-list discovery declared a no-player outcome shortly after `readyState=complete` on an unhydrated shell whose Origin servers were failing. | Completeness gate, Origin health, and reload on failing Origin servers. | `V2PageCompletenessTests`, `ListOnly_IncompletePageWithFailingSiteServer_…` (SRV-V2-02) |
| WS-6 | Concurrent-dial cap and failure backoff applied to an Origin's own servers, so a server the page needed could be held back. | Per-family exemption once the family has opened, plus one in-timeout retry of a refused open. | `VpnRelayGuardTests` (CLI-RLY-01), `Carrier_CountsOpensPerHost_…` (CLI-RLY-02) |
| WS-7 | Status showed Connected while the Client's carrier to the Server was down. | Connected requires the carrier for an attached Exit. | `ExitWhoseCarrierIsDown_IsNeverConnected_…` (CLI-ST-02) |
| WS-8 | A Watcher that re-adopted the same live Exit (route through it, then a profile supply or enable re-adopting it) cleared its route while stopping its own tunnel, then skipped reinstalling it because the cached Exit was unchanged. With VPN wanted, traffic then resolved names and dialled on the Client's own network. Found by binary-to-binary scenario B2B-VPN-06. | The route is skipped only while that Exit's dialer is still installed. | `AdoptingTheSameLiveExitAgain_KeepsTheRouteThroughIt_NeverDirect` (CLI-FC-01, CLI-KEY-02; fails without the fix), B2B-VPN-06 asserts the route on every platform |

Each fix was checked by breaking it locally and confirming its tests fail (then restoring):
SRV-KEY-03 (1 of 2 failed), SRV-SEC-02 (8 of 17 failed), CLI-SEC-02 (3 of 9 failed), and CLI-RLY-01
with the cap exemption off and the backoff exemption off (1 of 13 failed each).

## Spec tightening (conformance work)

- CLI-FC-01 now states that name resolution is included and that there is never an interval with no dialer during a route change (WS-8).
- "focus-keyed Client" is defined in §1. CLI-LIFE-01/02 and the focused key holder apply to focus-keyed Clients only; other Clients are always treated as in the foreground (B2B-VPN-09 checks both).

## Conformance suite

- Catalogue: `docs/protocol/conformance/scenarios.json` (54 rules, client groups, scenarios keyed by rule ID). `CatalogueTests` keep spec, catalogue and tests in step and keep the spec pure.
- Binary-to-binary: `tests/VardyParty.Protocol.Conformance.Tests` runs the LocalService binary in conformance host mode (`Conformance:*` settings: own ports, data directory, loopback or any, optional discovery port, offline JWKS) against `Tools/VardyParty.ProtocolAgent` processes, one per Client platform profile, through a fault relay, a TLS observer/MITM and a recording proxy. Mocks: Identity Provider (JWKS file), Exit (CONNECT sink with open/refuse/fail rules), address echoes. Hosts are `*.example.invalid`, loopback and documentation ranges.
- Run (Linux, sibling M3U8 checkout built): `dotnet test tests/VardyParty.Protocol.Conformance.Tests`. Results: `TestResults/conformance/matrix.md` (or `CONFORMANCE_RESULTS`). LAN scenarios need a private non-loopback address; on Windows set `CONFORMANCE_ALLOW_LAN=1` (it raises a firewall prompt).

### Progress (VAR-7)

- Done: harness, catalogue (22 scenarios), catalogue and recorder self-checks, WS-8 fix, isolation of test and conformance hosts from local settings and user secrets, server bearer and host-option tests, platform profile tests, solution entries.
- Linux: 87 of 87 (74 binary scenario runs, all passing; B2B-VPN-09 on android-tv failed once in an early full run and has passed 50+ runs since). Windows server (loopback only): 87 of 87, of which 24 binary runs executed and 50 recorded as skipped for lack of a LAN listener.
- CI: `ci.yml` builds and runs every `tests/*Tests.csproj` on ubuntu, so this project runs there. Without a sibling M3U8 build every binary scenario records "skipped" (catalogue and harness checks still run). To run it for real, a job needs the M3U8 checkout built beside the client and `CONFORMANCE_REQUIRED=1`. Workflows are unchanged.
- Not run: SRV-RLY-01/02 and the V2 rules need the scrape plugins and a browser, so they stay at business-rule and engine fixture level (`V2ChromeFixtureTests`).

## Known gaps

- Platform heads (Android APK on a device or emulator, the Windows MSIX) are not headless. Binary-to-binary runs the shared Client composition per platform profile in the protocol agent; the head-only parts (activity lifecycle, UI) stay with unit tests.
- CLI-LIFE-01 "stop playback on leaving the foreground" lives in the platform activity, which has no unit seam. The coordinator half (stop tunnel, release, keep VPN preference) is tested.
- Live-Origin stream-list tests still require a live Origin URL environment variable. Fixture versions of the shapes they cover are in `V2ChromeFixtureTests`.
