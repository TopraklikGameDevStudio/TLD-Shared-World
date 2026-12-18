# TLD Shared World (Ortak Dünya)

**A co-op mod for The Long Dark: play with friends in one truly shared world.**

[Türkçe](README.tr.md) · [Download](../../releases) · [Known issues](#known-issues) · [Feedback](#feedback) · [Support the mod](#support-the-mod)

> **Beta.** The mod works and has been played through many test rounds, but it is still young.
> Back up your saves before you try it, and please [tell us](#feedback) what breaks.

Most co-op mods give every player their own copy of the map. Here the world is shared: if your friend
picks up the rifle in the farmhouse, it is gone for you too. You see each other, hunt the same deer,
run from the same wolf and sleep through the same night.

## What it does

- **One world.** Items, containers, fires, carcasses and animals are the same for everyone.
  The host's save is the world; a joining friend gets a copy of it and plays in it.
- **Fair, lossless items.** If two players grab the same item, the first gets it and the other is told who did.
  Items keep their state (water, calories, pages read, rounds, fuel); arrows show where they land; quartered meat,
  hide and guts appear for everybody. A carcass is harvested or quartered by one player at a time, so nothing is doubled.
- **See your friend.** Your friend is drawn as a survivor who shows what they really wear (hat, scarf, gloves and
  clothing colours) and what they hold, and who moves the way they do: walking, crouching, harvesting, crafting,
  reading, cooking, fishing, eating, aiming, climbing, building, reviving and more. A friend in a car sits; a friend
  with a sprained ankle limps. Press G to wave.
- **Hear your friend.** Their footsteps on snow, wood and metal, their footprints and breath in the cold, and their
  coughs, pain, shivering, eating and job tools, all coming from where they are.
- **Shots and fights.** Friends' shots, arrows, throws and noise makers are heard where they happen, with a muzzle
  flash; a fired flare is a red light everybody sees. You see the wolf, bear or moose your friend is fighting where it
  really is, in its own struggle animation. Shots and noise makers scare animals, and a friend's torch keeps wolves
  away from you too.
- **Hunting and wildlife.** Wolves and bears go after the nearest player, and everyone sees it.
  A deer one of you shoots can be harvested by the other.
- **Cooking and fires.** A pot, can or skillet on a stove or fire shows the same food, snow or water for everybody
  and cooks at the same pace; only one player can take what is in it. Charcoal taken from a fire is gone for everybody.
- **Built and changed things are shared.** Snow shelters, rock caches (with their names on everyone's map), climbing
  ropes, ice fishing holes, forced locks, snares, spray paint marks, broken-down objects, harvested plants and the
  safehouse's furniture and decorations. Doors, lockers, car doors, safes, keypads, switch boxes, valves and the mine
  lift change live for everybody. Two players cannot work on the same thing at once.
- **Downed, not dead.** At zero condition you go down instead of dying. A pulsing red light and a sound show your
  friends where you are, and they have 10 minutes to revive you (hold F3). If nobody comes, you wake up somewhere safe
  and your gear stays where you fell, marked by a light.
- **Sleep together.** Time only speeds up when everyone sleeps or passes time.
- **Jobs move everybody's clock.** Harvesting, crafting, reading, breaking down or fishing runs at the game's own
  speed; when it ends, everybody's clock moves on by the job's time together. Nobody waits. Recipes and blueprints
  one player finds are learned by everybody playing.
- **The world follows the host.** The aurora, which wires and lights work, the weather and the clock are the host's.
- **2.60 content.** The steam train has one driver at a time; switches, turntables, fuel and repairs are shared,
  and so are whale-oil heaters.
- **Proximity voice chat.** Push to talk (T; U on game 2.60 and later, where the game uses T for the train). Closer
  is louder, and the voice comes from where your friend is.
- **Hand things over.** Face your friend and press V to give what is in your hands, or pick an item in
  the inventory and press V.
- **Whistle.** Press B; your friend hears it and is told roughly where it came from.
- **Shared charcoal map.** What one of you maps shows up on the other's map.
- **Friendly fire** is on: rifle, revolver, shotgun, flare gun and arrows hurt your friend.
- **A CO-OP menu in the game's own style**, in the main menu and the Esc menu: host, join, **SETTINGS** (your name,
  voice, keys, world rules, password and connection, saved at once; the host's world rules count for everybody),
  **PLAYERS** (who is where, their latency and health; the host can remove a player) and feedback. Joining shows each
  step and says clearly why it failed. The mod speaks English, or Turkish when the game is set to Turkish.
- **Safe sessions.** A lost connection reconnects by itself and you carry on in the same world. Leaving hands your
  part of the world to the host first, and the host's world is saved every 10 minutes and when a friend leaves.
- **An optional server password** keeps strangers out.

## Requirements

- The Long Dark (Steam or Epic), **survival mode**. Every player needs the **same game version number** (shown at the
  top left of the main menu, for example 2.55) and the **same mod version**. Steam and Epic players can play together:
  Epic's latest version is 2.55 (Steam is at 2.61), so Steam players who play with Epic friends roll back to 2.55
  (see below). The mod is tested on 2.55 and 2.61.
- [MelonLoader](https://github.com/LavaGang/MelonLoader.Installer/releases) **0.7.3**.
- Windows. A microphone if you want to talk.
- Up to 4 players (you included).

## Installing

**Easy way (recommended):** download `TLD-Shared-World-<version>-HAZIR-MelonLoader-dahil.zip` from
[Releases](../../releases). It has MelonLoader 0.7.3 and the mod in one zip: close the game, delete any old
`MelonLoader` folder, `winhttp.dll` and `version.dll` in the game folder, copy what is inside the zip next to
`tld.exe`, and start the game. `HAZIR-KURULUM-OKU.txt` in the zip says the same in Turkish and English.

**By hand:**

1. Install MelonLoader 0.7.3 for The Long Dark with the MelonLoader installer, then start the game once
   and close it (the first start can take a few minutes).
2. Download `TLD-Shared-World-<version>.zip` from [Releases](../../releases) and unzip it.
3. Close the game and double-click `install.bat` (it finds Steam and Epic installs and asks first).
   By hand: copy `Mods\TLDCoop.dll` into the game's `Mods` folder and the three DLLs in `UserLibs`
   into the game's `UserLibs` folder.
4. Start the game. The MelonLoader console should list **TLD Shared World (Ortak Dunya)**.

### Common problems

- **The game starts without the black MelonLoader window**: MelonLoader is missing or was installed as the wrong
  kind (its folder has `net35`/`net472` but no `net6`). Use the ready package. If it still happens, your antivirus
  may be deleting `winhttp.dll` (Windows Security > Protection history).
- **Red text "0x800711C7" (Application Control policy has blocked this file)**: Windows 11's Smart App Control
  blocks the files MelonLoader makes. Windows Security > App & browser control > Smart App Control > Off
  (a security setting: your call).
- **Epic: the game sits on its loading screen**: Epic may be showing a cloud save conflict window behind it.
  Bring the Epic Games Launcher to the front and choose *Upload to cloud* to keep your newer local save.
- **"Error Generating Interop Assemblies" after rolling Steam back**: delete
  `MelonLoader\Dependencies\Il2CppAssemblyGenerator\Cpp2IL\cpp2il_out` in the game folder and start again.
- **The first start after a game update takes a few minutes**: MelonLoader rebuilds its files for the new game
  version. Let it finish.

### Rolling Steam back to 2.55

Open `steam://open/console` in a browser or Win+R, type
`download_depot 305620 305621 3631420424042153719`, wait for "Depot download complete", then copy the files from
the folder it names over your game folder (back up your saves first). Turn off automatic updates for the game.

## Playing

**Host (the world's owner)**
1. Load your own survival save.
2. Esc → **CO-OP** → **HOST**.
3. The same menu shows your address: **INTERNET: …** for a friend in another home, **HOME NETWORK: …**
   for a friend on the same router. Choosing it copies it; send it to your friend.
4. If you want a password: CO-OP → SETTINGS → CONNECTION → **SERVER PASSWORD**, and tell it to your friend.

**Joining friend**
1. Copy the address your friend sent you.
2. Main menu → **CO-OP** → **JOIN (COPIED): …** (or **TYPE ADDRESS**). If the server has a password, the menu
   asks for it.
3. Wait for **SHARED WORLD READY**, then open Survival → Load. The save called **ORTAK DUNYA** opens by itself.

**Over the internet:** when you host, the mod asks your router to open UDP port 27500 (UPnP). If the
menu says your router did not open it, turn on UPnP in the router or forward UDP 27500 to your PC.
If that is not possible (some internet providers do not allow it), install the same VPN on both PCs
(Radmin VPN, Tailscale or Hamachi) and use the address it gives you.

## Keys

| Key | What it does |
|---|---|
| Esc → CO-OP | host, join, settings, players, copy your address, leave, feedback |
| F9 / F10 / F11 | shortcuts: host / join / leave |
| F6 | status, your address and the key list |
| F3 | hold 5 s next to a downed friend to revive them; hold 3 s while down to give up |
| F8 | get up while waiting for the others to sleep |
| T | push to talk (U on game 2.60 and later, where the game uses T for the train) |
| B | whistle |
| V | give the item in your hands (or the one selected in the inventory) |
| G | wave |

If T, B, V or G is already used by the game, the mod picks a free key and shows it when you enter the world.

## Settings

Most settings can be changed in the game: **CO-OP → SETTINGS** (saved at once). All of them are in
`<game folder>\UserData\MelonPreferences.cfg`, under `[TLDCoop]` (each line has an English and a Turkish
description). Some useful ones:

| Setting | Default | |
|---|---|---|
| `Dil` | `auto` | language: `auto`, `en` or `tr` |
| `OyuncuAdi` | your Windows user name | the name your friends see |
| `DostAtesi` | `true` | friendly fire |
| `IsSuresi` | `true` | a job's time moves everybody's clock on together |
| `SesliKonusma` / `SesMenzili` | `true` / `40` | voice chat and its range in metres |
| `KonusTusu` / `IslikTusu` / `VerTusu` / `SelamTusu` | `T` / `B` / `V` / `G` | talk, whistle, give and wave keys |
| `YereYigilma` / `YerdeKalmaDakika` | `true` / `10` | downed state and how long you can be revived |
| `KiyafetGorunumu` | `true` | your friend's figure shows their real clothes |
| `ArkadasAdlari` / `HaritadaArkadaslar` | `false` / `false` | friends' names when you look at them / friends on your map |
| `HayvanDovusAnimasyonu` | `true` | an animal fighting a friend uses the game's own struggle animation |
| `SunucuSifresi` | empty | server password (empty = none) |
| `Port` / `OtomatikPortAc` | `27500` / `true` | server port and automatic port opening (UPnP) |
| `MaksOyuncu` | `4` | most players on a server |

## Known issues

This is a beta made by a small studio. These are the things we know about:

- **Beta.** The first sessions between two homes over the internet were played with 0.14. 0.15.0 is a large
  update (almost everything you do is now shared); it went through long two-game test runs, but not yet between
  two homes. 0.15.1 fixes boiled water and melted snow that could not be taken from a pot or a can while playing
  together (reported by a player). Please tell us what breaks.
- **Death.** If nobody lifts you within the downed time (10 minutes) you die for real: your gear stays where you
  fell and you carry on without it. If nobody is left standing (everyone is down), the game ends after 30 seconds
  and the game's own death runs: the shared world's save is deleted, as in single player.
- **Ground items follow the host.** When you arrive in a region or building, the loose items on the ground
  (sticks and the like) are made to match the host's game (0.14.3). An item you dropped in the last 30 seconds
  and lit torches or flares are kept.
- **2 players tested.** The server takes up to 4, and sleep, downed state and animals are written for
  more than two, but 3 and 4 player games have not been tried yet.
- **The password is optional and simple.** Without one, anyone with your address and the same mod can join (up to
  the player limit). It keeps strangers out but is not strong security: the host's password is stored in plain text
  in `MelonPreferences.cfg`. A removed player can join again after two minutes.
- **Internet needs an open port.** Without UPnP or port forwarding (or a VPN) a friend in another home cannot connect.
- **Same versions only.** Different game version numbers or mod versions are refused (Steam and Epic builds of the
  same version are fine), so a Steam 2.61 player and an Epic 2.55 player cannot play together. A game update can
  break the mod until a new version is out. At every start the mod checks each place where it hooks into the game
  and skips any that would be unsafe on your game build (the log's "Hook guard" line lists them); a few small things
  are then covered another way, for example a switch box set by the game itself is not sent.
- **Survival mode only.** The Wintermute story mode is not supported; challenges and Tales are not tested.
- **The world lives in the host's save.** Without the host there is no shared world to play in.
- **A job's time is skipped for everybody.** When one of you reads for an hour, the others' clocks jump an hour
  too, without their hunger or cold adding up for that hour. Sleeping and passing time still need everyone.
- **The friend's figure is the mod's own survivor model**, not the game's characters. Clothes are shown
  by kind and colour, and its movements are the mod's own, not the game's animations.
- **Voice chat** uses Windows' default microphone and speakers, with no echo or noise filtering, and the
  device cannot be chosen in the game.
- **Pasting an address with Ctrl+V** into the address box has not been tested; *JOIN (COPIED)* in the
  menu does the same job and is tested.
- The mod is in **English and Turkish** only.

Smaller things:

- Some game sounds are made for your own character only: a friend's gunshot, cry, steps or voice may sound as if it
  came from you. Turn that kind of sound off in CO-OP → SETTINGS (FRIENDS' EFFECTS, FRIENDS' BODY SOUNDS and the
  like) and tell us.
- If your camera or controls act up while you watch a friend's struggle, turn `HayvanDovusAnimasyonu` off (the animal
  then only lunges).
- Notes, postcards and recipe cards are personal: each player picks up their own copy. Arrows stuck in an animal come
  back only to the shooter, when they harvest it.
- Taking from a pot waits for the host's yes; on a slow connection a very quick click can be refused once. Two players
  feeding the same fire at the very same moment may count one log only.
- If the host does not answer within 1.5 seconds (for example while it loads a region), a harvest starts anyway; in
  that moment two players could still both take from the same carcass.
- Curing boxes and tip-ups (passive ice fishing) are not shared live: use them one player at a time. A friend pulling a
  travois is shown without the travois.
- While a friend rides the mine lift you see it jump to the floor where it stops.
- Only the host's game can trade with the trader and repair or switch on transmitters; a friend's trader trust updates
  at the next join.
- The steam train cannot move while a friend is in its region (`TrenBolgedeYalniz`). The island exchange box works only
  while you are alone in its region. 2.60's effort-tap interactions are not shared.
- While a friend is in the same place, decorations cannot be dropped from the backpack (place them in customise mode).
  Framed photos show their picture only on the photographer's game.
- Jobs shorter than 3 game minutes do not move the shared clock. Each research book gives its skill points to the
  player who finishes it.
- A friend in a menu or still joining counts as someone who can come: the 30-second game over only happens when
  everybody in the session is down.
- What you do while the connection is lost does not reach the host; in a place the host is also in, items you picked
  up or dropped meanwhile may follow the host's world after the reconnect.
- Two friends in a region the host is not in each see their own animals; a rabbit you catch and let go stays only in
  your game.
- In a car a friend is drawn seated at the camera's height; in a few poses the clothed figure's shoulder can look
  pinched.
- With `HaritadaArkadaslar` on, friends are shown on the map even where the game hides your own position.
- A shared world is a survival world: hosting is refused in story mode and in challenges.
- Thin ice broken by one player is shared through the region's save, not live.

## Feedback

Found a bug or have an idea? Write to **destek@topraklikgamedevstudio.com** (in the game:
CO-OP → FEEDBACK copies the address) or open an [issue](../../issues).

Please include:
- the mod version and the game version, and Steam or Epic;
- whether you were the host or the joining player, and what happened just before the problem;
- the log files `<game folder>\MelonLoader\Latest.log` and `<game folder>\UserData\TLDCoop-*.log`
  (the newest one).

## Support the mod

The mod is free and stays free for everyone. If you enjoy it and want to say thanks, you can support
Topraklık Game Dev Studio through the **Sponsor** button on this page. Donations are optional and do
not unlock anything; everyone gets the same mod.

## Building from source

1. Install the .NET 6 SDK (or newer).
2. Install MelonLoader 0.7.3 into the game and start it once. Copy these from the game folder into a
   `refs` folder at the root of this repository: `MelonLoader\net6\MelonLoader.dll`,
   `MelonLoader\net6\0Harmony.dll`, `MelonLoader\net6\Il2CppInterop.Runtime.dll`,
   `MelonLoader\net6\Il2CppInterop.Common.dll` and everything the project references from
   `MelonLoader\Il2CppAssemblies` (see `src\TLDCoop.csproj`). They belong to the game and to
   MelonLoader, so they are not in this repository.
3. `dotnet build src -c Release` writes `TLDCoop.dll`.

The friend's body (`src/survivor.bin`) is made by `tools/model/gen_survivor.py`.
`src/TestHarness.cs` is the test driver used during development; it only acts on a command file that
players never have.

## Credits and licences

- Made by **Topraklık Game Dev Studio**. Licensed under the [GNU GPL v3](LICENSE): you may use, change
  and share it, and what you share must stay under the same licence with its source.
- [LiteNetLib](https://github.com/RevenantX/LiteNetLib) (MIT) for networking and
  [NAudio](https://github.com/naudio/NAudio) (MIT, © Mark Heath) for voice; their licences are in
  `package/licenses` and in the download.
- Runs on [MelonLoader](https://github.com/LavaGang/MelonLoader) and Harmony.

This is an unofficial fan-made mod. It is not made, endorsed or supported by Hinterland Studio.
The Long Dark is a trademark of Hinterland Studio Inc. You need your own copy of the game.
