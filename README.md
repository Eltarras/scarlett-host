# Scarlett Host

A small program for a gaming PC that lets [Scarlett](https://github.com/Eltarras/scarlett) on a handheld stream the
games installed on it. Its window says what is ready and what isn't, with a button for each. Closed, it stays in the
notification area, does nothing until a handheld asks, and does four things:

- **Answers handhelds on the local network**, so that Scarlett finds this PC.
- **Pairs once per handheld.** This PC shows a six-digit PIN, and the player types it on the handheld with the controller.
- **Lists the installed games**, so that the handheld offers **Stream** only for games this PC really has: Scarlett's own
  library when Scarlett is installed here on its Experimental channel with streaming in it, otherwise Steam's games.
- **Starts the game a handheld asks for**, through Scarlett (`scarlett://play/<game key>`) or through Steam. It also tells
  a paired handheld its network adapters' addresses, so that a sleeping PC can be woken over the network (wake-on-LAN).

The picture is streamed by [Sunshine](https://github.com/SunshineStream/Sunshine) on this PC and
[Moonlight](https://github.com/moonlight-stream/moonlight-qt) on the handheld, both separate programs (GPL-3.0). Moonlight
streams the Desktop, where the game was just started.

**While a handheld streams, it has a display of its own here**, of exactly its size and rate, and the game opens on that one.
Your monitors stay on beside it, and everything stands as before when the stream is over. It also works with no monitor
turned on. If the display can't be made, your normal screen is streamed, and the handheld says so.

> Status: early. The whole way, from pairing to forgetting, was tried with the real Sunshine and Moonlight inside one virtual
> machine, and not on a real gaming PC yet. Scarlett's side is on its Experimental update channel.

## Using it

1. Run `ScarlettHost-x64.exe` (`-arm64` on an ARM PC) on the gaming PC. It is one file and needs nothing installed. It
   is signed with Scarlett's own certificate (`CN=ScarlettDev`), which Windows doesn't know, so it still warns the first
   time: **More info → Run anyway**.
   Its window opens, with a line for each of the next steps.
2. **Streaming → Set up** downloads pinned releases of Sunshine, of ViGEmBus and of the
   [Virtual Display Driver](https://github.com/VirtualDrivers/Virtual-Display-Driver), checks them, and installs all three after one
   administrator prompt of Windows. The last one makes the handheld's display; one you already have from elsewhere is left
   alone, and then your normal screen is streamed. ViGEmBus is the driver Sunshine plays the handheld's controller to games through; one
   that is here already is left alone. It is free and signed, but its maker has
   [retired it](https://docs.nefarius.at/projects/ViGEm/End-of-Life/). Sunshine can take a minute to start. If it is here
   already, you sign in once with the login of its web page
   instead, or have Scarlett Host give it a new one if you don't know it.
3. **Network → Allow** lets handhelds through Windows Firewall (administrator prompt). Until then it doesn't listen at all. The rules are for networks Windows
   counts as *private*. If the line then says this network is public, open the setting from there and change it to private.
4. **Controller** has a button only when this PC has Sunshine but no driver, as after an earlier version: **Install** gets
   ViGEmBus the same way. It works at once; if Windows wants a restart first, the line says so.
5. **Display** has **Install** on a PC that was set up with an earlier version. Afterwards it turns the handheld's own
   display off and on. While one is there, **Bring my screens back** takes it away at once, also from the icon's menu and
   from the small window that says which handheld is streaming. The stream goes on, with your normal screen.
6. **Start with Windows → Turn on** if the PC should always be ready. It then starts without its window.
7. On the handheld, in Scarlett: **Settings → Library → Streaming → Pair with a PC**, then type the PIN this PC shows.

Closing the window leaves Scarlett Host running. Click its icon next to the clock (Windows may keep it behind the arrow
there), or open the program again, to get the window back. The icon's menu, with a right-click, has everything too.

A game installed on this PC now shows **Stream · <PC name>** on its page in Scarlett, and **Play on…** lists it.

To wake a sleeping PC, turn on wake-on-LAN for its network adapter (Device Manager, and often in the BIOS). After waking,
Windows may ask for its sign-in: the stream shows that screen, and the game starts behind it.

## Updating

**Check for updates** in the window opens the download page; the version you have is beside it. Download the new version
and open it: it asks to take the running one's place. The handhelds stay paired. It is another
file, so choose **Network → Allow** again if the window says so, and delete the old file.

## If something doesn't work

Look at the window first: every line but **Start with Windows** should be ready. Then:

- **The handheld doesn't find the PC.** Both have to be on the same home network, and Windows has to count it as private.
  A guest Wi-Fi keeps its devices apart.
- **"No picture came".** Sunshine may still be starting: wait a minute and try again. If it goes on, **Network → Allow**
  once more, and check that another security program doesn't block Sunshine.
- **No sound, a black picture, or a slow one.** That is between Sunshine, the PC's graphics card and its sound device.
  Sunshine's log says what it found: `C:\Program Files\Sunshine\config\sunshine.log`.
- **A window is missing after a stream, or the monitors don't stand as before.** Choose **Bring my screens back**, or close
  Scarlett Host and open it again: it puts them back at its start when it was cut short. **Display → Turn off** streams your
  normal screen from then on.
- **The controller does nothing in games.** The **Controller** line says whether the driver is there and runs. If it does and
  the game still sees nothing, restart the PC once.

To report a problem, say what you did and what you saw, and add `host.log` (**Open the log** in the window), which has no
PINs, tokens, passwords or network addresses in it, but the names of your handhelds and the games you started. Look through
Sunshine's own log before you share it: it can have the names and addresses of your devices in it.

## What it opens on the network

| Port | For | Who can use it |
|---|---|---|
| UDP 47630 | Handhelds' search | the local network; answered with this PC's name, an ID, the port and the version |
| TCP 47631 | Its API (HTTP) | the local network; without pairing only the same facts, and asking to pair |
| TCP 47984, 47989, 48010, UDP 47998–48000 | Sunshine's own, the picture, sound and input | the local network, when Scarlett Host installed Sunshine; without pairing only who it is, and asking to pair |
| TCP 47990 | Sunshine's web page | this PC only, when Scarlett Host installed Sunshine |

It listens on IPv4 only, hangs up on any address that isn't a local one, and refuses web pages: a request with a
browser's headers, or for a name rather than an address. (A page could still have a picture point at it and learn that
something answers there, but can't read what.) Its firewall rules let in private networks and the local subnet
only. They are for its two ports, not for its file, so that an update keeps them; remove them with **Remove Scarlett
Host…** when you stop using it. When it installs Sunshine, it narrows Sunshine's own rules, which would let in every network, in the same way; a
Sunshine you installed keeps its own.

It opens no connection to the internet, except to download Sunshine and the two drivers from GitHub when you choose to set them up. It never looks
for a newer version of itself: **Check for updates** opens its download page in your browser. It opens no
port on your router; leave it that way.

## How it is kept safe

**A paired handheld can use this PC as if it sat at it:** Moonlight shows the Desktop and plays its controller, touch and
keyboard to it. Pair only handhelds you trust, and forget one you lose or give away.

- **Pairing** uses CPace, a password-authenticated key exchange, on the PIN. What crosses the network says nothing about the
  PIN: somebody who listens learns nothing, and one who stands between the two and pretends to be each of them can test
  one PIN on either side for each try, and nothing afterwards. A pairing has three tries and three minutes. There is one pairing at a time, an address can ask
  five times in ten minutes and the whole network ten times, and after nine wrong PINs in an hour nobody can pair until
  the hour is over or you choose **Allow again**. Closing the PIN's window refuses the pairing. The price of these limits:
  a device on your network that keeps asking can keep new handhelds from pairing. Those already paired aren't affected.
- **Requests** are signed with a token both sides made while pairing and never sent; each is taken once, while it is
  recent. The answers are signed too. They are not encrypted: somebody who listens on your network can see the names of
  your games and which one is started.
- **Its API starts only games from this PC's own list**, by their key. No path, argument or command comes from the network.
- **Moonlight and Sunshine** pair with a PIN Scarlett makes and sends encrypted. Their own pairing, which Scarlett Host
  can't change, rests on four digits: pair at home, not on a network with strangers.
- **Administrator rights** are asked for only when you press a button for it (setting up or starting Sunshine, the two drivers, the firewall),
  for one short script on the command line. Each installer is checked against its SHA-256 (the drivers' signatures too) in a folder only administrators can write to, and that
  copy is the one that runs. Sunshine's first password is on that command line, which other programs on this PC can see, so
  Scarlett Host replaces it as soon as Sunshine answers.
- **The handheld's display** needs those rights each time, so the one prompt also puts a small helper into
  `C:\Program Files\Scarlett Host`, where only administrators can write, and a task that starts it with them (*Scarlett Host
  display*). The task is for your Windows account. It takes a width, a height and a rate, checks them, and can do
  nothing but hold that display, which goes when Scarlett Host ends or the handheld is silent for a minute. The display driver's
  maker is trusted only while it is installed. What was installed is noted under `HKEY_LOCAL_MACHINE\SOFTWARE\Scarlett Host`, so that
  removing takes away only that.
- **Kept on this PC**, in `%LOCALAPPDATA%\ScarlettHost`: `host.json` (the tokens and Sunshine's login encrypted for your
  Windows account) and `host.log` (no PINs, tokens, passwords or network addresses; your handhelds' names and which games were started
  are in it).

Forgetting a handheld ends all of it for that handheld, its Moonlight in Sunshine included: at once when Sunshine answers,
otherwise as soon as it does, and the window says when Sunshine no longer takes Scarlett Host's login. A stream that is
running goes on until it is closed.

**Found a security problem?** Please report it privately, under this repository's *Security → Report a vulnerability*, not
in a public issue.

## Removing everything

1. In its window, choose **Remove Scarlett Host…**. It forgets the handhelds (in Sunshine too), turns off Start with
   Windows, takes its firewall rules, the display driver, its helper and its task away (administrator prompt), deletes `%LOCALAPPDATA%\ScarlettHost`, and quits.
2. Delete `ScarlettHost-x64.exe`, and `%TEMP%\.net\ScarlettHost`, where Windows' .NET unpacks a part of it.
3. Uninstall **Sunshine** and **ViGEm Bus Driver** in Windows' Settings → Apps, if you don't use them for anything else:
   other programs that make virtual controllers, such as DS4Windows, use that driver too. Sunshine takes its own service and firewall rules with it.

By hand instead: quit it; delete the value `ScarlettHost` under
`HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Run`; delete the rules named *Scarlett Host* in Windows
Defender Firewall; delete `%LOCALAPPDATA%\ScarlettHost` and the program.

On the handheld, **Settings → Library → Streaming** forgets the PC. Once no PC is paired, or on the Stable channel,
Scarlett doesn't look for one.

## The protocol

`HostProtocol.cs`, `PinExchange.cs` and `PlayRoutes.cs` in `src/ScarlettHost.Core/Protocol` are shared with Scarlett
(`Scarlett/Services/Streaming/Core`; its `PlayRoutes.cs` knows one more case), and so are their tests with fixed vectors
(`ProtocolTests.cs`): a change made on one side only fails the other's tests.

| Endpoint | Who | Does |
|---|---|---|
| `GET /v1/info` | anyone on the local network | this PC's ID, name, port and version; signed: its adapters, and whether Scarlett and Sunshine are here |
| `POST /v1/pair/start` | anyone on the local network | shows a PIN here; answers with this PC's share of the PIN exchange |
| `POST /v1/pair/finish` | whoever started it | the handheld's share and proof in, this PC's proof out |
| `GET /v1/games` | paired, signed | the installed games |
| `POST /v1/launch` | paired, signed | starts a game by its key. With the handheld's `width`, `height` and `rate` (since 0.1.4) it makes a display of that size first and answers 200 with `display`: `own`, `off`, `missing` or `failed`; without them 204, as before. 409: another handheld has a display here |
| `POST /v1/stream` | paired, signed | every 10 seconds while it streams on a display of its own, and with `over` at the end. 410: the display is gone |
| `POST /v1/engine/pair` | paired, signed | gives Sunshine the PIN Moonlight on that handheld is pairing with |
| `POST /v1/unpair` | paired, signed | forgets the handheld that asks |

## Building

```sh
dotnet test tests/ScarlettHost.Tests/ScarlettHost.Tests.csproj -c Release            # any OS
dotnet publish src/ScarlettHost.Display/ScarlettHost.Display.csproj -c Release -r win-x64 -o display  # on Windows, with Visual Studio's C++ tools
dotnet publish src/ScarlettHost/ScarlettHost.csproj -c Release -r win-x64 -o publish -p:DisplayHelper=<full path>\display\ScarlettHostDisplay.exe
```

The first program is the helper that holds a handheld's display, compiled to native code; the second carries it and is one
file. With `-p:WithoutDisplay=true` in place of the helper it builds on any OS, and has no displays for handhelds.

`ScarlettHost.Core` has everything that isn't Windows' own (protocol, pairing, the HTTP server, discovery, the library
readers) and is tested on any OS; `ScarlettHost` adds the windows, the tray, data protection, the registry and starting
games. A debug build started with `SCARLETTHOST_DEV` set to a folder runs on pretend games and a pretend Sunshine, and
listens to this PC alone.

Every push builds both programs as downloads of the Actions run. Pushing a tag like `v0.1.0` drafts a release with them.

## License

MIT, as Scarlett. The program carries Microsoft's .NET in it: see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md), which also
names the separate programs it works with.
