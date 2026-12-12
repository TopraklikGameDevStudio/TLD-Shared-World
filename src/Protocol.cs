namespace TLDCoop
{
    /// <summary>Message ids. Every packet starts with one byte from this list.</summary>
    internal enum Msg : byte
    {
        Hello = 1,        // client -> host: modVersion, gameVersion, name
        Welcome = 2,      // host -> client: yourId, hostName
        Reject = 3,       // host -> client: reason
        PlayerJoined = 12, // host -> all: id, name
        PlayerLeft = 11,  // host -> all: id
        PlayerState = 10, // both ways: id, scene, x, y, z, yaw, crouch, held light, away, sleep (0 awake, 1 sleeping, 2 passing time), downed (0 up, 1 on the ground), seconds left on the ground, where they look (signed byte, degrees, down is positive; since 0.10.0), activity (ActivityKind) and its arg (since 0.15; one field list: PlayerStateData in Network.cs)
        WorldTime = 20,   // host -> clients: elapsedHours, normalizedTime, day
        Weather = 21,     // host -> clients: serialized weather, stage
        TimeAccel = 22,   // host -> clients: does everyone sleep?, speed factor (0 = your own), host clock hours, who is awake (255 nobody)
        RequestWorld = 30,  // client -> host
        WorldData = 31,     // host -> client: save file bytes
        WorldNotReady = 32, // host -> client: reason
        ItemRemoved = 40,   // scene, item ref (0.15, at the end: kind 0 taken, 1 gone without being taken, 2 a personal collectible)
        ItemSpawned = 41,   // scene, guid, prefab, pos, rot, hp, units (0.15, at the end: the item as the game saves it ("" while it flies), flags 1 = replace the copy here)
        ContainerState = 42,// scene, guid, pos, serialized container (first look only)
        ContainerItemRemoved = 43, // scene, container guid, pos, prefab, instance id, hp, units (0.15, at the end: 1 = part of a stack, the rest follows as "added")
        ContainerItemAdded = 44,   // same (0.15, at the end: the item as the game saves it)
        AnimalInfo = 60,           // host -> clients: scene, id, guid, spawn region guid + pos, prefab, wildlife mode
        AnimalStates = 61,         // host -> clients (unreliable): scene, n x (id, pos, yaw, ai mode, owner player, target (player id, 254 other, 255 none), hp)
        AnimalGone = 62,           // host -> clients: scene, id
        AnimalReact = 64,          // to the animal's owner (a client's goes through the host): scene, id, ai mode wanted (flee/stunned), player pos
        AnimalDamage = 63,         // to the animal's owner (a client's goes through the host): scene, id, damage, bleed minutes, source, collider, weapon
        AnimalOwner = 65,          // host -> one client: scene, id, round, what (1 it is yours now, 2 give it back, 3 taken back, 4 no), detail, reason, the animal's state
        AnimalOwnerNote = 66,      // client -> host: scene, id, round, what (1 took it, 2 could not, 3 here it is back, 4 busy: keeping it, 5 I want it (test), 6 it died here, 7 it noticed my player, 8 caught in my player's hands: remove it, no carcass (0.15)), detail, reason, state
        AnimalOwnerStates = 67,    // owner client -> host (unreliable): scene, n x (id, pos, yaw, ai mode, target, hp, wounds)
        FireState = 50,            // scene, guid, prefab address, pos, rot, serialized fire (0.15, at the end: why, e.g. 6 torch taken, 7 test, 8 campfire built)
        CarcassState = 51,         // scene, animal kind, pos, serialized carcass
        CarcassGone = 52,
        SceneAsk = 70,             // client -> host: ask id, region save name, region name, hash of the copy it holds ("I am about to load this: who has the newest?")
        SceneAnswer = 71,          // host -> client: ask id, save name, verdict (0 nobody: you make it, 1 wait, 2 off, 3 copy is coming, 4 yours is the newest), bytes
        SceneBlob = 72,            // both ways: kind, flags, ask/request id, source player, save name, region name, length, packed region entry
        SceneLive = 73,            // host -> client: request id, save name ("you stand there: send its state now")
        SceneHere = 74,            // client -> host: save name of the region it now stands in ("" = left), region name
        SceneLiveNo = 75,          // client -> host: request id, save name ("I am not standing there")
        CarcassRequest = 53,       // client -> host: scene, kind, pos, guid (what is left on it?)          // scene, animal kind, pos
        Revive = 80,               // helper -> downed player (a client's goes through the host): target id, helper id ("I lifted you")
        DownedNote = 81,           // downed player -> everyone (host relays): id, what (2 lifted, 3 died the co-op way), helper id or reason, scene, pos
        Whistle = 82,              // whistler -> everyone (host relays): id, scene, pos
        HandOffer = 83,            // giver -> receiver (a client's goes through the host): receiver id, giver id, hand-over number, scene, giver pos, prefab, condition, units, lit light, light state, the item as the game saves it
        PlayerHit = 85,            // shooter -> target (a client's goes through the host): target id, shooter id, scene, damage %, weapon (0.15: 5 = shotgun), head
        MapSurvey = 86,
        Voice = 87,                // talker -> everyone (host relays, unreliable sequenced): id, scene, seq, mu-law 16 kHz frame            // mapper -> everyone (host relays): id, scene, pos (finished a charcoal survey there)            // shooter -> target (a client's goes through the host): target id, shooter id, scene, damage %, weapon, head
        HandAnswer = 84,           // receiver -> giver (a client's goes through the host): giver id, receiver id, hand-over number, answer (1 taken, else why not)
        Look = 88,                 // player -> everyone (host relays under the sender's real id, and tells a newcomer every look it knows): id, flags (1 hat, 2 scarf, 4 gloves), 6 x RGB (hat, scarf, torso, hands, legs, boots)
        Wind = 89,                 // host -> clients: serialized wind (the client's own wind does not change phase on its own)
        MapReveal = 90,            // revealer -> everyone (host relays): id, kind (1 postcard/polaroid, 2 region map), key, flag
        GroundRequest = 91,        // client -> host: scene (send me your loose items there)
        GroundList = 92,           // host -> client: scene, count (-1 = not there yet), per item guid, game id, prefab, pos, rot, hp, units, lit
        TimeJumpAsk = 93,          // client -> host: elapsed hours, normalized time, day, game minutes (my job is over: move the world's clock to mine) (0.15, at the end: ask id (int), job kind (byte))
        TimeJumped = 94,           // host -> clients: whose job (id, name), game minutes the world's clock moved on (0.15, at the end: job kind (byte), the job's own game minutes (float))
        HeldItem = 95,             // player -> everyone (host relays under the sender's real id): id, prefab in the hands ("" = nothing)

        // ---- 0.15 work packages: each adds its messages under ITS OWN marker, inside its own number range ----
        // [WP1 activity 96-99]

        // [WP2 effects 100-103]
        FxShot = 100,              // shooter -> everyone (host relays under the sender's real id; reliable, unordered): id, WeaponArg, flags (1 manufactured bow, 2 a flare round flies: FxFlare follows, 4 a thrown noise maker went off: origin = where), scene, origin x y z, direction x y z, flare number, flare speed m/s
        FxStruggle = 101,          // struggling player -> everyone (host relays): id, struggle number (1..255), what (1 began, 2 still going (every 1.5 s, sequenced), 3 over), AnimalArg, how it ended (0 unknown, 1 animal fled, 2 animal died, 3 player down, 4 broke free), scene, pos x y z, the animal's own struggle sound event ("" unknown)
        FxHurt = 102,              // hurt player -> everyone (host relays; reliable, unordered): id, cause (1 animal, 2 fall, 3 shot, 4 burn, 5 electric, 6 other), how bad (1 light, 2 medium, 3 heavy), scene
        FxFlare = 103,             // flare gun shooter -> everyone (host relays): id, flare number, state (0 flying (sequenced), 1 landed and burning (again every 5 s), 2 burnt out), scene, pos x y z

        // [WP3 objects 104-107]
        ObjClaim = 104,            // player -> host, host -> the other clients (under the sender's real id): id, what (1 I am at this object: panel open / hold begun; also renews, 2 I let it go, 3 the job is running), claim number, scene, object (kind 1 break-down / 2 plant, guid, name, pos)
        ObjClaimAnswer = 105,      // host -> the asker: claim number, verdict (1 yours, 2 a friend holds it, 3 it is already done this session: the ObjDone follows), that player's id, kind
        ObjDone = 106,             // doer -> everyone (host relays under the sender's real id; also host -> one client with verdict 3): id, scene, object, flags (1 the game switched the object off, 2 sent again to a player whose copy still had it, 4 the plant never grows back), plant grows back at (the game's m_RefreshTime), game hours when done
        ObjList = 107,             // client -> host: 0, scene ("what has been done there this session?"); host -> client: 1, scene, total, n x (doer id, object, flags, grows back at, hours when done, seconds ago)

        // [WP4 structures 108-111]
        StructState = 108,         // player -> everyone (a client's goes through the host, relayed under the sender's real id): scene, id, kind (1 snow shelter, 2 rope, 3 ice hole, 4 lock, 5 snare, 6 rock cache, 7 spray paint mark, 8 travois, 9 noise maker), what (1 state, 2 gone), key (guid or "pos:x,y,z"), x, y, z, then the kind's own fields (StructureSync*.cs)
        StructClaim = 109,         // client -> host: kind, scene, key, 1 claim / 0 release; host -> everyone (or one newcomer): kind, scene, key, owner (255 free), asker, granted
        StructGlobal = 110,        // player -> everyone (host relays under the sender's real id): id, what (1 rock cache list entry, 2 unlocked companion locks), a, b, c (strings) — global save state, applied whatever the region

        // [WP5 cooking 112-115]
        PotState = 112,            // player -> everyone (host relays under the sender's real id; beats only to that scene, a snapshot only to its target): scene, sender id, why (0 a player's change, 1 authority beat, 2 gone, 3 snapshot for a newcomer), revision, flags (1 on a place, 2 stand-in pot, 4 holds food, 8 food description included), target id (255 all), pot guid, pot prefab, pos, rot, hp, fire guid + pos, slot index, place key, place pos, cooked hours, grace hours, snow units, water units, cooking state, food guid, food prefab, pot as the game saves it, food as the game saves it
        PotClaim = 113,            // client -> host: scene, sender id, 1 ask / 2 release, place-or-pot key, sender id; host -> all: scene, 0, 3 held, key, holder id (255 free) ("who uses this cooking place / pot"; renewed every 2 s while in use, lapses after 6 s)
        FireEvent = 114,           // player -> everyone (host relays under the sender's real id; doors only to that scene): scene, sender id, kind (1 campfire dismantled, 2 stove door opened, 3 stove door closed), fire guid, pos

        // [WP6 downed 116-119]
        ReviveProgress = 116,      // helper -> everyone (host relays under the helper's real id): helper id, downed player's id, phase (0 let go, 1 holding, 2 done), seconds held x10 (byte); sent once a second while F3 is held
        DownedCause = 117,         // downed player -> everyone (host relays under the sender's real id): id, cause (DownedSync.Cause*: 1 wolf, 2 bear, 3 moose, 4 cougar, 5 fall, 6 cold ... 0 unknown), scene, pos
        GearPile = 118,            // pile owner -> everyone (host relays; "here" only under the owner's real id; tells a newcomer every pile it knows): owner id, pile number, what (1 here, 0 picked up), scene, pos, item count (ushort), guid count (byte), item guids

        // [WP7 menu 120-123]   (also since 0.15, at the END of old messages: Hello + hash of the server password the joiner typed ("" = none);
        //                       Reject + reason code (JoinFail); a refusal or kick also sends code + reason with LiteNetLib's disconnect data)
        Rules = 120,               // host -> clients (to a newcomer, and again when the host changes one): version (1), flags (1 friendly fire, 2 sleep together, 4 downed state, 8 job time, 16 animal ownership, 32 region hand-over, 64 the server has a password), downed minutes, most players
        Kick = 121,                // host -> one client: why, in both languages ("the host removed you"); the connection closes right after
        Pings = 122,               // host -> clients (unreliable, every 2 s): n x (player id, latency to the host in ms)
        WorldSize = 123,           // host -> the joining client, just before WorldData: bytes of that message (for the download's progress)

        // [WP8 jobs 124-127]
        JobNote = 124,             // player -> everyone (host relays under the sender's real id): id, state (1 started, 2 ended), job kind (JobKind), game minutes (planned at the start, done at the end), scene
        JobAnswer = 125,           // host -> the client that sent a TimeJumpAsk: ask id, answer (1 moved, 2 already there, 3 queued: host loading, 4 too long, 5 host not in the world), world clock hours, game minutes moved
        KnowledgeShare = 126,      // player -> everyone (host relays under the sender's real id): id, what (1 recipe, 2 blueprint), asset name (learned from a found item: the others learn it too)
                                   // (TimeJumpAsk 93 got ask id + job kind at its end, TimeJumped 94 got job kind + job game minutes at its end, both in 0.15)

        // [WP9 items 128-131]
        ItemDenied = 128,          // host -> one client: kind (0 ground, 1 container), winner id, scene, guid (the item's; the container's for kind 1), game id, prefab, units ("somebody was first: give it back")
        ItemStateAsk = 129,        // client -> host: scene, count, count x guid ("send me these loose items as the game saves them"; answered with ItemSpawned, flag 1)
        CarcassClaim = 130,        // (0.15 fix) one player at a time harvests or quarters a carcass: op (1 ask, also renews: player -> host; 2 give back: player -> host; 3 answer: host -> the asker; 4 notice: host -> all clients), claim number, player id (ask / give back: the sender; answer / notice: who works it, 255 nobody), carcass (scene, animal kind, object guid, x, y, z); the host decides from these alone, first asker wins

        // [WP10 animals 132-135]
        // (0.15 needs no new message: AnimalOwnerNote got what = 8 "caught in my player's hands: remove it, no carcass"; older hosts ignore it)

        // [WP11 presence 136-139]

        // [WP12 interact 140-143]
        InteractState = 140,       // player -> everyone (host relays under the sender's real id; doors, switch boxes, valves and active switches also back to the sender, so every game ends in the host's order): scene, id, kind, object guid, pos, object name, value
        InteractClaim = 141,       // client <-> host: op (1 ask, 2 give back, 3 answer, 4 notice to all), kind, key ("scene|object"), holder id (255 nobody); the host decides from the key alone, first asker wins
        InteractBlob = 142,        // player -> everyone (host relays under the sender's real id): scene, id, kind, object guid, pos, object name, the object's own saved text (safe, lift)

        // [WP13 global 144-147]
        Aurora = 144,              // host -> clients (on change, every 10 s, to a newcomer at once): flags (1 aurora on, 2 fully on, 4 boost), strength 0-1, weather stage, the aurora manager's save text (forced aurora, "no aurora yet", count), host clock hours
        GlobalBlob = 145,          // host -> clients (on change, every 60 s, to a newcomer, when asked): key, FNV-1a hash, encoding (0 UTF-8, 1 LZF), bytes: a world-level manager's save text (beachcombing, aurora screens, transmitters ...)
        GlobalAsk = 146,           // client -> host: key ("*" = everything, "aurora", or a blob key): send it to me now
        AuroraFields = 147,        // everyone (host relays under the sender's real id): id, scene, flags, n x (guid or name@pos, state). Flags 1 = aurora on there: a scene's lowest-id player tells how its aurora fields came out (state 1 live, 2 may still roll); flags 2 = aurora-powered switches (state 1 on, 0 off) flipped by that player, +4 = all of them for a newcomer

        // [WP14 vitals 148-151]
        Vitals = 148,              // player -> everyone (host relays under the sender's real id; sequenced, every 2 s and on change): id, condition % (255 unknown), flags (uint, VitalsFlag bits), felt temperature °C (sbyte, -128 unknown), warmth/rest/water/food % (4 bytes, 255 unknown), voice (0 male, 1 female, 255 unknown)
        BodySound = 149,           // player -> everyone (host relays under the sender's real id): id, op (1 play: token, event name, flags 1=may loop | 2 stop: token | 3 still playing: n x token, sequenced | 4 stop all)
        // 150-151 spare (150 was planned for "treat a friend": not built, see the wp14 report)

        // [WP15 session 152-155]
        Leaving = 152,             // client -> host: request no, reason (1 left, 2 game closed, 3 test, 4 "bye" = the answer to HostClosing), flags (1 its region went just before this, 2 character backup taken): "I leave on purpose"; host -> that client: the same request no, reason 0 (the answer: everything sent before it has arrived)
        Rejoin = 153,              // client -> host, after every Welcome: its token ("" = none yet), flags (1 still playing the co-op copy of that token's session), scene
        RejoinAnswer = 154,        // host -> that client: verdict (0 new: the world comes as usual, 1 taken back: carry on in your copy, no new world, 2 your copy is not this session's: join again from the menu), the player's token; verdict 3 (host -> the others): a friend reconnected, name
        HostClosing = 155,         // host -> all clients: reason (1 the server was stopped, 2 the game was closed, 3 test): the session ends on purpose, nobody reconnects

        // [WP16 audit 156-159]
        AuditDigest = 156,         // client -> host (to compare, or answering an AuditAsk): audit id, flags (1 answers the host's ask, 2 watch round: log nothing, 4 not in that scene, 8 not ready), pass (0 single, 1 first of two, 2 confirmation), scene, sections ("" = all), part, parts (0 = no digest, only why), total bytes, LZF-packed part of the digest text (or the reason / the scene it is in)
        AuditResult = 157,         // host -> client: audit id, pass, flags (2 watch), scene, verdict (0 equal, 1 differences, 2 host elsewhere, 3 not ready, 4 unreadable, 6 no answer, 7 left, 8 not there), why, lines (client, host), metres apart, per section (name, differences), the first 20 differences of each section (section, what, who has it (1 client, 2 host), client value, host value, summary line?), all differences
        AuditAsk = 158,            // host -> one client: audit id, flags (2 watch), pass, scene, sections ("" = all) ("send me your digest of this scene")
        // 159: kept free for wp16

        // [WP17 train 160-163]
        TrainClaim = 160,          // client -> host: what (1 I want the train's cab, 2 I left it, 3 I am in it: keep it mine), train guid, scene
        TrainHolder = 161,         // host -> clients (everyone on a change, else the one who asked): train guid, holder id (255 nobody), holder's scene, why (1 given, 2 somebody else has it, 3 freed, 4 timed out, 5 holder left, 6 for a newcomer)
        TrainNote = 162,           // player -> everyone (host relays under the sender's real id): sender id, kind, scene, then by kind: 1 track switch/turntable/obstacle (guid, element kind, saved text), 2 liquid tank (key, change, level after), 3 train part (train guid, part, condition), 4 boiler (train guid, on), 5 whistle (train guid, x, y, z), 6 whale-oil heater (x, y, z, what 1 on 2 off 3 burn rate 4 refuel, value, level after)
        TrainState = 163,          // cab holder -> everyone (host relays): sender id, scene, kind (1 parked/stopped with saved data, 2 moving), count, per car: guid, asset guid, world pos, spline guid, spline metres, direction, axis, removed, [saved car data]

        // [WP18 decor 164-167]
        DecorOp = 164,             // player -> everyone (host relays under the sender's real id): id, scene, op (1 placed/moved, 2 into the player's bag, 3 destroyed, 4 into a container, 5 out of a container, 6 junk cleared, 7 repaired), guid, object name, addressable, from pos, pos, rot, scale, stacking parent guid, container guid, container pos
        DecorClaim = 165,          // a decoration held in the hands: client -> host (1 ask, 2 release); host -> everyone (3 held by, 4 free) or -> the asker (5 denied): kind, player id, scene, guid
        DecorPresence = 166,       // player -> everyone (host relays under the sender's real id): id, scene, customising yes/no (friends in that scene get a HUD line)
        DecorGear = 167,           // player -> everyone (host relays under the sender's real id): id, scene, count, per loose item that moved along with a piece of furniture: guid, instance id, prefab, old pos, new pos, new rot

        // ---- end of 0.15 work packages ----
    }

    internal static class Protocol
    {
        public const string ConnectKey = "TLDCoop-proto-2";
        public const byte HostId = 0;
    }
}
