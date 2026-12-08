using LiteNetLib;
using LiteNetLib.Utils;

namespace SoulstoneCoop.Net;

public enum PacketType : byte
{
    PlayerInput = 1,   // client -> host: movement/aim/skill input for this frame
    PlayerState = 2,   // host -> client: authoritative transform/anim state for the remote player entity
    WorldSnapshot = 3, // host -> client: batched enemy/drop state
    LevelUpChoice = 4, // client -> host: chosen skill on level up
    Revive = 5,        // host -> client: target u8 (1 = client) is revived (phase 4A, ReliableOrdered)
    PauseState = 6,    // either way: sender's LOCAL pause reason (none / pause / level-up)
    EnemySpawn = 7,    // host -> client: enemy netId + prefab key + initial state (ReliableOrdered)
    EnemyDespawn = 8,  // host -> client: enemy recycled without dying (ReliableOrdered)
    EnemyDied = 9,     // host -> client: enemy killed, play the death (ReliableOrdered)
    EnemySnapshot = 10, // host -> client: positions/yaw/HP of live enemies, sliced (Unreliable)
    ClientDamage = 11, // client -> host: damage the client dealt to puppets, summed per netId per tick (ReliableUnordered)
    DamageToClient = 12, // host -> client: a hit on the client's proxy (healthChange f32, attacker netId u16) (ReliableOrdered)
    ClientState = 13,  // client -> host: local player dead flag + hp/maxHp/armor/damageReduction/block, every 0.5 s (ReliableOrdered)
    SkillCast = 14,    // either way: the sender's local player cast a skill, replayed visual-only on the RemoteCaster (ReliableOrdered)
    SkillChannelEnd = 15, // either way: a channel started by SkillCast stopped (ReliableOrdered, same channel as SkillCast)
    LootDrop = 16,     // host -> client: one LootUtil.ProcessLoot call's arguments, replayed locally (ReliableOrdered, before EnemyDied)
    XpShare = 17,      // either way: raw XP the sender's player collected (team XP: the receiver adds it too) (ReliableOrdered)
    CoopLife = 18,     // host -> client: hostDown u8 | clientDown u8 | revive progress f32, on change and 5 Hz while someone is down (ReliableOrdered)
    RunEnd = 19,       // host -> client: the run ends (Defeat / Victory / Surrender / PortalHome) for both (ReliableOrdered)
    RunEndRequest = 20, // client -> host: the client surrendered or took the Home portal (ReliableOrdered)
    EnemyCast = 21,    // host -> client: a boss/elite/special enemy cast, replayed visual-only on its puppet (phase 4D, ReliableUnordered)
    ObjectiveSync = 22, // host -> client: kills, tier, completed kill objectives, boss objective Current/Total, on change + every 2 s (phase 4D fix, ReliableOrdered)
    EnemyAttackAnim = 23, // host -> clients: regular enemies' attack animations: count u8 | count * (netId u16, state hash i32, fade f32, layer u8) (Unreliable)
    // 22-29 reserved for phase 4D
    Hello = 30,        // either way: name, character, weapon, skins, mod version (phase 6, on connect and when it changes) (ReliableOrdered)
    LobbyState = 31,   // either way: sender is in the menu / loading a run / in a run (phase 6, on change) (ReliableOrdered)
    RunStart = 32,     // host -> client: scene, mode, mastery tier/level, Survivors affixes: start the same run (phase 6) (ReliableOrdered)
    RunJoinRequest = 34,  // client -> host, 1.6.0: the client is in the menu and pressed Fight while the host is in a run: bring me in (no payload) (ReliableOrdered)
    RunStartRefused = 33, // client -> host: could not follow RunStart, with the reason (phase 6) (ReliableOrdered)
    // 50-59: phase 5
    PartnerHealth = 50, // either way: sender's hp f32 | maxHp f32 | flags u8 (1 down, 2 dead), on change at <= 5 Hz + every 1 s (ReliableOrdered)
    SummonSpawn = 51,   // either way: one of the sender's summons/companions/panther, to show as a visual-only clone (ReliableOrdered, refreshed every 3 s)
    SummonDespawn = 52, // either way: that summon is gone (ReliableOrdered)
    SummonStates = 53,  // either way: positions/yaw of the sender's live summons, ~12 Hz (Sequenced)
    DashState = 54,     // either way: the sender's player started (1) / stopped (0) dashing, on change (ReliableOrdered)
    // 70-79: small pending items (docs/pendencias-notas.md)
    GodCast = 70,      // host -> client: the God-Entity cast a meteor, replayed visual-only on the RemoteCaster (ReliableUnordered)
    ProxyStatus = 71,  // host -> client: a status/stun applied to the client's proxy, replayed on the local player (ReliableUnordered)
    EnemyStatus = 72,       // host -> client: statuses others added to enemies near that client, mirrored on its puppets, ~10 Hz (ReliableUnordered)
    ClientEnemyStatus = 73, // client -> host: statuses the client added to its puppets, applied to the real enemies, ~10 Hz (ReliableUnordered)
    // 90-99: portals (docs/portais-notas.md)
    PortalTransition = 90, // host -> client: the host took the Endless/BossRush portal (with the map it drew) or restarted: follow it (ReliableOrdered)
    PortalRequest = 91,    // client -> host: the client walked into the Endless/BossRush portal; the host decides (ReliableOrdered)
    // 100-119: phase 9, up to 8 players (docs/fase9-investigacao.md)
    Relayed = 100,     // host -> client: origin slot u8 | a client's packet (type byte included), forwarded to the other clients
    PlayersState = 101, // host -> clients: every player's position, 20 Hz (Sequenced): count u8 | count * (slot u8, x, y, z, yaw f32, sentMs u32)
    Welcome = 102,     // host -> new client, first packet: yourSlot u8 | maxPlayers u8 | n u8 | n * slot u8 (the other clients)
    PlayerLeft = 103,  // host -> clients: slot u8 left the session (ReliableOrdered, before the slot is handed out again)
    PauseOverride = 104, // host -> clients: mask u8 of the players whose pause the host lifted (Esc closed on the host, or F4) (ReliableOrdered)
    // 1.10.0, issue #13: the upgrade-selection pause (Net/UpgradePause). New types, nothing above changed.
    UpgradeState = 105,   // client -> host: run i32 | stage i32 | seq u16 | pending u8 | queued u8: the client's own upgrade selection, on change + every 2 s in a run (ReliableOrdered, not relayed)
    UpgradeBarrier = 106, // host -> clients: run i32 | stage i32 | seq u16 | mask u16 (players with a pending selection) | flags u8 (1 = upgrade pause on), on change + every 2 s + to a newcomer (ReliableOrdered)
    // 125-129: issue #7, party panel (docs/issue7-notas.md)
    PartyStatus = 125, // either way: sender's level u16 | xp progress u8 (/255) | death guards u8, on change at <= 4 Hz + every 2 s (ReliableOrdered)
    // 130-139: chests, ore and map task markers for every player (docs/baus-notas.md, docs/tarefas-mapa-notas.md)
    RewardSpawn = 130,    // host -> clients: a chest/ore is up: id u16 | prefab name, address, task address (str) | pos 3f | rot 4f | progress f32 | players u8 (ReliableOrdered)
    RewardDespawn = 131,  // host -> clients: that chest is gone: id u16 | opened u8 (ReliableOrdered, after the opening's LootDrop)
    RewardStates = 132,   // host -> clients: count u8 | count * (id u16, progress f32, players u8, speed f32), ~10 Hz while in use (Sequenced)
    RewardPresence = 133, // client -> host: the client's player stands on (1) / left (0) chest id u16 (ReliableOrdered)
    MasteryBossPhase = 152, // host -> clients, 1.8.0: the main boss started a phase transition (intro, portal...): kind u8 (0 initial, 1 intermediate, 2 final) | index u8 (ReliableOrdered)
    MasteryRunePresence = 151, // guest -> host, 1.8.0: our player is on (1) / off (0) the Mastery rune, on change + every 1 s while on (ReliableOrdered)
    CrusadeRunePresence = 170, // guest -> host, 1.9.0: our player is on/off a Crusade lobby titan blood rune: index u8 | on u8 (ReliableOrdered)
    CrusadeLobbyState = 169, // host -> clients, 1.9.0: Crusade lobby: portal taken u8 | runes u8 | runes * (on u8 | timer f32 | active u8), on change + every 2 s (ReliableOrdered)
    CrusadeTriggerPresence = 168, // guest -> host, 1.9.0: our player is on/off the Crusade boss door (0) or room entrance (1): which u8 | on u8 (ReliableOrdered)
    CrusadeMapState = 167,   // host -> clients, 1.9.0: key fragments i32 | door state u8 | door time f32 | room state u8 | room time f32 | kill id str | total i32 | current i32, on change + every 2 s (ReliableOrdered)
    CrusadeDebugJump = 166,  // host -> clients, 1.9.0 test key F8 (Crusade): go to the boss door: pos 3f (ReliableOrdered)
    CrusadeDoorState = 165,  // host -> clients, 1.9.0: the Crusade boss door's holders active u8 (1 colliders, 2 room obstacles, 4 arena obstacles), on change + every 3 s (ReliableOrdered)
    TaskAreaCountdown = 164, // host -> clients, 1.9.0: a running task's area is empty: seconds left u8 | reset u8 (0 s: it went back to its marker) (ReliableOrdered)
    CrusadeBarrier = 163,    // host -> clients, 1.9.0: a Crusade player barrier (task area, boss room) went up/down: id u16 | on u8 | free u8 (task area: holds nobody) | name str | task address str | pos 3f | rot 4f | center 3f | radius f32 (ReliableOrdered)
    CrusadeChoosing = 162,   // host -> clients, 1.9.0: the host's Crusade map selection just opened (no payload) (ReliableOrdered)
    CrusadePortalRequest = 161, // guest -> host, 1.9.0: our player walked into a Crusade portal: portal u8 (Modes.CrusadePortal) (ReliableOrdered)
    CrusadeTransition = 160, // host -> clients, 1.9.0: the host's Crusade scene change: map str | delay f32 | clearLoad u8 | viaPanel u8 | run id i32 | stage i32 (ReliableOrdered)
    MasteryState = 150,   // host -> clients, 1.8.0: Mastery match: cycle i32 | cycles i32 | rune triggers i32 | main boss net id u16 | kills 3 x i32, on change + every 2 s (ReliableOrdered)
    TaskObjective = 135,    // host -> clients: running map tasks' objectives: count u8 | count * (id u16 | kind u8 | objectiveId str | total f32 | current f32 | flags u8), 2 Hz (ReliableOrdered)
    TaskTriggerSpawn = 134, // host -> clients: a map task's start marker is up: id u16 (shared with chests) | marker name, task address (str) | difficulty u8 | pos 3f | rot 4f | progress f32 | players u8 (ReliableOrdered)
    // 140-149: partners' skills, what the cast doesn't carry (docs/proximos-investigacao.md)
    SkillChannelAim = 140, // either way: an open channel's aim: key str | flags u8 (1 front, 2 ground) | [front v3] [ground v3], ~10 Hz (Sequenced)
    ModelState = 142,      // either way: the sender's active character models (ascension...): count u8 | count * (name str | path str | scale f32) | rootScale f32, on change + every 3 s (ReliableOrdered)
    PassiveSpawn = 143,    // either way: one of the sender's passive / mini-game objects is up: id u16 | type u8 | name str | pos 3f | yaw f32 | scale f32 [| radius f32, 1.4.1] (ReliableOrdered, resent every 3 s)
    PassiveDespawn = 144,  // either way: that object is gone: id u16 (ReliableOrdered)
    PassiveStates = 145,   // either way: count u8 | count * (id u16 | pos 3f | yaw f32), only what moved, ~10 Hz (Sequenced)
    PassiveParts = 147,    // either way, 1.4.1: parts of one passive object: id u16 | count u8 | count * (path hash u32 | active u8 | localScale 3f), on change 5 Hz + full every 3 s (ReliableOrdered)
    PassiveMaterials = 148, // either way, 1.5.0: animated shader values of one passive object: id u16 | count u8 | count * (renderer path hash u32 | property name hash u32 | color u8 | f32 or 4 f32), on change 5 Hz + full every 3 s (ReliableOrdered)
    PassiveAnims = 149,    // either way, 1.6.0: animator states of one passive object: id u16 | count u8 | count * (animator path hash u32 | layer u8 | state full path hash i32 | normalized time f32 | speed f32), on change 5 Hz + full every 3 s (ReliableOrdered)
    AscensionFx = 146,     // either way: one effect of the sender's ascension / mechanic (VFX, sound, world light), see AscensionFx (ReliableUnordered)
    // 180-189: 1.11.0
    PassiveAssist = 180,      // either way: our player stands on (1) / left (0) another player's Machine Spirit crystal: owner slot u8 | id u16 | on u8, on change + every 1 s while on (ReliableOrdered, relayed)
    XpBonus = 181,            // either way: the sender's XP multiplier f32 (the game's, all its XP upgrades) | flags u8 (1 = [Coop] SharedXpBonus on, the host's counts), on change + every 5 s (ReliableOrdered, relayed)
    CrusadeVoteOptions = 182, // host -> clients: the Crusade map vote's ballot: session u8 | seconds u8 | count u8 | count * map id str (ReliableOrdered)
    CrusadeVote = 183,        // guest -> host: our vote: session u8 | map id str (ReliableOrdered)
    CrusadeVoteState = 184,   // host -> clients: the votes: session u8 | decided u8 | winner str | count u8 | count * (slot u8 | map id str) (ReliableOrdered)
    SkillAlwaysOn = 141,   // either way: the sender's always-on skills (rotating shields): count u8 | count * (key, type, level, extra, speed, cooldown, scale), on change + every 3 s (ReliableOrdered)
}

