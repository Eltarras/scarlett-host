# Scarlett Host

A small program for a gaming PC that lets [Scarlett](https://github.com/Eltarras/scarlett) on a handheld stream the
games installed on it. It sits in the notification area, does nothing until a handheld asks, and does four things:

- **Answers handhelds on the local network**, so that Scarlett finds this PC.
- **Pairs once per handheld.** This PC shows a six-digit PIN, and the player types it on the handheld with the controller.
- **Lists the installed games**, so that the handheld offers **Stream** only for games this PC really has: Scarlett's own
  library when Scarlett is installed here on its Experimental channel with streaming in it, otherwise Steam's games.
- **Starts the game a handheld asks for**, through Scarlett (`scarlett://play/<game key>`) or through Steam. It also tells
  a paired handheld its network adapters' addresses, so that a sleeping PC can be woken over the network (wake-on-LAN).

The picture is streamed by [Sunshine](https://github.com/SunshineStream/Sunshine) on this PC and
[Moonlight](https://github.com/moonlight-stream/moonlight-qt) on the handheld, both separate programs (GPL-3.0). Moonlight
streams the Desktop, where the game was just started.

> Status: early, and not tried on real hardware yet. Scarlett's side is on its Experimental update channel.

## Using it

1. Run `ScarlettHost-x64.exe` (`-arm64` on an ARM PC) on the gaming PC. It is one file and needs nothing installed. It
   is signed with Scarlett's own certificate (`CN=ScarlettDev`), which Windows doesn't know, so it still warns the first
   time: **More info → Run anyway**. If Windows asks about the firewall, either answer is fine: step 3 sets it.
2. Right-click its icon and choose **Set up streaming (Sunshine)…**. This downloads a pinned release of Sunshine, checks
   it, and installs it after Windows' administrator prompt. If Sunshine is here already, you sign in once with the login
   of its web page instead.
3. Choose **Allow on the network (firewall)…** (administrator prompt). The rules are for networks Windows counts as
   *private*. If the menu says this network is public, open the setting from there and change it to private.
4. Sunshine needs a driver to play the handheld's controller to games, and no longer brings one. If the menu offers
   **Get the controller driver (ViGEmBus)…**, choose it, install ViGEmBus from the page that opens, and restart the PC.
5. Choose **Start with Windows** if the PC should always be ready.
6. On the handheld, in Scarlett: **Settings → Library → Streaming → Pair with a PC**, then type the PIN this PC shows.

A game installed on this PC now shows **Stream · <PC name>** on its page in Scarlett, and **Play on…** lists it.

To wake a sleeping PC, turn on wake-on-LAN for its network adapter (Device Manager, and often in the BIOS). After waking,
Windows may ask for its sign-in: the stream shows that screen, and the game starts behind it.

## What it opens on the network

| Port | For | Who can use it |
|---|---|---|
| UDP 47630 | Handhelds' search | the local network; answered with this PC's name, an ID, the port and the version |
| TCP 47631 | Its API (HTTP) | the local network; without pairing only the same facts, and asking to pair |
| TCP 47984, 47989, 48010, UDP 47998–48000 | Sunshine's own, the picture, sound and input | Moonlights paired with Sunshine |
| TCP 47990 | Sunshine's web page | this PC only, when Scarlett Host installed Sunshine |

It listens on IPv4 only, hangs up on any address that isn't a local one, and never answers a web page (a request with a
browser's headers, or for a name rather than an address). Its firewall rules let in private networks and the local subnet
only. When it installs Sunshine, it narrows Sunshine's own rules, which would let in every network, in the same way; a
Sunshine you installed keeps its own.

It opens no connection to the internet, except to download Sunshine from GitHub when you choose to set it up. It opens no
port on your router; leave it that way.

## How it is kept safe

- **Pairing** uses CPace, a password-authenticated key exchange, on the PIN. What crosses the network says nothing about the
  PIN: somebody who listens, or who stands between the two and pretends to be one of them, can test one PIN for each try
  and nothing afterwards. A pairing has three tries and three minutes. There is one pairing at a time, an address can ask
  five times in ten minutes and the whole network ten times, and after nine wrong PINs in an hour nobody can pair until
  the hour is over or you choose **Let handhelds pair again**. Closing the PIN's window refuses the pairing.
- **Requests** are signed with a token both sides made while pairing and never sent; each is taken once, while it is
  recent. The answers are signed too. They are not encrypted: somebody who listens on your network can see the names of
  your games and which one is started.
- **Only games from this PC's own list are started**, by their key. No path, argument or command comes from the network.
- **Moonlight and Sunshine** pair with a PIN Scarlett makes and sends encrypted. Their own pairing, which Scarlett Host
  can't change, rests on four digits: pair at home, not on a network with strangers.
- **Administrator rights** are asked for by the menu only (setting up Sunshine, the firewall), for one short script on the
  command line. The installer is checked against its SHA-256 in a folder only administrators can write to, and that copy
  is the one that runs.
- **Kept on this PC**, in `%LOCALAPPDATA%\ScarlettHost`: `host.json` (the tokens and Sunshine's login encrypted for your
  Windows account) and `host.log` (no PINs, tokens, passwords or addresses).

Forgetting a handheld in the menu ends all of it for that handheld, its Moonlight in Sunshine included. A stream that is
running goes on until it is closed.

## Removing everything

1. In its menu, choose **Remove Scarlett Host…**. It forgets the handhelds (in Sunshine too), turns off Start with
   Windows, takes its firewall rules away (administrator prompt), deletes `%LOCALAPPDATA%\ScarlettHost`, and quits.
2. Delete `ScarlettHost-x64.exe`.
3. Uninstall **Sunshine**, and **ViGEmBus** if you installed it, in Windows' Settings → Apps, if you don't use them for
   anything else. Sunshine takes its own service and firewall rules with it.

By hand instead: quit it; delete the value `ScarlettHost` under
`HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Run`; delete the rules named *Scarlett Host* in Windows
Defender Firewall; delete `%LOCALAPPDATA%\ScarlettHost` and the program.

On the handheld, **Settings → Library → Streaming** forgets the PC. Once no PC is paired, or on the Stable channel,
Scarlett doesn't look for one.

## The protocol

`HostProtocol.cs`, `PinExchange.cs` and `PlayRoutes.cs` in `src/ScarlettHost.Core/Protocol` are shared word for word with
Scarlett (`Scarlett/Services/Streaming/Core`), and so are their tests with fixed vectors (`ProtocolTests.cs`): a change
made on one side only fails the other's tests.

| Endpoint | Who | Does |
|---|---|---|
| `GET /v1/info` | anyone on the local network | this PC's ID, name, port and version; signed: its adapters, and whether Scarlett and Sunshine are here |
| `POST /v1/pair/start` | anyone on the local network | shows a PIN here; answers with this PC's share of the PIN exchange |
| `POST /v1/pair/finish` | whoever started it | the handheld's share and proof in, this PC's proof out |
| `GET /v1/games` | paired, signed | the installed games |
| `POST /v1/launch` | paired, signed | starts a game by its key |
| `POST /v1/engine/pair` | paired, signed | gives Sunshine the PIN Moonlight on that handheld is pairing with |
| `POST /v1/unpair` | paired, signed | forgets the handheld that asks |

## Building

```sh
dotnet test tests/ScarlettHost.Tests/ScarlettHost.Tests.csproj -c Release            # any OS
dotnet publish src/ScarlettHost/ScarlettHost.csproj -c Release -r win-x64 -o publish  # one file; builds on any OS
```

`ScarlettHost.Core` has everything that isn't Windows' own (protocol, pairing, the HTTP server, discovery, the library
readers) and is tested on any OS; `ScarlettHost` adds the tray, the PIN window, data protection, the registry and starting
games. A debug build started with `SCARLETTHOST_DEV` set to a folder runs on pretend games and a pretend Sunshine, and
listens to this PC alone.

Every push builds both programs as downloads of the Actions run. Pushing a tag like `v0.1.0` drafts a release with them.

## License

MIT, as Scarlett.
