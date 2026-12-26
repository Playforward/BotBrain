# Quickstart

BotBrain plays the bots in online games whose servers know how to talk to it. It does not come with a game or a game
server. A server package may bring it along and set it up for you: then follow that package's own guide, and need
nothing below.

## Run it beside your game server

1. Download the file for your system from the [releases](../../releases) and unpack
   it. Nothing else has to be installed.

   | System | File |
   |---|---|
   | Windows | `botbrain-<version>-win-x64.zip` |
   | Linux | `botbrain-<version>-linux-x64.tar.gz` |
   | macOS (Apple silicon) | `botbrain-<version>-osx-arm64.tar.gz` |

2. Put the map packages of your game (`.bbmap` files) in the `maps` folder. No packages? See [below](#your-own-maps-and-tracks).

3. Open a terminal in the unpacked folder and start it:

   ```sh
   ./BotBrain.Host --maps ./maps --roster ./roster.db --record ./recordings --inspect 24801
   ```

   On Windows it is `.\BotBrain.Host.exe`, with the same words after it. It is ready when it says
   `brain listening on 127.0.0.1:24800`.

4. In your game server's bot settings, give `127.0.0.1` as the brain's address and `24800` as its port. Start the
   server, or restart it.

5. Open <http://127.0.0.1:24801> and watch a match while it is played.

Stop it with Ctrl+C. It closes the matches first, so give it a few seconds.

### What those words mean

| | |
|---|---|
| `--maps ./maps` | Where the map packages are. |
| `--roster ./roster.db` | Remembers the bots from one match to the next: who they are, who gets on with whom. |
| `--record ./recordings` | Keeps every match as a file. Open `viewer/index.html` in a browser and drop one on it. Recordings add up: delete old ones now and then. |
| `--inspect 24801` | Lets you watch live, on this computer only. |
| `--preset chill_pub` | How the bots feel to play with: `balanced` (the usual), `chill_pub`, `rookie_friendly` or `sweaty_ranked`. |

`./BotBrain.Host --help` has the rest.

### If it does not work

- **Windows says it protected your PC:** the program is not signed. Choose *More info*, then *Run anyway*, if you
  downloaded it from the page above.
- **macOS will not open it:** run `xattr -dr com.apple.quarantine .` in the unpacked folder, if you downloaded it from
  the page above.
- **No bots in the match:** look at what BotBrain printed. If it says nothing when a match starts, your game server
  has not found it: check the address and the port. If it says there is no package for the map, that level's `.bbmap`
  is missing from `maps`.
- **The game server is on another computer:** start BotBrain with `--bind any` as well, and give the game server this
  computer's address. Anybody who can reach that port can use it, so do this on your home network only.

To check a download, compare it with `SHA256SUMS.txt` from the same page.

## Your own maps and tracks

The bots know a level from a package made of its shape. `BotBrain.MapTool`, in the same folder, makes them:

```sh
# A level: its triangles, and where players start
./BotBrain.MapTool build level.soup level.points.json maps/

# A race track: the line of its road, and how wide it is
./BotBrain.MapTool track harbour.json maps/
```

It also draws a picture of what it made, to look at before you play on it.

- [Adding a game](docs/ADDING-A-GAME.md) says how to get those files out of a game, and how to connect a new one.
- [The attach protocol](docs/ATTACH-PROTOCOL.md) is what a game server and the brain say to each other.