public static class PacketRouter
{
    /// <summary>Phase 9: whose packet is being handled right now. On the host, the slot of the client it came from (the
    /// transport knows the connection); on a client, 0 (the host) or the origin written in a Relayed envelope.</summary>
    public static byte From { get; private set; }

    /// <summary>Host: which client packets the other clients must see too, and how they are forwarded (null = host only).</summary>
    private static DeliveryMethod? RelayMethod(PacketType type) => type switch
    {
        // Who it is and where: every client builds the ghosts of the others from these.
        PacketType.Hello or PacketType.LobbyState => DeliveryMethod.ReliableOrdered,
        // What the others see of that player: its pause, health bar, spells (visual) and summons; and its XP (team XP).
        PacketType.PauseState or PacketType.PartnerHealth or PacketType.XpShare or PacketType.DashState => DeliveryMethod.ReliableOrdered,
        PacketType.PartyStatus => DeliveryMethod.ReliableOrdered, // issue #7: level, XP progress and revives (party panel)
        PacketType.SkillCast or PacketType.SkillChannelEnd => DeliveryMethod.ReliableOrdered, // an end never overtakes its start
        PacketType.SkillChannelAim => DeliveryMethod.Sequenced, // only the latest aim matters
        PacketType.SkillAlwaysOn => DeliveryMethod.ReliableOrdered,
        PacketType.ModelState or PacketType.PassiveSpawn or PacketType.PassiveDespawn or PacketType.PassiveParts or PacketType.PassiveMaterials or PacketType.PassiveAnims => DeliveryMethod.ReliableOrdered,
        PacketType.PassiveStates => DeliveryMethod.Sequenced,
        PacketType.AscensionFx => DeliveryMethod.ReliableUnordered,
        PacketType.PassiveAssist or PacketType.XpBonus => DeliveryMethod.ReliableOrdered, // 1.11.0
        PacketType.SummonSpawn or PacketType.SummonDespawn => DeliveryMethod.ReliableOrdered,
        PacketType.SummonStates => DeliveryMethod.Sequenced,
        // Positions go in the host's PlayersState (one packet per tick); damage, ClientState, requests: host only.
        _ => null,
    };

