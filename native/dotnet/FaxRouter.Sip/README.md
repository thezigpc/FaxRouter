# FaxRouter.Sip

Minimal SIP/UDP fax endpoint (UAS + UAC) on top of SpanDSP: G.711 audio fax, T.38 over UDPTL, and the
G.711 → T.38 re-INVITE switch in both directions. Static peering only (no REGISTER, no auth, no NAT traversal).

## Build and test (Windows x64)

Prerequisites: VS 2022 Build Tools with the C++ workload, CMake ≥ 3.24, .NET 10 SDK, git.

```powershell
cd native
.\build\build.ps1                                   # clones/pins spandsp, libtiff, libjpeg-turbo; builds out\bin\libspandsp.dll
$env:TIFFCP = "$PWD\out\deps\bin\tiffcp.exe"        # optional: enables pixel comparison of received pages
cd dotnet\FaxRouter.Sip.Tests
dotnet run -c Release                               # all scenarios in parallel
dotnet run -c Release -- t38-direct -v              # one scenario, with SIP/media logging
```

- `libspandsp.dll` is copied into the test output from `native\out\bin` (build it first).
- The runner generates its own 2-page test TIFF; no input files are needed.
- It uses UDP ports 15060–15130 (SIP) and 20000–29300 (media) on 127.0.0.1, and binds one endpoint to
  127.0.0.2 for the refused-peer test (Windows accepts all of 127.0.0.0/8 on loopback).
- Exit code 0 = all passed. Each scenario has a 4-minute limit; a full run takes about a minute or two.

Scenarios: `t38-direct`, `g711-reinvite-by-caller`, `g711-reinvite-by-callee`, `t38-5pct-loss`,
`3-concurrent`, `pure-g711`, `refused-peer`.

## Grandstream HT813 test checklist

Placeholders: relay host **192.0.2.10** (FaxRouter, SIP port **5060**), HT813 **192.0.2.20**,
fax machine on the HT813 FXS port, test numbers **555-0100** (relay side) / **555-0199** (fax line).

FaxRouter configuration:
- [ ] `Listen` = 192.0.2.10:5060, `AdvertisedAddress` = 192.0.2.10
- [ ] Peer for the HT813: `new FaxPeer("ht813", IPAddress.Parse("192.0.2.20"), 5060)`
      (outbound calls go to the FXS port's Local SIP Port: 5060 by default; the FXO port defaults to 5062)
- [ ] `EnableT38 = true`, `T38ReinviteAfter` = e.g. 4 s (the HT813 normally re-INVITEs first)
- [ ] Media port range open in the host firewall (UDP), as is SIP 5060/UDP from the HT813 only

HT813 web UI (FXS port profile):
- [ ] Primary SIP Server / forwarding: send calls for the fax line to the relay,
      User ID `5550199` @ 192.0.2.10:5060 (no registration needed by FaxRouter)
- [ ] Fax Mode: **T.38**
- [ ] Re-INVITE upon fax tone detected: **Yes**
- [ ] Preferred vocoders: **PCMU, PCMA** (nothing else)
- [ ] SIP Registration: **No**
- [ ] Allow incoming SIP messages from SIP proxy only: **No** (FaxRouter is not a registrar)
- [ ] Local SIP Port of the FXS profile as used by the peer entry (5060, the FXS default)

Tests (record result, pages, duration, and whether T.38 was used):
- [ ] Inbound: send a 2+ page fax from the fax machine → FaxRouter receives it; check the TIFF,
      `CallerNumber`, `DialedUser`, `UsedT38 = true`.
- [ ] Outbound: `SendFaxAsync("ht813", "5550199", tiff)` → the fax machine prints all pages.
- [ ] Inbound with T.38 disabled on the HT813 (Fax Mode: Pass-through) → completes as pure G.711.
- [ ] HT813 busy / unplugged line → `SendResult.Retryable = true` with 486/480/408.
- [ ] A SIP request from an address that is not a configured peer → 403 and a log line.
- [ ] Two simultaneous faxes (if the HT813 has a second line) complete independently.
