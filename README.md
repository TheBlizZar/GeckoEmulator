# GeckoEmulator

Server Emulator for **Need for Speed: SHIFT** (PC, 2009). (Gecko was the game's internal codename.)

EA shut down the servers a long time ago, this brings the online mode back: EA Nation login, matchmaking, lobbies and online races.

## What works

- EA Nation login (any email/password, the part before the `@` is used as the name)
- profile, stats, friends
- matchmaking with Create and Search
- lobbies: chat, host settings, race start
- online races (tested on LAN with 2 PCs)
- server-side game hosting (rebroadcaster), no port forwarding on the client side

## Requirements

- [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0) on the server
- Need for Speed: SHIFT (PC) on each client

## Running the server

```
git clone https://github.com/TheBlizZar/GeckoEmulator.git
cd GeckoEmulator/src
dotnet run -c Release
```

Set `TheaterAddress` in `src/config.json` to an IP the players can reach (LAN IP, or public IP to play over the internet). `127.0.0.1` only works if you play on the server machine.

Ports to open on the server:

| Port | Protocol | |
|---|---|---|
| 18201 | TCP | FESL (login, profile, matchmaking) |
| 18336 | TCP + UDP | Theater (game list, joining) |
| 21000 | UDP | Rebroadcaster (lobby and race traffic) |

Windows, admin PowerShell:

```powershell
New-NetFirewallRule -DisplayName "GeckoEmulator TCP" -Direction Inbound -Protocol TCP -LocalPort 18201,18336 -Action Allow
New-NetFirewallRule -DisplayName "GeckoEmulator UDP" -Direction Inbound -Protocol UDP -LocalPort 18336,21000 -Action Allow
```

For internet play, forward the same ports on your router.

## Client setup

Add these lines to `C:\Windows\System32\drivers\etc\hosts` on every PC running the game (as admin), with your server IP:

```
192.168.1.10 nfsps2-pc.fesl.ea.com
192.168.1.10 nfsps2-pc.theater.ea.com
192.168.1.10 nfsps2-pc.fesl.stest.ea.com
192.168.1.10 nfsps2-pc.theater.stest.ea.com
```

Run `ipconfig /flushdns`, start the game and log in to EA Nation.

The game crashes if it gets minimized in fullscreen. Play windowed to avoid it: `windowed="1"` in `Documents\NFS SHIFT\graphicsconfig.xml`.

## Playing online

1. One player clicks **Create**, the lobby opens and they are the lobby host.
2. Once it's open, the others click **Search** or **Create** and join it.
3. The lobby host picks the race and starts it.

If no lobby is open, Search creates one.

## Configuration

`src/config.json`:

| Key | Default | |
|---|---|---|
| `ListenAddress` | `0.0.0.0` | Bind address. |
| `TheaterAddress` | `127.0.0.1` | IP sent to the game. Use the server's LAN or public IP. |
| `FeslPorts` / `TheaterPort` | `18201` / `18336` | Ports the game connects to, don't change them. |
| `RebroadcasterEnabled` | `true` | Server-hosted games. If `false` the player who creates the game hosts it (races don't start in that mode). |
| `RebroadcasterAddress` | empty | IP sent for race traffic, `TheaterAddress` if empty. |
| `RebroadcasterPort` / `RebroadcasterPortCount` | `21000` / `1` | UDP port(s) for game traffic. |
| `RebroadcasterMaxPlayers` | `12` | Lobby size if the game doesn't send one. |
| `RebroadcasterCreateMode` | `Join` | `Join`: Create joins a lobby that is waiting. `New`: Create always opens a new lobby. |
| `RebroadcasterSearchFallback` | `NoServer` | `NoServer`: an empty search lets the game create a lobby. `Create`: the server creates one. |
| `RebroadcasterMeshMode` | `0` | Leave at 0. |
| `RelayEnabled`, `RelayPort*` | | UDP relay, only used when the rebroadcaster is off. |
| `RelayCaptureFile` | empty | Dumps relayed packets to a JSONL file (debug). |
| `LogFile` / `LogLevel` | `server.log` / `Info` | `Debug` or `Trace` to log every packet. |

## How it works

- **FESL** (`src/Fesl`, `src/Tls`): accounts, stats and matchmaking over SSLv3/RC4. The certificate uses the old ProtoSSL bug so the game accepts it unpatched.
- **Theater** (`src/Theater`): game list, joining, presence (TCP/UDP).
- **Rebroadcaster** (`src/Rebroadcaster`, `src/P2P`): host side of EA's P2P stack (ProtoTunnel, CommUDP, NetGameLink, GameManager). It handles joins and leaves, routes game messages between players and answers clock sync requests.

## Credits

- [valters-tomsons/arcadia](https://github.com/valters-tomsons/arcadia): EA Plasma (FESL/Theater) emulator. `src/Tls` is derived from it and it was the main reference for the packet handling.
- [zivillian/ism7mqtt](https://github.com/zivillian/ism7mqtt): RC4 cipher for BouncyCastle TLS.
- [Aim4kill/Bug_OldProtoSSL](https://github.com/Aim4kill/Bug_OldProtoSSL): the ProtoSSL certificate bug.
- [ReviveNetwork/GoFesl](https://github.com/ReviveNetwork/GoFesl): FESL captures, used for the matchmaking (`pnow`) answers.
- [Open-BFME/Open-BFME-1](https://github.com/Open-BFME/Open-BFME-1): decompiled EA Theater client, used for game creation and seat reservation.
- [Bouncy Castle](https://www.bouncycastle.org/)

## License

GPL-2.0, see [LICENSE](LICENSE). Part of the code comes from Arcadia (GPL-2.0).

Need for Speed and SHIFT are trademarks of Electronic Arts. Not affiliated with EA.