    public static void Handle(NetDataReader reader, byte from)
    {
        if (reader.AvailableBytes < 1) return;
        int start = reader.Position, length = reader.AvailableBytes;
        NetworkManager.CountReceived(from, length);
        var type = (PacketType)reader.RawData[start];

        if (NetworkManager.Role == NetRole.Host)
        {
            if (type == PacketType.Relayed) return; // only the host wraps packets
            var relay = RelayMethod(type);
            // Forwarded before it's handled here, so a throwing handler can't keep the others from seeing it.
            if (relay.HasValue && Players.OtherCount > 1) NetworkManager.Relay(from, reader.RawData, start, length, relay.Value);
        }
        else if (type == PacketType.Relayed)
        {
            if (length < 3) return;
            reader.GetByte();
            byte origin = reader.GetByte();
            if (origin == Players.MySlot || origin == Players.HostSlot || !Players.IsValid(origin)) return;
            var inner = (PacketType)reader.RawData[reader.Position];
            // A client the Welcome didn't list (it joined after us) shows up with its Hello / LobbyState.
            if (!Players.IsPresent(origin))
            {
                if (inner != PacketType.Hello && inner != PacketType.LobbyState) return; // a late packet of a player who left
                Players.MarkJoined(origin);
            }
            Dispatch(reader, origin);
            return;
        }
        Dispatch(reader, from);
    }

    private static int _dispatchErrors;

    private static void Dispatch(NetDataReader reader, byte from)
    {
        var prev = From;
        From = from;
        // The type byte, peeked before the handler moves the reader (a Relayed envelope is already unwrapped here).
        var type = reader.AvailableBytes > 0 ? (PacketType)reader.RawData[reader.Position] : 0;
        try { DispatchCore(reader); }
        catch (Exception ex)
        {
            // A short / malformed packet (another mod version, or a bad peer) must not throw out of PollEvents: that
            // skips the rest of the poll and every later Tick this frame. Drop it; log the first 10, then 1 in 100.
            int n = ++_dispatchErrors;
            if (n <= 10 || n % 100 == 0)
                Plugin.StaticLog.LogWarning($"[SoulstoneCoop] Dropped a {type} packet from slot {from} ({ex.GetType().Name}: {ex.Message}; {n} dropped so far).");
        }
        finally { From = prev; }
    }

    private static void DispatchCore(NetDataReader reader)
    {
        var type = (PacketType)reader.GetByte();

        switch (type)
        {
            case PacketType.Welcome:
                NetworkManager.OnWelcome(reader);
                break;
            case PacketType.PlayerLeft:
                NetworkManager.OnPlayerLeft(reader);
                break;
            case PacketType.PlayerInput:
                // Task #6/#7: real input-driven simulation, not wired yet (current milestone mirrors raw transforms).
                break;
            case PacketType.PlayersState:
                PlayerSync.OnPlayersStateReceived(reader);
                break;
            case PacketType.PauseOverride:
                PauseSync.OnPauseOverride(reader);
                break;
            case PacketType.UpgradeState:
                UpgradePause.OnUpgradeState(reader);
                break;
            case PacketType.UpgradeBarrier:
                UpgradePause.OnUpgradeBarrier(reader);
                break;
            case PacketType.PlayerState:
                PlayerSync.OnPlayerStateReceived(reader);
                break;
            case PacketType.WorldSnapshot:
                // Task #6: host-authoritative world sync, not wired yet.
                break;
            case PacketType.LevelUpChoice:
                // Task #7: co-op level-up patches, not wired yet.
                break;
            case PacketType.Revive:
                Life.CoopLife.OnRevive(reader);
                break;
            case PacketType.CoopLife:
                Life.CoopLife.OnLife(reader);
                break;
            case PacketType.RunEnd:
                Life.CoopLife.OnRunEnd(reader);
                break;
            case PacketType.RunEndRequest:
                Life.CoopLife.OnRunEndRequest(reader);
                break;
            case PacketType.EnemySpawn:
                Enemies.ClientPuppets.OnSpawn(reader);
                break;
            case PacketType.EnemyDespawn:
                Enemies.ClientPuppets.OnDespawn(reader);
                break;
            case PacketType.EnemyDied:
                Enemies.ClientPuppets.OnDied(reader);
                break;
            case PacketType.EnemyCast:
                Enemies.EnemyCasts.OnEnemyCast(reader);
                break;
            case PacketType.ObjectiveSync:
                Enemies.ObjectiveSync.OnObjectiveSync(reader);
                break;
            case PacketType.EnemyAttackAnim:
                Enemies.EnemyAttackAnims.OnPacket(reader);
                break;
            case PacketType.GodCast:
                Enemies.GodCasts.OnGodCast(reader);
                break;
            case PacketType.ProxyStatus:
                Enemies.ProxyStatusForward.OnProxyStatus(reader);
                break;
            case PacketType.EnemyStatus:
                Enemies.EnemyStatusSync.OnEnemyStatus(reader);
                break;
            case PacketType.ClientEnemyStatus:
                Enemies.EnemyStatusSync.OnClientEnemyStatus(reader);
                break;
            case PacketType.EnemySnapshot:
                Enemies.ClientPuppets.OnSnapshot(reader, reader.RawDataSize);
                break;
            case PacketType.ClientDamage:
                Enemies.HostEnemySync.OnClientDamage(reader);
                break;
            case PacketType.DamageToClient:
                Enemies.ClientIncomingDamage.OnDamageToClient(reader);
                break;
            case PacketType.ClientState:
                Enemies.RemoteProxy.OnClientState(reader);
                break;
            case PacketType.SkillCast:
                Skills.CastSync.OnSkillCast(reader);
                break;
            case PacketType.SkillChannelEnd:
                Skills.CastSync.OnSkillChannelEnd(reader);
                break;
            case PacketType.SkillChannelAim:
                Skills.CastSync.OnSkillChannelAim(reader);
                break;
            case PacketType.SkillAlwaysOn:
                Skills.AlwaysOnSync.OnPacket(reader);
                break;
            case PacketType.ModelState:
                AscensionSync.OnPacket(reader);
                break;
            case PacketType.AscensionFx:
                AscensionFx.OnPacket(reader);
                break;
            case PacketType.PassiveSpawn:
                Summons.PassiveObjectSync.OnSpawn(reader);
                break;
            case PacketType.PassiveDespawn:
                Summons.PassiveObjectSync.OnDespawn(reader);
                break;
            case PacketType.PassiveStates:
                Summons.PassiveObjectSync.OnStates(reader);
                break;
            case PacketType.PassiveParts:
                Summons.PassiveObjectSync.OnParts(reader);
                break;
            case PacketType.PassiveMaterials:
                Summons.PassiveObjectSync.OnMaterials(reader);
                break;
            case PacketType.PassiveAnims:
                Summons.PassiveObjectSync.OnAnims(reader);
                break;
            case PacketType.TaskObjective:
                Loot.TaskObjectiveSync.OnPacket(reader);
                break;
            case PacketType.MasteryState:
                Modes.MasterySync.OnState(reader);
                break;
            case PacketType.MasteryBossPhase:
                Modes.MasterySync.OnBossPhase(reader);
                break;
            case PacketType.MasteryRunePresence:
                Modes.MasterySync.OnRunePresence(reader);
                break;
            case PacketType.CrusadeTransition:
                Modes.CrusadeSync.OnTransition(reader);
                break;
            case PacketType.CrusadePortalRequest:
                Modes.CrusadeSync.OnPortalRequest(reader);
                break;
            case PacketType.CrusadeChoosing:
                Modes.CrusadeSync.OnChoosing(reader);
                break;
            case PacketType.CrusadeBarrier:
                Modes.CrusadeSync.OnBarrier(reader);
                break;
            case PacketType.TaskAreaCountdown:
                Modes.CrusadeSync.OnTaskAreaCountdown(reader);
                break;
            case PacketType.CrusadeDoorState:
                Modes.CrusadeSync.OnDoorState(reader);
                break;
            case PacketType.CrusadeDebugJump:
                Modes.CrusadeSync.OnDebugJump(reader);
                break;
            case PacketType.CrusadeMapState:
                Modes.CrusadeSync.OnMapState(reader);
                break;
            case PacketType.CrusadeTriggerPresence:
                Modes.CrusadeSync.OnTriggerPresence(reader);
                break;
            case PacketType.CrusadeLobbyState:
                Modes.CrusadeSync.OnLobbyState(reader);
                break;
            case PacketType.CrusadeRunePresence:
                Modes.CrusadeSync.OnRunePresence(reader);
                break;
            case PacketType.LootDrop:
                Loot.LootSync.OnLootDrop(reader);
                break;
            case PacketType.XpShare:
                Loot.LootSync.OnXpShare(reader);
                break;
            case PacketType.XpBonus:
                Loot.LootSync.OnXpBonus(reader);
                break;
            case PacketType.PassiveAssist:
                Summons.PassiveObjectSync.OnAssist(reader);
                break;
            case PacketType.CrusadeVoteOptions:
                Modes.CrusadeSync.OnVoteOptions(reader);
                break;
            case PacketType.CrusadeVote:
                Modes.CrusadeSync.OnVote(reader);
                break;
            case PacketType.CrusadeVoteState:
                Modes.CrusadeSync.OnVoteState(reader);
                break;
            case PacketType.Hello:
                Lobby.CoopSession.OnHello(reader);
                break;
            case PacketType.LobbyState:
                Lobby.CoopSession.OnLobbyState(reader);
                break;
            case PacketType.RunStart:
                Lobby.RunSync.OnRunStart(reader);
                break;
            case PacketType.RunStartRefused:
                Lobby.RunSync.OnRunStartRefused(reader);
                break;
            case PacketType.RunJoinRequest:
                Lobby.RunSync.OnJoinRequest(From);
                break;
            case PacketType.PortalTransition:
                Lobby.PortalSync.OnPortalTransition(reader);
                break;
            case PacketType.PortalRequest:
                Lobby.PortalSync.OnPortalRequest(reader);
                break;
            case PacketType.DashState:
                PlayerSync.OnDashStateReceived(reader);
                break;
            case PacketType.SummonSpawn:
                Summons.SummonSync.OnSpawn(reader);
                break;
            case PacketType.SummonDespawn:
                Summons.SummonSync.OnDespawn(reader);
                break;
            case PacketType.SummonStates:
                Summons.SummonSync.OnStates(reader);
                break;
            case PacketType.PartnerHealth:
                Life.PartnerHealth.OnPacket(reader);
                break;
            case PacketType.PartyStatus:
                Life.PartyStatus.OnPacket(reader);
                break;
            case PacketType.RewardSpawn:
                Loot.ChestSync.OnSpawn(reader);
                break;
            case PacketType.RewardDespawn:
                Loot.ChestSync.OnDespawn(reader);
                break;
            case PacketType.RewardStates:
                Loot.ChestSync.OnStates(reader);
                break;
            case PacketType.RewardPresence:
                Loot.ChestSync.OnPresence(reader);
                break;
            case PacketType.TaskTriggerSpawn:
                Loot.ChestSync.OnTaskSpawn(reader);
                break;
            case PacketType.PauseState:
                PauseSync.OnPauseStateReceived(reader);
                break;
            default:
                Plugin.StaticLog.LogWarning($"[SoulstoneCoop] Unknown packet type {type}");
                break;
        }
    }
}
